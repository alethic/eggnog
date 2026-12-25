using System;

namespace Eggnog
{

    /// <summary>
    /// One of a rule's matches (<see cref="RuleMatches"/>): egglog's <c>Match</c>, a tuple of values that the names of
    /// the rule's variables find. Valid only during <see cref="IRuleScheduler.FilterMatches"/>.
    /// </summary>
    public readonly struct RuleMatch
    {

        readonly RuleMatches matches;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="matches">The matches it is one of.</param>
        /// <param name="index">Its index.</param>
        internal RuleMatch(RuleMatches matches, int index)
        {
            this.matches = matches;
            Index = index;
        }

        /// <summary>
        /// Gets the match's index among the rule's matches, which <see cref="RuleMatches.Choose"/> takes.
        /// </summary>
        public int Index { get; }

        /// <summary>
        /// Gets the value of a variable: egglog's <c>get_value</c>. A class is a sort value of the scope that steps.
        /// </summary>
        /// <remarks>
        /// Every variable of the rule that has a value in the match has it by its name: one that the head uses, one
        /// that the body equates with another term, and one that it equates with a literal. egglog's panics on a
        /// variable that its lowering replaced by what it is equated with, though its documentation promises the
        /// variable's value: a defect of egglog's that is fixed here.
        /// </remarks>
        /// <param name="variable">The variable's name.</param>
        /// <returns>The value.</returns>
        /// <exception cref="ArgumentException">The match has no value for the name.</exception>
        /// <exception cref="InvalidOperationException">The match is <c>default</c>.</exception>
        public object Get(string variable) =>
            (matches ?? throw new InvalidOperationException("A default RuleMatch has no values.")).Get(Index, variable);

        /// <summary>
        /// Gets the value of a variable as <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">The variable's type.</typeparam>
        /// <param name="variable">The variable's name.</param>
        /// <returns>The value.</returns>
        /// <exception cref="ArgumentException">The match has no value for the name.</exception>
        /// <exception cref="InvalidCastException">The variable is not a <typeparamref name="T"/>.</exception>
        /// <exception cref="InvalidOperationException">The match is <c>default</c>.</exception>
        public T Get<T>(string variable) => (T)Get(variable);

    }

}
