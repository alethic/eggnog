using System;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Scheduling
{

    /// <summary>
    /// What a rule's body and head may do to the tables in a step of <see cref="Schedule.RunWith"/>. A step splits the
    /// rule into a query and an action, as egglog's scheduler does (<c>src/scheduler.rs:323-397</c> at 5e655cae). The
    /// query keeps the context of the rule's body, and every action has egglog's full context, so that a head reads
    /// through a function value where a run of its rule fails. What it read is not read again when the row changes.
    /// </summary>
    public sealed class ScheduledContextTests
    {

        /// <summary>
        /// What a call gives in a step, in the body and the head of a semi-naive rule and of a naive one: a primitive
        /// called by name, or <c>$f</c>, the function value of <c>f</c>, applied. A call by name is checked, and
        /// refused, when the rule is defined, in the rule's own contexts. The application of a function value is
        /// checked when it runs: a body reads when its rule is naive, as in a run, and every head reads and writes
        /// (<c>src/scheduler.rs:368-373</c>); elsewhere the step fails and advises <c>Naive()</c>. The scheduled form
        /// of egglog's <c>tests/naive_unstable_fn_via_global.rs:28-107</c>.
        /// </summary>
        /// <remarks>
        /// egglog compiles every query for its pure context (<c>src/scheduler.rs:348-354</c>), so the three naive
        /// bodies that read, which its typechecker accepts, fail there at a step: <c>read-p</c>, <c>$dbl</c> and
        /// <c>$read-p</c>.
        /// </remarks>
        /// <param name="call">What the rule calls.</param>
        /// <param name="body">What the call gives in a semi-naive rule's body.</param>
        /// <param name="head">What it gives in a semi-naive rule's head.</param>
        /// <param name="naiveBody">What it gives in a naive rule's body.</param>
        /// <param name="naiveHead">What it gives in a naive rule's head.</param>
        [Theory]
        [InlineData("pure-p", "1007", "1007", "1007", "1007")]
        [InlineData("read-p", "refused", "refused", "14", "14")]
        [InlineData("write-p", "refused", "2007", "refused", "2007")]
        [InlineData("full-p", "refused", "refused", "refused", "14")]
        [InlineData("$Num", "fails", "(Num 7)", "fails", "(Num 7)")]
        [InlineData("$dbl", "fails", "14", "14", "14")]
        [InlineData("$pure-p", "1007", "1007", "1007", "1007")]
        [InlineData("$read-p", "fails", "14", "14", "14")]
        [InlineData("$write-p", "fails", "2007", "fails", "2007")]
        [InlineData("$full-p", "fails", "14", "fails", "14")]
        public void AStepGivesABodyItsRulesContextAndEveryHeadTheFullOne(string call, string body, string head, string naiveBody, string naiveHead)
        {
            var given = new[]
            {
                Outcome(call, naive: false, inBody: true, step: true),
                Outcome(call, naive: false, inBody: false, step: true),
                Outcome(call, naive: true, inBody: true, step: true),
                Outcome(call, naive: true, inBody: false, step: true),
            };

            Assert.Equal(new[] { body, head, naiveBody, naiveHead }, given);
        }

        /// <summary>
        /// A run of a semi-naive rule whose head reads through a function value fails and advises <c>Naive()</c>, where
        /// a step of it reads; a run of the naive rule reads.
        /// </summary>
        /// <param name="call">What the head applies.</param>
        [Theory]
        [InlineData("$dbl")]
        [InlineData("$read-p")]
        [InlineData("$full-p")]
        public void ARunOfAHeadThatReadsThroughAFunctionValueNeedsANaiveRule(string call)
        {
            Assert.Equal("fails", Outcome(call, naive: false, inBody: false, step: false));
            Assert.Equal("14", Outcome(call, naive: true, inBody: false, step: false));
        }

        /// <summary>
        /// A step does not read again what a head read: the query, semi-naive whatever the rule is
        /// (<c>src/scheduler.rs:349</c>), finds no match when only the row that the head read changes. A run of the
        /// rule reads it again when the rule is naive.
        /// </summary>
        /// <param name="call">What the head calls.</param>
        /// <param name="naive">Whether the rule is naive.</param>
        [Theory]
        [InlineData("read-p", true)]
        [InlineData("$dbl", true)]
        [InlineData("$dbl", false)]
        public void AStepDoesNotReadAgainWhatAHeadRead(string call, bool naive)
        {
            var program = new OneCallProgram(call, naive, inBody: false);
            var root = program.Graph.Root;
            root.Run(program.Step);
            Assert.Equal("14", program.Result(root));

            root.Assume(program.Dbl.Of(7L).Is(15L));
            root.Run(program.Step);
            Assert.Equal("14", program.Result(root));
            Assert.Equal(new[] { 1, 0 }, program.Scheduler.Offered);

            if (naive)
            {
                root.Run(program.Rules);
                Assert.Equal("15", program.Result(root));
            }
        }

        /// <summary>
        /// A step of a rule that subsumes the row it matched finds the row once more: the subsumption writes the row
        /// anew, and the query matches subsumed rows (<c>src/scheduler.rs:354</c>). So the rule fires twice, where a
        /// run fires it once.
        /// </summary>
        /// <param name="naive">Whether the rule is naive.</param>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AScheduledRuleThatSubsumesItsMatchFiresTwice(bool naive)
        {
            // (relation go (i64)) (function sum (i64) i64 :merge (+ old new)) (go 7)
            // (rule ((go x)) ((set (sum x) 1) (subsume (go x))))
            long Saturate(Func<EGraph, Ruleset, Schedule> schedule)
            {
                var graph = new EGraph();
                var go = graph.DefineRelation<long>("go");
                var sum = graph.DefineFunction<long, long>("sum", FunctionMerge.Expression<long>((old, @new) => Int64Primitives.Add.Of(old, @new)));
                var rules = graph.DefineRuleset("rules");
                rules.DefineRule("r", rule =>
                {
                    var x = rule.Var<long>("x");
                    if (naive)
                        rule.Naive();

                    rule.When(go.Of(x));
                    rule.Then(sum.Of(x).Is(1L));
                    rule.Subsume(go.Of(x));
                });
                graph.Root.Assume(go.Of(7L));
                graph.Root.Run(Schedule.Saturate(schedule(graph, rules)));
                return graph.Root.Get(sum.Of(7L));
            }

            var scheduler = new FirstNScheduler(10);

            Assert.Equal(2L, Saturate((graph, rules) => Schedule.RunWith(graph.AddScheduler(scheduler), rules)));
            Assert.Equal(new[] { 1, 1, 0 }, scheduler.Offered);
            Assert.Equal(1L, Saturate((_, rules) => rules));
        }

        /// <summary>
        /// A head reads the rows of the scope that steps: a child of the frozen root reads the row it wrote, and its
        /// sibling the root's.
        /// </summary>
        [Fact]
        public void AHeadReadsTheRowsOfTheScopeThatSteps()
        {
            var program = new OneCallProgram("$dbl", naive: false, inBody: false);
            var root = program.Graph.Root;
            root.Freeze();
            using var child = root.CreateChild();
            using var sibling = root.CreateChild();
            child.Assume(program.Dbl.Of(7L).Is(16L));

            child.Run(program.Step);
            sibling.Run(program.Step);

            Assert.Equal("16", program.Result(child));
            Assert.Equal("14", program.Result(sibling));
            Assert.Equal("nothing", program.Result(root));
        }

        /// <summary>
        /// Defines a rule that makes one call and runs or steps it once: what the call gave, "refused" when the
        /// definition refuses the call, or "fails" when the run fails and advises <c>Naive()</c>.
        /// </summary>
        static string Outcome(string call, bool naive, bool inBody, bool step)
        {
            OneCallProgram program;
            try
            {
                program = new OneCallProgram(call, naive, inBody);
            }
            catch (RuleDefinitionException e)
            {
                Assert.Contains($"primitive '{call}' ", e.Message, StringComparison.Ordinal);
                return "refused";
            }

            var root = program.Graph.Root;
            try
            {
                root.Run(step ? program.Step : program.Rules);
            }
            catch (RuleEvaluationException e)
            {
                Assert.Contains($"unstable-fn over '{call[1..]}'", e.Message, StringComparison.Ordinal);
                Assert.Contains("make the rule naive (Naive())", e.Message, StringComparison.Ordinal);
                return "fails";
            }

            var writes = call.EndsWith("write-p", StringComparison.Ordinal) || call.EndsWith("full-p", StringComparison.Ordinal);
            Assert.Equal(writes, root.Check(program.Called.Of(7L)));
            return program.Result(root);
        }

    }

}
