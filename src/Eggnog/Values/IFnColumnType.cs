using System;

namespace Eggnog
{

    /// <summary>
    /// A function sort's column type of any arity (<see cref="FnColumnType{TFn}"/>), as <see cref="FnApply"/> reads it
    /// and as a push and a pop of the root capture and put back the types it noted
    /// (<see cref="ValueStore.CaptureTypes"/>).
    /// </summary>
    internal interface IFnColumnType
    {

        /// <summary>
        /// Resolves a value's target for the graph and the type.
        /// </summary>
        /// <param name="target">The table or the primitive.</param>
        /// <returns>The target.</returns>
        /// <exception cref="ArgumentException">The target's signature is not this type's or names a type that is not
        /// registered, or the target is a table defined inside a push level that has been popped.</exception>
        FnTarget Resolve(object target);

        /// <summary>
        /// Gets the column type of the output.
        /// </summary>
        ColumnType Output { get; }

        /// <summary>
        /// Decodes the container of a cell, read through <paramref name="view"/>: the target and the partially applied
        /// arguments' cells.
        /// </summary>
        /// <param name="cell">The cell.</param>
        /// <param name="view">The containers of the scope the cell belongs to.</param>
        /// <returns>The target and the cells.</returns>
        (FnTarget Target, uint[] Arguments) DecodeCells(uint cell, Relations.ContainerView view);

        /// <summary>
        /// Gets whether a function value holds classes: whether one of its partially applied arguments is a class or holds
        /// one.
        /// </summary>
        /// <param name="value">The value.</param>
        /// <returns>Whether it does.</returns>
        /// <exception cref="ArgumentException">The value is a default one; its function's signature is not this type's
        /// or names a type that is not registered; or its function is a table defined inside a push level that has been
        /// popped.</exception>
        bool HoldsClassesIn(object value);

        /// <summary>
        /// Adds the element types noted so far (<see cref="IContainerColumnType.ElementTypes"/>) and the sort's inner
        /// sorts to a push's frame, both read under the type's lock, so the two are one state of the type: published
        /// copy-on-write, both arrays are kept by reference. Called for each function sort the store holds, under the
        /// store's lock (<see cref="ValueStore.CaptureTypes"/>).
        /// </summary>
        /// <param name="frame">The frame being built.</param>
        void CaptureNotedTypes(RootFrame frame);

        /// <summary>
        /// Puts back the element types and the sort's inner sorts a push's frame captured
        /// (<see cref="CaptureNotedTypes"/>), for its pop, both under the type's lock: a type first noted inside the
        /// level goes, whether it was registered there or before the push, and each type noted before the push stays in
        /// its place, as in a copy of the graph taken at the push. Called for each level a pop, or a failed push's
        /// rollback, closes, under the store's lock, once the store's types are put back
        /// (<see cref="ValueStore.RestoreTypes"/>).
        /// </summary>
        /// <param name="partialTypes">The element types the frame captured.</param>
        /// <param name="innerSorts">The sort's inner sorts the frame captured.</param>
        void RestoreNotedTypes(ColumnType[] partialTypes, Relations.Sort[] innerSorts);

    }

}
