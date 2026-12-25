using System;
using System.Threading;
using System.Threading.Tasks;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Scheduling
{

    /// <summary>
    /// Which worklists of freed scheduled rules the graph gives to later rules of the same columns: those whose steps
    /// completed, or failed before they staged a match, and never one in which a failed step may have left matches,
    /// whatever ended the step, since the later rule's action rule would fire them. A step that runs out of ids or
    /// epochs fails with an <see cref="OverflowException"/>, which is no evaluation failure and faults no scope.
    /// </summary>
    public sealed class WorklistReuseTests
    {

        /// <summary>
        /// A step whose action rule makes a term fails once the ids have run out, and leaves the matches its scheduler
        /// chose in the rule's worklist. After the scheduler's removal, the first step of a rule of the same columns
        /// fires that rule's own match and no other.
        /// </summary>
        [Fact]
        public void TheMatchesOfAStepThatRanOutOfIdsAreNotFiredByTheNextRule()
        {
            var (t, source, target, copy) = TwoRulesOfOneNumber();
            t.Root.Assume(t.Num.Of(1L), t.Num.Of(2L), source.Of(7L));
            LeaveIds(t.Graph, 0);
            var a = AddChoosingAll(t.Graph);
            Assert.Throws<OverflowException>(() => t.Root.Run(Schedule.RunWith(a, t.Rules)));
            Assert.False(t.Root.IsFaulted);
            Assert.True(t.Graph.RemoveScheduler(a));

            t.Root.Run(Schedule.RunWith(AddChoosingAll(t.Graph), copy));

            Assert.True(t.Root.Check(target.Of(7L)));
            Assert.Equal(1, t.Root.CountRows(target));
        }

        /// <summary>
        /// The same failure of a child's local rule: once the child is released, the next child's local rule of the
        /// same columns fires its own match and no other, from a worklist of its own.
        /// </summary>
        [Fact]
        public void AReleasedLocalRulesWorklistIsNotReusedAfterAStepThatRanOutOfIds()
        {
            var (t, source, target, _) = TwoRulesOfOneNumber();
            var locals = t.Graph.DefineRuleset("locals");
            var scheduler = AddChoosingAll(t.Graph);
            t.Root.Assume(t.Num.Of(1L), t.Num.Of(2L), source.Of(7L));
            t.Root.Freeze();
            LeaveIds(t.Graph, 0);
            var first = t.Root.CreateChild();
            first.DefineRule(locals, "a literal per number", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(t.Num.Of(x));
                rule.Then(t.Tag.Of(t.Lit.Of(x)));
            });
            Assert.Throws<OverflowException>(() => first.Run(Schedule.RunWith(scheduler, locals)));
            Assert.False(first.IsFaulted);
            first.Dispose();
            Assert.Equal(0, scheduler.ScheduledRuleCount);
            var tables = t.Graph.Engine.FunctionCount;

            using var second = t.Root.CreateChild();
            second.DefineRule(locals, "copy", rule =>
            {
                var y = rule.Var<long>("y");
                rule.When(source.Of(y));
                rule.Then(target.Of(y));
            });
            second.Run(Schedule.RunWith(scheduler, locals));

            Assert.True(second.Check(target.Of(7L)));
            Assert.Equal(1, second.CountRows(target));
            Assert.Equal(tables + 1, t.Graph.Engine.FunctionCount);
        }

        /// <summary>
        /// A step that fails before its action rules run leaves the matches it staged to no other rule. Its second rule
        /// has a worklist the test put in the pool, over a table with a column too many: it refuses that rule's match
        /// after the first rule's were staged; and when the second rule has no match, its action rule cannot be built
        /// once the first rule's matches were flushed into their worklist.
        /// </summary>
        [Theory]
        [InlineData(true, "A row of wide has 3 values, not 2.")]
        [InlineData(false, "arity mismatch: expected 3, got 2")]
        public void TheMatchesOfAStepThatFailedBeforeItsActionRulesRanAreNotFiredByTheNextRule(bool secondMatches, string failure)
        {
            var (t, source, target, copy) = TwoRulesOfOneNumber();
            var other = t.Graph.DefineRelation<long>("other");
            t.Rules.DefineRule("a number per other", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(other.Of(x));
                rule.Then(t.Num.Of(x));
            });
            t.Root.Assume(t.Num.Of(1L), t.Num.Of(2L), source.Of(7L));
            if (secondMatches)
                t.Root.Assume(other.Of(3L));

            var wide = t.Graph.DefineRelation<long, long>("wide");
            var refusing = new UntypedRelation { Graph = t.Graph, Name = "wide", KeyArray = t.Num.KeyArray, Function = wide.Function };
            t.Graph.ReturnWorklist(refusing);
            var a = AddChoosingAll(t.Graph);
            Assert.Same(refusing, a.Schedule(t.Rules.Compiled[1]).Worklist);
            var exception = Assert.Throws<ArgumentException>(() => t.Root.Run(Schedule.RunWith(a, t.Rules)));
            Assert.Contains(failure, exception.Message, StringComparison.Ordinal);
            Assert.False(t.Root.IsFaulted);
            Assert.True(t.Graph.RemoveScheduler(a));

            t.Root.Run(Schedule.RunWith(AddChoosingAll(t.Graph), copy));

            Assert.True(t.Root.Check(target.Of(7L)));
            Assert.Equal(1, t.Root.CountRows(target));
        }

        /// <summary>
        /// A step that runs out of epochs leaves its worklist to no other rule: with none left, at the flush of the
        /// matches it staged, which are dropped; with one left, at the run of its action rules, after that flush put
        /// them in the worklist. No step runs once the epochs are out, so the test compares the two rules' worklists.
        /// </summary>
        [Theory]
        [InlineData(0, 0)]
        [InlineData(1, 2)]
        public void AWorklistIsNotReusedAfterAStepThatRanOutOfEpochs(int epochsLeft, int rowsLeft)
        {
            var (t, _, _, copy) = TwoRulesOfOneNumber();
            t.Root.Assume(t.Num.Of(1L), t.Num.Of(2L));
            var a = t.Graph.AddScheduler(new DelegateScheduler((_, matches) =>
            {
                LeaveEpochs(t.Graph, epochsLeft);
                matches.ChooseAll();
                return true;
            }));
            var worklist = a.Schedule(t.Rules.Compiled[0]).Worklist;
            Assert.Throws<OverflowException>(() => t.Root.Run(Schedule.RunWith(a, t.Rules)));
            Assert.False(t.Root.IsFaulted);
            Assert.Equal(rowsLeft, t.Root.Engine.TableSize(worklist.Function));
            Assert.True(t.Graph.RemoveScheduler(a));

            Assert.NotSame(worklist, AddChoosingAll(t.Graph).Schedule(copy.Compiled[0]).Worklist);
        }

        /// <summary>
        /// A child's failed step still counts once a sibling's step of the same rule, under way on another thread
        /// meanwhile, has completed: after the scheduler's removal, the first step of a rule of the same columns in the
        /// child fires that rule's own match and no other. The sibling still has ids of its first block when the
        /// graph's have run out; the child has none.
        /// </summary>
        [Fact]
        public async Task ASiblingsCompletedStepDoesNotGiveBackTheWorklistOfAFailedOne()
        {
            var (t, source, target, copy) = TwoRulesOfOneNumber();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var gate = Primitive.Create<long, long>("gate", x =>
            {
                if (x == 2L)
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                }

                return x;
            });
            var gated = t.Graph.DefineRuleset("gated");
            gated.DefineRule("a literal per gated number", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(t.Num.Of(x));
                rule.Then(t.Tag.Of(t.Lit.Of(gate.Of(x))));
            });
            t.Root.Assume(t.Num.Of(1L));
            t.Root.Freeze();
            using var failing = t.Root.CreateChild();
            failing.Assume(source.Of(7L));
            using var completing = t.Root.CreateChild();
            completing.Assume(t.Num.Of(2L));
            completing.Make(t.A.Of());
            LeaveIds(t.Graph, 0);

            var a = AddChoosingAll(t.Graph);
            var run = DedicatedThread.Run(() => completing.Run(Schedule.RunWith(a, gated)));
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
                Assert.Throws<OverflowException>(() => failing.Run(Schedule.RunWith(a, gated)));
            }
            finally
            {
                release.Set();
            }

            await run;
            Assert.Equal(2, completing.CountRows(t.Tag));
            Assert.False(failing.IsFaulted);
            Assert.True(t.Graph.RemoveScheduler(a));

            failing.Run(Schedule.RunWith(AddChoosingAll(t.Graph), copy));

            Assert.True(failing.Check(target.Of(7L)));
            Assert.Equal(1, failing.CountRows(target));
        }

        /// <summary>
        /// The match that a failed step of the root chose but did not apply goes to a child's worklist at the child's
        /// first step with the scheduler, whichever ruleset it steps. After the scheduler's removal, a rule of the same
        /// columns does not fire it there.
        /// </summary>
        [Fact]
        public void AMatchAChildTookFromAFailedStepIsNotFiredByTheNextRule()
        {
            var (t, source, target, copy) = TwoRulesOfOneNumber();
            var refuse = Primitive.Create<long, long>("refuse", _ => throw new InvalidOperationException("refused"));
            var refused = t.Graph.DefineRuleset("refused");
            refused.DefineRule("a refused copy", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(t.Num.Of(x));
                rule.Then(target.Of(refuse.Of(x)));
            });
            var none = t.Graph.DefineRuleset("none");
            t.Root.Assume(t.Num.Of(1L), source.Of(7L));
            var a = AddChoosingAll(t.Graph);
            Assert.Throws<RuleEvaluationException>(() => t.Root.Run(Schedule.RunWith(a, refused)));
            var worklist = a.Schedule(refused.Compiled[0]).Worklist;
            t.Root.Freeze();
            using var child = t.Root.CreateChild();
            child.Run(Schedule.RunWith(a, none));
            Assert.Equal(1, child.Engine.TableSize(worklist.Function));
            Assert.True(t.Graph.RemoveScheduler(a));

            child.Run(Schedule.RunWith(AddChoosingAll(t.Graph), copy));

            Assert.True(child.Check(target.Of(7L)));
            Assert.Equal(1, child.CountRows(target));
        }

        /// <summary>
        /// A step that completed left its worklist empty, so once its scheduler is removed the next rule of the same
        /// columns takes the worklist, and no table is defined.
        /// </summary>
        [Fact]
        public void ARemovedSchedulersWorklistServesTheNextRuleAfterStepsThatCompleted()
        {
            var (t, source, target, copy) = TwoRulesOfOneNumber();
            t.Root.Assume(t.Num.Of(1L), t.Num.Of(2L), source.Of(7L));
            var a = AddChoosingAll(t.Graph);
            t.Root.Run(Schedule.RunWith(a, t.Rules));
            t.Root.Run(Schedule.RunWith(a, t.Rules));
            Assert.Equal(2, t.Root.CountRows(t.Tag));
            var tables = t.Graph.Engine.FunctionCount;
            Assert.True(t.Graph.RemoveScheduler(a));

            t.Root.Run(Schedule.RunWith(AddChoosingAll(t.Graph), copy));

            Assert.Equal(tables, t.Graph.Engine.FunctionCount);
            Assert.True(t.Root.Check(target.Of(7L)));
            Assert.Equal(1, t.Root.CountRows(target));
        }

        /// <summary>
        /// A run's observer is called once the step has completed. When it throws, the step's match has been applied
        /// and its worklist is empty, so once the scheduler is removed the next rule of the same columns takes it.
        /// </summary>
        [Fact]
        public void ARemovedSchedulersWorklistServesTheNextRuleAfterAStepWhoseObserverThrew()
        {
            var (t, _, _, copy) = TwoRulesOfOneNumber();
            t.Root.Assume(t.Num.Of(1L));
            var a = AddChoosingAll(t.Graph);
            var worklist = a.Schedule(t.Rules.Compiled[0]).Worklist;
            var options = new RunOptions { Observer = _ => throw new FormatException("observer") };
            Assert.Throws<FormatException>(() => t.Root.Run(Schedule.RunWith(a, t.Rules), options));
            Assert.Equal(1, t.Root.CountRows(t.Tag));
            Assert.True(t.Graph.RemoveScheduler(a));

            Assert.Same(worklist, AddChoosingAll(t.Graph).Schedule(copy.Compiled[0]).Worklist);
        }

        /// <summary>
        /// A step whose scheduler threw has staged nothing, so once the scheduler is removed the next rule of the same
        /// columns takes its worklist. The step runs in a child, since it faults its scope and a faulted root makes the
        /// graph unusable.
        /// </summary>
        [Fact]
        public void ARemovedSchedulersWorklistServesTheNextRuleAfterAStepWhoseSchedulerThrew()
        {
            var (t, _, _, copy) = TwoRulesOfOneNumber();
            t.Root.Assume(t.Num.Of(1L));
            t.Root.Freeze();
            using var child = t.Root.CreateChild();
            var a = t.Graph.AddScheduler(new DelegateScheduler((_, _) => throw new FormatException("scheduler")));
            var worklist = a.Schedule(t.Rules.Compiled[0]).Worklist;
            Assert.Throws<RuleEvaluationException>(() => child.Run(Schedule.RunWith(a, t.Rules)));
            Assert.True(t.Graph.RemoveScheduler(a));

            Assert.Same(worklist, AddChoosingAll(t.Graph).Schedule(copy.Compiled[0]).Worklist);
        }

        /// <summary>
        /// A <see cref="NodeTheory"/> with two rules whose matches are one number each, so that their worklists have
        /// the same columns: the one in <see cref="NodeTheory.Rules"/> tags a literal of each <c>num</c>, and the one
        /// in <c>copy</c> copies <c>source</c> into <c>target</c>.
        /// </summary>
        static (NodeTheory Theory, Relation<long> Source, Relation<long> Target, Ruleset Copy) TwoRulesOfOneNumber()
        {
            var t = new NodeTheory();
            t.Rules.DefineRule("a literal per number", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(t.Num.Of(x));
                rule.Then(t.Tag.Of(t.Lit.Of(x)));
            });
            var source = t.Graph.DefineRelation<long>("source");
            var target = t.Graph.DefineRelation<long>("target");
            var copy = t.Graph.DefineRuleset("copy");
            copy.DefineRule("copy", rule =>
            {
                var y = rule.Var<long>("y");
                rule.When(source.Of(y));
                rule.Then(target.Of(y));
            });
            return (t, source, target, copy);
        }

        /// <summary>
        /// Adds a scheduler that chooses every match.
        /// </summary>
        static RuleScheduler AddChoosingAll(EGraph graph) => graph.AddScheduler(new DelegateScheduler((_, matches) =>
        {
            matches.ChooseAll();
            return true;
        }));

        /// <summary>
        /// Moves the store's id counter so that <paramref name="left"/> ids remain.
        /// </summary>
        static void LeaveIds(EGraph graph, long left)
        {
            var store = graph.Engine.Store;
            store.Counters.IncrementBy(store.IdCounter, graph.Usage.IdLimit - left - store.Counters.Read(store.IdCounter));
            Assert.Equal(graph.Usage.IdLimit - left, graph.Usage.IdsReserved);
        }

        /// <summary>
        /// Moves the store's clock so that <paramref name="left"/> epochs remain.
        /// </summary>
        static void LeaveEpochs(EGraph graph, long left)
        {
            var store = graph.Engine.Store;
            store.Counters.IncrementBy(store.ClockCounter, graph.Usage.EpochLimit - left - graph.Usage.Epochs);
            Assert.Equal(graph.Usage.EpochLimit - left, graph.Usage.Epochs);
        }

    }

}
