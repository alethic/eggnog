using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Eggnog.Relations
{

    internal sealed partial class ContextTables
    {

        /// <summary>
        /// The cached views by table index. Grown copy-on-write under the layer lock; a slot is published with a
        /// compare-exchange and dropped by <see cref="InvalidateViews"/>.
        /// </summary>
        TableView?[] views;

        /// <summary>
        /// The tables whose view structure changed since the last invalidation (a layer created, a hide, a clear), by
        /// index; under the layer lock.
        /// </summary>
        bool[] dirty;

        /// <summary>
        /// Whether any <see cref="dirty"/> flag is set; under the layer lock.
        /// </summary>
        bool anyDirty;

        long viewGeneration;

        /// <summary>
        /// Gets a counter that moves whenever cached views are dropped because their structure changed: by the merge
        /// epilogue, a clear and a freeze. Layer creation never moves it.
        /// </summary>
        public long ViewGeneration => Interlocked.Read(ref viewGeneration);

        /// <summary>
        /// Gets the context's view of <paramref name="table"/>, building and caching it on first use: a table the
        /// context never touched shares its parent's view instance; a context-private table shows the own layer only;
        /// otherwise every ancestor layer not below a cleared level, each with the rows the context does not see, and
        /// the own layer.
        /// </summary>
        /// <remarks>
        /// <para>
        /// An ancestor layer's hidden rows are split as in <see cref="HiddenRows"/>: the hides of the frozen levels are
        /// the single set the deepest frozen ancestor folded at its freeze; a writable context's own hides are its
        /// layer's set. A frozen context's views fold everything into the frozen part, its parent's fold and its own
        /// hides unioned where both hide something (<see cref="LayerStatistics.FilterMerges"/>). A frozen context never
        /// caches beyond its arrays: for a table added after its freeze it returns its parent's view.
        /// </para>
        /// <para>
        /// Requires every hidden set of the chain to be sealed, as it is outside a merge. Cost of a build: O(depth)
        /// plus the unions; a cached view costs one load. Thread-safe.
        /// </para>
        /// </remarks>
        /// <param name="table">A registered function table.</param>
        /// <returns>The view.</returns>
        /// <exception cref="NotSupportedException">The table is the union-find, which a child reads only through
        /// lookups.</exception>
        /// <exception cref="KeyNotFoundException">The table is not registered with the store.</exception>
        public TableView GetView(TableId table)
        {
            if (table == schema.UnionFind)
                throw new NotSupportedException($"The union-find (table {table}) has no table view in a child context; a child reads it only through lookups.");

            var cache = Volatile.Read(ref views);
            var index = table.Index;
            if ((uint)index < (uint)cache.Length && Volatile.Read(ref cache[index]) is { } cached)
                return cached;

            var s = schema[table] ?? throw new KeyNotFoundException($"Table {table} is not registered with the store.");
            if (frozen)
                return (uint)index < (uint)cache.Length ? BuildAndCache(s, cache) : ParentView(table);

            if ((uint)index >= (uint)cache.Length)
            {
                lock (layerLock)
                {
                    if (frozen)
                        return ParentView(table);

                    if (index >= slots.Length)
                        GrowLocked(index);

                    cache = views;
                }
            }

            return BuildAndCache(s, cache);
        }

        /// <summary>
        /// Drops cached views: with <paramref name="all"/>, every one (a clear, a freeze); otherwise those of the
        /// tables whose structure changed since the last invalidation (the merge epilogue). Moves
        /// <see cref="ViewGeneration"/> when anything changed. Domain thread, outside a search. Nothing once frozen.
        /// </summary>
        /// <param name="all">Whether to drop every view.</param>
        internal void InvalidateViews(bool all)
        {
            lock (layerLock)
            {
                if (frozen)
                    return;

                if (all)
                {
                    Volatile.Write(ref views, new TableView?[views.Length]);
                    Array.Clear(dirty);
                    anyDirty = false;
                    Interlocked.Increment(ref viewGeneration);
                    return;
                }

                if (anyDirty == false)
                    return;

                var cache = views;
                for (var i = 0; i < dirty.Length; i++)
                {
                    if (dirty[i] == false)
                        continue;

                    dirty[i] = false;
                    if (i < cache.Length)
                        Volatile.Write(ref cache[i], null);
                }

                anyDirty = false;
                Interlocked.Increment(ref viewGeneration);
            }
        }

        /// <summary>
        /// Marks <paramref name="table"/>'s view structure changed.
        /// </summary>
        void MarkDirty(TableId table)
        {
            lock (layerLock)
                MarkDirtyLocked(table);
        }

        /// <summary>
        /// <see cref="MarkDirty"/> under the layer lock.
        /// </summary>
        void MarkDirtyLocked(TableId table)
        {
            if (frozen)
                return;

            if (table.Index >= dirty.Length)
                GrowLocked(table.Index);

            dirty[table.Index] = true;
            anyDirty = true;
        }

        /// <summary>
        /// Builds the view of <paramref name="schema"/>'s table and publishes it in <paramref name="cache"/>, keeping a view
        /// another thread published first.
        /// </summary>
        TableView BuildAndCache(LayeredTableSchema schema, TableView?[] cache)
        {
            var view = BuildView(schema);
            return Interlocked.CompareExchange(ref cache[schema.Id.Index], view, null) ?? view;
        }

        /// <summary>
        /// Gets the parent's view of <paramref name="table"/>: the root's view, or the parent's cached one. The ancestors
        /// that would only pass their own parent's view on are skipped in a loop, not recursed through, so a chain of
        /// any depth needs no more stack than one level; they are left without the view cached, which their own next
        /// read caches.
        /// </summary>
        TableView ParentView(TableId table)
        {
            for (var a = depth - 1; a >= 1; a--)
            {
                var tables = chain[a].Tables!;
                if (tables.SharesParentView(table) == false)
                    return tables.GetView(table);
            }

            return schema.RootView(table);
        }

        /// <summary>
        /// Gets whether <see cref="GetView"/> here would return the parent's view, asked of an ancestor, which is
        /// frozen, by <see cref="ParentView"/>: none cached, and either no slot for the table (a frozen context's
        /// arrays never grow) or the table is shared and the context has no layer of it.
        /// </summary>
        bool SharesParentView(TableId table)
        {
            Debug.Assert(frozen, "an ancestor of a context is frozen");
            var cache = Volatile.Read(ref views);
            var index = table.Index;
            if ((uint)index >= (uint)cache.Length)
                return true;

            if (Volatile.Read(ref cache[index]) is not null)
                return false;

            return schema[table] is { IsContextPrivate: false } && TryGetLayer(table) is null;
        }

        /// <summary>
        /// Gets whether the context has a view of <paramref name="table"/> cached.
        /// </summary>
        bool HasCachedView(TableId table)
        {
            var cache = Volatile.Read(ref views);
            return (uint)table.Index < (uint)cache.Length && Volatile.Read(ref cache[table.Index]) is not null;
        }

        /// <summary>
        /// Builds the context's view of a table; see <see cref="GetView"/>.
        /// </summary>
        TableView BuildView(LayeredTableSchema s)
        {
            var table = s.Id;
            var own = TryGetLayer(table);
            if (s.IsContextPrivate)
            {
                // Descendants never read a context-private table: the view is the own layer, or nothing.
                var privateLayers = new LayerView?[depth + 1];
                if (own is not null)
                    privateLayers[depth] = new LayerView(depth, own.Info, HiddenRows.None, frozen);

                return new TableView(table, s.Spec, privateLayers);
            }

            // A context hides nothing of a table it never touched.
            if (own is null)
                return ParentView(table);

            var layers = new LayerView?[depth + 1];
            layers[depth] = new LayerView(depth, own.Info, HiddenRows.None, frozen);
            var floor = ClearedFloor(table);

            // Every ancestor is frozen, and its layer is read as frozen: a frozen context folds its own hides into its
            // views at its freeze, and a writable one reads the fold its parent made over the layers below and its own
            // hides beside it.
            var frozenTop = frozen ? depth : depth - 1;

            // The own layer's hides while the context is writable; a frozen context folded them at its freeze.
            var ownHides = frozen == false && own.HasHidden ? own : null;
            for (var j = floor; j < depth; j++)
            {
                Debug.Assert(chain[j].IsFrozen, "an ancestor of a context is frozen");
                if (AncestorInfo(j, table) is not { } info)
                    continue;

                var rowCount = ((SortedWritesTable)info.Table).Rows.Count;
                HiddenSet? frozenPart = null;
                if (frozenTop > j)
                    frozenPart = frozenTop == depth ? FoldAtFreeze(table, j, own, rowCount) : FrozenFold(frozenTop, table, j);

                var livePart = ownHides?.HiddenOver(j) is { Count: > 0 } set ? set : null;
                layers[j] = new LayerView(j, info, new HiddenRows(frozenPart, livePart), true);
            }

            return new TableView(table, s.Spec, layers);
        }

        /// <summary>
        /// Gets the hides of the frozen levels <c>(layer, frozenTop]</c> over the layer at depth <paramref name="layer"/>:
        /// the single set the frozen ancestor at <paramref name="frozenTop"/> folded into its view at its freeze.
        /// </summary>
        HiddenSet? FrozenFold(int frozenTop, TableId table, int layer)
        {
            Debug.Assert(frozenTop > 0 && chain[frozenTop].IsFrozen);

            // A frozen level's view is built from its parent's fold, so the frozen levels that have none cached are
            // built root first: each build then finds its parent's view cached, and a chain of any depth needs no
            // more stack than one level.
            if (chain[frozenTop].Tables!.HasCachedView(table) == false)
            {
                var first = frozenTop;
                while (first > 1 && chain[first - 1].Tables!.HasCachedView(table) == false)
                    first--;

                for (var level = first; level < frozenTop; level++)
                    chain[level].Tables!.GetView(table);
            }

            var view = chain[frozenTop].Tables!.GetView(table);

            // A frozen ancestor without a layer of the table shares the view of the deepest level that has one; the
            // levels between have no layer, so they hide nothing, and that view's fold is the fold up to frozenTop.
            return layer < view.LayerCount ? view.Layers[layer]?.Hidden.Frozen : null;
        }

        /// <summary>
        /// Gets the fold a freezing context stores for the layer at depth <paramref name="layer"/>: its parent's frozen
        /// fold together with its own hides of that layer, as one sealed set.
        /// </summary>
        HiddenSet? FoldAtFreeze(TableId table, int layer, TableLayer own, int rowCount)
        {
            var parentFold = depth - 1 > layer ? FrozenFold(depth - 1, table, layer) : null;
            var ownSet = own.HiddenOver(layer) is { Count: > 0 } set ? set : null;
            if (parentFold is null)
                return ownSet;

            if (ownSet is null)
                return parentFold;

            statistics.FilterMerges++;
            return HiddenSet.Union([parentFold, ownSet], rowCount);
        }

    }

}
