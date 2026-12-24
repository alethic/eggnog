using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Graph
{

    /// <summary>
    /// Push levels of the root (<see cref="EGraph.Push"/>, <see cref="EGraph.Pop"/>). Push and Pop open and close the
    /// levels they are asked for, all or none for a push, and a pop puts back what its push saved: the rows, unions and
    /// definitions made inside the level go, their names free again, and the ids the level gave out are given out
    /// again, so that a run after the pop is the run of a graph that never pushed, and the root's chain of origins
    /// stays one origin per open level and its first. Both are refused from a user delegate the engine runs or a
    /// definition runs under its locks, from a run observer, from inside another call of the root, and on a frozen or
    /// faulted root, and a root that holds a level does not freeze. A push that fails closes the levels it opened; when
    /// it cannot, the root is faulted, with the levels it did not close left open. A pop that fails once the engine has
    /// put back its copy of the level faults the root as well. A merge failure that a push's catch-up records, or one
    /// recorded before the push, stays recorded, and the root's next call that reports one reports it, inside the level
    /// or after its pop: with the library's detail, or with the engine's message where the library recorded none. A
    /// table, column type, ruleset, scheduler or query defined inside a push level is refused wherever it is used once
    /// the level is popped, with a message that names it and the popped level; a popped scheduler reports
    /// <see cref="RuleScheduler.IsRemoved"/> and a popped query <see cref="Query.IsDisposed"/>. A set, pair, vector,
    /// map or multiset type registration that another thread starts while a pop holds the graph waits for the pop and
    /// registers over the types and the container environment it leaves.
    /// </summary>
    /// <remarks>
    /// The tests of the places a popped handle is refused open and close their levels by hand, by the link a handle
    /// records its level from (<see cref="Scope.SetPushedFrame"/>), and mark them popped by hand, with nothing of the
    /// graph saved or restored, so the handles defined inside stay in the graph. The others call Push and Pop, among
    /// them the tests of the definitions a pop takes away, whose handles are refused as those of the levels made by
    /// hand are, and the test of a column type's own handle, whose type is registered again after the pop.
    /// </remarks>
    public sealed class PushPopTests
    {

        const string Marked = "Not allowed from a primitive, lattice, filter, cost function or scheduler";

        const string FromADefinition = "Not allowed from a user delegate that a definition runs, such as a constant's Equals or GetHashCode";

        const string TooMuch = "Tried to pop too much";

        const string Unregistered = "Type Point is not registered; call ValueStore.Register.";

        /// <summary>
        /// The refusal of a class made inside a popped level, after its id.
        /// </summary>
        const string ClassPopped = "was made inside a push level that has been popped, which gives its id out again";

        static readonly Type[] Long = [typeof(long)];

        static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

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
            Assert.Equal(ArgumentRefusal.Message(Table("inside"), "table"), Assert.Throws<ArgumentException>(() => t.Root.Rows(inside)).Message);
            Assert.Equal(ArgumentRefusal.Message(Table("inside"), "table"), Assert.Throws<ArgumentException>(() => t.Root.CountRows(inside)).Message);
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
            Assert.Equal("primitive 'read' threw ArgumentException: " + ArgumentRefusal.Message(Table("lookup"), "table"), reading.Message);
            var writing = Assert.Throws<RuleEvaluationException>(() => t.Root.Assume(output.Of(0L).Is(put.Of(3L))));
            Assert.Equal("primitive 'put' threw ArgumentException: " + ArgumentRefusal.Message(Table("lookup"), "table"), writing.Message);
            var puts = t.Graph.DefineRuleset("puts");
            puts.DefineRule("put", r => r.Then(output.Of(1L).Is(put.Of(4L))));
            var running = Assert.Throws<RuleEvaluationException>(() => t.Root.Run(puts));
            Assert.Contains(ArgumentRefusal.Message(Table("lookup"), "table"), running.Message, StringComparison.Ordinal);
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
                Assert.Equal(ArgumentRefusal.Message(refusal, "schedule"), until.Message);
            }

            // A merge and a cost model.
            var merge = FunctionMerge.Expression<long>((old, @new) => lookup.Of(old));
            var merging = Assert.Throws<ArgumentException>(() => t.Graph.DefineFunction<long, long>("merging", merge));
            var lowering = $"The merge {merge.Name} of 'merging': table 'lookup' was defined inside a push level that has been popped.";
            Assert.Equal(ArgumentRefusal.Message(lowering, "merge"), merging.Message);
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
            Assert.Equal(ArgumentRefusal.Message(refusal, "schedule"), until.Message);
            var merge = FunctionMerge.Expression<long>((old, @new) => rank.Of(Shade.Dark, old));
            var merging = Assert.Throws<ArgumentException>(() => t.Graph.DefineFunction<long, long>("ranked", merge));
            Assert.Equal(ArgumentRefusal.Message(Popped, "merge"), merging.Message);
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

        /// <summary>
        /// A column type registered inside a push level refuses, once the level is popped, to format or compare values
        /// through its own handle, as every use of it is refused: a type with an order, one without, which orders by
        /// cells the pop took back, and a function sort. A conflict's message over its values still forms. The handle
        /// still refuses once its type is registered again, and the new handle works, one without an order by cells of
        /// its own; a type registered before the push answers after the pop as it did inside the level.
        /// </summary>
        [Fact]
        public void AColumnTypeOfAPoppedLevelRefusesToFormatAndCompareThroughItsOwnHandle()
        {
            var graph = new EGraph();
            var root = graph.Root;
            var points = graph.Values.Register<Point>("Point");
            var placed = graph.DefineRelation<Point>("placed");
            var before = graph.DefineFunction<long, long>("before");
            var value = UnstableFn.Of<long, long>(before);
            root.Assume(placed.Of(new Point(1, 1)));

            graph.Push();
            var ranked = graph.Values.Register<Ranked>("Ranked");
            var opaque = graph.Values.Register<Opaque>("Opaque");
            var fns = graph.Values.RegisterFn<long, long>();
            var weight = graph.DefineFunction<Opaque, long>("weight");
            root.Assume(graph.DefineRelation<Opaque>("held").Of(new Opaque(1)), placed.Of(new Point(2, 2)));
            Assert.Equal(-1, ranked.Compare(new Ranked(1), new Ranked(2)));
            Assert.Equal(-1, opaque.Compare(new Opaque(1), new Opaque(2)));
            Assert.Equal("(unstable-fn \"before\")", fns.Format(value));
            Assert.Equal(1, points.Compare(new Point(2, 2), new Point(1, 1)));
            graph.Pop();

            AssertHandleRefuses(ranked, new Ranked(1), new Ranked(2));
            AssertHandleRefuses(opaque, new Opaque(1), new Opaque(2));
            AssertHandleRefuses(fns, value, value);

            // A conflict's message formats the type's values as rendering does, past the handle's refusal.
            var conflict = new FactConflictException(weight, [new Opaque(1)], 1L, 2L);
            var described = "Function 'weight' has no lattice and already holds 1 at (weight Opaque { X = 1 }); 2 conflicts with it, and was not written.";
            Assert.Equal(described, conflict.Message);

            // Registered again: a new handle beside the old one, which still refuses. Only Opaque(2) has a cell of the
            // new registration, so Opaque(1), which has none, comes after it.
            var rankedAgain = graph.Values.Register<Ranked>("Ranked");
            var opaqueAgain = graph.Values.Register<Opaque>("Opaque");
            var fnsAgain = graph.Values.RegisterFn<long, long>();
            root.Assume(graph.DefineRelation<Opaque>("held").Of(new Opaque(2)));
            Assert.NotSame(opaque, opaqueAgain);
            AssertHandleRefuses(ranked, new Ranked(1), new Ranked(2));
            AssertHandleRefuses(opaque, new Opaque(1), new Opaque(2));
            AssertHandleRefuses(fns, value, value);
            Assert.Equal(-1, rankedAgain.Compare(new Ranked(1), new Ranked(2)));
            Assert.Equal("Ranked { Value = 1 }", rankedAgain.Format(new Ranked(1)));
            Assert.Equal(1, opaqueAgain.Compare(new Opaque(1), new Opaque(2)));
            Assert.Equal("Opaque { X = 1 }", ((ColumnType)opaqueAgain).Format(new Opaque(1)));
            Assert.Equal("(unstable-fn \"before\")", fnsAgain.Format(value));
            Assert.Equal(0, fnsAgain.Compare(value, value));

            // A type registered before the push.
            Assert.Equal(1, points.Compare(new Point(2, 2), new Point(1, 1)));
            Assert.Equal("Point { X = 2, Y = 2 }", points.Format(new Point(2, 2)));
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

            Assert.Equal(ArgumentRefusal.Message(Popped, "schedule"), Assert.Throws<ArgumentException>(() => t.Root.Run(inside)).Message);
            var sequence = Assert.Throws<ArgumentException>(() => t.Root.Run(Schedule.Sequence(t.Rules, inside)));
            Assert.Equal(ArgumentRefusal.Message(Popped, "schedule"), sequence.Message);
            Assert.Equal(version, t.Root.Version);

            // The ruleset is the receiver of a global rule, and the argument of a local one.
            Assert.Equal(Popped, Assert.Throws<InvalidOperationException>(() => inside.DefineRule("global", Echo(t))).Message);
            var global = Assert.Throws<InvalidOperationException>(() => inside.DefineBiRewrite<Node>("both", r => (t.A.Of(), t.B.Of())));
            Assert.Equal(Popped, global.Message);
            Assert.Single(inside.Rules);
            var local = Assert.Throws<ArgumentException>(() => t.Root.DefineRule(inside, "local", Echo(t)));
            Assert.Equal(ArgumentRefusal.Message(Popped, "ruleset"), local.Message);
            var both = Assert.Throws<ArgumentException>(() => t.Root.DefineBiRewrite<Node>(inside, "both", r => (t.A.Of(), t.B.Of())));
            Assert.Equal(ArgumentRefusal.Message(Popped, "ruleset"), both.Message);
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
            Assert.Equal(ArgumentRefusal.Message(Popped, "scheduler"), Assert.Throws<ArgumentException>(() => Schedule.RunWith(scheduler, t.Rules)).Message);
            Assert.Equal(ArgumentRefusal.Message(Popped, "schedule"), Assert.Throws<ArgumentException>(() => t.Root.Run(step)).Message);
            Assert.Equal(version, t.Root.Version);
            Assert.Equal(Popped, Assert.Throws<InvalidOperationException>(() => scheduler.Schedule(t.Rules.Compiled[0])).Message);

            // A removal frees nothing: the scheduled forms went with the level.
            Assert.Equal(ArgumentRefusal.Message(Popped, "scheduler"), Assert.Throws<ArgumentException>(() => t.Graph.RemoveScheduler(scheduler)).Message);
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
            Assert.Equal(ArgumentRefusal.Message(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Any(inside)).Message);
            Assert.Equal(ArgumentRefusal.Message(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Count(inside)).Message);
            Assert.Equal(ArgumentRefusal.Message(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.ForEachMatch(inside, _ => true)).Message);
            Assert.Equal(ArgumentRefusal.Message(Popped, "query"), Assert.Throws<ArgumentException>(() => inside.Compiled.Acquire()).Message);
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
            Assert.Equal(ArgumentRefusal.Message(gonePopped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Any(gone)).Message);
            Assert.Equal(ArgumentRefusal.Message(gonePopped, "query"), Assert.Throws<ArgumentException>(() => gone.Compiled.Acquire()).Message);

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

            Assert.Equal(ArgumentRefusal.Message(Popped, "query"), Assert.Throws<ArgumentException>(() => run.Graph.Root.Any(seeds)).Message);
            Assert.Equal(ArgumentRefusal.Message(Popped, "query"), Assert.Throws<ArgumentException>(() => run.Graph.Root.Count(seeds)).Message);
            var matching = Assert.Throws<ArgumentException>(() => run.Graph.Root.ForEachMatch(seeds, _ => true));
            Assert.Equal(ArgumentRefusal.Message(Popped, "query"), matching.Message);
            Assert.Equal(0, seeds.Compiled.Users);

            run.Finish();
            Assert.Equal(ArgumentRefusal.Message(Popped, "query"), Assert.Throws<ArgumentException>(() => run.Graph.Root.Any(seeds)).Message);
        }

        /// <summary>
        /// A push opens its count of levels, nested in those open, and a pop closes its count, the innermost first; a
        /// count of 0 does nothing. A pop of more levels than are open closes those it finds, then throws egglog's
        /// "Tried to pop too much", as egglog's pop loop does. A negative count is refused.
        /// </summary>
        [Fact]
        public void PushAndPopOpenAndCloseTheirCountOfLevels()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));

            t.Graph.Push(0);
            Assert.Equal(0, Depth(t));
            Assert.Same(t.Graph.RootOrigin, t.Root.Origin);
            t.Graph.Push();
            Assert.Equal(1, Depth(t));
            t.Graph.Push(2);
            Assert.Equal(3, Depth(t));
            Assert.Equal(3, t.Graph.Engine.Store.OpenLevels);
            Assert.True(t.Root.Origin.IsPush);
            Assert.Equal(3, t.Root.Origin.Depth);
            t.Graph.Pop(0);
            Assert.Equal(3, Depth(t));
            t.Graph.Pop();
            Assert.Equal(2, Depth(t));
            Assert.Equal(2, t.Root.Origin.Depth);

            Assert.Equal(TooMuch, Assert.Throws<InvalidOperationException>(() => t.Graph.Pop(3)).Message);
            Assert.Equal(0, Depth(t));
            Assert.Equal(0, t.Graph.Engine.Store.OpenLevels);
            Assert.Same(t.Graph.RootOrigin, t.Root.Origin);
            Assert.Equal(TooMuch, Assert.Throws<InvalidOperationException>(() => t.Graph.Pop()).Message);
            Assert.False(t.Root.IsFaulted);

            Assert.Equal("count", Assert.Throws<ArgumentOutOfRangeException>(() => t.Graph.Push(-1)).ParamName);
            Assert.Equal("count", Assert.Throws<ArgumentOutOfRangeException>(() => t.Graph.Pop(-1)).ParamName);
            Assert.Equal(0, Depth(t));
            Assert.True(t.Root.Check(t.Num.Of(1L)));
        }

        /// <summary>
        /// A pop puts back the rows, unions and definitions its push saved, level by level: what a level wrote or
        /// defined goes at its pop, and what an outer level holds stays until that level's pop.
        /// </summary>
        [Fact]
        public void APopPutsBackWhatItsPushSaved()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            var tables = t.Graph.Tables.ToArray();
            var rulesets = t.Graph.Rulesets.ToArray();

            t.Graph.Push();
            t.Root.Assume(t.Num.Of(2L));
            Assert.True(t.Root.Union(a, b));
            var inside = t.Graph.DefineRelation<long>("inside");
            var insideRules = t.Graph.DefineRuleset("inside rules");
            var local = t.Root.DefineRule(t.Rules, "local", Echo(t));
            var query = t.Graph.DefineQuery("inside query", q => q.When(inside.Of(q.Var<long>("x"))));
            var scheduler = t.Graph.AddScheduler(new BackOffScheduler());
            t.Graph.Values.Register<Opaque>("Opaque");
            t.Graph.Push();
            t.Root.Assume(t.Num.Of(3L), inside.Of(3L));
            Assert.True(t.Root.Check(t.Num.Of(1L), t.Num.Of(2L), t.Num.Of(3L)));
            Assert.Equal(1, t.Root.Count(query));

            t.Graph.Pop();
            Assert.False(t.Root.Check(t.Num.Of(3L)));
            Assert.True(t.Root.Check(t.Num.Of(1L), t.Num.Of(2L)));
            Assert.Equal(0, t.Root.CountRows(inside));
            Assert.Equal(0, t.Root.Count(query));
            Assert.True(t.Root.AreEqual(a, b));
            Assert.Same(local, Assert.Single(t.Root.LocalRules));
            Assert.False(scheduler.IsRemoved);

            t.Graph.Pop();
            Assert.True(t.Root.Check(t.Num.Of(1L)));
            Assert.False(t.Root.Check(t.Num.Of(2L)));
            Assert.False(t.Root.AreEqual(a, b));
            Assert.Equal(tables, t.Graph.Tables);
            Assert.Equal(rulesets, t.Graph.Rulesets);
            Assert.Empty(t.Root.LocalRules);
            Assert.True(query.IsDisposed);
            Assert.True(scheduler.IsRemoved);
            Assert.False(t.Graph.Values.TryGetType<Opaque>(out _));
            Assert.Equal(ArgumentRefusal.Message(Table("inside"), "table"), Assert.Throws<ArgumentException>(() => t.Root.CountRows(inside)).Message);
            var popped = "Ruleset 'inside rules' was defined inside a push level that has been popped.";
            Assert.Equal(ArgumentRefusal.Message(popped, "schedule"), Assert.Throws<ArgumentException>(() => t.Root.Run(insideRules)).Message);

            // The names are free again.
            var again = t.Graph.DefineRelation<long>("inside");
            t.Graph.DefineRuleset("inside rules");
            t.Graph.DefineQuery("inside query", q => q.When(again.Of(q.Var<long>("x"))));
            t.Graph.Values.Register<Opaque>("Opaque");
            t.Root.Assume(again.Of(4L));
            Assert.Equal(1, t.Root.CountRows(again));
        }

        /// <summary>
        /// The tables defined inside a push level go at its pop, as egglog's pop puts back the clone its push kept: a
        /// relation, a function, a constructor and a nullary function. The graph's tables are those of the push, each
        /// handle defined inside is refused with the message that names it and the popped level, and each name, taken
        /// inside the level, is free again after it, the nullary function's as in egglog's
        /// <c>(push) (let x 1) (pop) (let x 1)</c> (tests/integration_test.rs, <c>test_shadowing_push</c>).
        /// </summary>
        [Fact]
        public void TablesDefinedInsideALevelGoAtItsPopAndTheirNamesAreFreeAgain()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var tables = t.Graph.Tables.ToArray();

            t.Graph.Push();
            var seen = t.Graph.DefineRelation<long>("seen");
            var size = t.Graph.DefineFunction<Node, long>("size");
            var leaf = t.Graph.DefineConstructor<long, Node>("Leaf");
            var x = t.Graph.DefineFunction<long>("x");
            t.Root.Assume(seen.Of(1L), size.Of(a).Is(2L), x.Of().Is(1L));
            t.Root.Make(leaf.Of(3L));
            var taken = Assert.Throws<ArgumentException>(() => t.Graph.DefineFunction<long>("x"));
            Assert.Equal(ArgumentRefusal.Message("A table named 'x' is already defined.", "name"), taken.Message);
            t.Graph.Pop();

            Assert.Equal(tables, t.Graph.Tables);
            Assert.Equal(ArgumentRefusal.Message(Table("seen"), "table"), Assert.Throws<ArgumentException>(() => t.Root.CountRows(seen)).Message);
            Assert.Equal(Table("seen"), Assert.Throws<ArgumentException>(() => t.Root.Check(seen.Of(1L))).Message);
            Assert.Equal(Table("size"), Assert.Throws<ArgumentException>(() => t.Root.TryGet(size.Of(a), out _)).Message);
            Assert.Equal(Table("Leaf"), Assert.Throws<ArgumentException>(() => t.Root.Make(leaf.Of(3L))).Message);
            Assert.Equal(Table("x"), Assert.Throws<ArgumentException>(() => t.Root.TryGet(x.Of(), out _)).Message);
            Assert.Equal(Table("x"), Assert.Throws<ArgumentException>(() => t.Root.Assume(x.Of().Is(1L))).Message);

            // Each name is defined again, the nullary function's as egglog's second let.
            var seenAgain = t.Graph.DefineRelation<long>("seen");
            var sizeAgain = t.Graph.DefineFunction<Node, long>("size");
            var leafAgain = t.Graph.DefineConstructor<long, Node>("Leaf");
            var xAgain = t.Graph.DefineFunction<long>("x");
            t.Root.Assume(seenAgain.Of(1L), sizeAgain.Of(a).Is(2L), xAgain.Of().Is(1L));
            t.Root.Make(leafAgain.Of(3L));
            Assert.Equal(tables.Concat(new TableHandle[] { seenAgain, sizeAgain, leafAgain, xAgain }), t.Graph.Tables);
            Assert.True(t.Root.Check(seenAgain.Of(1L)));
            Assert.True(t.Root.TryGet(sizeAgain.Of(a), out var two));
            Assert.Equal(2L, two);
            Assert.True(t.Root.TryGet(xAgain.Of(), out var one));
            Assert.Equal(1L, one);
            Assert.Equal(1, t.Root.CountRows(leafAgain));
        }

        /// <summary>
        /// The ids a push level gave out are given out again after its pop, which puts back the counters its push
        /// saved: a table defined after the pop is the engine function, at the place in declaration order, that the
        /// level's table was, and the next class made takes the cell of the class the level made. That class is refused
        /// after the pop, before and after its cell is given out again, though it equals the new class, as a value
        /// compares by its graph and cell alone.
        /// </summary>
        [Fact]
        public void IdsGivenOutInsideALevelAreGivenOutAgainAfterItsPop()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());

            t.Graph.Push();
            var inside = t.Graph.DefineRelation<long>("inside");
            var made = t.Root.Make(t.B.Of());
            t.Graph.Pop();

            var after = t.Graph.DefineRelation<long>("after");
            Assert.Equal(inside.Function, after.Function);
            Assert.Equal(inside.Index, after.Index);
            var popped = $"class {made.Id} {ClassPopped}";
            Assert.StartsWith(popped, Assert.Throws<ArgumentException>(() => t.Root.Find(made)).Message, StringComparison.Ordinal);

            var next = t.Root.Make(t.Lit.Of(1L));
            Assert.Equal(made, next);
            Assert.Equal(made.Id.ToString(), next.Id.ToString());
            Assert.Equal(next, t.Root.Find(next));
            Assert.True(t.Root.AreEqual(next, t.Lit.Of(1L)));
            Assert.StartsWith(popped, Assert.Throws<ArgumentException>(() => t.Root.Find(made)).Message, StringComparison.Ordinal);
            Assert.Equal(a, t.Root.Find(a));
        }

        /// <summary>
        /// The rules defined inside a push level go at its pop, with the rulesets defined there: a global rule and a
        /// birewrite of a ruleset defined before the push, and a rule and a birewrite local to the root. The ruleset's
        /// rules, the root's local rules and the graph's rulesets are those of the push, so a run after the pop fires
        /// none of them; a ruleset defined inside is refused with the message that names it and the popped level, and
        /// its name, taken inside, is free again. The same rules defined again after the pop fire.
        /// </summary>
        [Fact]
        public void RulesAndRulesetsDefinedInsideALevelGoAtItsPop()
        {
            var t = new NodeTheory();
            var hit = t.Graph.DefineRelation<long>("hit");
            t.Root.Assume(t.Num.Of(1L));
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            var one = t.Root.Make(t.Lit.Of(1L));
            var two = t.Root.Make(t.Lit.Of(2L));
            var rulesets = t.Graph.Rulesets.ToArray();
            void Define()
            {
                t.Rules.DefineRule("hit", r =>
                {
                    var x = r.Var<long>("x");
                    r.When(t.Num.Of(x));
                    r.Then(hit.Of(x));
                });
                t.Rules.DefineBiRewrite<Node>("ab", r => (t.A.Of(), t.B.Of()));
                t.Root.DefineRule(t.Rules, "local", r =>
                {
                    var x = r.Var<long>("x");
                    r.When(t.Num.Of(x));
                    r.Then(t.Tag.Of(t.Lit.Of(x)));
                });
                t.Root.DefineBiRewrite<Node>(t.Rules, "lits", r => (t.Lit.Of(1L), t.Lit.Of(2L)));
            }

            void AssertFired(bool fired)
            {
                Assert.Equal(fired, t.Root.Check(hit.Of(1L)));
                Assert.Equal(fired, t.Root.Check(t.Tag.Of(one)));
                Assert.Equal(fired, t.Root.AreEqual(a, b));
                Assert.Equal(fired, t.Root.AreEqual(one, two));
            }

            t.Graph.Push();
            Define();
            var inside = t.Graph.DefineRuleset("inside");
            inside.DefineRule("echo", Echo(t));
            var taken = Assert.Throws<ArgumentException>(() => t.Graph.DefineRuleset("inside"));
            Assert.Equal(ArgumentRefusal.Message("A ruleset named 'inside' is already defined.", "name"), taken.Message);
            Assert.Equal(3, t.Rules.Rules.Count);
            Assert.Equal(3, t.Root.LocalRules.Count);
            t.Root.Run(t.Rules);
            AssertFired(true);
            t.Graph.Pop();

            Assert.Equal(rulesets, t.Graph.Rulesets);
            Assert.Empty(t.Rules.Rules);
            Assert.Empty(t.Root.LocalRules);
            AssertFired(false);
            t.Root.Run(t.Rules);
            AssertFired(false);
            const string Popped = "Ruleset 'inside' was defined inside a push level that has been popped.";
            Assert.Equal(ArgumentRefusal.Message(Popped, "schedule"), Assert.Throws<ArgumentException>(() => t.Root.Run(inside)).Message);
            Assert.Equal(Popped, Assert.Throws<InvalidOperationException>(() => inside.DefineRule("echo", Echo(t))).Message);
            Assert.Equal(ArgumentRefusal.Message(Popped, "ruleset"), Assert.Throws<ArgumentException>(() => t.Root.DefineRule(inside, "local", Echo(t))).Message);
            Assert.Single(inside.Rules);

            // Defined again, the rules fire, and the ruleset's name is free.
            Define();
            t.Root.Run(t.Rules);
            AssertFired(true);
            var again = t.Graph.DefineRuleset("inside");
            Assert.Equal(rulesets.Append(again), t.Graph.Rulesets);
        }

        /// <summary>
        /// The sorts and types registered inside a push level go at its pop: a sort, a vector type, the first of its
        /// kind, whose container environment goes with it, and a base value type. After the pop none is known, each
        /// handle refuses through its own members with the message that names it and the popped level, and each CLR
        /// type and name, taken inside the level, is free again: registered again, each is a new handle that works.
        /// </summary>
        [Fact]
        public void SortsAndTypesRegisteredInsideALevelGoAtItsPopAndTheirNamesAreFreeAgain()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var containers = t.Graph.Engine.ContainerValues;
            Assert.False(containers.TryGetEnvironment<Relations.VecContainer>(out _));

            t.Graph.Push();
            var lists = t.Graph.DefineSort<NodeList>("NodeList");
            var vecs = t.Graph.Values.RegisterVec<Node>();
            var opaque = t.Graph.Values.Register<Opaque>("Opaque");
            t.Root.Assume(t.Graph.DefineRelation<Vec<Node>>("bag").Of(Vec.Of([a])), t.Graph.DefineRelation<Opaque>("held").Of(new Opaque(1)));
            Assert.True(containers.TryGetEnvironment<Relations.VecContainer>(out _));
            var sort = Assert.Throws<ArgumentException>(() => t.Graph.DefineSort<NodeList>("Lists"));
            Assert.Equal(ArgumentRefusal.Message("Type NodeList is already registered, as 'NodeList'.", "name"), sort.Message);
            var name = Assert.Throws<ArgumentException>(() => t.Graph.Values.Register<Point>("Opaque"));
            Assert.Equal(ArgumentRefusal.Message("A type named 'Opaque' is already registered.", "name"), name.Message);
            t.Graph.Pop();

            Assert.False(t.Graph.Values.TryGetType<NodeList>(out _));
            Assert.False(t.Graph.Values.TryGetType<Vec<Node>>(out _));
            Assert.False(t.Graph.Values.TryGetType<Opaque>(out _));
            Assert.False(containers.TryGetEnvironment<Relations.VecContainer>(out _));
            AssertHandleRefuses(lists, new NodeList(a.Id), new NodeList(a.Id));
            AssertHandleRefuses(vecs, Vec.Of([a]), Vec.Of([a, a]));
            AssertHandleRefuses(opaque, new Opaque(1), new Opaque(2));
            var unregistered = Assert.Throws<ArgumentException>(() => t.Graph.DefineRelation<NodeList>("lists"));
            Assert.Equal("Type NodeList is not registered; call EGraph.DefineSort.", unregistered.Message);

            // Registered again, each is a new handle.
            var listsAgain = t.Graph.DefineSort<NodeList>("NodeList");
            var vecsAgain = t.Graph.Values.RegisterVec<Node>();
            var opaqueAgain = t.Graph.Values.Register<Opaque>("Opaque");
            Assert.NotSame(lists, listsAgain);
            Assert.NotSame(vecs, vecsAgain);
            Assert.NotSame(opaque, opaqueAgain);
            var bag = t.Graph.DefineRelation<Vec<Node>>("bag");
            var held = t.Graph.DefineRelation<Opaque>("held");
            var listed = t.Graph.DefineConstructor<Node, NodeList>("Listed");
            t.Root.Assume(bag.Of(Vec.Of([a])), held.Of(new Opaque(1)));
            var list = t.Root.Make(listed.Of(a));
            Assert.True(t.Root.Check(bag.Of(Vec.Of([a])), held.Of(new Opaque(1))));
            Assert.True(t.Root.AreEqual(list, listed.Of(a)));
            Assert.True(containers.TryGetEnvironment<Relations.VecContainer>(out _));
            Assert.Equal(0, vecsAgain.Compare(Vec.Of([a]), Vec.Of([a])));
            Assert.Equal(0, opaqueAgain.Compare(new Opaque(1), new Opaque(1)));
        }

        /// <summary>
        /// The root's chain of origins is one push origin per open level and then its first origin, however many levels
        /// were pushed and popped before: no origin is made at a pop. A class made before the pushes passes throughout.
        /// </summary>
        [Fact]
        public void TheOriginChainStaysDepthPlusOneLongAcrossManyPushesAndPops()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            for (var i = 0; i < 1000; i++)
            {
                t.Graph.Push();
                t.Graph.Pop();
            }

            Assert.Equal(1, ChainLength(t.Root.Origin));
            t.Graph.Push(3);
            Assert.Equal(4, ChainLength(t.Root.Origin));
            Assert.Equal(a, t.Root.Find(a));
            t.Graph.Pop(3);
            Assert.Equal(1, ChainLength(t.Root.Origin));
            Assert.Same(t.Graph.RootOrigin, t.Root.Origin);
            Assert.Equal(a, t.Root.Find(a));
        }

        /// <summary>
        /// A level pushed, written, run and popped leaves nothing behind: the root then runs as a graph that never
        /// pushed runs the same rules, to the same facts (<see cref="ScopeFacts"/>, which names classes by their least
        /// ground terms) in as many iterations, and with as many ids and epochs taken, since the pop puts back the
        /// counters.
        /// </summary>
        [Fact]
        public void APushedRunThatIsPoppedLeavesTheRootToRunAsOneThatNeverPushed()
        {
            var pushed = Counting();
            var plain = Counting();

            pushed.Graph.Push();
            pushed.Root.Assume(pushed.Num.Of(-3L));
            Assert.True(pushed.Root.Union(pushed.Root.Make(pushed.A.Of()), pushed.Root.Make(pushed.B.Of())));
            var inside = pushed.Root.Run(Schedule.Saturate(pushed.Rules));
            Assert.True(pushed.Root.Check(pushed.Tag.Of(pushed.Wrap.Of(pushed.Lit.Of(-3L)))));
            Assert.True(inside.Saturated);
            pushed.Graph.Pop();

            var afterPop = pushed.Root.Run(Schedule.Saturate(pushed.Rules));
            var never = plain.Root.Run(Schedule.Saturate(plain.Rules));

            Assert.Equal(ScopeFacts.Of(plain.Root), ScopeFacts.Of(pushed.Root));
            Assert.Equal(never.Iterations, afterPop.Iterations);
            Assert.Equal(plain.Graph.Usage.IdsReserved, pushed.Graph.Usage.IdsReserved);
            Assert.Equal(plain.Graph.Usage.Epochs, pushed.Graph.Usage.Epochs);
            Assert.True(pushed.Root.Check(pushed.Num.Of(4L)));
            Assert.False(pushed.Root.Check(pushed.Num.Of(-3L)));
        }

        /// <summary>
        /// A primitive may not push or pop, whatever the count: the refusal of a user delegate the engine invokes
        /// comes before a count of 0 returns.
        /// </summary>
        [Fact]
        public void PushAndPopFromAPrimitiveAreRefused()
        {
            var t = new NodeTheory();
            var refusals = new ConcurrentBag<Exception?>();
            t.Rules.DefineRule("compute", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(t.Num.Of(Compute.Of(x, v =>
                {
                    refusals.Add(Record.Exception(() => t.Graph.Push()));
                    refusals.Add(Record.Exception(() => t.Graph.Pop()));
                    refusals.Add(Record.Exception(() => t.Graph.Push(0)));
                    refusals.Add(Record.Exception(() => t.Graph.Pop(0)));
                    return v + 1;
                })));
            });
            t.Root.Assume(t.Num.Of(1L));

            t.Root.Run(t.Rules);

            Assert.Equal(4, refusals.Count);
            Assert.All(refusals, e => Assert.Equal(Marked, Assert.IsType<InvalidOperationException>(e).Message));
            Assert.True(t.Root.Check(t.Num.Of(2L)));
            Assert.Equal(0, Depth(t));
        }

        /// <summary>
        /// A cost function may not push or pop.
        /// </summary>
        [Fact]
        public void PushAndPopFromACostFunctionAreRefused()
        {
            var t = new NodeTheory();
            var refusals = new ConcurrentBag<Exception?>();
            var lit = t.Root.Make(t.Lit.Of(1L));
            var costs = CostModel.Default.With(t.Lit, node =>
            {
                refusals.Add(Record.Exception(() => t.Graph.Push()));
                refusals.Add(Record.Exception(() => t.Graph.Pop()));
                return 1;
            });

            Assert.Equal("(Lit 1)", t.Root.Extract(lit, costs).ToString());

            Assert.NotEmpty(refusals);
            Assert.All(refusals, e => Assert.Equal(Marked, Assert.IsType<InvalidOperationException>(e).Message));
            Assert.Equal(0, Depth(t));
        }

        /// <summary>
        /// A constant's <c>GetHashCode</c>, which a rule's definition calls under the graph's definition lock with no
        /// marker set while it interns the constant, may not push or pop: a push there would copy the catalogs in the
        /// middle of the definition. The rule is defined.
        /// </summary>
        [Fact]
        public void PushAndPopFromAConstantsGetHashCodeAreRefused()
        {
            var t = new NodeTheory();
            var refusals = new List<Exception?>();
            var probe = new HashProbe(1, () =>
            {
                if (Monitor.IsEntered(t.Graph.DefinitionLock) == false)
                    return;

                refusals.Add(Record.Exception(() => t.Graph.Push()));
                refusals.Add(Record.Exception(() => t.Graph.Pop()));
            });
            t.Graph.Values.Register<HashProbe>("HashProbe");
            var probes = t.Graph.DefineRelation<HashProbe>("probes");

            t.Rules.DefineRule("probe", r =>
            {
                r.When(probes.Of(probe));
                r.Then(t.Num.Of(1L));
            });

            Assert.NotEmpty(refusals);
            Assert.All(refusals, e => Assert.Equal(FromADefinition, Assert.IsType<InvalidOperationException>(e).Message));
            Assert.Single(t.Rules.Rules);
            Assert.Equal(0, Depth(t));
        }

        /// <summary>
        /// A thread that holds the value store's lock, which every registration takes, may not push or pop either:
        /// the call is refused as from a definition, before it takes any lock, and the levels stay as they were.
        /// </summary>
        [Fact]
        public void PushAndPopUnderTheValueStoresLockAreRefused()
        {
            var t = new NodeTheory();
            t.Graph.Push();
            Exception? push;
            Exception? pop;

            lock (t.Graph.Values.DefinitionSync)
            {
                push = Record.Exception(() => t.Graph.Push());
                pop = Record.Exception(() => t.Graph.Pop());
            }

            Assert.Equal(FromADefinition, Assert.IsType<InvalidOperationException>(push).Message);
            Assert.Equal(FromADefinition, Assert.IsType<InvalidOperationException>(pop).Message);
            Assert.Equal(1, Depth(t));
            Assert.Equal(1, t.Graph.Engine.Store.OpenLevels);
            t.Graph.Pop();
            Assert.Equal(0, Depth(t));
        }

        /// <summary>
        /// A run observer may only read, so it may not push or pop.
        /// </summary>
        [Fact]
        public void PushAndPopInARunObserverAreRefused()
        {
            var t = new NodeTheory();
            t.Rules.DefineRule("echo", Echo(t));
            t.Root.Assume(t.Num.Of(1L));
            var refusals = new List<Exception?>();

            t.Root.Run(t.Rules, new RunOptions
            {
                Observer = _ =>
                {
                    refusals.Add(Record.Exception(() => t.Graph.Push()));
                    refusals.Add(Record.Exception(() => t.Graph.Pop()));
                },
            });

            Assert.NotEmpty(refusals);
            Assert.All(refusals, e => Assert.Equal("Not allowed inside a run observer", Assert.IsType<InvalidOperationException>(e).Message));
            Assert.Equal(0, Depth(t));
            Assert.False(t.Root.IsFaulted);
        }

        /// <summary>
        /// A push or pop from inside another call of the root, a write batch's callback or a query's, is refused, and
        /// the call goes on: the batch commits.
        /// </summary>
        [Fact]
        public void PushAndPopFromInsideAnotherCallOfTheRootAreRefused()
        {
            var t = new NodeTheory();
            var all = t.Graph.DefineQuery("all", q => q.When(t.Num.Of(q.Var<long>("x"))));
            t.Root.Assume(t.Num.Of(1L));
            var refusals = new List<(string Verb, Exception? Refusal)>();

            t.Root.Write(w =>
            {
                w.Assume(t.Num.Of(2L));
                refusals.Add(("pushed", Record.Exception(() => t.Graph.Push())));
                refusals.Add(("popped", Record.Exception(() => t.Graph.Pop())));
            });
            t.Root.ForEachMatch(all, _ =>
            {
                refusals.Add(("pushed", Record.Exception(() => t.Graph.Push())));
                refusals.Add(("popped", Record.Exception(() => t.Graph.Pop())));
                return false;
            });

            Assert.Equal(4, refusals.Count);
            foreach (var (verb, refusal) in refusals)
            {
                var message = $"Scope 'root' cannot be {verb} from inside another call of its thread domain.";
                Assert.Equal(message, Assert.IsType<InvalidOperationException>(refusal).Message);
            }

            Assert.True(t.Root.Check(t.Num.Of(2L)));
            Assert.Equal(0, Depth(t));
        }

        /// <summary>
        /// The define callback of a rule local to the root runs inside a call of the root, which holds the root's
        /// guard, so a push or pop from it is refused as from inside another call of the root, and the rule is
        /// defined.
        /// </summary>
        [Fact]
        public void PushAndPopFromTheDefineCallbackOfARuleLocalToTheRootAreRefused()
        {
            var t = new NodeTheory();
            var refusals = new List<(string Verb, Exception? Refusal)>();

            var local = t.Root.DefineRule(t.Rules, "local", r =>
            {
                refusals.Add(("pushed", Record.Exception(() => t.Graph.Push())));
                refusals.Add(("popped", Record.Exception(() => t.Graph.Pop())));
                Echo(t)(r);
            });

            Assert.Equal(2, refusals.Count);
            foreach (var (verb, refusal) in refusals)
            {
                var message = $"Scope 'root' cannot be {verb} from inside another call of its thread domain.";
                Assert.Equal(message, Assert.IsType<InvalidOperationException>(refusal).Message);
            }

            Assert.Same(local, Assert.Single(t.Root.LocalRules));
            Assert.Equal(0, Depth(t));
        }

        /// <summary>
        /// The define callback of a ruleset's rule or of a query runs before the definition takes any lock or guard,
        /// so a push or pop from it goes ahead, and the definition that follows belongs to the levels as the callback
        /// left them: a rule defined so after a push goes at the level's pop, and a query defined so after a pop stays.
        /// </summary>
        [Fact]
        public void PushAndPopFromTheDefineCallbackOfARulesetsRuleOrAQueryGoAhead()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));

            t.Rules.DefineRule("echo", r =>
            {
                t.Graph.Push();
                Echo(t)(r);
            });

            Assert.Equal(1, Depth(t));
            Assert.Single(t.Rules.Rules);
            var all = t.Graph.DefineQuery("all", q =>
            {
                t.Graph.Pop();
                q.When(t.Num.Of(q.Var<long>("x")));
            });
            Assert.Equal(0, Depth(t));
            Assert.Empty(t.Rules.Rules);
            Assert.False(all.IsDisposed);
            Assert.Equal(1L, t.Root.Count(all));
        }

        /// <summary>
        /// A frozen root refuses a push, and a pop finds no level on it: a root that holds a level does not freeze.
        /// </summary>
        [Fact]
        public void AFrozenRootRefusesAPushAndHasNoLevelToPop()
        {
            var t = new NodeTheory();
            t.Root.Freeze();

            var push = Assert.Throws<InvalidOperationException>(() => t.Graph.Push());
            Assert.Equal("Scope 'root' is frozen; a frozen scope cannot be pushed.", push.Message);
            Assert.Equal(TooMuch, Assert.Throws<InvalidOperationException>(() => t.Graph.Pop()).Message);
            t.Graph.Push(0);
            t.Graph.Pop(0);
            Assert.Equal(0, Depth(t));
            Assert.Equal(0, t.Graph.Engine.Store.OpenLevels);
        }

        /// <summary>
        /// A faulted root refuses push and pop, with the fault as the inner exception. A scheduler that throws during
        /// a run faults the root.
        /// </summary>
        [Fact]
        public void AFaultedRootRefusesPushAndPop()
        {
            var t = new NodeTheory();
            t.Rules.DefineRule("echo", Echo(t));
            t.Root.Assume(t.Num.Of(1L));
            var scheduler = t.Graph.AddScheduler(new DelegateScheduler((_, _) => throw new InvalidOperationException("no")));
            var cause = Assert.Throws<RuleEvaluationException>(() => t.Root.Run(Schedule.RunWith(scheduler, t.Rules)));
            Assert.Same(cause, t.Root.Failure);

            foreach (var refused in new Action[] { () => t.Graph.Push(), () => t.Graph.Pop() })
            {
                var e = Assert.Throws<InvalidOperationException>(refused);
                Assert.Equal($"Scope 'root' is faulted: {cause.Message}", e.Message);
                Assert.Same(cause, e.InnerException);
            }

            Assert.Equal(0, Depth(t));
            Assert.Equal(0, t.Graph.Engine.Store.OpenLevels);
        }

        /// <summary>
        /// A root that holds push levels does not freeze: a frozen scope's children read its rows and ids, which a pop
        /// would take back. The levels stay open and the root writable; once they are popped, it freezes.
        /// </summary>
        [Fact]
        public void ARootThatHoldsPushLevelsDoesNotFreeze()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));
            t.Graph.Push(2);

            var e = Assert.Throws<InvalidOperationException>(t.Root.Freeze);

            Assert.Equal("Scope 'root' holds 2 push level(s) (EGraph.Push); pop them before freezing it.", e.Message);
            Assert.False(t.Root.IsFrozen);
            Assert.Equal(2, Depth(t));
            Assert.Equal(2, t.Graph.Engine.Store.OpenLevels);
            t.Root.Assume(t.Num.Of(2L));
            t.Graph.Pop(2);
            t.Root.Freeze();
            Assert.True(t.Root.IsFrozen);
            Assert.True(t.Root.Check(t.Num.Of(1L)));
            Assert.False(t.Root.Check(t.Num.Of(2L)));
        }

        /// <summary>
        /// A push of three levels that fails at its second, once the engine has saved it, closes the level it saved
        /// and the one it opened, and rethrows: the root holds no level, its origin, clock, version and catalogs are as
        /// before the call, it is not faulted, and the extractors made before the call are stale, as after a pop.
        /// </summary>
        [Fact]
        public void APushThatFailsAtItsSecondLevelLeavesTheRootAsItWas()
        {
            var t = new NodeTheory();
            t.Graph.Values.Register<Opaque>("Opaque");
            var all = t.Graph.DefineQuery("all", q => q.When(t.Num.Of(q.Var<long>("x"))));
            var scheduler = t.Graph.AddScheduler(new BackOffScheduler());
            var local = t.Root.DefineRule(t.Rules, "local", Echo(t));
            t.Root.Assume(t.Num.Of(1L));
            var a = t.Root.Make(t.A.Of());
            var tables = t.Graph.Tables.ToArray();
            var rulesets = t.Graph.Rulesets.ToArray();
            var opaque = t.Graph.Values.TypeOf<Opaque>();
            var version = t.Root.Version;
            var epochs = t.Graph.Usage.Epochs;
            var extractor = t.Root.CreateExtractor();
            var depths = new List<int>();
            t.Root.PushHook = depth =>
            {
                depths.Add(depth);
                if (depth == 2)
                    throw new InvalidOperationException("injected");
            };

            var failure = Assert.Throws<InvalidOperationException>(() => t.Graph.Push(3));
            t.Root.PushHook = null;

            Assert.Equal("injected", failure.Message);
            Assert.Equal(new[] { 1, 2 }, depths);
            Assert.Equal(0, Depth(t));
            Assert.Equal(0, t.Graph.Engine.Store.OpenLevels);
            Assert.Same(t.Graph.RootOrigin, t.Root.Origin);
            Assert.False(t.Root.IsFaulted);
            Assert.Equal(version, t.Root.Version);
            Assert.Equal(epochs, t.Graph.Usage.Epochs);
            Assert.Equal(tables, t.Graph.Tables);
            Assert.Equal(rulesets, t.Graph.Rulesets);
            Assert.Same(local, Assert.Single(t.Root.LocalRules));
            Assert.Same(opaque, t.Graph.Values.TypeOf<Opaque>());
            Assert.False(all.IsDisposed);
            Assert.False(scheduler.IsRemoved);
            var stale = Assert.Throws<InvalidOperationException>(() => extractor.Extract(a));
            Assert.Equal("The e-graph changed since the extractor was created; create a new one.", stale.Message);

            // The root goes on: its names are taken, its handles run, and a push opens every level it is asked for.
            Assert.Throws<ArgumentException>(() => t.Graph.DefineRuleset("rules"));
            Assert.Equal(1, t.Root.Count(all));
            t.Root.Run(Schedule.RunWith(scheduler, t.Rules));
            t.Graph.Push(3);
            Assert.Equal(3, Depth(t));
            t.Graph.Pop(3);
            Assert.Equal(0, Depth(t));
        }

        /// <summary>
        /// A push whose own rollback fails faults the root. A push of three levels fails at its second or its third
        /// level, once the engine has saved it; its rollback closes that level and any level linked inside the first,
        /// then fails as it closes the first, before anything of it is put back. The push throws with the rollback's
        /// failure in its message and the push's failure as its inner exception, and the root is faulted with what it
        /// threw: the levels the rollback closed stay closed, the first stays open in the root and in the engine, and
        /// push and pop are refused with the fault as their inner exception.
        /// </summary>
        /// <param name="failing">The depth of the level the push fails at.</param>
        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        public void APushWhoseRollbackFailsFaultsTheRootWithItsFirstLevelOpen(int failing)
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));
            var injected = new InvalidOperationException("injected push");
            var pushes = new List<int>();
            var pops = new List<int>();
            t.Root.PushHook = depth =>
            {
                pushes.Add(depth);
                if (depth == failing)
                    throw injected;
            };
            t.Root.PopHook = depth =>
            {
                pops.Add(depth);
                if (depth == 1)
                    throw new InvalidOperationException("injected pop");
            };

            var failure = Assert.Throws<InvalidOperationException>(() => t.Graph.Push(3));
            t.Root.PushHook = null;
            t.Root.PopHook = null;

            const string Fault = "Scope 'root' could not close the push levels of a push that failed: InvalidOperationException: injected pop";
            Assert.Equal(Fault, failure.Message);
            Assert.Same(injected, failure.InnerException);
            Assert.Equal(Enumerable.Range(1, failing), pushes);
            Assert.Equal(Enumerable.Range(1, failing - 1).Reverse(), pops);
            Assert.True(t.Root.IsFaulted);
            Assert.Same(failure, t.Root.Failure);
            Assert.Equal(1, Depth(t));
            Assert.Equal(1, t.Graph.Engine.Store.OpenLevels);
            foreach (var refused in new Action[] { () => t.Graph.Push(), () => t.Graph.Pop() })
            {
                var e = Assert.Throws<InvalidOperationException>(refused);
                Assert.Equal($"Scope 'root' is faulted: {Fault}", e.Message);
                Assert.Same(failure, e.InnerException);
            }

            Assert.Equal(1, Depth(t));
            Assert.Equal(1, t.Graph.Engine.Store.OpenLevels);
        }

        /// <summary>
        /// A pop that fails once the engine has put back its copy of the level faults the root, since the graph's
        /// catalogs are then only partly put back. The pop waits for the lock of a query its push captured, held here
        /// as a call on another thread would hold it, and is interrupted there, after the engine's restore: it throws
        /// the interrupt, and the root is faulted with it, with no level open in the root or in the engine, and push
        /// and pop are refused with the interrupt as their inner exception.
        /// </summary>
        [Fact]
        public void APopThatFailsAfterTheEnginesRestoreFaultsTheRoot()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));
            var all = t.Graph.DefineQuery("all", q => q.When(t.Num.Of(q.Var<long>("x"))));
            t.Graph.Push();
            t.Root.Assume(t.Num.Of(2L));
            Exception? thrown = null;
            var popper = new Thread(() =>
            {
                try
                {
                    t.Graph.Pop();
                }
                catch (Exception exception)
                {
                    thrown = exception;
                }
            })
            { IsBackground = true };
            bool waited;
            bool joined;

            lock (QueryLock.Of(all))
            {
                popper.Start();
                waited = SpinWait.SpinUntil(() => ThreadProbe.Waits(popper) && Depth(t) == 0, Patience);
                popper.Interrupt();
                joined = popper.Join(Patience);
            }

            Assert.True(waited);
            Assert.True(joined);
            var interrupt = Assert.IsType<ThreadInterruptedException>(thrown);
            Assert.True(t.Root.IsFaulted);
            Assert.Same(interrupt, t.Root.Failure);
            Assert.Equal(0, Depth(t));
            Assert.Equal(0, t.Graph.Engine.Store.OpenLevels);
            foreach (var refused in new Action[] { () => t.Graph.Push(), () => t.Graph.Pop() })
            {
                var e = Assert.Throws<InvalidOperationException>(refused);
                Assert.Equal($"Scope 'root' is faulted: {interrupt.Message}", e.Message);
                Assert.Same(interrupt, e.InnerException);
            }
        }

        /// <summary>
        /// A failed push whose rollback fails once the engine has put back its copy of a level faults the root with
        /// what the push throws, not with the rollback's failure. A push of two levels fails at its second, and its
        /// rollback, closing the first, waits for the lock of a query the push captured, held here as a call on another
        /// thread would hold it, and is interrupted there, after the engine's restore. The push throws with the
        /// interrupt in its message and the push's failure as its inner exception, and the root is faulted with what it
        /// threw, with no level open in the root or in the engine; push and pop are refused with it as their inner
        /// exception.
        /// </summary>
        [Fact]
        public void APushWhoseRollbackFailsAfterTheEnginesRestoreFaultsTheRootWithWhatThePushThrew()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));
            var all = t.Graph.DefineQuery("all", q => q.When(t.Num.Of(q.Var<long>("x"))));
            var injected = new InvalidOperationException("injected push");
            using var reached = new ManualResetEventSlim();
            using var locked = new ManualResetEventSlim();
            t.Root.PushHook = depth =>
            {
                if (depth == 2)
                {
                    reached.Set();
                    locked.Wait(Patience);
                    throw injected;
                }
            };
            Exception? thrown = null;
            var pusher = new Thread(() =>
            {
                try
                {
                    t.Graph.Push(2);
                }
                catch (Exception exception)
                {
                    thrown = exception;
                }
            })
            { IsBackground = true };
            bool waited;
            bool joined;

            pusher.Start();
            var arrived = reached.Wait(Patience);
            lock (QueryLock.Of(all))
            {
                locked.Set();
                waited = SpinWait.SpinUntil(() => ThreadProbe.Waits(pusher) && Depth(t) == 0, Patience);
                pusher.Interrupt();
                joined = pusher.Join(Patience);
            }

            t.Root.PushHook = null;
            Assert.True(arrived);
            Assert.True(waited);
            Assert.True(joined);
            var fault = Assert.IsType<InvalidOperationException>(thrown);
            var interrupt = $"ThreadInterruptedException: {new ThreadInterruptedException().Message}";
            Assert.Equal($"Scope 'root' could not close the push levels of a push that failed: {interrupt}", fault.Message);
            Assert.Same(injected, fault.InnerException);
            Assert.True(t.Root.IsFaulted);
            Assert.Same(fault, t.Root.Failure);
            Assert.Equal(0, Depth(t));
            Assert.Equal(0, t.Graph.Engine.Store.OpenLevels);
            foreach (var refused in new Action[] { () => t.Graph.Push(), () => t.Graph.Pop() })
            {
                var e = Assert.Throws<InvalidOperationException>(refused);
                Assert.Equal($"Scope 'root' is faulted: {fault.Message}", e.Message);
                Assert.Same(fault, e.InnerException);
            }
        }

        /// <summary>
        /// A merge that fails while a push brings the root up to date does not fail the push, as egglog's push takes no
        /// panic: the level opens, what the catch-up merged stands, and the failed merge keeps the old value. The
        /// failure stays recorded, with the library's record of it, and the root's next call that reports one, a query
        /// inside the level here, reports it with the exception the merge function threw. The root stays usable, and
        /// nothing comes back at the pop.
        /// </summary>
        [Fact]
        public void AMergeThatFailsInAPushsCatchUpIsReportedByTheRootsNextCall()
        {
            var t = new NodeTheory();
            var acc = Picky(t);
            var all = t.Graph.DefineQuery("all", q => q.When(t.Num.Of(q.Var<long>("x"))));
            t.Root.Assume(acc.Of(1L).Is(10L), t.Num.Of(1L));
            StagedRow.Stage(t.Root, acc, 1L, 20L);
            StagedRow.Stage(t.Root, acc, 2L, 5L);

            t.Graph.Push();

            Assert.Equal(1, Depth(t));
            Assert.Equal(1, t.Graph.Engine.Store.OpenLevels);
            Assert.Equal(10L, t.Root.Get(acc.Of(1L)));
            Assert.Equal(5L, t.Root.Get(acc.Of(2L)));
            AssertPickyFailed(Assert.Throws<RuleEvaluationException>(() => t.Root.Count(all)));
            Assert.False(t.Root.IsFaulted);
            Assert.Equal(1L, t.Root.Count(all));
            t.Graph.Pop();
            Assert.Equal(0, Depth(t));
            Assert.Equal(1L, t.Root.Count(all));
            Assert.Equal(5L, t.Root.Get(acc.Of(2L)));
        }

        /// <summary>
        /// A merge failure recorded before a push and not yet reported, as a catch-up of the root leaves one, stays
        /// recorded through the push, which opens its level: the root's next write inside the level reports it, with
        /// the exception the merge function threw, and what the write asserted stands until the pop takes it back. A
        /// failure reported inside a level does not come back at its pop: the write and the run after it go through.
        /// </summary>
        [Fact]
        public void AFailureLeftBeforeAPushIsReportedInsideTheLevelAndNotAgainAfterItsPop()
        {
            var t = new NodeTheory();
            var acc = Picky(t);
            t.Rules.DefineRule("echo", Echo(t));
            t.Root.Assume(acc.Of(1L).Is(10L), t.Num.Of(1L));
            StagedRow.Stage(t.Root, acc, 1L, 20L);
            t.Root.Engine.CatchUpForSave();

            t.Graph.Push();

            Assert.Equal(1, Depth(t));
            AssertPickyFailed(Assert.Throws<RuleEvaluationException>(() => t.Root.Assume(t.Num.Of(2L))));
            Assert.False(t.Root.IsFaulted);
            Assert.True(t.Root.Check(t.Num.Of(2L)));
            t.Graph.Pop();
            t.Root.Assume(t.Num.Of(3L));
            t.Root.Run(t.Rules);
            Assert.True(t.Root.Check(t.Num.Of(3L)));
            Assert.False(t.Root.Check(t.Num.Of(2L)));
            Assert.Equal(10L, t.Root.Get(acc.Of(1L)));
        }

        /// <summary>
        /// A merge failure recorded before a push that no call inside the level reports stays recorded through the
        /// pop, as egglog's panic channel, which its push's copy shares, does: the root's next run after the pop
        /// reports it, with the exception the merge function threw, and the root stays usable, so the run after that
        /// goes through.
        /// </summary>
        [Fact]
        public void AFailureLeftBeforeAPushAndNotReportedInsideTheLevelIsReportedAfterItsPop()
        {
            var t = new NodeTheory();
            var acc = Picky(t);
            t.Rules.DefineRule("echo", Echo(t));
            t.Root.Assume(acc.Of(1L).Is(10L), t.Num.Of(1L));
            StagedRow.Stage(t.Root, acc, 1L, 20L);
            t.Root.Engine.CatchUpForSave();
            t.Graph.Push();
            Assert.True(t.Root.Check(t.Num.Of(1L)));

            t.Graph.Pop();

            AssertPickyFailed(Assert.Throws<RuleEvaluationException>(() => t.Root.Run(t.Rules)));
            Assert.False(t.Root.IsFaulted);
            t.Root.Run(t.Rules);
            Assert.Equal(10L, t.Root.Get(acc.Of(1L)));
        }

        /// <summary>
        /// A failure the library holds no detail of, two values for one row of a function without a merge, is left by
        /// a push's catch-up too, and the root's next write reports it with the engine's message, egglog's "Illegal
        /// merge attempted for function ...". The row keeps its value.
        /// </summary>
        [Fact]
        public void AnIllegalMergeInAPushsCatchUpIsReportedWithTheEnginesMessage()
        {
            var t = new NodeTheory();
            var plain = t.Graph.DefineFunction<long, long>("plain");
            t.Root.Assume(plain.Of(1L).Is(1L));
            StagedRow.Stage(t.Root, plain, 1L, 2L);

            t.Graph.Push();

            Assert.Equal(1, Depth(t));
            var e = Assert.Throws<RuleEvaluationException>(() => t.Root.Assume(t.Num.Of(1L)));
            Assert.Equal("Illegal merge attempted for function plain", e.Message);
            Assert.Null(e.RuleName);
            Assert.Equal("Panic: Illegal merge attempted for function plain", e.InnerException!.Message);
            Assert.False(t.Root.IsFaulted);
            Assert.Equal(1L, t.Root.Get(plain.Of(1L)));
            t.Graph.Pop();
            t.Root.Assume(t.Num.Of(2L));
        }

        /// <summary>
        /// A merge failure that a push's catch-up records and no call inside the level reports is reported by a freeze
        /// of the root once the level is popped, with the exception the merge function threw, as a freeze reports a
        /// failure it takes: the root is faulted with it and not frozen.
        /// </summary>
        [Fact]
        public void AFailureAPushLeftIsReportedByAFreezeOfTheRootAfterItsPop()
        {
            var t = new NodeTheory();
            var acc = Picky(t);
            t.Root.Assume(acc.Of(1L).Is(10L));
            StagedRow.Stage(t.Root, acc, 1L, 20L);
            t.Graph.Push();
            t.Graph.Pop();

            var e = Assert.Throws<RuleEvaluationException>(t.Root.Freeze);

            AssertPickyFailed(e);
            Assert.True(t.Root.IsFaulted);
            Assert.Same(e, t.Root.Failure);
            Assert.False(t.Root.IsFrozen);
        }

        /// <summary>
        /// A failure the library holds no detail of that a push's catch-up records, two values for one row of a
        /// function without a merge, is the one the root's next call reports, with the engine's message, though a merge
        /// function fails in that call too: the engine keeps its first failure, as egglog's panic channel keeps its
        /// first panic, so the later one is reported neither there nor after the pop, and its merge keeps the old
        /// value.
        /// </summary>
        [Fact]
        public void AnIllegalMergeAPushLeftIsReportedOverAMergeFailureOfTheNextCall()
        {
            var t = new NodeTheory();
            var plain = t.Graph.DefineFunction<long, long>("plain");
            var acc = Picky(t);
            t.Rules.DefineRule("bump", r =>
            {
                r.When(t.Num.Of(1L));
                r.Then(acc.Of(1L).Is(20L));
            });
            t.Root.Assume(plain.Of(1L).Is(1L), acc.Of(1L).Is(10L), t.Num.Of(1L));
            StagedRow.Stage(t.Root, plain, 1L, 2L);
            t.Graph.Push();

            var e = Assert.Throws<RuleEvaluationException>(() => t.Root.Run(t.Rules));

            Assert.Equal("Illegal merge attempted for function plain", e.Message);
            Assert.Null(e.RuleName);
            Assert.Equal("Panic: Illegal merge attempted for function plain", e.InnerException!.Message);
            Assert.False(t.Root.IsFaulted);
            Assert.Equal(10L, t.Root.Get(acc.Of(1L)));
            t.Root.Assume(t.Num.Of(2L));
            t.Graph.Pop();
            t.Root.Assume(t.Num.Of(3L));
            Assert.False(t.Root.IsFaulted);
            Assert.Equal(1L, t.Root.Get(plain.Of(1L)));
            Assert.Equal(10L, t.Root.Get(acc.Of(1L)));
        }

        /// <summary>
        /// A merge failure that a push's catch-up records is reported with the library's detail by a write batch inside
        /// the level, at the batch's flush, and what the batch asserted stands. The root stays usable.
        /// </summary>
        [Fact]
        public void AFailureAPushLeftIsReportedByAWriteBatchWithTheLibrarysDetail()
        {
            var t = new NodeTheory();
            var acc = Picky(t);
            t.Root.Assume(acc.Of(1L).Is(10L), t.Num.Of(1L));
            StagedRow.Stage(t.Root, acc, 1L, 20L);
            t.Graph.Push();

            AssertPickyFailed(Assert.Throws<RuleEvaluationException>(() => t.Root.Write(w => w.Assume(t.Num.Of(2L)))));

            Assert.False(t.Root.IsFaulted);
            Assert.True(t.Root.Check(t.Num.Of(2L)));
            t.Root.Write(w => w.Assume(t.Num.Of(3L)));
            Assert.Equal(10L, t.Root.Get(acc.Of(1L)));
        }

        /// <summary>
        /// A merge failure that a push's catch-up records is reported with the library's detail by a scheduler's step
        /// inside the level: at the step's queries, or, when the scheduler asked for no new matches at its last step,
        /// so that no query runs, at the step's rules. The root stays usable, and the next step goes through.
        /// </summary>
        /// <param name="seeks">Whether the step's queries run.</param>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AFailureAPushLeftIsReportedByASchedulersStepWithTheLibrarysDetail(bool seeks)
        {
            var t = new NodeTheory();
            var acc = Picky(t);
            t.Rules.DefineRule("echo", Echo(t));
            t.Root.Assume(acc.Of(1L).Is(10L), t.Num.Of(1L));
            var scheduler = seeks
                ? t.Graph.AddScheduler(new BackOffScheduler())
                : t.Graph.AddScheduler(new DelegateScheduler((_, _) => false));

            // A step that chooses nothing and asks for no new matches leaves the next step no query to run.
            if (seeks == false)
                t.Root.Run(Schedule.RunWith(scheduler, t.Rules));

            StagedRow.Stage(t.Root, acc, 1L, 20L);
            t.Graph.Push();

            AssertPickyFailed(Assert.Throws<RuleEvaluationException>(() => t.Root.Run(Schedule.RunWith(scheduler, t.Rules))));

            Assert.False(t.Root.IsFaulted);
            t.Root.Run(Schedule.RunWith(scheduler, t.Rules));
            Assert.Equal(10L, t.Root.Get(acc.Of(1L)));
        }

        /// <summary>
        /// A push brings the root up to date before it saves it, which with nothing pending takes no clock step; a
        /// row staged at the root and not merged is merged in one, before the save, so the row outlives the level. A
        /// pop puts the clock back as its push saved it.
        /// </summary>
        [Fact]
        public void APushWithNothingPendingTakesNoClockStep()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));
            var epochs = t.Graph.Usage.Epochs;

            t.Graph.Push();
            Assert.Equal(epochs, t.Graph.Usage.Epochs);
            t.Graph.Pop();
            Assert.Equal(epochs, t.Graph.Usage.Epochs);

            StagedRow.Stage(t.Root, t.Num, 2L, default(ValueTuple));
            t.Graph.Push();
            Assert.Equal(epochs + 1, t.Graph.Usage.Epochs);
            Assert.True(t.Root.Check(t.Num.Of(2L)));
            t.Graph.Pop();
            Assert.Equal(epochs + 1, t.Graph.Usage.Epochs);
            Assert.True(t.Root.Check(t.Num.Of(2L)));
        }

        /// <summary>
        /// The root's <see cref="Scope.Version"/> never goes back across a pop: after a level that wrote it is above
        /// its value inside the level, and after a level that did not it is unchanged.
        /// </summary>
        [Fact]
        public void VersionNeverGoesBackAcrossAPop()
        {
            var t = new NodeTheory();
            t.Root.Assume(t.Num.Of(1L));
            var before = t.Root.Version;

            t.Graph.Push();
            t.Root.Assume(t.Num.Of(2L));
            var inside = t.Root.Version;
            Assert.True(inside > before);
            t.Graph.Pop();
            Assert.True(t.Root.Version > inside);
            Assert.False(t.Root.Check(t.Num.Of(2L)));

            var quiet = t.Root.Version;
            t.Graph.Push();
            Assert.True(t.Root.Check(t.Num.Of(1L)));
            Assert.Equal(quiet, t.Root.Version);
            t.Graph.Pop();
            Assert.Equal(quiet, t.Root.Version);
        }

        /// <summary>
        /// A set, pair, vector, map or multiset type registration that another thread starts while a pop holds the
        /// graph, before anything of the level is put back (<see cref="Scope.PopHook"/> starts it there), waits for the
        /// pop and only then looks up its container environment, so it registers over the environment the pop leaves:
        /// one of values, of a kind whose environment is first registered inside the level, which the pop drops, and
        /// one of classes, of a kind whose environment came to hold classes inside the level, which holds none after
        /// the pop. Either is then the first of its kind, or the first of its kind that holds classes, which may meet
        /// the pop still holding the root: it then throws as in use on another thread and registers nothing, and
        /// otherwise registers over the environment the graph holds then, which holds classes when the type does.
        /// </summary>
        [Theory]
        [InlineData("pair of values")]
        [InlineData("vec of values")]
        [InlineData("map of values")]
        [InlineData("multiset of values")]
        [InlineData("set of classes")]
        [InlineData("pair of classes")]
        [InlineData("vec of classes")]
        [InlineData("map of classes")]
        [InlineData("multiset of classes")]
        public void AContainerRegistrationDuringAPopRegistersOverTheEnvironmentItLeaves(string registration)
        {
            var t = new NodeTheory();
            t.Graph.DefineSort<NodeList>("NodeList");
            var containers = t.Graph.Engine.ContainerValues;
            var classes = registration.EndsWith("of classes", StringComparison.Ordinal);
            Action inside;
            Func<ColumnType> register;
            Type clrType;
            Func<Relations.ContainerEnvBase?> environment;

            // Of values, a type of the kind over longs registers the kind's environment inside the level. Of classes,
            // one registers it before the push, as the graph registers the sets' itself, and a type of the kind over
            // nodes makes it hold classes inside the level.
            switch (registration)
            {
                case "pair of values":
                    inside = () => t.Graph.Values.RegisterPair<long, long>();
                    register = () => t.Graph.Values.RegisterPair<string, long>();
                    clrType = typeof(Pair<string, long>);
                    environment = EnvironmentOf<Relations.PairContainer>;
                    break;
                case "vec of values":
                    inside = () => t.Graph.Values.RegisterVec<long>();
                    register = () => t.Graph.Values.RegisterVec<string>();
                    clrType = typeof(Vec<string>);
                    environment = EnvironmentOf<Relations.VecContainer>;
                    break;
                case "map of values":
                    inside = () => t.Graph.Values.RegisterMap<long, long>();
                    register = () => t.Graph.Values.RegisterMap<string, long>();
                    clrType = typeof(Map<string, long>);
                    environment = EnvironmentOf<Relations.MapContainer>;
                    break;
                case "multiset of values":
                    inside = () => t.Graph.Values.RegisterMultiSet<long>();
                    register = () => t.Graph.Values.RegisterMultiSet<string>();
                    clrType = typeof(MultiSet<string>);
                    environment = EnvironmentOf<Relations.MultiSetContainer>;
                    break;
                case "set of classes":
                    inside = () => t.Graph.Values.RegisterSet<Node>();
                    register = () => t.Graph.Values.RegisterSet<NodeList>();
                    clrType = typeof(Set<NodeList>);
                    environment = EnvironmentOf<Relations.SetContainer>;
                    break;
                case "pair of classes":
                    t.Graph.Values.RegisterPair<long, long>();
                    inside = () => t.Graph.Values.RegisterPair<Node, long>();
                    register = () => t.Graph.Values.RegisterPair<NodeList, long>();
                    clrType = typeof(Pair<NodeList, long>);
                    environment = EnvironmentOf<Relations.PairContainer>;
                    break;
                case "vec of classes":
                    t.Graph.Values.RegisterVec<long>();
                    inside = () => t.Graph.Values.RegisterVec<Node>();
                    register = () => t.Graph.Values.RegisterVec<NodeList>();
                    clrType = typeof(Vec<NodeList>);
                    environment = EnvironmentOf<Relations.VecContainer>;
                    break;
                case "map of classes":
                    t.Graph.Values.RegisterMap<long, long>();
                    inside = () => t.Graph.Values.RegisterMap<long, Node>();
                    register = () => t.Graph.Values.RegisterMap<long, NodeList>();
                    clrType = typeof(Map<long, NodeList>);
                    environment = EnvironmentOf<Relations.MapContainer>;
                    break;
                default:
                    t.Graph.Values.RegisterMultiSet<long>();
                    inside = () => t.Graph.Values.RegisterMultiSet<Node>();
                    register = () => t.Graph.Values.RegisterMultiSet<NodeList>();
                    clrType = typeof(MultiSet<NodeList>);
                    environment = EnvironmentOf<Relations.MultiSetContainer>;
                    break;
            }

            ColumnType? registered = null;
            Exception? failed = null;
            var registrar = new Thread(() =>
            {
                try
                {
                    registered = register();
                }
                catch (Exception exception)
                {
                    failed = exception;
                }
            })
            { IsBackground = true };
            var waited = false;
            Assert.Equal(classes, environment() is not null);
            t.Graph.Push();
            inside();
            Assert.Equal(classes, environment()!.HoldsIds);
            t.Root.PopHook = _ =>
            {
                t.Root.PopHook = null;
                registrar.Start();
                waited = SpinWait.SpinUntil(() => ThreadProbe.Waits(registrar), Patience);
            };

            t.Graph.Pop();

            Assert.True(registrar.Join(Patience));
            Assert.True(waited);
            Assert.Equal(0, Depth(t));
            if (registered is null)
            {
                var refusal = Assert.IsType<InvalidOperationException>(failed);
                Assert.Contains("in use on another thread", refusal.Message, StringComparison.Ordinal);
                Assert.False(t.Graph.Values.TryGetType(clrType, out _));
                if (classes)
                    Assert.False(environment()!.HoldsIds);
                else
                    Assert.Null(environment());
            }
            else
            {
                Assert.Null(failed);
                Assert.Null(registered.Level);
                Assert.True(t.Graph.Values.Holds(registered));
                var env = ((IContainerColumnType)registered).Environment;
                Assert.Same(environment(), env);
                Assert.Equal(classes, env.HoldsIds);
            }

            containers.CheckInvariants();

            Relations.ContainerEnvBase? EnvironmentOf<TContainer>()
                where TContainer : struct, Relations.IContainerValue<TContainer> =>
                containers.TryGetEnvironment<TContainer>(out var env) ? env : null;
        }

        /// <summary>
        /// A set, pair, vector, map or multiset type registration that another thread starts while a pop holds the
        /// graph, before anything of the level is put back (<see cref="Scope.PopHook"/> starts it there), waits for the
        /// pop and only then looks up its types, so it registers over the types the pop leaves: one over types
        /// registered before the push registers after the pop, outside every level, and one over a type registered
        /// inside the level is refused, as that type is.
        /// </summary>
        [Theory]
        [InlineData("set")]
        [InlineData("pair")]
        [InlineData("vec")]
        [InlineData("map")]
        [InlineData("multiset")]
        public void AContainerRegistrationDuringAPopWaitsForItAndRegistersOverTheTypesItLeaves(string kind)
        {
            var t = new NodeTheory();
            Func<ColumnType> register;
            Action refuse;
            Func<bool> registeredInside;

            // Each kind's environment is registered before the push, by a type of the kind over longs; the graph
            // registers Set<i64> itself.
            switch (kind)
            {
                case "set":
                    register = () => t.Graph.Values.RegisterSet<bool>();
                    refuse = () => t.Graph.Values.RegisterSet<Point>();
                    registeredInside = () => t.Graph.Values.TryGetType<Set<Point>>(out _);
                    break;
                case "pair":
                    t.Graph.Values.RegisterPair<long, long>();
                    register = () => t.Graph.Values.RegisterPair<string, long>();
                    refuse = () => t.Graph.Values.RegisterPair<Point, long>();
                    registeredInside = () => t.Graph.Values.TryGetType<Pair<Point, long>>(out _);
                    break;
                case "vec":
                    t.Graph.Values.RegisterVec<long>();
                    register = () => t.Graph.Values.RegisterVec<string>();
                    refuse = () => t.Graph.Values.RegisterVec<Point>();
                    registeredInside = () => t.Graph.Values.TryGetType<Vec<Point>>(out _);
                    break;
                case "map":
                    t.Graph.Values.RegisterMap<long, long>();
                    register = () => t.Graph.Values.RegisterMap<string, long>();
                    refuse = () => t.Graph.Values.RegisterMap<long, Point>();
                    registeredInside = () => t.Graph.Values.TryGetType<Map<long, Point>>(out _);
                    break;
                default:
                    t.Graph.Values.RegisterMultiSet<long>();
                    register = () => t.Graph.Values.RegisterMultiSet<string>();
                    refuse = () => t.Graph.Values.RegisterMultiSet<Point>();
                    registeredInside = () => t.Graph.Values.TryGetType<MultiSet<Point>>(out _);
                    break;
            }

            ColumnType? registered = null;
            Exception? failed = null;
            Exception? caught = null;
            var registrar = new Thread(() =>
            {
                try
                {
                    registered = register();
                }
                catch (Exception exception)
                {
                    failed = exception;
                }
            })
            { IsBackground = true };
            var refused = new Thread(() =>
            {
                try
                {
                    refuse();
                }
                catch (Exception exception)
                {
                    caught = exception;
                }
            })
            { IsBackground = true };
            var waited = false;
            t.Graph.Push();
            t.Graph.Values.Register<Point>("Point");
            t.Root.PopHook = _ =>
            {
                t.Root.PopHook = null;
                registrar.Start();
                refused.Start();
                waited = SpinWait.SpinUntil(() => ThreadProbe.Waits(registrar) && ThreadProbe.Waits(refused), Patience);
            };

            t.Graph.Pop();

            Assert.True(registrar.Join(Patience));
            Assert.True(refused.Join(Patience));
            Assert.True(waited);
            Assert.Equal(0, Depth(t));
            Assert.Null(failed);
            Assert.NotNull(registered);
            Assert.Null(registered.Level);
            Assert.True(t.Graph.Values.Holds(registered));
            Assert.All(((IContainerColumnType)registered).ElementTypes, element => Assert.True(t.Graph.Values.Holds(element)));
            var refusal = Assert.IsType<ArgumentException>(caught);
            Assert.Equal(Unregistered, refusal.Message);
            Assert.False(registeredInside());
            t.Graph.Engine.ContainerValues.CheckInvariants();
        }

        /// <summary>
        /// Gets the number of push levels the root holds open.
        /// </summary>
        /// <param name="t">The theory.</param>
        /// <returns>The depth of the innermost open level; 0 for none.</returns>
        static int Depth(NodeTheory t) => t.Root.CurrentLevel?.Depth ?? 0;

        /// <summary>
        /// Gets the length of an origin's chain: the origin and every origin above it.
        /// </summary>
        /// <param name="origin">The origin.</param>
        /// <returns>The number of origins.</returns>
        static int ChainLength(ScopeOrigin origin)
        {
            var length = 0;
            for (var current = origin; current is not null; current = current.Parent)
                length++;

            return length;
        }

        /// <summary>
        /// A theory whose rule <c>count</c> counts <c>num</c> up from each number below 4 to 4, tagging each number it
        /// counts from as <c>(Wrap (Lit x))</c>, with <c>num(0)</c> assumed.
        /// </summary>
        /// <returns>The theory.</returns>
        static NodeTheory Counting()
        {
            var t = new NodeTheory();
            t.Rules.DefineRule("count", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Where(Int64Primitives.Less.Of(x, 4L));
                r.Then(t.Num.Of(Int64Primitives.Add.Of(x, 1L)), t.Tag.Of(t.Wrap.Of(t.Lit.Of(x))));
            });
            t.Root.Assume(t.Num.Of(0L));
            return t;
        }

        /// <summary>
        /// Defines <c>acc</c>, a function of numbers whose merge function <c>picky</c> throws.
        /// </summary>
        /// <param name="t">The theory.</param>
        /// <returns>The function.</returns>
        static Function<long, long> Picky(NodeTheory t) =>
            t.Graph.DefineFunction<long, long>("acc", FunctionMerge.Of<long>("picky", (old, @new) => throw new InvalidOperationException("no")));

        /// <summary>
        /// Asserts that a call reported the failure of <c>acc</c>'s merge function with the library's detail: its
        /// message, no rule, and the exception the merge function threw as the inner exception.
        /// </summary>
        /// <param name="e">The call's exception.</param>
        static void AssertPickyFailed(RuleEvaluationException e)
        {
            Assert.Equal("the merge 'picky' of function 'acc' threw InvalidOperationException: no", e.Message);
            Assert.Null(e.RuleName);
            Assert.Equal("no", Assert.IsType<InvalidOperationException>(e.InnerException).Message);
        }

        /// <summary>
        /// The refusal of a table defined inside a popped level.
        /// </summary>
        /// <param name="name">The table's name.</param>
        /// <returns>The message.</returns>
        static string Table(string name) => $"Table '{name}' was defined inside a push level that has been popped.";

        /// <summary>
        /// Asserts that a column type registered inside a popped level refuses through its own handle to format and to
        /// compare (<see cref="ColumnType{T}.Format(T)"/>, <see cref="ColumnType.Format(object)"/>,
        /// <see cref="ColumnType{T}.Compare(T, T)"/>), with the refusal that names it and the popped level.
        /// </summary>
        /// <typeparam name="T">The CLR type of the values.</typeparam>
        /// <param name="type">The column type.</param>
        /// <param name="x">One value.</param>
        /// <param name="y">The other value.</param>
        static void AssertHandleRefuses<T>(ColumnType<T> type, T x, T y) where T : notnull
        {
            var popped = $"Column type {type.Name} was registered inside a push level that has been popped.";
            Assert.Equal(popped, Assert.Throws<InvalidOperationException>(() => type.Format(x)).Message);
            Assert.Equal(popped, Assert.Throws<InvalidOperationException>(() => ((ColumnType)type).Format(x)).Message);
            Assert.Equal(popped, Assert.Throws<InvalidOperationException>(() => type.Compare(x, y)).Message);
        }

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
