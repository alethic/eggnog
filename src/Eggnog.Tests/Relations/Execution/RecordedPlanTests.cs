using System;
using System.Collections.Generic;
using System.Linq;

using Xunit;

using static Eggnog.Relations.Tests.QueryTestUtil;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// The plan that a run records for a rule (<see cref="RuleReport.Plan"/>): the names of its tables and variables,
    /// egglog's stand-ins for those without one, in both plan kinds and the same in every mode, and no text at all when
    /// plans are not recorded. egglog has no test of a recorded plan.
    /// </summary>
    [Collection(ExecutorStressCollection.Name)]
    public class RecordedPlanTests
    {

        public static IEnumerable<object[]> ModesData => ExecutionTestUtil.Modes.Select(m => new object[] { m });

        /// <summary>
        /// egglog reports the same stages with the same names for <c>(rule ((edge x y) (path y z)) ((path x z)))</c>:
        /// <c>edge</c> with <c>x</c> at 0, then <c>edge</c> with <c>y</c> at 1 and <c>path</c> with <c>y</c> at 0, then
        /// <c>path</c> with <c>z</c> at 1.
        /// </summary>
        [Theory]
        [MemberData(nameof(ModesData))]
        public void ShowsTheNamesOfTablesAndVariables(string mode)
        {
            var db = ExecutionTestUtil.NewDatabase(mode);
            var edge = AddTable(db, "edge", [1, 2]);
            var path = AddTable(db, "path", [2, 3]);
            var plan = Recorded(db, q =>
            {
                var x = q.NewVariable("x");
                var y = q.NewVariable("y");
                var z = q.NewVariable("z");
                q.AddAtom(edge, [x, y]);
                q.AddAtom(path, [y, z]);
                return [x, z];
            });

            Assert.Equal(
            [
                "SinglePlan",
                "[0] FusedIntersect edge[c0] bind[c0->x]",
                "[1] Intersect y [edge.c1, path.c0]",
                "[2] FusedIntersect path[c1] bind[c1->z]",
            ], plan);
        }

        /// <summary>
        /// egglog writes <c>@R</c> or <c>@x</c> and the id's debug form (core-relations/src/free_join/plan.rs:298-312).
        /// </summary>
        [Theory]
        [MemberData(nameof(ModesData))]
        public void ShowsEgglogsStandInWhereThereIsNoName(string mode)
        {
            var db = ExecutionTestUtil.NewDatabase(mode);
            var node = AddTable(db, "node", [1, 2]);
            var unnamed = AddTable(db, null, [2, 3]);
            var plan = Recorded(db, q =>
            {
                var x = q.NewVariable();
                var y = q.NewVariable("y");
                var z = q.NewVariable();
                q.AddAtom(node, [x, y]);
                q.AddAtom(unnamed, [y, z]);
                return [x, z];
            });

            Assert.Equal(
            [
                "SinglePlan",
                "[0] FusedIntersect node[c0] bind[c0->@xVar(0)]",
                "[1] Intersect y [node.c1, @RAtomId(1).c0]",
                "[2] FusedIntersect @RAtomId(1)[c1] bind[c1->@xVar(2)]",
            ], plan);
        }

        /// <summary>
        /// The lines that no stage writes: the constraints checked before the join, and the check of an atom without
        /// variables.
        /// </summary>
        [Fact]
        public void ShowsTheTablesOfHeadersAndChecks()
        {
            var db = ExecutionTestUtil.NewDatabase("Serial");
            var edge = AddTable(db, "edge", [1, 2]);
            var node = AddTable(db, "node", [2, 3]);
            var plan = Recorded(db, q =>
            {
                var y = q.NewVariable("y");
                q.AddAtom(edge, [V(1), y]);
                q.AddAtom(node, [V(2), V(3)]);
                return [y];
            });

            Assert.Equal(
            [
                "SinglePlan",
                "header edge{c0 == 1}",
                "header node{c0 == 2, c1 == 3}",
                "exists node",
                "[0] FusedIntersect edge[c1] bind[c1->y]",
            ], plan);
        }

        /// <summary>
        /// egglog's report panics on a decomposed plan (core-relations/src/free_join/plan.rs:231-238).
        /// </summary>
        [Theory]
        [MemberData(nameof(ModesData))]
        public void ShowsTheNamesInADecomposedPlan(string mode)
        {
            var db = ExecutionTestUtil.NewDatabase(mode);
            var vw = AddTable(db, "vw", [1, 2]);
            var wx = AddTable(db, "wx", [2, 3]);
            var xy = AddTable(db, "xy", [3, 4]);
            var yz = AddTable(db, "yz", [4, 5]);
            var plan = Recorded(db, q =>
            {
                var v = q.NewVariable("v");
                var w = q.NewVariable("w");
                var x = q.NewVariable("x");
                var y = q.NewVariable("y");
                var z = q.NewVariable("z");
                q.AddAtom(vw, [v, w]);
                q.AddAtom(wx, [w, x]);
                q.AddAtom(xy, [x, y]);
                q.AddAtom(yz, [y, z]);
                return [v, z];
            });

            Assert.Equal(
            [
                "DecomposedPlan",
                "block 0 msg[x] val[v]",
                "[0] FusedIntersect vw[c0] bind[c0->v]",
                "[1] Intersect w [vw.c1, wx.c0]",
                "[2] Intersect x [wx.c1, xy.c0]",
                "block 1 msg[] val[x,z]",
                "[0] Mat m0 KeyOnly bind[c0->x] probe[wx[c1] key[0], xy[c0] key[0]]",
                "[1] Intersect y [xy.c1, yz.c0]",
                "[2] FusedIntersect yz[c1] bind[c1->z]",
                "result",
                "[0] Mat m1 Full bind[c0->x, c1->z]",
                "[1] Mat m0 Value[x] bind[c0->v]",
            ], plan);
        }

        /// <summary>
        /// With a table whose name alone is far larger than anything else a run allocates, only the run that records
        /// plans allocates that much. The serial and the parallel path each build the text, on the calling thread,
        /// whose allocations are counted.
        /// </summary>
        [Theory]
        [MemberData(nameof(ModesData))]
        public void NoTextIsBuiltUnlessPlansAreRecorded(string mode)
        {
            var name = new string('n', 1_000_000);
            var db = ExecutionTestUtil.NewDatabase(mode);
            var table = AddTable(db, name, [1, 2]);
            db.MergeAll();
            using var ruleSet = Rule(db, q =>
            {
                var x = q.NewVariable("x");
                q.AddAtom(table, [x, V(2)]);
                return [x];
            });

            long Allocated(ReportLevel level)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                db.RunRuleSet(ruleSet, level);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }

            var timeOnly = Allocated(ReportLevel.TimeOnly);
            var withPlan = Allocated(ReportLevel.WithPlan);
            Assert.True(timeOnly < name.Length, $"{timeOnly} bytes without plans");
            Assert.True(withPlan > name.Length, $"{withPlan} bytes with plans");
        }

        /// <summary>
        /// Adds a table of two key columns that holds <paramref name="row"/> after the next merge.
        /// </summary>
        static TableId AddTable(Database db, string? name, uint[] row)
        {
            var table = db.AddTable(Strict(2, 2), name: name);
            DatabaseTestUtil.Stage(db, table, row);
            return table;
        }

        /// <summary>
        /// Builds a rule set of one rule, named "rule", whose action reads the variables that <paramref name="query"/>
        /// returns.
        /// </summary>
        static RuleSet Rule(Database db, Func<RuleQueryBuilder, Variable[]> query)
        {
            var recorder = db.AddExternalFunction(ExecutionTestUtil.Recorder([]));
            var rules = db.NewRuleSet();
            var q = rules.NewRule();
            var output = query(q);
            var rule = q.Build();
            rule.CallExternal(recorder, output.Select(v => QueryEntry.Var(v)).ToArray());
            rule.Build("rule");
            return rules.Build();
        }

        /// <summary>
        /// Runs <see cref="Rule"/>'s rule set over the merged tables with plans recorded and gets the plan's lines.
        /// </summary>
        static string[] Recorded(Database db, Func<RuleQueryBuilder, Variable[]> query)
        {
            db.MergeAll();
            using var ruleSet = Rule(db, query);
            var report = Assert.Single(db.RunRuleSet(ruleSet, ReportLevel.WithPlan).RuleReports["rule"]);
            return PlanLines.Of(report.Plan!);
        }

    }

}
