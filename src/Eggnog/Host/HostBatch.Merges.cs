using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Eggnog
{

    internal sealed partial class HostBatch
    {

        // The congruence check of merges. A union of the batch, or a constructor write that gives an existing key
        // another class, merges classes; the rebuild then merges every pair of rows whose keys become equal, and for a
        // function without a lattice two such rows with different values are egglog's panic at the rebuild after the
        // command: its assert-equal merge keeps the row the table holds, the rebuild goes on to the end, and the command
        // fails, keeping its union and all the rebuild made. Phase 1 therefore simulates the closure the rebuild will
        // compute, to find the fact whose merges make such rows meet: an overlay union-find over the cells of the batch
        // (canonical or fresh), and a signature table of the rows whose keys a merge can change, stored and planned. Two
        // rows of a constructor that meet merge their outputs, which cascades; two rows of a function without a lattice
        // that meet with different values are noted (mergeConflicts), and the fact that made them meet is flushed and
        // rebuilt on its own, so that the engine's rebuild keeps the row egglog's does and the fact then fails
        // (EndFact).
        //
        // The check starts at the batch's first merge, and only when the graph has a function without a lattice keyed by
        // a sort (or, below the root, a function with a merge that only the root writes, keyed by a sort or holding
        // one); otherwise no merge can conflict, and none of this state exists. It then reads every row of the tables
        // whose keys a merge can change (those functions, and the constructors whose outputs can reach their keys or
        // the classes they hold): an O(rows of those tables) scan, once per flushed part of a batch that merges, and
        // again when a fact fails after it (UndoFact). It finds the tables through the types of the columns and those
        // their containers hold, which for a function sort are the types its values have held so far. After a merge, a
        // fact with a new value that holds classes comes after a rebuild (Needs), and the next merge finds the tables
        // again; a new value that holds none may add a type too, but no merge changes that value. Two rows of a
        // function of a sort that meet are checked at the end of each fact instead (CheckClassOutputs), since whether
        // their classes are one when the rebuild compares them depends on the rebuild's passes: a replay of the passes
        // over the rows of the check, O(passes × rows) at the end of every fact that changes the check once some rows
        // meet, and, below the root, once a class that loses is held by a container of a kind that a row of a function
        // whose merge only the root writes holds (below).
        //
        // The check is the same in every scope. A container of classes is read through the scope's container view, so
        // in a child its contents are those of the child's own copy where the child's container pass claimed and
        // rebuilt one; and that pass rebuilds a child's containers, and merges those that become equal, as the root's
        // rebuild does (architecture 3.8, "The container pass"), so the rows a merge in a child makes meet are those
        // the replay of the passes finds.
        //
        // Below the root, a merge is refused, the batch's own or one the closure or the replay derives, exactly when the
        // child's rebuild would write a row of a function whose merge only the root writes, which the engine refuses
        // and faults the child for: the rebuild rewrites a row that names a cell that loses, by its key or its value,
        // and re-stamps one that names a container rebuilt in place, by hide and copy. Such a container holds a cell
        // that loses, so either way some class or container the row names, or that a container it names holds, at any
        // depth, loses: a class in a merge of classes, a container in the container pass's merge of two that became
        // equal, the smaller id kept. Those cells are noted with the row (rootOnlyKeys, rootOnlyContainers). The closure
        // refuses a merge whose class that loses is such a class; the replay of the passes refuses one in which such a
        // class or container loses. Only a container that holds a cell that loses changes its content, and the view
        // holds one container of each layout and content (a layout is an environment and the rebuild flags its
        // containers carry, by which the engine tells them apart before their cells); so a container such a row names,
        // or holds, meets another only once a container of its layout holds a cell that loses. The containers it holds
        // are of the layouts of the types such rows hold (rootOnlyTypes), and a cell that loses is at first a class, so
        // that first happens when a class that loses is held by a container of one of their environments. The closure
        // notes when one is (rootOnlyHeld), and from then the replay runs below the root at the end of each fact that
        // changes the check, its containers joined, pass by pass, by those of the view that hold a cell the passes so
        // far made lose and share a layout with one of those types, which the child's container pass claims and
        // rebuilds and which may merge with one such a row names and keep the smaller id (AddHolders). A replay that
        // runs below the root because rows meet is joined by them too, since a merge only it finds may make a class
        // lose that such a container holds.

        List<(TableHandle Table, uint[] Key, uint Output, bool Stored)>? mergeRows;
        HashSet<TableHandle>? congruent;
        HashSet<TableHandle>? rebuiltInOrder;
        Dictionary<string, int>? signatures;
        Dictionary<uint, uint>? overlay;
        Dictionary<uint, List<int>>? uses;
        Queue<(uint A, uint B)>? merges;
        Dictionary<uint, TableHandle>? rootOnlyKeys;
        Dictionary<uint, TableHandle>? rootOnlyContainers;
        List<ColumnType>? rootOnlyTypes;
        HashSet<TableHandle>? rootOnlyTables;
        bool rootOnlyHeld;
        Dictionary<uint, uint>? smallest;
        List<(int First, int Second)>? classOutputs;
        Dictionary<uint, uint>? direct;
        Dictionary<string, uint>? contents;
        bool rowsRebuildInOrder;
        bool passSensitive;
        List<(uint A, uint B)>? factUnions;
        Action<uint, uint>? collectUnion;
        Func<uint, uint>? canonical;
        bool mergeCheckDecided;
        bool mergedClasses;

        /// <summary>
        /// For each function without a lattice whose rows the check found meeting with different values in the fact
        /// being planned, the first two: the function, the keys of the row the batch takes as held, its output, and the
        /// other's; <c>null</c> for none.
        /// </summary>
        List<(TableHandle Table, uint[] Key, uint Held, uint Incoming)>? mergeConflicts;

        /// <summary>
        /// Forgets the congruence check and the merges, once the batch has flushed and rebuilt what it planned
        /// (<see cref="Rebuild"/>).
        /// </summary>
        void ResetMergeCheck()
        {
            mergeRows = null;
            congruent = null;
            rebuiltInOrder = null;
            signatures = null;
            overlay = null;
            uses = null;
            merges = null;
            rootOnlyKeys = null;
            rootOnlyContainers = null;
            rootOnlyTypes = null;
            rootOnlyTables = null;
            rootOnlyHeld = false;
            smallest = null;
            classOutputs = null;
            direct = null;
            contents = null;
            rowsRebuildInOrder = false;
            passSensitive = false;
            mergeCheckDecided = false;
            mergedClasses = false;
            mergeConflicts = null;
        }

        /// <summary>
        /// Records that the batch merges two classes (canonical or fresh cells), starting the congruence check at the
        /// first merge, and runs the closure.
        /// </summary>
        /// <exception cref="InvalidOperationException">The scope is not the root, and the merge would rewrite a row of a
        /// function whose merge is not a lattice.</exception>
        void NoteMerge(uint a, uint b)
        {
            mergedClasses = true;
            if (StartMergeCheck() == false)
                return;

            // The engine keeps the smaller cell of two classes it merges, which the replay of its passes keeps too.
            var x = Find(direct!, a);
            var y = Find(direct!, b);
            if (x != y)
                direct![Math.Max(x, y)] = Math.Min(x, y);

            merges!.Enqueue((a, b));
            Close();
        }

        /// <summary>
        /// Adds a planned row of <paramref name="table"/> (keys then output) to the congruence check, once it runs.
        /// </summary>
        void TrackRow(TableHandle table, uint[] row)
        {
            if (mergeRows is null || congruent!.Contains(table) == false)
                return;

            TrackRow(table, row[..^1], row[^1]);
        }

        /// <summary>
        /// Adds a planned row of <paramref name="table"/> to the congruence check, once it runs.
        /// </summary>
        void TrackRow(TableHandle table, uint[] key, uint output)
        {
            if (mergeRows is null || congruent!.Contains(table) == false)
                return;

            AddMergeRow(table, key, output, false);
            Close();
        }

        /// <summary>
        /// Starts the congruence check if the graph needs it: indexes the stored rows of the tables whose keys a merge can
        /// change, then the rows the batch planned before its first merge.
        /// </summary>
        /// <returns>Whether the check runs.</returns>
        bool StartMergeCheck()
        {
            if (mergeRows is not null)
                return true;

            if (mergeCheckDecided)
                return false;

            mergeCheckDecided = true;
            var tables = CongruentTables();
            if (tables.Count == 0)
                return false;

            mergeRows = new List<(TableHandle, uint[], uint, bool)>();
            congruent = new HashSet<TableHandle>(tables, ReferenceEqualityComparer.Instance);

            // Rows of a function of a sort, or keyed by a map of classes, are compared as the rebuild's passes make them
            // meet: two merges in one rebuild can conflict where egglog's two commands, each rebuilt, do not.
            rebuiltInOrder = new HashSet<TableHandle>(ReferenceEqualityComparer.Instance);
            foreach (var table in tables)
            {
                if (RebuildsInOrder(table))
                    rebuiltInOrder.Add(table);

                if ((table is FunctionHandle && table.Output!.InvolvesClasses) || rebuiltInOrder.Contains(table))
                    passSensitive = true;
            }

            signatures = new Dictionary<string, int>(System.StringComparer.Ordinal);
            overlay = new Dictionary<uint, uint>();
            direct = new Dictionary<uint, uint>();
            uses = new Dictionary<uint, List<int>>();
            merges = new Queue<(uint, uint)>();

            var stored = new List<(TableHandle Table, uint[] Row)>();
            foreach (var table in tables)
            {
                var arity = table.Columns.Length;
                engine.ForEach(table.Function, row =>
                {
                    var copy = new uint[arity];
                    for (var i = 0; i < arity; i++)
                        copy[i] = row.Values[i].Rep;

                    // A row the batch deletes is gone before the rebuild compares the rows.
                    if (removes.Count == 0 || removeKeys.Contains(Key(table, copy[..^1])) == false)
                        stored.Add((table, copy));
                });
            }

            // The scope is rebuilt after every flush and every run, and caught up when the write enters, so the stored
            // rows are canonical.
            foreach (var (table, row) in stored)
                AddMergeRow(table, row[..^1], row[^1], true);

            foreach (var term in pending)
                if (congruent.Contains(term.Head))
                    AddMergeRow(term.Head, term.Keys, term.Id, false);

            foreach (var (table, row) in rows)
                if (congruent.Contains(table))
                    AddMergeRow(table, row[..^1], row[^1], false);

            return true;
        }

        /// <summary>
        /// Gets the tables whose keys a merge can change in a way a function without a lattice notices: every function
        /// without a lattice with a sort key, and every constructor with a sort key whose output sort reaches one of
        /// their keys (directly, or through other such constructors). Empty when the graph has no such function.
        /// </summary>
        List<TableHandle> CongruentTables()
        {
            var tables = graph.Tables;
            var result = new List<TableHandle>();
            var types = new HashSet<ColumnType>(ReferenceEqualityComparer.Instance);
            foreach (var table in tables)
            {
                if (table is FunctionHandle { Lattice: null } function && (function.Merge is null || scope.IsRoot == false)
                    && (HasSortKey(table) || (function.Merge is not null && table.Output!.InvolvesClasses)))
                {
                    result.Add(table);
                    AddKeyTypes(table, types);

                    // Classes a function holds become equal through the constructors that reach their sort, which the
                    // check of meeting rows (CheckClassOutputs) and the refusal below the root follow.
                    ContainerClassCells.AddTypes(table.Output!, types);
                }
            }

            if (result.Count == 0)
                return result;

            var added = new HashSet<TableHandle>(ReferenceEqualityComparer.Instance);
            var grown = true;
            while (grown)
            {
                grown = false;
                foreach (var table in tables)
                {
                    if (table.Kind != TableKind.Constructor || types.Contains(table.Output!) == false || HasSortKey(table) == false || added.Add(table) == false)
                        continue;

                    result.Add(table);
                    AddKeyTypes(table, types);
                    grown = true;
                }
            }

            return result;
        }

        /// <summary>
        /// Gets whether a table has a key column that names classes: a sort, or a container of classes, whose cells a
        /// merge changes.
        /// </summary>
        static bool HasSortKey(TableHandle table)
        {
            foreach (var column in table.KeyArray)
                if (column.InvolvesClasses)
                    return true;

            return false;
        }

        /// <summary>
        /// Adds the types of a table's key columns, and those their containers of classes hold, to
        /// <paramref name="types"/>.
        /// </summary>
        static void AddKeyTypes(TableHandle table, HashSet<ColumnType> types)
        {
            foreach (var column in table.KeyArray)
                ContainerClassCells.AddTypes(column, types);
        }

        /// <summary>
        /// Gets a cell of <paramref name="column"/> as the rebuild would compare it under <paramref name="find"/>: a
        /// class's canonical cell; a container of classes as one stand-in cell per canonical content, since the rebuild
        /// makes containers of one content one container; any other cell as it is.
        /// </summary>
        uint CanonicalCell(ColumnType column, uint cell, Func<uint, uint> find)
        {
            if (column.Kind == ColumnKind.Sort)
                return find(cell);

            if (column.HoldsClasses == false)
                return cell;

            contents ??= new Dictionary<string, uint>(System.StringComparer.Ordinal);
            var content = ContainerClassCells.CanonicalContent(column, cell, scope.ContainerView, find);
            if (contents.TryGetValue(content, out var standIn) == false)
            {
                // Stand-ins count down from the top of the id space, which a column of containers holds only so.
                standIn = uint.MaxValue - (uint)contents.Count;
                contents.Add(content, standIn);
            }

            return standIn;
        }

        /// <summary>
        /// Adds a row to the check: indexes it under the classes of its sort keys and places it in the signature table.
        /// </summary>
        void AddMergeRow(TableHandle table, uint[] key, uint output, bool stored)
        {
            var index = mergeRows!.Count;
            mergeRows.Add((table, key, output, stored));
            var columns = table.KeyArray;
            var classes = new List<uint>();
            for (var i = 0; i < key.Length; i++)
            {
                if (columns[i].InvolvesClasses == false)
                    continue;

                // A key that is a container is placed again when a class it holds merges.
                classes.Clear();
                ContainerClassCells.AppendClasses(columns[i], key[i], scope.ContainerView, classes);
                foreach (var cell in classes)
                {
                    UsesOf(Representative(cell)).Add(index);
                    if (table is FunctionHandle { Merge: not null })
                        (rootOnlyKeys ??= new Dictionary<uint, TableHandle>()).TryAdd(cell, table);
                }
            }

            // A map of classes keeps the later of two keys that become one, which depends on the order of the rebuild's
            // passes, so only their replay (CheckClassOutputs) tells where its rows meet and with what.
            if (rebuiltInOrder!.Contains(table))
                rowsRebuildInOrder = true;

            // Below the root, a merge of a class a row of such a function outputs would rewrite the row too, and so would
            // the container pass's merge of a container the row names or holds into another; the types of the
            // containers the function's columns hold are noted once it has a row, for the replay's holders.
            if (table is FunctionHandle { Merge: not null })
            {
                if (table.Output!.InvolvesClasses)
                {
                    classes.Clear();
                    ContainerClassCells.AppendClasses(table.Output, output, scope.ContainerView, classes);
                    foreach (var cell in classes)
                        (rootOnlyKeys ??= new Dictionary<uint, TableHandle>()).TryAdd(cell, table);
                }

                for (var i = 0; i < key.Length; i++)
                    AddRootOnlyContainers(columns[i], key[i], table);

                AddRootOnlyContainers(table.Output, output, table);
                if ((rootOnlyTables ??= new HashSet<TableHandle>(ReferenceEqualityComparer.Instance)).Add(table))
                    foreach (var column in table.Columns)
                        AddRootOnlyTypes(column);
            }

            Place(index);
        }

        /// <summary>
        /// Notes <paramref name="cell"/>, of a row of <paramref name="table"/>, a function whose merge only the root
        /// writes, when it is a container of classes, and the containers of classes it holds, at any depth, for the
        /// refusal below the root (<see cref="CheckRootOnly"/>).
        /// </summary>
        void AddRootOnlyContainers(ColumnType type, uint cell, TableHandle table)
        {
            if (ContainerClassCells.IsContainer(type, cell, scope.ContainerView) == false)
                return;

            // A container noted already was walked then.
            if ((rootOnlyContainers ??= new Dictionary<uint, TableHandle>()).TryAdd(cell, table) == false)
                return;

            var elements = new List<(ColumnType Type, uint Cell)>();
            ((IContainerColumnType)type).AppendDistinctElements(cell, scope.ContainerView, elements);
            foreach (var (elementType, elementCell) in elements)
                AddRootOnlyContainers(elementType, elementCell, table);
        }

        /// <summary>
        /// Notes <paramref name="type"/>, a column of a function whose merge only the root writes, when it is a container
        /// of classes, and the types of the containers of classes it holds, at any depth, for the replay's holders
        /// (<see cref="AddHolders"/>).
        /// </summary>
        void AddRootOnlyTypes(ColumnType type)
        {
            if (type.Kind == ColumnKind.Sort || type.HoldsClasses == false)
                return;

            rootOnlyTypes ??= new List<ColumnType>();
            foreach (var noted in rootOnlyTypes)
                if (ReferenceEquals(noted, type))
                    return;

            rootOnlyTypes.Add(type);
            foreach (var element in ((IContainerColumnType)type).ElementTypes)
                AddRootOnlyTypes(element);
        }

        /// <summary>
        /// Places a row in the signature table under its key in the overlay's classes; a row already there with that key
        /// meets it.
        /// </summary>
        void Place(int index)
        {
            var (table, key, _, _) = mergeRows![index];
            var columns = table.KeyArray;
            var canonical = new uint[key.Length];
            for (var i = 0; i < key.Length; i++)
                canonical[i] = CanonicalCell(columns[i], key[i], Representative);

            var signature = Key(table, canonical);
            if (signatures!.TryGetValue(signature, out var other))
            {
                if (other != index)
                    Meet(other, index);
            }
            else
            {
                signatures.Add(signature, index);
            }
        }

        /// <summary>
        /// Two rows of one table whose keys are equal in the overlay: a constructor's outputs merge; a function without a
        /// lattice must hold one value, and two are noted as a conflict (<see cref="NoteConflict"/>), which merges
        /// nothing, as egglog's assert-equal merge keeps one row.
        /// </summary>
        void Meet(int first, int second)
        {
            var a = mergeRows![first];
            var b = mergeRows[second];
            if (a.Table.Kind == TableKind.Constructor)
            {
                // Rows keyed by a map of classes meet as the rebuild's passes make the map, which the closure does not
                // follow: their merge is the replay's (CheckClassOutputs).
                if (rebuiltInOrder!.Contains(a.Table))
                {
                    (classOutputs ??= new List<(int, int)>()).Add((first, second));
                    return;
                }

                if (Representative(a.Output) != Representative(b.Output))
                    merges!.Enqueue((a.Output, b.Output));

                return;
            }

            if (a.Output == b.Output)
                return;

            // Two classes agree when the rebuild has made them equal by the pass in which the rows meet, which the
            // check at the end of the planning works out (CheckClassOutputs); so do two containers of classes, which
            // the rebuild makes one container once their classes are equal. Rows keyed by a map of classes meet as the
            // passes make the map, which only that check follows.
            if (a.Table.Output!.InvolvesClasses || rowsRebuildInOrder)
            {
                (classOutputs ??= new List<(int, int)>()).Add((first, second));
                return;
            }

            NoteConflict(a, b);
        }

        /// <summary>
        /// Notes two rows of a function without a lattice that meet with different values, the first of the function the
        /// fact being planned makes meet (<see cref="mergeConflicts"/>): a stored row is the one taken as held.
        /// </summary>
        void NoteConflict((TableHandle Table, uint[] Key, uint Output, bool Stored) a, (TableHandle Table, uint[] Key, uint Output, bool Stored) b)
        {
            var conflicts = mergeConflicts ??= new List<(TableHandle, uint[], uint, uint)>();
            foreach (var noted in conflicts)
                if (ReferenceEquals(noted.Table, a.Table))
                    return;

            var (held, incoming) = a.Stored || b.Stored == false ? (a, b) : (b, a);
            conflicts.Add((held.Table, held.Key, held.Output, incoming.Output));
        }

        /// <summary>
        /// Runs the queued merges to closure: the class with fewer indexed rows joins the other, and its rows are placed
        /// again under their new keys, which may queue further merges.
        /// </summary>
        /// <exception cref="InvalidOperationException">The scope is not the root, and a merge would rewrite a row of a
        /// function whose merge is not a lattice (<see cref="CheckRootOnly"/>).</exception>
        void Close()
        {
            while (merges!.Count > 0)
            {
                var (a, b) = merges.Dequeue();
                var x = Representative(a);
                var y = Representative(b);
                if (x == y)
                    continue;

                var fromX = UsesOf(x);
                var fromY = UsesOf(y);
                if (fromX.Count > fromY.Count)
                {
                    (x, y) = (y, x);
                    (fromX, fromY) = (fromY, fromX);
                }

                // Set only below the root, from the stored rows indexed before the first merge.
                if (rootOnlyKeys is not null || rootOnlyContainers is not null)
                {
                    var low = Smallest(x);
                    var high = Smallest(y);
                    if (low > high)
                        (low, high) = (high, low);

                    CheckRootOnly(high);
                    if (rootOnlyHeld == false && rootOnlyContainers is not null)
                        rootOnlyHeld = AnyRootOnlyHolder(high);

                    smallest ??= new Dictionary<uint, uint>();
                    smallest.Remove(x);
                    smallest[y] = low;
                }

                overlay![x] = y;
                uses!.Remove(x);
                fromY.AddRange(fromX);
                foreach (var index in fromX)
                    Place(index);
            }
        }

        /// <summary>
        /// Below the root, refuses a merge in which <paramref name="displaced"/> loses, the smallest cell of a class or a
        /// container's id, when a row of a function whose merge only the root writes names it, by its key or its value,
        /// or holds it, at any depth, in a container they name: the child's rebuild would rewrite the row, or re-stamp it
        /// for a container rebuilt in place.
        /// </summary>
        /// <exception cref="InvalidOperationException">The merge would rewrite such a row.</exception>
        void CheckRootOnly(uint displaced)
        {
            TableHandle? row = null;
            if (rootOnlyKeys is not null && rootOnlyKeys.TryGetValue(displaced, out var keyed))
                row = keyed;
            else if (rootOnlyContainers is not null && rootOnlyContainers.TryGetValue(displaced, out var held))
                row = held;

            if (row is not null)
                throw new InvalidOperationException(
                    $"'{row.Name}' has the merge '{((FunctionHandle)row).Merge!.Name}', which is not a lattice, so only the root may write it, and this merge of classes in '{scope.Path}' would rewrite one of its rows.");
        }

        /// <summary>
        /// Gets whether a container the scope's view sees, of the environment of one of the types the rows of functions
        /// whose merge only the root writes hold (<see cref="rootOnlyTypes"/>), holds <paramref name="displaced"/>, a
        /// class that loses: what must come first for the child's container pass to merge a container such a row names,
        /// or holds, with another (<see cref="ReplaysRootOnlyRows"/>). Below the root only. One element-index probe per
        /// level of the view for each such environment, and a shadow test per level above a holder.
        /// </summary>
        bool AnyRootOnlyHolder(uint displaced)
        {
            if (rootOnlyTypes is null)
                return false;

            var view = scope.ContainerView;
            var scratch = new Relations.OrderedValueSet();
            var holders = new Relations.OrderedValueSet();
            var probed = new HashSet<Relations.ContainerEnvBase>(ReferenceEqualityComparer.Instance);
            ReadOnlySpan<uint> element = [displaced];
            foreach (var type in rootOnlyTypes)
            {
                var env = ((IContainerColumnType)type).Environment;
                if (probed.Add(env) == false)
                    continue;

                view.AddHolders(env, element, scratch, holders);
                if (holders.IsEmpty == false)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Gets the smallest cell of a representative's class: the cell the engine keeps when the class merges.
        /// </summary>
        uint Smallest(uint representative) =>
            smallest is not null && smallest.TryGetValue(representative, out var cell) ? cell : representative;

        /// <summary>
        /// Checks, at the end of a fact and of the planning, the rows of a function of a sort that the batch's merges
        /// make meet, as the rebuild will: once the closure says some do (<see cref="Meet"/>), this replays the
        /// rebuild's passes over the rows of the check. Each pass compares every row under the union-find the earlier
        /// passes left, starting from the batch's own merges (its unions and its constructor writes), and then merges
        /// what met: a constructor's meeting rows union their classes for the next pass, and two rows of a function of
        /// a sort that meet must hold one class already, since its assert-equal merge panics on two, as egglog's does,
        /// before a later pass could merge them; the merge keeps one of them and merges nothing, and the passes go on.
        /// The batch notes the first such two (<see cref="NoteConflict"/>), and the fact that made them meet then fails
        /// after its rebuild, as egglog's command does (<see cref="EndFact"/>). Below the root, it also refuses a merge in which a
        /// class or a container that a row of a function whose merge only the root writes names, or holds, loses
        /// (<see cref="CheckRootOnly"/>), and runs too once a class that loses is held by a container of a kind such a
        /// row holds (<see cref="ReplaysRootOnlyRows"/>); there the containers of the view that hold a cell that loses
        /// join the replay in the pass after the one the cell lost in (<see cref="AddHolders"/>). Containers merge as
        /// the engine's do, those of one layout whose contents are equal (<see cref="MergeContainers"/>).
        /// O(passes × (rows of the check + containers)), with, below the root, one element-index probe per level of the
        /// view for each cell that loses and each environment of the kinds such rows hold; nothing unless such rows
        /// meet, or such a class is held. The batch runs it at the end of each fact that changes the check
        /// (<see cref="CheckFactClassOutputs"/>).
        /// </summary>
        /// <exception cref="InvalidOperationException">The scope is not the root, and a merge the passes make would
        /// rewrite a row of a function whose merge is not a lattice (<see cref="CheckRootOnly"/>).</exception>
        void CheckClassOutputs()
        {
            if (classOutputs is null && rowsRebuildInOrder == false && ReplaysRootOnlyRows == false)
                return;

            var finder = new Dictionary<uint, uint>(direct!);
            var containers = RowContainers();

            // Below the root, where a row of such a function names a container, the cells each pass makes lose, starting
            // with the batch's own merges, whose holders join the containers the next pass rebuilds, whatever made the
            // replay run: a merge only the replay finds may make a class lose that such a container holds.
            HashSet<uint>? listed = null;
            List<uint>? displaced = null;
            if (rootOnlyContainers is not null)
            {
                listed = new HashSet<uint>();
                foreach (var (_, cell, _) in containers)
                    listed.Add(cell);

                displaced = new List<uint>(direct!.Keys);
            }

            while (true)
            {
                if (displaced is { Count: > 0 })
                {
                    AddHolders(displaced, containers, listed!);
                    displaced.Clear();
                }

                // Each pass rebuilds the containers first, against the union-find as the pass starts, and merges those
                // that became equal before the tables compare their rows; a container of containers so merges a pass
                // after the containers it holds, as the engine's and egglog's do.
                var mergedContainers = MergeContainers(containers, finder, displaced);
                if (displaced is not null)
                    foreach (var cell in displaced)
                        CheckRootOnly(cell);

                var placed = new Dictionary<string, int>(System.StringComparer.Ordinal);
                var found = new List<(uint, uint)>();
                for (var i = 0; i < mergeRows!.Count; i++)
                {
                    var row = mergeRows[i];
                    var columns = row.Table.KeyArray;
                    var canonical = new uint[row.Key.Length];
                    for (var c = 0; c < canonical.Length; c++)
                        canonical[c] = columns[c].InvolvesClasses ? Find(finder, row.Key[c]) : row.Key[c];

                    var signature = Key(row.Table, canonical);
                    if (placed.TryGetValue(signature, out var j) == false)
                    {
                        placed.Add(signature, i);
                        continue;
                    }

                    // A function with a merge only the root writes never meets a row here, since its key's merge is
                    // refused below the root. A value output is as stored; a class or a container of classes is as the
                    // passes so far make it.
                    if (row.Table is FunctionHandle { Merge: not null })
                        continue;

                    var other = mergeRows[j];
                    var output = row.Table.Output!;
                    var x = output.InvolvesClasses ? Find(finder, other.Output) : other.Output;
                    var y = output.InvolvesClasses ? Find(finder, row.Output) : row.Output;
                    if (x == y)
                        continue;

                    if (row.Table.Kind == TableKind.Constructor)
                    {
                        found.Add((x, y));
                        continue;
                    }

                    NoteConflict(other, row);
                }

                if (found.Count == 0 && mergedContainers == false)
                    return;

                foreach (var (a, b) in found)
                {
                    var x = Find(finder, a);
                    var y = Find(finder, b);
                    if (x == y)
                        continue;

                    // Below the root, a merge only the replay finds, of the classes of two rows of a constructor keyed by
                    // a map of classes that meet, is refused as the closure's merges are (Close). Each class's cell in
                    // the replay is its smallest, so the larger of the two loses.
                    if (rootOnlyKeys is not null || rootOnlyContainers is not null)
                        CheckRootOnly(Math.Max(x, y));

                    finder[Math.Max(x, y)] = Math.Min(x, y);
                    displaced?.Add(Math.Max(x, y));
                }
            }
        }

        /// <summary>
        /// Gets whether the replay of the passes runs below the root for the rows of functions whose merge only the root
        /// writes (<see cref="CheckClassOutputs"/>): such a row names a container of classes, or holds one, and a class
        /// that loses in the closure is held by a container of the environment of a type such rows hold
        /// (<see cref="AnyRootOnlyHolder"/>). Until then no container of a layout of those types changes in the child's
        /// container pass, so none such a row names or holds meets another, and the closure's refusal is the whole one;
        /// rows keyed by maps of classes, whose merges only the replay finds, make it run anyway.
        /// </summary>
        bool ReplaysRootOnlyRows => rootOnlyHeld;

        /// <summary>
        /// Adds to the replay's <paramref name="containers"/> those of the view that hold one of
        /// <paramref name="displaced"/>, the cells the replay's last pass, or the batch's own merges, made lose, and share
        /// a layout with one of the types the rows of functions whose merge only the root writes hold
        /// (<see cref="rootOnlyTypes"/>, <see cref="IContainerColumnType.SharesLayout"/>): the containers the child's
        /// container pass claims and rebuilds in the next pass, which may become equal to one such a row names, or holds,
        /// and merge with it, the smaller id kept. Each is added once, under the first such type, since its environment
        /// is the kind's and its own type is not known, with its content as the view holds it, which the replay reads and
        /// rebuilds by the layout alone. Below the root only. One element-index probe per cell and level of the view for
        /// each environment of those types.
        /// </summary>
        void AddHolders(List<uint> displaced, List<(ColumnType Type, uint Cell, long[] Content)> containers, HashSet<uint> listed)
        {
            if (rootOnlyTypes is null)
                return;

            var view = scope.ContainerView;
            var scratch = new Relations.OrderedValueSet();
            var holders = new Relations.OrderedValueSet();
            var probed = new HashSet<Relations.ContainerEnvBase>(ReferenceEqualityComparer.Instance);
            foreach (var type in rootOnlyTypes)
            {
                var env = ((IContainerColumnType)type).Environment;
                if (probed.Add(env) == false)
                    continue;

                holders.Clear();
                view.AddHolders(env, CollectionsMarshal.AsSpan(displaced), scratch, holders);
                foreach (var holder in holders.AsSpan())
                {
                    if (listed.Contains(holder))
                        continue;

                    foreach (var other in rootOnlyTypes)
                    {
                        var container = (IContainerColumnType)other;
                        if (ReferenceEquals(container.Environment, env) && container.SharesLayout(holder, view))
                        {
                            listed.Add(holder);
                            containers.Add((other, holder, container.Content(holder, view)));
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Gets whether a table has a key or an output whose rebuild depends on the order of the passes: a map whose
        /// keys are classes, or hold them (<see cref="IContainerColumnType.RebuildsInOrder"/>), or a container that
        /// holds such a map, at any depth.
        /// </summary>
        static bool RebuildsInOrder(TableHandle table)
        {
            var types = new HashSet<ColumnType>(ReferenceEqualityComparer.Instance);
            foreach (var column in table.Columns)
                ContainerClassCells.AddTypes(column, types);

            foreach (var type in types)
                if (type is IContainerColumnType { RebuildsInOrder: true })
                    return true;

            return false;
        }

        /// <summary>
        /// Gets the containers of classes the rows of the check hold, those inside them too, each once, with a type that
        /// names it and its content as stored (<see cref="IContainerColumnType.Content"/>), which each pass of the replay
        /// rebuilds. Every type that names a container shares its layout, so any one reads and rebuilds it as the engine
        /// does.
        /// </summary>
        List<(ColumnType Type, uint Cell, long[] Content)> RowContainers()
        {
            var result = new List<(ColumnType, uint, long[])>();
            var seen = new HashSet<uint>();
            var pending = new Stack<(ColumnType Type, uint Cell)>();
            foreach (var row in mergeRows!)
            {
                var columns = row.Table.KeyArray;
                for (var c = 0; c < columns.Length; c++)
                    if (columns[c].HoldsClasses)
                        pending.Push((columns[c], row.Key[c]));

                if (row.Table.Output!.HoldsClasses)
                    pending.Push((row.Table.Output, row.Output));
            }

            while (pending.Count > 0)
            {
                var (type, cell) = pending.Pop();
                if (ContainerClassCells.IsContainer(type, cell, scope.ContainerView) == false || seen.Add(cell) == false)
                    continue;

                var container = (IContainerColumnType)type;
                var elements = new List<(ColumnType Type, uint Cell)>();
                container.AppendDistinctElements(cell, scope.ContainerView, elements);
                result.Add((type, cell, container.Content(cell, scope.ContainerView)));
                foreach (var element in elements)
                    if (element.Type.HoldsClasses)
                        pending.Push(element);
            }

            return result;
        }

        /// <summary>
        /// Rebuilds the containers' contents against <paramref name="finder"/> as it stands, as a pass of the engine's
        /// rebuild rebuilds what the passes before left, then merges in it those of one layout whose contents are now
        /// equal, before the pass rebuilds the tables: the engine's containers of one environment and one set of rebuild
        /// flags (<see cref="IContainerColumnType.RebuildFlags"/>), which column types of one kind share whatever their
        /// elements' types, such as a pair of a class and an <c>i32</c> and one of a class and an <c>i64</c>, whose cells
        /// are alike. The id that loses each merge is added to <paramref name="displaced"/>, when given.
        /// </summary>
        /// <returns>Whether two containers merged.</returns>
        static bool MergeContainers(List<(ColumnType Type, uint Cell, long[] Content)> containers, Dictionary<uint, uint> finder, List<uint>? displaced)
        {
            if (containers.Count == 0)
                return false;

            // Every content against the union-find as the pass starts, before any of the pass's merges, as the container's
            // rebuild makes it from the content the last pass left: a map collapses its keys, a multiset adds their counts.
            var contents = new List<(string Content, uint Cell)>(containers.Count);
            for (var i = 0; i < containers.Count; i++)
            {
                var (type, cell, content) = containers[i];
                var container = (IContainerColumnType)type;
                var rebuilt = container.Rebuild(content, element => Find(finder, element));
                containers[i] = (type, cell, rebuilt);
                contents.Add((container.Environment.TypeId.Rep + "/" + container.RebuildFlags + ":" + string.Join(",", rebuilt), cell));
            }

            var first = new Dictionary<string, uint>(System.StringComparer.Ordinal);
            var merged = false;
            foreach (var (content, cell) in contents)
            {
                if (first.TryGetValue(content, out var other) == false)
                {
                    first.Add(content, cell);
                    continue;
                }

                var x = Find(finder, other);
                var y = Find(finder, cell);
                if (x == y)
                    continue;

                finder[Math.Max(x, y)] = Math.Min(x, y);
                displaced?.Add(Math.Max(x, y));
                merged = true;
            }

            return merged;
        }

        /// <summary>
        /// Gets a cell's class in a union-find of parent links, compressing the path.
        /// </summary>
        static uint Find(Dictionary<uint, uint> parents, uint cell)
        {
            var root = cell;
            while (parents.TryGetValue(root, out var parent))
                root = parent;

            while (cell != root)
            {
                var next = parents[cell];
                parents[cell] = root;
                cell = next;
            }

            return root;
        }

        /// <summary>
        /// Gets a cell's class in the overlay, compressing the path.
        /// </summary>
        uint Representative(uint cell)
        {
            var root = cell;
            while (overlay!.TryGetValue(root, out var parent))
                root = parent;

            while (cell != root)
            {
                var next = overlay[cell];
                overlay[cell] = root;
                cell = next;
            }

            return root;
        }

        /// <summary>
        /// Gets the rows indexed under a class, made on first use.
        /// </summary>
        List<int> UsesOf(uint representative)
        {
            if (uses!.TryGetValue(representative, out var list) == false)
            {
                list = new List<int>();
                uses.Add(representative, list);
            }

            return list;
        }

    }

}
