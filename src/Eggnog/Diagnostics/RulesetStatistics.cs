using System;
using System.Globalization;

namespace Eggnog
{

    /// <summary>
    /// The engine's times for one ruleset during a run: egglog's <c>search_and_apply_time_per_ruleset</c>,
    /// <c>merge_time_per_ruleset</c> and <c>rebuild_time_per_ruleset</c> (egglog-reports/src/lib.rs:130-132).
    /// Immutable.
    /// </summary>
    public sealed class RulesetStatistics
    {

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="ruleset">The ruleset.</param>
        /// <param name="searchTime">The engine's search-and-apply time in the ruleset's iterations.</param>
        /// <param name="mergeTime">The engine's merge time in them.</param>
        /// <param name="rebuildTime">The engine's rebuild time in them.</param>
        internal RulesetStatistics(Ruleset ruleset, TimeSpan searchTime, TimeSpan mergeTime, TimeSpan rebuildTime)
        {
            Ruleset = ruleset;
            SearchTime = searchTime;
            MergeTime = mergeTime;
            RebuildTime = rebuildTime;
        }

        /// <summary>
        /// Gets the ruleset.
        /// </summary>
        public Ruleset Ruleset { get; }

        /// <summary>
        /// Gets the engine's search-and-apply time in the ruleset's iterations, summed over the run.
        /// </summary>
        public TimeSpan SearchTime { get; }

        /// <summary>
        /// Gets the engine's merge time in the ruleset's iterations, summed over the run.
        /// </summary>
        public TimeSpan MergeTime { get; }

        /// <summary>
        /// Gets the engine's rebuild time in the ruleset's iterations, summed over the run.
        /// </summary>
        public TimeSpan RebuildTime { get; }

        /// <summary>
        /// Renders the statistics as egglog's line for a ruleset (egglog-reports/src/lib.rs:192-195), without its line
        /// feed: <c>Ruleset horn: search 0.003s, merge 0.001s, rebuild 0.000s</c>.
        /// </summary>
        /// <returns>The rendering.</returns>
        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"Ruleset {Ruleset.Name}: search {RunReport.Seconds(SearchTime):F3}s, merge {RunReport.Seconds(MergeTime):F3}s, rebuild {RunReport.Seconds(RebuildTime):F3}s");

    }

}
