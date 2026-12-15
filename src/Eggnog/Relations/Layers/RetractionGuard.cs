using System;
using System.Runtime.CompilerServices;

namespace Eggnog.Relations
{

    /// <summary>
    /// Records the retractions a child context makes of a shared table, for the invariant checker: a row the child hid
    /// may then have lost its carrier to the retraction, which the checker allows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No retraction hides a row from a descendant that reads it (decision 1), by the shape of the tree: only a frozen
    /// context has children, and a frozen context is never written, so the guard refuses nothing on that account. A
    /// child's table whose merge is not a lattice merge is refused before anything is staged, by the layer the
    /// retraction is recorded on (<see cref="ContextTables.GetOrCreateLayer"/>).
    /// </para>
    /// <para>
    /// A subsumption is not a retraction and is not recorded: it is a sticky value change of the row's subsumption
    /// cell, merged like an output (<see cref="FunctionTableMerge"/>), so it is allowed wherever a write is. A child's
    /// subsumption shadows the ancestor row as any value change does, and an ancestor's, made before the ancestor
    /// froze, is part of every descendant's view.
    /// </para>
    /// <para>
    /// Each child owns one (<see cref="ContextTables.Guard"/>); the root and a bare database have none. Execution
    /// states and the buffers of <see cref="Database.NewBuffer"/> keep their database's guard
    /// (<see cref="Database.RetractionGuard"/>) and call it when a removal is staged. Rebuilds and refreshes stage
    /// through buffers from <see cref="Table.NewBuffer"/>, which carry none: they are not retractions. Each call is
    /// O(1) when the layer exists.
    /// </para>
    /// </remarks>
    internal sealed class RetractionGuard
    {

        readonly LayeredSchema schema;
        readonly Context owner;

        /// <summary>
        /// Initializes the guard of <paramref name="owner"/>.
        /// </summary>
        /// <param name="schema">The store's schema, which says which tables are context-private.</param>
        /// <param name="owner">The child context whose retractions are recorded.</param>
        internal RetractionGuard(LayeredSchema schema, Context owner)
        {
            ArgumentNullException.ThrowIfNull(schema);
            ArgumentNullException.ThrowIfNull(owner);
            this.schema = schema;
            this.owner = owner;
        }

        /// <summary>
        /// Records that the context deletes a row of <paramref name="table"/>: <c>stage_remove</c> from an execution
        /// state, a rule's action or a buffer of <see cref="Database.NewBuffer"/>.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <exception cref="InvalidOperationException">The context's layer of the table cannot be created
        /// (<see cref="ContextTables.GetOrCreateLayer"/>): its merge is not a lattice merge, which only the root may
        /// write, or the context is disposed or faulted.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void CheckRemove(TableId table) => Record(table);

        /// <summary>
        /// Records that the context clears <paramref name="table"/>.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <exception cref="InvalidOperationException">The context's layer of the table cannot be created
        /// (<see cref="ContextTables.GetOrCreateLayer"/>): its merge is not a lattice merge, which only the root may
        /// write, or the context is disposed or faulted.</exception>
        public void CheckClear(TableId table) => Record(table);

        /// <summary>
        /// Marks the context's layer of <paramref name="table"/> as retracted, creating the layer if needed. A
        /// context-private table records nothing, the union-find has no layer, and a frozen context is never written: a
        /// removal a stale state stages there is refused when it is staged if the context has no layer of the table
        /// (the layer cannot be created, <see cref="ContextTables.GetOrCreateLayer"/>), and otherwise when it is
        /// published (the layer's pending state is sealed).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        void Record(TableId table)
        {
            if (schema[table] is { IsContextPrivate: true } || table == schema.UnionFind || owner.IsFrozen)
                return;

            owner.Tables!.GetOrCreateLayer(table).SetRetracted();
        }

    }

}
