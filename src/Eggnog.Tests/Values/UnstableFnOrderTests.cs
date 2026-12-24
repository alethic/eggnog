using System;
using System.Collections.Generic;
using System.Linq;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Values
{

    /// <summary>
    /// How a graph orders function values: by the cells it minted for them, as egglog orders its function values by
    /// their containers' ids, the earlier first, whatever their functions' names; so a pop of the root, which gives
    /// back the cells its level minted, leaves them in the order of a graph that never pushed, though a target the
    /// level resolved keeps its id (<see cref="FnTargets"/>). A value the graph never interned has no cell and comes
    /// after every one that has, and two such values compare by hash code.
    /// </summary>
    public sealed class UnstableFnOrderTests
    {

        /// <summary>
        /// Makes the function value of a new primitive named <c>p</c> that adds <paramref name="addend"/>.
        /// </summary>
        static UnstableFn<long, long> OfPrimitive(long addend) =>
            UnstableFn.Of<long, long>(Primitive.Create<long, long>("p", x => x + addend));

        /// <summary>
        /// Asserts that a graph orders <paramref name="first"/> before <paramref name="second"/>, whose cells it minted
        /// in that order: by the column type's order and by that of sets, multisets and maps of them, in the root's
        /// rows and in a query's matches, in the rows of their sets, and in a set of the two, whose <c>set-get</c>
        /// reads its elements in cell order (src/sort/set.rs:122).
        /// </summary>
        static void AssertOrdered(UnstableFnOrderTheory t, UnstableFn<long, long> first, UnstableFn<long, long> second)
        {
            Assert.True(t.Type.Compare(first, second) < 0);
            Assert.True(t.Type.Compare(second, first) > 0);
            Assert.True(t.SetType.Compare(Set.Of([first]), Set.Of([second])) < 0);
            Assert.True(t.MultiSetType.Compare(MultiSet.Of([first]), MultiSet.Of([second])) < 0);
            Assert.True(t.KeyMapType.Compare(Map.Of((first, 0L)), Map.Of((second, 0L))) < 0);
            Assert.True(t.ValueMapType.Compare(Map.Of((0L, first)), Map.Of((0L, second))) < 0);
            Assert.Equal(new[] { first, second }, t.Listed());
            Assert.Equal(new[] { first, second }, t.Matched());
            Assert.Equal(new[] { Set.Of([first]), Set.Of([second]) }, t.ListedSets());
            Assert.Equal(first, t.SetGet(0L, first, second));
            Assert.Equal(second, t.SetGet(1L, first, second));
        }

        /// <summary>
        /// Two primitives of one name, or a function and a primitive of one name: a graph that writes the second's
        /// value inside a level it pops, where it resolves the second's target before the first's, orders the two
        /// values after the pop as a graph that never pushed does, the first's first, since after the pop, as in that
        /// graph, it writes the first's value first and so mints its cell first.
        /// </summary>
        /// <param name="table">Whether the first value is of the graph's function <c>p</c>, not of a primitive.</param>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void FunctionValuesOfOneNameOrderAfterAPopAsInAGraphThatNeverPushed(bool table)
        {
            var primitive = OfPrimitive(1L);
            var second = OfPrimitive(2L);
            var pushed = new UnstableFnOrderTheory();
            var plain = new UnstableFnOrderTheory();
            UnstableFn<long, long> First(UnstableFnOrderTheory t) => table ? UnstableFn.Of<long, long>(t.Table) : primitive;

            pushed.Graph.Push();
            pushed.Hold(second);
            pushed.HoldSets(second);
            pushed.Graph.Pop();

            foreach (var t in new[] { pushed, plain })
            {
                t.Hold(First(t), second);
                t.HoldSets(First(t), second);
                AssertOrdered(t, First(t), second);
            }
        }

        /// <summary>
        /// The pop of the inner of two levels, inside which the graph resolved the second's target before the first's,
        /// leaves function values of two primitives of one name in the order of a graph that pushed only the outer
        /// level, the first's first, as it mints the first's cell first; the outer level's pop then takes their rows.
        /// </summary>
        [Fact]
        public void APopOfTheInnerOfTwoLevelsOrdersFunctionValuesOfOneNameAsAGraphWithOnlyTheOuterLevel()
        {
            var first = OfPrimitive(1L);
            var second = OfPrimitive(2L);
            var pushed = new UnstableFnOrderTheory();
            var plain = new UnstableFnOrderTheory();

            pushed.Graph.Push();
            pushed.Graph.Push();
            pushed.Hold(second);
            pushed.HoldSets(second);
            pushed.Graph.Pop();
            plain.Graph.Push();

            foreach (var t in new[] { pushed, plain })
            {
                t.Hold(first, second);
                t.HoldSets(first, second);
                AssertOrdered(t, first, second);
                t.Graph.Pop();
                Assert.Empty(t.Listed());
                Assert.Empty(t.ListedSets());
            }
        }

        /// <summary>
        /// With no push, function values made in an order unlike their names' order are in the order they were made:
        /// Zeta's, made first, then Alpha's. The order is egglog's at 5e655cae running the program that the comments
        /// below write out, which prints <c>(unstable-fn "Zeta")</c> for <c>(set-get $s 0)</c> and <c>(unstable-fn
        /// "Alpha")</c> for <c>(set-get $s 1)</c>, extracts <c>(Hold $s)</c> as <c>(Hold (set-of (unstable-fn "Zeta")
        /// (unstable-fn "Alpha")))</c>, and gives Zeta's for <c>ordering-min</c> and Alpha's for <c>ordering-max</c>.
        /// The rows of <c>held</c> list in that order, though it was written Alpha's first, which egglog's
        /// <c>print-function</c>, in the table's order, lists first.
        /// </summary>
        [Fact]
        public void FunctionValuesOrderAsTheGraphMadeThemNotByName()
        {
            // (datatype Math (Num i64) (Zeta Math) (Alpha Math))
            // (sort MathFn (UnstableFn (Math) Math)) (sort MathFns (Set MathFn))
            // (constructor Hold (MathFns) Math) (relation held (MathFn))
            var graph = new EGraph();
            graph.DefineSort<Node>("Math");
            graph.DefineConstructor<long, Node>("Num");
            var zeta = graph.DefineConstructor<Node, Node>("Zeta");
            var alpha = graph.DefineConstructor<Node, Node>("Alpha");
            var type = graph.Values.RegisterFn<Node, Node>();
            var sets = graph.Values.RegisterSet<UnstableFn<Node, Node>>();
            var multisets = graph.Values.RegisterMultiSet<UnstableFn<Node, Node>>();
            var maps = graph.Values.RegisterMap<UnstableFn<Node, Node>, long>();
            var hold = graph.DefineConstructor<Set<UnstableFn<Node, Node>>, Node>("Hold");
            var held = graph.DefineRelation<UnstableFn<Node, Node>>("held");
            var z = graph.DefineFunction<UnstableFn<Node, Node>>("z");
            var a = graph.DefineFunction<UnstableFn<Node, Node>>("a");
            var s = graph.DefineFunction<Set<UnstableFn<Node, Node>>>("s");
            var root = graph.Root;

            // (let $z (unstable-fn "Zeta")) (let $a (unstable-fn "Alpha")) (held $a) (held $z)
            // (let $s (set-of $a $z))
            root.Assume(z.Of().Is(Primitives.UnstableFn<Node, Node>(zeta).Of()));
            root.Assume(a.Of().Is(Primitives.UnstableFn<Node, Node>(alpha).Of()));
            root.Assume(held.Of(a.Of()));
            root.Assume(held.Of(z.Of()));
            root.Assume(s.Of().Is(Primitives.SetOf<UnstableFn<Node, Node>>().Of(a.Of(), z.Of())));
            var zs = root.Get(z.Of());
            var alphas = root.Get(a.Of());

            // (extract (set-get $s 0)) (extract (set-get $s 1)) (extract (Hold $s))
            Assert.Equal(zs, root.Get(Primitives.SetGet<UnstableFn<Node, Node>>().Of(s.Of(), 0L)));
            Assert.Equal(alphas, root.Get(Primitives.SetGet<UnstableFn<Node, Node>>().Of(s.Of(), 1L)));
            Assert.Equal("(Hold (set-of (unstable-fn \"Zeta\") (unstable-fn \"Alpha\")))", root.Extract(root.Make(hold.Of(s.Of()))).ToString());

            // (extract (ordering-min $a $z)) (extract (ordering-max $a $z))
            Assert.Equal(zs, root.Get(Primitives.OrderingMin<UnstableFn<Node, Node>>().Of(a.Of(), z.Of())));
            Assert.Equal(alphas, root.Get(Primitives.OrderingMax<UnstableFn<Node, Node>>().Of(a.Of(), z.Of())));

            // The graph's order agrees: the column type's, that of sets, multisets and maps of them, and the rows'.
            Assert.True(type.Compare(zs, alphas) < 0);
            Assert.True(type.Compare(alphas, zs) > 0);
            Assert.True(sets.Compare(Set.Of([zs]), Set.Of([alphas])) < 0);
            Assert.True(sets.Compare(Set.Of([zs, alphas]), Set.Of([alphas])) < 0);
            Assert.True(multisets.Compare(MultiSet.Of([alphas, zs]), MultiSet.Of([alphas, alphas])) < 0);
            Assert.True(maps.Compare(Map.Of((zs, 1L)), Map.Of((alphas, 0L))) < 0);
            Assert.Equal(new object[] { zs, alphas }, root.Rows(held).Select(row => row.Keys[0]));
        }

        /// <summary>
        /// Values the graph never interned compare as the cell rule has it, and comparing them interns nothing: one
        /// comes after an interned value, though its function's name comes first; two that are equal compare equal;
        /// and two that differ compare by hash code, each the other's opposite.
        /// </summary>
        [Fact]
        public void FunctionValuesTheGraphNeverInternedComeAfterTheInternedAndCompareByHashCode()
        {
            var graph = new EGraph();
            var type = graph.Values.RegisterFn<long, long>();
            var held = graph.DefineRelation<UnstableFn<long, long>>("held");
            var root = graph.Root;
            var interned = UnstableFn.Of<long, long>(Primitive.Create<long, long>("zeta", x => x));
            root.Assume(held.Of(interned));
            var count = graph.Values.InternedCount;

            var alpha = Primitive.Create<long, long>("alpha", x => x);
            var fresh = UnstableFn.Of<long, long>(alpha);
            var twin = UnstableFn.Of<long, long>(alpha);
            var other = UnstableFn.Of<long, long>(Int64Primitives.Add, 3L);
            Assert.True(type.Compare(interned, fresh) < 0);
            Assert.True(type.Compare(fresh, interned) > 0);
            Assert.Equal(0, type.Compare(fresh, twin));
            Assert.Equal(Math.Sign(fresh.GetHashCode().CompareTo(other.GetHashCode())), Math.Sign(type.Compare(fresh, other)));
            Assert.Equal(-Math.Sign(type.Compare(fresh, other)), Math.Sign(type.Compare(other, fresh)));

            Assert.Equal(count, graph.Values.InternedCount);
            Assert.False(type.TryEncodeExisting(fresh, root.ContainerView, out _));
            Assert.False(type.TryEncodeExisting(other, root.ContainerView, out _));
        }

        /// <summary>
        /// The column type's order takes no scope and reads the root's cells: in a child, a function value of classes
        /// that the child made in its own containers has none there, so it comes after one the root interned, and two
        /// such compare by hash code, while the child's rows sort all of them by the cells the child holds.
        /// </summary>
        [Fact]
        public void InAChildFunctionValuesOfClassesItMadeCompareAsNeverInternedWhileItsRowsSortThemByItsCells()
        {
            var graph = new EGraph();
            graph.DefineSort<Node>("Math");
            var num = graph.DefineConstructor<long, Node>("Num");
            var mid = graph.DefineConstructor<Node, Node, Node>("Mid");
            var type = graph.Values.RegisterFn<Node, Node>();
            var held = graph.DefineRelation<UnstableFn<Node, Node>>("held");
            var root = graph.Root;
            var rooted = UnstableFn.Of<Node, Node>(mid, root.Make(num.Of(0L)));
            var low = root.Make(num.Of(1L));
            var high = root.Make(num.Of(2L));
            root.Assume(held.Of(rooted));
            root.Freeze();

            // The child makes first the value of the later class, so that its cells' order is not its classes'.
            var child = root.CreateChild();
            var first = UnstableFn.Of<Node, Node>(mid, high);
            var second = UnstableFn.Of<Node, Node>(mid, low);
            child.Assume(held.Of(first));
            child.Assume(held.Of(second));
            Assert.False(type.TryEncodeExisting(first, root.ContainerView, out _));
            Assert.False(type.TryEncodeExisting(second, root.ContainerView, out _));

            Assert.True(type.Compare(rooted, first) < 0);
            Assert.True(type.Compare(second, rooted) > 0);
            Assert.Equal(0, type.Compare(first, UnstableFn.Of<Node, Node>(mid, high)));
            Assert.Equal(Math.Sign(first.GetHashCode().CompareTo(second.GetHashCode())), Math.Sign(type.Compare(first, second)));
            Assert.Equal(-Math.Sign(type.Compare(first, second)), Math.Sign(type.Compare(second, first)));

            UnstableFn<Node, Node>[] values = [rooted, first, second];
            var cells = new uint[values.Length];
            for (var i = 0; i < values.Length; i++)
                Assert.True(type.TryEncodeExisting(values[i], child.ContainerView, out cells[i]));

            Array.Sort(cells, values);
            Assert.Equal(values, child.Rows(held).Select(row => (UnstableFn<Node, Node>)row.Keys[0]));
            Assert.False(type.TryEncodeExisting(first, root.ContainerView, out _));
        }

        /// <summary>
        /// A primitive that compares function values in a rule of a child reads the root's cells, as a host's call
        /// does, and nothing asserts that it should have read the child's: a value of classes that the child made in
        /// its own containers compares as one never interned, after one the root interned, and two such by hash code.
        /// </summary>
        [Fact]
        public void APrimitiveInAChildsRuleComparesFunctionValuesByTheRootsCells()
        {
            using var asserts = new Relations.Tests.DebugAssertScope();
            var graph = new EGraph();
            graph.DefineSort<Node>("Math");
            var num = graph.DefineConstructor<long, Node>("Num");
            var mid = graph.DefineConstructor<Node, Node, Node>("Mid");
            var type = graph.Values.RegisterFn<Node, Node>();
            var held = graph.DefineRelation<UnstableFn<Node, Node>>("held");
            var orders = graph.DefineRelation<long>("orders");
            var seen = new List<(UnstableFn<Node, Node> X, UnstableFn<Node, Node> Y, int Order)>();
            var compare = Primitive.Create<UnstableFn<Node, Node>, UnstableFn<Node, Node>, long>("compare", (x, y) =>
            {
                var order = type.Compare(x, y);
                lock (seen)
                    seen.Add((x, y, order));

                return order;
            });
            var rules = graph.DefineRuleset("rules");
            rules.DefineRule("compare", r =>
            {
                var (f, h) = r.Vars<UnstableFn<Node, Node>, UnstableFn<Node, Node>>("f", "h");
                r.When(held.Of(f), held.Of(h));
                r.Then(orders.Of(compare.Of(f, h)));
            });
            var root = graph.Root;
            var rooted = UnstableFn.Of<Node, Node>(mid, root.Make(num.Of(0L)));
            var first = UnstableFn.Of<Node, Node>(mid, root.Make(num.Of(1L)));
            var second = UnstableFn.Of<Node, Node>(mid, root.Make(num.Of(2L)));
            root.Assume(held.Of(rooted));
            root.Freeze();
            var child = root.CreateChild();
            child.Assume(held.Of(first));
            child.Assume(held.Of(second));

            child.Run(rules);

            // The cell rule over the root's cells, which hold the root's value only.
            int Expected(UnstableFn<Node, Node> x, UnstableFn<Node, Node> y)
            {
                if (x.Equals(y))
                    return 0;

                if (x.Equals(rooted) || y.Equals(rooted))
                    return x.Equals(rooted) ? -1 : 1;

                return Math.Sign(x.GetHashCode().CompareTo(y.GetHashCode()));
            }

            Assert.Contains(seen, s => s.X.Equals(rooted) && s.Y.Equals(first));
            Assert.Contains(seen, s => s.X.Equals(first) && s.Y.Equals(second));
            foreach (var (x, y, order) in seen)
                Assert.Equal(Expected(x, y), Math.Sign(order));
        }

    }

}
