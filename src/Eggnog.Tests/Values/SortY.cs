namespace Eggnog.Tests.Values
{

    /// <summary>
    /// The e-class sort <c>Y</c> of the port of probe p1w-before.egg (<see cref="UnstableFnTests"/>): the sort of
    /// <c>y0</c>, which a function value of <c>g</c> partially applies.
    /// </summary>
    /// <param name="Id">The class.</param>
    internal readonly record struct SortY(ClassId Id) : ISort<SortY>
    {

        /// <inheritdoc />
        public static SortY FromId(ClassId id) => new(id);

    }

}
