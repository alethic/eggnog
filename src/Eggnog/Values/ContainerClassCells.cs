using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Eggnog
{

    /// <summary>
    /// Walks the classes a cell names: a sort's cell is a class, and a container of classes
    /// (<see cref="ColumnType.HoldsClasses"/>) names the classes its elements name.
    /// </summary>
    internal static class ContainerClassCells
    {

        /// <summary>
        /// Appends the class cells a cell of <paramref name="type"/> names, depth first in the containers' order, each
        /// container read through <paramref name="view"/> and walked once, since one can hold itself after a union of
        /// two containers' ids (architecture 2.12, item 6). egglog's rebuild of such a container ends too: it follows
        /// only the ids a container holds (core-relations/src/containers/mod.rs:464-519, 521-571). An id no container
        /// has (<see cref="IsContainer"/>) names no classes.
        /// </summary>
        /// <param name="type">The cell's column type.</param>
        /// <param name="cell">The cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <param name="classes">Receives the class cells.</param>
        public static void AppendClasses(ColumnType type, uint cell, Relations.ContainerView view, List<uint> classes) =>
            AppendClasses(type, cell, view, classes, null);

        /// <summary>
        /// Appends the class cells a cell names, skipping the containers in <paramref name="walked"/>, which receives
        /// those walked here.
        /// </summary>
        static void AppendClasses(ColumnType type, uint cell, Relations.ContainerView view, List<uint> classes, HashSet<(ColumnType Type, uint Cell)>? walked)
        {
            if (type.Kind == ColumnKind.Sort)
            {
                classes.Add(cell);
                return;
            }

            if (IsContainer(type, cell, view) == false || (walked ??= new HashSet<(ColumnType Type, uint Cell)>()).Add((type, cell)) == false)
                return;

            var elements = new List<(ColumnType Type, uint Cell)>();
            ((IContainerColumnType)type).AppendDistinctElements(cell, view, elements);
            foreach (var (elementType, elementCell) in elements)
                AppendClasses(elementType, elementCell, view, classes, walked);
        }

        /// <summary>
        /// Gets whether a cell names a container of classes that <paramref name="view"/> holds. An id no container has
        /// holds nothing, and no rebuild changes it: a function value does not rebuild a nested one of values, so it
        /// keeps that one's id when a union gives it another (architecture 2.12, item 6).
        /// </summary>
        /// <param name="type">The cell's column type.</param>
        /// <param name="cell">The cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <returns>Whether it does.</returns>
        public static bool IsContainer(ColumnType type, uint cell, Relations.ContainerView view) =>
            type.HoldsClasses && ((IContainerColumnType)type).SharesLayout(cell, view);

        /// <summary>
        /// Adds <paramref name="type"/>, and the types of the elements of a container of classes, at any depth. Each
        /// type is walked once, as egglog's walk over sorts keeps the set of those it has met (src/extract.rs:246-286),
        /// since a function sort is among its own element types once a value of it holds another, itself or in a
        /// container.
        /// </summary>
        /// <param name="type">The column type.</param>
        /// <param name="types">The types met so far, which receives those met here.</param>
        public static void AddTypes(ColumnType type, HashSet<ColumnType> types)
        {
            if (types.Add(type) == false || type.HoldsClasses == false)
                return;

            foreach (var element in ((IContainerColumnType)type).ElementTypes)
                AddTypes(element, types);
        }

        /// <summary>
        /// Gets the content of a container of classes with each class canonical through <paramref name="find"/>, as a
        /// key: two containers of one type have one key exactly when the rebuild would make them one container, except
        /// that a container that holds itself may have a key of its own. Each container is read through
        /// <paramref name="view"/>.
        /// </summary>
        /// <param name="type">The container's column type, which holds classes.</param>
        /// <param name="cell">The container's cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <param name="find">The canonical cell of a class.</param>
        /// <returns>The key.</returns>
        public static string CanonicalContent(ColumnType type, uint cell, Relations.ContainerView view, Func<uint, uint> find) =>
            type.Name + Part(type, cell, view, find, new HashSet<(ColumnType Type, uint Cell)>());

        /// <summary>
        /// Gets a cell's canonical part of a key: a class's canonical cell; a container of classes' key as its rebuild
        /// would make it (<see cref="IContainerColumnType.CanonicalKey"/>), or its canonical id when it is one of those
        /// the part is <paramref name="within"/>, a container that holds itself; any other cell, an id no container has
        /// among them, as it is.
        /// </summary>
        static string Part(ColumnType type, uint cell, Relations.ContainerView view, Func<uint, uint> find, HashSet<(ColumnType Type, uint Cell)> within)
        {
            if (type.Kind == ColumnKind.Sort)
                return "#" + find(cell).ToString(CultureInfo.InvariantCulture);

            if (IsContainer(type, cell, view) == false)
                return cell.ToString(CultureInfo.InvariantCulture);

            if (within.Add((type, cell)) == false)
                return "@" + find(cell).ToString(CultureInfo.InvariantCulture);

            var key = ((IContainerColumnType)type).CanonicalKey(cell, view, (elementType, elementCell) => Part(elementType, elementCell, view, find, within));
            within.Remove((type, cell));
            return key;
        }

        /// <summary>
        /// Gets whether a cell names a container that holds itself, or one that holds such a container, at any depth
        /// (architecture 2.12, item 6). It has no literal then, so formatting the cell would not end. Each container is
        /// read through <paramref name="view"/>.
        /// </summary>
        /// <param name="type">The cell's column type.</param>
        /// <param name="cell">The cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <returns>Whether it does.</returns>
        public static bool HoldsItself(ColumnType type, uint cell, Relations.ContainerView view) =>
            Meets(type, cell, view, false, new Dictionary<(ColumnType Type, uint Cell), bool>());

        /// <summary>
        /// Gets whether a cell has no CLR value to decode to, which is made after the values it holds: an id no
        /// container has (<see cref="IsContainer"/>), a container that holds itself, or one that holds either, at any
        /// depth. Each container is read through <paramref name="view"/>.
        /// </summary>
        /// <param name="type">The cell's column type.</param>
        /// <param name="cell">The cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <returns>Whether it has none.</returns>
        public static bool HasNoValue(ColumnType type, uint cell, Relations.ContainerView view) =>
            Meets(type, cell, view, true, new Dictionary<(ColumnType Type, uint Cell), bool>());

        /// <summary>
        /// Gets whether the walk of the containers a cell names meets one that it is walking already, which <c>true</c>
        /// in <paramref name="walked"/> tells, or, when <paramref name="missing"/> says so, an id no container has. A
        /// container walked to its end, <c>false</c> in <paramref name="walked"/>, is not walked again.
        /// </summary>
        static bool Meets(ColumnType type, uint cell, Relations.ContainerView view, bool missing, Dictionary<(ColumnType Type, uint Cell), bool> walked)
        {
            if (type.HoldsClasses == false)
                return false;

            if (IsContainer(type, cell, view) == false)
                return missing;

            if (walked.TryAdd((type, cell), true) == false)
                return walked[(type, cell)];

            var elements = new List<(ColumnType Type, uint Cell)>();
            ((IContainerColumnType)type).AppendDistinctElements(cell, view, elements);
            foreach (var (elementType, elementCell) in elements)
                if (Meets(elementType, elementCell, view, missing, walked))
                    return true;

            walked[(type, cell)] = false;
            return false;
        }

    }

}
