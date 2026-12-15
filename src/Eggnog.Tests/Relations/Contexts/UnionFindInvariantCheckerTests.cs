using System;
using System.Linq;
using System.Reflection;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Tests for the union-find and holders parts of the context invariant checker: a clean context passes, and each
    /// deliberate corruption of a context's union-find structures, or of what holds the root's union-find and schema
    /// entries, made behind the engine's back through reflection or internal members, is reported with the invariant it
    /// breaks.
    /// </summary>
    public class UnionFindInvariantCheckerTests
    {

        /// <summary>
        /// Reads the private instance field <paramref name="name"/> of <paramref name="owner"/>.
        /// </summary>
        static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!;

        /// <summary>
        /// Writes the private instance field <paramref name="name"/> of <paramref name="owner"/>.
        /// </summary>
        static void SetField(object owner, string name, object? value) => owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(owner, value);

        /// <summary>
        /// Asserts that the checker throws for <paramref name="context"/> with a message naming <paramref name="tag"/>.
        /// </summary>
        static void AssertViolation(Context context, string tag)
        {
            var error = Assert.Throws<InvalidOperationException>(() => context.CheckInvariants());
            Assert.Contains(tag, error.Message);
        }

        /// <summary>
        /// A frozen root with ids 0..9 and the unions 1 → 0 and 7 → 0; a child, rebuilt clean, that merged {2, 3} and
        /// {4, 5, 6}.
        /// </summary>
        static (Store Store, Context Root, Context Child, uint[] Ids) Setup()
        {
            var store = new Store();
            var root = store.Root;
            var ids = Enumerable.Range(0, 10).Select(_ => root.NewId()).ToArray();
            root.Union(ids[1], ids[0]);
            root.Union(ids[7], ids[0]);
            root.Freeze();
            var child = root.CreateChild();
            child.Union(ids[3], ids[2]);
            child.Union(ids[5], ids[4]);
            child.Union(ids[6], ids[5]);
            child.Rebuild();
            root.CheckInvariants();
            child.CheckInvariants();
            return (store, root, child, ids);
        }

        /// <summary>
        /// A clean chain of three contexts passes: the frozen root, the child frozen in turn, and a writable
        /// grandchild.
        /// </summary>
        [Fact]
        public void ACleanChainPasses()
        {
            var (_, root, child, ids) = Setup();
            child.Freeze();
            child.CheckInvariants();
            var grandchild = child.CreateChild();
            grandchild.Union(ids[2], ids[4]);
            grandchild.Rebuild();
            grandchild.CheckInvariants();
            child.CheckInvariants();
            root.CheckInvariants();
        }

        /// <summary>
        /// The checker refuses a context that is not clean.
        /// </summary>
        [Fact]
        public void TheCheckerNeedsACleanContext()
        {
            var (_, _, child, ids) = Setup();
            child.Union(ids[8], ids[9]);
            Assert.Contains("clean", Assert.Throws<InvalidOperationException>(() => child.CheckInvariants()).Message);
        }

        /// <summary>
        /// A class whose canonical is not its least member is reported.
        /// </summary>
        [Fact]
        public void ACanonicalThatIsNotTheMinimumIsReported()
        {
            var (_, _, child, ids) = Setup();
            var overlay = child.Overlay!;
            Assert.True(overlay.TryGetClass(ids[4], out var slot));
            Field<uint[]>(overlay, "canonicals")[slot] = ids[6];
            AssertViolation(child, "overlay classes:");
        }

        /// <summary>
        /// A class member that is not canonical in the parent is reported.
        /// </summary>
        [Fact]
        public void AMemberNotCanonicalInTheParentIsReported()
        {
            // Replace member 3 of the class {2, 3} by 1, which the parent displaced into 0.
            var (_, _, child, ids) = Setup();
            var overlay = child.Overlay!;
            Assert.True(overlay.TryGetClass(ids[3], out var slot));
            var members = Field<uint[]?[]>(overlay, "members")[slot]!;
            var index = Array.IndexOf(members, ids[3]);
            members[index] = ids[1];
            var classOf = Field<RawHashTable<IdEntry>>(overlay, "classOf");
            var match = new IdEntryMatch(ids[3]);
            Assert.True(classOf.Remove(FxHasher.Hash(ids[3]), ref match, out _));
            classOf.InsertUnique(FxHasher.Hash(ids[1]), new IdEntry(ids[1], (uint)slot), default(IdEntryHasher));
            AssertViolation(child, "overlay members:");
        }

        /// <summary>
        /// Journal timestamps out of order are reported.
        /// </summary>
        [Fact]
        public void JournalTimestampsOutOfOrderAreReported()
        {
            var (_, _, child, _) = Setup();
            var journal = child.Journal!;
            Assert.True(journal.Count >= 2);
            var timestamps = Field<uint[]>(journal, "timestamps");
            timestamps[0] = timestamps[journal.Count - 1] + 10;
            AssertViolation(child, "journal:");
        }

        /// <summary>
        /// A journal that misses a displaced id is reported.
        /// </summary>
        [Fact]
        public void AMissingJournalRowIsReported()
        {
            // Drop the last journal row behind the context's back, keeping it clean (its rebuild and container pass
            // marks moved back with the count): the journal then misses a displaced id.
            var (_, _, child, _) = Setup();
            var journal = child.Journal!;
            var count = journal.Count;
            var last = journal.GetId(count - 1);
            var match = new IdEntryMatch(last);
            Assert.True(Field<RawHashTable<IdEntry>>(journal, "rowOf").Remove(FxHasher.Hash(last), ref match, out _));
            SetField(journal, "count", count - 1);
            SetField(child, "journalMark", count - 1);
            child.ContainerLayers!.ContainerMark = count - 1;
            Assert.True(child.IsClean);
            AssertViolation(child, "journal:");
        }

        /// <summary>
        /// An id local to a context that an ancestor's overlay holds is reported.
        /// </summary>
        [Fact]
        public void ALocalIdInAnAncestorIsReported()
        {
            // The frozen child's overlay is made to hold an id local to the grandchild, its frozen flag lifted for the
            // union and set again.
            var (_, _, child, ids) = Setup();
            child.Freeze();
            var grandchild = child.CreateChild();
            var local = grandchild.NewId();
            var overlay = child.Overlay!;
            SetField(overlay, "frozen", false);
            Assert.True(overlay.Union(ids[8], local, out _, out _));
            SetField(overlay, "frozen", true);
            Assert.True(grandchild.IsClean);
            AssertViolation(grandchild, "local ids:");
        }

        /// <summary>
        /// Root union-find rows with timestamps out of order are reported.
        /// </summary>
        [Fact]
        public void ARootRowOutOfOrderIsReported()
        {
            var (store, root, _, _) = Setup();
            var timestamps = Field<uint[]>(store.RootUnionFind.UnionFind, "timestamps");
            timestamps[0] = timestamps[1] + 10;
            AssertViolation(root, "root union-find:");
        }

        /// <summary>
        /// A frozen child whose flattened map is missing is reported.
        /// </summary>
        [Fact]
        public void AFlattenedMapThatDisagreesWithTheChainIsReported()
        {
            var (_, _, child, _) = Setup();
            child.Freeze();
            child.CheckInvariants();
            SetField(child, "flattened", null);
            AssertViolation(child, "frozen prefix:");
        }

        /// <summary>
        /// A store whose union-find is not the root database's table 0 is reported. The stale table is a clone with the
        /// same unions, so the root stays clean and only the holders are wrong.
        /// </summary>
        [Fact]
        public void AStaleRootUnionFindIsReported()
        {
            var store = new Store();
            var root = store.Root;
            var ids = Enumerable.Range(0, 4).Select(_ => root.NewId()).ToArray();
            root.Union(ids[1], ids[0]);
            root.Union(ids[3], ids[2]);
            root.Rebuild();
            root.CheckInvariants();
            var stale = (DisplacedTable)store.RootUnionFind.Clone();
            typeof(Store).GetProperty(nameof(Store.RootUnionFind))!.SetValue(store, stale);
            Assert.True(root.IsClean);
            AssertViolation(root, "holders:");
        }

        /// <summary>
        /// A schema entry over another table entry than the root database's is reported.
        /// </summary>
        [Fact]
        public void ASchemaEntryOverAnotherTableEntryIsReported()
        {
            var store = new Store();
            var f = store.AddTable(StoreTests.Function(store), [], [store.UnionFindTable], "f");
            var root = store.Root;
            root.CheckInvariants();
            var other = root.Database.Clone().GetTableInfo(f);
            Field<LayeredTableSchema?[]>(store.Schema, "byId")[f.Index] = new LayeredTableSchema(f, other, false, 0);
            AssertViolation(root, "holders:");
        }

    }

}
