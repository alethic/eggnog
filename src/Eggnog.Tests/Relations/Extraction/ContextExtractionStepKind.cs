namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// What a <see cref="ContextExtractionStep"/> does.
    /// </summary>
    enum ContextExtractionStepKind
    {

        /// <summary>
        /// Makes a term.
        /// </summary>
        Make,

        /// <summary>
        /// Unions two terms.
        /// </summary>
        Union,

        /// <summary>
        /// Saturates the rules.
        /// </summary>
        Saturate,

        /// <summary>
        /// Freezes the step's level and creates the next level's context under it.
        /// </summary>
        Child,

    }

}
