using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Xunit;

using static Eggnog.Relations.Tests.DatabaseTestUtil;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Tests for <see cref="Database.RestoreFrom"/> and <see cref="Database.NoteRestore"/>, mostly on bare databases
    /// saved as a store saves its root: the container values and base values made first, then the change stamp read, a
    /// clone taken and the container environments read. A restore puts the clone back, as egglog's pop puts back its
    /// push's clone, while the objects that outside holders reach stay.
    /// </summary>
    public class DatabaseRestoreTests
    {

        /// <summary>
        /// An external function that returns 1.
        /// </summary>
        static readonly ExternalFunction One = ExternalFunction.Create((ExecutionState _, ReadOnlySpan<uint> _, out uint result) =>
        {
            result = 1;
            return true;
        });

        /// <summary>
        /// Saves <paramref name="db"/> as a store saves its root: makes its container values and base values, then
        /// reads the change stamp, clones the database and reads the container environments.
        /// </summary>
        static (Database Copy, DenseIdMap<ContainerTypeId, ContainerEnvBase> Environments, long Stamp) Save(Database db)
        {
            _ = db.Containers;
            _ = db.BaseValues;
            var stamp = db.ChangeStamp;
            var copy = db.Clone();
            return (copy, db.Containers.Environments, stamp);
        }

        /// <summary>
        /// The rows of every table, the counters and the vector containers of <paramref name="db"/>, as text.
        /// </summary>
        static string Describe(Database db)
        {
            var parts = new List<string>();
            for (var i = 0; i < db.TableCount; i++)
                parts.Add($"table {i}: {Dump(db, new TableId(i))}");

            for (var i = 0; i < db.Counters.Count; i++)
                parts.Add($"counter {i}: {db.ReadCounter(new CounterId(i))}");

            var vecs = new ContainerCollector<VecContainer>();
            db.Containers.ForEach<VecContainer, ContainerCollector<VecContainer>>(ref vecs);
            parts.Add("vecs: " + string.Join(" ", vecs.Items.Select(x => $"{x.Id}={x.Container}").Order()));
            return string.Join("\n", parts);
        }

        /// <summary>
        /// Asserts that <paramref name="actual"/> holds what <paramref name="expected"/> holds: rows, counters,
        /// containers, the catalog, strata, the size estimate and the registries' sizes, with nothing notified.
        /// </summary>
        static void AssertSameState(Database expected, Database actual)
        {
            Assert.Equal(Describe(expected), Describe(actual));
            Assert.Equal(expected.TableCount, actual.TableCount);
            Assert.Equal(expected.TableCount, actual.Catalog.Count);
            for (var i = 0; i < expected.TableCount; i++)
            {
                var table = new TableId(i);
                Assert.Same(actual.GetTable(table), actual.Catalog[table]);
                Assert.Equal(expected.Dependencies.LevelOf(table), actual.Dependencies.LevelOf(table));
            }

            Assert.Equal(expected.Dependencies.StratumCount, actual.Dependencies.StratumCount);
            Assert.Equal(expected.TotalSizeEstimate, actual.TotalSizeEstimate);
            Assert.Equal(expected.Counters.Count, actual.Counters.Count);
            Assert.Equal(expected.ExternalFunctions.Count, actual.ExternalFunctions.Count);
            Assert.Equal(expected.Containers.TypeCount, actual.Containers.TypeCount);
            Assert.Equal(expected.BaseValues.InternedCount, actual.BaseValues.InternedCount);
            Assert.True(actual.Catalog.Notifications.IsEmpty);
            actual.Containers.CheckInvariants();
        }

        /// <summary>
        /// Runs <c>edge(x, y), edge(y, z) =&gt; f(x, y, z)</c> once, serially, and returns its match count.
        /// </summary>
        static long RunTwoHops(Database db, TableId edge, ExternalFunctionId f)
        {
            var rsb = db.NewRuleSet();
            var q = rsb.NewRule();
            q.Strategy = PlanStrategy.Gj;
            var x = q.NewVariable("x");
            var y = q.NewVariable("y");
            var z = q.NewVariable("z");
            q.AddAtom(edge, [x, y]);
            q.AddAtom(edge, [y, z]);
            var rb = q.Build();
            rb.CallExternal(f, [x, y, z]);
            rb.Build("hops");
            using var rs = rsb.Build();
            return db.RunRuleSet(rs).NumMatches("hops");
        }

        /// <summary>
        /// Writes, merges, a union, a container rebuild over it, a new table, a new counter, external functions,
        /// containers, a container type, a base value type and a class constant made after the save all go: the
        /// restored database equals a second clone taken at the save, and goes on exactly as that clone does.
        /// </summary>
        [Fact]
        public void ARestoredDatabaseEqualsACloneTakenAtTheSave()
        {
            var (db, uf, num, add, ids) = DatabaseTests.BasicMathEgraph();
            var freed = db.AddExternalFunction(One);
            db.AddExternalFunction(One);
            db.FreeExternalFunction(freed);
            db.Containers.RegisterType<VecContainer>(ids, new UnionContainerMerge(uf));
            db.BaseValues.RegisterType<StringCodec, string>();
            var hello = db.BaseValues.Get<StringCodec, string>("hello");
            var slot = db.AddClassConstant(10, 10);
            Stage(db, num, R(1, 10, 0), R(2, 20, 0));
            Stage(db, add, R(1, 2, 30, 0));
            db.MergeAll();
            db.IncrementCounter(ids);
            db.WithExecutionState(es => db.Containers.RegisterValue(new VecContainer(10, 20), es));
            db.RebuildContainers(uf);
            db.MergeAll();

            var (copy, saved, _) = Save(db);
            var expected = db.Clone();

            // After the save. num(1, 11) meets num(1, 10), whose merge unions 10 and 11, and the container rebuild
            // records the union-find's new length in its tracker.
            Stage(db, num, R(1, 11, 1), R(3, 40, 1));
            Stage(db, add, R(2, 3, 50, 1));
            db.MergeAll();
            db.WithExecutionState(es => db.Containers.RegisterValue(new VecContainer(40), es));
            db.RebuildContainers(uf);
            db.MergeAll();
            var extra = db.AddTable(Function(1, KeepCurrentMerge.Instance));
            Stage(db, extra, R(7, 70, 1));
            db.MergeAll();
            var counter = db.AddCounter();
            db.IncrementCounter(counter);
            db.IncrementCounter(ids);
            Assert.Equal(freed, db.AddExternalFunction(One));
            db.AddExternalFunction(One);
            db.Containers.RegisterType<SetContainer>(ids, new UnionContainerMerge(uf));
            db.BaseValues.RegisterType<DoubleCodec, double>();
            db.BaseValues.Get<StringCodec, string>("after");
            var extraSlot = db.AddClassConstant(40, 40);
            Assert.NotEqual(Describe(expected), Describe(db));

            db.RestoreFrom(copy, saved);

            AssertSameState(expected, db);
            Assert.False(db.Catalog.TryGetTable(extra, out _));
            Assert.Throws<KeyNotFoundException>(() => db.GetTable(extra));
            Assert.Throws<KeyNotFoundException>(() => db.ReadCounter(counter));
            Assert.Equal(10u, db.ReadClassConstant(slot));
            Assert.Throws<IndexOutOfRangeException>(() => db.ReadClassConstant(extraSlot));
            Assert.False(db.Containers.TryGetTypeId<SetContainer>(out _));
            Assert.Throws<InvalidOperationException>(() => db.BaseValues.GetTypeId(typeof(DoubleCodec)));
            Assert.Equal("hello", db.BaseValues.Unwrap<StringCodec, string>(hello));

            // The restored database goes on as the clone does. Its first container rebuild reads the union-find with
            // the tracker of the save, which a tracker of a longer union-find would overrun.
            foreach (var target in new[] { expected, db })
            {
                target.RebuildContainers(uf);
                Stage(target, num, R(1, 12, 2), R(5, 50, 2));
                target.MergeAll();
                target.RebuildContainers(uf);
                target.MergeAll();
                target.WithExecutionState(es => target.Containers.RegisterValue(new VecContainer(50), es));
            }

            Assert.Equal(expected.IncrementCounter(ids), db.IncrementCounter(ids));
            Assert.Equal(expected.AddExternalFunction(One), db.AddExternalFunction(One));
            Assert.Equal(expected.AddTable(Function(1, KeepCurrentMerge.Instance)), db.AddTable(Function(1, KeepCurrentMerge.Instance)));
            Assert.Equal(expected.AddCounter(), db.AddCounter());
            Assert.Equal(expected.AddClassConstant(50, 50), db.AddClassConstant(50, 50));
            Assert.Equal(expected.Containers.RegisterType<SetContainer>(ids, new UnionContainerMerge(uf)), db.Containers.RegisterType<SetContainer>(ids, new UnionContainerMerge(uf)));
            AssertSameState(expected, db);
        }

        /// <summary>
        /// The catalog, counters, container values, environments, base values and read-only view stay the same
        /// objects, so their holders, and execution states finding the view by the catalog, see the restored database;
        /// the tables are the copy's, and the view rules read is made again over them.
        /// </summary>
        [Fact]
        public void TheLiveObjectsStay()
        {
            var (db, uf, num, _, ids) = DatabaseTests.BasicMathEgraph();
            db.Containers.RegisterType<VecContainer>(ids, new UnionContainerMerge(uf));
            var catalog = db.Catalog;
            var counters = db.Counters;
            var containers = db.Containers;
            var env = containers.GetEnvironment<VecContainer>();
            var baseValues = db.BaseValues;
            var view = db.ReadOnlyView;
            var rulesView = db.View;
            Assert.Same(db.GetTableInfo(num), rulesView.GetTableView(num).Layers[0]!.Info);
            var (copy, saved, _) = Save(db);
            var copiedInfo = copy.GetTableInfo(num);
            Stage(db, num, R(1, 10, 0));
            db.MergeAll();

            db.RestoreFrom(copy, saved);

            Assert.Same(catalog, db.Catalog);
            Assert.Same(counters, db.Counters);
            Assert.Same(containers, db.Containers);
            Assert.Same(env, db.Containers.GetEnvironment<VecContainer>());
            Assert.Same(baseValues, db.BaseValues);
            Assert.Same(view, db.ReadOnlyView);
            Assert.True(DatabaseView.TryGetForCatalog(catalog, out var found));
            Assert.Same(view, found);
            Assert.Same(view, db.CreateExecutionState().Clone().View);

            Assert.Same(copiedInfo, db.GetTableInfo(num));
            Assert.Same(copiedInfo.Table, db.Catalog[num]);
            Assert.NotSame(rulesView, db.View);
            Assert.Same(copiedInfo, db.View.GetTableView(num).Layers[0]!.Info);
        }

        /// <summary>
        /// <see cref="Database.NoteRestore"/> moves the change stamp once when it moved since the save, so that no
        /// stamp repeats, and leaves it when nothing a reader sees changed; the restore itself never moves it.
        /// </summary>
        [Fact]
        public void TheStampMovesOnceIfRowsChanged()
        {
            var (db, _, num, _, _) = DatabaseTests.BasicMathEgraph();
            Stage(db, num, R(1, 10, 0));
            db.MergeAll();
            var (copy, saved, stamp) = Save(db);
            Stage(db, num, R(2, 20, 0));
            db.MergeAll();
            Stage(db, num, R(3, 30, 0));
            db.MergeAll();
            var moved = db.ChangeStamp;
            Assert.True(moved > stamp + 1);

            db.RestoreFrom(copy, saved);
            Assert.Equal(moved, db.ChangeStamp);
            db.NoteRestore(stamp);
            Assert.Equal(moved + 1, db.ChangeStamp);

            // After this save nothing a reader sees changes: a counter, an external function, and a write that merges
            // into the row already there.
            (copy, saved, stamp) = Save(db);
            db.AddCounter();
            db.AddExternalFunction(One);
            Stage(db, num, R(1, 10, 0));
            db.MergeAll();
            Assert.Equal(stamp, db.ChangeStamp);

            db.RestoreFrom(copy, saved);
            db.NoteRestore(stamp);
            Assert.Equal(stamp, db.ChangeStamp);
        }

        /// <summary>
        /// The notification list is the one of the save, which had nothing notified: what was staged since is gone with
        /// the tables it was staged into.
        /// </summary>
        [Fact]
        public void NotificationsAreBack()
        {
            var (db, _, num, add, _) = DatabaseTests.BasicMathEgraph();
            var (copy, saved, _) = Save(db);
            Stage(db, num, R(1, 10, 0));
            Stage(db, add, R(1, 2, 30, 0));
            var notifications = db.Catalog.Notifications;
            Assert.False(notifications.IsEmpty);

            db.RestoreFrom(copy, saved);

            Assert.Same(notifications, db.Catalog.Notifications);
            Assert.True(notifications.IsEmpty);
            Assert.False(db.MergeAll());
            Assert.Empty(Rows(db, num));
            Assert.Empty(Rows(db, add));
        }

        /// <summary>
        /// The serial join a run parks reads the tables it ran over, so a restore drops it, as a clone starts without
        /// one; the next run reads the restored tables and parks a join of its own.
        /// </summary>
        [Fact]
        public void TheParkedSerialJoinGoes()
        {
            var db = ExecutionTestUtil.NewDatabase("Serial");
            var edge = db.AddTable(QueryTestUtil.Strict(2, 2));
            Stage(db, edge, R(1, 2), R(2, 3));
            db.MergeAll();
            var hops = db.AddExternalFunction(One);
            Assert.Equal(1L, RunTwoHops(db, edge, hops));
            var (copy, saved, _) = Save(db);
            Stage(db, edge, R(3, 4));
            db.MergeAll();
            Assert.Equal(2L, RunTwoHops(db, edge, hops));
            var parked = typeof(Database).GetField("idleSerialJoin", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.NotNull(parked.GetValue(db));

            db.RestoreFrom(copy, saved);

            Assert.Null(parked.GetValue(db));
            Assert.Equal(1L, RunTwoHops(db, edge, hops));
            Assert.NotNull(parked.GetValue(db));
        }

        /// <summary>
        /// A copy or container map that does not match the database is refused before anything is written, and the
        /// matching ones are then taken.
        /// </summary>
        [Fact]
        public void AMismatchedCopyOrMapIsRefusedBeforeAnyWrite()
        {
            var (db, uf, num, _, ids) = DatabaseTests.BasicMathEgraph();
            db.Containers.RegisterType<VecContainer>(ids, new UnionContainerMerge(uf));
            Stage(db, num, R(1, 10, 0));
            db.MergeAll();
            var (copy, saved, _) = Save(db);
            Stage(db, num, R(2, 20, 0));
            db.MergeAll();
            db.Containers.RegisterType<SetContainer>(ids, new UnionContainerMerge(uf));
            var rows = Rows(db, num);

            Assert.Throws<ArgumentNullException>(() => db.RestoreFrom(null!, saved));
            Assert.Throws<ArgumentNullException>(() => db.RestoreFrom(copy, null!));
            Assert.Throws<ArgumentException>(() => db.RestoreFrom(db, saved));

            // The copy's own environments, a map without the copy's type, and the live map, which has one more type.
            Assert.Throws<ArgumentException>(() => db.RestoreFrom(copy, copy.Containers.Environments));
            Assert.Throws<ArgumentException>(() => db.RestoreFrom(copy, new DenseIdMap<ContainerTypeId, ContainerEnvBase>()));
            Assert.Throws<ArgumentException>(() => db.RestoreFrom(copy, db.Containers.Environments));

            // A copy taken before the database had its container values and base values.
            var bare = new Database();
            var early = bare.Clone();
            Assert.Throws<ArgumentException>(() => bare.RestoreFrom(early, bare.Containers.Environments));

            // Nothing was written.
            Assert.Equal(rows, Rows(db, num));
            Assert.Equal(2, db.Containers.TypeCount);

            db.RestoreFrom(copy, saved);
            Assert.Equal(new[] { R(1, 10, 0) }, Rows(db, num));
            Assert.Equal(1, db.Containers.TypeCount);
        }

        /// <summary>
        /// A frozen root, a child context's database and a database reading through layers attached to it are refused,
        /// and so is a copy that belongs to a context.
        /// </summary>
        [Fact]
        public void FrozenChildAndLayeredDatabasesAreRefused()
        {
            var store = new Store();
            var root = store.Root.Database;
            var (copy, saved, _) = Save(root);
            store.Root.Freeze();
            var child = store.Root.CreateChild();
            Assert.Throws<InvalidOperationException>(() => root.RestoreFrom(copy, saved));
            Assert.Throws<InvalidOperationException>(() => child.Database.RestoreFrom(copy, saved));

            var (db, _, _, _, _) = DatabaseTests.BasicMathEgraph();
            var (_, dbSaved, _) = Save(db);
            Assert.Throws<ArgumentException>(() => db.RestoreFrom(root, dbSaved));

            var levels = new[] { new Database(), new Database() };
            var (levelCopy, levelSaved, _) = Save(levels[0]);
            levels[0].AttachView(new SyntheticLayers(levels));
            Assert.Throws<InvalidOperationException>(() => levels[0].RestoreFrom(levelCopy, levelSaved));
        }

        /// <summary>
        /// A restore from inside a merge, while the table merging is out of the table map, is refused, and the merge
        /// completes.
        /// </summary>
        [Fact]
        public void ARestoreWhileMergingIsRefused()
        {
            var db = new Database(ParallelHeuristics.Serial);
            Database? copy = null;
            DenseIdMap<ContainerTypeId, ContainerEnvBase>? saved = null;
            Exception? refusal = null;
            var f = db.AddTable(Function(1, new ClosureMerge((_, _) =>
            {
                refusal = Record.Exception(() => db.RestoreFrom(copy!, saved!));
                return null;
            })));
            Stage(db, f, R(1, 10, 0));
            db.MergeAll();
            (copy, saved, _) = Save(db);

            // A second row for key 1 calls the merge.
            Stage(db, f, R(1, 11, 1));
            db.MergeAll();

            Assert.IsType<InvalidOperationException>(refusal);
            Assert.Equal(new[] { R(1, 10, 0) }, Rows(db, f));
            Assert.Same(db.GetTable(f), db.Catalog[f]);
        }

    }

}
