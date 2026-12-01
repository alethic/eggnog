using System;
using System.Threading;
using System.Threading.Tasks;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Scopes
{

    /// <summary>
    /// <see cref="Scope.Dispose"/> returns at once, and the release of a disposed frozen scope waits for every call in
    /// progress on it, including calls that take no guard and make no transient child: an extraction on another thread.
    /// A release holds the thread domain of the scope it releases, each scope's own: a release that finds another
    /// release of the domain in progress is deferred to the end of that release, and a call that finds one waits for it
    /// and then finds the scope disposed.
    /// </summary>
    public sealed class DeferredReleaseTests
    {

        [Fact]
        public async Task AFrozenScopeDisposedDuringAnExtractionIsReleasedAfterTheExtraction()
        {
            var t = new NodeTheory();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var costs = CostModel.Default.With(t.Lit, node =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return 1;
            });
            t.Root.Freeze();
            var schema = t.Root.CreateChild();
            var wrapped = schema.Make(t.Wrap.Of(t.Lit.Of(7L)));
            schema.Freeze();
            var extractor = schema.CreateExtractor(costs);

            var extraction = Task.Factory.StartNew(() => extractor.Extract(wrapped).ToString(), CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

            // The extraction is a call in progress on the scope: the release waits for it.
            schema.Dispose();
            Assert.True(schema.IsDisposed);
            Assert.False(schema.Engine.IsDisposed);
            Assert.Equal(1, t.Root.Engine.Context.Context.ChildCount);

            release.Set();
            Assert.Equal("(Wrap (Lit 7))", await extraction);
            Assert.True(schema.Engine.IsDisposed);
            Assert.Empty(t.Root.Children);
            Assert.Equal(0, t.Root.Engine.Context.Context.ChildCount);
        }

        /// <summary>
        /// A release holds its domain's release lock. A scope disposed while another thread holds its domain for a
        /// release does not wait for that release: its own release is deferred, and the other release runs it as it
        /// leaves the domain, though no call enters the scope meanwhile.
        /// </summary>
        [Fact]
        public async Task AScopeDisposedDuringAnotherReleaseOfItsDomainIsReleasedWhenThatReleaseEnds()
        {
            var t = new ScopeTheory();
            t.Root.Freeze();
            var outer = t.Root.CreateChild();
            var guard = outer.Guard;
            using var entered = new ManualResetEventSlim();
            using var proceed = new ManualResetEventSlim();

            // Another thread enters the domain for a release, as a scope's release does, and stays there.
            var releasing = Task.Factory.StartNew(() =>
            {
                Assert.True(guard.TryEnterForRelease());
                entered.Set();
                proceed.Wait(TimeSpan.FromSeconds(30));
                guard.ExitAfterRelease();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

            // The dispose returns without the release lock, and the scope's release waits.
            var disposing = Task.Factory.StartNew(outer.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await disposing.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(outer.IsDisposed);
            Assert.False(outer.Engine.IsDisposed);
            Assert.Equal(1, t.Root.Engine.Context.Context.ChildCount);

            // The release in progress runs it as it leaves the domain.
            proceed.Set();
            await releasing;
            Assert.True(outer.Engine.IsDisposed);
            Assert.Equal(0, t.Root.Engine.Context.Context.ChildCount);
        }

        /// <summary>
        /// A call that finds its domain held by a release on another thread waits for the release to end, rather than
        /// fail as it would if another call held the domain; a release holds the domain of a disposed scope only, so
        /// the call then finds the scope disposed.
        /// </summary>
        /// <remarks>
        /// The test's thread holds the release for as long as the test needs. It waits until the caller's thread is
        /// blocked (<see cref="ThreadState.WaitSleepJoin"/>) or has ended, holds the release for a further 300 ms, and
        /// ends it only once the caller is blocked again or has ended. The second call starts after the caller's last
        /// wait of its own, and the call's path to the release lock, the guard's failed first try included, makes no
        /// managed wait, so a blocked caller is waiting for the release. A call that stops waiting within the hold fails:
        /// by the end of the hold it has ended or does not block again, where a call that waits as it should only waits
        /// longer.
        /// </remarks>
        [Fact]
        public void ACallThatFindsAReleaseInProgressWaitsForItAndFindsTheScopeDisposed()
        {
            var t = new ScopeTheory();
            t.Root.Freeze();
            var outer = t.Root.CreateChild();
            outer.Assume(t.Fact.Of("a"));
            var guard = outer.Guard;
            using var ready = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            var calling = false;
            var released = false;
            var endedAfterRelease = false;
            Exception? error = null;
            var caller = new Thread(() =>
            {
                try
                {
                    Assert.True(outer.Check(t.Fact.Of("a")));
                    var fact = t.Fact.Of("a");
                    ready.Set();
                    go.Wait();
                    Volatile.Write(ref calling, true);
                    outer.Check(fact);
                }
                catch (Exception e)
                {
                    error = e;
                }

                endedAfterRelease = Volatile.Read(ref released);
            });
            caller.IsBackground = true;
            caller.Start();
            Assert.True(ready.Wait(TimeSpan.FromSeconds(30)));

            // This thread enters the domain for a release, as a scope's release does; the scope is disposed on another
            // thread, whose release is deferred to this one, and the call finds the release in the domain.
            Assert.True(guard.TryEnterForRelease());
            try
            {
                var disposing = new Thread(outer.Dispose);
                disposing.Start();
                Assert.True(disposing.Join(TimeSpan.FromSeconds(30)), "the dispose waited for the release");
                Assert.True(outer.IsDisposed);

                go.Set();
                WaitUntilBlockedOrEnded();
                Assert.True(caller.IsAlive, "the call ended while the release held its domain");

                // The release goes on after the call blocks, and the call must still be waiting when it ends.
                Thread.Sleep(300);
                WaitUntilBlockedOrEnded();
                Assert.True(caller.IsAlive, "the call stopped waiting while the release held its domain");
            }
            finally
            {
                Volatile.Write(ref released, true);
                guard.ExitAfterRelease();
            }

            // Once the release ends, the call enters the domain and finds the scope disposed; the scope is released.
            Assert.True(caller.Join(TimeSpan.FromSeconds(30)), "the call did not end after the release");
            Assert.IsType<ObjectDisposedException>(error);
            Assert.True(endedAfterRelease, "the call ended before the release did");
            Assert.True(outer.Engine.IsDisposed);
            Assert.Equal(0, t.Root.Engine.Context.Context.ChildCount);

            // Waits until the call has started and its thread is blocked or has ended.
            void WaitUntilBlockedOrEnded()
            {
                var spin = new SpinWait();
                var deadline = Environment.TickCount64 + 30_000;
                while (Volatile.Read(ref calling) == false || (caller.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) == 0)
                {
                    Assert.True(Environment.TickCount64 < deadline, "the call neither waited nor ended");
                    spin.SpinOnce();
                }
            }
        }

    }

}
