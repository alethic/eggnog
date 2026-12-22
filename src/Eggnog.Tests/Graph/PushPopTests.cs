using System;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Graph
{

    /// <summary>
    /// Push levels of the root. A table, column type, ruleset, scheduler or query defined inside a push level is
    /// refused wherever it is used once the level is popped, with a message that names it and the popped level; a
    /// popped scheduler reports <see cref="RuleScheduler.IsRemoved"/> and a popped query
    /// <see cref="Query.IsDisposed"/>.
    /// </summary>
    /// <remarks>
    /// The levels here are opened and closed by hand, by the link a handle records its level from
    /// (<see cref="Scope.SetPushedFrame"/>), and marked popped by hand, with nothing of the graph saved or restored, so
    /// the handles defined inside stay in the graph.
    /// </remarks>
    public sealed class PushPopTests
    {

        static readonly Type[] Long = [typeof(long)];

        /// <summary>
        /// A rule over <c>num</c> that writes back what it reads.
        /// </summary>
        /// <param name="t">The theory.</param>
        /// <returns>The rule's definition.</returns>
        static Action<RuleBuilder> Echo(NodeTheory t) => r =>
        {
            var x = r.Var<long>("x");
            r.When(t.Num.Of(x));
            r.Then(t.Num.Of(x));
        };

        [Fact]
        public void ATableOfAPoppedLevelIsRefusedWhereverItIsUsed()
        {
            var t = new NodeTheory();
            t.Graph.Values.RegisterFn<long, long>();
            var held = t.Graph.DefineFunction<UnstableFn<long, long>>("held");
            var output = t.Graph.DefineFunction<long, long>("output");
            var level = PushByHand(t.Graph);
            var inside = t.Graph.DefineRelation<long>("inside");
            var lookup = t.Graph.DefineFunction<long, long>("lookup");
            var made = t.Graph.DefineConstructor<long, Node>("Made");
            t.Root.Assume(inside.Of(1L), lookup.Of(1L).Is(2L));
            Assert.True(t.Root.Check(inside.Of(1L)));
            PopByHand(t.Graph, level);
            var node = t.Root.Make(t.A.Of());
            var tables = t.Graph.Tables.Count;

            // Host reads and writes.
            Assert.Equal(Refused(Table("inside"), "table"), Assert.Throws<ArgumentException>(() => t.Root.Rows(inside)).Message);
            Assert.Equal(Refused(Table("inside"), "table"), Assert.Throws<ArgumentException>(() => t.Root.CountRows(inside)).Message);
            Assert.Equal(Table("inside"), Assert.Throws<ArgumentException>(() => t.Root.Check(inside.Of(1L))).Message);
            Assert.Equal(Table("lookup"), Assert.Throws<ArgumentException>(() => t.Root.TryGet(lookup.Of(1L), out _)).Message);
            Assert.Equal(Table("inside"), Assert.Throws<ArgumentException>(() => t.Root.Assume(inside.Of(2L))).Message);
            Assert.Equal(Table("inside"), Assert.Throws<ArgumentException>(() => t.Root.Delete(inside.Of(1L))).Message);
            Assert.Equal(Table("Made"), Assert.Throws<ArgumentException>(() => t.Root.Make(made.Of(1L))).Message);

            // Primitives over the tables, in a host read, in a host write and in a rule.
            var read = Primitive.CreateRead("read", Long, (ITableReader reader, ReadOnlySpan<object> args, out long result) =>
                reader.TryLookup(lookup, [args[0]], out result));
            var put = Primitive.CreateWrite("put", Long, (ITableWriter writer, ReadOnlySpan<object> args, out long result) =>
            {
                writer.Set(lookup, [args[0]], (long)args[0]);
                result = 0;
                return true;
            });
            var reading = Assert.Throws<RuleEvaluationException>(() => t.Root.Check(read.Of(1L).Is(2L)));
            Assert.Equal("primitive 'read' threw ArgumentException: " + Refused(Table("lookup"), "table"), reading.Message);
            var writing = Assert.Throws<RuleEvaluationException>(() => t.Root.Assume(output.Of(0L).Is(put.Of(3L))));
            Assert.Equal("primitive 'put' threw ArgumentException: " + Refused(Table("lookup"), "table"), writing.Message);
            var puts = t.Graph.DefineRuleset("puts");
            puts.DefineRule("put", r => r.Then(output.Of(1L).Is(put.Of(4L))));
            var running = Assert.Throws<RuleEvaluationException>(() => t.Root.Run(puts));
            Assert.Contains(Refused(Table("lookup"), "table"), running.Message, StringComparison.Ordinal);
            Assert.False(t.Root.TryGet(output.Of(0L), out _));
            Assert.False(t.Root.TryGet(output.Of(1L), out _));

            // A function value's target.
            var target = Assert.Throws<ArgumentException>(() => t.Root.Assume(held.Of().Is(UnstableFn.Of<long, long>(lookup))));
            Assert.Contains(Table("lookup"), target.Message, StringComparison.Ordinal);

            // Rules, queries and until conditions.
            var rule = Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineRule("reads inside", r =>
            {
                var x = r.Var<long>("x");
                r.When(inside.Of(x));
                r.Then(t.Num.Of(x));
            }));
            Assert.Equal("table 'inside' was defined inside a push level that has been popped", rule.Message);
            Assert.Empty(t.Rules.Rules);
            var query = Assert.Throws<RuleDefinitionException>(() =>
                t.Graph.DefineQuery("reads inside", q => q.When(inside.Of(q.Var<long>("x")))));
            Assert.Equal("table 'inside' was defined inside a push level that has been popped", query.Message);
            foreach (var (condition, table) in new (Fact, string)[] { (inside.Of(1L), "inside"), (lookup.Of(1L).Is(2L), "lookup") })
            {
                var until = Assert.Throws<ArgumentException>(() => t.Root.Run(Schedule.Until(t.Rules, condition)));
                var why = $"table '{table}' was defined inside a push level that has been popped";
                var refusal = $"An until condition cannot be checked in scope 'root': {why}: {condition}.";
                Assert.Equal(Refused(refusal, "schedule"), until.Message);
            }

            // A merge and a cost model.
            var merge = FunctionMerge.Expression<long>((old, @new) => lookup.Of(old));
            var merging = Assert.Throws<ArgumentException>(() => t.Graph.DefineFunction<long, long>("merging", merge));
            var lowering = $"The merge {merge.Name} of 'merging': table 'lookup' was defined inside a push level that has been popped.";
            Assert.Equal(Refused(lowering, "merge"), merging.Message);
            Assert.Equal(tables, t.Graph.Tables.Count);
            var costed = Assert.Throws<ArgumentException>(() => t.Root.CreateExtractor(CostModel.Default.With(made, 2)));
            Assert.Equal(Table("Made"), costed.Message);
            var unextractable = Assert.Throws<ArgumentException>(() => t.Root.CreateExtractor(CostModel.Default.Unextractable(made)));
            Assert.Equal(Table("Made"), unextractable.Message);
            Assert.Equal(1UL, t.Root.Extract(node).Cost);

            // A table defined after the level closed records no level.
            var after = t.Graph.DefineRelation<long>("after");
            t.Root.Assume(after.Of(1L));
            Assert.Equal(1, t.Root.CountRows(after));
        }

        [Fact]
        public void AColumnTypeOfAPoppedLevelIsRefusedWhereverItIsUsed()
        {
            var t = new NodeTheory();
            var shade = t.Graph.Values.RegisterEnum<Shade>();
            var shaded = t.Graph.DefineRelation<Shade>("shaded");
            var rank = Primitive.Create<Shade, long, long>("rank", (s, x) => x);
            t.Root.Assume(shaded.Of(Shade.Dark));
            var node = t.Root.Make(t.A.Of());
            var tables = t.Graph.Tables.Count;

            // The type alone is marked popped: the table over it is not, so each use reaches the type's check.
            shade.Level = PoppedLevel();
            const string Popped = "Column type Shade was registered inside a push level that has been popped.";

            Assert.Equal(Popped, Assert.Throws<ArgumentException>(() => t.Graph.DefineRelation<Shade>("later")).Message);
            Assert.Equal(tables, t.Graph.Tables.Count);
            Assert.Equal(Popped, Assert.Throws<ArgumentException>(() => t.Root.Check(shaded.Of(Shade.Dark))).Message);
            Assert.Equal(Popped, Assert.Throws<ArgumentException>(() => t.Root.Assume(shaded.Of(Shade.Bright))).Message);
            var condition = shaded.Of(Shade.Dark);
            var until = Assert.Throws<ArgumentException>(() => t.Root.Run(Schedule.Until(t.Rules, condition)));
            var refusal = $"An until condition cannot be checked in scope 'root': {Popped}: {condition}.";
            Assert.Equal(Refused(refusal, "schedule"), until.Message);
            var merge = FunctionMerge.Expression<long>((old, @new) => rank.Of(Shade.Dark, old));
            var merging = Assert.Throws<ArgumentException>(() => t.Graph.DefineFunction<long, long>("ranked", merge));
            Assert.Equal(Refused(Popped, "merge"), merging.Message);
            Assert.Equal(tables, t.Graph.Tables.Count);
            var costed = Assert.Throws<ArgumentException>(() => t.Root.CreateExtractor(CostModel.Default.WithValueCost(shade, 3)));
            Assert.Equal(Popped, costed.Message);
            Assert.Equal(1UL, t.Root.Extract(node).Cost);

            // A rule's constant, and an equality of two constants, which holds whatever the match and is otherwise
            // dropped.
            const string Clause = "column type Shade was registered inside a push level that has been popped";
            var constant = Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineRule("constant", r =>
            {
                r.When(shaded.Of(Shade.Dark));
                r.Then(t.Num.Of(1L));
            }));
            Assert.Equal(Clause, constant.Message);
            var equal = Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineRule("equal", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x), ((Term<Shade>)Shade.Dark).Is(Shade.Dark));
                r.Then(t.Num.Of(x));
            }));
            Assert.Equal(Clause, equal.Message);
            Assert.Empty(t.Rules.Rules);
        }

        [Fact]
        public void ARulesetOfAPoppedLevelIsRefusedWhereverItIsUsed()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));
            var level = PushByHand(t.Graph);
            var inside = t.Graph.DefineRuleset("inside");
            inside.DefineRule("echo", Echo(t));
            PopByHand(t.Graph, level);
            var version = t.Root.Version;
            const string Popped = "Ruleset 'inside' was defined inside a push level that has been popped.";

            Assert.Equal(Refused(Popped, "schedule"), Assert.Throws<ArgumentException>(() => t.Root.Run(inside)).Message);
            var sequence = Assert.Throws<ArgumentException>(() => t.Root.Run(Schedule.Sequence(t.Rules, inside)));
            Assert.Equal(Refused(Popped, "schedule"), sequence.Message);
            Assert.Equal(version, t.Root.Version);

            // The ruleset is the receiver of a global rule, and the argument of a local one.
            Assert.Equal(Popped, Assert.Throws<InvalidOperationException>(() => inside.DefineRule("global", Echo(t))).Message);
            var global = Assert.Throws<InvalidOperationException>(() => inside.DefineBiRewrite<Node>("both", r => (t.A.Of(), t.B.Of())));
            Assert.Equal(Popped, global.Message);
            Assert.Single(inside.Rules);
            var local = Assert.Throws<ArgumentException>(() => t.Root.DefineRule(inside, "local", Echo(t)));
            Assert.Equal(Refused(Popped, "ruleset"), local.Message);
            var both = Assert.Throws<ArgumentException>(() => t.Root.DefineBiRewrite<Node>(inside, "both", r => (t.A.Of(), t.B.Of())));
            Assert.Equal(Refused(Popped, "ruleset"), both.Message);
            Assert.Empty(t.Root.LocalRules);

            // A ruleset defined after the level closed records no level.
            var after = t.Graph.DefineRuleset("after");
            after.DefineRule("echo", Echo(t));
            t.Root.Run(after);
        }

        [Fact]
        public void ASchedulerOfAPoppedLevelReportsItselfRemovedAndIsRefused()
        {
            var t = new NodeTheory();
            t.Rules.DefineRule("lit", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(t.Tag.Of(t.Lit.Of(x)));
            });
            t.Root.Assume(t.Num.Of(1L));
            var level = PushByHand(t.Graph);
            var scheduler = t.Graph.AddScheduler(new BackOffScheduler());
            var step = Schedule.RunWith(scheduler, t.Rules);
            t.Root.Run(step);
            var scheduled = scheduler.ScheduledRuleCount;
            Assert.Equal(1, scheduled);
            Assert.False(scheduler.IsRemoved);
            PopByHand(t.Graph, level);
            var version = t.Root.Version;
            const string Popped = "Scheduler scheduler0 was added inside a push level that has been popped.";

            Assert.True(scheduler.IsRemoved);
            Assert.Equal(Refused(Popped, "scheduler"), Assert.Throws<ArgumentException>(() => Schedule.RunWith(scheduler, t.Rules)).Message);
            Assert.Equal(Popped, Assert.Throws<ArgumentException>(() => t.Root.Run(step)).Message);
            Assert.Equal(version, t.Root.Version);
            Assert.Equal(Popped, Assert.Throws<InvalidOperationException>(() => scheduler.Schedule(t.Rules.Compiled[0])).Message);

            // A removal frees nothing: the scheduled forms went with the level.
            Assert.Equal(Refused(Popped, "scheduler"), Assert.Throws<ArgumentException>(() => t.Graph.RemoveScheduler(scheduler)).Message);
            Assert.Equal(scheduled, scheduler.ScheduledRuleCount);

            // A scheduler added after the level closed records no level.
            var after = t.Graph.AddScheduler(new BackOffScheduler());
            Assert.False(after.IsRemoved);
            t.Root.Run(Schedule.RunWith(after, t.Rules));
            Assert.True(t.Graph.RemoveScheduler(after));
        }

        [Fact]
        public void AQueryOfAPoppedLevelReportsItselfDisposedAndIsRefused()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));
            var level = PushByHand(t.Graph);
            var inside = t.Graph.DefineQuery("inside", q => q.When(t.Num.Of(q.Var<long>("x"))));
            var gone = t.Graph.DefineQuery("gone", q => q.When(t.Num.Of(q.Var<long>("x"))));
            Assert.Equal(1, t.Root.Count(inside));
            Assert.False(inside.IsDisposed);
            gone.Dispose();
            PopByHand(t.Graph, level);
            var variant = inside.Compiled.Variants.Default!;
            const string Popped = "Query 'inside' is not defined: it was defined inside a push level that has been popped.";

            Assert.True(inside.IsDisposed);
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Any(inside)).Message);
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Count(inside)).Message);
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.ForEachMatch(inside, _ => true)).Message);
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => inside.Compiled.Acquire()).Message);
            Assert.Equal(0, inside.Compiled.Users);

            // Disposing it frees nothing and queues nothing: its variant went with the level.
            inside.Dispose();
            Assert.True(inside.IsDisposed);
            Assert.False(inside.Compiled.IsFreed);
            Assert.DoesNotContain(t.Graph.DeferredFrees, entry => ReferenceEquals(entry.Owner, inside.Compiled));
            Assert.Same(variant, inside.Compiled.Variants.Default);
            Assert.True(t.Graph.VariantsByDescription.ContainsKey(variant.Description));

            // One disposed inside the level reports the level, not the disposal.
            var gonePopped = "Query 'gone' is not defined: it was defined inside a push level that has been popped.";
            Assert.Equal(Refused(gonePopped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Any(gone)).Message);
            Assert.Equal(Refused(gonePopped, "query"), Assert.Throws<ArgumentException>(() => gone.Compiled.Acquire()).Message);

            // A query defined after the level closed records no level.
            var after = t.Graph.DefineQuery("after", q => q.When(t.Num.Of(q.Var<long>("x"))));
            Assert.Equal(1, t.Root.Count(after));
            Assert.False(after.IsDisposed);
        }

        /// <summary>
        /// A query of a popped level run on a root that another thread's run holds reports the popped level, not the
        /// busy root: the level is tested before the call enters the scope's guard, as the graph is, where a disposal
        /// is found only once the query is acquired under the guard.
        /// </summary>
        [Fact]
        public void AQueryOfAPoppedLevelOnABusyRootReportsThePoppedLevel()
        {
            using var run = new BlockingRun();
            var level = PushByHand(run.Graph);
            var seeds = run.Graph.DefineQuery("seeds", q => q.When(run.Seed.Of(q.Var<long>("x"))));
            PopByHand(run.Graph, level);
            run.Start();
            const string Popped = "Query 'seeds' is not defined: it was defined inside a push level that has been popped.";

            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => run.Graph.Root.Any(seeds)).Message);
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => run.Graph.Root.Count(seeds)).Message);
            var matching = Assert.Throws<ArgumentException>(() => run.Graph.Root.ForEachMatch(seeds, _ => true));
            Assert.Equal(Refused(Popped, "query"), matching.Message);
            Assert.Equal(0, seeds.Compiled.Users);

            run.Finish();
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => run.Graph.Root.Any(seeds)).Message);
        }

        /// <summary>
        /// The refusal of a table defined inside a popped level.
        /// </summary>
        /// <param name="name">The table's name.</param>
        /// <returns>The message.</returns>
        static string Table(string name) => $"Table '{name}' was defined inside a push level that has been popped.";

        /// <summary>
        /// The message of an <see cref="ArgumentException"/> of <paramref name="message"/> for a parameter.
        /// </summary>
        /// <param name="message">The exception's own message.</param>
        /// <param name="parameter">The parameter's name.</param>
        /// <returns>The message with the parameter's name.</returns>
        static string Refused(string message, string parameter) => new ArgumentException(message, parameter).Message;

        /// <summary>
        /// Opens a push level on the root by hand: only the link each handle defined meanwhile records its level from.
        /// Nothing of the graph is saved.
        /// </summary>
        /// <param name="graph">The graph.</param>
        /// <returns>The level's token.</returns>
        static PushLevel PushByHand(EGraph graph)
        {
            var level = new PushLevel(1);
            graph.Root.SetPushedFrame(new RootFrame(level));
            return level;
        }

        /// <summary>
        /// Closes the level opened by hand and marks it popped. Nothing of the graph is restored, so the handles
        /// defined inside stay in the graph.
        /// </summary>
        /// <param name="graph">The graph.</param>
        /// <param name="level">The level's token.</param>
        static void PopByHand(EGraph graph, PushLevel level)
        {
            graph.Root.SetPushedFrame(null);
            level.MarkPopped();
        }

        /// <summary>
        /// Gets the token of a level that has been popped, for a handle to be given by hand.
        /// </summary>
        /// <returns>The token.</returns>
        static PushLevel PoppedLevel()
        {
            var level = new PushLevel(1);
            level.MarkPopped();
            return level;
        }

    }

}
