using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Eggnog.Relations
{

    internal sealed partial class Context
    {

        /// <summary>
        /// Creates a child of this frozen context: a context that starts as a copy of this one and stores only what is
        /// asserted in it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A context that is not frozen has no children: it is refused before it is entered, rebuilt or settled, and
        /// stays as it was. A frozen context is not entered, and the child gets a domain of its own, so children of a
        /// frozen context may run on different threads. The child is added to this context's children under their
        /// lock, and stays there until it is disposed. The first child seals the store's counters.
        /// </para>
        /// </remarks>
        /// <param name="options">The child's options; <see cref="ContextOptions.Default"/> if <c>null</c>.</param>
        /// <returns>The child.</returns>
        /// <exception cref="ObjectDisposedException">The context is disposed.</exception>
        /// <exception cref="InvalidOperationException">The context is faulted or not frozen; or the call comes from
        /// inside another operation of the same thread domain.</exception>
        public Context CreateChild(ContextOptions? options = null)
        {
            ThrowIfDisposed();
            ThrowIfFaulted();
            if (Domain.Depth > 0)
                ThrowReentrant(nameof(CreateChild));

            if (frozen == false)
                ThrowNotFrozenForChild();

            return AddChild(options ?? ContextOptions.Default);
        }

        /// <summary>
        /// Disposes the child: it leaves its parent's children, and its structures are released. A second call does
        /// nothing; every later call to another member throws <see cref="ObjectDisposedException"/>. The ids it minted
        /// leak, which is harmless; its journal needs no reader tracking.
        /// </summary>
        /// <remarks>
        /// A faulted context may be disposed.
        /// </remarks>
        /// <exception cref="InvalidOperationException">The context is the root; it has live children; the call comes
        /// from inside another operation of the same thread domain; or the domain is held by another thread.</exception>
        public void Dispose()
        {
            if (disposed)
                return;

            if (IsRoot)
                throw new InvalidOperationException("The root context cannot be disposed.");

            var current = Domain;
            if (current.Depth > 0)
                ThrowReentrant(nameof(Dispose));

            using (current.Enter())
            {
                lock (children)
                {
                    if (disposed)
                        return;

                    if (children.Count > 0)
                        throw new InvalidOperationException($"The context has {children.Count} live children; dispose them first.");

                    disposed = true;
                }

                lock (parent!.children)
                    parent.children.Remove(this);

                tables!.Release();
                containerLayers!.Release();
                overlay!.Release();
                journal!.Release();
                Volatile.Write(ref host, null);
            }
        }

        /// <summary>
        /// Brings the context up to date: the one rebuild loop of every level. While a pass changes something, it runs
        /// passes, each in an epoch of its own.
        /// </summary>
        /// <remarks>
        /// <para>
        /// At the root a pass is egglog's (<see cref="Relations.Database.RebuildPass"/> over every function table of
        /// the store, which also merges writes staged at the root), and the loop runs only when the union-find grew
        /// since the last rebuild or writes are pending, with the numbering of egglog-bridge's <c>rebuild</c>: read the
        /// clock, run the pass, advance the clock, until a pass changes nothing.
        /// </para>
        /// <para>
        /// In a child every pass runs the container step (<see cref="RebuildContainerLayers"/>): the container pass
        /// claims and rebuilds, in the child's container layers, the containers of classes its displacements since the
        /// last pass concern; the unions their merges staged are merged into the union-find, and nothing else is merged
        /// before the tables' pass; and the own rows naming a dirty container are re-stamped. Then it rewrites the own
        /// rows that name an id displaced since the last pass, hides and copies the ancestor rows that name the child's
        /// own new losers or a container its pass changed in place, and merges
        /// (<see cref="ContextTables.RebuildPass"/>): containers first, as egglog's rebuild loop runs them
        /// (egglog-bridge/src/lib.rs:666-681).
        /// </para>
        /// <para>
        /// The loop ends by sealing the child's hidden sets and dropping the cached views its passes made stale
        /// (<see cref="EndPasses"/>). An exception escaping a child's pass faults it; a clock that has run out, which a
        /// pass finds before its work (<see cref="BeginEpoch"/>), does not. When the clock runs out before a later
        /// pass, the loop's end runs first, so what the passes before it did is sealed and visible, and the next
        /// rebuild that has an epoch goes on from there: the context is clean if those passes left nothing to do, and
        /// otherwise stays unclean. DEBUG builds check the context's invariants at the end, and after a clock that ran
        /// out if the context is clean (<see cref="CheckInvariants"/>).
        /// </para>
        /// </remarks>
        /// <returns>Whether any pass changed anything; <c>false</c> for a frozen or clean context.</returns>
        /// <exception cref="ObjectDisposedException">The context is disposed.</exception>
        /// <exception cref="InvalidOperationException">The context is faulted; its domain is held by another thread; or
        /// it has work to do and the call comes from inside a write batch's action or a visitor of the same domain,
        /// where a rebuild with nothing to do is allowed.</exception>
        /// <exception cref="OverflowException">The store's clock has run out (<see cref="Store.ReadClock"/>); the
        /// context is not faulted.</exception>
        public bool Rebuild()
        {
            if (frozen)
                return false;

            ThrowIfDisposed();
            var current = Domain;
            using var scope = current.Enter();
            ThrowIfFaulted();
            lastRebuildPasses = 0;
            if (parent is null ? journalMark == DisplacedCount && database.Catalog.Notifications.IsEmpty : IsClean)
                return false;

            // A pass inside a running batch or visitor would run an epoch inside its epoch or change what it reads.
            ThrowIfInCallback(current, nameof(Rebuild));

            var first = true;
            var changed = false;
            while (true)
            {
                // Each pass reads the clock before its work and outside the fault: a clock that has run out throws
                // here, before the pass changes anything, so it leaves the context unfaulted. Each pass takes the
                // journal from where the last one stopped (ContextTables.RebuildPass), so the passes that already ran
                // are ended as the loop ends them, and a later rebuild goes on from there.
                uint epoch;
                try
                {
                    epoch = BeginEpoch();
                }
                catch (OverflowException) when (first == false)
                {
                    EndPasses();
#if DEBUG
                    if (IsClean)
                        CheckInvariants();
#endif
                    throw;
                }

                bool pass;
                try
                {
                    pass = false;
                    if (parent is null)
                    {
                        pass |= database.RebuildPass(store.UnionFindTable, store.Schema.FunctionTables, epoch);
                    }
                    else
                    {
                        var restamp = RebuildContainerLayers(epoch, ref pass, out var dirty);
                        pass |= tables!.RebuildPass(epoch, restamp, dirty);
                    }
                }
                catch when (IsRoot == false)
                {
                    Fault();
                    throw;
                }
                finally
                {
                    EndEpoch();
                }

                changed |= pass;
                first = false;
                lastRebuildPasses++;
                if (pass == false)
                    break;
            }

            journalMark = DisplacedCount;
            EndPasses();

#if DEBUG
            CheckInvariants();
#endif
            return changed;
        }

        /// <summary>
        /// Ends the passes of a <see cref="Rebuild"/> in a child: seals the hidden sets the passes grew and drops the
        /// cached views the passes made stale. Nothing at the root. Domain thread only.
        /// </summary>
        void EndPasses()
        {
            if (tables is not { } t)
                return;

            t.SealHidden();
            t.InvalidateViews(false);
        }

        /// <summary>
        /// The container step of each pass of a child's rebuild, before its tables' pass: the container pass over its
        /// container layers (<see cref="ContainerLayers.RebuildPass"/>), then, when the pass changed something, the
        /// merge of the unions it staged into the union-find, so that the tables' pass that follows rewrites the rows
        /// naming the containers merged away, as egglog's rebuild loop merges the container rebuild's unions before the
        /// tables rebuild (egglog-bridge/src/lib.rs:666-668). The rows that name a dirty container are re-stamped after
        /// the tables' pass has merged, as egglog's <c>refresh_rows_for_values</c> runs after its tables rebuild
        /// (egglog-bridge/src/lib.rs:669-677): the dirty ids are returned for it
        /// (<see cref="ContextTables.RebuildPass"/>).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The dirty ids are the containers the pass rebuilt in place, closed over the child's view. Rows of an
        /// ancestor that name one are re-stamped by the tables' pass, which hides and copies them
        /// (<see cref="HideReason.Refreshed"/>). Cost: the container pass's; nothing more when no container concerns
        /// the pass.
        /// </para>
        /// <para>
        /// Only the union-find merges here (<see cref="Relations.Database.MergeTable"/>), as at the root, where nothing
        /// else is pending when the containers rebuild.
        /// </para>
        /// </remarks>
        /// <param name="epoch">The pass's epoch.</param>
        /// <param name="pass">Set when the step changed something.</param>
        /// <param name="dirty">Set to the dirty ids the container pass found, whose own rows the tables' pass
        /// re-stamps; valid until the next container pass.</param>
        /// <returns>The non-local dirty ids the container pass found, whose ancestor rows the tables' pass re-stamps;
        /// valid until the next container pass.</returns>
        ReadOnlySpan<uint> RebuildContainerLayers(uint epoch, ref bool pass, out ReadOnlySpan<uint> dirty)
        {
            var summary = containerLayers!.RebuildPass(epoch);
            if (summary.Changed)
            {
                database.MergeTable(store.UnionFindTable, epoch);
                pass = true;
            }

            // Both spans are the summary's storage, valid until the next container pass: the tables' pass reads them
            // first.
            dirty = summary.Dirty;
            return summary.Restamp;
        }

        /// <summary>
        /// Gets the number of passes the context's last <see cref="Rebuild"/> ran: 0 when it found nothing to do (or
        /// the context is frozen), otherwise every pass, the last one, which changed nothing, included. The bridge
        /// reports it as <c>IterationReport.RebuildPasses</c>. Domain thread only.
        /// </summary>
        internal int LastRebuildPasses => lastRebuildPasses;

        /// <summary>
        /// Makes the context read-only and shareable across threads. Its parent is frozen already, since only a frozen
        /// context has children.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Rebuilds the context (the root also settles, <see cref="Settle"/>), then freezes its database
        /// (<see cref="Relations.Database.Freeze"/>): every table freezes (the root's union-find compresses every path,
        /// a child's overlay stops changing, each sorted-writes table compacts and builds its rebuild index), the
        /// indexes of <paramref name="warmup"/> are built, the index catalogs refresh serially from now on, and staging
        /// into any table throws. Then it builds every view: a child folds every hidden set into its views' frozen
        /// parts (<see cref="ContextTables.Freeze"/>) and freezes its container layers
        /// (<see cref="ContainerLayers.Freeze"/>), read without locks from then on, and the root freezes its root views
        /// (<see cref="LayeredSchema.FreezeRoot"/>). It flattens a child's chain of union-find levels into one map for
        /// the children created from now on, and publishes the frozen flag last, which orders every structure a child
        /// reads before the child's own reads. A second call does nothing.
        /// </para>
        /// <para>
        /// An exception escaping a child's rebuild or freeze proper faults it, except a clock that has run out before a
        /// rebuild pass changed anything (<see cref="Rebuild"/>). A failure recorded and not taken, before
        /// the call or by its own rebuild or settle, refuses the freeze without faulting: the context stays consistent
        /// and unfrozen, and its caller may take the failure and freeze again.
        /// </para>
        /// </remarks>
        /// <param name="warmup">The cached indexes to build before the context is shared, or <c>null</c>.</param>
        /// <exception cref="ObjectDisposedException">The context is disposed.</exception>
        /// <exception cref="InvalidOperationException">The context is faulted; a failure was recorded and not taken,
        /// before the call or by its rebuild or settle; writes are staged in it and were never notified for merging;
        /// the call comes from inside another operation of the same thread domain; or the domain is held by another
        /// thread.</exception>
        /// <exception cref="OverflowException">The store's clock has run out; the context is not faulted.</exception>
        public void Freeze(FreezeWarmup? warmup = null)
        {
            if (frozen)
                return;

            ThrowIfDisposed();
            var current = Domain;
            if (current.Depth > 0)
                ThrowReentrant(nameof(Freeze));

            using (current.Enter())
            {
                if (frozen)
                    return;

                ThrowIfDisposed();
                ThrowIfFaulted();
                Debug.Assert(parent is null || parent.IsFrozen, "a child of a context that is not frozen exists");

                // A failure a write or a merge reported and nobody took would be shared with every descendant, which
                // could never take it.
                ThrowIfFailureNotTaken();

                // The rebuild faults a child itself, except where the clock has run out before a pass changed
                // anything; only the root settles, and the root is never faulted.
                Rebuild();
                if (parent is null)
                {
                    Settle();
                    AssertRootSettled();
                }

                // The same for a failure the rebuild or the settle just recorded (a merge conflict found by a copy, a
                // fold or a rewrite): the bridge orders it so too (rebuild, check the failure, freeze). A recorded
                // failure is not an exception: the context stays consistent and unfrozen, and is not faulted.
                ThrowIfFailureNotTaken();

                try
                {
                    database.Freeze(warmup);
                    if (tables is { } t)
                    {
                        t.Freeze();
                        containerLayers!.Freeze();
                        flattened = FlattenedUnionFind.Build(finder);
                        Volatile.Write(ref finderForChildren, LayeredUnionFind.Flattened(store.RootUnionFind.UnionFind, flattened));
                    }
                    else
                    {
                        store.Schema.FreezeRoot();
                    }
                }
                catch when (IsRoot == false)
                {
                    Fault();
                    throw;
                }

                frozen = true;
            }
        }

        /// <summary>
        /// Settles the root before it is shared: rewrites, at an epoch of its own, the rows written since each table
        /// last rebuilt that name a non-canonical id (a raw write may have left them stale), merges, and rebuilds if
        /// the merge staged unions, so every root row is canonical in the root's view when a child or another thread
        /// reads it. Called by <see cref="Freeze"/> at the root, after its rebuild; nothing elsewhere. Root programs
        /// that never freeze never settle, so their timestamps are egglog's.
        /// </summary>
        /// <remarks>
        /// Rows before a table's rebuild mark were canonical at the mark and are kept canonical by the journal-driven
        /// rebuilds since; rows after it are exactly the rows a raw write could have left stale. A root whose tables hold no
        /// row written since their last rebuild returns at once, without an epoch. Cost: O(tables) plus O(rows written since
        /// the last rebuild) (<see cref="SortedWritesTable.SettleAppends"/>).
        /// </remarks>
        internal void Settle()
        {
            if (parent is not null || frozen)
                return;

            var uf = store.UnionFindTable;
            var any = false;
            foreach (var id in store.Schema.FunctionTables)
            {
                if (store.Schema[id]!.Root.HasRowsSinceRebuild(uf))
                {
                    any = true;
                    break;
                }
            }

            if (any == false)
                return;

            var epoch = BeginEpoch();
            try
            {
                database.RunWithTakenOut(uf, store.Schema.FunctionTables, new SettleTableOperation(uf, store.RootUnionFind, epoch));
                database.MergeAll(epoch);

                // The merge appended the canonical rewrites; the marks move past them, so the next settle does not read
                // them again. A union the merge staged reaches each table's next rebuild as its delta, which still
                // finds every row naming its loser through the rebuild index.
                foreach (var id in store.Schema.FunctionTables)
                    store.Schema[id]!.Root.MarkRebuilt(uf);
            }
            finally
            {
                EndEpoch();
            }

            // The settle's merge may have staged unions (congruence among rewritten rows).
            Rebuild();
        }

        /// <summary>
        /// Creates the child and links it in, under the child list's lock, which a concurrent dispose of this context
        /// also takes.
        /// </summary>
        Context AddChild(ContextOptions options)
        {
            // The first child seals the counters; under the definition lock, so a counter being added completes first.
            if (store.HasHadChildren == false)
                lock (store.DefinitionLock)
                    store.NoteChildCreated();

            lock (children)
            {
                ThrowIfDisposed();
                var child = new Context(this, options);
                children.Add(child);
                return child;
            }
        }

        /// <summary>
        /// Gets the live children, as a snapshot taken under their lock: for the bridge's tree check.
        /// </summary>
        /// <returns>A new array.</returns>
        internal Context[] SnapshotChildren()
        {
            lock (children)
                return children.ToArray();
        }

        /// <summary>
        /// Gets the number of live children. A snapshot.
        /// </summary>
        internal int ChildCount
        {
            get
            {
                lock (children)
                    return children.Count;
            }
        }

        /// <summary>
        /// Throws when the context's database holds a failure that was recorded and not taken: freezing would share it
        /// with every descendant, none of which could take it.
        /// </summary>
        void ThrowIfFailureNotTaken()
        {
            if (database.Failure is { } failure)
                throw new InvalidOperationException($"The context recorded a failure that was not taken ({failure}); take it (Database.TakeFailure) before freezing.");
        }

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ThrowReentrant(string operation)
        {
            throw new InvalidOperationException($"{operation} cannot be called from inside another operation of the same context's thread domain (a write, a rule action or external, a visitor).");
        }

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ThrowNotFrozenForChild()
        {
            throw new InvalidOperationException("The context is not frozen; freeze it before creating a child of it.");
        }

    }

}
