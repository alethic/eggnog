using System;
using System.Collections.Generic;
using System.Globalization;

namespace Eggnog
{

    /// <summary>
    /// A scheduler added to a graph (<see cref="EGraph.AddScheduler"/>): egglog's <c>SchedulerId</c>, which
    /// <see cref="Schedule.RunWith"/> steps rulesets with. Renders as <c>scheduler0</c>, <c>scheduler1</c>, …, numbered
    /// in the order added; a pop of the root (<see cref="EGraph.Pop"/>) gives out again the numbers of the schedulers
    /// added inside its level, as egglog's pop does, so a scheduler added after a pop may render the name of one that
    /// went with the level.
    /// </summary>
    public sealed class RuleScheduler
    {

        Dictionary<CompiledRule, ScheduledRule> rules = new(ReferenceEqualityComparer.Instance);
        volatile bool removed;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="graph">The graph.</param>
        /// <param name="prototype">The scheduler each scope steps a clone of.</param>
        /// <param name="id">Its number in the graph.</param>
        /// <param name="level">The root's innermost open push level (<see cref="Scope.CurrentLevel"/>).</param>
        internal RuleScheduler(EGraph graph, IRuleScheduler prototype, int id, PushLevel? level)
        {
            Graph = graph;
            Prototype = prototype;
            Name = "scheduler" + id.ToString(CultureInfo.InvariantCulture);
            Level = level;
        }

        /// <summary>
        /// Gets the graph the scheduler was added to.
        /// </summary>
        public EGraph Graph { get; }

        /// <summary>
        /// Gets the scheduler as added: the prototype each scope that steps clones, never called itself.
        /// </summary>
        public IRuleScheduler Prototype { get; }

        /// <summary>
        /// Gets the name it renders as: <c>scheduler</c> and its number in the graph, given in the order added. A pop
        /// of the root (<see cref="EGraph.Pop"/>) gives out again the numbers of the schedulers added inside its level,
        /// so a scheduler added after the pop may have the name of one that went with the level.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets whether it was removed (<see cref="EGraph.RemoveScheduler"/>), or was added inside a push level that
        /// has been popped; a run that would step it is refused. A scheduler removed while a push level that holds it
        /// is open is not removed after that level's pop (<see cref="EGraph.Pop"/>), which brings it back.
        /// </summary>
        public bool IsRemoved => removed || PoppedHandles.IsPopped(this);

        /// <inheritdoc />
        public override string ToString() => Name;

        /// <summary>
        /// Gets the push level the scheduler was added in: the root's innermost open level when it was added
        /// (<see cref="Scope.CurrentLevel"/>); <c>null</c> when the root held none.
        /// </summary>
        internal PushLevel? Level { get; }

        /// <summary>
        /// Gets whether the scheduler was removed (<see cref="Remove"/>), which gave its rules' variants up to the
        /// graph's deferred frees (<see cref="DeferredFree"/>): the removal's flag alone, which <see cref="IsRemoved"/>
        /// reads with the push level the scheduler was added in. One volatile read.
        /// </summary>
        internal bool WasRemoved => removed;

        /// <summary>
        /// Gets the number of rules it has scheduled forms of, for tests.
        /// </summary>
        internal int ScheduledRuleCount
        {
            get
            {
                lock (Graph.DefinitionLock)
                    return rules.Count;
            }
        }

        /// <summary>
        /// Gets the scheduled form of a rule, building it at its first step: its query and action rules and its worklist.
        /// </summary>
        /// <param name="compiled">The rule.</param>
        /// <returns>The scheduled rule.</returns>
        /// <exception cref="ArgumentException">The head uses no variable of the body.</exception>
        /// <exception cref="InvalidOperationException">The scheduler was added inside a push level that has been popped
        /// or was removed, or another thread is using the writable root.</exception>
        internal ScheduledRule Schedule(CompiledRule compiled)
        {
            lock (Graph.DefinitionLock)
            {
                if (PoppedHandles.IsPopped(this))
                    throw new InvalidOperationException(PoppedHandles.Message(this));

                if (removed)
                    throw new InvalidOperationException($"Scheduler {Name} was removed.");

                if (rules.TryGetValue(compiled, out var scheduled))
                    return scheduled;

                scheduled = ScheduledRule.Create(Graph, this, compiled, Graph.NextSchedulerSlot());
                rules.Add(compiled, scheduled);
                return scheduled;
            }
        }

        /// <summary>
        /// Gets the default variants of the scheduled rules, for a freeze to plan. Called under the graph's definition
        /// lock.
        /// </summary>
        /// <param name="add">Receives each variant.</param>
        internal void AddPlanRules(Action<LoweredRule?> add)
        {
            foreach (var scheduled in rules.Values)
            {
                add(scheduled.Query.Default);
                add(scheduled.Action.Default);
            }
        }

        /// <summary>
        /// Frees the scheduled form of a local rule whose scope was released: no scope can step it again. Its worklist goes
        /// back to the graph for another rule of the same columns. Called under the graph's definition lock.
        /// </summary>
        /// <param name="compiled">The rule.</param>
        internal void Forget(CompiledRule compiled)
        {
            if (rules.Remove(compiled, out var scheduled))
                Release(scheduled, deferred: false);
        }

        /// <summary>
        /// Marks the scheduler removed, then gives its rules' variants to the graph's deferred frees, published, which
        /// its next drain frees while the scheduler stays removed (<see cref="DeferredFree"/>); their worklists go back
        /// to the graph. Called under the graph's definition lock.
        /// </summary>
        /// <returns>Whether it was not removed before.</returns>
        internal bool Remove()
        {
            if (removed)
                return false;

            removed = true;
            foreach (var scheduled in rules.Values)
                Release(scheduled, deferred: true);

            rules.Clear();
            return true;
        }

        /// <summary>
        /// Captures the scheduled rules for a push's frame: a copy of the map, which a removal clears in place, and the
        /// worklist flag of each scheduled rule (<see cref="ScheduledRule.WorklistMayHoldRows"/>). The scheduler is in
        /// the graph's list, which a removal leaves, so it is not removed. Called under the graph's definition lock and
        /// the root's guard.
        /// </summary>
        /// <param name="frame">The frame being built.</param>
        internal void CaptureRules(RootFrame frame)
        {
            frame.SchedulerRules.Add((this, new Dictionary<CompiledRule, ScheduledRule>(rules, ReferenceEqualityComparer.Instance)));
            foreach (var scheduled in rules.Values)
                frame.WorklistFlags.Add((scheduled, scheduled.WorklistMayHoldRows));
        }

        /// <summary>
        /// Puts back the scheduled rules a push's frame captured (<see cref="CaptureRules"/>), for its pop: the frame's
        /// copy is installed as the live map, and the scheduler is not removed, whether or not it was removed inside
        /// the level; an entry its removal queued that is still queued then frees nothing
        /// (<see cref="DeferredFree.OwnerFreedNow"/>). Called under the graph's definition lock.
        /// </summary>
        /// <param name="captured">The map the frame captured.</param>
        internal void RestoreRules(Dictionary<CompiledRule, ScheduledRule> captured)
        {
            rules = captured;
            removed = false;
        }

        /// <summary>
        /// Marks the scheduler removed for the pop of the level it was added in, once the level is marked popped: the
        /// flag is written directly and nothing is released, since the engine's restore dropped its forms. Called under
        /// the graph's definition lock.
        /// </summary>
        internal void MarkPopped() => removed = true;

        /// <summary>
        /// Frees a scheduled rule's variants now, or queues them, owned by the removed scheduler, for the graph's next
        /// drain (<see cref="EGraph.FreeDeferred"/>), and returns its worklist to the graph, unless a failed step may
        /// have left rows in it (<see cref="ScheduledRule.WorklistMayHoldRows"/>): every other step leaves it empty.
        /// </summary>
        void Release(ScheduledRule scheduled, bool deferred)
        {
            if (deferred)
            {
                Graph.DeferFree(new DeferredFree(scheduled.Query, this));
                Graph.DeferFree(new DeferredFree(scheduled.Action, this));
            }
            else
            {
                scheduled.Query.Free(Graph);
                scheduled.Action.Free(Graph);
            }

            if (scheduled.WorklistMayHoldRows == false)
                Graph.ReturnWorklist(scheduled.Worklist);
        }

    }

}
