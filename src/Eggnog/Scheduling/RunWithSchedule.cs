using System;
using System.Collections.Generic;

namespace Eggnog
{

    /// <summary>
    /// One step of a ruleset under a scheduler (<see cref="Schedule.RunWith"/>): egglog's
    /// <c>step_rules_with_scheduler</c>.
    /// </summary>
    internal sealed class RunWithSchedule : Schedule
    {

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="scheduler">The scheduler.</param>
        /// <param name="ruleset">The ruleset.</param>
        public RunWithSchedule(RuleScheduler scheduler, Ruleset ruleset)
        {
            Scheduler = scheduler;
            Ruleset = ruleset;
        }

        /// <summary>
        /// Gets the scheduler.
        /// </summary>
        public RuleScheduler Scheduler { get; }

        /// <summary>
        /// Gets the ruleset.
        /// </summary>
        public Ruleset Ruleset { get; }

        /// <inheritdoc />
        internal override bool Execute(ScheduleExecutor executor, Scope scope) => executor.RunSchedulerStep(scope, Scheduler, Ruleset);

        /// <inheritdoc />
        internal override void Collect(ISet<Ruleset> rulesets, ICollection<Fact> conditions) => rulesets.Add(Ruleset);

        /// <inheritdoc />
        internal override void CollectSchedulerSteps(ICollection<RunWithSchedule> steps) => steps.Add(this);

        /// <summary>
        /// Checks, before any work, that the step can run in <paramref name="scope"/>: its scheduler is not removed, and
        /// every rule of the ruleset it reaches there can be scheduled, its head using a variable of its body, under a
        /// name no other of them has, since a scheduler tells rules apart by name.
        /// </summary>
        /// <param name="scope">The scope the run starts in.</param>
        /// <exception cref="ArgumentException">The scheduler was removed, a rule cannot be scheduled, or two rules share a
        /// name.</exception>
        internal void Check(Scope scope)
        {
            if (Scheduler.IsRemoved)
                throw new ArgumentException($"Scheduler {Scheduler.Name} was removed.");

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var compiled in ScheduleExecutor.RulesFor([Ruleset], scope))
            {
                if (ScheduledRule.HasFreeVariables(compiled.Program) == false)
                    throw new ArgumentException(ScheduledRule.NoFreeVariables(compiled.Rule));

                // The definitions refuse a taken name (Scope.RefuseTakenNames), so two rules of one name are a child's
                // and a global one that the child's parent did not have when the child was made, or one of them is a
                // callback rule, whose name is a label. egglog's scheduler knows rules by name as well
                // (src/scheduler.rs:198-203) and checks no names. It meets neither pair: a pushed copy gets no rule
                // defined outside it, and each callback rule has a fresh name (src/prelude.rs:496, 598), so it steps
                // both of two callback rules.
                if (names.Add(compiled.Rule.Name) == false)
                    throw new ArgumentException($"Ruleset '{Ruleset.Name}' has two rules named '{compiled.Rule.Name}', which "
                        + $"{Scheduler.Name} cannot tell apart: a scheduler knows rules by name.");
            }
        }

    }

}
