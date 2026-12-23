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
        /// Checks, before any work, that the step can run in <paramref name="scope"/>: its scheduler was not added
        /// inside a push level that has been popped and is not removed, and every rule of the ruleset it reaches there
        /// can be scheduled, its head using a variable of its body, under a name no other of them has, since a
        /// scheduler tells rules apart by name. Each refusal names <c>schedule</c>, the parameter of
        /// <see cref="Scope.Run(Schedule, RunOptions, System.Threading.CancellationToken)"/> that holds the step, as
        /// Run's own refusals of the schedule do.
        /// </summary>
        /// <param name="scope">The scope the run starts in.</param>
        /// <exception cref="ArgumentException">The scheduler was added inside a push level that has been popped or was
        /// removed, a rule cannot be scheduled, or two rules share a name.</exception>
        internal void Check(Scope scope)
        {
            // Before the removal test, which a popped scheduler also fails (RuleScheduler.IsRemoved).
            if (PoppedHandles.IsPopped(Scheduler))
                throw new ArgumentException(PoppedHandles.Message(Scheduler), "schedule");

            if (Scheduler.IsRemoved)
                throw new ArgumentException($"Scheduler {Scheduler.Name} was removed.", "schedule");

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var compiled in ScheduleExecutor.RulesFor([Ruleset], scope))
            {
                if (ScheduledRule.HasFreeVariables(compiled.Program) == false)
                    throw new ArgumentException(ScheduledRule.NoFreeVariables(compiled.Rule), "schedule");

                if (names.Add(compiled.Rule.Name) == false)
                    throw new ArgumentException($"Ruleset '{Ruleset.Name}' has two rules named '{compiled.Rule.Name}', which "
                        + $"{Scheduler.Name} cannot tell apart: a scheduler knows rules by name, and egglog at 5e655cae refuses the "
                        + "second.", "schedule");
            }
        }

    }

}
