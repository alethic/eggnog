using System;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Scheduling
{

    /// <summary>
    /// Schedulers at their edges: matches that agree on the head's variables, the engine's invariants in a child and in
    /// a push level of the root that continue their parent's queries, nested saturations and repeats, refusals before
    /// any work, steps with no rule, runs a limit stopped, calls into a graph from a scheduler, and the scheduled forms
    /// of released local rules.
    /// </summary>
    public sealed class SchedulerEdgeTests
    {

        /// <summary>
        /// Two body matches that agree on the variables the head uses are two matches, as egglog's
        /// <c>CollectMatches</c> appends every one: a back-off limit of 1 bans the rule.
        /// </summary>
        [Fact]
        public void MatchesThatAgreeOnTheHeadsVariablesAreEachOffered()
        {
            var graph = new EGraph();
            var e = graph.DefineRelation<long, long>("E");
            var s = graph.DefineRelation<long>("S");
            var rules = graph.DefineRuleset("rules");
            rules.DefineRule("first", rule =>
            {
                var (x, y) = rule.Vars<long, long>("x", "y");
                rule.When(e.Of(x, y));
                rule.Then(s.Of(x));
            });
            graph.Root.Assume(e.Of(0L, 1L), e.Of(0L, 2L));
            var counts = new System.Collections.Generic.List<int>();
            var recording = graph.AddScheduler(new DelegateScheduler((_, matches) =>
            {
                counts.Add(matches.Count);
                return false;
            }));
            var bo = graph.AddScheduler(new BackOffScheduler(matchLimit: 1, banLength: 5));

            graph.Root.Run(Schedule.RunWith(recording, rules));
            graph.Root.Run(Schedule.RunWith(bo, rules));

            Assert.Equal(new[] { 2 }, counts);
            Assert.Equal(0, graph.Root.CountRows(s));
        }

        /// <summary>
        /// A step whose query fails keeps the matches the query found, as egglog 3.0.0 keeps what its failed query
        /// collected: the five bindings form one batch, which runs though x = 3 fails, and the next step offers the other
        /// four, though the query's progress moved past them.
        /// </summary>
        [Fact]
        public void AStepWhoseQueryFailsKeepsTheMatchesItFound()
        {
            var graph = new EGraph();
            var r = graph.DefineRelation<long>("R");
            var s = graph.DefineRelation<long>("S");
            var rules = graph.DefineRuleset("rules");
            rules.DefineRule("r", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(r.Of(x));
                rule.Where(x, x => x == 3 ? throw new InvalidOperationException("three") : true);
                rule.Then(s.Of(x));
            });
            graph.Root.Write(w =>
            {
                for (var x = 1L; x <= 5; x++)
                    w.Assume(r.Of(x));
            });
            var all = graph.AddScheduler(new DelegateScheduler((_, matches) =>
            {
                matches.ChooseAll();
                return true;
            }));

            Assert.Throws<RuleEvaluationException>(() => graph.Root.Run(Schedule.RunWith(all, rules)));
            Assert.False(graph.Root.IsFaulted);
            Assert.Equal(0, graph.Root.CountRows(s));

            graph.Root.Run(Schedule.RunWith(all, rules));
            Assert.False(graph.Root.Check(s.Of(3L)));
            Assert.Equal(4, graph.Root.CountRows(s));
        }

        /// <summary>
        /// A step whose action run fails leaves in the rule's worklist the match whose actions failed, as egglog 3.0.0's
        /// <c>decided</c> table keeps it; once the scheduler is removed, that worklist is not given to another rule, whose
        /// action rule would apply the row.
        /// </summary>
        [Fact]
        public void AWorklistAFailedStepLeftRowsInIsNotReused()
        {
            var graph = new EGraph();
            var r = graph.DefineRelation<long>("R");
            var output = graph.DefineRelation<long>("out");
            var t = graph.DefineRelation<long>("T");
            var u = graph.DefineRelation<long>("U");
            var first = graph.DefineRuleset("first");
            first.DefineRule("a", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(r.Of(x));
                rule.Then(output.Of(Int64Primitives.Divide.Of(10L, Int64Primitives.Subtract.Of(x, 3L))));
            });
            var second = graph.DefineRuleset("second");
            second.DefineRule("b", rule =>
            {
                var y = rule.Var<long>("y");
                rule.When(t.Of(y));
                rule.Then(u.Of(y));
            });
            graph.Root.Write(w =>
            {
                for (var x = 1L; x <= 5; x++)
                    w.Assume(r.Of(x));
            });
            var a = graph.AddScheduler(new DelegateScheduler((_, matches) =>
            {
                matches.ChooseAll();
                return true;
            }));
            Assert.Throws<RuleEvaluationException>(() => graph.Root.Run(Schedule.RunWith(a, first)));
            Assert.Equal(4, graph.Root.CountRows(output));
            Assert.True(graph.RemoveScheduler(a));

            var b = graph.AddScheduler(new DelegateScheduler((_, matches) =>
            {
                matches.ChooseAll();
                return true;
            }));
            graph.Root.Run(Schedule.RunWith(b, second));

            Assert.Equal(0, graph.Root.CountRows(u));
        }

        /// <summary>
        /// A child made after a failed step of its parent applies the matches the step chose but did not apply, as
        /// egglog's <c>push</c> clones the <c>decided</c> table: the child's worklist is its own, so the step stages them
        /// there first. The child is a push of the frozen root, and the parent steps after the pop: in a second child
        /// of the frozen root, which copies the parent's worklist as the first child's step left it, and at the root
        /// of a fresh graph that runs the commands before the push again, the e-graph egglog's pop restores.
        /// </summary>
        [Fact]
        public void AChildAppliesWhatAFailedStepOfItsParentChoseButDidNotApply()
        {
            var (graph, s, rules, all) = FailedStep();
            graph.Root.Freeze();
            var child = graph.Root.CreateChild();
            child.Run(Schedule.RunWith(all, rules));
            Assert.True(child.Check(s.Of(3L)));
            Assert.Equal(5, child.CountRows(s));
            child.Dispose();

            // The parent's next step applies the row its worklist kept, which the first child's step did not take from
            // it: the query's progress is past every row, so the row comes from the worklist the second child copies.
            using var again = graph.Root.CreateChild();
            again.Run(Schedule.RunWith(all, rules));
            Assert.True(again.Check(s.Of(3L)));
            Assert.Equal(5, again.CountRows(s));

            // So does the step of the root after the pop.
            (graph, s, rules, all) = FailedStep();
            graph.Root.Run(Schedule.RunWith(all, rules));
            Assert.True(graph.Root.Check(s.Of(3L)));
        }

        /// <summary>
        /// A push level of the root opened after a failed step applies the matches the step chose but did not apply, as
        /// egglog's <c>push</c> clones the <c>decided</c> table: the level's step stages them first. The pop puts back
        /// the worklist and the rows as the push found them, so the root's step after it applies them again.
        /// </summary>
        [Fact]
        public void AStepInsideALevelAppliesWhatAFailedStepBeforeThePushChoseButDidNotApply()
        {
            var (graph, s, rules, all) = FailedStep();
            var root = graph.Root;
            graph.Push();
            root.Run(Schedule.RunWith(all, rules));
            Assert.True(root.Check(s.Of(3L)));
            Assert.Equal(5, root.CountRows(s));
            root.Engine.Context.CheckInvariants();
            graph.Pop();

            Assert.False(root.Check(s.Of(3L)));
            Assert.Equal(4, root.CountRows(s));
            root.Run(Schedule.RunWith(all, rules));
            Assert.True(root.Check(s.Of(3L)));
            Assert.Equal(5, root.CountRows(s));
            root.Engine.Context.CheckInvariants();
        }

        /// <summary>
        /// A child whose scheduler's query does not run again keeps its parent's progress as its own, older than the
        /// child, which the engine's invariants allow for it.
        /// </summary>
        [Fact]
        public void AChildContinuingItsParentsQueryKeepsTheEnginesInvariants()
        {
            var (graph, test, r, s) = Hundred();
            var scheduler = graph.AddScheduler(new FirstNScheduler(10));
            graph.Root.Run(Schedule.RunWith(scheduler, test));
            graph.Root.Freeze();
            var child = graph.Root.CreateChild();

            child.Run(Schedule.RunWith(scheduler, test));
            child.Run(Schedule.RunWith(scheduler, test));

            ((ContextEngineScope)child.Engine).Context.CheckInvariants();
        }

        /// <summary>
        /// Steps inside a push level of the root continue the query of the root's step before the push, firing ten of
        /// the matches it left each, and keep the engine's invariants; the pop puts back the rows and the matches left,
        /// so the root's step after it is offered the 91 matches the level's first step was offered, and fires ten.
        /// </summary>
        [Fact]
        public void StepsInsideALevelContinueTheRootsQueryAndItsPopPutsBackTheirProgress()
        {
            var (graph, test, r, s) = Hundred();
            var first = new FirstNScheduler(10);
            var scheduler = graph.AddScheduler(first);
            var root = graph.Root;
            root.Run(Schedule.RunWith(scheduler, test));
            Assert.Equal(10, root.CountRows(s));

            graph.Push();
            root.Run(Schedule.RunWith(scheduler, test));
            root.Run(Schedule.RunWith(scheduler, test));
            Assert.Equal(30, root.CountRows(s));
            root.Engine.Context.CheckInvariants();
            graph.Pop();

            Assert.Equal(10, root.CountRows(s));
            root.Run(Schedule.RunWith(scheduler, test));
            Assert.Equal(20, root.CountRows(s));
            Assert.Equal([101, 91, 81, 91], first.Offered);
            root.Engine.Context.CheckInvariants();
        }

        /// <summary>
        /// A saturation passes a hold-back on, as a repeat does: the outer saturation runs again after an inner one that
        /// held work back, as egglog-experimental's report union does.
        /// </summary>
        [Fact]
        public void ANestedSaturationPassesAHoldBackOn()
        {
            var (graph, test, r, s) = Hundred();
            var scheduler = graph.AddScheduler(new DelayStopScheduler());

            var nested = graph.Root.Run(Schedule.Saturate(Schedule.Saturate(Schedule.RunWith(scheduler, test))));

            Assert.Equal(3, nested.Iterations);
            Assert.False(nested.CanStop);
        }

        /// <summary>
        /// A repeat of a saturation that held work back runs again.
        /// </summary>
        [Fact]
        public void ARepeatOfASaturationThatHeldBackRunsAgain()
        {
            var (graph, test, r, s) = Hundred();
            var scheduler = graph.AddScheduler(new DelayStopScheduler());

            var report = graph.Root.Run(Schedule.Repeat(5, Schedule.Saturate(Schedule.RunWith(scheduler, test))));

            Assert.Equal(3, report.Iterations);
        }

        /// <summary>
        /// A local rule that cannot be scheduled, and two rules of one name, are refused before any work.
        /// </summary>
        [Fact]
        public void LocalRulesAndSharedNamesAreCheckedBeforeAnyWork()
        {
            var (graph, test, r, s) = Hundred();
            var scheduler = graph.AddScheduler(new FirstNScheduler(10));
            var flag = graph.DefineRelation("flag");
            graph.Root.Freeze();
            var child = graph.Root.CreateChild();
            child.DefineRule(test, "flag", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(r.Of(x));
                rule.Then(flag.Of());
            });
            var other = graph.Root.CreateChild();
            other.DefineRule(test, "test-rule", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(r.Of(x));
                rule.Then(s.Of(x));
            });

            var free = Assert.Throws<ArgumentException>(() => child.Run(Schedule.Sequence(test, Schedule.RunWith(scheduler, test))));
            var shared = Assert.Throws<ArgumentException>(() => other.Run(Schedule.Sequence(test, Schedule.RunWith(scheduler, test))));

            Assert.Contains("cannot be scheduled", free.Message, StringComparison.Ordinal);
            Assert.Contains("two rules named 'test-rule'", shared.Message, StringComparison.Ordinal);
            Assert.Equal(0, child.CountRows(s));
        }

        /// <summary>
        /// A step with no rule counts as an iteration, so that a scheduler that never can stop runs into the iteration
        /// limit rather than forever; and a run a limit stopped cannot stop.
        /// </summary>
        [Fact]
        public void AStepWithNoRuleCountsAndALimitedRunCannotStop()
        {
            var graph = new EGraph();
            var empty = graph.DefineRuleset("empty");
            var never = graph.AddScheduler(new DelegateScheduler((_, _) => false, () => false));

            var report = graph.Root.Run(Schedule.Saturate(Schedule.RunWith(never, empty)), new RunOptions { IterationLimit = 5 });

            Assert.Equal(5, report.Iterations);
            Assert.Equal(RunStopReason.IterationLimit, report.StopReason);
            Assert.False(report.CanStop);
        }

        /// <summary>
        /// A scheduler cannot call into a graph: adding a scheduler from one fails the run.
        /// </summary>
        [Fact]
        public void ASchedulerCannotCallIntoAGraph()
        {
            var (graph, test, r, s) = Hundred();
            var scheduler = graph.AddScheduler(new DelegateScheduler((_, _) =>
            {
                graph.AddScheduler(new FirstNScheduler(1));
                return false;
            }));
            graph.Root.Freeze();
            var child = graph.Root.CreateChild();

            var e = Assert.Throws<RuleEvaluationException>(() => child.Run(Schedule.RunWith(scheduler, test)));

            Assert.IsType<InvalidOperationException>(e.InnerException);
        }

        /// <summary>
        /// The scheduled form of a local rule is freed with its scope, and its worklist serves the next such rule.
        /// </summary>
        [Fact]
        public void AReleasedLocalRulesScheduledFormIsFreed()
        {
            var (graph, test, r, s) = Hundred();
            var t = graph.DefineRelation<long>("T");
            var scheduler = graph.AddScheduler(new FirstNScheduler(1000));
            graph.Root.Freeze();
            var tables = graph.Engine.FunctionCount;
            for (var i = 0; i < 3; i++)
            {
                var child = graph.Root.CreateChild();
                child.DefineRule(test, "local", rule =>
                {
                    var x = rule.Var<long>("x");
                    rule.When(r.Of(x));
                    rule.Then(t.Of(x));
                });
                child.Run(Schedule.RunWith(scheduler, test));
                Assert.Equal(101, child.CountRows(t));
                Assert.Equal(2, scheduler.ScheduledRuleCount);
                child.Dispose();
                Assert.Equal(1, scheduler.ScheduledRuleCount);
            }

            Assert.Equal(tables + 2, graph.Engine.FunctionCount);
        }

        /// <summary>
        /// The commands before the push of <see cref="AChildAppliesWhatAFailedStepOfItsParentChoseButDidNotApply"/>, in
        /// a fresh graph: <c>R</c> holds 1 to 5, a rule copies it into <c>S</c> through a primitive that fails on 3, a
        /// step of every match fails, and the primitive fails no more.
        /// </summary>
        static (EGraph Graph, Relation<long> S, Ruleset Rules, RuleScheduler All) FailedStep()
        {
            var graph = new EGraph();
            var r = graph.DefineRelation<long>("R");
            var s = graph.DefineRelation<long>("S");
            var failing = true;
            var gate = Primitive.Create<long, long>("gate", x => failing && x == 3 ? throw new InvalidOperationException("three") : x);
            var rules = graph.DefineRuleset("rules");
            rules.DefineRule("r", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(r.Of(x));
                rule.Then(s.Of(gate.Of(x)));
            });
            graph.Root.Write(w =>
            {
                for (var x = 1L; x <= 5; x++)
                    w.Assume(r.Of(x));
            });
            var all = graph.AddScheduler(new DelegateScheduler((_, matches) =>
            {
                matches.ChooseAll();
                return true;
            }));
            Assert.Throws<RuleEvaluationException>(() => graph.Root.Run(Schedule.RunWith(all, rules)));
            Assert.Equal(4, graph.Root.CountRows(s));
            failing = false;
            return (graph, s, rules, all);
        }

        /// <summary>
        /// A graph with <c>R</c> holding 0 to 100 and a ruleset <c>test</c> whose one rule copies <c>R</c> into <c>S</c>.
        /// </summary>
        static (EGraph Graph, Ruleset Test, Relation<long> R, Relation<long> S) Hundred()
        {
            var graph = new EGraph();
            var r = graph.DefineRelation<long>("R");
            var s = graph.DefineRelation<long>("S");
            var test = graph.DefineRuleset("test");
            test.DefineRule("test-rule", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(r.Of(x));
                rule.Then(s.Of(x));
            });
            for (var i = 0L; i <= 100; i++)
                graph.Root.Assume(r.Of(i));

            return (graph, test, r, s);
        }

    }

}
