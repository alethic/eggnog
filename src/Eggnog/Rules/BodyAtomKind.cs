namespace Eggnog
{

    /// <summary>
    /// What an atom of a body states (<see cref="BodyAtom"/>).
    /// </summary>
    internal enum BodyAtomKind
    {

        /// <summary>
        /// A row of a table: a relation's fact, or a function's or a constructor's application.
        /// </summary>
        Row,

        /// <summary>
        /// A primitive's call and its result.
        /// </summary>
        Compute,

        /// <summary>
        /// A boolean primitive's call that keeps the match where it returns <c>true</c>.
        /// </summary>
        Filter,

        /// <summary>
        /// Two terms that differ: egglog's <c>!=</c>.
        /// </summary>
        NotEqual,

        /// <summary>
        /// A constant that egglog writes as a call: a class the caller holds, which is a global there, or a container,
        /// a <c>BigInt</c> or a <c>BigRat</c> (<see cref="LiteralOrder.Parts"/>); and each call inside such a constant.
        /// </summary>
        Constant,

        /// <summary>
        /// Two terms that are one: egglog's <c>Eq</c>, which its <c>canonicalize</c> replaces.
        /// </summary>
        Equality,

        /// <summary>
        /// Two literals an equality leaves that differ: egglog's <c>value-eq</c>, which no match passes.
        /// </summary>
        Equal,

    }

}
