using System;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Scopes
{

    /// <summary>
    /// Failures in children of a frozen root. A run that fails, on a filter that throws or on two values for one row of
    /// a function without a merge, leaves the child usable, as egglog's failed run leaves its e-graph. A scheduler that
    /// throws has no egglog counterpart and faults the child: it keeps the run's exception as its cause and refuses
    /// every later call but <see cref="Scope.Dispose"/>, with the cause as the inner exception. Neither failure touches
    /// the parent or the siblings.
    /// </summary>
    public sealed class FaultTests
    {

        [Fact]
        public void AChildStaysUsableAfterAFailedRun()
        {
            var t = new ScopeTheory();
            t.Rules.DefineRule("fails on bad", r =>
            {
                var x = r.Var<string>("x");
                r.When(t.Fact.Of(x));
                r.Where(x, x => x == "bad" ? throw new InvalidOperationException("bad fact") : true);
                r.Then(t.Seen.Of(x));
            });
            t.Root.Assume(t.Fact.Of("good"));
            t.Root.Freeze();
            var bad = t.Root.CreateChild();
            var sibling = t.Root.CreateChild();
            bad.Assume(t.Fact.Of("bad"));

            var failure = Assert.Throws<RuleEvaluationException>(() => bad.Run(Schedule.Saturate(t.Rules)));

            // As egglog's (fail (run 1)) in a push: the run fails, keeps what its other matches wrote, and the scope goes on.
            Assert.Equal("fails on bad", failure.RuleName);
            Assert.False(bad.IsFaulted);
            Assert.Null(bad.Failure);
            Assert.True(bad.Check(t.Fact.Of("good")));
            Assert.True(bad.Check(t.Seen.Of("good")));
            bad.Assume(t.Fact.Of("x"));
            bad.Run(t.Rules);
            Assert.True(bad.Check(t.Seen.Of("x")));
            bad.Freeze();
            bad.CreateChild().Dispose();

            // The parent and the sibling are unaffected.
            Assert.False(t.Root.IsFaulted);
            Assert.False(sibling.IsFaulted);
            sibling.Run(Schedule.Saturate(t.Rules));
            Assert.True(sibling.Check(t.Seen.Of("good")));
            Assert.True(t.Root.Check(t.Fact.Of("good")));

            bad.Dispose();
            Assert.True(bad.IsDisposed);
            Assert.True(bad.Engine.IsDisposed);
        }

        [Fact]
        public void AFrozenParentStaysUsableAfterItsChildsRunFails()
        {
            var t = new ScopeTheory();
            var function = t.Graph.DefineFunction<string, long>("plain");
            t.Rules.DefineRule("conflict", r =>
            {
                var x = r.Var<string>("x");
                r.When(t.Fact.Of(x));
                r.Then(function.Of(x).Is(1L), function.Of(x).Is(2L));
            });
            t.Root.Assume(t.Seen.Of("root"));
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            child.Assume(t.Fact.Of("a"));

            Assert.Throws<RuleEvaluationException>(() => child.Run(t.Rules));
            Assert.False(child.IsFaulted);
            Assert.True(child.Check(t.Fact.Of("a")));
            Assert.False(t.Root.IsFaulted);
            Assert.True(t.Root.Check(t.Seen.Of("root")));
            using (var other = t.Root.CreateChild())
                Assert.True(other.Check(t.Seen.Of("root")));

            child.Dispose();
            Assert.Empty(t.Root.Children);
        }

        /// <summary>
        /// A child faulted by a scheduler that throws keeps the run's exception as its <see cref="Scope.Failure"/>, and
        /// every later call but <see cref="Scope.Dispose"/> throws <see cref="InvalidOperationException"/> with it as
        /// the inner exception: a read, a write, a run, <c>CreateExtractor</c>, <c>Freeze</c>, the queries of an
        /// extractor created before the fault, and <c>CreateChild</c>, which adds no child and is refused as faulted,
        /// not as writable. The frozen root and a sibling are not faulted and stay usable.
        /// </summary>
        [Fact]
        public void AFaultedChildRefusesEveryCallButDisposeWithItsCause()
        {
            var t = new NodeTheory();
            t.Rules.DefineRule("tag", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(t.Tag.Of(t.Lit.Of(x)));
            });
            var scheduler = t.Graph.AddScheduler(new DelegateScheduler((_, _) => throw new InvalidOperationException("no")));
            var a = t.Root.Make(t.A.Of());
            t.Root.Assume(t.Num.Of(1L));
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            var sibling = t.Root.CreateChild();
            var extractor = child.CreateExtractor();
            Assert.Equal("(A)", extractor.Extract(a).ToString());

            var failure = Assert.Throws<RuleEvaluationException>(() => child.Run(Schedule.RunWith(scheduler, t.Rules)));
            Assert.Same(failure, child.Failure);
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => child.Check(t.Num.Of(1L))).InnerException);
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => child.Assume(t.Num.Of(2L))).InnerException);
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => child.Run(t.Rules)).InnerException);
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => child.CreateExtractor()).InnerException);
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => child.CreateChild()).InnerException);
            Assert.Empty(child.Children);
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(child.Freeze).InnerException);
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => extractor.Extract(a)).InnerException);
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => extractor.ExtractVariants(a, 2)).InnerException);

            Assert.False(t.Root.IsFaulted);
            Assert.False(sibling.IsFaulted);
            Assert.True(t.Root.Check(t.Num.Of(1L)));
            sibling.Run(t.Rules);
            Assert.True(sibling.Check(t.Tag.Of(t.Lit.Of(1L))));

            child.Dispose();
            Assert.True(child.IsDisposed);
            Assert.True(child.Engine.IsDisposed);
            Assert.Equal(new[] { sibling }, t.Root.Children);
        }

    }

}
