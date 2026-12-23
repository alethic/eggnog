using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;

namespace Eggnog
{

    /// <summary>
    /// The column type of <see cref="MultiSet{T}"/>: egglog's <c>MultiSet</c> sort (src/sort/multiset.rs). A multiset's
    /// cell is the id of its <see cref="Relations.MultiSetContainer"/>, whose elements are in cell order as egglog's
    /// <c>BTreeMap</c>, interned in the graph's container environment with an id from the graph's id counter; the
    /// engine column is an id column. A multiset of values is never rebuilt and its id never merges, so equal multisets
    /// have equal cells in every scope, and the library treats it as a value. A multiset of classes, or of containers
    /// of them, is egglog's eq-sort container (<see cref="ColumnType.HoldsClasses"/>): rebuilt as egglog's, elements
    /// that become equal adding their counts, and interned at a writable root in the graph's environment and in a
    /// writable child in its own containers, under an id local to it (decisions row 9).
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    internal sealed class MultiSetColumnType<T> : ColumnType<MultiSet<T>>, IContainerColumnType where T : notnull
    {

        readonly ColumnType<T> element;
        readonly bool rebuild;
        readonly Relations.ContainerEnv<Relations.MultiSetContainer> env;
        readonly Relations.CounterSet counters;
        readonly Relations.MultiSetSort sort;

        /// <summary>
        /// The order of entries by their elements' cells through the root's view (<see cref="EntryOrder"/>), made on first
        /// use, so that ordering a multiset's entries at the root allocates no comparison.
        /// </summary>
        Comparison<(uint Cell, long Count)>? rootEntryOrder;

        /// <summary>
        /// The order of entries by their elements' content order, their type's (<see cref="ColumnType{T}.Compare"/>),
        /// made on first use, so that ordering a multiset's entries by value allocates no comparison.
        /// </summary>
        Comparison<KeyValuePair<T, long>>? valueEntryOrder;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="name">The type's name.</param>
        /// <param name="element">The column type of the elements.</param>
        /// <param name="env">The graph's multiset environment, registered as holding e-class ids when the elements are
        /// classes or hold them.</param>
        /// <param name="counters">The graph's counters, from which the environment mints ids.</param>
        public MultiSetColumnType(
            string name,
            ColumnType<T> element,
            Relations.ContainerEnv<Relations.MultiSetContainer> env,
            Relations.CounterSet counters)
            : base(name, ColumnKind.Value)
        {
            this.element = element;
            rebuild = element.InvolvesClasses;
            this.env = env;
            this.counters = counters;
            sort = new Relations.MultiSetSort(name, element.ExtractionSort);
        }

        /// <inheritdoc />
        internal override bool HoldsClasses => rebuild;

        /// <summary>
        /// Gets the column type of the elements.
        /// </summary>
        internal ColumnType<T> Element => element;

        /// <inheritdoc />
        internal override Relations.ColumnTy EngineType => Relations.ColumnTy.Id;

        /// <inheritdoc />
        public IReadOnlyList<ColumnType> ElementTypes => [element];

        /// <inheritdoc />
        public Relations.ContainerEnvBase Environment => env;

        /// <inheritdoc />
        internal override bool IsOrdered => element.IsOrdered;

        /// <inheritdoc />
        internal override Relations.Sort ExtractionSort => sort;

        /// <summary>
        /// Encodes a multiset: its distinct elements, then the container, its elements in cell order, interned without an
        /// execution state from the graph's id counter. Thread-safe, from any scope.
        /// </summary>
        /// <param name="value">The multiset.</param>
        /// <returns>The cell.</returns>
        /// <exception cref="ArgumentNullException">The multiset is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">Two elements the multiset keeps apart are one value to the element
        /// type.</exception>
        /// <exception cref="OverflowException">The graph has no ids left.</exception>
        internal override uint Encode(MultiSet<T> value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (rebuild)
                throw ContainerClasses.NeedScope(Name);

            var (items, counts) = Split(value);
            var cells = new uint[items.Length];
            for (var i = 0; i < cells.Length; i++)
                cells[i] = element.Encode(items[i]);

            return env.GetOrInsertShared(Collect(value, cells, counts), counters);
        }

        /// <summary>
        /// Encodes a multiset a primitive returned in <paramref name="scope"/>: for a multiset of classes, its classes
        /// usable there and the container interned at a writable root or a writable child, which makes it in its own
        /// containers when its view does not hold it, or in a frozen scope the one it sees (its container view,
        /// <see cref="Scope.ContainerView"/>); else as <see cref="Encode"/>.
        /// </summary>
        /// <param name="value">The multiset.</param>
        /// <param name="scope">The scope the call runs in.</param>
        /// <returns>The cell.</returns>
        /// <exception cref="InvalidOperationException">The multiset holds classes, and a class is not usable in the scope,
        /// or the scope is frozen and sees no such multiset.</exception>
        internal override uint EncodeIn(MultiSet<T> value, Scope? scope)
        {
            if (rebuild == false)
                return Encode(value);

            ArgumentNullException.ThrowIfNull(value);
            var (items, counts) = Split(value);
            var cells = new uint[items.Length];
            for (var i = 0; i < cells.Length; i++)
                cells[i] = element.EncodeIn(items[i], scope);

            return ContainerClasses.Intern(env, Collect(value, cells, counts), counters, Name, scope);
        }

        /// <inheritdoc />
        /// <remarks>Elements that are one class now add their counts, as egglog's rebuild makes them.</remarks>
        internal override uint EncodeCanonical(MultiSet<T> value, Scope scope, Func<uint, uint> find, ScopeOrigin? openBatch)
        {
            if (rebuild == false)
                return Encode(value);

            ArgumentNullException.ThrowIfNull(value);
            var (items, counts) = Split(value);
            var cells = new uint[items.Length];
            for (var i = 0; i < cells.Length; i++)
                cells[i] = element.EncodeCanonical(items[i], scope, find, openBatch);

            return find(ContainerClasses.Intern(env, Collect(value, cells, counts), counters, Name, scope));
        }

        /// <inheritdoc />
        internal override bool TryEncodeExisting(MultiSet<T> value, Relations.ContainerView view, out uint cell)
        {
            ArgumentNullException.ThrowIfNull(value);
            cell = 0;
            var (items, counts) = Split(value);
            var cells = new uint[items.Length];
            for (var i = 0; i < cells.Length; i++)
                if (element.TryEncodeExisting(items[i], view, out cells[i]) == false)
                    return false;

            return view.TryGetId(env, Collect(value, cells, counts), out cell);
        }

        /// <inheritdoc />
        internal override bool TryEncodeCanonical(MultiSet<T> value, Scope scope, Func<uint, uint> find, out uint cell)
        {
            if (rebuild == false)
                return TryEncodeExisting(value, scope.ContainerView, out cell);

            ArgumentNullException.ThrowIfNull(value);
            cell = 0;
            var (items, counts) = Split(value);
            var cells = new uint[items.Length];
            for (var i = 0; i < cells.Length; i++)
                if (element.TryEncodeCanonical(items[i], scope, find, out cells[i]) == false)
                    return false;

            if (scope.ContainerView.TryGetId(env, Collect(value, cells, counts), out var id) == false)
                return false;

            cell = find(id);
            return true;
        }

        /// <inheritdoc />
        internal override MultiSet<T> Canonical(MultiSet<T> value, Scope scope, Func<uint, uint> find)
        {
            if (rebuild == false)
                return value;

            ArgumentNullException.ThrowIfNull(value);
            var entries = new List<KeyValuePair<T, long>>();
            foreach (var (item, count) in value.Counts)
                entries.Add(new(element.Canonical(item, scope, find), count));

            return MultiSet<T>.AddCounts(entries);
        }

        /// <summary>
        /// Makes the container of a multiset's cells: elements that are classes may become one, adding their counts, as
        /// egglog's rebuild makes them; elements of values the multiset keeps apart but the type stores as one are refused.
        /// </summary>
        /// <exception cref="ArgumentException">Two elements of values the multiset keeps apart are one cell.</exception>
        Relations.MultiSetContainer Collect(MultiSet<T> value, uint[] cells, long[] counts)
        {
            var container = Relations.MultiSetContainer.FromCounts(rebuild, cells, counts);
            if (rebuild == false && container.Elements.Length != cells.Length)
                throw Merged(value);

            return container;
        }

        /// <summary>
        /// Decodes a multiset's cell, read through the scope's container view. Takes one lock of a container environment,
        /// and more for nested containers.
        /// </summary>
        /// <param name="cell">The cell.</param>
        /// <param name="scope">The scope serving the call.</param>
        /// <returns>The multiset.</returns>
        /// <exception cref="InvalidOperationException">No multiset has the cell.</exception>
        internal override MultiSet<T> Decode(uint cell, Scope? scope)
        {
            var multiset = Read(cell, Scope.ViewOf(scope));
            var entries = new KeyValuePair<T, long>[multiset.Elements.Length];
            for (var i = 0; i < entries.Length; i++)
                entries[i] = new(element.Decode(multiset.Elements[i], scope), multiset.Counts[i]);

            return MultiSet<T>.FromCounts(entries);
        }

        /// <summary>
        /// Formats a multiset as egglog reconstructs one, <c>(multiset-of a a b)</c> (multiset.rs:211-219), its elements
        /// in element order.
        /// </summary>
        /// <param name="value">The multiset.</param>
        /// <returns>The literal.</returns>
        internal override string FormatValue(MultiSet<T> value)
        {
            var parts = new List<string>();
            foreach (var item in value)
                parts.Add(element.FormatValue(item));

            return parts.Count == 0 ? "(multiset-of)" : "(multiset-of " + string.Join(" ", parts) + ")";
        }

        /// <inheritdoc />
        internal override string DebugValue(MultiSet<T> value) => FormatValue(value);

        /// <summary>
        /// Formats a multiset's cell as egglog prints it, its elements in cell order, the order its extracted term
        /// lists; a cell no multiset has in <paramref name="view"/> as <c>#17</c>.
        /// </summary>
        /// <param name="cell">The cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <returns>The literal.</returns>
        internal override string FormatCell(uint cell, Relations.ContainerView view)
        {
            if (view.TryGetContainer(env, cell, out var multiset) == false)
                return FormatUnresolvedCell(cell);

            var parts = new List<string>();
            for (var i = 0; i < multiset.Elements.Length; i++)
            {
                var part = element.FormatCell(multiset.Elements[i], view);
                for (var k = 0L; k < multiset.Counts[i]; k++)
                    parts.Add(part);
            }

            return parts.Count == 0 ? "(multiset-of)" : "(multiset-of " + string.Join(" ", parts) + ")";
        }

        /// <summary>
        /// Compares two multisets as <see cref="CompareCells"/> compares their cells: their elements with their
        /// repeats, a shorter prefix first. A multiset of values compares in element order, as
        /// <see cref="MultiSet{T}.CompareTo"/> does, and an order given to <see cref="ValueStore.Register{T}"/> is not
        /// the element order, so it orders neither the elements nor the multisets. A multiset whose elements involve
        /// classes, as function values do (<see cref="ColumnType.HoldsClasses"/>), compares over its elements sorted in
        /// their content order (<see cref="ColumnType{T}.Compare"/>), which orders classes by id, as the element order
        /// does, and function values by the cells the graph minted for them, as egglog orders them. Never interns.
        /// </summary>
        /// <param name="x">One multiset.</param>
        /// <param name="y">The other multiset.</param>
        /// <returns>The order.</returns>
        internal override int CompareValues(MultiSet<T> x, MultiSet<T> y)
        {
            if (rebuild == false)
                return x.CompareTo(y);

            var left = Ordered(x);
            var right = Ordered(y);
            int i = 0, j = 0;
            long a = 0, b = 0;
            while (i < left.Length && j < right.Length)
            {
                var order = element.CompareValues(left[i].Key, right[j].Key);
                if (order != 0)
                    return order;

                // One more of each; move past an element once its repeats are spent.
                if (++a == left[i].Value)
                {
                    i++;
                    a = 0;
                }

                if (++b == right[j].Value)
                {
                    j++;
                    b = 0;
                }
            }

            return (i < left.Length).CompareTo(j < right.Length);
        }

        /// <summary>
        /// Compares two multisets' cells as <see cref="CompareValues"/> compares the multisets: a multiset of values by
        /// its values, decoded; a multiset whose elements involve classes through its elements' cells, which order as
        /// its elements do, so that it compares without a scope.
        /// </summary>
        /// <param name="x">One cell.</param>
        /// <param name="y">The other cell.</param>
        /// <param name="view">The containers of the scope the cells belong to.</param>
        /// <returns>The order.</returns>
        internal override int CompareCells(uint x, uint y, Relations.ContainerView view)
        {
            if (x == y)
                return 0;

            if (rebuild == false)
                return CompareValues(Decode(x, null), Decode(y, null));

            var left = Ordered(x, view);
            var right = Ordered(y, view);
            int i = 0, j = 0;
            long a = 0, b = 0;
            while (i < left.Length && j < right.Length)
            {
                var order = element.CompareCells(left[i].Cell, right[j].Cell, view);
                if (order != 0)
                    return order;

                // One more of each; move past an element once its repeats are spent.
                if (++a == left[i].Count)
                {
                    i++;
                    a = 0;
                }

                if (++b == right[j].Count)
                {
                    j++;
                    b = 0;
                }
            }

            return (i < left.Length).CompareTo(j < right.Length);
        }

        /// <summary>
        /// Gets a multiset's elements' cells with their counts in their elements' content order, as
        /// <see cref="Ordered(MultiSet{T})"/> sorts the elements.
        /// </summary>
        (uint Cell, long Count)[] Ordered(uint cell, Relations.ContainerView view)
        {
            var multiset = Read(cell, view);
            var entries = new (uint Cell, long Count)[multiset.Elements.Length];
            for (var i = 0; i < entries.Length; i++)
                entries[i] = (multiset.Elements[i], multiset.Counts[i]);

            Array.Sort(entries, view.IsRoot ? rootEntryOrder ??= EntryOrder(element, view) : EntryOrder(element, view));
            return entries;
        }

        /// <summary>
        /// Makes the order of entries by <paramref name="element"/>'s cells through <paramref name="view"/>, in a method of
        /// its own so that only a call that makes one allocates its closure.
        /// </summary>
        static Comparison<(uint Cell, long Count)> EntryOrder(ColumnType<T> element, Relations.ContainerView view) =>
            (p, q) => element.CompareCells(p.Cell, q.Cell, view);

        /// <summary>
        /// Gets a multiset's elements with their counts in their content order, as
        /// <see cref="Ordered(uint, Relations.ContainerView)"/> sorts their cells. What the element type refuses, such
        /// as a function value of a table defined inside a push level that has been popped, throws as it is, not
        /// wrapped by the sort.
        /// </summary>
        KeyValuePair<T, long>[] Ordered(MultiSet<T> value)
        {
            var entries = new List<KeyValuePair<T, long>>(value.Counts).ToArray();
            try
            {
                Array.Sort(entries, valueEntryOrder ??= (p, q) => element.CompareValues(p.Key, q.Key));
            }
            catch (InvalidOperationException sort) when (sort.InnerException is { } refusal)
            {
                ExceptionDispatchInfo.Throw(refusal);
            }

            return entries;
        }

        /// <inheritdoc />
        internal override bool ValuesEqual(MultiSet<T> x, MultiSet<T> y)
        {
            if (x.Count != y.Count)
                return false;

            using var left = x.Counts.GetEnumerator();
            using var right = y.Counts.GetEnumerator();
            while (left.MoveNext())
            {
                if (right.MoveNext() == false || left.Current.Value != right.Current.Value)
                    return false;

                if (element.ValuesEqual(left.Current.Key, right.Current.Key) == false)
                    return false;
            }

            return right.MoveNext() == false;
        }

        /// <inheritdoc />
        /// <remarks>Each element repeated by its count, in cell order, as egglog's <c>inner_values</c>
        /// (multiset.rs:114-126).</remarks>
        public void AppendElements(uint cell, Relations.ContainerView view, List<(ColumnType Type, uint Cell)> destination)
        {
            var multiset = Read(cell, view);
            for (var i = 0; i < multiset.Elements.Length; i++)
                for (var k = 0L; k < multiset.Counts[i]; k++)
                    destination.Add((element, multiset.Elements[i]));
        }

        /// <inheritdoc />
        public void AppendLiteralParts(object value, List<(ColumnType Type, object Value)> destination)
        {
            foreach (var item in (MultiSet<T>)value)
                destination.Add((element, item));
        }

        /// <inheritdoc />
        public void AppendDistinctElements(uint cell, Relations.ContainerView view, List<(ColumnType Type, uint Cell)> destination)
        {
            foreach (var element in Read(cell, view).Elements)
                destination.Add((this.element, element));
        }

        /// <inheritdoc />
        public bool RebuildsInOrder => element is IContainerColumnType { RebuildsInOrder: true };

        /// <inheritdoc />
        public long[] Content(uint cell, Relations.ContainerView view)
        {
            var multiset = Read(cell, view);
            var content = new long[multiset.Elements.Length * 2];
            for (var i = 0; i < multiset.Elements.Length; i++)
            {
                content[2 * i] = multiset.Elements[i];
                content[2 * i + 1] = multiset.Counts[i];
            }

            return content;
        }

        /// <inheritdoc />
        public long[] Rebuild(long[] content, Func<uint, uint> find)
        {
            if (rebuild == false)
                return content;

            var cells = new uint[content.Length / 2];
            var counts = new long[cells.Length];
            for (var i = 0; i < cells.Length; i++)
            {
                cells[i] = find((uint)content[2 * i]);
                counts[i] = content[2 * i + 1];
            }

            var collected = Relations.MultiSetContainer.FromCounts(rebuild, cells, counts);
            var rebuilt = new long[collected.Elements.Length * 2];
            for (var i = 0; i < collected.Elements.Length; i++)
            {
                rebuilt[2 * i] = collected.Elements[i];
                rebuilt[2 * i + 1] = collected.Counts[i];
            }

            return rebuilt;
        }

        /// <inheritdoc />
        public bool SharesLayout(uint cell, Relations.ContainerView view) =>
            view.TryGetContainer(env, cell, out var multiset) && multiset.Rebuild == rebuild;

        /// <inheritdoc />
        public int RebuildFlags => rebuild ? 1 : 0;

        /// <inheritdoc />
        public string CanonicalKey(uint cell, Relations.ContainerView view, Func<ColumnType, uint, string> part)
        {
            var multiset = Read(cell, view);
            var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
            for (var i = 0; i < multiset.Elements.Length; i++)
            {
                var element = part(this.element, multiset.Elements[i]);
                counts[element] = counts.GetValueOrDefault(element) + multiset.Counts[i];
            }

            var text = new System.Text.StringBuilder("{");
            foreach (var (element, count) in counts)
                text.Append(element).Append('*').Append(count.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(' ');

            return text.Append('}').ToString();
        }

        /// <inheritdoc />
        /// <remarks><c>multiset-of</c>, as egglog's <c>serialized_name</c> (multiset.rs:221-223).</remarks>
        public string SerializedName(uint cell, Relations.ContainerView view) => "multiset-of";

        /// <summary>
        /// Gets how many times an element occurs in a multiset's cell, by the element's cell, without decoding the
        /// multiset: <c>multiset-count</c> over cells.
        /// </summary>
        /// <param name="cell">The multiset's cell.</param>
        /// <param name="elementCell">The element's cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <returns>Its count; 0 when it does not occur.</returns>
        internal long CountOfCell(uint cell, uint elementCell, Relations.ContainerView view)
        {
            var multiset = Read(cell, view);
            var at = multiset.Elements.BinarySearch(elementCell);
            return at >= 0 ? multiset.Counts[at] : 0;
        }

        /// <summary>
        /// Picks the element of least cell: egglog's <c>multiset-pick</c>, the first key of its <c>BTreeMap</c>
        /// (multiset.rs:874-877).
        /// </summary>
        /// <param name="cell">The multiset's cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <param name="picked">The element's cell, when the result is <c>true</c>.</param>
        /// <returns>Whether the multiset has an element.</returns>
        internal bool TryPick(uint cell, Relations.ContainerView view, out uint picked)
        {
            var multiset = Read(cell, view);
            picked = multiset.Elements.Length > 0 ? multiset.Elements[0] : 0;
            return multiset.Elements.Length > 0;
        }

        /// <summary>
        /// Picks an element of greatest count, of those the one of greatest cell, as Rust's <c>max_by_key</c> keeps the
        /// last maximum: egglog's <c>multiset-pick-max</c> (multiset.rs:196-198).
        /// </summary>
        /// <param name="cell">The multiset's cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <param name="picked">The element's cell, when the result is <c>true</c>.</param>
        /// <returns>Whether the multiset has an element.</returns>
        internal bool TryPickMax(uint cell, Relations.ContainerView view, out uint picked)
        {
            var multiset = Read(cell, view);
            picked = 0;
            var best = -1;
            for (var i = 0; i < multiset.Elements.Length; i++)
                if (best < 0 || multiset.Counts[i] >= multiset.Counts[best])
                    best = i;

            if (best < 0)
                return false;

            picked = multiset.Elements[best];
            return true;
        }

        /// <summary>
        /// Picks as <see cref="TryPick"/> does from a multiset that may not be interned, never interning: an element no
        /// write interned has no cell and comes after every one that has, as egglog's <c>check</c> would intern it after
        /// them, so of two such elements, with none interned before them, which egglog picks depends on the order it
        /// interns them, and there is no result.
        /// </summary>
        /// <param name="value">The multiset.</param>
        /// <param name="view">The containers of the scope read, in which an element that is a container of classes is
        /// looked up.</param>
        /// <param name="picked">The element, when the result is <c>true</c>.</param>
        /// <returns>Whether the element is determined.</returns>
        internal bool TryPickValue(MultiSet<T> value, Relations.ContainerView view, out T picked)
        {
            var (interned, fresh) = Classify(value, static _ => true, view);
            if (interned.Count > 0)
            {
                picked = interned[0].Item;
                return true;
            }

            return TryOne(fresh, out picked);
        }

        /// <summary>
        /// Picks as <see cref="TryPickMax"/> does from a multiset that may not be interned, never interning (see
        /// <see cref="TryPickValue"/>): of the elements of greatest count, the last in cell order, which is one with no
        /// cell when there is one, and no result when there are two.
        /// </summary>
        /// <param name="value">The multiset.</param>
        /// <param name="view">The containers of the scope read, in which an element that is a container of classes is
        /// looked up.</param>
        /// <param name="picked">The element, when the result is <c>true</c>.</param>
        /// <returns>Whether the element is determined.</returns>
        internal bool TryPickMaxValue(MultiSet<T> value, Relations.ContainerView view, out T picked)
        {
            var max = 0L;
            foreach (var (_, count) in value.Counts)
                max = Math.Max(max, count);

            var (interned, fresh) = Classify(value, count => count == max, view);
            if (fresh.Count > 0)
                return TryOne(fresh, out picked);

            if (interned.Count > 0)
            {
                picked = interned[^1].Item;
                return true;
            }

            picked = default!;
            return false;
        }

        /// <summary>
        /// Splits a multiset's distinct elements, of the counts <paramref name="keep"/> accepts, into those with a cell in
        /// <paramref name="view"/>, in cell order, and those without.
        /// </summary>
        (List<(uint Cell, T Item)> Interned, List<T> Fresh) Classify(MultiSet<T> value, Func<long, bool> keep, Relations.ContainerView view)
        {
            var interned = new List<(uint Cell, T Item)>();
            var fresh = new List<T>();
            foreach (var (item, count) in value.Counts)
            {
                if (keep(count) == false)
                    continue;

                if (element.TryEncodeExisting(item, view, out var cell))
                    interned.Add((cell, item));
                else
                    fresh.Add(item);
            }

            interned.Sort(static (a, b) => a.Cell.CompareTo(b.Cell));
            return (interned, fresh);
        }

        /// <summary>
        /// Gets the only element of a list, if it has exactly one.
        /// </summary>
        static bool TryOne(List<T> items, out T item)
        {
            item = items.Count == 1 ? items[0] : default!;
            return items.Count == 1;
        }

        /// <summary>
        /// Gets a multiset's distinct elements and their counts, in element order.
        /// </summary>
        static (T[] Items, long[] Counts) Split(MultiSet<T> value)
        {
            var items = new List<T>();
            var counts = new List<long>();
            foreach (var (item, count) in value.Counts)
            {
                items.Add(item);
                counts.Add(count);
            }

            return (items.ToArray(), counts.ToArray());
        }

        /// <summary>
        /// Makes the error for a multiset whose order keeps two elements apart that the element type's codec stores as
        /// one.
        /// </summary>
        ArgumentException Merged(MultiSet<T> multiset) =>
            new($"Two elements of the multiset {multiset} are distinct in their order but one value to {element.Name}, which stores them in one cell: the type's comparer must agree with its equality.", nameof(multiset));

        /// <summary>
        /// Gets the cells of a multiset's distinct elements, in cell order, without decoding them.
        /// </summary>
        /// <param name="cell">The multiset's cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <returns>The cells.</returns>
        /// <exception cref="InvalidOperationException">No multiset has the cell.</exception>
        internal uint[] ElementCells(uint cell, Relations.ContainerView view) => Read(cell, view).Elements.ToArray();

        /// <summary>
        /// Gets a multiset's distinct elements' cells, in cell order, the order egglog's <c>BTreeMap</c> keeps them in, and
        /// their counts: what a higher-order primitive iterates (<see cref="FnMultiSetMapBody{T, TResult}"/>).
        /// </summary>
        /// <param name="cell">The multiset's cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <returns>The elements' cells and their counts.</returns>
        /// <exception cref="InvalidOperationException">No multiset has the cell.</exception>
        internal (uint[] Elements, long[] Counts) ElementCounts(uint cell, Relations.ContainerView view)
        {
            var multiset = Read(cell, view);
            return (multiset.Elements.ToArray(), multiset.Counts.ToArray());
        }

        /// <summary>
        /// Orders a multiset's elements for a read, which never interns, as egglog's would hold them once its
        /// <c>check</c> interned them: the elements writes interned in cell order, then one no write interned, which
        /// egglog's interns after every value it holds, as <see cref="TryPickValue"/> takes it. Two or more no write
        /// interned have no order, since egglog's <c>check</c> sets theirs by interning them in turn.
        /// </summary>
        /// <param name="value">The multiset.</param>
        /// <param name="view">The containers of the scope read, in which an element that is a container of classes is
        /// looked up.</param>
        /// <param name="ordered">The elements and their counts in that order, when there is one.</param>
        /// <returns>Whether there is an order.</returns>
        internal bool TryOrderByCell(MultiSet<T> value, Relations.ContainerView view, out List<KeyValuePair<T, long>> ordered)
        {
            var interned = new List<(uint Cell, KeyValuePair<T, long> Entry)>();
            KeyValuePair<T, long>? fresh = null;
            ordered = [];
            foreach (var entry in value.Counts)
            {
                if (element.TryEncodeExisting(entry.Key, view, out var cell))
                    interned.Add((cell, entry));
                else if (fresh is null)
                    fresh = entry;
                else
                    return false;
            }

            interned.Sort(static (a, b) => a.Cell.CompareTo(b.Cell));
            foreach (var (_, entry) in interned)
                ordered.Add(entry);

            if (fresh is { } last)
                ordered.Add(last);

            return true;
        }

        /// <summary>
        /// Reads the container of a cell through <paramref name="view"/>, as every read of a multiset by its cell does, so
        /// that a multiset of classes a child holds itself is read where the child holds it.
        /// </summary>
        /// <exception cref="InvalidOperationException">No multiset has the cell.</exception>
        Relations.MultiSetContainer Read(uint cell, Relations.ContainerView view)
        {
            if (view.TryGetContainer(env, cell, out var multiset) == false)
                throw new InvalidOperationException($"No {Name} has cell {cell}.");

            return multiset;
        }

    }

}
