using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Eggnog
{

    /// <summary>
    /// Runs one <see cref="Scope.Run(Schedule, RunOptions, CancellationToken)"/>: chooses the rules of each iteration,
    /// checks cancellation and limits before each iteration, runs it, records its step, and accumulates the report.
    /// </summary>
    internal sealed partial class ScheduleExecutor
    {

        readonly CancellationToken cancellationToken;
        readonly bool wantsSteps;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="top">The scope the run was called on.</param>
        /// <param name="options">The run's options.</param>
        /// <param name="cancellationToken">The run's cancellation token.</param>
        public ScheduleExecutor(Scope top, RunOptions options, CancellationToken cancellationToken)
        {
            Top = top;
            Options = options;
            this.cancellationToken = cancellationToken;
            wantsSteps = options.RecordSteps || options.Observer is not null;
            if (options.RecordSteps)
                Statistics.Steps = new List<RunStep>();

            Clock = Stopwatch.StartNew();
        }

        /// <summary>
        /// Gets the run's clock, started with the executor: <see cref="RunOptions.TimeLimit"/> and
        /// <see cref="RunReport.Elapsed"/> read it.
        /// </summary>
        public Stopwatch Clock { get; }

        /// <summary>
        /// Gets whether the run observer threw: its exception propagates out of the run without faulting the scope, even a
        /// <see cref="RuleEvaluationException"/> it threw itself.
        /// </summary>
        public bool ObserverFailed { get; private set; }

        /// <summary>
        /// Gets whether an iteration of the run's own scope failed as egglog's run fails (<see cref="FailRun"/>): its
        /// exception propagates out of the run without faulting the scope.
        /// </summary>
        public bool RunFailed { get; private set; }

        /// <summary>
        /// Gets the scope the run was called on.
        /// </summary>
        public Scope Top { get; }

        /// <summary>
        /// Gets the run's options.
        /// </summary>
        public RunOptions Options { get; }

        /// <summary>
        /// Gets what the run has done so far.
        /// </summary>
        public RunStatistics Statistics { get; } = new();

        /// <summary>
        /// Gets the rules of an iteration in <paramref name="scope"/>: the rulesets' global rules (snapshots, in definition
        /// order), then the local rules belonging to those rulesets of each scope from the root down to
        /// <paramref name="scope"/>, deduplicated by reference. Recomputed for every iteration, so rules defined
        /// meanwhile, on any thread, join the next one. A single ruleset on a path without local rules returns its
        /// snapshot, allocation-free.
        /// </summary>
        /// <remarks>
        /// The local rules are read from the nearest scope with local rules up, since the scopes below it have none.
        /// O(rules + depth).
        /// </remarks>
        /// <param name="rulesets">The rulesets of the step.</param>
        /// <param name="scope">The scope the iteration runs in.</param>
        /// <returns>The rules; callers must not modify the list.</returns>
        public static IReadOnlyList<CompiledRule> RulesFor(IReadOnlyList<Ruleset> rulesets, Scope scope)
        {
            Scope? anchor = null;
            for (var up = scope; up is not null && anchor is null; up = up.Parent)
                if (up.LocalCompiled.Length > 0)
                    anchor = up;

            if (rulesets.Count == 1 && anchor is null)
                return rulesets[0].Compiled;

            var seen = new HashSet<CompiledRule>(ReferenceEqualityComparer.Instance);
            var rules = new List<CompiledRule>();
            for (var r = 0; r < rulesets.Count; r++)
                foreach (var rule in rulesets[r].Compiled)
                    if (seen.Add(rule))
                        rules.Add(rule);

            if (anchor is not null)
            {
                var path = new List<Scope>();
                for (var up = anchor; up is not null; up = up.Parent)
                    path.Add(up);

                for (var k = path.Count - 1; k >= 0; k--)
                {
                    foreach (var rule in path[k].LocalCompiled)
                    {
                        var member = false;
                        for (var r = 0; r < rulesets.Count; r++)
                            member |= ReferenceEquals(rule.Rule.Ruleset, rulesets[r]);

                        if (member && seen.Add(rule))
                            rules.Add(rule);
                    }
                }
            }

            return rules;
        }

        /// <summary>
        /// Checks, before an iteration, cancellation and then the limits: the iteration limit, the time limit (the
        /// run's clock against <see cref="RunOptions.TimeLimit"/>), and the row limit (the own rows of the top-level
        /// scope against <see cref="RunOptions.RowLimit"/>).
        /// </summary>
        /// <param name="scope">The scope about to iterate.</param>
        /// <exception cref="OperationCanceledException">The run was cancelled.</exception>
        /// <exception cref="ScheduleStopException">A limit was reached.</exception>
        public void BeforeStep(Scope scope)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Statistics.Iterations >= Options.IterationLimit)
                throw new ScheduleStopException(RunStopReason.IterationLimit);

            if (Options.TimeLimit is { } time && Clock.Elapsed > time)
                throw new ScheduleStopException(RunStopReason.TimeLimit);

            if (Options.RowLimit is { } limit && Top.Engine.OwnRowCount > limit)
                throw new ScheduleStopException(RunStopReason.RowLimit);
        }

        /// <summary>
        /// Runs one engine iteration of <paramref name="rules"/> in <paramref name="scope"/>. Without a rule to run
        /// there is none, and <paramref name="ruleset"/> gets zero times, as an empty ruleset does in egglog's report.
        /// </summary>
        /// <param name="scope">The scope.</param>
        /// <param name="ruleset">Their ruleset; <c>null</c> when the schedule names several, or none.</param>
        /// <param name="rules">The rules.</param>
        /// <returns>Whether the iteration changed the scope (its rules' writes or the rebuild).</returns>
        /// <exception cref="RuleEvaluationException">An evaluation failure, which leaves the scope usable
        /// (<see cref="FailRun"/>).</exception>
        public bool RunIteration(Scope scope, Ruleset? ruleset, IReadOnlyList<CompiledRule> rules)
        {
            BeforeStep(scope);
            rules = Permitted(scope, rules);
            if (rules.Count == 0)
            {
                AccountTimes(ruleset, Relations.RuleSetReport.Empty, TimeSpan.Zero);
                return false;
            }

            var engine = scope.Engine;
            engine.EnsureClean();
            var started = Stopwatch.GetTimestamp();
            var lowered = engine.PrepareRules(rules, Options.SemiNaive);
            var ids = new Relations.EGraphRuleId[lowered.Length];
            for (var i = 0; i < ids.Length; i++)
                ids[i] = lowered[i].Id;

            scope.Runtime.TakeFailure();
            EngineIteration iteration;
            try
            {
                iteration = engine.RunRules(ids);
            }
            catch (Relations.PanicException panic)
            {
                throw FailRun(scope, panic);
            }

            return Account(scope, ruleset, lowered, iteration, Stopwatch.GetElapsedTime(started));
        }

        /// <summary>
        /// Fails an iteration that recorded a failure, a primitive's or a merge's, which stopped its join and which the
        /// engine merged and rebuilt before it threw, with its rules' progress committed: as egglog's failed run, which
        /// keeps what the matches it reached wrote and after which the e-graph goes on (<c>(fail (run 1))</c>), the scope
        /// the run was called on stays usable.
        /// </summary>
        /// <param name="scope">The scope the iteration ran in.</param>
        /// <param name="panic">The engine's panic.</param>
        /// <returns>The exception, to throw.</returns>
        RuleEvaluationException FailRun(Scope scope, Relations.PanicException panic)
        {
            RunFailed = true;
            return scope.FailWith(panic);
        }

        /// <summary>
        /// Accounts for one iteration in <paramref name="scope"/>: counts it, adds each variant's matches and time to its
        /// rule's statistics (a variant of no rule adds only time), sums the engine times (<see cref="AccountTimes"/>),
        /// and records the step.
        /// </summary>
        /// <param name="scope">The scope the iteration ran in.</param>
        /// <param name="ruleset">The ruleset it ran; <c>null</c> when it ran several.</param>
        /// <param name="lowered">The variants the iteration ran.</param>
        /// <param name="iteration">What the engine did.</param>
        /// <param name="elapsed">The iteration's wall time.</param>
        /// <returns>Whether the iteration changed the scope (its rules' writes or the rebuild).</returns>
        bool Account(Scope scope, Ruleset? ruleset, LoweredRule[] lowered, EngineIteration iteration, TimeSpan elapsed)
        {
            Statistics.Iterations++;
            var report = iteration.Report;
            List<RuleStatistics>? matched = wantsSteps ? new List<RuleStatistics>() : null;
            var statistics = Statistics.Rules;
            if (statistics.Count == 0)
                statistics.EnsureCapacity(lowered.Length);

            // A variant the engine reports nothing for (every variant of an idle rule) adds no matches, no time and no
            // plan: it only enters the run's statistics. The others are looked up once, by description.
            var reports = report.RuleReports;
            foreach (var variant in lowered)
            {
                if (variant.Rule is not { } rule)
                    continue;

                ref var builder = ref CollectionsMarshal.GetValueRefOrAddDefault(statistics, rule, out _);
                if (reports.Count == 0 || reports.TryGetValue(variant.Description, out var variantReports) == false)
                    continue;

                var (matches, searchTime, plan) = Sum(variantReports);
                builder.Add(matches, searchTime, plan);
                if (matched is not null && matches > 0)
                    matched.Add(new RuleStatistics(rule, matches, searchTime, 1, plan));
            }

            AccountTimes(ruleset, report, iteration.RebuildTime);
            var changed = iteration.Changed || iteration.RebuildChanged;
            Statistics.LastTopStepChanged = changed;
            Statistics.TopChanged |= changed;
            RecordStep(RunStepKind.Iteration, scope, changed, elapsed, matched);
            return changed;
        }

        /// <summary>
        /// Adds the times of one engine iteration to the run's and to those of the ruleset it ran: egglog makes the
        /// iteration's report under the ruleset's name (<c>singleton</c>, egglog-reports/src/lib.rs:230-253) and unites
        /// it with the run's (<c>union</c>, 260-281).
        /// </summary>
        /// <param name="ruleset">The ruleset; <c>null</c> when the schedule names several, or none: egglog runs several
        /// as a combined ruleset and reports them under its name, which a schedule does not have, so they count only in
        /// the run's times.</param>
        /// <param name="report">The engine's report, <see cref="Relations.RuleSetReport.Empty"/> when there was no rule
        /// to run.</param>
        /// <param name="rebuildTime">The time the rebuild took.</param>
        void AccountTimes(Ruleset? ruleset, Relations.RuleSetReport report, TimeSpan rebuildTime)
        {
            Statistics.SearchTime += report.SearchAndApplyTime;
            Statistics.MergeTime += report.MergeTime;
            Statistics.RebuildTime += rebuildTime;
            if (ruleset is not null)
                CollectionsMarshal.GetValueRefOrAddDefault(Statistics.Rulesets, ruleset, out _).Add(report.SearchAndApplyTime, report.MergeTime, rebuildTime);
        }

        /// <summary>
        /// Leaves out of an iteration the rules that may not run in <paramref name="scope"/>: one that writes a
        /// function whose merge is not a lattice below the root. <c>Run</c> refuses such a rule before any work when
        /// the schedule reaches it at the start; one defined on another thread during the run cannot be refused then,
        /// and failing the run half-way would leave its earlier iterations' writes behind and lose its report, so it
        /// takes part only in the iterations where it may run. Returns <paramref name="rules"/> itself,
        /// allocation-free, when every rule may run.
        /// </summary>
        /// <param name="scope">The scope the iteration runs in.</param>
        /// <param name="rules">The iteration's rules.</param>
        /// <returns>The rules that may run in <paramref name="scope"/>.</returns>
        static IReadOnlyList<CompiledRule> Permitted(Scope scope, IReadOnlyList<CompiledRule> rules)
        {
            List<CompiledRule>? kept = null;
            for (var i = 0; i < rules.Count; i++)
            {
                var program = rules[i].Program;
                var refused = program.RootOnlyWrite is not null && scope.IsRoot == false;
                if (refused)
                {
                    if (kept is null)
                    {
                        kept = new List<CompiledRule>(rules.Count);
                        for (var j = 0; j < i; j++)
                            kept.Add(rules[j]);
                    }
                }
                else
                {
                    kept?.Add(rules[i]);
                }
            }

            return kept ?? rules;
        }

        /// <summary>
        /// Records a step: keeps it with <see cref="RunOptions.RecordSteps"/>, and hands it to
        /// <see cref="RunOptions.Observer"/> on the run's thread, with the scope's guard marked so that the observer may
        /// read the run's scopes and nothing else. Every step takes an index, recorded or not.
        /// </summary>
        /// <param name="kind">What the step was.</param>
        /// <param name="scope">The scope it ran in.</param>
        /// <param name="changed">Whether it changed the scope.</param>
        /// <param name="elapsed">How long it took.</param>
        /// <param name="rules">For an iteration, the rules that matched in it; <c>null</c> when no step is wanted.</param>
        public void RecordStep(RunStepKind kind, Scope scope, bool changed, TimeSpan elapsed, IReadOnlyList<RuleStatistics>? rules)
        {
            var index = Statistics.StepCount++;
            if (wantsSteps == false)
                return;

            var step = new RunStep(kind, scope, index, changed, elapsed, rules ?? Array.Empty<RuleStatistics>());
            Statistics.Steps?.Add(step);
            if (Options.Observer is not { } observer)
                return;

            var guard = scope.Guard;
            var outer = guard.InObserver;
            guard.InObserver = true;
            try
            {
                observer(step);
            }
            catch
            {
                ObserverFailed = true;
                throw;
            }
            finally
            {
                guard.InObserver = outer;
            }
        }

        /// <summary>
        /// Builds the run's report.
        /// </summary>
        /// <param name="reason">Why the run ended.</param>
        /// <param name="clock">The run's stopwatch.</param>
        /// <returns>The report.</returns>
        public RunReport Complete(RunStopReason reason, Stopwatch clock)
        {
            var rules = new Dictionary<Rule, RuleStatistics>(Statistics.Rules.Count, ReferenceEqualityComparer.Instance);
            foreach (var (rule, builder) in Statistics.Rules)
                rules.Add(rule, builder.Build(rule));

            var rulesets = new Dictionary<Ruleset, RulesetStatistics>(Statistics.Rulesets.Count, ReferenceEqualityComparer.Instance);
            foreach (var (ruleset, builder) in Statistics.Rulesets)
                rulesets.Add(ruleset, builder.Build(ruleset));

            var saturated = reason == RunStopReason.Completed && Statistics.LastTopStepChanged == false;
            IReadOnlyList<RunStep> steps = Statistics.Steps is { } recorded ? recorded.AsReadOnly() : Array.Empty<RunStep>();
            return new RunReport(Statistics.Iterations, Statistics.TopChanged, saturated, reason, clock.Elapsed,
                new ReadOnlyDictionary<Rule, RuleStatistics>(rules), new ReadOnlyDictionary<Ruleset, RulesetStatistics>(rulesets),
                Statistics.SearchTime, Statistics.MergeTime, Statistics.RebuildTime, steps, Statistics.HeldBack);
        }

        /// <summary>
        /// Sums a variant's reports from an iteration: its matches and its search and apply time over every instance
        /// of it the iteration ran, and the first plan they carry, which the engine records only at its plan level
        /// (<see cref="EGraphOptions.RecordPlans"/>).
        /// </summary>
        static (long Matches, TimeSpan SearchTime, string? Plan) Sum(List<Relations.RuleReport> reports)
        {
            long matches = 0;
            var searchTime = TimeSpan.Zero;
            string? plan = null;
            foreach (var report in reports)
            {
                matches += report.NumMatches;
                searchTime += report.SearchAndApplyTime;
                plan ??= report.Plan;
            }

            return (matches, searchTime, plan);
        }

    }

}
