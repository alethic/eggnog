using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Eggnog.Relations
{

    /// <summary>
    /// An e-graph store with colored contexts: the root <see cref="Context"/> (egglog's database, unchanged), the
    /// store-wide schema, the union-find table, and the two counters every context shares, ids and the clock.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Construction lays the store out as egglog's bridge lays out its database (egglog-bridge/src/lib.rs:143-152):
    /// the union-find is table 0, the id counter is counter 0 and the clock is counter 1, incremented to 1 so the first
    /// epoch is 1. The bridge on a store uses these and adds no counters or union-find of its own. A bare
    /// <see cref="Database"/> without a store behaves exactly as egglog's.
    /// </para>
    /// <para>
    /// Definitions. Tables are added through <see cref="AddTable"/> at any time, children or not: under
    /// <see cref="DefinitionLock"/>, inside the root's thread domain while the root is not frozen, and published to the
    /// schema copy-on-write so running children never see a torn array. The root database's own
    /// <see cref="Database.AddTable"/> is refused, so every table of the store is known to its schema, which children
    /// read and the root's rebuild walks. Counters are refused once any child has been created, because adding one may
    /// reallocate the counter storage that child threads increment.
    /// </para>
    /// <para>
    /// Time. <see cref="ReadClock"/> returns the current epoch and <see cref="AdvanceClock"/> moves it on; a context
    /// reads it at the start of each run, pass or write batch and advances it at the end. Ids: the root mints directly
    /// from <see cref="IdCounter"/>, children from blocks reserved on it, so ids are unique store-wide.
    /// </para>
    /// <para>
    /// Levels. <see cref="SaveRoot"/> copies a writable root, as egglog's push clones its e-graph (src/lib.rs:704-709),
    /// and <see cref="CommitSave"/> opens a level with the copy. <see cref="RestoreRoot"/> closes the innermost level
    /// and puts the copy back, as egglog's pop does (src/lib.rs:715-728), but in place: the root database, its catalog,
    /// counters, container values and base values stay the objects their holders hold, and the holders of the
    /// union-find table and of the schema's entries are pointed at the copy's tables. Both run under
    /// <see cref="DefinitionLock"/> inside the root's thread domain, which keeps out, on other threads, definitions of
    /// tables and counters and every write, run and rebuild of the root. The caller keeps out the rest for the whole
    /// call: external functions added or freed, container and base value types registered, containers interned from
    /// another thread, ids minted (<see cref="Context.NewId"/> takes no lock), reads that take no domain, and buffers
    /// (<see cref="Database.NewBuffer"/>) and execution states of the root's database held open across the call, which
    /// after a restore stage into the replaced tables. Both enter the domain re-entrantly, so they cannot tell a call
    /// from inside an operation of the root's domain (a rule search or action, a merge, a raw escape's action, a
    /// visitor) from the caller's own hold: the caller refuses such a call (<see cref="ThreadAffinityGuard.Depth"/>
    /// above zero) before it enters the domain. A frozen root refuses both for good: its children read the rows and
    /// ids it holds.
    /// </para>
    /// <para>
    /// Limits. Neither counter is ever reclaimed, except that <see cref="RestoreRoot"/> puts both back to a save's
    /// values at a writable root. Every path that mints an id (<see cref="Context.NewId"/>, a child's
    /// <see cref="IdBlockAllocator"/>, a rule's mint at the root through <see cref="Database.IncrementCounter"/>, and a
    /// container's id) applies one bound, <see cref="UnionFind.MaxId"/>, through <see cref="CheckId"/> or the same
    /// test, and throws <see cref="OverflowException"/> past it; the clock applies <see cref="CheckEpoch"/>, which throws
    /// <see cref="OverflowException"/> at <see cref="Value.StaleRep"/>. Running out is checked before the operation that
    /// needs the id or the epoch changes anything it cannot discard, so it does not fault a child
    /// (<see cref="Context.Fault"/>). <see cref="IdsReserved"/> and <see cref="EpochsUsed"/> report how far each counter
    /// has gone, against <see cref="IdLimit"/> and <see cref="EpochLimit"/>.
    /// </para>
    /// </remarks>
    internal sealed class Store
    {

        /// <summary>
        /// The name of the union-find table.
        /// </summary>
        internal const string UnionFindName = "$uf";

        readonly object definitionLock = new();
        volatile bool hasHadChildren;

        /// <summary>
        /// The number of restores run (<see cref="RestoreCount"/>). Outside every save, so no restore puts it back.
        /// </summary>
        long restores;

        /// <summary>
        /// The number of levels open: saves committed (<see cref="CommitSave"/>) and not yet restored. Written under
        /// <see cref="definitionLock"/>.
        /// </summary>
        int openLevels;

        /// <summary>
        /// Initializes a store with an empty root: the union-find as table 0, the id and clock counters as counters 0
        /// and 1, the clock at 1.
        /// </summary>
        /// <param name="parallelism">The root database's parallelism; <see cref="ParallelHeuristics.Default"/> if
        /// <c>null</c>.</param>
        public Store(ParallelHeuristics? parallelism = null)
        {
            var database = new Database(parallelism);
            UnionFindTable = database.AddTableCore(new DisplacedTable(), name: UnionFindName);
            RootUnionFind = (DisplacedTable)database.GetTable(UnionFindTable);
            IdCounter = database.AddCounter();
            ClockCounter = database.AddCounter();
            Counters = database.Counters;
            Counters.Increment(ClockCounter);

            // The root's container environments exist before any child reads them.
            _ = database.Containers;
            Schema = new LayeredSchema(this);
            Root = new Context(this, database);
        }

        /// <summary>
        /// Gets the root context, which holds what is true unconditionally.
        /// </summary>
        public Context Root { get; }

        /// <summary>
        /// Gets the store-wide schema that every context reads.
        /// </summary>
        public LayeredSchema Schema { get; }

        /// <summary>
        /// Gets the union-find table's id, 0 (egglog-bridge/src/lib.rs:143-148).
        /// </summary>
        public TableId UnionFindTable { get; }

        /// <summary>
        /// Gets the root's union-find table: the root database's table 0, which <see cref="RestoreRoot"/> points at the
        /// copy's.
        /// </summary>
        public DisplacedTable RootUnionFind { get; private set; }

        /// <summary>
        /// Gets the id counter, counter 0 (egglog-bridge/src/lib.rs:149).
        /// </summary>
        public CounterId IdCounter { get; }

        /// <summary>
        /// Gets the clock, counter 1, which starts at 1 (egglog-bridge/src/lib.rs:150-152).
        /// </summary>
        public CounterId ClockCounter { get; }

        /// <summary>
        /// Gets the number of ids the store can hand out: ids 0 to <see cref="UnionFind.MaxId"/>.
        /// </summary>
        public static long IdLimit => (long)UnionFind.MaxId + 1;

        /// <summary>
        /// Gets the number of epochs the clock can hand out: 1 to <c>uint.MaxValue - 1</c>, since
        /// <see cref="Value.StaleRep"/> is never an epoch (<see cref="ReadClock"/>).
        /// </summary>
        public const long EpochLimit = Value.StaleRep - 1L;

        /// <summary>
        /// Gets the ids handed out or reserved so far: the root's own mints, every block a child reserved, and
        /// container ids. At most <see cref="IdLimit"/>: a reservation refused past the limit still moves the counter,
        /// and is not counted. A snapshot; one volatile read.
        /// </summary>
        public long IdsReserved => Math.Min(Counters.Read(IdCounter), IdLimit);

        /// <summary>
        /// Gets the epochs used so far: the clock's value less its starting value, 1. At most
        /// <see cref="EpochLimit"/>. A snapshot; one volatile read.
        /// </summary>
        public long EpochsUsed => Math.Min(Counters.Read(ClockCounter) - 1, EpochLimit);

        /// <summary>
        /// Gets whether the store has no id left to hand out: the id counter has passed <see cref="UnionFind.MaxId"/>.
        /// </summary>
        public bool IdsExhausted => Counters.Read(IdCounter) > UnionFind.MaxId;

        /// <summary>
        /// Gets whether the store's clock has run out: its value has reached <see cref="Value.StaleRep"/>, so every
        /// clock read throws (<see cref="CheckEpoch"/>).
        /// </summary>
        public bool ClockExhausted => Counters.Read(ClockCounter) >= Value.StaleRep;

        /// <summary>
        /// Gets the counters every context shares.
        /// </summary>
        internal CounterSet Counters { get; }

        /// <summary>
        /// Gets the lock definitions are added under.
        /// </summary>
        internal object DefinitionLock => definitionLock;

        /// <summary>
        /// Gets whether any child context has ever been created. Once set, counters can no longer be added.
        /// </summary>
        internal bool HasHadChildren => hasHadChildren;

        /// <summary>
        /// Gets the number of restores the store has run (<see cref="RestoreRoot"/>). It only grows: no restore puts it
        /// back. So a reader that recorded it sees every restore since, also one that left each table at a version the
        /// reader saw before, as a restored table repeats the versions it had at the save. Thread-safe, one interlocked
        /// read.
        /// </summary>
        internal long RestoreCount => Interlocked.Read(ref restores);

        /// <summary>
        /// Gets the number of levels open: saves committed (<see cref="CommitSave"/>) and not yet restored. A snapshot,
        /// one volatile read.
        /// </summary>
        internal int OpenLevels => Volatile.Read(ref openLevels);

        /// <summary>
        /// Gets the current epoch. Thread-safe, one volatile read.
        /// </summary>
        /// <remarks>
        /// Checked: the last epoch is <c>uint.MaxValue - 1</c>. <see cref="uint.MaxValue"/> is
        /// <see cref="Value.StaleRep"/>, which no run could use: a rule reading the clock (egglog's <c>next_ts</c>)
        /// would be refused by the counter conversion, and a stamp in a row's first cell would mark the row deleted.
        /// </remarks>
        /// <returns>The clock's value.</returns>
        /// <exception cref="OverflowException">The clock has reached <see cref="uint.MaxValue"/>.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint ReadClock() => CheckEpoch(Counters.Read(ClockCounter));

        /// <summary>
        /// Advances the clock by one: egglog-bridge's <c>inc_ts</c>. Thread-safe.
        /// </summary>
        public void AdvanceClock() => Counters.Increment(ClockCounter);

        /// <summary>
        /// Adds a function table to the root and registers it with the schema. Allowed at any time; runs under
        /// <see cref="DefinitionLock"/> and, while the root is not frozen, inside the root's thread domain, so it
        /// cannot run concurrently with root work. Touches no other context.
        /// </summary>
        /// <param name="table">The table; a <see cref="SortedWritesTable"/> not part of any database.</param>
        /// <param name="readDependencies">The tables its merge function reads; already added.</param>
        /// <param name="writeDependencies">The tables its merge function only writes.</param>
        /// <param name="name">The table's name, or <c>null</c>.</param>
        /// <param name="contextPrivate">Whether descendants never read the table: it is then not layered, and the
        /// retraction guard records nothing of it.</param>
        /// <returns>The table's id.</returns>
        /// <exception cref="ArgumentException">The table is not a <see cref="SortedWritesTable"/>, is already part of the
        /// database, or a read dependency is not added.</exception>
        /// <exception cref="InvalidOperationException">The root's thread domain is held by another thread.</exception>
        public TableId AddTable(Table table, ReadOnlySpan<TableId> readDependencies = default, ReadOnlySpan<TableId> writeDependencies = default, string? name = null, bool contextPrivate = false)
        {
            ArgumentNullException.ThrowIfNull(table);
            if (table is not SortedWritesTable)
                throw new ArgumentException("Only sorted-writes tables can be added to a store; the union-find is its own.", nameof(table));

            lock (definitionLock)
            {
                // A root that is not frozen cannot freeze while this thread holds its domain, so the flag read once the
                // domain is held is stable. A freeze can complete on another thread between the first read and the enter
                // (it holds the domain until its frozen flag is written), so the flag is read again inside: a root found
                // frozen there takes the frozen path, without its domain.
                var root = Root;
                var frozenRoot = root.IsFrozen;
                var scope = frozenRoot ? default : root.Domain.Enter();
                try
                {
                    if (frozenRoot == false && root.IsFrozen)
                    {
                        scope.Dispose();
                        scope = default;
                        frozenRoot = true;
                    }

                    var id = root.Database.AddTableCore(table, readDependencies, writeDependencies, name);
                    Schema.Register(id, contextPrivate);

                    // A table added to a frozen root is frozen at once, empty, and its frozen root view is published;
                    // frozen children answer for it through their parents.
                    if (frozenRoot)
                    {
                        var info = root.Database.GetTableInfo(id);
                        info.Table.Freeze();
                        info.FreezeIndexes();
                        Schema.PublishFrozenRootView(id);
                    }

                    return id;
                }
                finally
                {
                    scope.Dispose();
                }
            }
        }

        /// <summary>
        /// Adds a counter to the store, starting at zero.
        /// </summary>
        /// <returns>The counter's id.</returns>
        /// <exception cref="InvalidOperationException">A child context has been created.</exception>
        public CounterId AddCounter()
        {
            lock (definitionLock)
                return Root.Database.AddCounter();
        }

        /// <summary>
        /// Records that a child context has been created, which seals the counters.
        /// </summary>
        internal void NoteChildCreated() => hasHadChildren = true;

        /// <summary>
        /// Saves the root for <see cref="RestoreRoot"/>, as egglog's push clones its e-graph (src/lib.rs:704-709):
        /// copies the root database (<see cref="Database.Clone"/>) and keeps the root's journal mark, semi-naive floor
        /// and latest epoch, the schema's arrays, the container environments and the change stamp with the copy. The
        /// snapshot opens no level until it is committed (<see cref="CommitSave"/>), so a caller that fails between the
        /// two leaves no level open.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The root must be writable and clean (<see cref="Context.IsClean"/>), with no write staged and no table
        /// notified, so the copy holds merged rows only. The root database's container values and base values are made
        /// first if they do not exist, so the copy has both.
        /// </para>
        /// <para>
        /// Runs under <see cref="DefinitionLock"/> inside the root's thread domain, re-entrantly, so a caller that
        /// holds both may call it; re-entrancy admits a call from inside an operation of the root's domain too, which
        /// the caller refuses before it enters the domain. The caller keeps out what they do not (see the remarks on
        /// <see cref="Store"/>); a container type registered on another thread while the copy is taken is in the copy,
        /// or is refused when it lands after the copy took the container values. O(database size).
        /// </para>
        /// </remarks>
        /// <returns>The snapshot, uncommitted.</returns>
        /// <exception cref="InvalidOperationException">The root is frozen or not clean; writes are staged and not
        /// merged, or a table is notified; the root's thread domain is held by another thread; or a container type
        /// registered on another thread landed after the copy took the container values.</exception>
        internal StoreSnapshot SaveRoot()
        {
            lock (definitionLock)
            {
                // A frozen root's domain is not entered. A freeze can complete on another thread before the enter (it
                // holds the domain until its frozen flag is written), so the flag is read again inside, as in AddTable.
                var root = Root;
                ThrowIfRootFrozen(root);
                using var scope = root.Domain.Enter();
                ThrowIfRootFrozen(root);
                Debug.Assert(hasHadChildren == false, "a root that is not frozen has had no child");

                var database = root.Database;
                if (root.IsClean == false)
                    throw new InvalidOperationException("The root has unions that are not rebuilt; rebuild it before saving it.");

                ThrowIfStaged(database);

                // Made before the copy, so the copy has its own and a restore takes them back in place.
                _ = database.Containers;
                _ = database.BaseValues;
                var stamp = database.ChangeStamp;
                var marks = root.SaveRootMarks();
                var (byId, functionTables) = Schema.SaveRoot();
                var copy = database.Clone();

                // The copy read the environments under the container lock, at its own moment. Types are only appended,
                // so equal counts mean the map holds exactly the copy's types, as the restore requires.
                var environments = database.Containers.Environments;
                if (environments.IdCount != copy.Containers.TypeCount)
                    throw new InvalidOperationException("A container type was registered while the root was saved; register types before or after a save.");

                return new StoreSnapshot(this, copy, marks, byId, functionTables, environments, stamp, openLevels, restores);
            }
        }

        /// <summary>
        /// Commits a save: <paramref name="snapshot"/> opens the next level, which only its restore closes. A save's
        /// last step, so a save that fails before it leaves no level open. A snapshot is committed right after its
        /// save: one committed after another level opened or closed since its save is refused, so the levels open in
        /// the order of the saves, each saved after the level around it opened.
        /// </summary>
        /// <param name="snapshot">A snapshot <see cref="SaveRoot"/> returned.</param>
        /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">The snapshot is another store's.</exception>
        /// <exception cref="InvalidOperationException">The snapshot is committed already, or another level opened or
        /// closed since its save.</exception>
        internal void CommitSave(StoreSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (ReferenceEquals(snapshot.Owner, this) == false)
                throw new ArgumentException("The snapshot was saved from another store.", nameof(snapshot));

            lock (definitionLock)
            {
                if (snapshot.Level != 0)
                    throw new InvalidOperationException("The snapshot was committed already.");

                // A commit raises the open levels and a restore lowers them and raises the restores, so both unchanged
                // mean neither ran since the save.
                if (snapshot.OpenLevelsAtSave != openLevels || snapshot.RestoresAtSave != restores)
                    throw new InvalidOperationException("Another level opened or closed since the snapshot's save, which would open its level out of the order of the saves; commit a save right after it.");

                snapshot.Level = ++openLevels;
            }
        }

        /// <summary>
        /// Throws unless <see cref="RestoreRoot"/> would take <paramref name="snapshot"/>: for a caller's check before
        /// it changes anything of its own. The restore checks again under its lock.
        /// </summary>
        /// <param name="snapshot">The snapshot.</param>
        /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">The snapshot is another store's.</exception>
        /// <exception cref="InvalidOperationException">The snapshot is consumed or not committed, or its level is not
        /// the innermost open one; or the root is frozen.</exception>
        internal void ThrowIfNotRestorable(StoreSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (ReferenceEquals(snapshot.Owner, this) == false)
                throw new ArgumentException("The snapshot was saved from another store.", nameof(snapshot));

            if (snapshot.Consumed)
                throw new InvalidOperationException("The snapshot was restored already.");

            if (snapshot.Level == 0)
                throw new InvalidOperationException("The snapshot was never committed, so it opened no level.");

            var open = Volatile.Read(ref openLevels);
            if (snapshot.Level != open)
                throw new InvalidOperationException($"The snapshot opened level {snapshot.Level} of the {open} open; restore the levels opened after it first.");

            ThrowIfRootFrozen(Root);
        }

        /// <summary>
        /// Restores the root to <paramref name="snapshot"/>, the save of the innermost open level, and closes the
        /// level, as egglog's pop puts back the clone its push kept (src/lib.rs:715-728), but in place: the root
        /// database takes the copy's contents (<see cref="Database.RestoreFrom"/>), so it, its catalog, counters,
        /// container values and base values stay the objects their holders hold; <see cref="RootUnionFind"/> and the
        /// root's find are pointed at the copy's union-find table; the root's journal mark, semi-naive floor and latest
        /// epoch go back; the schema's entries are built again over the copy's tables, and its root views are dropped;
        /// the change stamp moves once if it moved since the save (<see cref="Database.NoteRestore"/>); and
        /// <see cref="RestoreCount"/> rises.
        /// </summary>
        /// <remarks>
        /// <para>
        /// What the level did goes: its rows and unions, merged or staged, and the tables, counters, external
        /// functions, container types, containers and base value types it added. The ids, epochs and table ids it took
        /// are given out again, from the counters' values at the save, as egglog's pop gives them out again. The root
        /// need not be clean: what made it unclean goes too. A failure recorded and not taken stays
        /// (<see cref="Database.Failure"/>).
        /// </para>
        /// <para>
        /// Runs under <see cref="DefinitionLock"/> inside the root's thread domain, re-entrantly, as
        /// <see cref="SaveRoot"/> does, so the caller refuses a call from inside an operation of the root's domain
        /// before it enters the domain: such a call, from a rule search say, can pass every check here and replace the
        /// tables under the running operation. Every refusal and allocation comes before the first write, and the
        /// writes only store references, so a restore that passes its checks completes. The snapshot is consumed: the
        /// root takes its copy's storage. O(tables + container types × shards).
        /// </para>
        /// </remarks>
        /// <param name="snapshot">The snapshot of the innermost open level.</param>
        /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">The snapshot is another store's.</exception>
        /// <exception cref="InvalidOperationException">The snapshot is consumed or not committed, or its level is not
        /// the innermost open one; the root is frozen; its thread domain is held by another thread; or its database is
        /// merging or rebuilding.</exception>
        internal void RestoreRoot(StoreSnapshot snapshot)
        {
            ThrowIfNotRestorable(snapshot);
            lock (definitionLock)
            {
                // Checked again inside the domain, as SaveRoot reads the frozen flag again there.
                var root = Root;
                using var scope = root.Domain.Enter();
                ThrowIfNotRestorable(snapshot);
                Debug.Assert(hasHadChildren == false, "a root that is not frozen has had no child");

                // Allocated before the first write: the root's find over the copy's union-find, and the schema's
                // entries over the copy's tables.
                var copy = snapshot.Copy;
                var unionFind = (DisplacedTable)copy.GetTable(UnionFindTable);
                var finder = new LayeredUnionFind(unionFind.UnionFind);
                var (byId, rootViews) = LayeredSchema.RebuildRoot(snapshot.SchemaById, copy);

                // The database makes its refusals and its one allocation, the drain of its catalog's notifications,
                // before its first write; from there on every write stores references, so nothing can fail.
                var database = root.Database;
                database.RestoreFrom(copy, snapshot.Environments);
                RootUnionFind = unionFind;
                root.RestoreRoot(finder, snapshot.Marks);
                Schema.InstallRoot(byId, snapshot.SchemaFunctionTables, rootViews);
                database.NoteRestore(snapshot.Stamp);
                Interlocked.Increment(ref restores);
                openLevels--;
                snapshot.Consumed = true;
            }
        }

        /// <summary>
        /// Throws when <paramref name="root"/> is frozen: its children read the rows and ids it holds, so it is never
        /// saved or restored. The bridge refuses with it before its own save does anything
        /// (<see cref="EGraph.SaveRoot"/>).
        /// </summary>
        /// <param name="root">The store's root.</param>
        /// <exception cref="InvalidOperationException">The root is frozen.</exception>
        internal static void ThrowIfRootFrozen(Context root)
        {
            if (root.IsFrozen)
                throw new InvalidOperationException("The root is frozen; its children read its rows and ids, so it cannot be saved or restored.");
        }

        /// <summary>
        /// Throws when <paramref name="database"/> has writes staged and not merged: a table notified, or a table with
        /// writes staged without a notification. The same test <see cref="Database.Freeze"/> makes.
        /// </summary>
        static void ThrowIfStaged(Database database)
        {
            var catalog = database.Catalog;
            if (catalog.Notifications.IsEmpty == false)
                throw new InvalidOperationException("Writes are staged and not merged; merge them before saving the root.");

            for (var i = 0; i < catalog.Count; i++)
            {
                var id = new TableId(i);
                if (catalog.TryGetTable(id, out var table) && table.HasPendingWrites)
                    throw new InvalidOperationException($"Table {id} has staged writes that are not merged; merge them before saving the root.");
            }
        }

        /// <summary>
        /// Converts a clock value to an epoch, refusing <see cref="Value.StaleRep"/> and beyond: the one bound every
        /// clock read of the store applies, here and in <see cref="Database"/>'s timestamp defaults.
        /// </summary>
        /// <param name="value">The clock's value.</param>
        /// <returns>The epoch.</returns>
        /// <exception cref="OverflowException"><paramref name="value"/> is at least <see cref="uint.MaxValue"/>.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static uint CheckEpoch(long value)
        {
            if ((ulong)value >= Value.StaleRep)
                ThrowClockExhausted(value);

            return (uint)value;
        }

        /// <summary>
        /// Converts a value of the store's id counter to an id, refusing anything past <see cref="UnionFind.MaxId"/>, the
        /// largest id a union-find can hold: the one bound every id mint of the store applies.
        /// </summary>
        /// <param name="value">The value the counter handed out.</param>
        /// <returns>The id.</returns>
        /// <exception cref="OverflowException"><paramref name="value"/> exceeds <see cref="UnionFind.MaxId"/>.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static uint CheckId(long value)
        {
            if ((ulong)value > UnionFind.MaxId)
                ThrowIdsExhausted(value);

            return (uint)value;
        }

        /// <summary>
        /// Throws the <see cref="OverflowException"/> of a store that has run out of ids.
        /// </summary>
        /// <param name="value">The first id past the limit that a mint asked for.</param>
        /// <exception cref="OverflowException">Always.</exception>
        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ThrowIdsExhausted(long value)
        {
            throw new OverflowException($"The store has run out of ids: {value} exceeds the largest id a union-find can hold, {UnionFind.MaxId}.");
        }

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ThrowClockExhausted(long value)
        {
            throw new OverflowException($"The store's clock has run out: {value} is not an epoch below the stale-row marker {Value.StaleRep}.");
        }

    }

}
