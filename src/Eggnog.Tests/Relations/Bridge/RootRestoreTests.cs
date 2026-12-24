using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

using Xunit;

using static Eggnog.Relations.Tests.BridgeTestUtil;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Tests for the root's save and restore (<see cref="EGraph.SaveRoot"/>, <see cref="EGraph.RestoreRoot"/>):
    /// egglog's push and pop (src/lib.rs:704-728), with the root restored in place. A restored root equals a second
    /// clone of its database taken at the save, and the e-graph's state beside it equals its state then
    /// (<see cref="RootState"/>); every holder sees the restored state; what lies outside the copy is not put back: the
    /// change stamp never goes back and the restore count rises, and a failure not taken and the intern tables stay,
    /// as egglog's shared panic channel and intern tables do; a save first merges what was staged and not merged, and
    /// refuses a host write that a merge function stages meanwhile; and every other refusal comes before anything
    /// changes.
    /// </summary>
    public class RootRestoreTests
    {

        /// <summary>
        /// The message of a save or restore refused from inside an operation of the root's thread domain.
        /// </summary>
        const string Reentrant = "cannot be called from inside another operation";

        /// <summary>
        /// Fills the root of <paramref name="g"/> with what a level can take back: rows of relations, a constructor and
        /// a lattice, unions, two rules planned by a run and a third left unplanned, containers of classes, a class
        /// constant, an interned string, an external function and a panic.
        /// </summary>
        static (Value[] Ids, EGraphRuleId[] Rules) Populate(ContextGraph g)
        {
            var e = g.EGraph;
            var r = g.Root;
            var ids = Enumerable.Range(0, 8).Select(_ => r.FreshId()).ToArray();
            g.Assert(r, g.Edge, ids[0], ids[1]);
            g.Assert(r, g.Edge, ids[1], ids[2]);
            g.Assert(r, g.Mark, ids[3]);
            r.StageRow(g.Low, [ids[0], g.Int(4)]);
            r.StageUnion(ids[4], ids[5]);
            r.FlushUpdates();
            r.AddTerm(g.Num, [g.Int(1)]);
            var rules = new[] { g.EdgeToPath(), g.Transitive(), g.UnionEdges() };
            r.RunRules(rules[0], rules[1]);
            e.GetContainerValue(new VecContainer(ids[0].Rep, ids[1].Rep));
            e.GetContainerValue(new VecContainer(ids[6].Rep));
            e.AddTable(new FunctionConfig
            {
                Schema = [ColumnTy.Id, ColumnTy.Id],
                Default = DefaultVal.Fail,
                Merge = MergeFn.IdConst(ids[7]),
                Name = "pinned",
            });
            e.BaseValues.RegisterType<StringCodec, string>();
            e.BaseValues.Get<StringCodec, string>("kept");
            Register(e, (_, args) => args[0]);
            e.NewPanic("before");
            return (ids, rules);
        }

        /// <summary>
        /// Changes everything a level can change at the root: rows, unions, a run that plans the unplanned rule and
        /// unions through it, a freed rule, containers of a known type and of a new one, a table with a rule over it, a
        /// class constant, external functions, eager and lazy panics, a base type, values interned in old and new
        /// types, and the report level.
        /// </summary>
        static void FillLevel(ContextGraph g, Value[] ids, EGraphRuleId[] rules)
        {
            var e = g.EGraph;
            var r = g.Root;
            var fresh = Enumerable.Range(0, 4).Select(_ => r.FreshId()).ToArray();
            g.Assert(r, g.Edge, ids[2], fresh[0]);
            g.Assert(r, g.Edge, fresh[0], fresh[1]);
            r.StageRow(g.Low, [ids[0], g.Int(2)]);
            r.StageUnion(ids[0], ids[6]);
            r.FlushUpdates();
            r.AddTerm(g.Add, [ids[0], fresh[2]]);
            r.RunRules(rules);
            e.FreeRule(rules[1]);
            e.GetContainerValue(new VecContainer(fresh[0].Rep));
            e.GetContainerValue(new SetContainer(fresh[1].Rep, fresh[2].Rep));
            var extra = g.Relation("extra", ColumnTy.Id);
            var rb = e.NewRule("extra-mark", true);
            var x = rb.NewVar(ColumnTy.Id);
            rb.QueryTable(extra, [x, rb.NewVar(g.UnitType)], false);
            rb.Set(g.Mark, [x, RuleEntry.Const(g.Unit, g.UnitType)]);
            var marking = rb.Build();
            g.Assert(r, extra, fresh[3]);
            r.RunRules(marking, rules[0]);
            e.AddTable(new FunctionConfig
            {
                Schema = [ColumnTy.Id, ColumnTy.Id],
                Default = DefaultVal.Fail,
                Merge = MergeFn.IdConst(fresh[3]),
                Name = "pinned-inside",
            });
            Register(e, (_, args) => args[1]);
            e.NewPanic("inside");
            e.NewPanicLazy(() => "lazy");
            e.BaseValues.RegisterType<DoubleCodec, double>();
            e.BaseValues.Get<DoubleCodec, double>(0.5);
            e.BaseValues.Get<StringCodec, string>("inside");
            e.ReportLevel = ReportLevel.StageInfo;
        }

        /// <summary>
        /// Declares <c>weight(id) -&gt; i64</c>, merged by asserting equality.
        /// </summary>
        static FunctionId Weight(ContextGraph g)
        {
            return g.EGraph.AddTable(new FunctionConfig
            {
                Schema = [ColumnTy.Id, g.I64],
                Default = DefaultVal.Fail,
                Merge = MergeFn.AssertEq,
                Name = "weight",
            });
        }

        /// <summary>
        /// Declares <c>name(i64) -&gt; i64</c>, whose merge throws: a primitive that fails with an exception, which is
        /// not a recorded failure.
        /// </summary>
        static FunctionId ThrowingMerge(EGraph egraph, ColumnTy i64, string name)
        {
            var fail = Register(egraph, (_, _) => throw new InvalidOperationException("merge failed"));
            return egraph.AddTable(new FunctionConfig
            {
                Schema = [i64, i64],
                Default = DefaultVal.Fail,
                Merge = MergeFn.Primitive(fail, MergeFn.Old, MergeFn.New),
                Name = name,
            });
        }

        /// <summary>
        /// Builds <c>edge(x, y) =&gt; hook(x)</c>, naive so that it matches every edge, whose primitive calls
        /// <paramref name="call"/>: an operation called from a rule's external function.
        /// </summary>
        static EGraphRuleId RuleCalling(ContextGraph g, Action call)
        {
            var hook = Register(g.EGraph, (_, args) =>
            {
                call();
                return args[0];
            });

            var rb = g.EGraph.NewRule("hook", false);
            var x = rb.NewVar(ColumnTy.Id);
            var y = rb.NewVar(ColumnTy.Id);
            rb.QueryTable(g.Edge, [x, y, rb.NewVar(g.UnitType)], false);
            rb.CallExternalFunc(hook, [x], ColumnTy.Id, () => "hook");
            return rb.Build();
        }

        /// <summary>
        /// Lists the elements of every vector container of <paramref name="egraph"/>.
        /// </summary>
        static List<uint[]> Vectors(EGraph egraph)
        {
            var collector = new ContainerCollector<VecContainer>();
            egraph.ContainerValues.ForEach<VecContainer, ContainerCollector<VecContainer>>(ref collector);
            return collector.Items.Select(item => item.Container.Values.ToArray()).ToList();
        }

        /// <summary>
        /// Asserts that <paramref name="call"/> throws exactly <typeparamref name="TException"/> with a message that
        /// contains <paramref name="fragment"/>.
        /// </summary>
        static void Refused<TException>(Action call, string fragment)
            where TException : Exception
        {
            var error = Assert.Throws<TException>(call);
            Assert.Contains(fragment, error.Message);
        }

        /// <summary>
        /// Runs <paramref name="body"/> while another thread holds <paramref name="context"/>'s thread domain.
        /// </summary>
        static void WhileAnotherThreadHolds(Context context, Action body)
        {
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var owner = ConcurrencyTestThread.Start(() =>
            {
                using (context.Domain.Enter())
                {
                    held.Set();
                    release.Wait();
                }
            });

            held.Wait();
            try
            {
                body();
            }
            finally
            {
                release.Set();
                owner.Join();
            }
        }

        /// <summary>
        /// Sets the private field <paramref name="name"/> of <paramref name="egraph"/>: a corruption the holder check
        /// reports.
        /// </summary>
        static void SetField(EGraph egraph, string name, object value)
        {
            typeof(EGraph).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(egraph, value);
        }

        /// <summary>
        /// The part of <see cref="EGraph.DescribeRootCounts"/> that counts <paramref name="label"/>: the one that
        /// starts with it.
        /// </summary>
        static string CountOf(EGraph egraph, string label)
        {
            return Assert.Single(egraph.DescribeRootCounts().Split(", "), part => part.StartsWith(label + " ", StringComparison.Ordinal));
        }

        /// <summary>
        /// A restore takes a level back whole: the root database equals a second clone taken at the save, down to
        /// storage order and hash layout, and the e-graph's state beside it equals its state at the save; for a level
        /// that changed nothing, and for one that changed everything a level can.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ARestoreEqualsASecondCloneTakenAtTheSave(bool busy)
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var (ids, rules) = Populate(g);
            var snapshot = e.SaveRoot();
            var database = RootState.OfDatabase(e.Database.Clone());
            var bridge = RootState.OfBridge(e);
            if (busy)
            {
                FillLevel(g, ids, rules);
                Assert.NotEqual(database.ToString(), RootState.OfDatabase(e.Database).ToString());
                Assert.NotEqual(bridge.ToString(), RootState.OfBridge(e).ToString());
            }

            e.RestoreRoot(snapshot);
            RootState.AssertEqual(database, RootState.OfDatabase(e.Database));
            RootState.AssertEqual(bridge, RootState.OfBridge(e));
            g.Root.CheckInvariants();
            Assert.Equal(0, e.Store.OpenLevels);

            // The restored root goes on.
            g.Root.RunRules(rules);
            g.Root.CheckInvariants();
        }

        /// <summary>
        /// The ids and epochs a level took are given out again: the first id and the clock after the restore are the
        /// level's first ones, and the level's first term gets its id again.
        /// </summary>
        [Fact]
        public void IdsAndTimestampsAreMintedAgain()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            g.Assert(r, g.Mark, r.FreshId());
            r.FlushUpdates();
            var snapshot = e.SaveRoot();
            var id = e.FreshId();
            var stamp = e.NextTimestamp;
            var term = r.AddTerm(g.Num, [g.Int(7)]);
            Assert.True(e.NextTimestamp > stamp);

            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.Equal(stamp, e.NextTimestamp);
            Assert.Equal(id, r.FreshId());
            Assert.Equal(term, r.AddTerm(g.Num, [g.Int(7)]));
        }

        /// <summary>
        /// A string interned inside a level keeps its value after the restore, and interning it again finds it: the
        /// intern tables of the types registered before the save are shared with the copy, as egglog's are.
        /// </summary>
        [Fact]
        public void AStringInternedInsideALevelKeepsItsValue()
        {
            var e = NewEGraph();
            var values = e.BaseValues;
            values.RegisterType<StringCodec, string>();
            var before = values.Get<StringCodec, string>("before");
            var snapshot = e.SaveRoot();
            var inside = values.Get<StringCodec, string>("inside");
            var interned = values.InternedCount;

            e.RestoreRoot(snapshot);
            e.Root.CheckInvariants();
            Assert.Same(values, e.BaseValues);
            Assert.Equal("inside", values.Unwrap<StringCodec, string>(inside));
            Assert.Equal(inside, values.Get<StringCodec, string>("inside"));
            Assert.Equal("before", values.Unwrap<StringCodec, string>(before));
            Assert.Equal(interned, values.InternedCount);
        }

        /// <summary>
        /// After two nested restores every holder sees the restored state: the five references to the union-find, the
        /// e-graph's and the root's finds, the counters, the read-only view, the schema's root views and the action
        /// registry's table sizes; and a child made after a freeze reads the restored rows and classes.
        /// </summary>
        [Fact]
        public void EveryHolderSeesTheRestoredState()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var store = e.Store;
            var db = e.Database;
            var ids = Enumerable.Range(0, 6).Select(_ => r.FreshId()).ToArray();
            g.Assert(r, g.Edge, ids[2], ids[3]);
            r.StageUnion(ids[1], ids[0]);
            r.FlushUpdates();
            var canonical = e.GetCanonInUf(ids[1]);
            var unions = e.UnionCount;
            var displaced = r.Context.DisplacedCount;
            var minted = store.Counters.Read(e.IdCounter);
            var edge = e.GetTable(g.Edge);
            var keys = ContextGraph.Keys(r, g.Edge);

            var outer = e.SaveRoot();
            r.StageUnion(ids[2], ids[3]);
            r.FlushUpdates();
            var inner = e.SaveRoot();
            g.Assert(r, g.Edge, ids[4], ids[5]);
            r.StageUnion(ids[4], ids[5]);
            r.FlushUpdates();
            g.Relation("extra", ColumnTy.Id);
            e.RestoreRoot(inner);
            r.CheckInvariants();
            e.RestoreRoot(outer);
            r.CheckInvariants();

            var table = (DisplacedTable)db.GetTable(e.UnionFindTable);
            Assert.Same(table, store.RootUnionFind);
            Assert.Same(table, db.Catalog[e.UnionFindTable]);
            Assert.Same(table, RootState.Field<DisplacedTable>(e, "unionFind"));
            Assert.Same(table, r.Context.UnionFindTable);
            Assert.Same(table.UnionFind, r.Context.UnionFind.Root);
            Assert.Same(r.Context.UnionFind, r.Context.FinderForChildren);
            Assert.Equal(unions, e.UnionCount);
            Assert.Equal(canonical, e.GetCanonInUf(ids[1]));
            Assert.Equal(ids[3], e.GetCanonInUf(ids[3]));
            Assert.Equal(canonical, r.Find(ids[0]));
            Assert.Equal(ids[2], r.Find(ids[2]));
            Assert.True(r.Context.AreEqual(ids[0].Rep, ids[1].Rep));
            Assert.False(r.Context.AreEqual(ids[2].Rep, ids[3].Rep));
            Assert.False(r.Context.AreEqual(ids[4].Rep, ids[5].Rep));
            Assert.Equal(displaced, r.Context.DisplacedCount);
            Assert.Same(db.Counters, store.Counters);
            Assert.Equal(minted, store.Counters.Read(e.IdCounter));
            Assert.True(DatabaseView.TryGetForCatalog(db.Catalog, out var view));
            Assert.Same(db.ReadOnlyView, view);
            Assert.Same(db.GetTable(edge), view.GetTable(edge));
            Assert.Same(db.GetTable(edge), store.Schema.RootView(edge).Layers[0]!.Table);
            var sizes = e.WithExecutionState(state => e.ActionRegistry.TableSizes(state)).ToDictionary(pair => pair.Key, pair => pair.Value);
            Assert.Equal(1, sizes["edge"]);
            Assert.False(sizes.ContainsKey("extra"));

            // A child of the frozen root reads the restored rows and classes, and unions on its own.
            r.Freeze();
            using var child = r.CreateChild();
            Assert.Equal(keys, ContextGraph.Keys(child, g.Edge));
            Assert.True(child.Context.AreEqual(ids[0].Rep, ids[1].Rep));
            Assert.False(child.Context.AreEqual(ids[2].Rep, ids[3].Rep));
            child.StageUnion(ids[2], ids[3]);
            child.FlushUpdates();
            Assert.True(child.Context.AreEqual(ids[2].Rep, ids[3].Rep));
            Assert.False(r.Context.AreEqual(ids[2].Rep, ids[3].Rep));
            child.CheckInvariants();
        }

        /// <summary>
        /// A rule first planned inside a level has no plan and does not inherit after the restore, as egglog's pop puts
        /// back the rule's copy from before its first run; a rule planned before the save keeps its plan object. The
        /// next run plans the rule again.
        /// </summary>
        [Fact]
        public void ARuleFirstPlannedInsideALevelLosesItsPlan()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var a = r.FreshId();
            var b = r.FreshId();
            var planned = g.EdgeToPath();
            var unplanned = g.Transitive();
            r.RunRules(planned);
            var plan = e.GetRuleInfo(planned).CachedPlan;
            Assert.NotNull(plan);
            Assert.Null(e.GetRuleInfo(unplanned).CachedPlan);

            var snapshot = e.SaveRoot();
            g.Assert(r, g.Edge, a, b);
            r.RunRules(planned, unplanned);
            var inside = e.GetRuleInfo(unplanned).CachedPlan;
            Assert.NotNull(inside);
            Assert.True(e.GetRuleInfo(unplanned).AllowInheritance);

            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.Null(e.GetRuleInfo(unplanned).CachedPlan);
            Assert.False(e.GetRuleInfo(unplanned).AllowInheritance);
            Assert.Same(plan, e.GetRuleInfo(planned).CachedPlan);
            Assert.True(e.GetRuleInfo(planned).AllowInheritance);

            g.Assert(r, g.Edge, a, b);
            g.Assert(r, g.Edge, b, a);
            r.RunRules(planned, unplanned);
            Assert.NotNull(e.GetRuleInfo(unplanned).CachedPlan);
            Assert.NotSame(inside, e.GetRuleInfo(unplanned).CachedPlan);
            Assert.Same(plan, e.GetRuleInfo(planned).CachedPlan);
            Assert.Equal(ContextGraph.Keys(r, g.Edge), ContextGraph.Keys(r, g.Path));
            r.CheckInvariants();
        }

        /// <summary>
        /// Every restore makes an extractor that watches the root stale: one made before a level that wrote nothing or
        /// something, one made inside a level before any write, whose marks equal the restored root's so that only the
        /// restore count tells, and one made inside after a write. One made after the restore extracts. One made inside
        /// a level that declared a function, whose table the restored root lacks, is reported stale as every other is.
        /// </summary>
        [Fact]
        public void ExtractorsMadeBeforeOrInsideALevelAreStale()
        {
            var g = new ContextExtractionGraph();
            var e = g.Fx.EGraph;
            var a = g.Root.AddTerm(g.Leaf, [g.Int(1)]);
            var w = g.Root.AddTerm(g.Wrap, [a]);
            var tables = new[] { e.GetTable(g.Leaf), e.GetTable(g.Wrap), e.GetTable(g.Pair) };

            // A level that writes nothing.
            var beforeQuiet = Extractor.CreateOnDemand(g.Schema);
            Assert.Equal("(wrap (leaf 1))", g.Text(beforeQuiet, w));
            var quiet = e.SaveRoot();
            var insideQuiet = Extractor.CreateOnDemand(g.Schema, g.Root);
            Assert.Equal("(wrap (leaf 1))", g.Text(insideQuiet, w));
            e.RestoreRoot(quiet);
            g.Root.CheckInvariants();
            Assert.Contains("changed", Assert.Throws<InvalidOperationException>(() => g.Text(beforeQuiet, w)).Message);
            Assert.Contains("changed", Assert.Throws<InvalidOperationException>(() => g.Text(insideQuiet, w)).Message);

            // A level that writes.
            var beforeBusy = Extractor.CreateOnDemand(g.Schema, g.Root);
            Assert.Equal("(wrap (leaf 1))", g.Text(beforeBusy, w));
            var busy = e.SaveRoot();
            var insideBefore = Extractor.CreateOnDemand(g.Schema, g.Root);
            var watch = new ExtractionWatch(g.Root.Context, tables);
            var p = g.Root.AddTerm(g.Pair, [a, w]);
            var insideAfter = Extractor.CreateOnDemand(g.Schema, g.Root);
            Assert.Equal("(pair (leaf 1) (wrap (leaf 1)))", g.Text(insideAfter, p));
            e.RestoreRoot(busy);
            g.Root.CheckInvariants();
            Assert.Contains("changed", Assert.Throws<InvalidOperationException>(() => g.Text(beforeBusy, w)).Message);
            Assert.Contains("changed", Assert.Throws<InvalidOperationException>(() => g.Text(insideBefore, w)).Message);
            Assert.Contains("changed", Assert.Throws<InvalidOperationException>(() => g.Text(insideAfter, w)).Message);

            // The watch made inside before the write recorded what the restored root holds: only the count tells.
            var after = new ExtractionWatch(g.Root.Context, tables);
            Assert.Equal(ExtractionWatch.NoChange, after.FindChange());
            Assert.Equal(ExtractionWatch.Restored, watch.FindChange());
            Assert.Equal(RootState.Field<ExtractionTableMark[]>(after, "marks"), RootState.Field<ExtractionTableMark[]>(watch, "marks"));
            Assert.Equal(RootState.Field<TableVersion[]>(after, "unionFinds"), RootState.Field<TableVersion[]>(watch, "unionFinds"));

            var fresh = Extractor.CreateOnDemand(g.Schema, g.Root);
            Assert.Equal("(wrap (leaf 1))", g.Text(fresh, w));

            // A level that declares a function: the restore count is read before the tables, one of which is gone.
            var declaring = e.SaveRoot();
            g.Fx.Constructor("late", g.E, 1, g.E);
            var late = Extractor.CreateOnDemand(g.Schema, g.Root);
            Assert.Equal("(wrap (leaf 1))", g.Text(late, w));
            e.RestoreRoot(declaring);
            g.Root.CheckInvariants();
            var stale = Assert.Throws<InvalidOperationException>(() => g.Text(late, w));
            Assert.Equal("The e-graph changed since the extractor was created; create a new one.", stale.Message);
        }

        /// <summary>
        /// A term extracted inside a level renders the same text after the restore, which drops or gives out again what
        /// the level made that the term names: a <see cref="VecSort"/> vector interned inside, a value of a base type
        /// registered inside, and a function value, whose id the function value interned first after the restore takes
        /// again.
        /// </summary>
        [Fact]
        public void ATermExtractedInsideALevelRendersTheSameTextAfterTheRestore()
        {
            var fx = new ExtractionFixture();
            var e = fx.EGraph;
            var node = new EqSort("Node");
            var vec = new VecSort("VecI", fx.I64);
            string[] targets = ["inside", "after"];
            var fn = new FunctionSort("Fn", id => (targets[id], Array.Empty<Sort>()), e.BaseValues.GetTypeId<StringCodec, string>());
            var i32 = new BaseSort<Int32Codec, int>("i32");
            var snapshot = e.SaveRoot();

            var function = e.GetContainerValue(new FunctionContainer(0, default, []));
            var i32Type = e.BaseValues.RegisterType<Int32Codec, int>();
            var holder = e.AddTable(new FunctionConfig
            {
                Schema = [ColumnTy.Base(i32Type), ColumnTy.Id, ColumnTy.Id, ColumnTy.Id],
                Default = DefaultVal.FreshId,
                Merge = MergeFn.UnionId,
                Name = "holder",
                CanSubsume = true,
            });
            fx.Schema.Declare(holder, new FunctionSignature { Inputs = [i32, vec, fn], Output = node, IsConstructor = true, Cost = 1 });
            var items = e.GetContainerValue(new Relations.VecContainer(false, [fx.Int(1).Rep, fx.Int(2).Rep]));
            var held = fx.Make(holder, e.BaseValues.Get<Int32Codec, int>(7), items, function);
            var term = Extractor.CreateOnDemand(fx.Schema).ExtractTerm(node, held);
            var text = term.ToString();
            Assert.Equal("(holder 7 (vec-of 1 2) (unstable-fn \"inside\"))", text);

            e.RestoreRoot(snapshot);
            e.Root.CheckInvariants();
            Assert.Throws<InvalidOperationException>(() => e.BaseValues.GetTypeId<Int32Codec, int>());
            Assert.Equal(function, e.GetContainerValue(new FunctionContainer(1, default, [])));
            Assert.Equal(text, term.ToString());
            var dag = new TermDag();
            Assert.Equal(text, dag.ToString(term.AddTo(dag)));
        }

        /// <summary>
        /// Three nested levels restore innermost first, each to its own save; a restore out of order, or of a level
        /// restored already, is refused.
        /// </summary>
        [Fact]
        public void NestingThreeDeep()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var (ids, rules) = Populate(g);
            var levels = new List<(RootSnapshot Snapshot, RootState Database, RootState Bridge)>();
            for (var depth = 0; depth < 3; depth++)
            {
                var snapshot = e.SaveRoot();
                levels.Add((snapshot, RootState.OfDatabase(e.Database.Clone()), RootState.OfBridge(e)));
                Assert.Equal(depth + 1, e.Store.OpenLevels);
                var fresh = r.FreshId();
                g.Assert(r, g.Edge, ids[depth], fresh);
                r.StageUnion(ids[depth + 4], fresh);
                r.FlushUpdates();
                g.Relation($"level{depth}", ColumnTy.Id);
                r.RunRules(rules);
            }

            Refused<InvalidOperationException>(() => e.RestoreRoot(levels[0].Snapshot), "restore the levels opened after it first");
            Refused<InvalidOperationException>(() => e.RestoreRoot(levels[1].Snapshot), "restore the levels opened after it first");
            for (var depth = 2; depth >= 0; depth--)
            {
                var (snapshot, database, bridge) = levels[depth];
                e.RestoreRoot(snapshot);
                r.CheckInvariants();
                RootState.AssertEqual(database, RootState.OfDatabase(e.Database));
                RootState.AssertEqual(bridge, RootState.OfBridge(e));
                Assert.Equal(depth, e.Store.OpenLevels);
                Refused<InvalidOperationException>(() => e.RestoreRoot(snapshot), "restored already");
            }
        }

        /// <summary>
        /// A save restored at once leaves the root as it was before the save, closes the level and raises the restore
        /// count by one.
        /// </summary>
        [Fact]
        public void ASaveRestoredAtOnceLeavesTheRootAsItWas()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            Populate(g);
            var database = RootState.OfDatabase(e.Database);
            var bridge = RootState.OfBridge(e);
            var restores = e.Store.RestoreCount;
            var snapshot = e.SaveRoot();
            Assert.Equal(1, e.Store.OpenLevels);

            e.RestoreRoot(snapshot);
            g.Root.CheckInvariants();
            RootState.AssertEqual(database, RootState.OfDatabase(e.Database));
            RootState.AssertEqual(bridge, RootState.OfBridge(e));
            Assert.Equal(0, e.Store.OpenLevels);
            Assert.Equal(restores + 1, e.Store.RestoreCount);
        }

        /// <summary>
        /// The change stamp is outside the copy and never repeats: a save leaves it, a level's merge moves it, the
        /// restore of a level that changed rows moves it once more, to a value never seen, and the restore of a level
        /// that changed none leaves it.
        /// </summary>
        [Fact]
        public void VersionNeverRepeats()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var a = r.FreshId();
            var b = r.FreshId();
            g.Assert(r, g.Edge, a, b);
            r.FlushUpdates();
            var seen = new HashSet<long> { r.Version };
            var saved = r.Version;
            var snapshot = e.SaveRoot();
            Assert.Equal(saved, r.Version);

            g.Assert(r, g.Edge, b, a);
            r.FlushUpdates();
            var inside = r.Version;
            Assert.True(seen.Add(inside));
            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.Equal(inside + 1, r.Version);
            Assert.True(seen.Add(r.Version));

            var quiet = r.Version;
            snapshot = e.SaveRoot();
            e.FreshId();
            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.Equal(quiet, r.Version);
        }

        /// <summary>
        /// A save with nothing pending takes no epoch.
        /// </summary>
        [Fact]
        public void ASaveWithNothingPendingTakesNoClockStep()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            Populate(g);
            var clock = e.NextTimestamp;
            var snapshot = e.SaveRoot();
            Assert.Equal(clock, e.NextTimestamp);
            e.RestoreRoot(snapshot);
            g.Root.CheckInvariants();
            Assert.Equal(clock, e.NextTimestamp);
        }

        /// <summary>
        /// A root whose clock has run out saves and restores: with nothing pending neither call takes an epoch, and the
        /// invariant checks that run with them read the raw counter, not the clock. The restore puts back the root of
        /// the save, its clock included.
        /// </summary>
        [Fact]
        public void ARootWhoseClockRanOutSavesAndRestores()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            Populate(g);
            var store = e.Store;
            store.Counters.IncrementBy(store.ClockCounter, Value.StaleRep - store.Counters.Read(store.ClockCounter));
            Assert.True(store.ClockExhausted);

            var snapshot = e.SaveRoot();
            var database = RootState.OfDatabase(e.Database.Clone());
            var bridge = RootState.OfBridge(e);
            g.Root.CheckInvariants();
            var id = e.FreshId();

            e.RestoreRoot(snapshot);
            RootState.AssertEqual(database, RootState.OfDatabase(e.Database));
            RootState.AssertEqual(bridge, RootState.OfBridge(e));
            g.Root.CheckInvariants();
            Assert.True(store.ClockExhausted);
            Assert.Equal(id, e.FreshId());
        }

        /// <summary>
        /// A rule run that threw after its first action batch (200 matches, a gate that throws after 150) leaves its
        /// tables notified with nothing staged: the save drains the notifications and takes no epoch, and the rule runs
        /// whole after the restore.
        /// </summary>
        [Fact]
        public void ASaveAfterARuleRunThatThrewTakesNoClockStep()
        {
            var e = NewEGraph();
            var i64 = IntType(e);
            var add = Register(e, (state, args) =>
            {
                var sum = state.BaseValues.Unwrap<Int64Codec, long>(new Value(args[0])) + state.BaseValues.Unwrap<Int64Codec, long>(new Value(args[1]));
                return state.BaseValues.Get<Int64Codec, long>(sum).Rep;
            });
            var src = Constructor(e, "src", false, i64);
            var acc = e.AddTable(new FunctionConfig
            {
                Schema = [i64, i64],
                Default = DefaultVal.Fail,
                Merge = MergeFn.Primitive(add, MergeFn.Old, MergeFn.New),
                Name = "acc",
            });

            const int N = 200;
            for (var i = 0; i < N; i++)
                e.AddTerm(src, [Int(e, i)]);

            var fail = true;
            var gateCalls = 0;
            var gate = Register(e, (_, args) =>
            {
                if (fail && ++gateCalls > 150)
                    throw new InvalidOperationException("gate closed");

                return args[0];
            });

            var rb = e.NewRule("count", true);
            var k = rb.NewVar(i64);
            var id = rb.NewVar(ColumnTy.Id);
            rb.QueryTable(src, [k, id], false);
            rb.CallExternalFunc(gate, [k], i64, () => "gate");
            rb.Set(acc, [e.BaseValueConstant<Int64Codec, long>(0), e.BaseValueConstant<Int64Codec, long>(1)]);
            var rule = rb.Build();

            Assert.Throws<InvalidOperationException>(() => e.RunRules(rule));
            Assert.False(e.Database.Catalog.Notifications.IsEmpty);
            var clock = e.NextTimestamp;
            var snapshot = e.SaveRoot();
            Assert.Equal(clock, e.NextTimestamp);
            Assert.True(e.Database.Catalog.Notifications.IsEmpty);
            Assert.Empty(Rows(e, acc));

            e.RestoreRoot(snapshot);
            e.Root.CheckInvariants();
            fail = false;
            var report = e.RunRules(rule);
            Assert.Equal(N, report.RuleSetReport.NumMatches("count"));
            Assert.Equal(N, Unint(e, Assert.Single(Rows(e, acc)).Values[1]));
        }

        /// <summary>
        /// A root flush whose merge threw after its union merged leaves the union-find grown and its epoch unended: the
        /// save's rebuild finishes the work, so the root is clean and the clock ends one step per pass past the failed
        /// epoch; the union is in the saved state and survives the restore, and the row whose merge threw is gone.
        /// </summary>
        [Fact]
        public void ASaveAfterARootFlushThatThrewMergesWhatWasStaged()
        {
            var e = NewEGraph();
            var i64 = IntType(e);
            var acc = ThrowingMerge(e, i64, "acc");
            var r = e.Root;
            var a = r.FreshId();
            var b = r.FreshId();
            var c = r.FreshId();
            var d = r.FreshId();
            r.AddValues([(acc, [Int(e, 1), Int(e, 10)])]);
            r.StageUnion(a, b);
            r.StageRow(acc, [Int(e, 1), Int(e, 20)]);
            var failed = e.NextTimestamp;
            Refused<InvalidOperationException>(() => r.FlushUpdates(), "merge failed");
            Assert.Equal(failed, e.NextTimestamp);
            Assert.False(r.IsClean);

            var snapshot = e.SaveRoot();
            Assert.True(r.IsClean);
            Assert.True(r.Context.LastRebuildPasses > 0);
            Assert.Equal(failed + (uint)r.Context.LastRebuildPasses, e.NextTimestamp);
            Assert.True(r.Context.AreEqual(a.Rep, b.Rep));
            Assert.True(r.TryLookup(acc, [Int(e, 1)], out var value));
            Assert.Equal(Int(e, 10), value);

            r.StageUnion(c, d);
            r.FlushUpdates();
            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.True(r.Context.AreEqual(a.Rep, b.Rep));
            Assert.False(r.Context.AreEqual(c.Rep, d.Rep));
            Assert.True(r.TryLookup(acc, [Int(e, 1)], out value));
            Assert.Equal(Int(e, 10), value);
        }

        /// <summary>
        /// A root flush of rows only whose first table's merge threw leaves the other table of the stratum unmerged and
        /// its epoch unended: the save merges that table's rows at the failed epoch and ends it, one clock step.
        /// </summary>
        [Fact]
        public void ASaveAfterARowOnlyFlushThatThrewMergesTheRest()
        {
            var e = NewEGraph();
            var i64 = IntType(e);
            var acc = ThrowingMerge(e, i64, "acc");
            var other = e.AddTable(new FunctionConfig
            {
                Schema = [i64, i64],
                Default = DefaultVal.Fail,
                Merge = MergeFn.AssertEq,
                Name = "other",
            });
            var deps = e.Database.Dependencies;
            Assert.True(e.GetTable(acc).Index < e.GetTable(other).Index);
            Assert.Equal(deps.LevelOf(e.GetTable(acc)), deps.LevelOf(e.GetTable(other)));
            var r = e.Root;
            r.AddValues([(acc, [Int(e, 1), Int(e, 10)])]);
            r.StageRow(acc, [Int(e, 1), Int(e, 20)]);
            r.StageRow(other, [Int(e, 1), Int(e, 30)]);
            var failed = e.NextTimestamp;
            Refused<InvalidOperationException>(() => r.FlushUpdates(), "merge failed");
            Assert.Equal(failed, e.NextTimestamp);
            Assert.False(r.TryLookup(other, [Int(e, 1)], out _));

            var snapshot = e.SaveRoot();
            Assert.Equal(failed + 1, e.NextTimestamp);
            Assert.True(r.TryLookup(other, [Int(e, 1)], out var value));
            Assert.Equal(Int(e, 30), value);
            Assert.Equal(failed, PhysicalRow(e, other, Int(e, 1).Rep)[2]);
            Assert.True(r.TryLookup(acc, [Int(e, 1)], out value));
            Assert.Equal(Int(e, 10), value);

            r.StageRow(other, [Int(e, 2), Int(e, 40)]);
            r.FlushUpdates();
            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.True(r.TryLookup(other, [Int(e, 1)], out value));
            Assert.Equal(Int(e, 30), value);
            Assert.False(r.TryLookup(other, [Int(e, 2)], out _));
        }

        /// <summary>
        /// A raw escape stages a row and a union that nothing flushes: the save merges both, in an epoch of their own,
        /// and they survive the restore.
        /// </summary>
        [Fact]
        public void ASaveMergesWhatARawEscapeStaged()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var ids = Enumerable.Range(0, 4).Select(_ => r.FreshId()).ToArray();
            Assert.True(e.ActionRegistry.TryGetTable("edge", out var edge));
            e.WithExecutionState(state =>
            {
                edge!.Insert(state, [ids[0].Rep, ids[1].Rep, g.Unit.Rep]);
                e.ActionRegistry.UnionAction.Union(state, ids[2].Rep, ids[3].Rep);
                return 0;
            });

            Assert.False(e.Database.Catalog.Notifications.IsEmpty);
            var clock = e.NextTimestamp;
            var snapshot = e.SaveRoot();
            Assert.True(e.NextTimestamp > clock);
            Assert.True(r.IsClean);
            var keys = ContextGraph.Keys(r, g.Edge);
            Assert.Equal([$"{ids[0].Rep} {ids[1].Rep}"], keys);
            Assert.True(r.Context.AreEqual(ids[2].Rep, ids[3].Rep));

            g.Assert(r, g.Edge, ids[1], ids[0]);
            r.StageUnion(ids[0], ids[1]);
            r.FlushUpdates();
            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.Equal(keys, ContextGraph.Keys(r, g.Edge));
            Assert.True(r.Context.AreEqual(ids[2].Rep, ids[3].Rep));
            Assert.False(r.Context.AreEqual(ids[0].Rep, ids[1].Rep));
        }

        /// <summary>
        /// A save's catch-up runs merge functions holding the root's domain and no definition lock, as every flush
        /// does: a thread that a merge function waits for, and that defines a table and saves, is refused at the
        /// domain, as in any flush, rather than left waiting for a lock the save holds.
        /// </summary>
        [Fact]
        public void ASavesMergeFunctionDoesNotHoldTheDefinitionLocks()
        {
            var e = NewEGraph();
            var i64 = IntType(e);
            var refusals = new List<string>();
            ConcurrencyTestThread? other = null;
            var ended = false;
            var merge = Register(e, (_, args) =>
            {
                other ??= ConcurrencyTestThread.Start(() =>
                {
                    try
                    {
                        e.AddTable(new FunctionConfig { Schema = [i64, i64], Default = DefaultVal.Fail, Merge = MergeFn.Old, Name = "late" });
                    }
                    catch (InvalidOperationException error)
                    {
                        refusals.Add(error.Message);
                    }

                    try
                    {
                        e.SaveRoot();
                    }
                    catch (InvalidOperationException error)
                    {
                        refusals.Add(error.Message);
                    }
                });

                ended = other.Join(TimeSpan.FromSeconds(30));
                return args[1];
            });

            var acc = e.AddTable(new FunctionConfig
            {
                Schema = [i64, i64],
                Default = DefaultVal.Fail,
                Merge = MergeFn.Primitive(merge, MergeFn.Old, MergeFn.New),
                Name = "acc",
            });

            e.AddValues([(acc, [Int(e, 1), Int(e, 10)])]);
            e.Root.StageRow(acc, [Int(e, 1), Int(e, 20)]);
            var functions = e.FunctionCount;
            var snapshot = e.SaveRoot();
            Assert.NotNull(other);
            other.Join();
            Assert.True(ended, "the thread the merge function waited for did not end");
            Assert.Equal(2, refusals.Count);
            Assert.All(refusals, message => Assert.Contains("two threads", message));
            Assert.Equal(functions, e.FunctionCount);
            Assert.Equal(1, e.Store.OpenLevels);
            var rows = new[] { $"{Int(e, 1).Rep} {Int(e, 20).Rep}" };
            Assert.Equal(rows, Show(e, acc));
            e.RestoreRoot(snapshot);
            e.Root.CheckInvariants();
            Assert.Equal(rows, Show(e, acc));
        }

        /// <summary>
        /// A merge function that stages a host write at the root while the save's catch-up merges makes the save throw,
        /// in every build, with what the catch-up merged kept, the write left staged and no level opened; a flush
        /// merges the write, and the save then goes through.
        /// </summary>
        [Fact]
        public void AHostWriteStagedByTheCatchUpsMergeFailsTheSave()
        {
            var e = NewEGraph();
            var i64 = IntType(e);
            var log = e.AddTable(new FunctionConfig
            {
                Schema = [i64, i64],
                Default = DefaultVal.Fail,
                Merge = MergeFn.AssertEq,
                Name = "log",
            });

            var one = Int(e, 1);
            var staged = false;
            var pick = Register(e, (_, args) =>
            {
                if (staged == false)
                {
                    staged = true;
                    e.Root.StageRow(log, [one, one]);
                }

                return args[1];
            });

            var acc = e.AddTable(new FunctionConfig
            {
                Schema = [i64, i64],
                Default = DefaultVal.Fail,
                Merge = MergeFn.Primitive(pick, MergeFn.Old, MergeFn.New),
                Name = "acc",
            });

            var r = e.Root;
            r.AddValues([(acc, [one, Int(e, 10)])]);
            r.StageRow(acc, [one, Int(e, 20)]);
            Refused<InvalidOperationException>(() => e.SaveRoot(), "A merge function staged a write at the root during the save's catch-up");
            Assert.True(staged);
            Assert.Equal(0, e.Store.OpenLevels);
            Assert.False(r.IsClean);
            Assert.Equal([$"{one.Rep} {Int(e, 20).Rep}"], Show(e, acc));
            Assert.Empty(Show(e, log));

            r.FlushUpdates();
            var rows = new[] { $"{one.Rep} {one.Rep}" };
            Assert.Equal(rows, Show(e, log));
            var snapshot = e.SaveRoot();
            Assert.Equal(1, e.Store.OpenLevels);
            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.Equal(rows, Show(e, log));
        }

        /// <summary>
        /// A failure recorded and not taken before a save stays recorded through the save, which merges a write staged
        /// as a host write, or through a raw escape and left to the merge of the tables notified again, without taking
        /// it, and through a restore: the next run throws it, as egglog's next <c>run_rules</c> takes the panic its
        /// push left.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void AFailureRecordedBeforeASaveStaysForTheNextRun(bool restore, bool raw)
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var weight = Weight(g);
            var rule = g.EdgeToPath();
            var a = r.FreshId();
            var b = r.FreshId();
            e.AddValues([(weight, [a, g.Int(1)])]);
            e.AddValues([(weight, [a, g.Int(2)])]);
            if (raw)
            {
                Assert.True(e.ActionRegistry.TryGetTable("edge", out var edge));
                e.WithExecutionState(state =>
                {
                    edge!.Insert(state, [a.Rep, b.Rep, g.Unit.Rep]);
                    return 0;
                });

                Assert.True(r.IsClean);
                Assert.False(e.Database.Catalog.Notifications.IsEmpty);
            }
            else
            {
                g.Assert(r, g.Edge, a, b);
            }

            var snapshot = e.SaveRoot();
            Assert.True(r.IsClean);
            Assert.Equal([$"{a.Rep} {b.Rep}"], ContextGraph.Keys(r, g.Edge));
            if (restore)
            {
                e.RestoreRoot(snapshot);
                r.CheckInvariants();
            }

            var error = Assert.Throws<PanicException>(() => e.RunRules(rule));
            Assert.Equal(EGraph.IllegalMergeMessage("weight"), error.PanicMessage);
            e.RunRules(rule);
            r.CheckInvariants();
        }

        /// <summary>
        /// A failure the save's own merge records, of a row a raw escape staged and left to the merge of the tables
        /// notified again, stays recorded through the save and through a restore: the next run throws it, as egglog's
        /// push takes no panic.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AFailureTheSavesMergeRecordsStaysForTheNextRun(bool restore)
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var weight = Weight(g);
            var rule = g.EdgeToPath();
            var a = r.FreshId();
            e.AddValues([(weight, [a, g.Int(1)])]);
            Assert.True(e.ActionRegistry.TryGetTable("weight", out var handle));
            e.WithExecutionState(state =>
            {
                handle!.Insert(state, [a.Rep, g.Int(2).Rep]);
                return 0;
            });

            Assert.True(r.IsClean);
            Assert.False(e.Database.Catalog.Notifications.IsEmpty);
            var snapshot = e.SaveRoot();
            Assert.True(e.Database.Catalog.Notifications.IsEmpty);
            if (restore)
            {
                e.RestoreRoot(snapshot);
                r.CheckInvariants();
            }

            var error = Assert.Throws<PanicException>(() => e.RunRules(rule));
            Assert.Equal(EGraph.IllegalMergeMessage("weight"), error.PanicMessage);
            e.RunRules(rule);
            r.CheckInvariants();
        }

        /// <summary>
        /// Unions under containers of classes inside a level, then a restore: the next union rebuilds the restored
        /// containers incrementally and leaves them canonical.
        /// </summary>
        [Fact]
        public void AContainerRebuildAfterARestoreSucceeds()
        {
            var e = NewEGraph();
            var ids = Enumerable.Range(0, 4).Select(_ => e.FreshId()).ToArray();
            foreach (var id in ids)
                e.GetContainerValue(new VecContainer(id.Rep));

            var snapshot = e.SaveRoot();
            Union(e, ids[0], ids[1]);
            Union(e, ids[2], ids[3]);
            Assert.Equal(2, Vectors(e).Count);
            e.RestoreRoot(snapshot);
            e.Root.CheckInvariants();
            Assert.Equal(4, Vectors(e).Count);

            Union(e, ids[1], ids[2]);
            e.Root.CheckInvariants();
            e.ContainerValues.CheckInvariants();
            var vectors = Vectors(e);
            Assert.Equal(3, vectors.Count);
            Assert.All(vectors.SelectMany(elements => elements), element => Assert.Equal(element, e.GetCanonInUf(new Value(element)).Rep));
        }

        /// <summary>
        /// A level grows a table; after the restore a naive rule over it matches only the restored rows: the view rules
        /// read is made again over the restored tables.
        /// </summary>
        [Fact]
        public void ARootRunAfterARestoreReadsOnlyRestoredRows()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var ids = Enumerable.Range(0, 4).Select(_ => r.FreshId()).ToArray();
            var naive = g.EdgeToPath(semiNaive: false, name: "naive");
            g.Assert(r, g.Edge, ids[0], ids[1]);
            Assert.Equal(1, r.RunRules(naive).RuleSetReport.NumMatches("naive"));

            var snapshot = e.SaveRoot();
            g.Assert(r, g.Edge, ids[1], ids[2]);
            g.Assert(r, g.Edge, ids[2], ids[3]);
            Assert.Equal(3, r.RunRules(naive).RuleSetReport.NumMatches("naive"));
            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.Equal(1, r.RunRules(naive).RuleSetReport.NumMatches("naive"));
            Assert.Equal([$"{ids[0].Rep} {ids[1].Rep}"], ContextGraph.Keys(r, g.Path));
        }

        /// <summary>
        /// Work that ended with a union and its rebuild leaves no row past any table's rebuild watermark; the copy
        /// keeps the watermarks, so a freeze after the restore has nothing to settle and takes no epoch.
        /// </summary>
        [Fact]
        public void AFreezeAfterARestoreTakesNoSettleEpoch()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var ids = Enumerable.Range(0, 4).Select(_ => r.FreshId()).ToArray();
            g.Assert(r, g.Edge, ids[0], ids[1]);
            g.Assert(r, g.Edge, ids[2], ids[3]);
            r.AddTerm(g.Add, [ids[0], ids[2]]);
            r.StageUnion(ids[1], ids[2]);
            r.FlushUpdates();
            var schema = e.Store.Schema;
            foreach (var table in schema.FunctionTables)
                Assert.False(schema[table]!.Root.HasRowsSinceRebuild(e.UnionFindTable));

            var snapshot = e.SaveRoot();
            g.Assert(r, g.Edge, ids[3], ids[0]);
            r.StageUnion(ids[0], ids[3]);
            r.FlushUpdates();
            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            var clock = e.Store.ReadClock();
            r.Freeze();
            Assert.True(r.IsFrozen);
            Assert.Equal(clock, e.Store.ReadClock());
        }

        /// <summary>
        /// A failure recorded inside a level and not taken stays across the restore, as egglog's copies share their
        /// panic channel: the next run throws it.
        /// </summary>
        [Fact]
        public void AFailureRecordedInsideALevelStaysAcrossTheRestore()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var weight = Weight(g);
            var rule = g.EdgeToPath();
            var a = r.FreshId();
            var snapshot = e.SaveRoot();
            e.AddValues([(weight, [a, g.Int(1)])]);
            e.AddValues([(weight, [a, g.Int(2)])]);

            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.False(r.TryLookup(weight, [a], out _));
            var error = Assert.Throws<PanicException>(() => e.RunRules(rule));
            Assert.Equal(EGraph.IllegalMergeMessage("weight"), error.PanicMessage);
            e.RunRules(rule);
        }

        /// <summary>
        /// Rows and unions staged at the root inside a level and not flushed are the level's: the restore drops them.
        /// </summary>
        [Fact]
        public void HostWritesStagedInsideALevelAreDropped()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var ids = Enumerable.Range(0, 4).Select(_ => r.FreshId()).ToArray();
            var snapshot = e.SaveRoot();
            g.Assert(r, g.Edge, ids[0], ids[1]);
            r.StageUnion(ids[2], ids[3]);
            Assert.False(r.IsClean);

            e.RestoreRoot(snapshot);
            Assert.True(r.IsClean);
            r.CheckInvariants();
            r.FlushUpdates();
            Assert.Empty(ContextGraph.Keys(r, g.Edge));
            Assert.False(r.Context.AreEqual(ids[2].Rep, ids[3].Rep));
        }

        /// <summary>
        /// A container type registered over base values before the save that came to hold ids inside the level holds
        /// none after the restore, and the container values hold no eq containers again.
        /// </summary>
        [Fact]
        public void ATypeThatCameToHoldIdsInsideALevelGoesBack()
        {
            var e = NewEGraph();
            var environment = e.RegisterBaseContainerType<VecContainer>();
            var values = e.ContainerValues;
            Assert.False(environment.HoldsIds);
            Assert.False(values.HasEqContainers);
            var snapshot = e.SaveRoot();
            Assert.Same(environment, e.RegisterEqContainerType<VecContainer>());
            Assert.True(environment.HoldsIds);
            Assert.True(values.HasEqContainers);

            e.RestoreRoot(snapshot);
            e.Root.CheckInvariants();
            Assert.Same(environment, values.GetEnvironment<VecContainer>());
            Assert.False(environment.HoldsIds);
            Assert.False(values.HasEqContainers);
        }

        /// <summary>
        /// A function declared inside a level no longer resolves by name after the restore, where egglog's shared
        /// registry would resolve it to a table id the restored database lacks or has given to another table; the
        /// function and table ids go to the next declaration, which resolves under its own name only.
        /// </summary>
        [Fact]
        public void ANameRegisteredInsideALevelNoLongerResolves()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var registry = e.ActionRegistry;
            var snapshot = e.SaveRoot();
            var extra = g.Relation("extra", ColumnTy.Id);
            var table = e.GetTable(extra);
            Assert.True(registry.TryGetTable("extra", out _));

            e.RestoreRoot(snapshot);
            g.Root.CheckInvariants();
            Assert.False(registry.TryGetTable("extra", out _));
            Assert.Equal(extra.Index, e.FunctionCount);
            var other = g.Relation("other", ColumnTy.Id);
            Assert.Equal(extra, other);
            Assert.Equal(table, e.GetTable(other));
            Assert.True(registry.TryGetTable("other", out var action));
            Assert.Equal(table, action!.Table);
            Assert.False(registry.TryGetTable("extra", out _));
            g.Root.CheckInvariants();
        }

        /// <summary>
        /// An eager panic made inside a level is forgotten with its external function: the same message after the
        /// restore makes a new function, while a panic made before the save is still found.
        /// </summary>
        [Fact]
        public void APanicCreatedInsideALevelIsForgotten()
        {
            var e = NewEGraph();
            var before = e.NewPanic("before");
            var snapshot = e.SaveRoot();
            var inside = e.NewPanic("inside");
            Assert.Equal(inside, e.NewPanic("inside"));
            var function = e.Database.ExternalFunctions[inside];

            e.RestoreRoot(snapshot);
            e.Root.CheckInvariants();
            Assert.False(e.Database.ExternalFunctions.TryGet(inside, out _));
            Assert.Equal(before, e.NewPanic("before"));
            var count = e.Database.ExternalFunctions.Count;
            var again = e.NewPanic("inside");
            Assert.Equal(count + 1, e.Database.ExternalFunctions.Count);
            Assert.NotSame(function, e.Database.ExternalFunctions[again]);
            e.Root.CheckInvariants();
        }

        /// <summary>
        /// A rule builder made before a save, given a lazy panic inside the level, does not build after the level's
        /// restore, which gives the panic's id out again: built, the rule would own another function, and free it with
        /// itself. A builder made after the restore builds and runs.
        /// </summary>
        [Fact]
        public void ABuilderMadeBeforeARestoreDoesNotBuildAfterIt()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var hook = Register(e, (_, args) => args[0]);
            var rb = e.NewRule("spanning", true);
            var x = rb.NewVar(ColumnTy.Id);
            rb.QueryTable(g.Edge, [x, rb.NewVar(ColumnTy.Id), rb.NewVar(g.UnitType)], false);
            var snapshot = e.SaveRoot();
            var hooked = rb.CallExternalFunc(hook, [x], ColumnTy.Id, () => "lazy");
            rb.Set(g.Mark, [hooked, RuleEntry.Const(g.Unit, g.UnitType)]);
            var lazy = Assert.Single(rb.Query.OwnedFunctions.ToArray());
            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.False(e.Database.ExternalFunctions.TryGet(lazy, out _));
            var other = e.NewPanic("other");
            Assert.Equal(lazy, other);
            Refused<InvalidOperationException>(() => rb.Build(), "restored");
            Refused<InvalidOperationException>(() => rb.Build(), "restored");
            Assert.True(e.Database.ExternalFunctions.TryGet(other, out _));
            r.CheckInvariants();

            var fresh = e.NewRule("spanning", true);
            var y = fresh.NewVar(ColumnTy.Id);
            fresh.QueryTable(g.Edge, [y, fresh.NewVar(ColumnTy.Id), fresh.NewVar(g.UnitType)], false);
            var called = fresh.CallExternalFunc(hook, [y], ColumnTy.Id, () => "lazy");
            fresh.Set(g.Mark, [called, RuleEntry.Const(g.Unit, g.UnitType)]);
            var rule = fresh.Build();
            var a = r.FreshId();
            g.Assert(r, g.Edge, a, r.FreshId());
            r.RunRules(rule);
            Assert.Equal([$"{a.Rep}"], ContextGraph.Keys(r, g.Mark));
            r.CheckInvariants();
        }

        /// <summary>
        /// The bridge's union-find set, by reflection, to a clone of table 0 with the same unions, so that the root
        /// stays clean, is reported under <c>holders:</c>.
        /// </summary>
        [Fact]
        public void TheBridgeHolderCheckReportsAStaleUnionFind()
        {
            var e = NewEGraph();
            var r = e.Root;
            r.StageUnion(r.FreshId(), r.FreshId());
            r.FlushUpdates();
            r.CheckInvariants();
            var stale = (DisplacedTable)e.Store.RootUnionFind.Clone();
            SetField(e, "unionFind", stale);
            Assert.True(r.IsClean);
            var error = Assert.Throws<ContextInvariantException>(() => r.CheckInvariants());
            Assert.Contains(error.Violations, v => v.StartsWith("holders:") && v.Contains("union-find"));
        }

        /// <summary>
        /// A handle of the action registry over another function's table, which egglog's shared registry gives after a
        /// pop, is reported under <c>holders:</c>.
        /// </summary>
        [Fact]
        public void TheBridgeHolderCheckReportsAHandleOverAnotherFunctionsTable()
        {
            var e = NewEGraph();
            Constructor(e, "num", false, IntType(e));
            var later = Constructor(e, "later", false, IntType(e));
            e.Root.CheckInvariants();
            e.ActionRegistry.RegisterTable("num", new TableAction(e, later));
            var error = Assert.Throws<ContextInvariantException>(() => e.Root.CheckInvariants());
            Assert.Contains(error.Violations, v => v.StartsWith("holders:") && v.Contains("num"));
        }

        /// <summary>
        /// Function tables that are not the functions' own, set by reflection, are reported under <c>holders:</c>, each
        /// alone: an entry naming another function's table; a list one entry short; and a function, with its table,
        /// taken from an e-graph that declared more, whose table the schema lacks.
        /// </summary>
        [Theory]
        [InlineData("another function's table")]
        [InlineData("one entry short")]
        [InlineData("a table the schema lacks")]
        public void TheBridgeHolderCheckReportsFunctionTablesThatAreNotTheFunctions(string corruption)
        {
            var e = NewEGraph();
            Constructor(e, "num", false, IntType(e));
            Constructor(e, "later", false, IntType(e));
            e.Root.CheckInvariants();
            var functions = RootState.Field<FunctionInfo[]>(e, "functions");
            var tables = RootState.Field<TableId[]>(e, "functionTables");
            Assert.Equal(2, functions.Length);
            string expected;
            switch (corruption)
            {
                case "another function's table":
                    SetField(e, "functionTables", new[] { tables[1], tables[1] });
                    expected = $"lists table {tables[1]} for function 0 (num), whose table is {tables[0]}";
                    break;

                case "one entry short":
                    SetField(e, "functionTables", new[] { tables[0] });
                    expected = "lists 1 function tables for 2 functions";
                    break;

                default:
                    var other = NewEGraph();
                    for (var i = 0; i < 4; i++)
                        Constructor(other, $"f{i}", false, IntType(other));

                    var stranger = RootState.Field<FunctionInfo[]>(other, "functions")[3];
                    Assert.Null(e.Store.Schema[stranger.Table]);
                    SetField(e, "functions", new[] { functions[0], functions[1], stranger });
                    SetField(e, "functionTables", new[] { tables[0], tables[1], stranger.Table });
                    expected = $"the table {stranger.Table} of function 2 (f3) is not registered with the schema";
                    break;
            }

            var error = Assert.Throws<ContextInvariantException>(() => e.Root.CheckInvariants());
            var violation = Assert.Single(error.Violations);
            Assert.StartsWith("holders:", violation);
            Assert.Contains(expected, violation);
        }

        /// <summary>
        /// The holder check reads the e-graph's holders under the definition gate, which a declaration publishes them
        /// under: at a frozen root, where the checker takes no domain, a check started while the gate is held waits for
        /// it, so it never sees a declaration half published.
        /// </summary>
        [Fact]
        public void TheBridgeHolderCheckReadsUnderTheDefinitionGate()
        {
            var e = NewEGraph();
            Constructor(e, "num", false, IntType(e));
            e.Root.Freeze();
            var gate = RootState.Field<object>(e, "definitionGate");
            var calling = false;
            ConcurrencyTestThread checker;
            lock (gate)
            {
                checker = ConcurrencyTestThread.Start(() =>
                {
                    Volatile.Write(ref calling, true);
                    e.Root.CheckInvariants();
                });

                var spin = new SpinWait();
                var deadline = Environment.TickCount64 + 30_000;
                while (Volatile.Read(ref calling) == false || (checker.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) == 0)
                {
                    Assert.True(Environment.TickCount64 < deadline, "the check neither blocked nor ended");
                    spin.SpinOnce();
                }

                Assert.True((checker.ThreadState & ThreadState.Stopped) == 0, "the check ended while the gate was held");
            }

            Assert.True(checker.Join(TimeSpan.FromSeconds(30)), "the check did not end once the gate was released");
        }

        /// <summary>
        /// The counts a DEBUG save and restore compare count every piece a level adds to: each addition inside a level
        /// changes the part of <see cref="EGraph.DescribeRootCounts"/> that counts it (a counter; a table, with its
        /// action; a rule; an external function; a panic function; a container type, then a container of a known type;
        /// a base value type), and the restore puts the whole description back.
        /// </summary>
        [Fact]
        public void TheRootCountsCountEveryPieceALevelAddsTo()
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var (ids, _) = Populate(g);
            var before = e.DescribeRootCounts();
            var snapshot = e.SaveRoot();
            Assert.Equal(before, e.DescribeRootCounts());

            void Changes(Action addition, params string[] labels)
            {
                var parts = labels.Select(label => CountOf(e, label)).ToArray();
                addition();
                for (var i = 0; i < labels.Length; i++)
                    Assert.NotEqual(parts[i], CountOf(e, labels[i]));
            }

            Changes(() => e.Store.AddCounter(), "counters");
            Changes(() => g.Relation("extra", ColumnTy.Id), "tables", "actions");
            Changes(() => g.EdgeToPath(), "rules");
            Changes(() => Register(e, (_, args) => args[0]), "external functions");
            Changes(() => e.NewPanic("inside"), "panic functions");
            Changes(() => e.GetContainerValue(new SetContainer(ids[0].Rep)), "container types");
            Changes(() => e.GetContainerValue(new VecContainer(ids[2].Rep)), "container types");
            Changes(() => e.BaseValues.RegisterType<DoubleCodec, double>(), "base value types");

            e.RestoreRoot(snapshot);
            Assert.Equal(before, e.DescribeRootCounts());
            g.Root.CheckInvariants();
        }

#if DEBUG
        /// <summary>
        /// A DEBUG restore whose counts differ from those its save recorded throws once it has restored: the recorded
        /// counts, overwritten by reflection, stand for a piece the restore missed.
        /// </summary>
        [Fact]
        public void ADebugRestoreWhoseCountsDifferFromTheSavesThrows()
        {
            var e = NewEGraph();
            var snapshot = e.SaveRoot();
            Assert.Equal(e.DescribeRootCounts(), snapshot.Counts);
            typeof(RootSnapshot).GetField("<Counts>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(snapshot, "tables 0");
            Refused<InvalidOperationException>(() => e.RestoreRoot(snapshot), $"The root's counts changed across the restore: tables 0; now {e.DescribeRootCounts()}.");
            Assert.Equal(0, e.Store.OpenLevels);
            e.Root.CheckInvariants();
        }
#endif

        /// <summary>
        /// Every refusal of a save or a restore comes before anything changes: a frozen root; a null snapshot, another
        /// e-graph's, a consumed one, an outer one; a call from inside a write batch, a raw escape, a visitor or a
        /// rule's external function; another thread holding the root's domain; a root frozen after the save. Where a
        /// level is open at the refusal it stays open, and its snapshot restores afterwards unless the root froze.
        /// </summary>
        [Theory]
        [InlineData("save of a frozen root")]
        [InlineData("restore of a null snapshot")]
        [InlineData("restore of another e-graph's snapshot")]
        [InlineData("restore of a consumed snapshot")]
        [InlineData("restore of an outer snapshot")]
        [InlineData("save inside a write batch")]
        [InlineData("restore inside a write batch")]
        [InlineData("save inside a raw escape")]
        [InlineData("restore inside a raw escape")]
        [InlineData("save inside a visitor")]
        [InlineData("restore inside a visitor")]
        [InlineData("save inside a rule")]
        [InlineData("restore inside a rule")]
        [InlineData("save while another thread holds the domain")]
        [InlineData("restore while another thread holds the domain")]
        [InlineData("restore on a root frozen after the save")]
        public void Refusals(string refusal)
        {
            var g = new ContextGraph();
            var e = g.EGraph;
            var r = g.Root;
            var store = e.Store;
            var a = r.FreshId();
            var b = r.FreshId();
            g.Assert(r, g.Edge, a, b);
            r.FlushUpdates();
            var keys = ContextGraph.Keys(r, g.Edge);
            var snapshot = e.SaveRoot();
            g.Assert(r, g.Edge, b, a);
            r.FlushUpdates();
            Action save = () => e.SaveRoot();
            Action restore = () => e.RestoreRoot(snapshot);
            switch (refusal)
            {
                case "save of a frozen root":
                    e.RestoreRoot(snapshot);
                    r.CheckInvariants();
                    r.Freeze();
                    Refused<InvalidOperationException>(save, "frozen");
                    Assert.Equal(0, store.OpenLevels);
                    return;

                case "restore of a null snapshot":
                    Refused<ArgumentNullException>(() => e.RestoreRoot(null!), "snapshot");
                    break;

                case "restore of another e-graph's snapshot":
                {
                    var other = new ContextGraph().EGraph;
                    var foreign = other.SaveRoot();
                    Refused<ArgumentException>(() => e.RestoreRoot(foreign), "another e-graph");
                    other.RestoreRoot(foreign);
                    other.Root.CheckInvariants();
                    break;
                }

                case "restore of a consumed snapshot":
                    e.RestoreRoot(snapshot);
                    r.CheckInvariants();
                    Refused<InvalidOperationException>(restore, "restored already");
                    Assert.Equal(0, store.OpenLevels);
                    Assert.Equal(keys, ContextGraph.Keys(r, g.Edge));
                    return;

                case "restore of an outer snapshot":
                {
                    var inner = e.SaveRoot();
                    Refused<InvalidOperationException>(restore, "restore the levels opened after it first");
                    Assert.Equal(2, store.OpenLevels);
                    Assert.Equal(0, store.RestoreCount);
                    e.RestoreRoot(inner);
                    r.CheckInvariants();
                    e.RestoreRoot(snapshot);
                    r.CheckInvariants();
                    Assert.Equal(keys, ContextGraph.Keys(r, g.Edge));
                    return;
                }

                case "save inside a write batch":
                    Refused<InvalidOperationException>(() => r.Context.Write(_ => e.SaveRoot()), Reentrant);
                    break;

                case "restore inside a write batch":
                    Refused<InvalidOperationException>(() => r.Context.Write(_ =>
                    {
                        e.RestoreRoot(snapshot);
                        return 0;
                    }), Reentrant);
                    break;

                case "save inside a raw escape":
                    Refused<InvalidOperationException>(() => e.WithExecutionState(_ => e.SaveRoot()), Reentrant);
                    break;

                case "restore inside a raw escape":
                    Refused<InvalidOperationException>(() => e.WithExecutionState(_ =>
                    {
                        e.RestoreRoot(snapshot);
                        return 0;
                    }), Reentrant);
                    break;

                case "save inside a visitor":
                    Refused<InvalidOperationException>(() => r.ForEach(g.Edge, _ => e.SaveRoot()), Reentrant);
                    break;

                case "restore inside a visitor":
                    Refused<InvalidOperationException>(() => r.ForEach(g.Edge, _ => e.RestoreRoot(snapshot)), Reentrant);
                    break;

                case "save inside a rule":
                    Refused<InvalidOperationException>(() => r.RunRules(RuleCalling(g, save)), Reentrant);
                    break;

                case "restore inside a rule":
                    Refused<InvalidOperationException>(() => r.RunRules(RuleCalling(g, restore)), Reentrant);
                    break;

                case "save while another thread holds the domain":
                    WhileAnotherThreadHolds(r.Context, () => Refused<InvalidOperationException>(save, "two threads"));
                    break;

                case "restore while another thread holds the domain":
                    WhileAnotherThreadHolds(r.Context, () => Refused<InvalidOperationException>(restore, "two threads"));
                    break;

                case "restore on a root frozen after the save":
                    r.Freeze();
                    Refused<InvalidOperationException>(restore, "frozen");
                    Assert.Equal(1, store.OpenLevels);
                    Assert.Equal(0, store.RestoreCount);
                    return;

                default:
                    throw new ArgumentOutOfRangeException(nameof(refusal), refusal, "Unknown refusal.");
            }

            Assert.Equal(1, store.OpenLevels);
            Assert.Equal(0, store.RestoreCount);
            e.RestoreRoot(snapshot);
            r.CheckInvariants();
            Assert.Equal(keys, ContextGraph.Keys(r, g.Edge));
        }

    }

}
