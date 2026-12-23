using System.Collections.Generic;
using System.Linq;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Rules
{

    /// <summary>
    /// Plans across a pop of the root. A rule is planned at its first run, on the statistics of that run, and keeps its
    /// plan; a pop forgets the plan of a rule that had none at the push, so a rule first planned inside the level is
    /// planned again at its next run after the pop, on the statistics then, as egglog's pop puts back the rule's copy
    /// from the push, whose cached plan is the push's (egglog-bridge/src/lib.rs:966-972, 1404-1409). The graphs record
    /// their plans (<see cref="EGraphOptions.RecordPlans"/>).
    /// </summary>
    public sealed class PopReplanningTests
    {

        /// <summary>
        /// A rule of four edges, defined and not run, first runs inside a push level over edges that fan out, and
        /// after the pop over edges that fan in, which rank an edge's columns the other way. After the pop its plan
        /// is the one a graph that never pushed builds over the edges that fan in, as inside the level it was the one
        /// such a graph builds over the edges that fan out, and the paths are the transitive closure of the edges
        /// written after the pop.
        /// </summary>
        [Fact]
        public void ARuleFirstPlannedInsideALevelIsPlannedAgainOnTheStatisticsAfterItsPop()
        {
            var t = Paths(out var four);
            t.Graph.Push();
            Assume(t, FanOut());
            var inside = t.Root.Run(Schedule.Saturate(t.Rules)).Rules[four].Plan;
            t.Graph.Pop();
            Assume(t, FanIn());
            var after = t.Root.Run(Schedule.Saturate(t.Rules)).Rules[four].Plan;

            Assert.NotNull(after);
            Assert.Equal(PlanOf(FanOut()), inside);
            Assert.Equal(PlanOf(FanIn()), after);
            Assert.NotEqual(inside, after);
            var closure = Closure(FanIn());
            Assert.Equal(closure.Count, t.Root.CountRows(t.Path));
            Assert.All(closure, path => Assert.True(t.Root.Check(t.Path.Of(path.From, path.To))));
        }

        /// <summary>
        /// Defines the transitive closure of <see cref="ScopeTheory.Edge"/> into <see cref="ScopeTheory.Path"/> in a
        /// graph that records plans, with a third rule, of four edges: <c>edge(x, y), edge(y, z), edge(z, w), edge(w,
        /// v) → path(x, v)</c>. Its tree decomposition splits the chain at <c>z</c> into two bags, of <c>x</c>,
        /// <c>y</c>, <c>z</c> and of <c>z</c>, <c>w</c>, <c>v</c>, and takes first the end whose column is the more
        /// unique, so the plan's first block is that end's bag: <c>v</c>'s, in the edges' targets, when the edges fan
        /// out, and <c>x</c>'s, in their sources, when they fan in.
        /// </summary>
        /// <param name="four">The rule of four edges.</param>
        /// <returns>The theory.</returns>
        static ScopeTheory Paths(out Rule four)
        {
            var t = new ScopeTheory(new EGraphOptions { RecordPlans = true });
            t.DefinePaths();
            four = t.Rules.DefineRule("four", r =>
            {
                var (x, y, z) = r.Vars<long, long, long>("x", "y", "z");
                var (w, v) = r.Vars<long, long>("w", "v");
                r.When(t.Edge.Of(x, y), t.Edge.Of(y, z), t.Edge.Of(z, w), t.Edge.Of(w, v));
                r.Then(t.Path.Of(x, v));
            });
            return t;
        }

        /// <summary>
        /// Gets the plan of the rule of four edges in a graph that never pushed, run over <paramref name="edges"/>.
        /// </summary>
        /// <param name="edges">The edges.</param>
        /// <returns>The plan.</returns>
        static string? PlanOf(IReadOnlyList<(long From, long To)> edges)
        {
            var t = Paths(out var four);
            Assume(t, edges);
            return t.Root.Run(Schedule.Saturate(t.Rules)).Rules[four].Plan;
        }

        /// <summary>
        /// Writes the edges at the root.
        /// </summary>
        /// <param name="t">The theory.</param>
        /// <param name="edges">The edges.</param>
        static void Assume(ScopeTheory t, IReadOnlyList<(long From, long To)> edges)
        {
            var facts = new Fact[edges.Count];
            for (var i = 0; i < edges.Count; i++)
                facts[i] = t.Edge.Of(edges[i].From, edges[i].To);

            t.Root.Assume(facts);
        }

        /// <summary>
        /// A chain <c>0 → 1 → 2 → 3</c> whose end fans out to <c>10</c> to <c>29</c>: an edge's source is the less
        /// unique column, its target the more.
        /// </summary>
        /// <returns>The edges.</returns>
        static List<(long From, long To)> FanOut()
        {
            var edges = new List<(long From, long To)> { (0, 1), (1, 2), (2, 3) };
            for (var i = 10L; i < 30; i++)
                edges.Add((3, i));

            return edges;
        }

        /// <summary>
        /// <c>10</c> to <c>29</c> fanning in to the start of a chain <c>0 → 1 → 2 → 3</c>: an edge's source is the more
        /// unique column, its target the less.
        /// </summary>
        /// <returns>The edges.</returns>
        static List<(long From, long To)> FanIn()
        {
            var edges = new List<(long From, long To)>();
            for (var i = 10L; i < 30; i++)
                edges.Add((i, 0));

            edges.AddRange([(0, 1), (1, 2), (2, 3)]);
            return edges;
        }

        /// <summary>
        /// Computes the transitive closure of the edges.
        /// </summary>
        /// <param name="edges">The edges.</param>
        /// <returns>The pairs joined by a path.</returns>
        static HashSet<(long From, long To)> Closure(IReadOnlyList<(long From, long To)> edges)
        {
            var closure = new HashSet<(long From, long To)>(edges);
            var grew = true;
            while (grew)
            {
                grew = false;
                foreach (var (from, middle) in closure.ToArray())
                    foreach (var edge in edges.Where(edge => edge.From == middle))
                        grew |= closure.Add((from, edge.To));
            }

            return closure;
        }

    }

}
