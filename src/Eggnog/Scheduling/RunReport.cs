using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Eggnog
{

    /// <summary>
    /// What a run did: its iterations and changes, why it ended, each rule's statistics and each ruleset's times. It is
    /// egglog's <c>RunReport</c> (egglog-reports/src/lib.rs:113-133). Immutable.
    /// </summary>
    public sealed class RunReport
    {

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="iterations">The engine iterations.</param>
        /// <param name="changed">Whether an iteration changed the scope.</param>
        /// <param name="saturated">Whether the run completed and the last of its iterations that ran rules changed
        /// nothing.</param>
        /// <param name="stopReason">Why the run ended.</param>
        /// <param name="elapsed">The run's wall time.</param>
        /// <param name="rules">Every rule that ran, with its statistics.</param>
        /// <param name="rulesets">Every ruleset that an iteration ran on its own, with its times, in the order they
        /// first ran.</param>
        /// <param name="searchTime">The engine's search-and-apply time.</param>
        /// <param name="mergeTime">The engine's merge time.</param>
        /// <param name="rebuildTime">The engine's rebuild time.</param>
        /// <param name="steps">Every step of the run, with <see cref="RunOptions.RecordSteps"/>; otherwise empty.</param>
        /// <param name="heldBack">Whether a scheduler step held work back.</param>
        internal RunReport(int iterations, bool changed, bool saturated, RunStopReason stopReason, TimeSpan elapsed,
            IReadOnlyDictionary<Rule, RuleStatistics> rules, IReadOnlyDictionary<Ruleset, RulesetStatistics> rulesets,
            TimeSpan searchTime, TimeSpan mergeTime, TimeSpan rebuildTime, IReadOnlyList<RunStep> steps, bool heldBack = false)
        {
            CanStop = changed == false && heldBack == false && stopReason == RunStopReason.Completed;
            Steps = steps;
            Iterations = iterations;
            Changed = changed;
            Saturated = saturated;
            StopReason = stopReason;
            Elapsed = elapsed;
            Rules = rules;
            Rulesets = rulesets;
            SearchTime = searchTime;
            MergeTime = mergeTime;
            RebuildTime = rebuildTime;
        }

        /// <summary>
        /// Gets the number of iterations the run made, a step of <see cref="Schedule.RunWith"/> counting as one.
        /// </summary>
        public int Iterations { get; }

        /// <summary>
        /// Gets whether an iteration of the run changed the scope (the engine's change flags).
        /// </summary>
        public bool Changed { get; }

        /// <summary>
        /// Gets whether the run completed and the last of its iterations that ran rules changed nothing. A scheduler step
        /// with no rule to schedule (<see cref="Schedule.RunWith"/>) counts in <see cref="Iterations"/> but leaves this
        /// as the iteration before it left it.
        /// </summary>
        public bool Saturated { get; }

        /// <summary>
        /// Gets whether another run of the same schedule would have nothing to do: egglog's <c>can_stop</c>. The run ended
        /// on its own (<see cref="RunStopReason.Completed"/>), changed nothing, and no scheduler step of it held work back
        /// (<see cref="Schedule.RunWith"/>, <see cref="IRuleScheduler.CanStop"/>); a host that steps a scheduler run by
        /// run stops on it, as egglog's <c>Repeat</c> does. A run a limit stopped cannot tell.
        /// </summary>
        public bool CanStop { get; }

        /// <summary>
        /// Gets why the run ended.
        /// </summary>
        public RunStopReason StopReason { get; }

        /// <summary>
        /// Gets the run's wall time.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// Gets every rule that ran, with its statistics. Match counts are the engine's and may differ from egglog's.
        /// </summary>
        public IReadOnlyDictionary<Rule, RuleStatistics> Rules { get; }

        /// <summary>
        /// Gets every ruleset that ran, with its times: those of each iteration of the ruleset, and those of the
        /// queries and of the actions of each step of it under a scheduler (<see cref="Schedule.RunWith"/>). One that
        /// had no rule to run is there with zero times, as in egglog's report.
        /// </summary>
        /// <remarks>
        /// An iteration over several rulesets (<see cref="Schedule.Run"/>) counts only in the run's
        /// <see cref="SearchTime"/>, <see cref="MergeTime"/> and <see cref="RebuildTime"/>. egglog runs several
        /// rulesets in one iteration as a combined ruleset (<c>unstable-combined-ruleset</c>) and reports the times
        /// under that one's name; the rulesets of a <c>Run</c> have no such name.
        /// </remarks>
        public IReadOnlyDictionary<Ruleset, RulesetStatistics> Rulesets { get; }

        /// <summary>
        /// Gets the engine's search-and-apply time, summed over the run.
        /// </summary>
        public TimeSpan SearchTime { get; }

        /// <summary>
        /// Gets the engine's merge time, summed over the run.
        /// </summary>
        public TimeSpan MergeTime { get; }

        /// <summary>
        /// Gets the engine's rebuild time, summed over the run.
        /// </summary>
        public TimeSpan RebuildTime { get; }

        /// <summary>
        /// Gets every step of the run, in order, when <see cref="RunOptions.RecordSteps"/> is set; otherwise empty.
        /// </summary>
        public IReadOnlyList<RunStep> Steps { get; }

        /// <summary>
        /// Renders the report as egglog does (its <c>Display</c>, egglog-reports/src/lib.rs:150-200): a line for each
        /// rule, the fastest first, <c>Rule lower uuid: search and apply 0.002s, num matches 2</c>, and then a line for
        /// each of <see cref="Rulesets"/>, <c>Ruleset horn: search 0.003s, merge 0.001s, rebuild 0.000s</c>. The times
        /// are in seconds, and a line feed ends every line.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A rule that the engine left out of every iteration, because it could tell without a search that the rule has
        /// no new match, has no line, as in egglog; <see cref="Rules"/> lists it. egglog's engine does not always leave
        /// out the same rules, so a rule can have a line in one text only, and the numbers of matches may differ. A
        /// line feed in a rule's name shows as a space, and a name of more than 80 characters is cut and ends in
        /// <c>...</c>.
        /// </para>
        /// <para>
        /// Rulesets, and rules of equal time, come in the order they first ran, where egglog's come in the order of its
        /// hash maps. Two rules of one name have a line each, where egglog, which knows a rule by its name, adds them
        /// up in one.
        /// </para>
        /// </remarks>
        /// <returns>The rendering.</returns>
        public override string ToString()
        {
            var text = new StringBuilder();
            foreach (var rule in Rules.Values.Where(r => r.Searched).OrderBy(r => r.SearchTime))
                text.Append(CultureInfo.InvariantCulture, $"Rule {TruncateRuleName(rule.Rule.Name)}: search and apply {Seconds(rule.SearchTime):F3}s, num matches {rule.Matches}\n");

            foreach (var ruleset in Rulesets.Values)
                text.Append(ruleset.ToString()).Append('\n');

            return text.ToString();
        }

        /// <summary>
        /// Gets a time in seconds as Rust's <c>Duration::as_secs_f64</c> computes it, which egglog's text rounds to
        /// three decimals: the whole seconds and the fraction, each as a double, added.
        /// <see cref="TimeSpan.TotalSeconds"/> is one division, whose result can lie on the other side of a half.
        /// </summary>
        /// <param name="time">The time.</param>
        /// <returns>The seconds.</returns>
        internal static double Seconds(TimeSpan time) =>
            time.Ticks / TimeSpan.TicksPerSecond + time.Ticks % TimeSpan.TicksPerSecond / (double)TimeSpan.TicksPerSecond;

        /// <summary>
        /// Gets a rule's name as the text shows it: egglog's <c>truncate_rule_name</c>
        /// (egglog-reports/src/lib.rs:203-213), which keeps 80 bytes and panics when that cuts a character in two. This
        /// keeps 80 characters, or 79 when the 80th is the first half of a surrogate pair.
        /// </summary>
        /// <param name="name">The rule's name.</param>
        /// <returns>The name as shown.</returns>
        static string TruncateRuleName(string name)
        {
            name = name.Replace('\n', ' ');
            return name.Length <= 80 ? name : string.Concat(name.AsSpan(0, char.IsSurrogatePair(name, 79) ? 79 : 80), "...");
        }

    }

}
