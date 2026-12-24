namespace Eggnog.Tests.Values
{

    /// <summary>
    /// The e-class sort <c>Z</c> of the port of probe p1w-before.egg (<see cref="UnstableFnTests"/>): the sort of
    /// <c>wrapF</c>, which wraps the function value the port extracts.
    /// </summary>
    /// <param name="Id">The class.</param>
    internal readonly record struct SortZ(ClassId Id) : ISort<SortZ>
    {

        /// <inheritdoc />
        public static SortZ FromId(ClassId id) => new(id);

    }

}
