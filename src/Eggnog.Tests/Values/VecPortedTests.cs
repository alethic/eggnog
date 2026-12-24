using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Values
{

    /// <summary>
    /// Vectors, ported from egglog's <c>tests/vec.egg</c> at 5e655cae: its vectors of values (lines 1-28 and 64-65),
    /// and its vectors of classes and function values (lines 30-62 and 67-82), whose push blocks run in push levels of
    /// the root.
    /// </summary>
    public sealed class VecPortedTests
    {

        /// <summary>
        /// tests/vec.egg, lines 1-28 and 64-65: the <c>vec-*</c> primitives over <c>(Vec i64)</c>.
        /// </summary>
        [Fact]
        public void VectorsOfValues()
        {
            var graph = new EGraph();

            // (sort IVec (Vec i64))
            Assert.Equal("Vec<i64>", graph.Values.RegisterVec<long>().Name);
            var of = Primitives.VecOf<long>();
            var root = graph.Root;

            // (check (= (vec-of 1 2) (vec-push (vec-push (vec-empty) 1) 2)))
            var push = Primitives.VecPush<long>();
            Assert.True(root.Check(of.Of(1L, 2L).Is(push.Of(push.Of(Primitives.VecEmpty<long>().Of(), 1L), 2L))));

            // (check (= (vec-append (vec-of 1 2) (vec-of 3 4)) (vec-of 1 2 3 4)))
            Assert.True(root.Check(Primitives.VecAppend<long>().Of(of.Of(1L, 2L), of.Of(3L, 4L)).Is(of.Of(1L, 2L, 3L, 4L))));

            // (check (= (vec-pop (vec-of 1 2 3)) (vec-of 1 2))) and the regression of line 13
            var pop = Primitives.VecPop<long>();
            Assert.True(root.Check(pop.Of(of.Of(1L, 2L, 3L)).Is(of.Of(1L, 2L))));
            Assert.True(root.Check(of.Of(1L, 2L).Is(pop.Of(of.Of(1L, 2L, 3L)))));

            // (check (vec-not-contains (vec-of 1 2 3) 4)) (check (vec-contains (vec-of 1 2 3) 2))
            Assert.True(root.Check(Primitives.VecNotContains<long>().Of(of.Of(1L, 2L, 3L), 4L).Is(true)));
            Assert.True(root.Check(Primitives.VecContains<long>().Of(of.Of(1L, 2L, 3L), 2L).Is(true)));

            // (check (= (vec-length (vec-of 1 2 3)) 3)) (check (= (vec-get (vec-of 1 2 3) 1) 2))
            Assert.True(root.Check(Primitives.VecLength<long>().Of(of.Of(1L, 2L, 3L)).Is(3L)));
            Assert.True(root.Check(Primitives.VecGet<long>().Of(of.Of(1L, 2L, 3L), 1L).Is(2L)));

            // (check (= (vec-set (vec-of 1 2 3) 1 4) (vec-of 1 4 3)))
            Assert.True(root.Check(Primitives.VecSet<long>().Of(of.Of(1L, 2L, 3L), 1L, 4L).Is(of.Of(1L, 4L, 3L))));

            // (check (= (vec-range 5) (vec-of 0 1 2 3 4)))
            Assert.True(root.Check(Primitives.VecRange.Of(5L).Is(of.Of(0L, 1L, 2L, 3L, 4L))));
        }

        /// <summary>
        /// tests/vec.egg, lines 30-62 and 67-82, on one graph, each push a level of the root: vectors of classes,
        /// rebuilt by a union in a push, unioned by <c>vec-union</c> in a second and by a merge of <c>vec-union</c> in
        /// a third, <c>vec-union</c> failing on vectors of two lengths between them; then a constructor mapped over a
        /// vector in a push, and a function mapped after its pop, which drops the elements it has no row for. Each pop
        /// puts back the vectors and classes apart, and the snapshot's sizes hold at the end: <c>a</c>, <c>b</c>,
        /// <c>xToY</c> and <c>y</c> 1, <c>ff</c> 0.
        /// </summary>
        [Fact]
        public void ItsPushBlocksRunAtTheRoot()
        {
            // (sort X) (sort VX (Vec X)) (constructor a () X) (constructor b () X)
            var graph = new EGraph();
            graph.DefineSort<Node>("X");
            graph.Values.RegisterVec<Node>();
            var a = graph.DefineConstructor<Node>("a");
            var b = graph.DefineConstructor<Node>("b");
            var of = Primitives.VecOf<Node>();
            var union = Primitives.VecUnion<Node>();
            var root = graph.Root;

            // (let $p (vec-of (a))) (let $q (vec-of (b))) (check (!= $p $q))
            var p = graph.DefineFunction<Vec<Node>>("p");
            var q = graph.DefineFunction<Vec<Node>>("q");
            root.Assume(p.Of().Is(of.Of(a.Of())), q.Of().Is(of.Of(b.Of())));
            Assert.False(root.Check(p.Of().Is(q.Of())));

            // (push) (union (a) (b)) (check (= $p $q)) (pop)
            graph.Push();
            root.Union(root.Make(a.Of()), root.Make(b.Of()));
            Assert.True(root.Check(p.Of().Is(q.Of())));
            graph.Pop();
            Apart();

            // (push) (vec-union $p $q) (check (= $p $q)) (check (= (a) (b))) (pop)
            graph.Push();
            root.Assume(Fact.Exists(union.Of(p.Of(), q.Of())));
            Assert.True(root.Check(p.Of().Is(q.Of())));
            Assert.True(root.Check(a.Of().Is(b.Of())));
            graph.Pop();
            Apart();

            // (fail (vec-union (vec-of (a)) (vec-of (b) (a))))
            Assert.Throws<RuleEvaluationException>(() => root.Assume(Fact.Exists(union.Of(of.Of(a.Of()), of.Of(b.Of(), a.Of())))));
            Assert.False(root.IsFaulted);
            Apart();

            // (function ff () VX :merge (vec-union old new)) (push) (set (ff) $p) (set (ff) $q) (check (= $p $q))
            // (check (= (a) (b))) (pop)
            var ff = graph.DefineFunction<Vec<Node>>("ff", FunctionMerge.Expression<Vec<Node>>((old, @new) => union.Of(old, @new)));
            graph.Push();
            root.Assume(ff.Of().Is(p.Of()));
            root.Assume(ff.Of().Is(q.Of()));
            Assert.True(root.Check(p.Of().Is(q.Of())));
            Assert.True(root.Check(a.Of().Is(b.Of())));
            graph.Pop();
            Apart();
            Assert.Equal(0, root.CountRows(ff));

            // (sort Y) (sort VY (Vec Y)) (sort XY (UnstableFn (X) Y)) (constructor y (X) Y)
            graph.DefineSort<NodeList>("Y");
            graph.Values.RegisterVec<NodeList>();
            graph.Values.RegisterFn<Node, NodeList>();
            var y = graph.DefineConstructor<Node, NodeList>("y");
            var map = Primitives.UnstableVecMap<Node, NodeList>();
            var ys = Primitives.VecOf<NodeList>();

            // (push) (let $mapped (unstable-vec-map (unstable-fn "y") (vec-of (a) (b))))
            // (check (= $mapped (vec-of (y (a)) (y (b))))) (pop)
            graph.Push();
            var mapped = graph.DefineFunction<Vec<NodeList>>("mapped");
            root.Assume(mapped.Of().Is(map.Of(Primitives.UnstableFn<Node, NodeList>(y).Of(), of.Of(a.Of(), b.Of()))));
            Assert.True(root.Check(mapped.Of().Is(ys.Of(y.Of(a.Of()), y.Of(b.Of())))));
            Assert.Equal(2, root.CountRows(y));
            graph.Pop();
            Assert.Equal(0, root.CountRows(y));

            // (function xToY (X) Y :no-merge) (set (xToY (a)) (y (a)))
            // (let $mapped (unstable-vec-map (unstable-fn "xToY") (vec-of (a)))), under the name the pop freed,
            // (check (= $mapped (vec-of (y (a)))))
            var xToY = graph.DefineFunction<Node, NodeList>("xToY");
            root.Assume(xToY.Of(a.Of()).Is(y.Of(a.Of())));
            mapped = graph.DefineFunction<Vec<NodeList>>("mapped");
            var viaFunction = Primitives.UnstableFn<Node, NodeList>(xToY);
            root.Assume(mapped.Of().Is(map.Of(viaFunction.Of(), of.Of(a.Of()))));
            Assert.True(root.Check(mapped.Of().Is(ys.Of(y.Of(a.Of())))));

            // (check (= (unstable-vec-map (unstable-fn "xToY") (vec-of (a) (b))) (vec-of (y (a)))))
            Assert.True(root.Check(map.Of(viaFunction.Of(), of.Of(a.Of(), b.Of())).Is(ys.Of(y.Of(a.Of())))));

            // The snapshot's sizes: a 1, b 1, ff 0, xToY 1, y 1.
            Assert.Equal(new long[] { 1, 1, 0, 1, 1 }, new[] { root.CountRows(a), root.CountRows(b), root.CountRows(ff), root.CountRows(xToY), root.CountRows(y) });
            root.Engine.Context.CheckInvariants();

            void Apart()
            {
                Assert.False(root.Check(p.Of().Is(q.Of())));
                Assert.False(root.Check(a.Of().Is(b.Of())));
            }
        }

    }

}
