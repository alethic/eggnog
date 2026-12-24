namespace Eggnog.Tests.Values
{

    /// <summary>
    /// The e-class sort <c>E</c> of the port of probe p1w-before.egg (<see cref="UnstableFnTests"/>): the output of the
    /// constructors <c>g</c> and <c>h</c>, which its function values apply.
    /// </summary>
    /// <param name="Id">The class.</param>
    internal readonly record struct SortE(ClassId Id) : ISort<SortE>
    {

        /// <inheritdoc />
        public static SortE FromId(ClassId id) => new(id);

    }

}
