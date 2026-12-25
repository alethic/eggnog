using System;
using System.Globalization;

namespace Eggnog
{

    /// <summary>
    /// What one rule did during a run, or during one step of it. Immutable.
    /// </summary>
    public sealed class RuleStatistics
    {

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="rule">The rule.</param>
        /// <param name="matches">The engine's match count.</param>
        /// <param name="searchTime">The engine's search-and-apply time for the rule's variants.</param>
        /// <param name="iterationsWithMatches">The iterations in which the rule matched.</param>
        /// <param name="plan">The rule's query plan as the engine reports it; <c>null</c> unless
        /// <see cref="EGraphOptions.RecordPlans"/> is set.</param>
        internal RuleStatistics(Rule rule, long matches, TimeSpan searchTime, int iterationsWithMatches, string? plan)
        {
            Rule = rule;
            Matches = matches;
            SearchTime = searchTime;
            IterationsWithMatches = iterationsWithMatches;
            Plan = plan;
        }

        /// <summary>
        /// Gets the rule.
        /// </summary>
        public Rule Rule { get; }

        /// <summary>
        /// Gets the engine's match count, summed over the run. The count depends on match multiplicity, which differs
        /// between query plans, so it may differ from egglog's.
        /// </summary>
        public long Matches { get; }

        /// <summary>
        /// Gets the engine's search-and-apply time for the rule's variants, summed over the run.
        /// </summary>
        public TimeSpan SearchTime { get; }

        /// <summary>
        /// Gets the number of iterations in which the rule matched.
        /// </summary>
        public int IterationsWithMatches { get; }

        /// <summary>
        /// Gets the rule's query plan as the engine reports it (the plan of its latest variant that ran); <c>null</c>
        /// unless <see cref="EGraphOptions.RecordPlans"/> is set, or when no variant of the rule ran.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Text: a line for each use of a table in the rule's body that has conditions to check before the join, such
        /// as a constant in a column (by the engine's number for it) or that the row is not subsumed, then a line for
        /// each step of the join. A table and a declared variable stand by their names, so a table that the body uses
        /// twice appears twice under one name. The result of a nested call and the left side of a rewrite stand by a
        /// generated label (<c>$Wrap0</c>, <c>$rw0</c>), and a variable without a name, such as a row's timestamp, by
        /// egglog's stand-in (<c>@xVar(2)</c>). A table's columns are the engine's, by number from <c>c0</c>: the keys,
        /// the output, the timestamp, then whether the row is subsumed.
        /// </para>
        /// <para>
        /// When the engine splits the query, the steps come in blocks, and those of the last, <c>result</c>, feed the
        /// head. <c>block 0 msg[x] val[v]</c> keeps the values of <c>v</c> for each <c>x</c>, and a later step reads it
        /// as <c>Mat m0</c>, whose columns number the block's variables: those of <c>msg</c> where the step says
        /// <c>KeyOnly</c>, else those of <c>val</c>. In such a step <c>probe[wx[c1] key[0]]</c> looks up the rows of
        /// <c>wx</c> whose <c>c1</c> is the step's <c>c0</c>.
        /// </para>
        /// <para>
        /// In a step of <see cref="Schedule.RunWith"/> the plan is that of the rule's head over the matches the
        /// scheduler chose, which wait in a table named by a number (<c>$worklist 0</c>).
        /// </para>
        /// </remarks>
        public string? Plan { get; }

        /// <summary>
        /// Renders the statistics: <c>lower uuid: 2 matches in 1 iterations, 0.1 ms</c>.
        /// </summary>
        /// <returns>The rendering.</returns>
        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"{Rule.Name}: {Matches} matches in {IterationsWithMatches} iterations, {SearchTime.TotalMilliseconds:0.###} ms");

    }

}
