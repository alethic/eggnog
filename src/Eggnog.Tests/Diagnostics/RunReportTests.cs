using System;
using System.Globalization;
using System.Linq;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Diagnostics
{

    /// <summary>
    /// A run's report has the search, merge and rebuild times of each ruleset, and its text is egglog's: the
    /// <c>RunReport</c> of <c>egglog-reports/src/lib.rs</c> at 5e655cae (113-281).
    /// </summary>
    public sealed class RunReportTests
    {

        /// <summary>
        /// Every ruleset that ran has its own times, summed over its iterations, and the times of all add up to the
        /// run's, as egglog's <c>union</c> adds each iteration's under its ruleset's name (260-281). The ruleset whose
        /// rule unions nothing has no rebuild time.
        /// </summary>
        [Fact]
        public void EveryRulesetThatRanHasItsTimes()
        {
            var (t, copies, unions) = TwoRulesets();

            var report = t.Root.Run(Schedule.Saturate(copies, unions));

            Assert.Equal([copies, unions], report.Rulesets.Keys);
            Assert.All(report.Rulesets, entry => Assert.Same(entry.Key, entry.Value.Ruleset));
            AssertTheRulesetsAddUpToTheRun(report);
            Assert.Equal(TimeSpan.Zero, report.Rulesets[copies].RebuildTime);
            Assert.Equal(report.RebuildTime, report.Rulesets[unions].RebuildTime);
        }

        /// <summary>
        /// A step under a scheduler counts for its ruleset, the iteration of its queries and that of its actions both:
        /// egglog makes a report of each under the ruleset's name and adds them up (<c>src/scheduler.rs</c>, 255-269).
        /// So the ruleset's search time covers its rule's, which has the query's and the action's.
        /// </summary>
        [Fact]
        public void AStepUnderASchedulerCountsForItsRuleset()
        {
            var (t, _, unions) = TwoRulesets();
            var scheduler = t.Graph.AddScheduler(new FirstNScheduler(10));

            var report = t.Root.Run(Schedule.RunWith(scheduler, unions));

            Assert.Same(unions, Assert.Single(report.Rulesets).Key);
            AssertTheRulesetsAddUpToTheRun(report);
            Assert.True(report.Rulesets[unions].SearchTime >= Assert.Single(report.Rules).Value.SearchTime);
        }

        /// <summary>
        /// An iteration over several rulesets counts only in the run's totals: egglog runs a pair as a combined ruleset
        /// and has its times under that one's name, which the schedule does not have. A later iteration of one of them,
        /// to which nothing is new, counts for it with the zero times of an empty rule set, and nothing of the pair's.
        /// </summary>
        [Fact]
        public void AnIterationOverSeveralRulesetsCountsOnlyInTheTotals()
        {
            var (t, copies, unions) = TwoRulesets();

            var report = t.Root.Run(Schedule.Sequence(Schedule.Run(copies, unions), copies));

            Assert.Equal(2, report.Iterations);
            Assert.Equal(2, report.Rules.Count);
            Assert.True(report.SearchTime >= TimeSpan.FromTicks(report.Rules.Values.Sum(r => r.SearchTime.Ticks)));
            var only = Assert.Single(report.Rulesets);
            Assert.Same(copies, only.Key);
            AssertZero(only.Value);

            Assert.Empty(t.Root.Run(Schedule.Run(copies, unions)).Rulesets);
        }

        /// <summary>
        /// A ruleset without rules that ran is in the report with zero times, as egglog's <c>singleton</c> puts the
        /// empty iteration's under its name (230-253), and so is one stepped under a scheduler. A ruleset that no
        /// iteration ran is not: an <c>Until</c> that held, a <c>Repeat</c> of no pass, a limit reached before.
        /// </summary>
        [Fact]
        public void ARulesetWithoutRulesHasZeroTimes()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));
            var scheduler = t.Graph.AddScheduler(new FirstNScheduler(10));

            foreach (var schedule in new[] { Schedule.Run(t.Rules), Schedule.RunWith(scheduler, t.Rules) })
            {
                var only = Assert.Single(t.Root.Run(schedule).Rulesets);
                Assert.Same(t.Rules, only.Key);
                AssertZero(only.Value);
            }

            Assert.Empty(t.Root.Run(Schedule.Until(t.Rules, t.Num.Of(1L))).Rulesets);
            Assert.Empty(t.Root.Run(Schedule.Repeat(0, t.Rules)).Rulesets);
            Assert.Empty(t.Root.Run(t.Rules, new RunOptions { IterationLimit = 0 }).Rulesets);
            Assert.Empty(t.Root.Run(Schedule.Run()).Rulesets);
        }

        /// <summary>
        /// A run in a child has the times of the rulesets it ran there, one with only a rule of the child's own too.
        /// </summary>
        [Fact]
        public void AChildsRunHasTheTimesOfItsRulesets()
        {
            var (t, copies, _) = TwoRulesets();
            var own = t.Graph.DefineRuleset("own");
            t.Root.Freeze();
            using var child = t.Root.CreateChild();
            child.DefineRule(own, "union", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(t.Lit.Of(x).Is(t.B.Of()));
            });

            var report = child.Run(Schedule.Saturate(copies, own));

            Assert.Equal([copies, own], report.Rulesets.Keys);
            AssertTheRulesetsAddUpToTheRun(report);
            Assert.Equal(report.RebuildTime, report.Rulesets[own].RebuildTime);
        }

        /// <summary>
        /// The text is egglog's (150-200), whatever the current culture: a line for each rule by its time, ascending,
        /// and then one for each ruleset, times in seconds with three decimals, a line feed after every line. 4.5 ms
        /// and 1.0595 s round down, as egglog's do: the doubles it prints are just below the half.
        /// </summary>
        /// <param name="culture">The current culture's name.</param>
        [Theory]
        [InlineData("en-US")]
        [InlineData("de-DE")]
        public void TheTextIsEgglogs(string culture)
        {
            var graph = new EGraph();
            var flag = graph.DefineRelation("flag");
            var horn = graph.DefineRuleset("horn");
            var rewrite = graph.DefineRuleset("rewrite");
            RuleStatistics Statistics(Ruleset ruleset, string name, long ticks, long matches, bool searched = true) =>
                new(ruleset.DefineRule(name, r => r.Then(flag.Of())), matches, TimeSpan.FromTicks(ticks), 1, null, searched);

            var report = Report(
                [
                    Statistics(rewrite, "slow", 12_345_678_000, 12_345_678),
                    Statistics(horn, "without a match", 4_000, 0),
                    Statistics(rewrite, "and commutes", 10_595_000, 3),
                    Statistics(horn, "left out", 0, 0, false),
                    Statistics(horn, "lower uuid", 45_000, 2),
                ],
                [
                    new RulesetStatistics(rewrite, TimeSpan.FromTicks(12_356_273_000), TimeSpan.FromTicks(2_500_000), TimeSpan.FromTicks(1_000_000)),
                    new RulesetStatistics(horn, TimeSpan.FromTicks(49_000), TimeSpan.FromTicks(1), TimeSpan.Zero),
                ]);

            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            try
            {
                Assert.Equal(
                    "Rule without a match: search and apply 0.000s, num matches 0\n"
                        + "Rule lower uuid: search and apply 0.004s, num matches 2\n"
                        + "Rule and commutes: search and apply 1.059s, num matches 3\n"
                        + "Rule slow: search and apply 1234.568s, num matches 12345678\n"
                        + "Ruleset rewrite: search 1235.627s, merge 0.250s, rebuild 0.100s\n"
                        + "Ruleset horn: search 0.005s, merge 0.000s, rebuild 0.000s\n",
                    report.ToString());
                Assert.Equal("Ruleset horn: search 0.005s, merge 0.000s, rebuild 0.000s", report.Rulesets[horn].ToString());
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        }

        /// <summary>
        /// A rule's name is shown with its line feeds as spaces and cut after 80, with <c>...</c> for the rest:
        /// egglog's <c>truncate_rule_name</c> (203-213). It cuts at 80 bytes and panics when that is inside a
        /// character; here characters count, and a surrogate pair at the cut is left out whole. A ruleset's name is
        /// shown as it is.
        /// </summary>
        [Fact]
        public void ALongRuleNameIsCut()
        {
            var graph = new EGraph();
            var flag = graph.DefineRelation("flag");
            var long79 = new string('n', 79);
            var ruleset = graph.DefineRuleset(long79 + "\n" + long79);
            (string Name, string Shown)[] names =
            [
                ("two\nlines", "two lines"),
                ("two\r\nlines", "two\r lines"),
                (long79 + "o", long79 + "o"),
                (long79 + "op", long79 + "o..."),
                (long79 + "\np", long79 + " ..."),
                (long79 + "\u00E9p", long79 + "\u00E9..."),
                (long79 + "\U0001F600", long79 + "..."),
                (long79[1..] + "\U0001F600p", long79[1..] + "\U0001F600..."),
            ];

            foreach (var (name, shown) in names)
            {
                var rule = ruleset.DefineRule(name, r => r.Then(flag.Of()));
                var report = Report(
                    [new RuleStatistics(rule, 1, TimeSpan.Zero, 1, null)],
                    [new RulesetStatistics(ruleset, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero)]);

                Assert.Equal(
                    $"Rule {shown}: search and apply 0.000s, num matches 1\n"
                        + $"Ruleset {long79}\n{long79}: search 0.000s, merge 0.000s, rebuild 0.000s\n",
                    report.ToString());
            }
        }

        /// <summary>
        /// Two rules of one name have a line each, in the order they first ran when their times are equal. egglog's
        /// report knows a rule by its name and adds up the figures of the two (215-228).
        /// </summary>
        [Fact]
        public void TwoRulesOfOneNameHaveALineEach()
        {
            var graph = new EGraph();
            var flag = graph.DefineRelation("flag");
            var first = graph.DefineRuleset("first").DefineRule("same", r => r.Then(flag.Of()));
            var second = graph.DefineRuleset("second").DefineRule("same", r => r.Then(flag.Of()));
            var time = TimeSpan.FromTicks(20_000);

            var report = Report([new RuleStatistics(first, 2, time, 1, null), new RuleStatistics(second, 1, time, 1, null)], []);

            Assert.Equal(
                "Rule same: search and apply 0.002s, num matches 2\n"
                    + "Rule same: search and apply 0.002s, num matches 1\n",
                report.ToString());
        }

        /// <summary>
        /// A rule that the engine left out of every iteration has no line, since egglog's report has no entry for it:
        /// a rule over a relation without a row, or without a new one, is left out of the rule set
        /// (<c>core-relations/src/query.rs</c>, 248-256), and under a scheduler both its query and its action are. A
        /// rule that was searched and matched nothing has one. <see cref="RunReport.Rules"/> has both.
        /// </summary>
        [Fact]
        public void ARuleThatTheEngineLeftOutHasNoLine()
        {
            var t = new NodeTheory();
            var never = t.Graph.DefineRelation<long>("never");
            var copied = t.Graph.DefineRelation<long>("copied");
            t.Rules.DefineRule("copy", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(copied.Of(x));
            });
            t.Rules.DefineRule("filtered", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Where(Int64Primitives.Less.Of(x, 0L));
                r.Then(copied.Of(x));
            });
            t.Rules.DefineRule("idle", r =>
            {
                var x = r.Var<long>("x");
                r.When(never.Of(x));
                r.Then(copied.Of(x));
            });
            t.Root.Assume(t.Num.Of(1L));

            var first = t.Root.Run(t.Rules);
            var second = t.Root.Run(t.Rules);

            Assert.Equal(3, first.Rules.Count);
            var lines = first.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(["Rule copy", "Rule filtered", "Ruleset rules"], lines.Select(l => l[..l.IndexOf(':')]).Order(StringComparer.Ordinal));

            Assert.Equal(3, second.Rules.Count);
            Assert.Equal("Ruleset rules: search 0.000s, merge 0.000s, rebuild 0.000s\n", second.ToString());

            var alone = t.Graph.DefineRuleset("alone");
            alone.DefineRule("idle", r =>
            {
                var x = r.Var<long>("x");
                r.When(never.Of(x));
                r.Then(copied.Of(x));
            });
            var scheduler = t.Graph.AddScheduler(new FirstNScheduler(10));
            var step = t.Root.Run(Schedule.RunWith(scheduler, alone));

            Assert.Single(step.Rules);
            Assert.Equal("Ruleset alone: search 0.000s, merge 0.000s, rebuild 0.000s\n", step.ToString());

            alone.DefineRule("filtered", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Where(Int64Primitives.Less.Of(x, 0L));
                r.Then(copied.Of(x));
            });
            step = t.Root.Run(Schedule.RunWith(scheduler, alone));

            Assert.Equal(2, step.Rules.Count);
            lines = step.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(["Rule filtered", "Ruleset alone"], lines.Select(l => l[..l.IndexOf(':')]));
            Assert.EndsWith("s, num matches 0", lines[0], StringComparison.Ordinal);
        }

        /// <summary>
        /// The text of a report without an iteration is empty, as that of egglog's default report.
        /// </summary>
        [Fact]
        public void TheTextOfAnEmptyReportIsEmpty()
        {
            var t = new NodeTheory();

            Assert.Equal("", Report([], []).ToString());
            Assert.Equal("", t.Root.Run(Schedule.Repeat(0, t.Rules)).ToString());
        }

        /// <summary>
        /// A graph whose <c>num</c> holds 1 and 2, with a ruleset <c>copies</c>, whose rule copies them into another
        /// relation, and a ruleset <c>unions</c>, whose rule unions the literal of each with <c>(A)</c>.
        /// </summary>
        static (NodeTheory T, Ruleset Copies, Ruleset Unions) TwoRulesets()
        {
            var t = new NodeTheory();
            var copied = t.Graph.DefineRelation<long>("copied");
            var copies = t.Graph.DefineRuleset("copies");
            copies.DefineRule("copy", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(copied.Of(x));
            });
            var unions = t.Graph.DefineRuleset("unions");
            unions.DefineRule("union", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(t.Lit.Of(x).Is(t.A.Of()));
            });
            t.Root.Assume(t.Num.Of(1L), t.Num.Of(2L));
            return (t, copies, unions);
        }

        /// <summary>
        /// A report of the given rules and rulesets, each in the order given.
        /// </summary>
        static RunReport Report(RuleStatistics[] rules, RulesetStatistics[] rulesets) =>
            new(1, true, false, RunStopReason.Completed, TimeSpan.Zero, rules.ToDictionary(r => r.Rule), rulesets.ToDictionary(r => r.Ruleset),
                TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, []);

        /// <summary>
        /// Checks that the times of the report's rulesets add up to the run's, as they do when each of its iterations
        /// ran one ruleset.
        /// </summary>
        static void AssertTheRulesetsAddUpToTheRun(RunReport report)
        {
            var rulesets = report.Rulesets.Values;
            Assert.Equal(report.SearchTime, TimeSpan.FromTicks(rulesets.Sum(r => r.SearchTime.Ticks)));
            Assert.Equal(report.MergeTime, TimeSpan.FromTicks(rulesets.Sum(r => r.MergeTime.Ticks)));
            Assert.Equal(report.RebuildTime, TimeSpan.FromTicks(rulesets.Sum(r => r.RebuildTime.Ticks)));
        }

        /// <summary>
        /// Checks that a ruleset's times are zero.
        /// </summary>
        static void AssertZero(RulesetStatistics statistics)
        {
            Assert.Equal(TimeSpan.Zero, statistics.SearchTime);
            Assert.Equal(TimeSpan.Zero, statistics.MergeTime);
            Assert.Equal(TimeSpan.Zero, statistics.RebuildTime);
        }

    }

}
