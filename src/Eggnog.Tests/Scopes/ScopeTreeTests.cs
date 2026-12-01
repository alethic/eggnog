using System;
using System.Threading;
using System.Threading.Tasks;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Scopes
{

    /// <summary>
    /// The scope tree: children, paths, freezing and per-scope parallelism; that only a frozen scope has children, each
    /// a thread domain of its own; what a frozen scope refuses, and the structural calls a run observer may not make.
    /// </summary>
    public sealed class ScopeTreeTests
    {

        [Fact]
        public void CreateChildMakesAChildWithAPathAndListsIt()
        {
            var t = new ScopeTheory();
            Assert.Null(t.Root.Parent);
            Assert.False(t.Root.IsFrozen);

            t.Root.Freeze();
            var outer = t.Root.CreateChild();
            var plain = t.Root.CreateChild();
            outer.Freeze();
            var inner = outer.CreateChild();

            Assert.Same(t.Root, outer.Parent);
            Assert.False(outer.IsRoot);
            Assert.Matches(@"^root/scope#\d+$", outer.Path);
            Assert.Matches(@"^root/scope#\d+$", plain.Path);
            Assert.NotEqual(outer.Path, plain.Path);
            Assert.StartsWith(outer.Path + "/scope#", inner.Path);
            Assert.Equal(new[] { outer, plain }, t.Root.Children);
            Assert.Equal(new[] { inner }, outer.Children);
            Assert.Equal(inner.Path, inner.ToString());

            plain.Dispose();
            Assert.Equal(new[] { outer }, t.Root.Children);
        }

        [Fact]
        public void TransientQueryChildrenAreNotListed()
        {
            var t = new ScopeTheory();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var blocking = t.Graph.DefineQuery("blocking", q =>
            {
                var x = q.Var<string>("x");
                q.When(t.Fact.Of(x));
                q.Where(x, _ =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                    return true;
                });
            });
            t.Root.Assume(t.Fact.Of("a"));
            t.Root.Freeze();

            var query = Task.Factory.StartNew(() => t.Root.Count(blocking), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

            // The query runs in a transient child of the frozen root, which Children does not list.
            Assert.Empty(t.Root.Children);
            Assert.Equal(1, t.Root.Engine.Context.Context.ChildCount);

            release.Set();
            Assert.Equal(1, query.GetAwaiter().GetResult());
            Assert.Equal(0, t.Root.Engine.Context.Context.ChildCount);
        }

        [Fact]
        public void ASecondFreezeDoesNothingAndAChildOfAFrozenScopeFreezes()
        {
            var t = new ScopeTheory();
            t.Root.Freeze();
            Assert.True(t.Root.IsFrozen);
            t.Root.Freeze();

            var child = t.Root.CreateChild();
            Assert.False(child.IsFrozen);
            child.Freeze();
            Assert.True(child.IsFrozen);
        }

        [Fact]
        public void AFrozenScopeRefusesWritesRunsAndLocalRules()
        {
            var t = new ScopeTheory();
            t.Root.Freeze();

            Assert.Contains("frozen", Assert.Throws<InvalidOperationException>(() => t.Root.Assume(t.Fact.Of("a"))).Message);
            Assert.Contains("frozen", Assert.Throws<InvalidOperationException>(() => t.Root.Run(t.Rules)).Message);
            Assert.Equal("Scope 'root' is frozen; its local rules are fixed",
                Assert.Throws<InvalidOperationException>(() => t.Root.DefineRule(t.Rules, "late", r => r.When(t.Fact.Of("a")))).Message);
            Assert.False(t.Root.Check(t.Fact.Of("a")));
        }

        [Fact]
        public void ScopeOptionsReachTheContext()
        {
            var t = new ScopeTheory(new EGraphOptions { DegreeOfParallelism = 2 });
            t.Root.Freeze();
            var own = t.Root.CreateChild(options: new ScopeOptions { DegreeOfParallelism = 3 });
            Assert.Equal(3, own.Engine.Context.Parallelism.DegreeOfParallelism);

            var serial = t.Root.CreateChild();
            var four = t.Root.CreateChild(options: new ScopeOptions { DegreeOfParallelism = 4 });
            Assert.Equal(1, serial.Engine.Context.Parallelism.DegreeOfParallelism);
            Assert.Equal(4, four.Engine.Context.Parallelism.DegreeOfParallelism);
            var all = t.Root.CreateChild(options: new ScopeOptions { DegreeOfParallelism = 0 });
            Assert.Equal(Math.Max(1, Environment.ProcessorCount), all.Engine.Context.Parallelism.DegreeOfParallelism);
            Assert.Throws<ArgumentOutOfRangeException>(() => t.Root.CreateChild(options: new ScopeOptions { DegreeOfParallelism = -1 }));
        }

        [Fact]
        public void ADegreeOfParallelismOfZeroIsEveryProcessor()
        {
            var t = new ScopeTheory(new EGraphOptions { DegreeOfParallelism = 0 });
            Assert.Equal(Math.Max(1, Environment.ProcessorCount), t.Root.Engine.Context.Parallelism.DegreeOfParallelism);
            Assert.Throws<ArgumentOutOfRangeException>(() => new EGraph(new EGraphOptions { DegreeOfParallelism = -1 }));
        }

        [Fact]
        public void ChildrenOfAFrozenScopeHaveTheirOwnDomain()
        {
            var t = new ScopeTheory();
            t.Root.Freeze();

            var a = t.Root.CreateChild();
            var b = t.Root.CreateChild();
            Assert.NotSame(a.Guard, b.Guard);
            Assert.NotSame(t.Root.Guard, a.Guard);

            // Siblings under a frozen scope run on two threads at once.
            var threads = Support.DedicatedThreads.For(2, 2, i =>
            {
                if (i == 0)
                    a.Assume(t.Fact.Of("a"));
                else
                    b.Assume(t.Fact.Of("b"));
            });
            Assert.Equal(2, threads);
            Assert.True(a.Check(t.Fact.Of("a")));
            Assert.False(a.Check(t.Fact.Of("b")));
            Assert.True(b.Check(t.Fact.Of("b")));
        }

        [Fact]
        public void FreezingFromInsideACallOfTheDomainIsRefused()
        {
            var t = new ScopeTheory();
            var all = t.Graph.DefineQuery("all", q => q.When(t.Fact.Of(q.Var<string>("x"))));
            t.Root.Assume(t.Fact.Of("a"));

            Exception? refused = null;
            t.Root.ForEachMatch(all, _ =>
            {
                refused = Record.Exception(t.Root.Freeze);
                return true;
            });

            Assert.Equal("Scope 'root' cannot be frozen from inside another call of its thread domain.",
                Assert.IsType<InvalidOperationException>(refused).Message);
            Assert.False(t.Root.IsFrozen);
        }

        /// <summary>
        /// A host write on a frozen scope is an <see cref="InvalidOperationException"/>; so is <c>DefineRule</c>, whose
        /// message says the scope's local rules are fixed.
        /// </summary>
        [Fact]
        public void AFrozenScopeRefusesWritesAndLocalRules()
        {
            var t = new ScopeTheory();
            t.Root.Freeze();
            var outer = t.Root.CreateChild();
            outer.Freeze();

            Assert.Throws<InvalidOperationException>(() => outer.Assume(t.Fact.Of("a")));
            Assert.Throws<InvalidOperationException>(() => outer.Write(w => w.Assume(t.Fact.Of("a"))));
            var error = Assert.Throws<InvalidOperationException>(() => outer.DefineRule(t.Rules, "late", r => r.Then(t.Seen.Of("a"))));
            Assert.Equal("Scope 'root/scope#1' is frozen; its local rules are fixed", error.Message);
        }

        /// <summary>
        /// A write, run or structural call from a run observer throws <see cref="InvalidOperationException"/>; only
        /// reads are allowed there. <c>CreateChild</c> is a structural call, and the running scope gains no child.
        /// </summary>
        [Fact]
        public void CreateChildFromARunObserverIsRefused()
        {
            var t = new ScopeTheory();
            t.Rules.DefineRule("seen", r =>
            {
                var x = r.Var<string>("x");
                r.When(t.Fact.Of(x));
                r.Then(t.Seen.Of(x));
            });
            t.Root.Freeze();
            var scope = t.Root.CreateChild();
            scope.Assume(t.Fact.Of("a"));

            Exception? refused = null;
            var created = false;
            scope.Run(Schedule.Saturate(t.Rules), new RunOptions
            {
                Observer = _ =>
                {
                    if (refused is not null || created)
                        return;

                    refused = Record.Exception(() => scope.CreateChild());
                    created = refused is null;
                },
            });

            Assert.Equal("Not allowed inside a run observer", Assert.IsType<InvalidOperationException>(refused).Message);
            Assert.Empty(scope.Children);
        }

        /// <summary>
        /// A writable scope, the root or a child of a frozen root, refuses <c>CreateChild</c> before the call enters
        /// it: it gains no child, here or in its engine context, its change stamp and the root's stay, and the call
        /// takes no epoch. It stays usable, for a write and a run, and creates a child once it is frozen.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AWritableScopeRefusesCreateChildUntilItIsFrozen(bool atRoot)
        {
            var t = new ScopeTheory();
            DefineSeen(t);
            if (atRoot == false)
                t.Root.Freeze();

            var scope = atRoot ? t.Root : t.Root.CreateChild();
            scope.Assume(t.Fact.Of("a"));
            var version = scope.Version;
            var rootVersion = t.Root.Version;
            var epochs = t.Graph.Usage.Epochs;

            var refused = Assert.Throws<InvalidOperationException>(() => scope.CreateChild());
            Assert.Equal($"Scope '{scope.Path}' is writable; freeze it before creating a child of it.", refused.Message);
            Assert.Empty(scope.Children);
            Assert.Equal(0, scope.Engine.Context.Context.ChildCount);
            Assert.Equal(version, scope.Version);
            Assert.Equal(rootVersion, t.Root.Version);
            Assert.Equal(epochs, t.Graph.Usage.Epochs);
            Assert.False(scope.IsFrozen);
            Assert.False(scope.IsFaulted);

            scope.Assume(t.Fact.Of("b"));
            scope.Run(t.Rules);
            Assert.True(scope.Check(t.Seen.Of("a"), t.Seen.Of("b")));

            scope.Freeze();
            var child = scope.CreateChild();
            Assert.Equal(new[] { child }, scope.Children);
            Assert.Same(scope, child.Parent);
            Assert.NotSame(scope.Guard, child.Guard);
            Assert.True(child.Check(t.Seen.Of("b")));
        }

        /// <summary>
        /// <c>CreateChild</c> on a writable scope makes the checks it makes on any scope before it refuses: a negative
        /// degree of parallelism, a call from a filter or from a run observer, and a disposed scope each throw as they
        /// would.
        /// </summary>
        [Fact]
        public void CreateChildChecksItsArgumentsAndItsCallerBeforeItRefusesAWritableScope()
        {
            var t = new ScopeTheory();
            Exception? fromFilter = null;
            Exception? fromObserver = null;
            t.Rules.DefineRule("filtered", r =>
            {
                var x = r.Var<string>("x");
                r.When(t.Fact.Of(x));
                r.Where(x, _ =>
                {
                    fromFilter ??= Record.Exception(() => t.Root.CreateChild());
                    return true;
                });
                r.Then(t.Seen.Of(x));
            });
            t.Root.Assume(t.Fact.Of("a"));
            t.Root.Run(t.Rules, new RunOptions { Observer = _ => fromObserver ??= Record.Exception(() => t.Root.CreateChild()) });

            Assert.Throws<ArgumentOutOfRangeException>(() => t.Root.CreateChild(new ScopeOptions { DegreeOfParallelism = -1 }));
            Assert.Equal("Not allowed from a primitive, lattice, filter, cost function or scheduler", Assert.IsType<InvalidOperationException>(fromFilter).Message);
            Assert.Equal("Not allowed inside a run observer", Assert.IsType<InvalidOperationException>(fromObserver).Message);
            Assert.Empty(t.Root.Children);

            t.Root.Freeze();
            var child = t.Root.CreateChild();
            child.Dispose();
            Assert.Throws<ObjectDisposedException>(() => child.CreateChild());
        }

        /// <summary>
        /// <c>CreateChild</c> from inside the writable scope's own <c>Write</c> batch is refused as writable, not as a
        /// call made while the batch is open: the call does not enter the scope, so it never meets the batch, which
        /// goes on, and the writes it makes before and after the call both land.
        /// </summary>
        [Fact]
        public void CreateChildInsideTheScopesOwnWriteBatchIsRefusedAsWritable()
        {
            var t = new ScopeTheory();
            Exception? refused = null;
            t.Root.Write(w =>
            {
                w.Assume(t.Fact.Of("a"));
                refused = Record.Exception(() => t.Root.CreateChild());
                w.Assume(t.Fact.Of("b"));
            });

            Assert.Equal("Scope 'root' is writable; freeze it before creating a child of it.", Assert.IsType<InvalidOperationException>(refused).Message);
            Assert.True(t.Root.Check(t.Fact.Of("a"), t.Fact.Of("b")));
            Assert.Empty(t.Root.Children);
        }

        /// <summary>
        /// Two children of one frozen scope each have a thread domain of their own: while one thread is inside a call
        /// of one child, another thread writes, runs and reads the other, and is refused a call into the first; then
        /// the first thread runs its child too, and neither child sees the other's facts.
        /// </summary>
        [Fact]
        public void TwoChildrenOfAFrozenScopeAreUsedOnTwoThreadsAtOnce()
        {
            var t = new ScopeTheory();
            DefineSeen(t);
            var facts = t.Graph.DefineQuery("facts", q => q.When(t.Fact.Of(q.Var<string>("x"))));
            t.Root.Freeze();
            var a = t.Root.CreateChild();
            var b = t.Root.CreateChild();
            Assert.NotSame(a.Guard, b.Guard);
            Assert.NotSame(t.Root.Guard, a.Guard);
            a.Assume(t.Fact.Of("a"));

            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var other = DedicatedThread.Run(() =>
            {
                // The callback runs inside a call of a, so this thread holds a's domain until it is released.
                a.ForEachMatch(facts, _ =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                    return true;
                });
                a.Run(t.Rules);
                return a.Check(t.Seen.Of("a"));
            });

            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
                b.Assume(t.Fact.Of("b"));
                b.Run(t.Rules);
                Assert.True(b.Check(t.Seen.Of("b")));
                Assert.False(b.Check(t.Fact.Of("a")));
                Assert.Contains("in use on another thread", Assert.Throws<InvalidOperationException>(() => a.Assume(t.Fact.Of("c"))).Message);
            }
            finally
            {
                release.Set();
            }

            Assert.True(other.GetAwaiter().GetResult());
            Assert.False(a.Check(t.Fact.Of("b")));
            Assert.False(a.Check(t.Fact.Of("c")));
        }

        /// <summary>
        /// Defines the rule <c>fact(x) → seen(x)</c> in the theory's ruleset.
        /// </summary>
        static void DefineSeen(ScopeTheory t) =>
            t.Rules.DefineRule("seen", r =>
            {
                var x = r.Var<string>("x");
                r.When(t.Fact.Of(x));
                r.Then(t.Seen.Of(x));
            });

    }

}
