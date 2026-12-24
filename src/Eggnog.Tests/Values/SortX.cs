namespace Eggnog.Tests.Values
{

    /// <summary>
    /// The e-class sort <c>X</c> of the port of probe p1w-before.egg (<see cref="UnstableFnTests"/>): the sort of
    /// <c>c1</c> and <c>c2</c>, two terms of equal cost that an extraction picks between.
    /// </summary>
    /// <param name="Id">The class.</param>
    internal readonly record struct SortX(ClassId Id) : ISort<SortX>
    {

        /// <inheritdoc />
        public static SortX FromId(ClassId id) => new(id);

    }

}
