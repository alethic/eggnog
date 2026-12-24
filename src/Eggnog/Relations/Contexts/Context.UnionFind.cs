using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Eggnog.Relations
{

    internal sealed partial class Context
    {

        /// <summary>
        /// Gets the context's union-find table: the root's <see cref="DisplacedTable"/>, or a child's
        /// <see cref="OverlayDisplacedTable"/>, at the store's union-find id of the context's database.
        /// </summary>
        public Table UnionFindTable => overlayTable is { } table ? table : store.RootUnionFind;

        /// <summary>
        /// Gets the context's find: the root's union-find, or the parent's find followed by the child's overlay. Never
        /// writes; exact, since a child's parent is frozen.
        /// </summary>
        public LayeredUnionFind UnionFind => finder;

        /// <summary>
        /// Gets the number of ids displaced in the context's union-find table: the root's union rows, or the rows of a
        /// child's journal. Only grows, except at the root across <see cref="Store.RestoreRoot"/>, which puts back the
        /// save's union-find.
        /// </summary>
        public int DisplacedCount => journal is { } j ? j.Count : store.RootUnionFind.UnionFind.Count;

        /// <summary>
        /// Gets the number of ids that are not canonical in the context's view: the root's displaced count, or, in a
        /// child, the ids displaced in its parent's view when it was created plus its journal, which holds exactly the
        /// others; exact, since the parent is frozen. O(1).
        /// </summary>
        internal long DisplacedInViewCount => displacedInParentView + DisplacedCount;

        /// <summary>
        /// Gets the ids displaced in the context's union-find table, in row order: the root's union children, or a
        /// child's journal. Valid until the next union, or at the root until the next restore
        /// (<see cref="Store.RestoreRoot"/>), which replaces the union-find the span reads.
        /// </summary>
        public ReadOnlySpan<uint> DisplacedIds => journal is { } j ? j.Ids : store.RootUnionFind.UnionFind.Children;

        /// <summary>
        /// Gets the find this context gives the children it creates: its own chain until it freezes, then the chain
        /// flattened into one map above the root's find. Only a frozen context has children, so the children of a child
        /// all get the flattened chain.
        /// </summary>
        internal LayeredUnionFind FinderForChildren => Volatile.Read(ref finderForChildren);

        /// <summary>
        /// Gets the child's overlay; <c>null</c> at the root.
        /// </summary>
        internal UnionFindOverlay? Overlay => overlay;

        /// <summary>
        /// Gets the child's displaced journal; <c>null</c> at the root.
        /// </summary>
        internal DisplacedJournal? Journal => journal;

        /// <summary>
        /// Gets what the context's union-find did. At the root, <see cref="UnionFindStatistics.OwnUnions"/> is its
        /// displaced count.
        /// </summary>
        public UnionFindStatistics UnionFindStatistics => overlayTable is { } table
            ? new UnionFindStatistics(table.OwnUnions)
            : new UnionFindStatistics(store.RootUnionFind.UnionFind.Count);

        /// <summary>
        /// Gets the canonical id of <paramref name="id"/> in this context: the minimum of its class.
        /// </summary>
        /// <remarks>
        /// Requires the context to be clean (<see cref="IsClean"/>); a context that is not frozen is entered (its thread
        /// domain), so a find from a second thread while the domain is busy is refused rather than racing a merge. Cost:
        /// the root's find plus one probe per non-empty overlay level, with one hop at a frozen root.
        /// </remarks>
        /// <param name="id">Any id.</param>
        /// <returns>The canonical id.</returns>
        /// <exception cref="ObjectDisposedException">The context is disposed.</exception>
        /// <exception cref="InvalidOperationException">The context is faulted or not clean, or its domain is held by
        /// another thread.</exception>
        public uint Find(uint id)
        {
            if (frozen)
            {
                ThrowIfDisposed();
                return finder.Find(id);
            }

            using var scope = Domain.Enter();
            ThrowIfNotReadable();
            return finder.Find(id);
        }

        /// <summary>
        /// Gets whether <paramref name="a"/> and <paramref name="b"/> name one class in this context. Requires the
        /// context to be clean, as <see cref="Find"/> does.
        /// </summary>
        /// <param name="a">An id.</param>
        /// <param name="b">Another id.</param>
        /// <returns><c>true</c> if they are equal here.</returns>
        /// <exception cref="ObjectDisposedException">The context is disposed.</exception>
        /// <exception cref="InvalidOperationException">The context is faulted or not clean, or its domain is held by
        /// another thread.</exception>
        public bool AreEqual(uint a, uint b)
        {
            if (frozen)
            {
                ThrowIfDisposed();
                return finder.Find(a) == finder.Find(b);
            }

            using var scope = Domain.Enter();
            ThrowIfNotReadable();
            return finder.Find(a) == finder.Find(b);
        }

        /// <summary>
        /// Mints a fresh id: a class with nothing known about it. A child mints from its id blocks, so the id is local
        /// to it (<see cref="IsLocalId"/>); the root mints directly from the store's id counter. Thread-safe.
        /// </summary>
        /// <returns>The id.</returns>
        /// <exception cref="ObjectDisposedException">The context is disposed.</exception>
        /// <exception cref="InvalidOperationException">The context is frozen or faulted.</exception>
        /// <exception cref="OverflowException">The store has run out of ids: the next one would exceed
        /// <see cref="Relations.UnionFind.MaxId"/>.</exception>
        public uint NewId()
        {
            ThrowIfNotWritable();
            if (idBlocks is { } blocks)
                return blocks.Next();

            return Store.CheckId(store.Counters.Increment(store.IdCounter));
        }

        /// <summary>
        /// Gets whether <paramref name="id"/> was minted in this context: it lies in one of the context's id blocks.
        /// Exact for every id the context minted, since every term mint in a child goes through its blocks, and so does
        /// the id of every container of classes it interns in its container layers; a container of values is interned
        /// on the shared counter and is never local. Lock-free, O(log blocks).
        /// </summary>
        /// <param name="id">The id.</param>
        /// <returns><c>true</c> if the id is local to this context.</returns>
        /// <exception cref="ObjectDisposedException">The context is disposed.</exception>
        /// <exception cref="InvalidOperationException">The context is the root, which has no local ids.</exception>
        public bool IsLocalId(uint id)
        {
            ThrowIfDisposed();
            if (idBlocks is not { } blocks)
                throw new InvalidOperationException("The root context has no local ids: every id it mints is visible to all contexts.");

            return blocks.Contains(id);
        }

        /// <summary>
        /// Merges the classes of <paramref name="a"/> and <paramref name="b"/> in this context: one
        /// <see cref="Write{TResult}"/> that stages <c>[a, b, epoch]</c> into the union-find table. Rows that mention
        /// the loser are brought up to date by the next <see cref="Rebuild"/>, which the context needs before it is
        /// read again.
        /// </summary>
        /// <param name="a">An id.</param>
        /// <param name="b">Another id.</param>
        /// <returns><c>true</c> if the classes were distinct: the displaced count grew.</returns>
        /// <exception cref="ObjectDisposedException">The context is disposed.</exception>
        /// <exception cref="InvalidOperationException">The context is frozen or faulted; its domain is held by another
        /// thread; or the call comes from inside a write batch's action or another callback of the same domain
        /// (<see cref="ThreadAffinityGuard.InCallback"/>).</exception>
        public bool Union(uint a, uint b)
        {
            var before = Write((Context: this, A: a, B: b), static (state, args) =>
            {
                var count = args.Context.DisplacedCount;
                Span<uint> row = stackalloc uint[3];
                row[0] = args.A;
                row[1] = args.B;
                row[2] = state.Timestamp;
                state.StageInsert(args.Context.store.UnionFindTable, row);
                return count;
            });

            return DisplacedCount > before;
        }

        /// <summary>
        /// Gets whether <paramref name="id"/>, a displaced id of this child, was displaced by the child itself rather
        /// than inherited from its parent: it is canonical in the parent. The parent is frozen, so the answer never
        /// changes, and it holds for every id of a well-formed journal, the losers of the child's own unions. The
        /// invariant checker asks it of the journal's local ids (<see cref="CheckInvariants"/>), where an ancestor's
        /// corrupted find could make it false.
        /// </summary>
        /// <param name="id">The id.</param>
        /// <returns><c>true</c> at a child when the id is canonical in the parent; <c>false</c> at the root.</returns>
        internal bool IsOwnDisplacement(uint id) => parentFinder is { } p && p.Find(id) == id;

        /// <summary>
        /// Throws <see cref="InvalidOperationException"/> when the calling thread runs a caller's code as a callback of
        /// <paramref name="domain"/> (a write batch's action, a child's rule search's calls into user code;
        /// <see cref="ThreadAffinityGuard.InCallback"/>): the operation named by <paramref name="operation"/> would
        /// change a context the running operation depends on. Nothing has been staged or changed when it throws, and no
        /// context is faulted.
        /// </summary>
        /// <param name="domain">The domain the calling thread holds.</param>
        /// <param name="operation">The refused operation's name.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ThrowIfInCallback(ThreadAffinityGuard domain, string operation)
        {
            if (domain.InCallback)
                ThrowInCallback(operation);
        }

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ThrowInCallback(string operation)
        {
            throw new InvalidOperationException($"{operation} cannot change a context from inside a write batch's action or another callback of the same thread domain; reads are allowed there.");
        }

    }

}
