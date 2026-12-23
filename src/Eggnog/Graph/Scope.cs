using System;
using System.Threading;

namespace Eggnog
{

    /// <summary>
    /// One context of the graph: where facts are written, rules run, reads answered and terms extracted. The graph's
    /// <see cref="EGraph.Root"/> is one; <see cref="CreateChild"/> makes children of a frozen scope, which start as
    /// copies of it and cost in proportion to what they touch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Not thread-safe while writable: a writable scope is used from one thread at a time, and a second thread gets
    /// <see cref="InvalidOperationException"/> instead of interleaving. Only a frozen scope has children, and each has
    /// a thread domain of its own, so siblings may be used on threads of their own at once; reads, queries and
    /// extractors of a frozen scope are thread-safe.
    /// </para>
    /// <para>
    /// A <see cref="RuleEvaluationException"/> from a run or a write leaves the scope usable, as egglog's failed run or
    /// command leaves its e-graph: what the run's matches or the write's calls staged before they failed stands, merged
    /// and rebuilt. A failure with no egglog counterpart faults the scope, and every later call except
    /// <see cref="Dispose"/> throws; a faulted root makes its graph unusable. So it is after a scheduler that throws;
    /// below the root, after a merge failure that a write or run left pending when the graph's epochs ran out in its
    /// rebuild (it threw <see cref="OverflowException"/>), once the scope's next read, write, run or
    /// <see cref="Freeze"/> that brings it up to date reports the failure; at the root, after a merge failure that a
    /// push left recorded (<see cref="EGraph.Push"/>) and no call has reported, once a <see cref="Freeze"/> reports it;
    /// and after a push or pop of the root fails partway: a failed push that could not close the levels it opened, or a
    /// pop that failed once it began putting the graph back (<see cref="EGraph.Push"/>, <see cref="EGraph.Pop"/>).
    /// <see cref="Dispose"/> never throws: it makes the scope unusable at once, and releases its engine state once
    /// nothing defers it.
    /// </para>
    /// <para>
    /// A child starts as a copy of its parent, which is frozen and so never changes again: what the child writes and
    /// runs stays in it, and it sees nothing that its siblings write.
    /// </para>
    /// <para>
    /// Every member that enters the scope (its reads, writes, runs, extraction and tree operations) throws
    /// <see cref="ObjectDisposedException"/> once the scope is disposed, and <see cref="InvalidOperationException"/>
    /// once it is faulted, with the cause as the inner exception (<see cref="Failure"/>).
    /// </para>
    /// </remarks>
    public sealed partial class Scope : IDisposable
    {

        volatile Exception? failure;
        Exception? engineFailure;
        int disposed;
        int calls;
        HostBatch? openBatch;
        volatile ScopeOrigin origin;
        readonly ScopeGuard guard;

        /// <summary>
        /// Initializes the root scope of <paramref name="graph"/>.
        /// </summary>
        /// <param name="graph">The graph.</param>
        internal Scope(EGraph graph)
        {
            Graph = graph;
            IsRoot = true;
            Path = "root";
            origin = graph.RootOrigin;
            guard = new ScopeGuard();
            var engine = new ContextEngineScope(graph, graph.Engine.Root);
            Engine = engine;
            ContainerView = Relations.ContainerView.Of(engine.Context.Context.Database);
            Runtime = engine.Runtime;
            Runtime.Owner = this;
        }

        /// <summary>
        /// Initializes a child scope over an engine child, with a guard of its own: every child is a thread domain of
        /// its own.
        /// </summary>
        /// <param name="parent">The parent scope, which is frozen.</param>
        /// <param name="engine">The engine child.</param>
        /// <param name="path">The child's path.</param>
        internal Scope(Scope parent, ContextEngineScope engine, string path)
        {
            Graph = parent.Graph;
            Parent = parent;
            Path = path;
            origin = new ScopeOrigin(Graph, parent.Origin, path, false);
            guard = new ScopeGuard();
            Engine = engine;
            ContainerView = Relations.ContainerView.Of(engine.Context.Context.Database);
            Runtime = engine.Runtime;
            Runtime.Owner = this;

            // A child starts from its parent's schedulers as they are now, as egglog's push clones them.
            schedulerSnapshot = parent.CaptureSchedulerStates();
        }

        /// <summary>
        /// Gets the graph the scope belongs to.
        /// </summary>
        public EGraph Graph { get; }

        /// <summary>
        /// Gets whether this is the graph's root.
        /// </summary>
        public bool IsRoot { get; }

        /// <summary>
        /// Gets whether the scope is faulted: set after a <see cref="RuleEvaluationException"/> with no egglog
        /// counterpart (a scheduler that threw; below the root, a merge failure that a write or run left pending when
        /// the graph's epochs ran out in its rebuild, which the scope's next read, write, run or <see cref="Freeze"/>
        /// that brings it up to date reports; or, at the root, a merge failure that a push left recorded
        /// (<see cref="EGraph.Push"/>) and no call has reported, which a <see cref="Freeze"/> reports), or after the
        /// engine faulted the scope's context because an exception escaped one of its writes, runs or rebuilds (an
        /// ancestor row the scope stopped seeing before its rewritten copy was merged would stay lost, so the scope
        /// cannot be repaired), or after a push or pop of the root failed partway: a failed push that could not close
        /// the levels it opened, or a pop that failed once it began putting the graph back (<see cref="EGraph.Push"/>,
        /// <see cref="EGraph.Pop"/>).
        /// </summary>
        public bool IsFaulted => Failure is not null;

        /// <summary>
        /// Gets what faulted the scope; <c>null</c> while it is not faulted. Every later call except
        /// <see cref="Dispose"/> throws <see cref="InvalidOperationException"/> with this as its inner exception. For a
        /// fault the engine recorded, an <see cref="InvalidOperationException"/> describing it.
        /// </summary>
        public Exception? Failure
        {
            get
            {
                if (failure is { } cause)
                    return cause;

                if (Volatile.Read(ref engineFailure) is { } described)
                    return described;

                if (IsDisposed || Engine.IsFaulted == false)
                    return null;

                var created = new InvalidOperationException($"The engine faulted scope '{Path}': an exception escaped one of its writes, runs or rebuilds.");
                return Interlocked.CompareExchange(ref engineFailure, created, null) ?? created;
            }
        }

        /// <summary>
        /// Gets whether <see cref="Dispose"/> has been called, even while the release waits for live children or a
        /// call in progress. Never true for the root.
        /// </summary>
        public bool IsDisposed => Volatile.Read(ref disposed) != 0;

        /// <summary>
        /// Gets the scope's change stamp. It moves on every effective change that a write, run or freeze of this scope
        /// makes to its own rows, including the rewritten copies of ancestor rows that a merge of one of this scope's
        /// classes makes in that call (the copies replace those rows in this scope's view). Queries, reads and writes
        /// that change nothing never move it. A pop of the root (<see cref="EGraph.Pop"/>) moves the root's once when
        /// the level changed it, and it never goes back.
        /// </summary>
        /// <remarks>
        /// Readable from any thread: read while a call of the scope is in progress on another thread, it may fall in
        /// the middle of that call's changes. A frozen scope's never moves.
        /// </remarks>
        public long Version => Engine.Version;

        /// <summary>
        /// Gets the scope's path, for messages: <c>root</c>, <c>root/scope#2/scope#7</c>.
        /// </summary>
        public string Path { get; }

        /// <summary>
        /// Disposes the scope: never throws. It refuses new calls on the scope at once. The class values it returned stay
        /// usable in its calls already in progress and in its live descendants; outside its subtree they are refused as
        /// disposed. Its local rules and engine state are released once it has no live children (transient query
        /// children included) and no call of it is in progress; whichever thread removes the last obstacle releases it.
        /// A second call does nothing; on the root it does nothing, because the root lives as long as the graph.
        /// </summary>
        /// <remarks>
        /// What the scope drew from the graph stays with the graph: the values it interned (its constants, and the
        /// results of primitives and lattice merges its runs computed) stay in the graph's pools, and the ids and
        /// epochs it used are never handed out again (<see cref="EGraph.Usage"/>). Its own rows, local rules and engine
        /// state are what the release frees.
        /// </remarks>
        public void Dispose()
        {
            if (IsRoot || Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            Origin.Disposed = true;
            TryRelease();
        }

        /// <summary>
        /// Gets the scope's path.
        /// </summary>
        /// <returns>The path.</returns>
        public override string ToString() => Path;

        /// <summary>
        /// Gets the engine side of the scope.
        /// </summary>
        internal ContextEngineScope Engine { get; }

        /// <summary>
        /// Gets the containers the scope sees: its context's container view, made once with the scope, through which the
        /// scope's reads, writes and primitives decode, compare and look up containers of classes. The root's view at the
        /// root, which costs one null test over the root's environments.
        /// </summary>
        internal Relations.ContainerView ContainerView { get; }

        /// <summary>
        /// Gets the container view of <paramref name="scope"/>, or the root's for none: what a container type reads its
        /// cells through when a call that may carry no scope serves one, such as a decode.
        /// </summary>
        /// <param name="scope">The scope, or <c>null</c>.</param>
        /// <returns>The view.</returns>
        internal static Relations.ContainerView ViewOf(Scope? scope) => scope is null ? default : scope.ContainerView;

        /// <summary>
        /// Gets the buffers external functions write during this scope's engine calls: the scope's context's value of the
        /// graph's runtime slot.
        /// </summary>
        internal ScopeRuntime Runtime { get; }

        /// <summary>
        /// Gets the guard of the scope's thread domain: its own, fixed at creation, since every scope is a thread
        /// domain of its own. Enter it through <see cref="EnterGuard"/>.
        /// </summary>
        internal ScopeGuard Guard => guard;

        /// <summary>
        /// Gets or sets the origin of the class values the scope returns. A child's is fixed at its creation. The
        /// root's is the graph's first origin (<see cref="EGraph.RootOrigin"/>) while it holds no push level; only its
        /// push and pop set it, to the push origin of the level a push opens and back to the origin that push replaced
        /// (<see cref="ScopeOrigin"/>). Read without locks.
        /// </summary>
        internal ScopeOrigin Origin
        {
            get => origin;
            set => origin = value;
        }

        /// <summary>
        /// Faults the scope; the first cause is kept.
        /// </summary>
        /// <param name="cause">What faulted it.</param>
        internal void Fault(Exception cause)
        {
#pragma warning disable CS0420 // A volatile field passed by reference: Interlocked keeps its semantics.
            Interlocked.CompareExchange(ref failure, cause, null);
#pragma warning restore CS0420
        }

        /// <summary>
        /// Throws when the scope is disposed or faulted.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The scope is disposed.</exception>
        /// <exception cref="InvalidOperationException">The scope is faulted; the cause is the inner exception.</exception>
        internal void ThrowIfNotUsable()
        {
            if (IsDisposed)
                throw new ObjectDisposedException(Path, $"Scope '{Path}' is disposed.");

            if (Failure is { } cause)
                throw new InvalidOperationException($"Scope '{Path}' is faulted: {cause.Message}", cause);
        }

        /// <summary>
        /// Throws when the scope may not be written or run: inside a run observer, or frozen.
        /// </summary>
        /// <exception cref="InvalidOperationException">The scope may not be written.</exception>
        internal void ThrowIfNotWritable()
        {
            if (guard.InObserver)
                throw new InvalidOperationException("Not allowed inside a run observer");

            if (Engine.IsFrozen)
                throw new InvalidOperationException($"Scope '{Path}' is frozen; write and run in a child of it.");
        }

        /// <summary>
        /// Brings the scope up to date at the entry of a call: its staged writes are flushed (there are none between
        /// calls: every batch flushes before it returns) and its layer is rebuilt against its frozen ancestors; the
        /// root is only made clean. Called on the domain's thread, with its guard held. Cost: one volatile read of the
        /// recorded failure in a child, beyond the engine's own catch-up.
        /// </summary>
        /// <exception cref="Relations.PanicException">The flush of host writes recorded a failure.</exception>
        /// <exception cref="RuleEvaluationException">A merge of the scope's catch-up recorded a failure: a lattice
        /// delegate that threw while the rebuild merged into the scope's layer, which the engine records and does not
        /// throw. The scope is faulted with it.</exception>
        internal void CatchUp()
        {
            // The root is behind its own writes only after a rebuild that ran out of epochs before it finished: every
            // other flush there rebuilds to the end, and takes what its merges recorded or, in a push's catch-up,
            // leaves it for the root's next call that takes a failure. Its catch-up is then that rebuild, which throws
            // OverflowException, since only a pop of the root gives epochs back, and the root a pop restores was saved
            // with nothing left to rebuild: it records nothing and is not checked.
            Engine.EnsureClean();

            // The rebuild records a lattice merge that throws and goes on: the layer kept the old value, so the failure
            // is taken here, at the call that ran the merge, rather than left for the scope's next write.
            if (IsRoot == false && Engine.TryTakeRecordedFailure(out var message))
                throw FaultWith(new Relations.PanicException(message));
        }

        /// <summary>
        /// Enters the guard of the scope's thread domain and returns it. One compare-and-swap.
        /// </summary>
        /// <returns>The guard entered; the caller leaves it with <see cref="ScopeGuard.Exit"/>.</returns>
        /// <exception cref="InvalidOperationException">Another thread is using the domain.</exception>
        internal ScopeGuard EnterGuard()
        {
            guard.Enter(this);
            return guard;
        }

        /// <summary>
        /// Counts a call in progress on the scope: a disposed scope is not released while one runs. One interlocked
        /// increment.
        /// </summary>
        internal void BeginCall() => Interlocked.Increment(ref calls);

        /// <summary>
        /// Counts a call as ended; the last call of a disposed scope releases it.
        /// </summary>
        internal void EndCall()
        {
            if (Interlocked.Decrement(ref calls) == 0 && IsDisposed)
                TryRelease();
        }

        /// <summary>
        /// Enters the scope for a call: refuses user delegates, takes the guard, and checks the scope is usable and has no
        /// open <see cref="Write"/> batch. The caller ends it with <see cref="Exit"/>(<c>true</c>).
        /// </summary>
        /// <exception cref="InvalidOperationException">The call is not allowed now.</exception>
        /// <exception cref="ObjectDisposedException">The scope is disposed.</exception>
        internal void Enter()
        {
            EngineCallMarker.ThrowIfActive();
            EnterGuard();
            BeginCall();
            try
            {
                ThrowIfNotUsable();
                if (openBatch is not null)
                    throw new InvalidOperationException($"Scope '{Path}' has a Write batch open; make its calls through the ScopeWriter.");
            }
            catch
            {
                Exit(true);
                throw;
            }
        }

        /// <summary>
        /// Ends a call: counts it as ended, then leaves the guard when the call took it.
        /// </summary>
        /// <param name="held">Whether the call took the guard.</param>
        internal void Exit(bool held)
        {
            EndCall();
            if (held)
                Guard.Exit();
        }

        /// <summary>
        /// Enters the scope for a read: a frozen scope takes no guard, since its reads are thread-safe; a writable
        /// one is entered as by <see cref="Enter"/>, then brought current. The caller ends it with
        /// <see cref="Exit"/>(result).
        /// </summary>
        /// <returns>Whether the guard was taken.</returns>
        internal bool EnterRead()
        {
            if (Engine.IsFrozen)
            {
                EngineCallMarker.ThrowIfActive();
                BeginCall();
                try
                {
                    ThrowIfNotUsable();
                }
                catch
                {
                    EndCall();
                    throw;
                }

                return false;
            }

            Enter();
            try
            {
                CatchUp();
            }
            catch
            {
                Exit(true);
                throw;
            }

            return true;
        }

        /// <summary>
        /// Enters the scope for one query of an extractor: a frozen scope takes no guard, so any number of extractors
        /// may run on it from any threads; a writable one takes its guard. The caller ends it with
        /// <see cref="Exit"/>(result).
        /// </summary>
        /// <returns>Whether the guard was taken.</returns>
        internal bool EnterExtraction()
        {
            EngineCallMarker.ThrowIfActive();
            var held = Engine.IsFrozen == false;
            if (held)
                EnterGuard();

            BeginCall();
            try
            {
                ThrowIfNotUsable();
            }
            catch
            {
                Exit(held);
                throw;
            }

            return held;
        }

        /// <summary>
        /// Enters the scope for a write or a run: as <see cref="Enter"/>, and the scope must be writable. The caller
        /// ends it with <see cref="Exit"/>(<c>true</c>).
        /// </summary>
        /// <exception cref="InvalidOperationException">The scope may not be written or run now.</exception>
        internal void EnterWrite()
        {
            if (Engine.IsFrozen)
            {
                // A frozen scope takes no guard (its reads are thread-safe), so it is refused before one is taken.
                EngineCallMarker.ThrowIfActive();
                ThrowIfNotUsable();
                ThrowIfNotWritable();
            }

            Enter();
            try
            {
                ThrowIfNotWritable();
                CatchUp();
            }
            catch
            {
                Exit(true);
                throw;
            }
        }

    }

}
