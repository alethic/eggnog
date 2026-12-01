using System;
using System.Collections.Generic;
using System.Linq;

using Xunit;

using static Eggnog.Relations.Tests.BridgeTestUtil;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Subsumption and deletion by rules in a child, through <see cref="EGraphRuleBuilder"/>: what the child's later
    /// rules match after it subsumes or deletes, and what its ancestors, siblings and descendants see. A subsume is a
    /// sticky value change, which a union that rewrites the row keeps, and a delete from a shared table a retraction; a
    /// child, whose parent is frozen, may make either, and both stay its own.
    /// </summary>
    public class ChildSubsumeAndDeleteTests
    {

        /// <summary>
        /// The name of the rule <see cref="Live"/> builds.
        /// </summary>
        const string LiveRule = "live";

        /// <summary>
        /// Builds the e-graph: <c>f(i64) -&gt; id</c> (a constructor that can subsume), <c>seen(i64)</c> (a relation
        /// with a unit output), and <c>f(1)</c> and <c>f(2)</c> added at the root.
        /// </summary>
        static (EGraph EGraph, FunctionId F, FunctionId Seen, ColumnTy I64, ColumnTy UnitType, Value Unit) Setup()
        {
            var egraph = NewEGraph();
            var i64 = IntType(egraph);
            var unitType = ColumnTy.Base(egraph.BaseValues.RegisterType<UnitCodec, ValueTuple>());
            var unit = egraph.BaseValues.Get<UnitCodec, ValueTuple>(default);
            var f = Constructor(egraph, "f", true, i64);
            var seen = egraph.AddTable(new FunctionConfig
            {
                Schema = [i64, unitType],
                Default = DefaultVal.Const(unit),
                Merge = MergeFn.AssertEq,
                Name = "seen",
            });
            egraph.Root.AddTerm(f, [Int(egraph, 1)]);
            egraph.Root.AddTerm(f, [Int(egraph, 2)]);
            return (egraph, f, seen, i64, unitType, unit);
        }

        /// <summary>
        /// <c>f(k) -&gt; _</c>, not subsumed <c>=&gt; seen(k)</c>: a naive rule, so each run matches every live row of
        /// <c>f</c> again and its match count is the number of rows that are not subsumed.
        /// </summary>
        static EGraphRuleId Live(EGraph egraph, FunctionId f, FunctionId seen, ColumnTy i64, ColumnTy unitType, Value unit)
        {
            var rb = egraph.NewRule(LiveRule, false);
            var k = rb.NewVar(i64);
            rb.QueryTable(f, [k, rb.NewVar(ColumnTy.Id)], false);
            rb.Set(seen, [k, RuleEntry.Const(unit, unitType)]);
            return rb.Build();
        }

        /// <summary>
        /// <c>=&gt; (subsume (f 1))</c>.
        /// </summary>
        static EGraphRuleId SubsumeOne(EGraph egraph, FunctionId f) => Subsume(egraph, f, 1);

        /// <summary>
        /// <c>=&gt; (subsume (f key))</c>.
        /// </summary>
        static EGraphRuleId Subsume(EGraph egraph, FunctionId f, long key)
        {
            var rb = egraph.NewRule($"subsume f({key})", true);
            rb.Subsume(f, [egraph.BaseValueConstant<Int64Codec, long>(key)]);
            return rb.Build();
        }

        /// <summary>
        /// <c>=&gt; (delete (f 1))</c>.
        /// </summary>
        static EGraphRuleId DeleteOne(EGraph egraph, FunctionId f)
        {
            var rb = egraph.NewRule("delete f(1)", true);
            rb.Remove(f, [egraph.BaseValueConstant<Int64Codec, long>(1)]);
            return rb.Build();
        }

        /// <summary>
        /// The keys of <c>f</c>'s rows that <paramref name="context"/> sees, with <c>" (s)"</c> for subsumed ones.
        /// </summary>
        static string[] FRows(EGraph egraph, EGraphContext context, FunctionId f)
        {
            var rows = new List<string>();
            context.ForEach(f, row => rows.Add($"{Unint(egraph, row.Values[0])}{(row.Subsumed ? " (s)" : "")}"));
            rows.Sort(StringComparer.Ordinal);
            return rows.ToArray();
        }

        /// <summary>
        /// The keys of <c>seen</c> that <paramref name="context"/> sees.
        /// </summary>
        static long[] Seen(EGraph egraph, EGraphContext context, FunctionId seen)
        {
            var keys = new List<long>();
            context.ForEach(seen, row => keys.Add(Unint(egraph, row.Values[0])));
            keys.Sort();
            return keys.ToArray();
        }

        /// <summary>
        /// The terms <paramref name="context"/>'s extraction gives for the class of <paramref name="value"/>, rendered
        /// and sorted: its variants, as egglog's <c>(extract x 2)</c> lists them, which are the class's rows of
        /// <c>f</c> that are not subsumed.
        /// </summary>
        static string[] Variants(EGraph egraph, FunctionId f, EGraphContext context, Value value)
        {
            var schema = new ExtractionSchema(egraph);
            var sort = new EqSort("E");
            schema.Declare(f, new FunctionSignature { Inputs = [new BaseSort<Int64Codec, long>("i64")], Output = sort, IsConstructor = true });
            return Extractor.CreateOnDemand(schema, context).ExtractVariantTerms(sort, value, 2)
                .Select(term => term.ToString())
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        /// <summary>
        /// A child's subsumption hides the row from the child's later rules and its grandchild's, not from its parent
        /// or a sibling. The parent is frozen, so its rules run at the root of a fresh graph that runs the commands
        /// before the child again.
        /// </summary>
        [Fact]
        public void AChildsLaterRulesDoNotMatchARowItSubsumedAndItsParentStillDoes()
        {
            var (egraph, f, seen, i64, unitType, unit) = Setup();
            var live = Live(egraph, f, seen, i64, unitType, unit);
            var subsume = SubsumeOne(egraph, f);
            var root = egraph.Root;
            root.Freeze();

            using var child = root.CreateChild();
            Assert.Equal(2, child.RunRules(live).RuleSetReport.NumMatches(LiveRule));
            child.RunRules(subsume);
            Assert.Equal(["1 (s)", "2"], FRows(egraph, child, f));
            Assert.Equal(1, child.RunRules(live).RuleSetReport.NumMatches(LiveRule));

            // A rule over every row, subsumed or not, still finds the subsumed row in the child.
            var any = egraph.NewRule("any", false);
            any.QueryTable(f, [any.NewVar(i64), any.NewVar(ColumnTy.Id)], null);
            var anyRule = any.Build();
            Assert.Equal(2, child.RunRules(anyRule).RuleSetReport.NumMatches("any"));

            // The subsumption is the child's: the parent's row is not subsumed and its rules still match it.
            Assert.Equal(["1", "2"], FRows(egraph, root, f));
            var replay = Setup();
            var replayLive = Live(replay.EGraph, replay.F, replay.Seen, replay.I64, replay.UnitType, replay.Unit);
            SubsumeOne(replay.EGraph, replay.F);
            Assert.Equal(2, replay.EGraph.Root.RunRules(replayLive).RuleSetReport.NumMatches(LiveRule));
            Assert.Equal([1L, 2L], Seen(replay.EGraph, replay.EGraph.Root, replay.Seen));

            // A grandchild of the frozen child inherits its subsumption, and a sibling does not see it.
            child.Freeze();
            using var grandchild = child.CreateChild();
            Assert.Equal(["1 (s)", "2"], FRows(egraph, grandchild, f));
            Assert.Equal(1, grandchild.RunRules(live).RuleSetReport.NumMatches(LiveRule));
            using var sibling = root.CreateChild();
            Assert.Equal(2, sibling.RunRules(live).RuleSetReport.NumMatches(LiveRule));
            child.CheckInvariants();
            grandchild.CheckInvariants();
            root.CheckInvariants();
        }

        [Fact]
        public void ASemiNaiveRuleInAChildDoesNotDeriveFromARowSubsumedBeforeItsFirstRun()
        {
            var (egraph, f, seen, i64, unitType, unit) = Setup();
            var rb = egraph.NewRule("live-seminaive", true);
            var k = rb.NewVar(i64);
            rb.QueryTable(f, [k, rb.NewVar(ColumnTy.Id)], false);
            rb.Set(seen, [k, RuleEntry.Const(unit, unitType)]);
            var live = rb.Build();
            var subsume = SubsumeOne(egraph, f);
            egraph.Root.Freeze();

            using var child = egraph.Root.CreateChild();
            child.RunRules(subsume);
            child.RunRules(live);
            Assert.Equal([2L], Seen(egraph, child, seen));
            Assert.Empty(Seen(egraph, egraph.Root, seen));
        }

        /// <summary>
        /// A child subsumes a row of its frozen root, then unions the row's output class into the other row's, so that
        /// its rebuild rewrites the row: the rewritten row stays subsumed, as in egglog, whose native rebuild writes
        /// the row it puts in the old one's place with the old row's subsumption cell, which the union-find's
        /// <c>Canonicalizer</c> copies with the rest of the row (egglog-bridge/src/lib.rs:626-682,
        /// core-relations/src/table/rebuild.rs:120-269 and core-relations/src/uf/mod.rs:74-186, at 5e655cae); when that
        /// row meets another with its key, the merged row is subsumed if either was
        /// (egglog-bridge/src/lib.rs:1080-1086). egglog's tests/term-encoding-subsume-rebuild-bug.egg checks the same
        /// for a row whose key a union rewrites. The child's rules do not match the row and its extraction skips it, as
        /// at a writable root that subsumes and unions alike; the frozen root's row is neither subsumed nor rewritten.
        /// </summary>
        [Fact]
        public void AChildsSubsumptionSurvivesItsOwnUnionThatRewritesTheRow()
        {
            var (egraph, f, seen, i64, unitType, unit) = Setup();
            var live = Live(egraph, f, seen, i64, unitType, unit);
            var root = egraph.Root;
            var one = root.LookupId(f, [Int(egraph, 1)])!.Value;
            var two = root.LookupId(f, [Int(egraph, 2)])!.Value;
            var (winner, loser, loserKey) = one.Rep < two.Rep ? (one, two, 2L) : (two, one, 1L);
            var winnerKey = 3 - loserKey;
            var subsume = Subsume(egraph, f, loserKey);
            root.Freeze();

            // The child subsumes the loser's row, and its union's rebuild rewrites that row to the winner.
            using var child = root.CreateChild();
            child.RunRules(subsume);
            child.StageUnion(one, two);
            child.EnsureClean();
            Assert.Equal(winner, child.LookupId(f, [Int(egraph, loserKey)]));
            Assert.Equal(new[] { $"{loserKey} (s)", $"{winnerKey}" }.Order(StringComparer.Ordinal), FRows(egraph, child, f));
            Assert.Equal(1, child.RunRules(live).RuleSetReport.NumMatches(LiveRule));
            Assert.Equal([winnerKey], Seen(egraph, child, seen));
            Assert.Equal([$"(f {winnerKey})"], Variants(egraph, f, child, winner));
            child.CheckInvariants();

            // A writable root that subsumes and unions alike, from the same commands, ends the same.
            var replay = Setup();
            var replayRoot = replay.EGraph.Root;
            Assert.Equal(one, replayRoot.LookupId(replay.F, [Int(replay.EGraph, 1)]));
            Assert.Equal(two, replayRoot.LookupId(replay.F, [Int(replay.EGraph, 2)]));
            var replayLive = Live(replay.EGraph, replay.F, replay.Seen, replay.I64, replay.UnitType, replay.Unit);
            replayRoot.RunRules(Subsume(replay.EGraph, replay.F, loserKey));
            replayRoot.StageUnion(one, two);
            replayRoot.EnsureClean();
            Assert.Equal(winner, replayRoot.LookupId(replay.F, [Int(replay.EGraph, loserKey)]));
            Assert.Equal(FRows(egraph, child, f), FRows(replay.EGraph, replayRoot, replay.F));
            Assert.Equal(1, replayRoot.RunRules(replayLive).RuleSetReport.NumMatches(LiveRule));
            Assert.Equal(Seen(egraph, child, seen), Seen(replay.EGraph, replayRoot, replay.Seen));
            Assert.Equal(Variants(egraph, f, child, winner), Variants(replay.EGraph, replay.F, replayRoot, winner));
            replayRoot.CheckInvariants();

            // The frozen root's row is neither subsumed nor rewritten.
            Assert.Equal(["1", "2"], FRows(egraph, root, f));
            Assert.Equal(loser, root.LookupId(f, [Int(egraph, loserKey)]));
            Assert.Equal([$"(f {loserKey})"], Variants(egraph, f, root, loser));
        }

        [Fact]
        public void ARuleDeleteInAChildOfAFrozenRootStaysHiddenFromTheChildAndAGrandchild()
        {
            var (egraph, f, seen, i64, unitType, unit) = Setup();
            var live = Live(egraph, f, seen, i64, unitType, unit);
            var delete = DeleteOne(egraph, f);
            var root = egraph.Root;
            root.Freeze();

            using var child = root.CreateChild();
            child.RunRules(delete);
            Assert.False(child.IsFaulted);
            Assert.Equal(["2"], FRows(egraph, child, f));
            Assert.False(child.ContainsKey(f, [Int(egraph, 1)]));
            Assert.Equal(1, child.RunRules(live).RuleSetReport.NumMatches(LiveRule));
            Assert.Equal([2L], Seen(egraph, child, seen));

            // A grandchild of the frozen child reads through its hide: neither its reads nor its rules find the deleted
            // row.
            child.Freeze();
            using var grandchild = child.CreateChild();
            Assert.Equal(["2"], FRows(egraph, grandchild, f));
            Assert.False(grandchild.ContainsKey(f, [Int(egraph, 1)]));
            var rb = egraph.NewRule("any", false);
            rb.QueryTable(f, [rb.NewVar(i64), rb.NewVar(ColumnTy.Id)], null);
            Assert.Equal(1, grandchild.RunRules(rb.Build()).RuleSetReport.NumMatches("any"));

            // The root still has the row.
            Assert.Equal(["1", "2"], FRows(egraph, root, f));
            Assert.True(root.ContainsKey(f, [Int(egraph, 1)]));
            child.CheckInvariants();
            grandchild.CheckInvariants();
        }

    }

}
