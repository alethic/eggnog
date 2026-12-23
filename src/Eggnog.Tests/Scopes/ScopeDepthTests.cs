using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Scopes
{

    /// <summary>
    /// A scope tree has no depth limit, as egglog's stack of pushes has none: chains far deeper than the 32 and 64
    /// layers a machine word holds write, run, read, extract, rebuild containers of classes, freeze and dispose at
    /// every level, and need no more stack than a shallow chain; and so do a hundred push levels of the root, popped
    /// level by level.
    /// </summary>
    public sealed class ScopeDepthTests
    {

        /// <summary>
        /// Probe deep_push.egg, which egglog at 5e655cae runs clean: <c>(datatype N (Z) (S N))</c>,
        /// <c>(sort NS (Set N))</c>, <c>(function ns (i64) NS :no-merge)</c>, <c>(relation seen (i64))</c> and the rule
        /// <c>((seen x) (&lt; x 1000)) ((seen (+ x 1000)))</c>; then 100 nested pushes, push <c>d</c> making
        /// <c>$td = (S $t(d-1))</c>, asserting <c>(seen d)</c>, setting <c>(ns d)</c> to <c>(set-of $td $t(d-10))</c> from
        /// 10 on, running once and checking <c>(seen d+1000)</c>. At the bottom <c>(union $t50 $t60)</c> makes the sets
        /// of <c>ns</c> 60 to 100 one element and <c>$t100</c> extract as 50 <c>S</c>s, and <c>(union $t20 $t30)</c> does
        /// the same from 30 on and makes it 20; <c>seen</c> has 200 rows. Popping undoes it all level by level, down to
        /// an empty root. Each push freezes the scope it copies and goes on in a child of it.
        /// </summary>
        [Fact]
        public void AHundredNestedScopesBehaveAsAHundredNestedPushes()
        {
            const int Depth = 100;
            var graph = new EGraph();
            graph.DefineSort<Node>("N");
            var z = graph.DefineConstructor<Node>("Z");
            var s = graph.DefineConstructor<Node, Node>("S");
            graph.Values.RegisterSet<Node>();
            var ns = graph.DefineFunction<long, Set<Node>>("ns");
            var seen = graph.DefineRelation<long>("seen");
            var rules = graph.DefineRuleset("rules");
            rules.DefineRule("lift", r =>
            {
                var x = r.Var<long>("x");
                r.When(seen.Of(x));
                r.Where(x, x => x < 1000);
                r.Then(seen.Of(Int64Primitives.Add.Of(x, 1000L)));
            });
            var length = Primitives.SetLength<Node>();
            var setOf = Primitives.SetOf<Node>();

            var scopes = new List<Scope> { graph.Root };
            var terms = new List<Node> { graph.Root.Make(z.Of()) };
            for (var d = 1; d <= Depth; d++)
            {
                scopes[^1].Freeze();
                var scope = scopes[^1].CreateChild();
                scopes.Add(scope);
                terms.Add(scope.Make(s.Of(terms[d - 1])));
                scope.Assume(seen.Of((long)d));
                if (d >= 10)
                    scope.Assume(ns.Of((long)d).Is(setOf.Of(terms[d], terms[d - 10])));

                scope.Run(Schedule.Repeat(1, rules));
                Assert.True(scope.Check(seen.Of(d + 1000L)), $"depth {d}");
                Assert.False(scope.Check(seen.Of(d + 1001L)), $"depth {d}");
            }

            var deepest = scopes[^1];
            Assert.Equal(2 * Depth, deepest.CountRows(seen));
            Assert.True(deepest.Check(length.Of(ns.Of(70L)).Is(2L)));
            Assert.Equal(Nested(Depth), deepest.Extract(terms[Depth]).ToString());

            // A union at the bottom rebuilds the sets of classes the ancestors made.
            deepest.Union(terms[50], terms[60]);
            deepest.Run(Schedule.Repeat(1, rules));
            Assert.True(deepest.AreEqual(terms[55], terms[65]));
            Assert.True(deepest.Check(length.Of(ns.Of(70L)).Is(1L)));
            Assert.True(deepest.Check(length.Of(ns.Of(60L)).Is(1L)));
            Assert.True(deepest.Check(length.Of(ns.Of(59L)).Is(2L)));
            Assert.Equal(Nested(50), deepest.Extract(terms[Depth]).ToString());

            // The probe's second union, at the bottom too.
            Assert.True(deepest.Union(terms[20], terms[30]));
            Assert.True(deepest.AreEqual(terms[25], terms[35]));
            Assert.True(deepest.Check(length.Of(ns.Of(30L)).Is(1L)));
            Assert.True(deepest.Check(length.Of(ns.Of(29L)).Is(2L)));
            Assert.True(deepest.Check(length.Of(ns.Of(10L)).Is(2L)));
            Assert.Equal(Nested(20), deepest.Extract(terms[Depth]).ToString());
            Assert.Equal(2 * Depth, deepest.CountRows(seen));

            // Popping: each level is back to what it held, down to the root.
            for (var d = Depth; d >= 1; d--)
            {
                scopes[d].Dispose();
                Assert.True(scopes[d].IsDisposed);
                Assert.Empty(scopes[d - 1].Children);
                if (d == 51)
                {
                    Assert.Equal(2 * 50, scopes[50].CountRows(seen));
                    Assert.False(scopes[50].AreEqual(terms[40], terms[50]));
                }
            }

            Assert.False(graph.Root.Check(seen.Of(1L)));
            Assert.Equal(0, graph.Root.CountRows(seen));
            Assert.Equal(0, graph.Root.CountRows(ns));
        }

        /// <summary>
        /// Probe deep_push.egg as egglog runs it, its 100 pushes push levels of the root, each with an origin one
        /// deeper: the program of <see cref="AHundredNestedScopesBehaveAsAHundredNestedPushes"/>, with the same rows,
        /// sets and extractions at the bottom, and each pop puts back what its level's push found, level by level, down
        /// to the root as the first push found it, on its first origin.
        /// </summary>
        [Fact]
        public void AHundredNestedPushesOfTheRootPopBackLevelByLevel()
        {
            const int Depth = 100;
            var graph = new EGraph();
            graph.DefineSort<Node>("N");
            var z = graph.DefineConstructor<Node>("Z");
            var s = graph.DefineConstructor<Node, Node>("S");
            graph.Values.RegisterSet<Node>();
            var ns = graph.DefineFunction<long, Set<Node>>("ns");
            var seen = graph.DefineRelation<long>("seen");
            var rules = graph.DefineRuleset("rules");
            rules.DefineRule("lift", r =>
            {
                var x = r.Var<long>("x");
                r.When(seen.Of(x));
                r.Where(x, x => x < 1000);
                r.Then(seen.Of(Int64Primitives.Add.Of(x, 1000L)));
            });
            var length = Primitives.SetLength<Node>();
            var setOf = Primitives.SetOf<Node>();

            var root = graph.Root;
            var terms = new List<Node> { root.Make(z.Of()) };
            for (var d = 1; d <= Depth; d++)
            {
                graph.Push();
                Assert.Equal(d, root.CurrentLevel?.Depth);
                Assert.Equal(d, root.Origin.Depth);
                terms.Add(root.Make(s.Of(terms[d - 1])));
                root.Assume(seen.Of((long)d));
                if (d >= 10)
                    root.Assume(ns.Of((long)d).Is(setOf.Of(terms[d], terms[d - 10])));

                root.Run(Schedule.Repeat(1, rules));
                Assert.True(root.Check(seen.Of(d + 1000L)), $"depth {d}");
                Assert.False(root.Check(seen.Of(d + 1001L)), $"depth {d}");
            }

            Assert.Equal(2 * Depth, root.CountRows(seen));
            Assert.True(root.Check(length.Of(ns.Of(70L)).Is(2L)));
            Assert.Equal(Nested(Depth), root.Extract(terms[Depth]).ToString());

            // A union at the bottom rebuilds the sets of classes the levels above made.
            root.Union(terms[50], terms[60]);
            root.Run(Schedule.Repeat(1, rules));
            Assert.True(root.AreEqual(terms[55], terms[65]));
            Assert.True(root.Check(length.Of(ns.Of(70L)).Is(1L)));
            Assert.True(root.Check(length.Of(ns.Of(60L)).Is(1L)));
            Assert.True(root.Check(length.Of(ns.Of(59L)).Is(2L)));
            Assert.Equal(Nested(50), root.Extract(terms[Depth]).ToString());

            // The probe's second union, at the bottom too.
            Assert.True(root.Union(terms[20], terms[30]));
            Assert.True(root.AreEqual(terms[25], terms[35]));
            Assert.True(root.Check(length.Of(ns.Of(30L)).Is(1L)));
            Assert.True(root.Check(length.Of(ns.Of(29L)).Is(2L)));
            Assert.True(root.Check(length.Of(ns.Of(10L)).Is(2L)));
            Assert.Equal(Nested(20), root.Extract(terms[Depth]).ToString());
            Assert.Equal(2 * Depth, root.CountRows(seen));

            // Popping: each level is back to what its push found, down to the root.
            for (var d = Depth; d >= 1; d--)
            {
                graph.Pop();
                Assert.Equal(d - 1, root.CurrentLevel?.Depth ?? 0);
                Assert.Equal(2 * (d - 1), root.CountRows(seen));
                Assert.Equal(d - 1, root.CountRows(s));
                if (d == 51)
                {
                    Assert.False(root.AreEqual(terms[40], terms[50]));
                    Assert.True(root.Check(length.Of(ns.Of(50L)).Is(2L)));
                    Assert.Equal(Nested(50), root.Extract(terms[50]).ToString());
                }
            }

            Assert.Same(graph.RootOrigin, root.Origin);
            Assert.False(root.Check(seen.Of(1L)));
            Assert.Equal(0, root.CountRows(seen));
            Assert.Equal(0, root.CountRows(ns));
            Assert.Equal(1, root.CountRows(z));
            root.Engine.Context.CheckInvariants();
        }

        /// <summary>
        /// A run three hundred levels down, past the layers a frame entry's layer byte holds, joins rows of the deepest
        /// level with rows of levels near the root, through dense and sparse refinements alike.
        /// </summary>
        [Fact]
        public void ARunThreeHundredLevelsDownJoinsRowsOfEveryLevel()
        {
            const int Depth = 300;
            var graph = new EGraph();
            var edge = graph.DefineRelation<long, long>("edge");
            var path = graph.DefineRelation<long, long>("path");
            var rules = graph.DefineRuleset("rules");
            rules.DefineRule("base", r =>
            {
                var x = r.Var<long>("x");
                var y = r.Var<long>("y");
                r.When(edge.Of(x, y));
                r.Then(path.Of(x, y));
            });
            rules.DefineRule("step", r =>
            {
                var x = r.Var<long>("x");
                var y = r.Var<long>("y");
                var w = r.Var<long>("w");
                r.When(path.Of(x, y), edge.Of(y, w));
                r.Then(path.Of(x, w));
            });

            // Level d adds the edge d-1 → d, so the chain's edges are spread over every layer of the deepest view.
            var scope = graph.Root;
            for (var d = 1; d <= Depth; d++)
            {
                scope.Freeze();
                scope = scope.CreateChild();
                if (d % 10 == 0 || d > Depth - 3)
                    scope.Assume(edge.Of(d - 10L, (long)d));
            }

            var report = scope.Run(Schedule.Saturate(rules));
            Assert.True(report.Saturated);
            var edges = Enumerable.Range(1, Depth).Count(d => d % 10 == 0 || d > Depth - 3);
            Assert.Equal(edges, scope.CountRows(edge));
            Assert.True(scope.Check(path.Of(0L, 300L)));
            Assert.True(scope.Check(path.Of(280L, 300L)));
            Assert.True(scope.Check(path.Of(288L, 298L)));
            Assert.False(scope.Check(path.Of(0L, 299L)));
            Assert.False(scope.Parent!.Check(path.Of(0L, 300L)));

            for (var up = scope; up.Parent is { } parent; up = parent)
                up.Dispose();

            Assert.Empty(graph.Root.Children);
            Assert.Equal(0, graph.Root.CountRows(path));
        }

        /// <summary>
        /// Every walk over the levels of a chain is a loop, so depth costs no stack: on a thread with a 256 KB stack,
        /// which a recursion per level overflowed below 350 levels, a chain of 600 scopes is built, written at the root
        /// and at every 50th level, each level frozen before its child is created, run and read at the bottom and
        /// disposed from the top, which the release of the deepest scope then carries up the whole chain.
        /// </summary>
        [Fact]
        public void ADeepChainNeedsNoMoreStackThanAShallowOne() => OnASmallStack(() =>
        {
            const int Depth = 600;
            var graph = new EGraph();
            var fact = graph.DefineRelation<long>("fact");
            var copy = graph.DefineRelation<long>("copy");
            var rules = graph.DefineRuleset("rules");
            rules.DefineRule("copy", r =>
            {
                var x = r.Var<long>("x");
                r.When(fact.Of(x));
                r.Then(copy.Of(x));
            });

            graph.Root.Assume(fact.Of(-1L));
            var scopes = new List<Scope> { graph.Root };
            for (var d = 1; d <= Depth; d++)
            {
                scopes[^1].Freeze();
                scopes.Add(scopes[^1].CreateChild());
                if (d % 50 == 0)
                    scopes[^1].Assume(fact.Of((long)d));
            }

            var deepest = scopes[^1];
            Assert.Equal(Depth / 50 + 1, deepest.CountRows(fact));
            deepest.Run(Schedule.Saturate(rules));
            Assert.Equal(Depth / 50 + 1, deepest.CountRows(copy));
            Assert.Equal(0, scopes[^2].CountRows(copy));

            deepest.Assume(fact.Of(-2L));
            Assert.True(deepest.Check(fact.Of(-1L)));
            Assert.Equal(Depth / 50 + 2, deepest.CountRows(fact));

            for (var d = 1; d < Depth; d++)
                scopes[d].Dispose();

            Assert.False(scopes[1].IsReleased);
            deepest.Dispose();
            Assert.True(scopes.Skip(1).All(scope => scope.IsReleased));
            Assert.Empty(graph.Root.Children);
        });

        /// <summary>
        /// Runs <paramref name="body"/> on a thread with a 256 KB stack and rethrows what it throws.
        /// </summary>
        static void OnASmallStack(Action body)
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    body();
                }
                catch (Exception e)
                {
                    failure = e;
                }
            }, 256 * 1024);
            thread.Start();
            thread.Join();
            if (failure is not null)
                ExceptionDispatchInfo.Capture(failure).Throw();
        }

        /// <summary>
        /// The term of <paramref name="depth"/> <c>S</c>s around <c>Z</c>, as extraction prints it.
        /// </summary>
        static string Nested(int depth) => string.Concat(Enumerable.Repeat("(S ", depth)) + "(Z)" + new string(')', depth);

    }

}
