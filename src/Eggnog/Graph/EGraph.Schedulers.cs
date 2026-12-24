using System;
using System.Collections.Generic;
using System.Threading;

namespace Eggnog
{

    public sealed partial class EGraph
    {

        List<RuleScheduler> schedulers = new();
        Dictionary<string, Stack<TableHandle>> freeWorklists = new(StringComparer.Ordinal);
        int schedulerCount;
        int schedulerSlots;
        int worklistCount;

        /// <summary>
        /// Adds a scheduler: egglog's <c>add_scheduler</c>. <see cref="Schedule.RunWith"/> steps rulesets with it; each
        /// scope that steps it steps its own clone of <paramref name="scheduler"/>, which is never called itself. One
        /// added while the root holds a push level goes at that level's pop (<see cref="Pop"/>), which gives its number
        /// out again (<see cref="RuleScheduler.Name"/>), and reports <see cref="RuleScheduler.IsRemoved"/> after it.
        /// </summary>
        /// <param name="scheduler">The scheduler.</param>
        /// <returns>Its handle.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="scheduler"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The call comes from a primitive, lattice, filter, cost function or
        /// scheduler.</exception>
        public RuleScheduler AddScheduler(IRuleScheduler scheduler)
        {
            EngineCallMarker.ThrowIfActive();
            ArgumentNullException.ThrowIfNull(scheduler);
            lock (DefinitionLock)
            {
                var added = new RuleScheduler(this, scheduler, schedulerCount++, Root.CurrentLevel);
                schedulers.Add(added);
                return added;
            }
        }

        /// <summary>
        /// Removes a scheduler: egglog's <c>remove_scheduler</c>. A run that would step it is refused after; remove it only
        /// when no run is stepping it. Its rules are freed; the states scopes hold of it are never used again, unless
        /// a push level open at the removal holds the scheduler: that level's pop (<see cref="Pop"/>) brings it back,
        /// with its rules and the root's state of it, as egglog's pop puts back its schedulers.
        /// </summary>
        /// <param name="scheduler">The scheduler.</param>
        /// <returns>Whether it was not removed before.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="scheduler"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">The scheduler belongs to another graph, or was added inside a push level
        /// that has been popped.</exception>
        /// <exception cref="InvalidOperationException">The call comes from a primitive, lattice, filter, cost function or
        /// scheduler.</exception>
        public bool RemoveScheduler(RuleScheduler scheduler)
        {
            EngineCallMarker.ThrowIfActive();
            ArgumentNullException.ThrowIfNull(scheduler);
            if (ReferenceEquals(scheduler.Graph, this) == false)
                throw new ArgumentException($"Scheduler {scheduler.Name} belongs to another graph.", nameof(scheduler));

            lock (DefinitionLock)
            {
                // Under the lock, which a pop holds. A popped scheduler's forms went with its level: none is freed.
                if (PoppedHandles.IsPopped(scheduler))
                    throw new ArgumentException(PoppedHandles.Message(scheduler), nameof(scheduler));

                schedulers.Remove(scheduler);
                return scheduler.Remove();
            }
        }

        /// <summary>
        /// Frees the scheduled forms of local rules whose scope was released, from every scheduler.
        /// </summary>
        /// <param name="rules">The released rules.</param>
        internal void ForgetScheduledRules(IReadOnlyList<CompiledRule> rules)
        {
            if (rules.Count == 0)
                return;

            lock (DefinitionLock)
            {
                foreach (var scheduler in schedulers)
                    foreach (var rule in rules)
                        scheduler.Forget(rule);
            }
        }

        /// <summary>
        /// Gives every scheduled rule's default variants to a freeze to plan.
        /// </summary>
        /// <param name="add">Receives each variant.</param>
        internal void AddScheduledPlanRules(Action<LoweredRule?> add)
        {
            lock (DefinitionLock)
            {
                foreach (var scheduler in schedulers)
                    scheduler.AddPlanRules(add);
            }
        }

        /// <summary>
        /// Gets a worklist over <paramref name="keys"/>: one a freed scheduled rule left empty, or a new one, since the
        /// engine frees no table: only a pop of the root drops the tables defined inside its level, worklists included,
        /// and it puts back the pool its push found (<see cref="CaptureSchedulers"/>). Called under the definition
        /// lock.
        /// </summary>
        /// <param name="name">The name of a new worklist.</param>
        /// <param name="keys">The column types of the matches.</param>
        /// <returns>The worklist's handle.</returns>
        /// <exception cref="InvalidOperationException">Another thread is using the writable root.</exception>
        internal TableHandle TakeWorklist(string name, ColumnType[] keys)
        {
            if (freeWorklists.TryGetValue(Signature(keys), out var free) && free.Count > 0)
                return free.Pop();

            return DefineWorklistTable(name, keys, int.MinValue + worklistCount++);
        }

        /// <summary>
        /// Takes back the worklist of a freed scheduled rule, for another rule of the same columns. Called under the
        /// definition lock.
        /// </summary>
        /// <param name="worklist">The worklist.</param>
        internal void ReturnWorklist(TableHandle worklist)
        {
            var signature = Signature(worklist.KeyArray);
            if (freeWorklists.TryGetValue(signature, out var free) == false)
                freeWorklists.Add(signature, free = new Stack<TableHandle>());

            free.Push(worklist);
        }

        /// <summary>
        /// Defines a scheduler's worklist (<see cref="ScheduledRule"/>): a context-private relation over the columns of the
        /// matches it holds, which descendants never read, so a child's is its own, and whose rows are not subsumable.
        /// egglog's <c>decided</c> table (<c>src/scheduler.rs</c>). A table definition: while the root is writable it enters
        /// the root's guard. Called under the definition lock.
        /// </summary>
        /// <param name="name">The table's engine name, unique.</param>
        /// <param name="keys">The column types of the matches.</param>
        /// <param name="index">The handle's index: negative and unique among worklists, so it never equals a
        /// table's.</param>
        /// <returns>The worklist's handle.</returns>
        /// <exception cref="InvalidOperationException">Another thread is using the writable root.</exception>
        TableHandle DefineWorklistTable(string name, ColumnType[] keys, int index)
        {
            var columns = new ColumnType[keys.Length + 1];
            keys.CopyTo(columns, 0);
            columns[^1] = Unit;
            var function = AddEngineTable(name, TableKind.Relation, columns, null, null, false, contextPrivate: true);
            var handle = new UntypedRelation
            {
                Graph = this,
                Name = name,
                Index = index,
                Kind = TableKind.Relation,
                KeyArray = keys,
                Subsumable = false,
                Function = function,
                Columns = columns,
                Level = Root.CurrentLevel,
            };
            PublishFunction(handle);
            return handle;
        }

        /// <summary>
        /// Gets a new slot for a scheduled rule's query buffer, unique in the graph.
        /// </summary>
        internal int NextSchedulerSlot() => Interlocked.Increment(ref schedulerSlots) - 1;

        /// <summary>
        /// Captures the live schedulers for a push's frame, before its drain: a copy of the graph's list, which holds
        /// no removed scheduler. Called under the definition lock, which every addition and removal takes.
        /// </summary>
        /// <param name="frame">The frame being built.</param>
        internal void CaptureLiveSchedulers(RootFrame frame) => frame.Schedulers.AddRange(schedulers);

        /// <summary>
        /// Captures the rest of the schedulers' state for a push's frame, after its live schedulers
        /// (<see cref="CaptureLiveSchedulers"/>): the number added, which names the next one; the scheduled rules of
        /// each live scheduler, with their worklist flags (<see cref="RuleScheduler.CaptureRules"/>); and a copy of the
        /// pool of free worklists, each stack in its order. Called under the definition lock, which the building and
        /// the freeing of a scheduled rule take, and the root's guard, which a step that sets a worklist flag takes
        /// while the root is writable.
        /// </summary>
        /// <param name="frame">The frame being built.</param>
        internal void CaptureSchedulers(RootFrame frame)
        {
            frame.SchedulerCount = schedulerCount;
            foreach (var scheduler in frame.Schedulers)
                scheduler.CaptureRules(frame);

            var pool = new Dictionary<string, Stack<TableHandle>>(freeWorklists.Count, StringComparer.Ordinal);
            foreach (var (signature, free) in freeWorklists)
            {
                // A stack enumerates from its top, and one built from a sequence pushes it in order: reversed, the
                // sequence builds the same stack.
                var worklists = free.ToArray();
                Array.Reverse(worklists);
                pool.Add(signature, new Stack<TableHandle>(worklists));
            }

            frame.FreeWorklists = pool;
        }

        /// <summary>
        /// Collects the schedulers of the graph's list that a push's frame lacks, for its pop: each was added inside
        /// the level, and the pop marks it popped once the level is (<see cref="RuleScheduler.MarkPopped"/>). Collected
        /// before the pop installs the frame's list (<see cref="RestoreSchedulers"/>), which lacks none. Called under
        /// the definition lock.
        /// </summary>
        /// <param name="frame">The frame being popped.</param>
        /// <returns>The schedulers.</returns>
        internal List<RuleScheduler> CollectPoppedSchedulers(RootFrame frame)
        {
            var captured = new HashSet<RuleScheduler>(frame.Schedulers, ReferenceEqualityComparer.Instance);
            var popped = new List<RuleScheduler>();
            foreach (var scheduler in schedulers)
                if (captured.Contains(scheduler) == false)
                    popped.Add(scheduler);

            return popped;
        }

        /// <summary>
        /// Puts back the schedulers' state a push's frame captured (<see cref="CaptureLiveSchedulers"/>,
        /// <see cref="CaptureSchedulers"/>), for its pop: the frame's list and pool are installed as the live ones; the
        /// number added is written back, so the names given inside the level are given again, as egglog's scheduler ids
        /// are; and each push-time scheduler gets its scheduled rules back, not removed
        /// (<see cref="RuleScheduler.RestoreRules"/>), and each of their rules its worklist flag. Called under the
        /// definition lock and the root's guard.
        /// </summary>
        /// <param name="frame">The frame being popped.</param>
        internal void RestoreSchedulers(RootFrame frame)
        {
            schedulers = frame.Schedulers;
            schedulerCount = frame.SchedulerCount;
            foreach (var (scheduler, rules) in frame.SchedulerRules)
                scheduler.RestoreRules(rules);

            foreach (var (rule, mayHoldRows) in frame.WorklistFlags)
                rule.WorklistMayHoldRows = mayHoldRows;

            freeWorklists = frame.FreeWorklists;
        }

        /// <summary>
        /// Gets the key of a worklist's columns: their type names, unique in the graph's store.
        /// </summary>
        static string Signature(ColumnType[] keys)
        {
            var names = new string[keys.Length];
            for (var i = 0; i < keys.Length; i++)
                names[i] = keys[i].Name;

            return string.Join('\u001f', names);
        }

    }

}
