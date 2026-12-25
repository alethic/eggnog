using System;

namespace Eggnog
{

    /// <summary>
    /// Accumulates one ruleset's <see cref="RulesetStatistics"/> over a run. A mutable struct, held in place as a value
    /// of <see cref="RunStatistics.Rulesets"/> and updated through a reference to it, so a run allocates no object per
    /// ruleset until its report is built; <c>default</c> is a ruleset without a time.
    /// </summary>
    internal struct RulesetStatisticsBuilder
    {

        TimeSpan searchTime;
        TimeSpan mergeTime;
        TimeSpan rebuildTime;

        /// <summary>
        /// Adds the times of one engine iteration over the ruleset: egglog's <c>union_times</c>
        /// (egglog-reports/src/lib.rs:215-222), for each of the three times.
        /// </summary>
        /// <param name="searchTime">The engine's search-and-apply time in the iteration.</param>
        /// <param name="mergeTime">The engine's merge time in the iteration.</param>
        /// <param name="rebuildTime">The engine's rebuild time in the iteration.</param>
        public void Add(TimeSpan searchTime, TimeSpan mergeTime, TimeSpan rebuildTime)
        {
            this.searchTime += searchTime;
            this.mergeTime += mergeTime;
            this.rebuildTime += rebuildTime;
        }

        /// <summary>
        /// Builds the statistics.
        /// </summary>
        /// <param name="ruleset">The ruleset.</param>
        /// <returns>The statistics.</returns>
        public readonly RulesetStatistics Build(Ruleset ruleset) => new(ruleset, searchTime, mergeTime, rebuildTime);

    }

}
