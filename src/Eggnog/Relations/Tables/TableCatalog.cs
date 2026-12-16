using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Eggnog.Relations
{

    /// <summary>
    /// The tables an <see cref="ExecutionState"/> can stage writes into, by <see cref="TableId"/>: the part of egglog's
    /// <c>DbView</c> (<c>table_info</c> plus <c>notification_list</c>, core-relations/src/free_join/mod.rs) that the
    /// table layer needs. <see cref="Database"/> builds on it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every staged write notifies <see cref="Notifications"/>, as egglog's <c>MutationBuffers::stage_insert</c> does
    /// (core-relations/src/action/mod.rs:401-409), so a merge loop can find the tables that have pending writes.
    /// </para>
    /// <para>
    /// Staging resolves tables through <see cref="GetForStaging"/>: the catalog's own table, or else what the
    /// <see cref="Resolver"/> supplies. A child context's catalog has a resolver that supplies the context's union-find
    /// and lazily creates the context's layer of a table on its first write, which it then publishes here
    /// (<see cref="Publish"/>); a root or bare catalog has none.
    /// </para>
    /// <para>
    /// Reads (<see cref="this[TableId]"/>, <see cref="TryGetTable"/>, <see cref="GetForStaging"/>) are safe from many
    /// threads while nobody adds or replaces a table, and read the table map with a volatile load, so a map
    /// <see cref="Publish"/> replaces whole is seen whole, also by a rule task staging while another task creates a
    /// layer. <see cref="Add"/> and <see cref="Set"/> change the map in place and need exclusive access, as
    /// <see cref="RestoreFrom"/> does.
    /// </para>
    /// </remarks>
    internal sealed class TableCatalog
    {

        /// <summary>
        /// The tables by id. Changed in place by <see cref="Add"/> and <see cref="Set"/> under exclusive access, and
        /// replaced whole by <see cref="Publish"/> and <see cref="RestoreFrom"/>; read with a volatile load.
        /// </summary>
        DenseIdMap<TableId, Table> tables = new();

        /// <summary>
        /// Initializes an empty catalog: a root's or a bare database's.
        /// </summary>
        public TableCatalog()
            : this(lazyNotifications: false)
        {

        }

        /// <summary>
        /// Initializes an empty catalog whose notification flags are allocated on the first staged write when
        /// <paramref name="lazyNotifications"/> is set: a child context's.
        /// </summary>
        /// <param name="lazyNotifications">Whether the notification list allocates its flags on first use.</param>
        public TableCatalog(bool lazyNotifications)
        {
            Notifications = new NotificationList<TableId>(lazyNotifications);
        }

        /// <summary>
        /// Gets the tables notified of staged writes since the database last reset the list.
        /// </summary>
        public NotificationList<TableId> Notifications { get; }

        /// <summary>
        /// Gets the function that supplies a table the catalog does not hold when a write is staged into it, or
        /// <c>null</c> (a root or bare catalog). Set by a child context's database.
        /// </summary>
        public Func<TableId, Table>? Resolver { get; init; }

        /// <summary>
        /// Gets the number of table slots: one more than the largest table id.
        /// </summary>
        public int Count => Volatile.Read(ref tables).IdCount;

        /// <summary>
        /// Gets the table with id <paramref name="id"/>.
        /// </summary>
        /// <param name="id">The table id.</param>
        /// <exception cref="KeyNotFoundException">No such table.</exception>
        public Table this[TableId id] => Volatile.Read(ref tables)[id];

        /// <summary>
        /// Adds a table and returns its id, the next unused one. Requires exclusive access.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <returns>Its id.</returns>
        public TableId Add(Table table)
        {
            ArgumentNullException.ThrowIfNull(table);
            return tables.Push(table);
        }

        /// <summary>
        /// Puts <paramref name="table"/> at <paramref name="id"/>, replacing any table there. Requires exclusive access.
        /// </summary>
        /// <param name="id">The table id.</param>
        /// <param name="table">The table.</param>
        public void Set(TableId id, Table table)
        {
            ArgumentNullException.ThrowIfNull(table);
            tables.Insert(id, table);
        }

        /// <summary>
        /// Adds <paramref name="table"/> at <paramref name="id"/> copy-on-write: clones the map, inserts, and publishes
        /// the clone with a volatile write, so readers on other threads see the old map or the new one, never a torn
        /// one. The caller serializes publications (a child context's layer lock). O(tables).
        /// </summary>
        /// <param name="id">The table id.</param>
        /// <param name="table">The table.</param>
        internal void Publish(TableId id, Table table)
        {
            ArgumentNullException.ThrowIfNull(table);
            var next = Volatile.Read(ref tables).Clone();
            next.Insert(id, table);
            Volatile.Write(ref tables, next);
        }

        /// <summary>
        /// Puts the catalog back to <paramref name="copy"/>, the catalog of a clone of its database taken earlier
        /// (<see cref="Database.Clone"/>), in place: drains <see cref="Notifications"/>, publishes the copy's table map
        /// with a volatile write, as <see cref="Publish"/> publishes, then notifies the tables the copy's list holds.
        /// The drain goes first because it allocates, before it clears anything, so a restore that runs out of memory
        /// there has changed nothing; with a copy that has nothing notified, as a database's restore takes, nothing
        /// after it allocates. The catalog and its list stay, since <see cref="DatabaseView"/> finds a database's view
        /// by its catalog. Requires exclusive access, as a clone does. The copy must not be used afterwards: the
        /// catalog takes its map, and its list is drained. O(tables notified).
        /// </summary>
        /// <param name="copy">The copy's catalog: a root's or bare catalog, as this one is.</param>
        internal void RestoreFrom(TableCatalog copy)
        {
            ArgumentNullException.ThrowIfNull(copy);
            Debug.Assert(Resolver is null && copy.Resolver is null, "only a root's or bare catalog is restored");

            var notified = copy.Notifications.Reset();
            Notifications.Reset();
            Volatile.Write(ref tables, copy.tables);
            foreach (var table in notified)
                Notifications.Notify(table);
        }

        /// <summary>
        /// Gets the table with id <paramref name="id"/>, if there is one.
        /// </summary>
        /// <param name="id">The table id.</param>
        /// <param name="table">The table.</param>
        /// <returns><c>true</c> if present.</returns>
        public bool TryGetTable(TableId id, [MaybeNullWhen(false)] out Table table) => Volatile.Read(ref tables).TryGetValue(id, out table);

        /// <summary>
        /// Gets the table writes to <paramref name="id"/> are staged into: the catalog's own table, or else the one the
        /// <see cref="Resolver"/> supplies. One volatile load and one lookup when the catalog holds the table, which is
        /// what a root pays per (state, table) buffer creation.
        /// </summary>
        /// <param name="id">The table id.</param>
        /// <returns>The table.</returns>
        /// <exception cref="KeyNotFoundException">No such table and no resolver.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Table GetForStaging(TableId id)
        {
            if (Volatile.Read(ref tables).TryGetValue(id, out var table))
                return table;

            return Resolve(id);
        }

        /// <summary>
        /// The slow path of <see cref="GetForStaging"/>: asks the resolver, or throws.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        Table Resolve(TableId id)
        {
            if (Resolver is { } resolver)
                return resolver(id);

            throw new KeyNotFoundException($"No entry for {id}.");
        }

    }

}
