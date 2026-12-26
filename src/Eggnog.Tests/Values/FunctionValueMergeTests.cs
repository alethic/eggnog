using System;
using System.Collections.Generic;

using Eggnog.Tests.Predicates;
using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Values
{

    /// <summary>
    /// The check of a host batch's merges over functions of function values, and the messages that tell such a value
    /// after a merge. A function sort's element types are those its values hold so far, as egglog's
    /// <c>partial_arcsorts</c> (src/sort/fn.rs:77-79, 187-189, 442-467), so the sort is one of its own once a value of
    /// it holds another, as <c>$square-of-double</c> of tests/web-demo/unstable-fn.egg (47-50) does; and a batch that
    /// merged classes makes a new value that holds classes after its rebuild, as egglog's next command does. The
    /// outcomes are egglog's at 5e655cae running the programs the tests cite, with the sorts and tables of
    /// <see cref="Define"/>.
    /// </summary>
    public sealed class FunctionValueMergeTests
    {

        /// <summary>
        /// Defines <c>(sort X) (constructor x1 () X) (constructor x2 () X) (sort E) (constructor h (i64) E) (sort F
        /// (UnstableFn (i64) E))</c>.
        /// </summary>
        static (Constructor<Node> X1, Constructor<Node> X2, Constructor<long, Pred> H) Define(EGraph graph)
        {
            graph.DefineSort<Node>("X");
            var (x1, x2) = (graph.DefineConstructor<Node>("x1"), graph.DefineConstructor<Node>("x2"));
            graph.DefineSort<Pred>("E");
            var h = graph.DefineConstructor<long, Pred>("h");
            graph.Values.RegisterFn<long, Pred>();
            return (x1, x2, h);
        }

        /// <summary>
        /// Gets the scope a test writes: the root, or a child of the root, frozen, as egglog's push.
        /// </summary>
        static Scope Open(EGraph graph, bool inChild)
        {
            if (inChild == false)
                return graph.Root;

            graph.Root.Freeze();
            return graph.Root.CreateChild();
        }

        /// <summary>
        /// Opens a scope where function values hold themselves, and gets one of them that keys a row of
        /// <paramref name="weight"/>, <c>(function weight (F) i64 :no-merge)</c>, with the row's value. With
        /// <c>(constructor hold (X i64 i64) E) (constructor over (X i64) E) (constructor nest (F i64) E) (let $g (x1))
        /// (function leak (i64) F :merge (unstable-fn "over" $g))</c>, a row of leak set twice to one value holds
        /// <c>(unstable-fn "over" a)</c>, a that value's id as an X, since the merge's $g keeps the old value
        /// (egglog-bridge/src/lib.rs:1222-1226). For i from 0 to 7, the ids of <c>(unstable-fn "hold" (x2) i)</c> and
        /// of the <c>(unstable-fn "nest" ...)</c> that holds it, at which weight is i, are united, and then <c>(x1)</c>
        /// and <c>(x2)</c>. One id then names both values, and the one read under it can hold itself, as under some of
        /// the eight here. egglog reads the held one under each of the eight, but the holder, which holds itself then,
        /// when one pair's ids alone are united; the outcomes the tests expect are those of both programs.
        /// </summary>
        static (Scope Scope, UnstableFn<long, Pred> Value, long Weight) OpenWhereValuesHoldThemselves(
            EGraph graph, Constructor<Node> x1, Constructor<Node> x2, Function<UnstableFn<long, Pred>, long> weight, bool inChild)
        {
            var hold = graph.DefineConstructor<Node, long, long, Pred>("hold");
            var over = graph.DefineConstructor<Node, long, Pred>("over");
            var nest = graph.DefineConstructor<UnstableFn<long, Pred>, long, Pred>("nest");
            var root = graph.Root;
            var (first, second) = (root.Make(x1.Of()), root.Make(x2.Of()));
            var leak = graph.DefineFunction<long, UnstableFn<long, Pred>>(
                "leak", FunctionMerge.Expression<UnstableFn<long, Pred>>((old, @new) => Primitives.UnstableFn<long, Pred>(over).Of(first)));
            var ids = new List<(Node Held, Node Holder)>();
            var holders = new List<UnstableFn<long, Pred>>();
            for (var i = 0L; i < 8; i++)
            {
                var held = UnstableFn.Of<long, Pred>(hold, second, i);
                var holder = UnstableFn.Of<long, Pred>(nest, held);
                root.Assume(weight.Of(holder).Is(i));
                ids.Add((Leaked(root, leak, i, held), Leaked(root, leak, 8 + i, holder)));
                holders.Add(holder);
            }

            var scope = Open(graph, inChild);
            scope.Write(batch =>
            {
                foreach (var (held, holder) in ids)
                    batch.Union(held, holder);

                batch.Union(first, second);
            });
            var itself = ids.FindIndex(pair => HoldsItself(scope.Find(pair.Held).Id.Cell));
            Assert.NotEqual(-1, itself);
            return (scope, holders[itself], itself);

            bool HoldsItself(uint id)
            {
                var type = graph.Values.TypeOf<UnstableFn<long, Pred>>();
                var elements = new List<(ColumnType Type, uint Cell)>();
                ((IContainerColumnType)type).AppendElements(id, scope.ContainerView, elements);
                return elements.Contains((type, id));
            }
        }

        /// <summary>
        /// Opens a scope where the value of <paramref name="last"/> at 1, <c>(function last (i64) F :no-merge)</c>,
        /// holds an id no container has, and gets the id. With <c>(constructor nest (F i64) E)</c>, last is set at 1 to
        /// <c>(unstable-fn "nest" (unstable-fn "h"))</c>, and then <c>(x1)</c> and the id of the held <c>(unstable-fn
        /// "h")</c> are united. The held value gets the id of <c>(x1)</c>, and the one that holds it keeps the old one,
        /// since a value rebuilds none of a sort whose inputs hold no classes (src/sort/fn.rs:57-67, 174-178).
        /// </summary>
        static (Scope Scope, uint Stale) OpenWhereAValueHoldsAStaleId(
            EGraph graph, Constructor<Node> x1, Constructor<long, Pred> h, Function<long, UnstableFn<long, Pred>> last, bool inChild)
        {
            var over = graph.DefineConstructor<Node, long, Pred>("over");
            var nest = graph.DefineConstructor<UnstableFn<long, Pred>, long, Pred>("nest");
            var root = graph.Root;
            var first = root.Make(x1.Of());
            var leak = graph.DefineFunction<long, UnstableFn<long, Pred>>(
                "leak", FunctionMerge.Expression<UnstableFn<long, Pred>>((old, @new) => Primitives.UnstableFn<long, Pred>(over).Of(first)));
            var held = UnstableFn.Of<long, Pred>(h);
            root.Assume(last.Of(1L).Is(UnstableFn.Of<long, Pred>(nest, held)));
            var id = Leaked(root, leak, 1L, held);
            var scope = Open(graph, inChild);
            scope.Union(first, id);
            return (scope, id.Id.Cell);
        }

        /// <summary>
        /// Gets the id of a function value as an X, from a row of leak set twice to the value
        /// (<see cref="OpenWhereValuesHoldThemselves"/>). The row goes, so that a child, which may not rewrite it, may
        /// unite the ids.
        /// </summary>
        static Node Leaked(Scope root, Function<long, UnstableFn<long, Pred>> leak, long key, UnstableFn<long, Pred> value)
        {
            root.Assume(leak.Of(key).Is(value));
            root.Assume(leak.Of(key).Is(value));
            var leaked = Assert.IsType<Node>(Assert.Single(root.Get(leak.Of(key)).Arguments));
            root.Delete(leak.Of(key));
            return leaked;
        }

        [Fact]
        public void AUnionReturnsWhereAKeyHoldsAValueOfItsOwnSort()
        {
            // (constructor nest (F i64) E) (function weight (F) i64 :no-merge) (set (weight (unstable-fn "nest"
            // (unstable-fn "h"))) 1) (union (x1) (x2)): the union holds, and the row stands.
            var graph = new EGraph();
            var (x1, x2, h) = Define(graph);
            var nest = graph.DefineConstructor<UnstableFn<long, Pred>, long, Pred>("nest");
            var weight = graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var nested = UnstableFn.Of<long, Pred>(nest, UnstableFn.Of<long, Pred>(h));
            var root = graph.Root;
            root.Assume(weight.Of(nested).Is(1L));

            Assert.True(root.Union(root.Make(x1.Of()), root.Make(x2.Of())));

            Assert.True(root.Check(x1.Of().Is(x2.Of()), weight.Of(nested).Is(1L)));
            Assert.Equal(1, root.CountRows(weight));
            Assert.False(root.IsFaulted);
        }

        [Fact]
        public void AUnionReturnsWhereAnOutputHoldsAValueOfItsOwnSort()
        {
            // (sort T) (constructor t0 () T) (constructor nest (F i64) E) (function f (T) F :no-merge) (set (f (t0))
            // (unstable-fn "nest" (unstable-fn "h"))) (union (x1) (x2)): the union holds, and the row stands.
            var graph = new EGraph();
            var (x1, x2, h) = Define(graph);
            graph.DefineSort<NodeList>("T");
            var t0 = graph.DefineConstructor<NodeList>("t0");
            var nest = graph.DefineConstructor<UnstableFn<long, Pred>, long, Pred>("nest");
            var f = graph.DefineFunction<NodeList, UnstableFn<long, Pred>>("f");
            var nested = UnstableFn.Of<long, Pred>(nest, UnstableFn.Of<long, Pred>(h));
            var root = graph.Root;
            root.Assume(f.Of(t0.Of()).Is(nested));

            Assert.True(root.Union(root.Make(x1.Of()), root.Make(x2.Of())));

            Assert.True(root.Check(x1.Of().Is(x2.Of()), f.Of(t0.Of()).Is(nested)));
            Assert.Equal(1, root.CountRows(f));
            Assert.False(root.IsFaulted);
        }

        [Fact]
        public void AUnionReturnsWhereAKeyHoldsAVectorOfValuesOfItsOwnSort()
        {
            // (sort Fs (Vec F)) (constructor nestv (Fs i64) E) (function weight (F) i64 :no-merge) (set (weight
            // (unstable-fn "nestv" (vec-of (unstable-fn "h")))) 1) (union (x1) (x2)): the sort lists the vector's,
            // which lists it. The union holds, and the row stands.
            var graph = new EGraph();
            var (x1, x2, h) = Define(graph);
            graph.Values.RegisterVec<UnstableFn<long, Pred>>();
            var nestv = graph.DefineConstructor<Vec<UnstableFn<long, Pred>>, long, Pred>("nestv");
            var weight = graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var nested = UnstableFn.Of<long, Pred>(nestv, Vec.Of([UnstableFn.Of<long, Pred>(h)]));
            var root = graph.Root;
            root.Assume(weight.Of(nested).Is(1L));

            Assert.True(root.Union(root.Make(x1.Of()), root.Make(x2.Of())));

            Assert.True(root.Check(x1.Of().Is(x2.Of()), weight.Of(nested).Is(1L)));
            Assert.Equal(1, root.CountRows(weight));
            Assert.False(root.IsFaulted);
        }

        [Fact]
        public void AUnionReturnsWhereTwoFunctionSortsHoldValuesOfEachOther()
        {
            // (sort G (UnstableFn (bool) E)) (constructor overF (F bool) E) (constructor overG (G i64) E) (function
            // weight (F) i64 :no-merge) (set (weight (unstable-fn "overG" (unstable-fn "overF" (unstable-fn "h")))) 1)
            // (union (x1) (x2)): the union holds, and the row stands.
            var graph = new EGraph();
            var (x1, x2, h) = Define(graph);
            graph.Values.RegisterFn<bool, Pred>();
            var overF = graph.DefineConstructor<UnstableFn<long, Pred>, bool, Pred>("overF");
            var overG = graph.DefineConstructor<UnstableFn<bool, Pred>, long, Pred>("overG");
            var weight = graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var nested = UnstableFn.Of<long, Pred>(overG, UnstableFn.Of<bool, Pred>(overF, UnstableFn.Of<long, Pred>(h)));
            var root = graph.Root;
            root.Assume(weight.Of(nested).Is(1L));

            Assert.True(root.Union(root.Make(x1.Of()), root.Make(x2.Of())));

            Assert.True(root.Check(x1.Of().Is(x2.Of()), weight.Of(nested).Is(1L)));
            Assert.Equal(1, root.CountRows(weight));
            Assert.False(root.IsFaulted);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AChildsUnionReturnsWhereAKeyHoldsAValueOfItsOwnSort(bool merge)
        {
            // The first program with (x1) (x2) made before a push that holds the union and its checks: the union holds
            // and the row stands in the push, and after the pop the classes are two. A function with a merge that only
            // the root writes is in the child's check too, with the types its rows' containers hold.
            var graph = new EGraph();
            var (x1, x2, h) = Define(graph);
            var nest = graph.DefineConstructor<UnstableFn<long, Pred>, long, Pred>("nest");
            var weight = merge
                ? graph.DefineFunction<UnstableFn<long, Pred>, long>("weight", FunctionMerge.Old<long>())
                : graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var nested = UnstableFn.Of<long, Pred>(nest, UnstableFn.Of<long, Pred>(h));
            var root = graph.Root;
            root.Assume(weight.Of(nested).Is(1L));
            var (a, b) = (root.Make(x1.Of()), root.Make(x2.Of()));

            using (var child = Open(graph, true))
            {
                Assert.True(child.Union(a, b));
                Assert.True(child.Check(x1.Of().Is(x2.Of()), weight.Of(nested).Is(1L)));
                Assert.Equal(1, child.CountRows(weight));
                Assert.False(child.IsFaulted);
                child.Engine.Context.CheckInvariants();
            }

            Assert.False(root.AreEqual(a, b));
            Assert.True(root.Check(weight.Of(nested).Is(1L)));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AUnionReturnsWhereAKeyHoldsItself(bool inChild)
        {
            // (union (h 1) (h 2)) holds, and the rows of weight stand, some of them at a key that holds itself.
            var graph = new EGraph();
            var (x1, x2, h) = Define(graph);
            var weight = graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var (scope, _, _) = OpenWhereValuesHoldThemselves(graph, x1, x2, weight, inChild);
            var (one, two) = (scope.Make(h.Of(1L)), scope.Make(h.Of(2L)));

            Assert.True(scope.Union(one, two));

            Assert.True(scope.AreEqual(one, two));
            Assert.Equal(8, scope.CountRows(weight));
            Assert.False(scope.IsFaulted);
            scope.Engine.Context.CheckInvariants();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AConflictOverAValueThatHoldsItselfFailsAsEgglogsPanic(bool inChild)
        {
            // (constructor side (E F i64) E) (function last (i64) F :no-merge) and, K being a value that holds itself,
            // at which weight is i: (set (weight (unstable-fn "side" (h 1) K)) 100), then 101 in the same call, (set
            // (weight (unstable-fn "side" (h 2) K)) 200) (union (h 1) (h 2)) (set (weight K) 300) (set (last 1) K) (set
            // (last 1) (unstable-fn "h")) (set (last 2) (unstable-fn "h")) (set (last 2) K). The union and each second
            // value panic, "Illegal merge attempted for function weight", or last: the panic names the function alone,
            // where a FactConflictException would tell a key or a value that no CLR value can be. The union stands,
            // with the row of 100, and the other rows keep their first values.
            var graph = new EGraph();
            var (x1, x2, h) = Define(graph);
            var side = graph.DefineConstructor<Pred, UnstableFn<long, Pred>, long, Pred>("side");
            var weight = graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var last = graph.DefineFunction<long, UnstableFn<long, Pred>>("last");
            var (scope, value, i) = OpenWhereValuesHoldThemselves(graph, x1, x2, weight, inChild);
            var (one, two) = (scope.Make(h.Of(1L)), scope.Make(h.Of(2L)));
            var plain = UnstableFn.Of<long, Pred>(h);

            Panics(weight, () => scope.Assume(weight.Of(Side(one)).Is(100L), weight.Of(Side(one)).Is(101L)));
            scope.Assume(weight.Of(Side(two)).Is(200L));
            Assert.Equal(10, scope.CountRows(weight));
            Panics(weight, () => scope.Union(one, two));
            Panics(weight, () => scope.Assume(weight.Of(value).Is(300L)));
            scope.Assume(last.Of(1L).Is(value), last.Of(2L).Is(plain));
            Panics(last, () => scope.Assume(last.Of(1L).Is(plain)));
            Panics(last, () => scope.Assume(last.Of(2L).Is(value)));

            Assert.True(scope.AreEqual(one, two));
            Assert.Equal(9, scope.CountRows(weight));
            Assert.True(scope.Check(weight.Of(Side(two)).Is(100L), weight.Of(value).Is(i), last.Of(1L).Is(value), last.Of(2L).Is(plain)));
            Assert.False(scope.IsFaulted);
            scope.Engine.Context.CheckInvariants();

            UnstableFn<long, Pred> Side(Pred e) => UnstableFn.Of<long, Pred>(side, e, value);

            static void Panics(TableHandle function, Action write) =>
                Assert.Equal("Illegal merge attempted for function " + function.Name, Assert.Throws<RuleEvaluationException>(write).Message);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AMessageTellsAValueThatHoldsItselfByItsId(bool inChild)
        {
            // (function other (F) i64 :no-merge) (function copy (i64) i64 :no-merge) (function last (i64) F :no-merge)
            // (set (last 1) K), K being a value that holds itself, then (set (copy 1) (other K)): the command panics,
            // "lookup of function other failed", with the program's text and no value (src/lib.rs:2558), and the next
            // one runs. Here the message tells the key of the read, and that of a rule whose callback throws tells what
            // the rule bound: K by its id in both, since its literal would have no end.
            var graph = new EGraph();
            var (x1, x2, _) = Define(graph);
            var weight = graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var other = graph.DefineFunction<UnstableFn<long, Pred>, long>("other");
            var copy = graph.DefineFunction<long, long>("copy");
            var last = graph.DefineFunction<long, UnstableFn<long, Pred>>("last");
            var rules = graph.DefineRuleset("rules");
            rules.DefineRule("throws", r =>
            {
                var f = r.Var<UnstableFn<long, Pred>>("f");
                r.When(last.Of(1L).Is(f));
                r.ThenCall(_ => throw new InvalidOperationException("no"));
            });
            var (scope, value, _) = OpenWhereValuesHoldThemselves(graph, x1, x2, weight, inChild);
            scope.Assume(last.Of(1L).Is(value));

            var read = Assert.Throws<InvalidOperationException>(() => scope.Assume(copy.Of(1L).Is(other.Of(value))));
            var run = Assert.Throws<RuleEvaluationException>(() => scope.Run(rules));

            Assert.Matches(@"^\(other #\d+\) has no value here\.$", read.Message);
            Assert.Matches(@"^f=#\d+$", run.Bindings);
            Assert.False(scope.IsFaulted);
            Assert.Equal(0, scope.CountRows(copy));
            scope.Assume(copy.Of(1L).Is(1L));
            Assert.Equal(1L, scope.Get(copy.Of(1L)));
            scope.Engine.Context.CheckInvariants();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AMessageTellsAValueThatHoldsAStaleId(bool inChild)
        {
            // (function other (F) i64 :no-merge) (function copy (i64) i64 :no-merge) (set (copy 1) (other (last 1))):
            // the command panics, "lookup of function other failed", and the next one runs. Here the message tells the
            // key, with the stale id in it.
            var graph = new EGraph();
            var (x1, _, h) = Define(graph);
            var other = graph.DefineFunction<UnstableFn<long, Pred>, long>("other");
            var copy = graph.DefineFunction<long, long>("copy");
            var last = graph.DefineFunction<long, UnstableFn<long, Pred>>("last");
            var (scope, stale) = OpenWhereAValueHoldsAStaleId(graph, x1, h, last, inChild);

            var read = Assert.Throws<InvalidOperationException>(() => scope.Assume(copy.Of(1L).Is(other.Of(last.Of(1L)))));

            Assert.Equal(FormattableString.Invariant($"(other (unstable-fn \"nest\" #{stale})) has no value here."), read.Message);
            Assert.False(scope.IsFaulted);
            scope.Assume(copy.Of(1L).Is(1L));
            Assert.Equal(1L, scope.Get(copy.Of(1L)));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AUnionReturnsWhereRowsHoldAValueThatHoldsAStaleId(bool inChild)
        {
            // (function weight (F) i64 :no-merge) (function kept (F) i64 :merge old) (function f (E) F :no-merge) (set
            // (weight (last 1)) 1) (set (kept (last 1)) 2) (set (f (h 1)) (last 1)) (set (f (h 2)) (last 1)) (union
            // (h 1) (h 2)): the union holds, the two rows of f are one, and those of weight and kept stand. The id is
            // stale at the root, which alone writes kept.
            var graph = new EGraph();
            var (x1, _, h) = Define(graph);
            var weight = graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var kept = graph.DefineFunction<UnstableFn<long, Pred>, long>("kept", FunctionMerge.Old<long>());
            var f = graph.DefineFunction<Pred, UnstableFn<long, Pred>>("f");
            var last = graph.DefineFunction<long, UnstableFn<long, Pred>>("last");
            var (root, _) = OpenWhereAValueHoldsAStaleId(graph, x1, h, last, false);
            root.Assume(weight.Of(last.Of(1L)).Is(1L), kept.Of(last.Of(1L)).Is(2L));
            var scope = Open(graph, inChild);
            var (one, two) = (scope.Make(h.Of(1L)), scope.Make(h.Of(2L)));
            scope.Assume(f.Of(one).Is(last.Of(1L)), f.Of(two).Is(last.Of(1L)));
            Assert.Equal(2, scope.CountRows(f));

            Assert.True(scope.Union(one, two));

            Assert.True(scope.AreEqual(one, two));
            Assert.Equal(1, scope.CountRows(f));
            Assert.True(scope.Check(weight.Of(last.Of(1L)).Is(1L), kept.Of(last.Of(1L)).Is(2L), f.Of(two).Is(last.Of(1L))));
            Assert.False(scope.IsFaulted);
            scope.Engine.Context.CheckInvariants();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AConflictOverAValueThatHoldsAStaleIdFailsAsEgglogsPanic(bool inChild)
        {
            // (function weight (F) i64 :no-merge) (function f (E) F :no-merge) (set (weight (last 1)) 1) (set (weight
            // (last 1)) 5) (set (f (h 3)) (last 1)) (set (f (h 4)) (unstable-fn "h")) (union (h 3) (h 4)): the second
            // value of weight panics, "Illegal merge attempted for function weight", and so does the union for f. The
            // union stands, and each row keeps its first value.
            var graph = new EGraph();
            var (x1, _, h) = Define(graph);
            var weight = graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var f = graph.DefineFunction<Pred, UnstableFn<long, Pred>>("f");
            var last = graph.DefineFunction<long, UnstableFn<long, Pred>>("last");
            var (scope, _) = OpenWhereAValueHoldsAStaleId(graph, x1, h, last, inChild);
            var (three, four) = (scope.Make(h.Of(3L)), scope.Make(h.Of(4L)));
            scope.Assume(weight.Of(last.Of(1L)).Is(1L));
            scope.Assume(f.Of(three).Is(last.Of(1L)), f.Of(four).Is(UnstableFn.Of<long, Pred>(h)));

            var write = Assert.Throws<RuleEvaluationException>(() => scope.Assume(weight.Of(last.Of(1L)).Is(5L)));
            var union = Assert.Throws<RuleEvaluationException>(() => scope.Union(three, four));

            Assert.Equal("Illegal merge attempted for function weight", write.Message);
            Assert.Equal("Illegal merge attempted for function f", union.Message);
            Assert.True(scope.AreEqual(three, four));
            Assert.Equal(1, scope.CountRows(f));
            Assert.True(scope.Check(weight.Of(last.Of(1L)).Is(1L), f.Of(four).Is(last.Of(1L))));
            Assert.False(scope.IsFaulted);
            scope.Engine.Context.CheckInvariants();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RowsMeetThroughTheValuesOfTheirOwnSortTheirKeysHold(bool inChild)
        {
            // (sort T) (constructor mk (X) T) (constructor h2 (T T) E) (sort FT (UnstableFn (T) E)) (constructor nest
            // (FT T) E) (function weight (FT) i64 :no-merge) (set (weight (unstable-fn "nest" (unstable-fn "h2" (mk
            // (x1))))) 1) (set (weight (unstable-fn "nest" (unstable-fn "h2" (mk (x2))))) 2) (union (x1) (x2)): mk's
            // congruence makes the inner values one, then the outer ones, and the command panics, "Illegal merge
            // attempted for function weight". The union stands, with the row of 1.
            var graph = new EGraph();
            var (x1, x2, _) = Define(graph);
            graph.DefineSort<NodeList>("T");
            var mk = graph.DefineConstructor<Node, NodeList>("mk");
            var h2 = graph.DefineConstructor<NodeList, NodeList, Pred>("h2");
            graph.Values.RegisterFn<NodeList, Pred>();
            var nest = graph.DefineConstructor<UnstableFn<NodeList, Pred>, NodeList, Pred>("nest");
            var weight = graph.DefineFunction<UnstableFn<NodeList, Pred>, long>("weight");
            var root = graph.Root;
            var (a, b) = (root.Make(mk.Of(x1.Of())), root.Make(mk.Of(x2.Of())));
            root.Assume(weight.Of(Nested(a)).Is(1L), weight.Of(Nested(b)).Is(2L));

            var scope = Open(graph, inChild);
            var conflict = Assert.Throws<FactConflictException>(() => scope.Union(scope.Make(x1.Of()), scope.Make(x2.Of())));

            Assert.Equal(1L, conflict.StoredValue);
            Assert.Equal(2L, conflict.NewValue);
            Assert.False(scope.IsFaulted);
            Assert.True(scope.AreEqual(a, b));
            Assert.Equal(1, scope.CountRows(weight));
            Assert.Equal(1L, scope.Get(weight.Of(Nested(b))));

            UnstableFn<NodeList, Pred> Nested(NodeList list) =>
                UnstableFn.Of<NodeList, Pred>(nest, UnstableFn.Of<NodeList, Pred>(h2, list));
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        public void RowsMeetAsTheRebuildsPassesMakeTheMapsTheirKeysHold(bool inChild, bool meet)
        {
            // (constructor Num (i64) X) (constructor G (X) X) (sort M (Map X i64)) (constructor h3 (M i64) E) (function
            // weight (F) i64 :no-merge) (Num 1) (Num 10) (Num 20) (G (Num 10)) (G (Num 20)), a row of 100 keyed by
            // (unstable-fn "h3" m), m being {(Num 1): 1, (G (Num 10)): 2, (G (Num 20)): 3}, and one of 200, then (union
            // (Num 1) (G (Num 20))) (union (Num 10) (Num 20)), one rule's action or two commands. m keeps 3 of its
            // first and last keys, and then 2, once G's congruence makes the third one with them. So its row meets that
            // of {(G (Num 10)): 2}, and egglog panics, keeping 100, but never that of {(G (Num 20)): 3}, and both
            // stand: ClassMapTests's rows of maps, each map in a function value.
            var graph = new EGraph();
            Define(graph);
            var num = graph.DefineConstructor<long, Node>("Num");
            var g = graph.DefineConstructor<Node, Node>("G");
            graph.Values.RegisterMap<Node, long>();
            var h3 = Primitives.UnstableFn<long, Pred>(graph.DefineConstructor<Map<Node, long>, long, Pred>("h3"));
            var weight = graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var root = graph.Root;
            foreach (var n in new[] { 1L, 10L, 20L })
                root.Make(num.Of(n));

            root.Make(g.Of(num.Of(10L)));
            root.Make(g.Of(num.Of(20L)));
            var empty = Primitives.MapEmpty<Node, long>().Of();
            var insert = Primitives.MapInsert<Node, long>();
            var m = insert.Of(insert.Of(insert.Of(empty, num.Of(1L), 1L), g.Of(num.Of(10L)), 2L), g.Of(num.Of(20L)), 3L);
            var other = meet ? insert.Of(empty, g.Of(num.Of(10L)), 2L) : insert.Of(empty, g.Of(num.Of(20L)), 3L);
            root.Assume(weight.Of(h3.Of(m)).Is(100L), weight.Of(h3.Of(other)).Is(200L));

            var scope = Open(graph, inChild);
            if (meet)
                Assert.Equal(100L, Assert.Throws<FactConflictException>(Merge).StoredValue);
            else
                Merge();

            Assert.False(scope.IsFaulted);
            Assert.True(scope.Check(num.Of(1L).Is(g.Of(num.Of(20L))), num.Of(10L).Is(num.Of(20L))));
            Assert.Equal(meet ? 1 : 2, scope.CountRows(weight));

            void Merge() => scope.Assume(num.Of(1L).Is(g.Of(num.Of(20L))), num.Of(10L).Is(num.Of(20L)));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void AWriteOfANewValueAfterAMergeOfItsBatchConflictsAsEgglogsNextCommand(bool inChild, bool formatted)
        {
            // (sort T) (constructor mk (X) T) (constructor h2 (T i64) E) (function weight (F) i64 :no-merge) (mk (x1))
            // (mk (x2)) (union (x1) (x2)) (set (weight (unstable-fn "h2" (mk (x1)))) 1) (set (weight (unstable-fn "h2"
            // (mk (x2)))) 2), the last three in one call: mk's congruence has made the two values one, so the last
            // command panics, "Illegal merge attempted for function weight", and the row of 1 stands. The outcome is
            // the same whether something named F's value of a T before the call, as Format does, or the call makes the
            // first one.
            var graph = new EGraph();
            var (x1, x2, _) = Define(graph);
            graph.DefineSort<NodeList>("T");
            var mk = graph.DefineConstructor<Node, NodeList>("mk");
            var h2 = graph.DefineConstructor<NodeList, long, Pred>("h2");
            var weight = graph.DefineFunction<UnstableFn<long, Pred>, long>("weight");
            var root = graph.Root;
            var (a, b) = (root.Make(mk.Of(x1.Of())), root.Make(mk.Of(x2.Of())));
            var (first, second) = (UnstableFn.Of<long, Pred>(h2, a), UnstableFn.Of<long, Pred>(h2, b));
            if (formatted)
                Assert.StartsWith("(unstable-fn \"h2\"", graph.Values.TypeOf<UnstableFn<long, Pred>>().Format(first), StringComparison.Ordinal);

            var scope = Open(graph, inChild);
            var conflict = Assert.Throws<FactConflictException>(() =>
                scope.Assume(x1.Of().Is(x2.Of()), weight.Of(first).Is(1L), weight.Of(second).Is(2L)));

            Assert.Equal(1L, conflict.StoredValue);
            Assert.Equal(2L, conflict.NewValue);
            Assert.False(scope.IsFaulted);
            Assert.True(scope.AreEqual(a, b));
            Assert.Equal(1, scope.CountRows(weight));
            Assert.Equal(1L, scope.Get(weight.Of(first)));
        }

        [Fact]
        public void AValueWrittenAfterAMergeOfItsBatchIsTheOneTheRebuildMakes()
        {
            // (sort T) (constructor hold (X i64) E) (function held () F :no-merge) (constructor wrap (F) T) (x2) (x1)
            // (set (held) (unstable-fn "hold" (x1))) (union (x1) (x2)) (wrap (unstable-fn "hold" (x2))), the last two
            // in one call: the union's rebuild makes the held value that of (x2), which the last command then finds and
            // mints no id for, so its term's class is T-3 in the serialized e-graph, after the classes 0 and 1 and the
            // value 2.
            var graph = new EGraph();
            var (x1, x2, _) = Define(graph);
            graph.DefineSort<NodeList>("T");
            var hold = graph.DefineConstructor<Node, long, Pred>("hold");
            var held = graph.DefineFunction<UnstableFn<long, Pred>>("held");
            var wrap = graph.DefineConstructor<UnstableFn<long, Pred>, NodeList>("wrap");
            var root = graph.Root;
            var (b, a) = (root.Make(x2.Of()), root.Make(x1.Of()));
            root.Assume(held.Of().Is(UnstableFn.Of<long, Pred>(hold, a)));

            root.Assume(x1.Of().Is(x2.Of()), Fact.Exists(wrap.Of(UnstableFn.Of<long, Pred>(hold, b))));

            Assert.True(root.Check(Fact.Exists(wrap.Of(held.Of()))));
            Assert.Equal("T-3", Assert.Single(root.Serialize().Nodes, n => n.Op == "wrap").Class);
        }

    }

}
