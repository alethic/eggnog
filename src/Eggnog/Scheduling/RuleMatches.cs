using System;
using System.Collections.Generic;

namespace Eggnog
{

    /// <summary>
    /// A rule's matches in a step of <see cref="Schedule.RunWith"/>, for its <see cref="IRuleScheduler"/> to choose from:
    /// egglog's <c>Matches</c>. A match holds the value of each variable and class constant that the rule's head uses,
    /// and of each term that the rule's body equates with another or states twice, unless that is a literal; a class as
    /// its canonical member in the scope that steps. The head fires once for the equal matches among those chosen; the
    /// matches the scheduler does not choose wait for the next step. Valid only during <see
    /// cref="IRuleScheduler.FilterMatches"/>.
    /// </summary>
    public sealed class RuleMatches
    {

        readonly uint[] cells;
        readonly MatchColumns columns;
        readonly Scope scope;
        readonly List<int> chosen = new();

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="cells">The matches' cells, one tuple after another.</param>
        /// <param name="count">The number of matches.</param>
        /// <param name="columns">The columns of a tuple.</param>
        /// <param name="scope">The scope that steps, which decodes a class.</param>
        internal RuleMatches(uint[] cells, int count, MatchColumns columns, Scope scope)
        {
            this.cells = cells;
            this.columns = columns;
            this.scope = scope;
            Count = count;
        }

        /// <summary>
        /// Gets the number of matches: egglog's <c>match_size</c>.
        /// </summary>
        public int Count { get; }

        /// <summary>
        /// Gets a name for each value of a match, in their order there: the first of the rule's variables that has the
        /// value, or else a label made of what computes it, such as <c>$Mul0</c>. Labels may repeat. egglog keeps a
        /// match's names private too (src/scheduler.rs:40-52).
        /// </summary>
        internal IReadOnlyList<string> Variables => columns.Names;

        /// <summary>
        /// Gets the number of values in a match: egglog's <c>tuple_len</c>.
        /// </summary>
        public int TupleLength => columns.Names.Count;

        /// <summary>
        /// Gets a match: egglog's <c>get_match</c>.
        /// </summary>
        /// <param name="index">The match's index, from 0 to <see cref="Count"/> less 1.</param>
        /// <returns>The match.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is out of range.</exception>
        public RuleMatch this[int index]
        {
            get
            {
                CheckIndex(index);
                return new RuleMatch(this, index);
            }
        }

        /// <summary>
        /// Chooses a match to fire in this step: egglog's <c>choose</c>. Choosing one twice fires it once.
        /// </summary>
        /// <param name="index">The match's index.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is out of range.</exception>
        public void Choose(int index)
        {
            CheckIndex(index);
            chosen.Add(index);
        }

        /// <summary>
        /// Chooses every match: egglog's <c>choose_all</c>.
        /// </summary>
        public void ChooseAll() => AllChosen = true;

        /// <summary>
        /// Gets whether every match is chosen.
        /// </summary>
        internal bool AllChosen { get; private set; }

        /// <summary>
        /// Gets the indexes chosen one by one, in the order chosen, with repeats.
        /// </summary>
        internal List<int> Chosen => chosen;

        /// <summary>
        /// Gets the value of variable <paramref name="variable"/> in match <paramref name="index"/>.
        /// </summary>
        /// <exception cref="ArgumentException">The match has no value for the name.</exception>
        internal object Get(int index, string variable)
        {
            ArgumentNullException.ThrowIfNull(variable);
            return columns.Find(variable, cells.AsSpan(index * TupleLength, TupleLength), scope) ?? throw new ArgumentException(
                $"A match has no value for '{variable}'; its columns are {string.Join(", ", Variables)}.", nameof(variable));
        }

        /// <summary>
        /// Checks a match's index.
        /// </summary>
        void CheckIndex(int index)
        {
            if ((uint)index >= (uint)Count)
                throw new ArgumentOutOfRangeException(nameof(index), index, $"There are {Count} matches.");
        }

    }

}
