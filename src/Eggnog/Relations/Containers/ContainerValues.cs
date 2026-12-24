using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Eggnog.Relations
{

    /// <summary>
    /// The container environments of a database, one per registered container type: egglog's <c>ContainerValues</c>
    /// (core-relations/src/containers/mod.rs:69-257). It registers container types, interns and looks up containers of a
    /// registered type, and rebuilds every environment against the union-find.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Types get dense <see cref="ContainerTypeId"/>s in registration order, as egglog's <c>ContainerIds</c> index its
    /// <c>TypeId</c>s; a process-wide slot per type (<see cref="ContainerTypeSlot{TContainer}"/>) makes finding a type's
    /// environment one array load rather than a hash lookup.
    /// </para>
    /// <para>
    /// <see cref="RebuildAll"/> remembers the union-find's version between calls (egglog's <c>subset_tracker</c>), so the
    /// next rebuild sees only the ids displaced since and can rebuild incrementally.
    /// </para>
    /// <para>
    /// Interning is immediate and global, and a failed run never rolls it back, as in egglog: a container interned
    /// while rules run exists from then on, whatever happens to the rule's other writes. Only a restore takes interning
    /// back (<see cref="RestoreFrom"/>): what was interned since its copy was taken goes, as egglog's pop puts back the
    /// containers its push cloned.
    /// </para>
    /// <para>
    /// Threading: <see cref="RegisterValue{TContainer}"/>, <see cref="TryGetValue{TContainer}"/>,
    /// <see cref="ForEach{TContainer, TVisitor}"/> and the environment lookups may run on any number of threads at once
    /// (egglog's <c>&amp;self</c>), and so may <see cref="RegisterType{TContainer}"/>, which egglog's needs
    /// <c>&amp;mut self</c> for: registrations take a private lock, one at a time, and publish the environments and the
    /// slot table copy-on-write, so a reader on another thread (a child of a frozen root, say) sees a type registered
    /// whole or not at all. <see cref="RebuildAll"/>, <see cref="Clone"/> and <see cref="RestoreFrom"/> need exclusive
    /// access (<c>&amp;mut self</c>).
    /// </para>
    /// </remarks>
    internal sealed class ContainerValues
    {

        readonly ParallelHeuristics parallelism;

        /// <summary>
        /// The union-find versions <see cref="RebuildAll"/> last saw. <see cref="RestoreFrom"/> takes its copy's, whose
        /// versions are those of the union-find the database takes back.
        /// </summary>
        SubsetTracker subsetTracker;

        /// <summary>
        /// Serializes <see cref="RegisterType{TContainer}"/> and <see cref="RestoreFrom"/>.
        /// </summary>
        readonly object sync = new();

        /// <summary>
        /// The environments by type id. Never written after publication: registration publishes a grown copy with a
        /// volatile write, before <see cref="bySlot"/>, so a reader on another thread reads the field once and keeps
        /// that map. <see cref="RestoreFrom"/> publishes a map read earlier (<see cref="Environments"/>), after
        /// <see cref="bySlot"/>.
        /// </summary>
        DenseIdMap<ContainerTypeId, ContainerEnvBase> envs;

        /// <summary>
        /// The type id of each registered type plus one, by process-wide slot; zero for a type not registered here.
        /// Never written after publication: registration publishes a grown copy with a volatile write, after
        /// <see cref="envs"/>, so a reader that finds a type here finds its environment there. Clones share it, and
        /// <see cref="RestoreFrom"/> publishes its copy's before <see cref="envs"/>, since a restore removes types.
        /// </summary>
        int[] bySlot;

        /// <summary>
        /// Whether a registered type holds e-class ids (<see cref="ContainerEnvBase.HoldsIds"/>).
        /// </summary>
        volatile bool hasEqContainers;

        /// <summary>
        /// Initializes an instance with no container types. egglog's <c>ContainerValues::new</c>.
        /// </summary>
        /// <param name="parallelism">When rebuilds go parallel; <see cref="ParallelHeuristics.Default"/> if
        /// <c>null</c>.</param>
        public ContainerValues(ParallelHeuristics? parallelism = null)
        {
            this.parallelism = parallelism ?? ParallelHeuristics.Default;
            subsetTracker = new SubsetTracker();
            envs = new DenseIdMap<ContainerTypeId, ContainerEnvBase>();
            bySlot = Array.Empty<int>();
        }

        /// <summary>
        /// Initializes a copy, for <see cref="Clone"/>.
        /// </summary>
        ContainerValues(ContainerValues source)
        {
            parallelism = source.parallelism;
            subsetTracker = source.subsetTracker.Clone();

            // Under the source's registration lock, so the environments and the slot table are of one moment.
            lock (source.sync)
            {
                var sourceEnvs = source.envs;
                envs = new DenseIdMap<ContainerTypeId, ContainerEnvBase>(sourceEnvs.IdCount);
                foreach (var (id, env) in sourceEnvs)
                    envs.Insert(id, env.Clone());

                bySlot = source.bySlot;
                hasEqContainers = source.hasEqContainers;
            }
        }

        /// <summary>
        /// Gets when rebuilds go parallel.
        /// </summary>
        public ParallelHeuristics Parallelism => parallelism;

        /// <summary>
        /// Gets the number of registered container types; their ids are <c>[0, TypeCount)</c>. One volatile read.
        /// </summary>
        public int TypeCount => Volatile.Read(ref envs).IdCount;

        /// <summary>
        /// Gets the environments by type id, as published: a map never written after publication, so it keeps the
        /// environments of the moment it was read, which are the live objects. <see cref="RestoreFrom"/> takes such a
        /// map back. Callers must not write it. One volatile read.
        /// </summary>
        internal DenseIdMap<ContainerTypeId, ContainerEnvBase> Environments => Volatile.Read(ref envs);

        /// <summary>
        /// Gets whether any registered container type holds e-class ids: the quick test of a child's container pass
        /// (<see cref="ContainerLayers.RebuildPass"/>), which runs only when it holds. One volatile read.
        /// </summary>
        public bool HasEqContainers => hasEqContainers;

        /// <summary>
        /// Registers the container type <typeparamref name="TContainer"/>, whose fresh ids come from
        /// <paramref name="idCounter"/> and whose colliding ids <paramref name="merge"/> resolves, and returns its id.
        /// egglog's <c>register_type</c> (mod.rs:242-256). Registering a type again returns its id and keeps its
        /// environment, counter and merge function. Thread-safe, where egglog's needs <c>&amp;mut self</c>:
        /// registrations take a private lock, one at a time, and publish the new environment copy-on-write, so lookups,
        /// interning and enumeration on other threads go on meanwhile and see the type whole or not at all.
        /// </summary>
        /// <typeparam name="TContainer">The container type.</typeparam>
        /// <param name="idCounter">The counter fresh container ids come from (the bridge's e-class id counter).</param>
        /// <param name="merge">Resolves the ids of containers that become equal (the bridge's
        /// <see cref="UnionContainerMerge"/>).</param>
        /// <param name="holdsIds">Whether the containers hold e-class ids (eq-sort containers, the default); containers
        /// over base values pass <c>false</c> and may then be interned in child contexts
        /// (<see cref="ContainerEnvBase.HoldsIds"/>). Registering again with <c>true</c> a type registered with
        /// <c>false</c> makes its environment hold ids.</param>
        /// <returns>The type's id.</returns>
        public ContainerTypeId RegisterType<TContainer>(CounterId idCounter, ContainerMergeFunction merge, bool holdsIds = true)
            where TContainer : struct, IContainerValue<TContainer>
        {
            ArgumentNullException.ThrowIfNull(merge);

            lock (sync)
            {
                var current = envs;
                if (TryGetTypeId<TContainer>(out var existing))
                {
                    // A type registered over base values and now over an eq sort: one environment, as egglog's. The
                    // environment publishes its own flag (MarkHoldsIds), and hasEqContainers follows it, so a reader that
                    // sees hasEqContainers set sees the environment's flag set too.
                    var registered = current[existing];
                    if (holdsIds && registered.HoldsIds == false)
                    {
                        registered.MarkHoldsIds();
                        hasEqContainers = true;
                    }

                    return existing;
                }

                var id = current.NextId;
                var env = new ContainerEnv<TContainer>(id, merge, idCounter, parallelism, holdsIds);
                if (holdsIds)
                    hasEqContainers = true;

                var grownEnvs = current.Clone();
                grownEnvs.Insert(id, env);

                var slot = ContainerTypeSlot<TContainer>.Index;
                var table = bySlot;
                var grownBySlot = new int[Math.Max(table.Length, slot + 1)];
                Array.Copy(table, grownBySlot, table.Length);
                grownBySlot[slot] = id.Index + 1;

                // Release: a reader that sees either copy sees the fully built environment in it. The environments go
                // first, so a reader that finds the type by its slot finds its environment by its id.
                Volatile.Write(ref envs, grownEnvs);
                Volatile.Write(ref bySlot, grownBySlot);
                return id;
            }
        }

        /// <summary>
        /// Gets the id of the container type <typeparamref name="TContainer"/>, if registered. O(1): one volatile read of
        /// the slot table and one array load.
        /// </summary>
        /// <typeparam name="TContainer">The container type.</typeparam>
        /// <param name="id">The id.</param>
        /// <returns><c>true</c> if registered.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetTypeId<TContainer>(out ContainerTypeId id)
            where TContainer : struct, IContainerValue<TContainer>
        {
            var slot = ContainerTypeSlot<TContainer>.Index;
            var table = Volatile.Read(ref bySlot);
            if ((uint)slot < (uint)table.Length && table[slot] != 0)
            {
                id = new ContainerTypeId(table[slot] - 1);
                return true;
            }

            id = default;
            return false;
        }

        /// <summary>
        /// Gets the environment of <typeparamref name="TContainer"/>, if registered. egglog's <c>get</c>
        /// (mod.rs:129-133). O(1), with one volatile read; hot paths should look the environment up once and keep it.
        /// </summary>
        /// <typeparam name="TContainer">The container type.</typeparam>
        /// <param name="env">The environment.</param>
        /// <returns><c>true</c> if registered.</returns>
        public bool TryGetEnvironment<TContainer>([MaybeNullWhen(false)] out ContainerEnv<TContainer> env)
            where TContainer : struct, IContainerValue<TContainer>
        {
            if (TryGetTypeId<TContainer>(out var id))
            {
                // A plain read: it follows the volatile read of the slot table, and registration publishes the
                // environments before the slot table, so the map read here holds the type.
                env = Unsafe.As<ContainerEnv<TContainer>>(envs[id]);
                return true;
            }

            env = null;
            return false;
        }

        /// <summary>
        /// Gets the environment of <typeparamref name="TContainer"/>.
        /// </summary>
        /// <typeparam name="TContainer">The container type.</typeparam>
        /// <returns>The environment.</returns>
        /// <exception cref="InvalidOperationException">The type is not registered.</exception>
        public ContainerEnv<TContainer> GetEnvironment<TContainer>()
            where TContainer : struct, IContainerValue<TContainer>
        {
            if (TryGetEnvironment<TContainer>(out var env))
                return env;

            throw new InvalidOperationException($"The container type {typeof(TContainer).Name} must be registered before its values are.");
        }

        /// <summary>
        /// Gets the environment with id <paramref name="id"/>. One volatile read.
        /// </summary>
        /// <param name="id">The type id.</param>
        /// <returns>The environment.</returns>
        /// <exception cref="KeyNotFoundException">No such type.</exception>
        public ContainerEnvBase GetEnvironment(ContainerTypeId id) => Volatile.Read(ref envs)[id];

        /// <summary>
        /// Interns <paramref name="container"/> and returns its id. egglog's <c>register_val</c> (mod.rs:154-163).
        /// Thread-safe.
        /// </summary>
        /// <typeparam name="TContainer">The container type.</typeparam>
        /// <param name="container">The container; it must not change afterwards.</param>
        /// <param name="state">The execution state that mints a fresh id.</param>
        /// <returns>The container's id.</returns>
        /// <exception cref="InvalidOperationException">The type is not registered.</exception>
        public uint RegisterValue<TContainer>(in TContainer container, ExecutionState state)
            where TContainer : struct, IContainerValue<TContainer>
        {
            return GetEnvironment<TContainer>().GetOrInsert(container, state);
        }

        /// <summary>
        /// Gets the container of type <typeparamref name="TContainer"/> with id <paramref name="id"/>. egglog's
        /// <c>get_val</c> (mod.rs:145-152), without its lock guard: the container is immutable. Thread-safe.
        /// </summary>
        /// <typeparam name="TContainer">The container type; the caller must know it.</typeparam>
        /// <param name="id">The container id.</param>
        /// <param name="container">The container, or <c>default</c>.</param>
        /// <returns><c>false</c> if the type is not registered or no container has the id.</returns>
        public bool TryGetValue<TContainer>(uint id, out TContainer container)
            where TContainer : struct, IContainerValue<TContainer>
        {
            if (TryGetEnvironment<TContainer>(out var env))
                return env.TryGetContainer(id, out container);

            container = default;
            return false;
        }

        /// <summary>
        /// Visits every container of type <typeparamref name="TContainer"/> with its id; nothing if the type is not
        /// registered. egglog's <c>for_each</c> (mod.rs:135-143).
        /// </summary>
        /// <typeparam name="TContainer">The container type.</typeparam>
        /// <typeparam name="TVisitor">The visitor type.</typeparam>
        /// <param name="visitor">Receives each container and id; must not call back into the environment.</param>
        public void ForEach<TContainer, TVisitor>(ref TVisitor visitor)
            where TContainer : struct, IContainerValue<TContainer>
            where TVisitor : struct, IContainerVisitor<TContainer>
        {
            if (TryGetEnvironment<TContainer>(out var env))
                env.ForEach(ref visitor);
        }

        /// <summary>
        /// Rebuilds the contents and ids of every container against the rebuilder <paramref name="table"/> provides (the
        /// union-find), merging containers that become equal, and reports what changed. egglog's <c>rebuild_all</c>
        /// (mod.rs:165-210). Requires exclusive access.
        /// </summary>
        /// <remarks>
        /// <para>
        /// When the rebuilder has a hint column, the table's rows appended since the last call
        /// (<see cref="SubsetTracker"/>) are offered to each environment, which rebuilds incrementally if they are few
        /// enough. Environments rebuild in parallel when <see cref="ParallelHeuristics.ParallelizeInterContainerOp"/>
        /// holds for their number, each with its own clone of <paramref name="state"/>, flushed when it is done; the
        /// summaries combine in type order. Finally the dirty ids are closed upward (<see cref="ExpandDirtyIdClosure"/>).
        /// </para>
        /// <para>
        /// Merges stage unions through the state (or its clones); the caller flushes and merges them, as
        /// <see cref="Database.RebuildContainers"/> does.
        /// </para>
        /// </remarks>
        /// <param name="tableId">The providing table's id.</param>
        /// <param name="table">The providing table.</param>
        /// <param name="state">The state merge functions run in.</param>
        /// <returns>What changed.</returns>
        public ContainerRebuildSummary RebuildAll(TableId tableId, Table table, ExecutionState state)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(state);

            var rebuilder = table.GetRebuilder(ReadOnlySpan<ColumnId>.Empty);
            if (rebuilder is null)
                return new ContainerRebuildSummary();

            var hasRecent = rebuilder.HintColumn is not null;
            var recent = hasRecent ? subsetTracker.RecentUpdates(tableId, table) : default;
            try
            {
                SubsetRef? recentRef = hasRecent ? recent.AsRef() : null;
                var summary = parallelism.ParallelizeInterContainerOp(envs.IdCount)
                    ? RebuildParallel(table, rebuilder, recentRef, state)
                    : RebuildSerial(table, rebuilder, recentRef, state);
                ExpandDirtyIdClosure(summary);
                return summary;
            }
            finally
            {
                recent.Dispose();
            }
        }

        /// <summary>
        /// Adds to the dirty ids of <paramref name="summary"/>, until nothing more is added, the ids of the containers of
        /// any type that hold a dirty id. egglog's <c>expand_dirty_id_closure</c> (mod.rs:212-240).
        /// </summary>
        /// <remarks>
        /// A container rebuilt in place changes the meaning of every container holding it, although none of those was
        /// rebuilt: with <c>(p (vec-of (vec-of (w (b)))))</c> and <c>(rewrite (w x) x)</c>, the inner vector rebuilds in
        /// place to <c>vec-of (b)</c>, and without the closure the outer vector's row would not be re-stamped, so a rule
        /// matching <c>(p (vec-of (vec-of (b))))</c> could miss it. With the exact element index the closure contains
        /// only live containers. Cost: the sum of the index fan-out over the closure.
        /// </remarks>
        /// <param name="summary">The summary to close.</param>
        internal void ExpandDirtyIdClosure(ContainerRebuildSummary summary)
        {
            ArgumentNullException.ThrowIfNull(summary);

            if (summary.DirtyCount == 0)
                return;

            var frontier = new List<uint>(summary.DirtyIds.ToArray());
            var seen = new HashSet<uint>(frontier);
            var next = new OrderedValueSet();
            while (frontier.Count > 0)
            {
                next.Clear();
                var span = CollectionsMarshal.AsSpan(frontier);
                foreach (var (_, env) in envs)
                    env.ExtendContainersContaining(span, next);

                frontier.Clear();
                foreach (var value in next.AsSpan())
                {
                    if (seen.Add(value))
                    {
                        summary.NoteDirtyId(value);
                        frontier.Add(value);
                    }
                }
            }
        }

        /// <summary>
        /// Creates an independent copy: environments copied (sharing their immutable containers and merge functions) and
        /// the tracker's versions kept. egglog's <c>Clone</c>. Requires exclusive access.
        /// </summary>
        /// <returns>The copy.</returns>
        public ContainerValues Clone() => new(this);

        /// <summary>
        /// Puts the container values back to <paramref name="copy"/>, a clone taken earlier (<see cref="Clone"/>), as
        /// egglog's pop puts back the containers its push cloned, but in place: each environment of
        /// <paramref name="environmentsAtSave"/> takes the contents of the copy's environment of the same id
        /// (<see cref="ContainerEnvBase.RestoreFrom"/>), and the saved map, the copy's slot table, eq flag and rebuild
        /// tracker are published. So the types registered since go, and the environments the library's column types
        /// hold stay the registered ones. Requires exclusive access, as <see cref="Clone"/> does. The copy must not be
        /// used afterwards: its environments' storage moves here. O(types × shards).
        /// </summary>
        /// <param name="copy">The clone.</param>
        /// <param name="environmentsAtSave">The map <see cref="Environments"/> gave when the clone was taken: the same
        /// type ids as the clone's, and the live environments.</param>
        internal void RestoreFrom(ContainerValues copy, DenseIdMap<ContainerTypeId, ContainerEnvBase> environmentsAtSave)
        {
            ArgumentNullException.ThrowIfNull(copy);
            ArgumentNullException.ThrowIfNull(environmentsAtSave);
            Debug.Assert(environmentsAtSave.IdCount == copy.envs.IdCount, "the saved environments are the clone's types");

            lock (sync)
            {
                foreach (var (id, env) in copy.envs)
                    environmentsAtSave[id].RestoreFrom(env);

                // The slot table first, the reverse of registration's order, since a restore removes types: a reader
                // that finds a type in the copy's slot table finds its environment in either map. No reader runs
                // meanwhile, though, since a restore has exclusive access.
                Volatile.Write(ref bySlot, copy.bySlot);
                Volatile.Write(ref envs, environmentsAtSave);
                hasEqContainers = copy.hasEqContainers;
                subsetTracker = copy.subsetTracker;
            }
        }

        /// <summary>
        /// Checks the invariants of every environment (<see cref="ContainerEnvBase.CheckInvariants"/>). For tests and
        /// debugging; requires exclusive access.
        /// </summary>
        public void CheckInvariants()
        {
            foreach (var (_, env) in envs)
                env.CheckInvariants();
        }

        /// <summary>
        /// Rebuilds the environments one after another with the caller's state.
        /// </summary>
        ContainerRebuildSummary RebuildSerial(Table table, Rebuilder rebuilder, SubsetRef? recent, ExecutionState state)
        {
            var summary = new ContainerRebuildSummary();
            foreach (var (_, env) in envs)
                summary.Extend(env.ApplyRebuild(table, rebuilder, recent, state));

            return summary;
        }

        /// <summary>
        /// Rebuilds the environments in parallel, each with a clone of the state: egglog's <c>par_bridge</c> over the
        /// environments (mod.rs:179-195). The summaries combine in type order, so the result does not depend on the
        /// schedule.
        /// </summary>
        ContainerRebuildSummary RebuildParallel(Table table, Rebuilder rebuilder, SubsetRef? recent, ExecutionState state)
        {
            var list = new List<ContainerEnvBase>(envs.IdCount);
            foreach (var (_, env) in envs)
                list.Add(env);

            var summaries = new ContainerRebuildSummary[list.Count];
            try
            {
                Parallel.For(0, list.Count, parallelism.Options, i =>
                {
                    var local = state.Clone(ExecutionStateCloneSite.ContainerRebuild);
                    summaries[i] = list[i].ApplyRebuild(table, rebuilder, recent, local);
                    local.Flush();
                });
            }
            catch (AggregateException e)
            {
                var inner = e.Flatten().InnerExceptions;
                if (inner.Count == 1)
                    ExceptionDispatchInfo.Capture(inner[0]).Throw();

                throw;
            }

            var summary = new ContainerRebuildSummary();
            foreach (var part in summaries)
                summary.Extend(part);

            return summary;
        }

    }

}
