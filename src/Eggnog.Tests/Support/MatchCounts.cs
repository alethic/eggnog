namespace Eggnog.Tests.Support
{

    /// <summary>
    /// How often one rule of a <see cref="FiringTheory"/> fires, plain and under a scheduler that fires every match.
    /// </summary>
    /// <param name="Plain">How often the rule fires in one plain run.</param>
    /// <param name="Columns">The columns of a match offered to the scheduler: egglog's <c>tuple_len</c>; 0 when none
    /// was offered.</param>
    /// <param name="Offered">The matches offered to the scheduler: egglog's <c>match_size</c>.</param>
    /// <param name="Scheduled">How often the rule fires in the scheduler's step; <c>null</c> when the rule cannot be
    /// scheduled.</param>
    internal readonly record struct MatchCounts(long Plain, int Columns, int Offered, long? Scheduled);

}
