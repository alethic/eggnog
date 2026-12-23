using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Eggnog
{

    /// <summary>
    /// A compiled query: its program, whose head is one collector of the declared variables, its one engine variant
    /// (naive, lowered once: the engine runs its class constants in their canonical forms in the running context), the
    /// column types of its matches, and the count of calls using it, which defers the release of a disposed query.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Thread-safe: <see cref="Acquire"/>, <see cref="Release"/> and <see cref="Dispose"/> take a private lock. The
    /// call that leaves the query disposed and unused marks it freed and queues an entry of its variants on the graph
    /// under that lock (<see cref="DeferredFree"/>), so whoever reads the query under the lock sees it either not freed
    /// or freed with its entry queued. Outside the lock, under the graph's definition lock, which it takes only when
    /// it is free at once, it frees the variants inline and drops the done entry from the graph's queue
    /// (<see cref="EGraph.DropDoneFrees"/>).
    /// </para>
    /// <para>
    /// Freeing never waits: while an engine call that may run user delegates is in progress on any thread
    /// (<see cref="EGraph.ActiveEngineCalls"/>), when the call comes from a user delegate the engine invoked
    /// (<see cref="EngineCallMarker"/>, whose thread may be inside an engine call), or while this thread or another
    /// holds the definition lock, the entry is left to the graph, which frees it before its next iteration or query
    /// (<see cref="EGraph.FreeDeferred"/>). Either way the variants are freed only while the query is still freed.
    /// </para>
    /// <para>
    /// A push of the root captures the query when it is live (<see cref="CaptureIfLive"/>), its frame keeps the
    /// query's lowered forms (<see cref="EGraph.CaptureLowering"/>), and the copy the push saves holds its engine rule,
    /// so a free made while the level is open takes nothing its pop needs: the pop makes the query live again
    /// (<see cref="RestoreLive"/>), undoing a disposal made inside the level, and marks a query defined inside the
    /// level disposed and freed, with nothing to free (<see cref="MarkPopped"/>).
    /// </para>
    /// </remarks>
    internal sealed class CompiledQuery
    {

        readonly object sync = new();
        readonly EGraph graph;
        readonly Dictionary<Term, int> columns;
        int users;
        bool disposed;
        bool freed;

        /// <summary>
        /// Initializes a new instance; nothing is lowered yet.
        /// </summary>
        /// <param name="graph">The graph.</param>
        /// <param name="query">The public query.</param>
        /// <param name="program">The program.</param>
        /// <param name="variants">The engine variants: the naive one only.</param>
        /// <param name="serial">The graph-unique serial number of the query's description.</param>
        /// <param name="types">The column types of a match: the declared variables' types, in declaration order.</param>
        public CompiledQuery(EGraph graph, Query query, RuleProgram program, RuleVariants variants, int serial, ColumnType[] types)
        {
            this.graph = graph;
            Query = query;
            Program = program;
            Variants = variants;
            Serial = serial;
            Columns = types;
            columns = new Dictionary<Term, int>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < query.Variables.Count; i++)
                columns[query.Variables[i]] = i;

            var sorts = new List<int>();
            for (var i = 0; i < types.Length; i++)
                if (types[i].InvolvesClasses)
                    sorts.Add(i);

            SortColumns = sorts.ToArray();
        }

        /// <summary>
        /// Gets the public query.
        /// </summary>
        public Query Query { get; }

        /// <summary>
        /// Gets the program.
        /// </summary>
        public RuleProgram Program { get; }

        /// <summary>
        /// Gets the engine variants: the naive one only.
        /// </summary>
        public RuleVariants Variants { get; }

        /// <summary>
        /// Gets the push level the query was defined in, its variants' (<see cref="RuleVariants.Level"/>).
        /// </summary>
        public PushLevel? Level => Variants.Level;

        /// <summary>
        /// Gets the graph-unique serial number of the query's description.
        /// </summary>
        public int Serial { get; }

        /// <summary>
        /// Gets the column types of a match: the declared variables' types, in declaration order.
        /// </summary>
        public ColumnType[] Columns { get; }

        /// <summary>
        /// Gets the columns of a match whose cells are classes, ascending: the ones a query canonicalizes.
        /// </summary>
        public int[] SortColumns { get; }

        /// <summary>
        /// Gets the number of columns of a match.
        /// </summary>
        public int Width => Columns.Length;

        /// <summary>
        /// Gets the number of calls in progress.
        /// </summary>
        public int Users
        {
            get
            {
                lock (sync)
                    return users;
            }
        }

        /// <summary>
        /// Gets whether the query is disposed, or was defined inside a push level that has been popped.
        /// </summary>
        public bool IsDisposed
        {
            get
            {
                lock (sync)
                    return disposed || PoppedHandles.IsPopped(this);
            }
        }

        /// <summary>
        /// Gets whether the query is freed: disposed with no call using it, its variants' entry queued by the call that
        /// left it so (<see cref="DeferredFree"/>), which frees them only while this holds.
        /// </summary>
        public bool IsFreed
        {
            get
            {
                lock (sync)
                    return freed;
            }
        }

        /// <summary>
        /// Gets or sets a test hook that the call that leaves the query disposed and unused, its disposal or its last
        /// release, calls once it has queued the variants' entry and released the query's lock, before it frees the
        /// variants inline. <c>null</c>, the default, calls nothing.
        /// </summary>
        internal Action? FreeHook { get; set; }

        /// <summary>
        /// Gets the column of a declared variable.
        /// </summary>
        /// <param name="variable">The variable.</param>
        /// <returns>Its column in a match.</returns>
        /// <exception cref="ArgumentException">The variable is not one of the query's.</exception>
        public int ColumnOf(Term variable)
        {
            if (columns.TryGetValue(variable, out var column))
                return column;

            throw new ArgumentException($"Variable '{variable}' is not a variable of query '{Query.Name}'.", nameof(variable));
        }

        /// <summary>
        /// Starts a call that uses the query.
        /// </summary>
        /// <exception cref="ArgumentException">The query was defined inside a push level that has been popped, whether
        /// or not it is disposed.</exception>
        /// <exception cref="ObjectDisposedException">The query is disposed.</exception>
        public void Acquire()
        {
            lock (sync)
            {
                if (PoppedHandles.IsPopped(this))
                    throw new ArgumentException(PoppedHandles.Message(Query), "query");

                if (disposed)
                    throw new ObjectDisposedException(Query.Name, $"Query '{Query.Name}' is disposed.");

                users++;
            }
        }

        /// <summary>
        /// Ends a call that used the query. When the query is disposed and this was the last call, marks it freed and
        /// queues its variants' entry under the lock, then frees them as <see cref="Dispose"/> does.
        /// </summary>
        public void Release()
        {
            DeferredFree entry;
            lock (sync)
            {
                users--;
                if (disposed == false || users > 0 || freed)
                    return;

                entry = QueueFree();
            }

            FreeHook?.Invoke();
            Free(entry);
        }

        /// <summary>
        /// Marks the query disposed and forgets its name, under its lock (<see cref="EGraph.ForgetQuery"/>). With no
        /// call using it, it also marks the query freed and queues its variants' entry, under the lock and before it
        /// forgets the name, so a push that does not find the query by its name meets the entry
        /// (<see cref="EGraph.CaptureLiveQueries"/>); then it frees the variants (<see cref="Free"/>). Otherwise the
        /// last call does (<see cref="Release"/>). Never throws and never waits. A second call does nothing, and so
        /// does a call on a query defined inside a push level that has been popped, which frees and queues nothing:
        /// its variants went with the level.
        /// </summary>
        public void Dispose()
        {
            DeferredFree entry;
            lock (sync)
            {
                if (disposed || PoppedHandles.IsPopped(this))
                    return;

                disposed = true;
                if (users > 0)
                {
                    graph.ForgetQuery(Query);
                    return;
                }

                // The entry first: a push that does not find the name then meets the entry and frees the variants.
                entry = QueueFree();
                graph.ForgetQuery(Query);
            }

            FreeHook?.Invoke();
            Free(entry);
        }

        /// <summary>
        /// Marks the query freed and queues its variants' entry. Called under the lock.
        /// </summary>
        DeferredFree QueueFree()
        {
            freed = true;
            var entry = new DeferredFree(Variants, this);
            graph.DeferFree(entry);
            return entry;
        }

        /// <summary>
        /// Frees the variants inline, or leaves their entry to the graph's next drain
        /// (<see cref="EGraph.FreeDeferred"/>): it is left when the call comes from a user delegate the engine invoked,
        /// while an engine call that may run user delegates is in progress on any thread, or while this thread or
        /// another holds the graph's definition lock, which is taken only when it is free at once, so this never waits.
        /// Under that lock it acts on the entry unless a drain acted on it first (<see cref="DeferredFree.Free"/>), so
        /// it frees nothing that a drain freed first, and nothing while the query is not freed; then it drops the
        /// entries done, its own included (<see cref="EGraph.DropDoneFrees"/>).
        /// </summary>
        void Free(DeferredFree entry)
        {
            var definitions = graph.DefinitionLock;
            if (EngineCallMarker.IsActive || graph.ActiveEngineCalls > 0 || Monitor.IsEntered(definitions))
                return;

            if (Monitor.TryEnter(definitions) == false)
                return;

            try
            {
                entry.Free(graph);
                graph.DropDoneFrees();
            }
            finally
            {
                Monitor.Exit(definitions);
            }
        }

        /// <summary>
        /// Adds the query to a push's frame when it is live: neither disposed nor defined inside a popped level, read
        /// under its lock, so a disposal on another thread is seen or lands after the read. Every call that uses a
        /// query at the writable root acquires it under the root's guard, which the push holds, so no call uses it
        /// (asserted in DEBUG).
        /// </summary>
        /// <param name="frame">The frame being built.</param>
        public void CaptureIfLive(RootFrame frame)
        {
            lock (sync)
            {
                Debug.Assert(users == 0, $"A push met query {this} with {users} call(s) using it.");
                if (disposed == false && PoppedHandles.IsPopped(this) == false)
                    frame.Queries.Add(this);
            }
        }

        /// <summary>
        /// Makes the query live again for the pop of a level whose frame captured it live
        /// (<see cref="CaptureIfLive"/>): not disposed and not freed, under its name
        /// (<see cref="EGraph.RestoreQueryName"/>), under its lock. A disposal racing the pop is serialized by the
        /// lock: one that lands first is undone, and its entry then frees nothing
        /// (<see cref="DeferredFree.OwnerFreedNow"/>); one that lands after is a disposal after the pop.
        /// </summary>
        public void RestoreLive()
        {
            lock (sync)
            {
                disposed = false;
                freed = false;
                graph.RestoreQueryName(Query);
            }
        }

        /// <summary>
        /// Marks the query disposed and freed for the pop of the level it was defined in, once the level is marked
        /// popped, and frees nothing: the engine's restore dropped its forms, and its variants are inert
        /// (<see cref="RuleVariants"/>). Its name is forgotten by key and value (<see cref="EGraph.ForgetQuery"/>),
        /// which does nothing where the pop has written a push-time query back under the name. Under its lock.
        /// </summary>
        public void MarkPopped()
        {
            lock (sync)
            {
                disposed = true;
                freed = true;
                graph.ForgetQuery(Query);
            }
        }

        /// <inheritdoc />
        public override string ToString() => Query.Name + "#" + Serial;

    }

}
