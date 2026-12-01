namespace Eggnog.Tests.Differential
{

    /// <summary>
    /// What a <see cref="ScopedCommand"/> does.
    /// </summary>
    internal enum ScopedCommandKind
    {

        /// <summary>
        /// Creates a child of a frozen scope, with local rules.
        /// </summary>
        Create,

        /// <summary>
        /// Assumes ground facts in a writable scope.
        /// </summary>
        Assume,

        /// <summary>
        /// Saturates a writable scope's rules.
        /// </summary>
        Run,

        /// <summary>
        /// Saturates a writable scope whose parent is frozen, then freezes it.
        /// </summary>
        Freeze,

        /// <summary>
        /// Freezes, without saturating it, a writable scope whose parent is frozen: its rules may not have matched its
        /// newest rows, as egglog's push may copy an e-graph written since its last run.
        /// </summary>
        FreezeAsIs,

        /// <summary>
        /// Saturates every writable scope, then compares every scope's view and every query's answer.
        /// </summary>
        Check,

    }

}
