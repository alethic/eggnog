using System;
using System.Linq;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Tests for a context's union-find API: unions, finds and the cleanliness they need, own displacements, the
    /// minimal write, faulting, the union-find part of freezing and the finders it hands to children.
    /// </summary>
    public class ContextUnionFindTests
    {

        /// <summary>
        /// A root union makes the root unclean, so finds throw until a rebuild, which takes one epoch; a clean root's
        /// rebuild does nothing.
        /// </summary>
        [Fact]
        public void RootUnionsNeedARebuildBeforeTheyAreRead()
        {
            var store = new Store();
            var root = store.Root;
            var a = root.NewId();
            var b = root.NewId();
            Assert.True(root.IsClean);
            Assert.Same(store.RootUnionFind, root.UnionFindTable);

            Assert.True(root.Union(b, a));
            Assert.False(root.Union(a, b));
            Assert.False(root.IsClean);
            Assert.Throws<InvalidOperationException>(() => root.Find(b));
            Assert.Equal(1, root.DisplacedCount);
            Assert.Equal(new[] { b }, root.DisplacedIds.ToArray());

            var clock = store.ReadClock();
            Assert.False(root.Rebuild());
            Assert.True(root.IsClean);
            Assert.Equal(a, root.Find(b));
            Assert.True(root.AreEqual(a, b));
            Assert.Equal(clock + 1, store.ReadClock());

            // A clean root rebuilds nothing and leaves the clock alone, so its timestamps stay egglog's.
            Assert.False(root.Rebuild());
            Assert.Equal(clock + 1, store.ReadClock());
            Assert.Equal(new UnionFindStatistics(1, 0, 0), root.UnionFindStatistics);
            Assert.False(root.IsOwnDisplacement(b));
        }

        /// <summary>
        /// A root rebuild rewrites a row naming the loser of a union to name the winner.
        /// </summary>
        [Fact]
        public void ARootRebuildRewritesItsRows()
        {
            var store = new Store();
            var root = store.Root;
            var f = store.AddTable(StoreTests.Function(store), [], [store.UnionFindTable], "f");
            var a = root.NewId();
            var b = root.NewId();
            var r = root.NewId();
            root.Write(s =>
            {
                s.StageInsert(f, [b, r, s.Timestamp]);
                return 0;
            });
            root.Union(a, b);
            Assert.True(root.Rebuild());
            var rows = TableTestUtil.LiveRows(root.Database.GetTable(f));
            Assert.Equal(new[] { a }, rows.Select(row => row[0]).ToArray());
        }

        /// <summary>
        /// A child's union of an id with a parent's non-canonical id merges the parent's class in the child only, and
        /// the child's own loser is its only displacement.
        /// </summary>
        [Fact]
        public void AChildUnionsOverItsParentsCanonicalIds()
        {
            var store = new Store();
            var root = store.Root;
            var ids = Enumerable.Range(0, 6).Select(_ => root.NewId()).ToArray();
            root.Union(ids[1], ids[0]);
            root.Rebuild();
            root.Freeze();

            var child = root.CreateChild();
            Assert.IsType<OverlayDisplacedTable>(child.UnionFindTable);
            Assert.True(child.IsClean);
            Assert.True(child.IsUnionFindCurrent);

            // ids[1] is ids[0] in the parent: the child merges ids[0]'s class with ids[3]; ids[3] loses.
            Assert.True(child.Union(ids[3], ids[1]));
            Assert.False(child.IsClean);
            child.Rebuild();
            Assert.Equal(ids[0], child.Find(ids[3]));
            Assert.Equal(ids[0], child.Find(ids[1]));
            Assert.Equal(new[] { ids[3] }, child.DisplacedIds.ToArray());
            Assert.True(child.IsOwnDisplacement(ids[3]));

            // The parent is unchanged.
            Assert.Equal(ids[3], root.Find(ids[3]));
            Assert.Equal(1, root.DisplacedCount);
            Assert.Equal(new UnionFindStatistics(1, 0, 0), child.UnionFindStatistics);
            child.CheckInvariants();
        }

        /// <summary>
        /// An exception escaping a child's write batch faults the child, which then refuses unions, rebuilds and finds;
        /// an exception at the root leaves it unfaulted.
        /// </summary>
        [Fact]
        public void AnExceptionInAChildsWriteFaultsIt()
        {
            var store = new Store();
            var f = store.AddTable(StoreTests.Function(store), [], [store.UnionFindTable], "f");

            // The root is never faulted: it keeps the database's own guarantee.
            Assert.Throws<ArgumentException>(() => store.Root.Write<int>(s => throw new ArgumentException("boom")));
            Assert.False(store.Root.IsFaulted);

            store.Root.Freeze();
            var child = store.Root.CreateChild();

            // An exception escaping the batch, after something was staged, faults the child: a hide whose copy was
            // never merged cannot be repaired.
            Assert.Throws<ArgumentException>(() => child.Write<int>(s =>
            {
                s.StageInsert(f, [1, 2, 3]);
                throw new ArgumentException("boom");
            }));
            Assert.True(child.IsFaulted);
            Assert.False(child.IsClean);
            Assert.Throws<InvalidOperationException>(() => child.Union(1, 2));
            Assert.Throws<InvalidOperationException>(() => child.Rebuild());
            Assert.Throws<InvalidOperationException>(() => child.Find(1));
            child.Dispose();
        }

        /// <summary>
        /// A union staged in a child with a timestamp below one the child already holds is rejected, and the child is
        /// faulted.
        /// </summary>
        [Fact]
        public void UnionsInAChildRejectOutOfOrderTimestampsAndFaultIt()
        {
            var store = new Store();
            store.Root.Freeze();
            var child = store.Root.CreateChild();
            child.Write(s =>
            {
                s.StageInsert(store.UnionFindTable, [1, 2, s.Timestamp + 5]);
                return 0;
            });
            Assert.Throws<InvalidOperationException>(() => child.Write(s =>
            {
                s.StageInsert(store.UnionFindTable, [3, 4, s.Timestamp]);
                return 0;
            }));
            Assert.True(child.IsFaulted);
        }

        /// <summary>
        /// Freezing makes the union-find read-only, at the root and in a child, and the children of a frozen child find
        /// through a flattened chain.
        /// </summary>
        [Fact]
        public void FreezeFreezesTheUnionFind()
        {
            var store = new Store();
            var root = store.Root;
            var ids = Enumerable.Range(0, 6).Select(_ => root.NewId()).ToArray();
            root.Union(ids[1], ids[0]);
            root.Freeze();
            Assert.True(root.IsFrozen);
            Assert.True(store.RootUnionFind.IsFrozen);
            Assert.Throws<InvalidOperationException>(() => root.Union(ids[2], ids[3]));
            Assert.Throws<InvalidOperationException>(() => root.NewId());
            Assert.Equal(ids[0], root.Find(ids[1]));
            Assert.False(root.Rebuild());

            // A child of the frozen root freezes its own union-find on top of the root's.
            var child = root.CreateChild();
            child.Union(ids[3], ids[1]);
            child.Freeze();
            Assert.True(child.IsFrozen);
            Assert.True(((OverlayDisplacedTable)child.UnionFindTable).IsFrozen);
            Assert.Equal(ids[0], child.Find(ids[3]));
            Assert.Throws<InvalidOperationException>(() => child.Union(ids[4], ids[5]));
            child.CheckInvariants();

            // Its children find through the flattened chain: one probe above the root.
            var grandchild = child.CreateChild();
            Assert.DoesNotContain(grandchild.UnionFind.Levels.ToArray(), level => ReferenceEquals(level, child.Overlay));
            Assert.NotNull(grandchild.UnionFind.Prefix);
            Assert.Equal(ids[0], grandchild.Find(ids[3]));
            grandchild.Union(ids[5], ids[3]);
            grandchild.Rebuild();
            Assert.Equal(ids[0], grandchild.Find(ids[5]));
            grandchild.CheckInvariants();

            // Freezing again does nothing; a frozen context with live children cannot be disposed.
            child.Freeze();
            Assert.Throws<InvalidOperationException>(() => child.Dispose());
            grandchild.Dispose();
            child.Dispose();
        }

        /// <summary>
        /// Freezing a root with staged, unmerged unions throws and leaves the root writable and unfaulted.
        /// </summary>
        [Fact]
        public void FreezingWithUnmergedUnionsThrows()
        {
            var store = new Store();
            var buffer = store.RootUnionFind.NewBuffer();
            buffer.StageInsert([2, 1, 1]);
            buffer.Flush();
            Assert.Throws<InvalidOperationException>(() => store.Root.Freeze());
            Assert.False(store.Root.IsFrozen);
            Assert.False(store.Root.IsFaulted);
        }

        /// <summary>
        /// Inside a write batch's action, writes, rebuilds with work and structural calls are refused; reads and
        /// rebuilds with nothing to do are allowed.
        /// </summary>
        [Fact]
        public void WritesAndRebuildsWithWorkAreRefusedInsideAWriteAction()
        {
            // A nested write, or a rebuild with work, inside a batch's action would run an epoch inside the batch's. It
            // is refused before it changes anything; the batch completes and nothing is faulted.
            var store = new Store();
            var root = store.Root;
            var ids = Enumerable.Range(0, 8).Select(_ => root.NewId()).ToArray();
            root.Freeze();
            var child = root.CreateChild();

            var result = child.Write(state =>
            {
                Assert.Throws<InvalidOperationException>(() => child.Union(ids[1], ids[0]));
                Assert.Throws<InvalidOperationException>(() => child.Write(_ => 0));
                Assert.Contains("inside another operation", Assert.Throws<InvalidOperationException>(() => child.CreateChild()).Message);
                Assert.Contains("inside another operation", Assert.Throws<InvalidOperationException>(() => child.Dispose()).Message);

                // Reads, and rebuilds with nothing to do, are allowed.
                Assert.False(root.Rebuild());
                Assert.False(child.Rebuild());
                Assert.Equal(ids[2], root.Find(ids[2]));
                Assert.Equal(ids[2], child.Find(ids[2]));

                state.StageInsert(store.UnionFindTable, [ids[3], ids[2], state.Timestamp]);
                return 7;
            });

            Assert.Equal(7, result);
            Assert.False(child.IsFaulted);
            Assert.False(child.IsDisposed);
            Assert.Equal(0, root.DisplacedCount);

            // The batch's union leaves the child a rebuild with work, which a batch's action may not run.
            Assert.False(child.IsClean);
            child.Write(state =>
            {
                Assert.Throws<InvalidOperationException>(() => child.Rebuild());
                return 0;
            });
            Assert.False(child.IsFaulted);
            child.Rebuild();
            Assert.Equal(ids[2], child.Find(ids[3]));
            Assert.False(child.AreEqual(ids[0], ids[1]));
            child.CheckInvariants();
        }

        /// <summary>
        /// <see cref="Context.IsLocalId"/>, which only a child answers, throws at the root.
        /// </summary>
        [Fact]
        public void IsLocalIdIsRefusedAtTheRoot()
        {
            var store = new Store();
            Assert.Throws<InvalidOperationException>(() => store.Root.IsLocalId(0));
        }

        /// <summary>
        /// Disposing a child empties its overlay and journal, and its union-find members then throw
        /// <see cref="ObjectDisposedException"/>.
        /// </summary>
        [Fact]
        public void DisposeReleasesTheUnionFind()
        {
            var store = new Store();
            store.Root.Freeze();
            var child = store.Root.CreateChild();
            child.Union(1, 2);
            child.Dispose();
            Assert.True(child.Overlay!.IsEmpty);
            Assert.Equal(0, child.Journal!.Count);
            Assert.Throws<ObjectDisposedException>(() => child.Find(1));
            Assert.Throws<ObjectDisposedException>(() => child.Union(1, 2));
            Assert.Throws<ObjectDisposedException>(() => child.Rebuild());
            Assert.Throws<ObjectDisposedException>(() => child.Freeze());
        }

    }

}
