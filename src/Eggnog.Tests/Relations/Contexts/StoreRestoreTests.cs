using System;
using System.Collections.Generic;
using System.Linq;

using Xunit;

using static Eggnog.Relations.Tests.LayeredTestUtil;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Tests for the store's save and restore of its root (<see cref="Store.SaveRoot"/>,
    /// <see cref="Store.CommitSave"/>, <see cref="Store.RestoreRoot"/>): egglog's push and pop, with the root restored
    /// in place. A restored root equals a clone taken at the save; every holder of the union-find and of the schema's
    /// entries names the restored tables, also for a child made after a freeze; the change stamp moves once and the
    /// restore count rises; and what cannot be saved, committed or restored is refused before anything changes.
    /// </summary>
    public class StoreRestoreTests
    {

        /// <summary>
        /// A store with a constructor <c>f(id) -&gt; id</c> and a function <c>g(id) -&gt; n</c> merged by the larger
        /// value.
        /// </summary>
        static (Store Store, TableId F, TableId G) NewStore()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(StoreTests.Function(store), [], [store.UnionFindTable], "f");
            var g = store.AddTable(MaxFunction(1), name: "g");
            return (store, f, g);
        }

        /// <summary>
        /// Saves the root and commits the save, opening a level.
        /// </summary>
        static StoreSnapshot Save(Store store)
        {
            var snapshot = store.SaveRoot();
            store.CommitSave(snapshot);
            return snapshot;
        }

        /// <summary>
        /// The rows of every table and the counters of <paramref name="db"/>, as text.
        /// </summary>
        static string Describe(Database db)
        {
            var parts = new List<string>();
            for (var i = 0; i < db.TableCount; i++)
                parts.Add($"table {i}: {DatabaseTestUtil.Dump(db, new TableId(i))}");

            for (var i = 0; i < db.Counters.Count; i++)
                parts.Add($"counter {i}: {db.ReadCounter(new CounterId(i))}");

            return string.Join("\n", parts);
        }

        /// <summary>
        /// A level that writes, unions, rebuilds, adds a table and a counter and mints ids is taken back whole: the
        /// root equals a second clone taken at the save, and gives out the ids, epochs and table id of the level again.
        /// </summary>
        [Fact]
        public void ARestoreEqualsASecondCloneTakenAtTheSave()
        {
            var (store, f, g) = NewStore();
            var root = store.Root;
            var db = root.Database;
            var a = root.NewId();
            var b = root.NewId();
            var c = root.NewId();
            var d = root.NewId();
            Insert(root, f, a, b, 0);
            Insert(root, g, c, 5, 0);
            root.Union(d, c);
            root.Rebuild();

            var snapshot = Save(store);
            var expected = db.Clone();
            var clock = store.ReadClock();

            // f(a) = y meets f(a) = b, whose merge unions b and y.
            var x = root.NewId();
            var y = root.NewId();
            Insert(root, f, x, y, 0);
            Insert(root, f, a, y, 0);
            Insert(root, g, c, 9, 0);
            root.Union(a, x);
            root.Rebuild();
            var h = store.AddTable(MaxFunction(1), name: "h");
            Insert(root, h, a, 1, 0);
            store.AddCounter();
            Assert.NotEqual(Describe(expected), Describe(db));

            store.RestoreRoot(snapshot);

            Assert.Equal(Describe(expected), Describe(db));
            Assert.Equal(expected.TableCount, db.TableCount);
            Assert.Equal(expected.TableCount, db.Catalog.Count);
            Assert.Equal(expected.Dependencies.StratumCount, db.Dependencies.StratumCount);
            Assert.Equal(expected.TotalSizeEstimate, db.TotalSizeEstimate);
            Assert.Equal(2, store.Counters.Count);
            Assert.Equal(new[] { f, g }, store.Schema.FunctionTables.ToArray());
            Assert.Equal(3, store.Schema.TableCount);
            Assert.Null(store.Schema[h]);
            Assert.Throws<KeyNotFoundException>(() => db.GetTable(h));
            Assert.True(root.IsClean);
            Assert.Equal(b, Row(root, f, a)![1]);
            Assert.Equal(5u, Row(root, g, c)![1]);
            Assert.True(root.AreEqual(c, d));
            Assert.Equal(clock, store.ReadClock());

            // The level's ids, epochs and table id are given out again, and the root goes on from the save.
            Assert.Equal(x, root.NewId());
            Assert.Equal(y, root.NewId());
            Assert.Equal(h, store.AddTable(MaxFunction(1), name: "h"));
            Insert(root, h, a, 2, 0);
            Insert(root, f, x, a, 0);
            root.Union(b, x);
            root.Rebuild();
            Assert.Equal(2u, Row(root, h, a)![1]);
            Assert.Equal(a, Row(root, f, b)![1]);
            Assert.True(root.AreEqual(b, x));
            Assert.False(root.AreEqual(a, b));
            root.CheckInvariants();
        }

        /// <summary>
        /// Every holder of the union-find names the restored table 0: the store, the catalog, the root's union-find
        /// table, its find and the find it gives children. The unions of the level go, and the next union goes into
        /// the restored table.
        /// </summary>
        [Fact]
        public void EveryHolderNamesTheRestoredUnionFind()
        {
            var (store, _, _) = NewStore();
            var root = store.Root;
            var db = root.Database;
            var ids = Enumerable.Range(0, 6).Select(_ => root.NewId()).ToArray();
            root.Union(ids[1], ids[0]);
            root.Rebuild();
            var snapshot = Save(store);
            var displaced = root.DisplacedCount;

            var live = store.RootUnionFind;
            root.Union(ids[3], ids[2]);
            root.Union(ids[5], ids[4]);
            root.Rebuild();
            Assert.Equal(displaced + 2, root.DisplacedCount);

            store.RestoreRoot(snapshot);

            var restored = (DisplacedTable)db.GetTable(store.UnionFindTable);
            Assert.NotSame(live, restored);
            Assert.Same(restored, store.RootUnionFind);
            Assert.Same(restored, db.Catalog[store.UnionFindTable]);
            Assert.Same(restored, root.UnionFindTable);
            Assert.Same(restored.UnionFind, root.UnionFind.Root);
            Assert.Same(root.UnionFind, root.FinderForChildren);
            Assert.Equal(displaced, root.DisplacedCount);
            Assert.Equal((long)displaced, root.UnionFindStatistics.OwnUnions);
            Assert.True(root.IsClean);
            Assert.True(root.AreEqual(ids[0], ids[1]));
            Assert.False(root.AreEqual(ids[2], ids[3]));
            Assert.Equal(ids[5], root.Find(ids[5]));

            Assert.True(root.Union(ids[3], ids[2]));
            root.Rebuild();
            Assert.True(root.AreEqual(ids[2], ids[3]));
            Assert.Equal(displaced + 1, restored.UnionFind.Count);
            root.CheckInvariants();
        }

        /// <summary>
        /// A root frozen after a restore gives a child the restored state: the rows, unions and tables of the save,
        /// not the level's; the child writes over it, and the root keeps it.
        /// </summary>
        [Fact]
        public void AChildMadeAfterAFreezeReadsTheRestoredState()
        {
            var (store, f, g) = NewStore();
            var root = store.Root;
            var a = root.NewId();
            var b = root.NewId();
            var c = root.NewId();
            Insert(root, f, a, b, 0);
            Insert(root, g, a, 5, 0);
            var snapshot = Save(store);

            Insert(root, f, c, a, 0);
            Insert(root, g, a, 9, 0);
            root.Union(b, c);
            root.Rebuild();
            var h = store.AddTable(MaxFunction(1), name: "h");
            Insert(root, h, a, 1, 0);

            store.RestoreRoot(snapshot);
            root.Freeze();
            var child = root.CreateChild();

            Assert.Equal(b, Row(child, f, a)![1]);
            Assert.Null(Row(child, f, c));
            Assert.Equal(5u, Row(child, g, a)![1]);
            Assert.False(child.AreEqual(b, c));
            Assert.Null(store.Schema[h]);
            Assert.Equal(new[] { store.UnionFindTable, f, g }, store.Schema.Ids);

            Insert(child, g, a, 7, 0);
            child.Union(b, c);
            child.Rebuild();
            Assert.Equal(7u, Row(child, g, a)![1]);
            Assert.True(child.AreEqual(b, c));
            Assert.Equal(5u, Row(root, g, a)![1]);
            Assert.False(root.AreEqual(b, c));
            child.CheckInvariants();
            root.CheckInvariants();
        }

        /// <summary>
        /// The schema's entries are built again over the restored tables, with the saved privacy and stratum, and the
        /// root views cached before the restore are dropped.
        /// </summary>
        [Fact]
        public void TheSchemasEntriesAreOverTheRestoredTables()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(StoreTests.Function(store), [], [store.UnionFindTable], "f");
            var g = store.AddTable(StoreTests.Function(store, 2), [f], [store.UnionFindTable], "g", contextPrivate: true);
            var root = store.Root;
            var db = root.Database;
            var a = root.NewId();
            var b = root.NewId();
            Insert(root, f, a, b, 0);
            var cached = store.Schema.RootView(f);
            var snapshot = Save(store);
            var live = db.GetTableInfo(f);

            Insert(root, f, b, a, 0);
            store.RestoreRoot(snapshot);

            foreach (var id in new[] { f, g })
            {
                var entry = store.Schema[id]!;
                Assert.Equal(id, entry.Id);
                Assert.Same(db.GetTableInfo(id), entry.RootInfo);
                Assert.Same(db.GetTable(id), entry.Root);
            }

            Assert.NotSame(live, store.Schema[f]!.RootInfo);
            Assert.False(store.Schema[f]!.IsContextPrivate);
            Assert.Equal(0, store.Schema[f]!.Stratum);
            Assert.True(store.Schema[g]!.IsContextPrivate);
            Assert.Equal(1, store.Schema[g]!.Stratum);
            Assert.Equal("g", store.Schema.GetName(g));

            var view = store.Schema.RootView(f);
            Assert.NotSame(cached, view);
            Assert.Same(db.GetTableInfo(f), view.Layers[0]!.Info);
            Assert.Equal(b, Row(root, f, a)![1]);
            Assert.Null(Row(root, f, b));
            root.CheckInvariants();
        }

        /// <summary>
        /// The change stamp stays across a level that changed no row, and moves once, to a value never seen before,
        /// across one that did; the restore count rises at every restore.
        /// </summary>
        [Fact]
        public void TheStampMovesOnceAndTheCountRises()
        {
            var (store, _, g) = NewStore();
            var root = store.Root;
            var a = root.NewId();
            Insert(root, g, a, 1, 0);
            var version = root.Version;
            Assert.Equal(0L, store.RestoreCount);

            var empty = Save(store);
            Assert.Equal(version, root.Version);
            store.RestoreRoot(empty);
            Assert.Equal(version, root.Version);
            Assert.Equal(1L, store.RestoreCount);

            var snapshot = Save(store);
            Insert(root, g, a, 2, 0);
            Insert(root, g, a, 3, 0);
            var inside = root.Version;
            Assert.True(inside >= version + 2);
            store.RestoreRoot(snapshot);
            Assert.Equal(inside + 1, root.Version);
            Assert.Equal(2L, store.RestoreCount);
            Assert.Equal(1u, Row(root, g, a)![1]);
            root.CheckInvariants();
        }

        /// <summary>
        /// A frozen root is never saved, and the refusal opens no level.
        /// </summary>
        [Fact]
        public void ASaveRefusesAFrozenRoot()
        {
            var (store, _, _) = NewStore();
            store.Root.Freeze();
            Assert.Throws<InvalidOperationException>(() => store.SaveRoot());
            Assert.Equal(0, store.OpenLevels);
            store.Root.CheckInvariants();
        }

        /// <summary>
        /// Writes staged and not merged are refused, whether the table is notified or staged into without a
        /// notification, and so is a table notified with nothing staged, which the copy would carry notified: a
        /// notification by the check of the notified tables, a write staged without one by the check of each table.
        /// Once they are merged, the save goes through.
        /// </summary>
        [Fact]
        public void ASaveRefusesStagedWrites()
        {
            var (store, f, _) = NewStore();
            var root = store.Root;
            var db = root.Database;
            var a = root.NewId();
            var b = root.NewId();
            const string Notified = "Writes are staged and not merged; merge them before saving the root.";

            DatabaseTestUtil.Stage(db, f, DatabaseTestUtil.R(a, b, store.ReadClock()));
            Assert.Equal(Notified, Assert.Throws<InvalidOperationException>(() => store.SaveRoot()).Message);
            db.MergeAll();

            db.Catalog.Notifications.Notify(f);
            Assert.False(db.GetTable(f).HasPendingWrites);
            Assert.Equal(Notified, Assert.Throws<InvalidOperationException>(() => store.SaveRoot()).Message);
            db.MergeAll();

            var buffer = db.GetTable(f).NewBuffer();
            buffer.StageInsert(DatabaseTestUtil.R(b, a, store.ReadClock()));
            buffer.Flush();
            Assert.True(db.Catalog.Notifications.IsEmpty);
            Assert.Equal($"Table {f} has staged writes that are not merged; merge them before saving the root.", Assert.Throws<InvalidOperationException>(() => store.SaveRoot()).Message);
            db.MergeTable(f);
            Assert.Equal(0, store.OpenLevels);

            var snapshot = Save(store);
            Assert.Equal(1, store.OpenLevels);
            store.RestoreRoot(snapshot);
            Assert.Equal(b, Row(root, f, a)![1]);
            Assert.Equal(a, Row(root, f, b)![1]);
            root.CheckInvariants();
        }

        /// <summary>
        /// A root with unions not rebuilt is refused; once it is rebuilt, the save goes through.
        /// </summary>
        [Fact]
        public void ASaveRefusesAnUncleanRoot()
        {
            var (store, _, _) = NewStore();
            var root = store.Root;
            var a = root.NewId();
            var b = root.NewId();
            root.Union(a, b);
            Assert.False(root.IsClean);
            Assert.Contains("rebuild", Assert.Throws<InvalidOperationException>(() => store.SaveRoot()).Message);
            Assert.Equal(0, store.OpenLevels);

            root.Rebuild();
            var snapshot = Save(store);
            store.RestoreRoot(snapshot);
            Assert.True(root.AreEqual(a, b));
            root.CheckInvariants();
        }

        /// <summary>
        /// A snapshot never committed opened no level and is refused; a committed one cannot be committed again, and
        /// once restored it is refused, with nothing changed.
        /// </summary>
        [Fact]
        public void ARestoreRefusesAnUncommittedOrConsumedSnapshot()
        {
            var (store, _, g) = NewStore();
            var root = store.Root;
            var a = root.NewId();
            var uncommitted = store.SaveRoot();
            Assert.Equal(0, uncommitted.Level);
            Assert.Equal(0, store.OpenLevels);
            Assert.Throws<InvalidOperationException>(() => store.RestoreRoot(uncommitted));
            Assert.Throws<InvalidOperationException>(() => store.ThrowIfNotRestorable(uncommitted));
            Assert.Throws<ArgumentNullException>(() => store.RestoreRoot(null!));

            var snapshot = Save(store);
            Assert.Equal(1, snapshot.Level);
            Assert.Throws<InvalidOperationException>(() => store.CommitSave(snapshot));
            Insert(root, g, a, 1, 0);
            store.RestoreRoot(snapshot);
            Assert.True(snapshot.Consumed);
            Assert.Equal(0, store.OpenLevels);
            Assert.Null(Row(root, g, a));

            Insert(root, g, a, 2, 0);
            Assert.Throws<InvalidOperationException>(() => store.RestoreRoot(snapshot));
            Assert.Throws<InvalidOperationException>(() => store.CommitSave(snapshot));
            Assert.Equal(2u, Row(root, g, a)![1]);
            Assert.Equal(1L, store.RestoreCount);
            root.CheckInvariants();
        }

        /// <summary>
        /// Only the innermost open level is restored: an outer one is refused, with nothing changed, until the levels
        /// opened after it are restored.
        /// </summary>
        [Fact]
        public void ARestoreRefusesALevelThatIsNotTheInnermost()
        {
            var (store, _, g) = NewStore();
            var root = store.Root;
            var a = root.NewId();
            Insert(root, g, a, 1, 0);
            var outer = Save(store);
            Insert(root, g, a, 2, 0);
            var inner = Save(store);
            Insert(root, g, a, 3, 0);
            Assert.Equal((1, 2, 2), (outer.Level, inner.Level, store.OpenLevels));

            Assert.Throws<InvalidOperationException>(() => store.RestoreRoot(outer));
            Assert.Throws<InvalidOperationException>(() => store.ThrowIfNotRestorable(outer));
            Assert.False(outer.Consumed);
            Assert.Equal(3u, Row(root, g, a)![1]);

            store.RestoreRoot(inner);
            Assert.Equal(2u, Row(root, g, a)![1]);
            Assert.Equal(1, store.OpenLevels);
            store.ThrowIfNotRestorable(outer);
            store.RestoreRoot(outer);
            Assert.Equal(1u, Row(root, g, a)![1]);
            Assert.Equal(0, store.OpenLevels);
            root.CheckInvariants();
        }

        /// <summary>
        /// A save committed after another level opened or closed since it is refused and opens no level: committed, a
        /// save older than the level around it would open an inner level whose restore takes back what was written
        /// before the outer level opened. A restore in between is caught even when as many levels are open again.
        /// </summary>
        [Fact]
        public void ACommitAfterAnotherLevelOpenedOrClosedIsRefused()
        {
            var (store, _, g) = NewStore();
            var root = store.Root;
            var a = root.NewId();
            Insert(root, g, a, 1, 0);
            var early = store.SaveRoot();
            Insert(root, g, a, 2, 0);
            var outer = Save(store);
            Insert(root, g, a, 3, 0);
            Assert.Throws<InvalidOperationException>(() => store.CommitSave(early));
            Assert.Equal(0, early.Level);
            Assert.Equal(1, store.OpenLevels);
            Assert.Equal(3u, Row(root, g, a)![1]);

            var inner = store.SaveRoot();
            store.RestoreRoot(outer);
            var again = Save(store);
            Assert.Equal(1, store.OpenLevels);
            Assert.Throws<InvalidOperationException>(() => store.CommitSave(inner));
            Assert.Equal(0, inner.Level);
            Assert.Equal(1, store.OpenLevels);

            Insert(root, g, a, 4, 0);
            store.RestoreRoot(again);
            Assert.Equal(2u, Row(root, g, a)![1]);
            Assert.Equal(0, store.OpenLevels);
            root.CheckInvariants();
        }

        /// <summary>
        /// Another store's snapshot is refused, by the commit and by the restore; and a root frozen after its save is
        /// never restored, so its level stays open.
        /// </summary>
        [Fact]
        public void ARestoreRefusesAnotherStoresSnapshotAndAFrozenRoot()
        {
            var (store, _, g) = NewStore();
            var other = new Store(ParallelHeuristics.Serial);
            var foreign = other.SaveRoot();
            Assert.Throws<ArgumentException>(() => store.CommitSave(foreign));
            other.CommitSave(foreign);
            Assert.Throws<ArgumentException>(() => store.RestoreRoot(foreign));
            Assert.Throws<ArgumentException>(() => store.ThrowIfNotRestorable(foreign));
            Assert.False(foreign.Consumed);
            other.RestoreRoot(foreign);
            other.Root.CheckInvariants();

            var root = store.Root;
            var a = root.NewId();
            var snapshot = Save(store);
            Insert(root, g, a, 1, 0);
            root.Freeze();
            Assert.Throws<InvalidOperationException>(() => store.RestoreRoot(snapshot));
            Assert.Throws<InvalidOperationException>(() => store.ThrowIfNotRestorable(snapshot));
            Assert.False(snapshot.Consumed);
            Assert.Equal(1, store.OpenLevels);
            Assert.Equal(1u, Row(root, g, a)![1]);
            root.CheckInvariants();
        }

    }

}
