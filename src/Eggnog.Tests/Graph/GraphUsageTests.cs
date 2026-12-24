using System;

using Eggnog.Tests.Scopes;
using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Graph
{

    /// <summary>
    /// <see cref="EGraph.Usage"/> reports the graph's interned values, ids and epochs against their limits, and moves as
    /// the graph's scopes draw on them. When the ids or the epochs run out, every path that needs one throws
    /// <see cref="OverflowException"/> and leaves the scope unfaulted: a host write that makes a term, a run whose rule
    /// makes one, at the root and in a child, a write batch, a child's creation, and a run that runs out part-way. A
    /// merge failure that a rebuild cut short by the epochs left pending faults a child at its next call that brings it
    /// up to date. A pop of the root gives back the ids, the epochs and the containers its level took, and keeps the
    /// base values the level interned in types registered before its push. The tests move the store's counters to just
    /// below their limits, as a long-lived graph would reach them.
    /// </summary>
    public sealed class GraphUsageTests
    {

        /// <summary>
        /// A new graph reports the limits of its ids and epochs, the size of its pools, and almost nothing used.
        /// </summary>
        [Fact]
        public void ANewGraphReportsItsLimits()
        {
            var graph = new EGraph();
            var usage = graph.Usage;

            Assert.Equal(Array.MaxLength, usage.IdLimit);
            Assert.Equal(uint.MaxValue - 1L, usage.EpochLimit);
            Assert.Equal(graph.Values.InternedCount, usage.InternedValues);
            Assert.InRange(usage.IdsReserved, 0, 16);
            Assert.InRange(usage.Epochs, 0, 16);
            Assert.InRange(usage.FractionUsed, 0, 1e-6);
        }

        /// <summary>
        /// <see cref="GraphUsage.FractionUsed"/> is the larger of the two shares, and a default value counts as unused.
        /// </summary>
        [Fact]
        public void FractionUsedIsTheLargerShareOfALimit()
        {
            Assert.Equal(0.5, new GraphUsage(7, 50, 100, 10, 1000).FractionUsed);
            Assert.Equal(0.25, new GraphUsage(0, 1, 100, 250, 1000).FractionUsed);
            Assert.Equal(1, new GraphUsage(0, 100, 100, 0, 1000).FractionUsed);
            Assert.Equal(0, default(GraphUsage).FractionUsed);
        }

        /// <summary>
        /// The gauge reads the graph's counters: a query with a new string interns two values, the string and its
        /// singleton set, and reserves one first id block and the set's id, which a container takes from the graph's id
        /// counter as egglog's do; and the epochs are the store clock's progress since its start.
        /// </summary>
        [Fact]
        public void TheGaugeMovesWithTheGraphsCounters()
        {
            var churn = new ScopeChurn();
            var c = churn.Theory;
            var store = churn.Graph.Engine.Store;
            churn.Derive(c.StrEq.Of("kind", "warm"));
            for (var i = 0; i < 3; i++)
            {
                var before = churn.Graph.Usage;
                churn.Derive(c.StrEq.Of("kind", "gauge" + i));
                var after = churn.Graph.Usage;

                Assert.Equal(before.InternedValues + 2, after.InternedValues);
                Assert.Equal(churn.Graph.Values.InternedCount, after.InternedValues);
                Assert.Equal(before.IdsReserved + Relations.IdBlockAllocator.FirstBlockSize + 1, after.IdsReserved);
                Assert.Equal(store.Counters.Read(store.IdCounter), after.IdsReserved);
                Assert.Equal(store.Counters.Read(store.ClockCounter) - 1, after.Epochs);
                Assert.True(after.Epochs > before.Epochs);
                Assert.True(after.FractionUsed > before.FractionUsed);
            }
        }

        /// <summary>
        /// A pop gives back the ids and epochs its level took and the containers the level interned, as egglog's pop
        /// puts back the clone its push kept, and keeps the base values the level interned in types registered before
        /// the push, whose intern tables the clone shares, as egglog's copies share theirs. After it the gauge's ids
        /// and epochs are their values at the push, though the level ran both out, and its interned values are their
        /// value at the push and one: a string interned inside stays; its singleton set goes, as every container made
        /// inside a level does; and a set of classes of a type registered inside and a vector, of a kind first
        /// registered inside, go with their types. A level with nothing inside changes none of it.
        /// </summary>
        [Fact]
        public void APopGivesBackTheIdsEpochsAndContainersOfItsLevelAndKeepsItsBaseValues()
        {
            var t = new NodeTheory();
            var store = t.Graph.Engine.Store;
            var tags = t.Graph.DefineRelation<Set<string>>("tags");
            var a = t.Root.Make(t.A.Of());
            var atPush = t.Graph.Usage;

            t.Graph.Push();
            var made = t.Root.Make(t.B.Of());
            t.Root.Assume(tags.Of(Set.Of(["inside"])));
            t.Graph.Values.RegisterSet<Node>();
            t.Root.Assume(t.Graph.DefineRelation<Set<Node>>("groups").Of(Set.Of([a, made])));
            t.Graph.Values.RegisterVec<long>();
            t.Root.Assume(t.Graph.DefineRelation<Vec<long>>("rows").Of(Vec.Of([1L, 2L])));
            Assert.Equal(atPush.InternedValues + 4, t.Graph.Usage.InternedValues);
            Assert.True(t.Graph.Usage.IdsReserved > atPush.IdsReserved);
            Assert.True(t.Graph.Usage.Epochs > atPush.Epochs);
            LeaveIds(t.Graph, 0);
            LeaveEpochs(t.Graph, 0);
            Assert.Throws<OverflowException>(() => t.Root.Make(t.Lit.Of(1L)));
            t.Graph.Pop();

            var usage = t.Graph.Usage;
            Assert.Equal(atPush.IdsReserved, usage.IdsReserved);
            Assert.Equal(atPush.Epochs, usage.Epochs);
            Assert.Equal(store.Counters.Read(store.IdCounter), usage.IdsReserved);
            Assert.Equal(store.Counters.Read(store.ClockCounter) - 1, usage.Epochs);
            Assert.Equal(atPush.InternedValues + 1, usage.InternedValues);
            Assert.Equal(t.Graph.Values.InternedCount, usage.InternedValues);
            Assert.False(t.Graph.Values.TryGetType<Set<Node>>(out _));
            Assert.False(t.Graph.Values.TryGetType<Vec<long>>(out _));

            // The string stays interned: written again, it interns nothing but its singleton set.
            t.Root.Assume(tags.Of(Set.Of(["inside"])));
            Assert.Equal(atPush.InternedValues + 2, t.Graph.Usage.InternedValues);
            var written = t.Graph.Usage;

            t.Graph.Push();
            t.Graph.Pop();
            Assert.Equal(written, t.Graph.Usage);
            Assert.True(t.Root.AreEqual(t.Root.Make(t.B.Of()), t.B.Of()));
        }

        /// <summary>
        /// A query whose first id block does not fit throws <see cref="OverflowException"/> from <c>Make</c>, unfaulted:
        /// it can still write what needs no id, and every later <c>Make</c>, in it or a sibling, throws the same way. The
        /// gauge reads 1.
        /// </summary>
        [Fact]
        public void AQueryThatCannotReserveItsFirstBlockThrowsOverflowUnfaulted()
        {
            var churn = new ScopeChurn();
            var c = churn.Theory;
            LeaveIds(churn.Graph, Relations.IdBlockAllocator.FirstBlockSize - 1);
            using var query = churn.Schema.CreateChild();

            Assert.Throws<OverflowException>(() => query.Make(c.StrEq.Of("kind", "a")));
            Assert.False(query.IsFaulted);
            query.Assume(c.Present.Of("written without an id"));
            Assert.True(query.Check(c.Present.Of("written without an id")));
            Assert.Throws<OverflowException>(() => query.Make(c.StrEq.Of("kind", "a")));
            using (var sibling = churn.Schema.CreateChild())
                Assert.Throws<OverflowException>(() => sibling.Make(c.StrEq.Of("kind", "a")));

            Assert.Equal(1, churn.Graph.Usage.FractionUsed);
            Assert.Equal(churn.Graph.Usage.IdLimit, churn.Graph.Usage.IdsReserved);
        }

        /// <summary>
        /// At a writable root, the last id is handed out and the next <c>Make</c> throws, unfaulted.
        /// </summary>
        [Fact]
        public void AMakeAtTheRootPastTheLastIdThrowsOverflowUnfaulted()
        {
            var t = new NodeTheory();
            LeaveIds(t.Graph, 1);
            t.Root.Make(t.A.Of());

            Assert.Throws<OverflowException>(() => t.Root.Make(t.B.Of()));
            Assert.False(t.Root.IsFaulted);
            t.Root.Assume(t.Num.Of(1));
            Assert.True(t.Root.Check(t.Num.Of(1)));
            Assert.Equal(1, t.Graph.Usage.FractionUsed);
        }

        /// <summary>
        /// A <c>Make</c> that runs out of ids writes nothing and leaves the scope unfaulted; the batch's calls before it
        /// stand.
        /// </summary>
        [Fact]
        public void AMakeThatRunsOutOfIdsWritesNothing()
        {
            var t = new NodeTheory();
            t.Root.Freeze();
            using var scope = t.Root.CreateChild();
            LeaveIds(t.Graph, 0);

            Assert.Throws<OverflowException>(() => scope.Write(w =>
            {
                w.Assume(t.Num.Of(1));
                w.Make(t.A.Of());
            }));

            Assert.False(scope.IsFaulted);
            Assert.True(scope.Check(t.Num.Of(1)));
            Assert.False(scope.Check(Fact.Exists(t.A.Of())));
        }

        /// <summary>
        /// A run whose rule makes a term throws <see cref="OverflowException"/> at the mint when the ids have run out,
        /// at a writable root and in a child alike: the iteration writes nothing, the scope is not faulted, and a second
        /// run throws the same way.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ARunWhoseRuleMakesATermThrowsOverflowUnfaultedWhenTheIdsRunOut(bool atRoot)
        {
            var t = new NodeTheory();
            t.Rules.DefineRule("a literal per number", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(t.Tag.Of(t.Lit.Of(x)));
            });
            Scope scope;
            if (atRoot)
            {
                scope = t.Root;
            }
            else
            {
                t.Root.Freeze();
                scope = t.Root.CreateChild();
            }

            scope.Assume(t.Num.Of(1), t.Num.Of(2));
            LeaveIds(t.Graph, 0);

            Assert.Throws<OverflowException>(() => scope.Run(t.Rules));
            Assert.False(scope.IsFaulted);
            Assert.Equal(0, scope.CountRows(t.Tag));
            Assert.Throws<OverflowException>(() => scope.Run(t.Rules));
            Assert.False(scope.IsFaulted);
            Assert.True(scope.Check(t.Num.Of(2)));
        }

        /// <summary>
        /// Once the epochs have run out, no child is created, anywhere in the graph, and a live child's write throws;
        /// nothing is faulted. The child below the root is frozen, so that it may have children, and its own child
        /// writes.
        /// </summary>
        [Fact]
        public void OnceTheEpochsRunOutTheGraphCreatesNoChild()
        {
            var t = new NodeTheory();
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            child.Freeze();
            var grandchild = child.CreateChild();
            LeaveEpochs(t.Graph, 0);

            Assert.Throws<OverflowException>(() => t.Root.CreateChild());
            Assert.Throws<OverflowException>(() => child.CreateChild());
            Assert.Single(t.Root.Children);
            Assert.Single(child.Children);
            Assert.Throws<OverflowException>(() => grandchild.Assume(t.Num.Of(1)));
            Assert.False(grandchild.IsFaulted);
            Assert.False(child.IsFaulted);
            Assert.False(t.Root.IsFaulted);
            Assert.Equal(1, t.Graph.Usage.FractionUsed);
            Assert.Equal(t.Graph.Usage.EpochLimit, t.Graph.Usage.Epochs);
            grandchild.Dispose();
            child.Dispose();
            Assert.Empty(t.Root.Children);
        }

        /// <summary>
        /// A query whose run runs out of epochs part-way throws <see cref="OverflowException"/> unfaulted, and the query
        /// is disposed as any other.
        /// </summary>
        [Fact]
        public void ARunThatRunsOutOfEpochsPartWayThrowsOverflowUnfaulted()
        {
            var churn = new ScopeChurn();
            var c = churn.Theory;
            var query = churn.Schema.CreateChild();
            var p = query.Make(c.Not.Of(c.StrEq.Of("kind", "zz")));
            query.Assume(c.WhereClause.Of(p));
            LeaveEpochs(churn.Graph, 3);

            Assert.Throws<OverflowException>(() => query.Run(churn.Plain));
            Assert.False(query.IsFaulted);
            Assert.Empty(query.Children);
            query.Dispose();
            Assert.Empty(churn.Schema.Children);
            Assert.Equal(0, churn.Schema.Engine.Context.Context.ChildCount);
        }

        /// <summary>
        /// A write whose epochs run out before its merge writes nothing and leaves nothing staged: the scope reads as
        /// before, without an epoch.
        /// </summary>
        [Fact]
        public void AWriteThatRunsOutBeforeItsMergeIsDropped()
        {
            var t = new NodeTheory();
            t.Root.Freeze();
            using var scope = t.Root.CreateChild();
            var a = scope.Make(t.A.Of());
            var b = scope.Make(t.B.Of());
            LeaveEpochs(t.Graph, 0);

            Assert.Throws<OverflowException>(() => scope.Assume(t.Num.Of(1)));
            Assert.Throws<OverflowException>(() => scope.Union(a, b));
            Assert.False(scope.IsFaulted);
            Assert.False(scope.Check(t.Num.Of(1)));
            Assert.False(scope.AreEqual(a, b));
            Assert.Equal(0, scope.CountRows(t.Num));
        }

        /// <summary>
        /// A union whose rebuild runs out of epochs between two passes is written: the call throws, unfaulted, and the
        /// scope then reads the union without an epoch, since the passes that ran left nothing to do. With one epoch
        /// more, the rebuild takes the clock's last epoch and the union completes.
        /// </summary>
        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        public void AUnionWhoseRebuildRunsOutBetweenPassesIsWritten(int epochsLeft)
        {
            var t = new NodeTheory();
            t.Root.Freeze();
            using var scope = t.Root.CreateChild();
            var a = scope.Make(t.A.Of());
            var b = scope.Make(t.B.Of());
            scope.Assume(t.Tag.Of(t.A.Of()));
            LeaveEpochs(t.Graph, epochsLeft);

            if (epochsLeft == 2)
                Assert.Throws<OverflowException>(() => scope.Union(a, b));
            else
                Assert.True(scope.Union(a, b));

            Assert.False(scope.IsFaulted);
            Assert.Equal(1, t.Graph.Usage.FractionUsed);
            Assert.True(scope.AreEqual(a, b));
            Assert.True(scope.Check(t.Tag.Of(t.B.Of())));
            Assert.Equal(1, scope.CountRows(t.Tag));
        }

        /// <summary>
        /// A merge failure that a union's rebuild recorded before the epochs ran out between its passes is not reported
        /// by the union, which throws <see cref="OverflowException"/> and leaves the child unfaulted, but by the
        /// child's next call that brings it up to date. Here that call is <c>Freeze</c>: it throws
        /// <see cref="RuleEvaluationException"/> with the library's detail of the failure, the lattice's message and
        /// exception, does not freeze, and faults the child, which then refuses every call with the failure as the
        /// cause. The root is not faulted.
        /// </summary>
        [Fact]
        public void AMergeFailureTheEpochsLeftUnreportedFaultsTheChildAtItsFreeze()
        {
            var t = new NodeTheory();
            var scope = ChildWithAMergeFailureLeftUnreported(t);

            var failure = Assert.Throws<RuleEvaluationException>(scope.Freeze);
            AssertPickyFailed(failure);
            Assert.True(scope.IsFaulted);
            Assert.Same(failure, scope.Failure);
            Assert.False(scope.IsFrozen);
            var refused = Assert.Throws<InvalidOperationException>(() => scope.CountRows(t.Tag));
            Assert.Same(failure, refused.InnerException);
            Assert.False(t.Root.IsFaulted);
            scope.Dispose();
            Assert.Empty(t.Root.Children);
        }

        /// <summary>
        /// The same failure, with <c>Check</c> as the child's next call: the read reports it with the same detail,
        /// throwing <see cref="RuleEvaluationException"/>, and faults the child, which then refuses every call with the
        /// failure as the cause.
        /// </summary>
        [Fact]
        public void AMergeFailureTheEpochsLeftUnreportedFaultsTheChildAtItsNextRead()
        {
            var t = new NodeTheory();
            var scope = ChildWithAMergeFailureLeftUnreported(t);

            var failure = Assert.Throws<RuleEvaluationException>(() => scope.Check(t.Tag.Of(t.A.Of())));
            AssertPickyFailed(failure);
            Assert.True(scope.IsFaulted);
            Assert.Same(failure, scope.Failure);
            var refused = Assert.Throws<InvalidOperationException>(() => scope.Check(t.Tag.Of(t.A.Of())));
            Assert.Same(failure, refused.InnerException);
            Assert.False(t.Root.IsFaulted);
        }

        /// <summary>
        /// A read of a writable scope that must first finish a rebuild of its own takes an epoch: once the epochs are
        /// out, <c>Check</c>, <c>TryGet</c>, <c>AreEqual</c>, <c>CountRows</c> and <c>Freeze</c> throw
        /// <see cref="OverflowException"/>, unfaulted, on a scope whose own rebuild ran out before its first pass, and
        /// the scope is disposed as any other.
        /// </summary>
        [Fact]
        public void AReadOfAScopeLeftUnrebuiltThrowsOverflowUnfaulted()
        {
            var t = new NodeTheory();
            t.Root.Freeze();
            var scope = t.Root.CreateChild();
            var a = scope.Make(t.A.Of());
            var b = scope.Make(t.B.Of());
            scope.Assume(t.Tag.Of(t.A.Of()));
            LeaveEpochs(t.Graph, 1);

            Assert.Throws<OverflowException>(() => scope.Union(a, b));
            Assert.Throws<OverflowException>(() => scope.Check(t.Tag.Of(t.A.Of())));
            Assert.Throws<OverflowException>(() => scope.TryGet(t.A.Of(), out _));
            Assert.Throws<OverflowException>(() => scope.AreEqual(a, b));
            Assert.Throws<OverflowException>(() => scope.CountRows(t.Tag));
            Assert.Throws<OverflowException>(() => scope.Freeze());
            Assert.False(scope.IsFrozen);
            Assert.False(scope.IsFaulted);
            scope.Dispose();
            Assert.Empty(t.Root.Children);
        }

        /// <summary>
        /// A union at the root whose rebuild runs out of epochs before its first pass leaves the root behind its own
        /// write: its reads, which would finish that rebuild first, throw <see cref="OverflowException"/>, and the
        /// root is not faulted.
        /// </summary>
        [Fact]
        public void ARootReadAfterItsRebuildRanOutThrowsOverflowUnfaulted()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Assume(t.Tag.Of(t.A.Of()));
            LeaveEpochs(t.Graph, 1);

            Assert.Throws<OverflowException>(() => t.Root.Union(a, b));
            Assert.Throws<OverflowException>(() => t.Root.Check(t.Tag.Of(t.B.Of())));
            Assert.Throws<OverflowException>(() => t.Root.AreEqual(a, b));
            Assert.Throws<OverflowException>(() => t.Root.CountRows(t.Tag));
            Assert.False(t.Root.IsFaulted);
        }

        /// <summary>
        /// The query reads run the query as a rule, which takes an epoch even on a frozen scope: once the epochs are out,
        /// <c>Any</c>, <c>Count</c> and <c>ForEachMatch</c> throw <see cref="OverflowException"/>, while <c>Check</c>
        /// still reads.
        /// </summary>
        [Fact]
        public void QueryReadsThrowOverflowOnceTheEpochsRunOut()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Tag.Of(t.A.Of()));
            t.Root.Freeze();
            var query = t.Graph.DefineQuery("tags", q => q.When(t.Tag.Of(q.Var<Node>("n"))));
            Assert.Equal(1, t.Root.Count(query));
            LeaveEpochs(t.Graph, 0);

            Assert.Throws<OverflowException>(() => t.Root.Any(query));
            Assert.Throws<OverflowException>(() => t.Root.Count(query));
            Assert.Throws<OverflowException>(() => t.Root.ForEachMatch(query, _ => true));
            Assert.True(t.Root.Check(t.Tag.Of(t.A.Of())));
        }

        /// <summary>
        /// Makes a child of the frozen root in which a call left a merge failure unreported: <c>f</c> holds 1 at
        /// <c>(A)</c> and 2 at <c>(B)</c> under a lattice that refuses to merge two different values, and the union of
        /// the two classes, with two epochs left, records the lattice's refusal in its rebuild's first pass and runs
        /// out of epochs before the second. The union throws <see cref="OverflowException"/>, and the child is not
        /// faulted.
        /// </summary>
        static Scope ChildWithAMergeFailureLeftUnreported(NodeTheory t)
        {
            var picky = new ValueLattice<long>("picky", (x, y) => x == y ? x : throw new InvalidOperationException("merge refused"));
            var f = t.Graph.DefineFunction<Node, long>("f", picky);
            t.Root.Freeze();
            var scope = t.Root.CreateChild();
            var a = scope.Make(t.A.Of());
            var b = scope.Make(t.B.Of());
            scope.Assume(f.Of(a).Is(1L), f.Of(b).Is(2L));
            LeaveEpochs(t.Graph, 2);

            Assert.Throws<OverflowException>(() => scope.Union(a, b));
            Assert.False(scope.IsFaulted);
            Assert.Equal(1, t.Graph.Usage.FractionUsed);
            return scope;
        }

        /// <summary>
        /// Asserts that a call reported the refusal of <c>f</c>'s lattice <c>picky</c> with the library's detail: its
        /// message, no rule, and the exception the lattice threw as the inner exception, not the engine's message.
        /// </summary>
        /// <param name="e">The call's exception.</param>
        static void AssertPickyFailed(RuleEvaluationException e)
        {
            Assert.Equal("the lattice 'picky' of function 'f' threw InvalidOperationException: merge refused", e.Message);
            Assert.Null(e.RuleName);
            Assert.Equal("merge refused", Assert.IsType<InvalidOperationException>(e.InnerException).Message);
        }

        /// <summary>
        /// Moves the store's id counter so that <paramref name="left"/> ids remain.
        /// </summary>
        static void LeaveIds(EGraph graph, long left)
        {
            var store = graph.Engine.Store;
            store.Counters.IncrementBy(store.IdCounter, graph.Usage.IdLimit - left - store.Counters.Read(store.IdCounter));
            Assert.Equal(graph.Usage.IdLimit - left, graph.Usage.IdsReserved);
        }

        /// <summary>
        /// Moves the store's clock so that <paramref name="left"/> epochs remain.
        /// </summary>
        static void LeaveEpochs(EGraph graph, long left)
        {
            var store = graph.Engine.Store;
            store.Counters.IncrementBy(store.ClockCounter, graph.Usage.EpochLimit - left - graph.Usage.Epochs);
            Assert.Equal(graph.Usage.EpochLimit - left, graph.Usage.Epochs);
        }

    }

}
