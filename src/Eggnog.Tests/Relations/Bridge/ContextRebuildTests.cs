using System;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// The rebuilds a context's runs and flushes trigger: a run's first rebuild pass reuses the run's timestamp, as
    /// egglog's rebuild after a run does, a flush's rebuild runs at the next epoch, and a child rebuilds only the
    /// containers its own unions reach, in its container layers.
    /// </summary>
    public class ContextRebuildTests
    {

        /// <summary>
        /// The physical row a context sees for a key, timestamp included.
        /// </summary>
        static uint[] Row(EGraphContext context, FunctionId function, params Value[] key)
        {
            var info = context.Owner.GetFunctionInfo(function);
            var keys = new uint[key.Length];
            for (var i = 0; i < key.Length; i++)
                keys[i] = key[i].Rep;

            var row = new uint[info.Math.TableColumns];
            Assert.True(context.Context.TryGetRow(info.Table, keys, row), $"no row of {info.Name} for [{string.Join(", ", keys)}]");
            return row;
        }

        static uint Stamp(EGraphContext context, FunctionId function, params Value[] key) => Row(context, function, key)[context.Owner.GetFunctionInfo(function).Math.TimestampColumn];

        [Fact]
        public void TheRunsFirstPassReusesItsTimestamp()
        {
            var g = new ContextGraph();
            var rule = g.UnionEdges();
            var a = g.Root.FreshId();
            var b = g.Root.FreshId();
            g.Root.Freeze();

            using var child = g.Root.CreateChild();
            g.Assert(child, g.Edge, a, b);
            child.FlushUpdates();

            var t = g.EGraph.NextTimestamp;
            var report = child.RunRules(rule);
            Assert.True(report.Changed);
            Assert.True(report.RebuildChanged);
            Assert.Equal(2, report.RebuildPasses);

            // The rewrite of the child's own row is stamped with the run's T, as egglog stamps it, and each pass then
            // advanced the clock.
            Assert.Equal(t, Stamp(child, g.Edge, a, a));
            Assert.Equal(t + 2, g.EGraph.NextTimestamp);
            child.CheckInvariants();
        }

        [Fact]
        public void AFlushRebuildsAtTheNextEpoch()
        {
            var g = new ContextGraph();
            var a = g.Root.FreshId();
            var b = g.Root.FreshId();
            g.Root.Freeze();

            using var child = g.Root.CreateChild();
            g.Assert(child, g.Edge, a, b);
            child.FlushUpdates();
            var t = g.EGraph.NextTimestamp;
            Assert.Equal(t - 1, Stamp(child, g.Edge, a, b));

            // The union merges at t, the clock advances, and the rebuild's first pass rewrites edge(a, b) at t + 1.
            child.StageUnion(a, b);
            Assert.True(child.FlushUpdates());
            Assert.Equal(t + 1, Stamp(child, g.Edge, a, a));
            Assert.Equal(t + 3, g.EGraph.NextTimestamp);
            child.CheckInvariants();

            // The same at the root through the egglog API: merge at s, rebuild at s + 1.
            var g2 = new ContextGraph();
            var c = g2.EGraph.FreshId();
            var d = g2.EGraph.FreshId();
            g2.EGraph.AddValues([(g2.Edge, [c, d, g2.Unit])]);
            var s = g2.EGraph.NextTimestamp;
            BridgeTestUtil.Union(g2.EGraph, c, d);
            Assert.Equal(s + 1, Stamp(g2.Root, g2.Edge, c, c));
            Assert.Equal(s + 3, g2.EGraph.NextTimestamp);
        }

        /// <summary>
        /// A child rebuilds only the containers its own unions reach, in its container layers: a union of ids no
        /// container holds rebuilds none, one of an id a container holds rebuilds the child's copy of it, and the
        /// child's database refuses egglog's container rebuild either way; the root rebuilds its own.
        /// </summary>
        [Fact]
        public void AChildRebuildsOnlyTheContainersItsUnionsReach()
        {
            var g = new ContextGraph();
            g.EGraph.RegisterContainerType<VecContainer>();
            var k = g.Root.FreshId();
            var w = g.Root.FreshId();
            var container = g.EGraph.GetContainerValue(new VecContainer(w.Rep));
            var a = g.Root.FreshId();
            var b = g.Root.FreshId();
            g.EGraph.AddValues([(g.Mark, [container, g.Unit])]);
            g.Root.Freeze();

            using var child = g.Root.CreateChild();
            g.Assert(child, g.Edge, a, b);
            VecContainer.TryRebuildCalls = 0;
            child.StageUnion(a, b);
            child.FlushUpdates();
            Assert.Equal(0, VecContainer.TryRebuildCalls);
            Assert.Equal(a, child.Find(b));
            Assert.Throws<InvalidOperationException>(() => child.Context.Database.RebuildContainers(g.EGraph.UnionFindTable));
            Assert.True(child.Context.ContainerLayers!.IsEmpty);
            child.CheckInvariants();

            // w loses to k: the child rebuilds its copy of [w], and the root keeps its own.
            using var holder = g.Root.CreateChild();
            VecContainer.TryRebuildCalls = 0;
            holder.StageUnion(k, w);
            holder.FlushUpdates();
            Assert.True(VecContainer.TryRebuildCalls > 0);
            var env = g.EGraph.ContainerValues.GetEnvironment<VecContainer>();
            Assert.True(ContainerView.Of(holder.Context.Database).TryGetContainer(env, container.Rep, out var rebuilt));
            Assert.Equal(new VecContainer(k.Rep), rebuilt);
            Assert.True(env.TryGetContainer(container.Rep, out var original));
            Assert.Equal(new VecContainer(w.Rep), original);
            holder.CheckInvariants();

            // The root does rebuild its containers when an element loses a union.
            var g2 = new ContextGraph();
            g2.EGraph.RegisterContainerType<VecContainer>();
            var x = g2.Root.FreshId();
            var y = g2.Root.FreshId();
            g2.EGraph.GetContainerValue(new VecContainer(y.Rep));
            VecContainer.TryRebuildCalls = 0;
            BridgeTestUtil.Union(g2.EGraph, x, y);
            Assert.True(VecContainer.TryRebuildCalls > 0);
        }

        /// <summary>
        /// <see cref="EGraphContext.EnsureClean"/> flushes and rebuilds; at the root it rebuilds only when the
        /// union-find grew since the last rebuild, so writes staged at the root stay pending into the next run and
        /// merge there, as in egglog. The child's parent is frozen, so the root's part runs at the root of a fresh
        /// graph that runs the commands before the child again.
        /// </summary>
        [Fact]
        public void EnsureCleanFlushesAndKeepsRootStagingPending()
        {
            var g = new ContextGraph();
            var a = g.Root.FreshId();
            var b = g.Root.FreshId();
            g.Assert(g.Root, g.Edge, a, b);
            g.Root.Freeze();

            using var child = g.Root.CreateChild();
            g.Assert(child, g.Mark, a);
            child.EnsureClean();
            Assert.True(child.IsClean);
            Assert.Equal([$"{a.Rep} {b.Rep}"], ContextGraph.Keys(child, g.Edge));
            Assert.Equal([$"{a.Rep}"], ContextGraph.Keys(child, g.Mark));
            Assert.Empty(ContextGraph.Keys(g.Root, g.Mark));

            // Raw root staging stays pending through EnsureClean, and merges in the next run.
            var g2 = new ContextGraph();
            var c = g2.Root.FreshId();
            var d = g2.Root.FreshId();
            g2.Assert(g2.Root, g2.Edge, c, d);
            g2.Root.FlushUpdates();
            var edge = new TableAction(g2.EGraph, g2.Edge);
            g2.EGraph.WithExecutionState(state =>
            {
                edge.Insert(state, [d.Rep, c.Rep, g2.Unit.Rep]);
                return 0;
            });
            var clock = g2.EGraph.NextTimestamp;
            g2.Root.EnsureClean();
            Assert.Equal(clock, g2.EGraph.NextTimestamp);
            Assert.Null(g2.Root.LookupId(g2.Edge, [d, c]));
            g2.Root.RunRules(g2.EdgeToPath());
            Assert.Equal(g2.Unit, g2.Root.LookupId(g2.Edge, [d, c]));
        }

    }

}
