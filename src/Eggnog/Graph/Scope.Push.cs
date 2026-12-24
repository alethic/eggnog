using System;
using System.Diagnostics;
using System.Threading;

namespace Eggnog
{

    public sealed partial class Scope
    {

        /// <summary>
        /// The refusal of a pop that finds no level open: egglog's text (src/lib.rs:2658-2659).
        /// </summary>
        const string PoppedTooMuch = "Tried to pop too much";

        RootFrame? pushed;

        /// <summary>
        /// Gets the token of the innermost push level the root holds open, which a handle defined now records
        /// (<see cref="PushLevel"/>): <c>null</c> while the root holds no level, and on every scope but the root. Read
        /// without locks; a definition reads it under the lock it takes.
        /// </summary>
        internal PushLevel? CurrentLevel => Volatile.Read(ref pushed)?.Level;

        /// <summary>
        /// Gets or sets a test hook that a push calls with the depth of each level it has saved, before it makes the
        /// level's origin: a hook that throws fails the push there, once the engine has saved the level, and the push
        /// then closes the levels it opened. <c>null</c>, the default, calls nothing.
        /// </summary>
        internal Action<int>? PushHook { get; set; }

        /// <summary>
        /// Gets or sets a test hook that a pop calls with the depth of each level it closes, and a failed push's
        /// rollback with the depth of each level the push linked, as each closes it (<see cref="CloseLevel"/>): before
        /// anything of the level is put back, holding the root's guard, the graph's definition lock and the value
        /// store's lock. <c>null</c>, the default, calls nothing.
        /// </summary>
        internal Action<int>? PopHook { get; set; }

        /// <summary>
        /// Sets the frame of the innermost push level the root holds open, or <c>null</c> for none: only the link that
        /// <see cref="CurrentLevel"/> reads. Nothing of the graph is saved or restored and no token is marked popped,
        /// so a test opens and closes a level by hand with it.
        /// </summary>
        /// <param name="frame">The frame, or <c>null</c>.</param>
        internal void SetPushedFrame(RootFrame? frame) => Volatile.Write(ref pushed, frame);

        /// <summary>
        /// Opens <paramref name="count"/> push levels on the writable root, all or none (<see cref="EGraph.Push"/>).
        /// The refusals come first, before any change. The root is then brought up to date holding its guard alone
        /// (<see cref="CatchUpForPush"/>), so the merge functions it runs hold no lock of the graph's; then the
        /// graph's definition lock and the value store's lock (<see cref="ValueStore.DefinitionSync"/>) are taken once
        /// for the call, in the order a sort's definition takes them, and each level is captured and saved under them
        /// (<see cref="OpenLevels"/>), so no definition or registration lands in the middle of a copy.
        /// </summary>
        /// <param name="count">The number of levels to open; at least 0.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
        /// <exception cref="InvalidOperationException">The push is refused, or a merge function staged a write at the
        /// root during its catch-up.</exception>
        /// <exception cref="ObjectDisposedException">The scope is disposed; never the root.</exception>
        /// <exception cref="OverflowException">The clock or the ids ran out during the catch-up.</exception>
        internal void PushLevels(int count)
        {
            Debug.Assert(IsRoot, "only the root pushes");
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            EngineCallMarker.ThrowIfActive();
            if (count == 0)
                return;

            ThrowIfInsideAnotherCall("pushed");

            // Checked before the guard, as a write's refusal of a frozen scope is, since a frozen scope takes none.
            if (IsFrozen)
                throw new InvalidOperationException($"Scope '{Path}' is frozen; a frozen scope cannot be pushed.");

            Enter();
            try
            {
                // A freeze on another thread can take the guard between the test above and the enter.
                if (IsFrozen)
                    throw new InvalidOperationException($"Scope '{Path}' is frozen; a frozen scope cannot be pushed.");

                CatchUpForPush();
                lock (Graph.DefinitionLock)
                {
                    lock (Graph.Values.DefinitionSync)
                        OpenLevels(count);
                }
            }
            finally
            {
                Exit(true);
            }
        }

        /// <summary>
        /// Closes <paramref name="count"/> push levels of the writable root, the innermost first
        /// (<see cref="EGraph.Pop"/>): the refusals, before any change, then each level's restore under the graph's
        /// definition lock and the value store's lock, taken once for the call (<see cref="CloseLevel"/>). With fewer
        /// levels open, the call closes those and throws, and the levels closed stay closed, as egglog's pop loop
        /// leaves them (src/lib.rs:1656-1667).
        /// </summary>
        /// <param name="count">The number of levels to close; at least 0.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
        /// <exception cref="InvalidOperationException">The pop is refused, or fewer than <paramref name="count"/>
        /// levels were open.</exception>
        /// <exception cref="ObjectDisposedException">The scope is disposed; never the root.</exception>
        internal void PopLevels(int count)
        {
            Debug.Assert(IsRoot, "only the root pops");
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            EngineCallMarker.ThrowIfActive();
            if (count == 0)
                return;

            ThrowIfInsideAnotherCall("popped");

            // A frozen root holds no level: a root that holds one does not freeze, and a frozen one never pushes.
            if (IsFrozen)
                throw new InvalidOperationException(PoppedTooMuch);

            Enter();
            try
            {
                if (IsFrozen)
                    throw new InvalidOperationException(PoppedTooMuch);

                // No catch-up: the restore takes the root as it is and drops the writes staged at it, as egglog's pop
                // drops the e-graph it replaces, so a root whose clock or ids ran out inside a level still pops.
                lock (Graph.DefinitionLock)
                {
                    lock (Graph.Values.DefinitionSync)
                    {
                        for (var i = 0; i < count; i++)
                            CloseLevel(pushed ?? throw new InvalidOperationException(PoppedTooMuch), faultOnFailure: true);
                    }
                }
            }
            finally
            {
                Exit(true);
            }
        }

        /// <summary>
        /// Refuses a push or pop under a definition's locks or from inside another call of the root's thread domain:
        /// from a user delegate that a definition runs under the graph's definition lock or the value store's lock,
        /// such as a constant's <c>Equals</c> or <c>GetHashCode</c>, which run with no marker set while constants are
        /// interned and where a push would copy a catalog in the middle of the definition, but not from one it runs
        /// before it takes them, such as the define callback of a ruleset's rule or of a query; from a run observer; or
        /// from another call of the domain, such as a query callback, a write's, or the define callback of a rule local
        /// to the root, which runs under the root's guard.
        /// </summary>
        /// <param name="verb">The participle for the message: <c>pushed</c> or <c>popped</c>.</param>
        /// <exception cref="InvalidOperationException">The call is refused.</exception>
        void ThrowIfInsideAnotherCall(string verb)
        {
            if (Monitor.IsEntered(Graph.DefinitionLock) || Monitor.IsEntered(Graph.Values.DefinitionSync))
                throw new InvalidOperationException("Not allowed from a user delegate that a definition runs, such as a constant's Equals or GetHashCode");

            if (Guard.Depth > 0)
            {
                if (Guard.InObserver)
                    throw new InvalidOperationException("Not allowed inside a run observer");

                throw new InvalidOperationException($"Scope '{Path}' cannot be {verb} from inside another call of its thread domain.");
            }
        }

        /// <summary>
        /// Brings the root up to date for a push, holding its guard alone, as the engine's save would
        /// (<see cref="ContextEngineScope.CatchUpForSave"/>): the writes staged at the root are merged and the root is
        /// rebuilt, so a merge function's call on another thread that defines or registers proceeds rather than waits
        /// for a lock the push holds. A failure a merge records here stays recorded, as one recorded earlier and not
        /// yet taken does, the runtime's record of it with the engine's, since egglog's push takes no panic
        /// (src/lib.rs:704-709): the root's next call that takes a failure reports it, inside the level or after its
        /// pop, as egglog's next <c>run_rules</c> does (egglog-bridge/src/lib.rs:597-599). Only a stale record is
        /// dropped first (<see cref="ContextEngineScope.DropStaleFailure"/>), so that a failure here keeps its detail.
        /// </summary>
        /// <exception cref="InvalidOperationException">A merge function staged a write at the root.</exception>
        /// <exception cref="OverflowException">The clock or the ids ran out: the root is as a failed flush or rebuild
        /// leaves it, and not faulted.</exception>
        void CatchUpForPush()
        {
            Engine.DropStaleFailure();
            Engine.CatchUpForSave();
            if (Engine.IsClean == false)
                throw new InvalidOperationException("A merge function staged a write at the root while the push brought it up to date, and the push opened no level; push again.");
        }

        /// <summary>
        /// Opens the levels of a push under the root's guard, the graph's definition lock and the value store's lock,
        /// all or none. Each level's frame is captured (<see cref="CaptureFrame"/>), the engine saves the root
        /// (<see cref="Relations.EGraph.SaveRoot"/>), the level's push origin is made with the id counter the copy
        /// holds, and the level is linked last, by two reference writes, so a level is linked only once nothing can
        /// fail. A failure closes what the call opened (<see cref="RollBack"/>) and is rethrown.
        /// </summary>
        /// <param name="count">The number of levels to open; at least 1.</param>
        void OpenLevels(int count)
        {
            var opened = 0;
            RootFrame? saved = null;
            try
            {
                for (; opened < count; opened++)
                {
                    var frame = CaptureFrame();
                    frame.Snapshot = Graph.Engine.SaveRoot();
                    saved = frame;
                    PushHook?.Invoke(frame.Level.Depth);
                    var origin = new ScopeOrigin(Graph, Origin, Path, frame.Snapshot.IdCounter);
                    Volatile.Write(ref pushed, frame);
                    Origin = origin;
                    saved = null;
                }
            }
            catch (Exception failure)
            {
                RollBack(saved, opened, failure);
                throw;
            }
        }

        /// <summary>
        /// Captures the frame of the level a push opens next, under the root's guard, the graph's definition lock and
        /// the value store's lock (<see cref="RootFrame"/>): the live owners first, the queries that are not disposed,
        /// each read under its lock, and the schedulers, which the push's drain spares
        /// (<see cref="EGraph.DrainForPush"/>); then the drain; then the rest, with those owners as the frame's queries
        /// and schedulers. Copies only, and no user code. Nothing is linked, so a failure opens no level.
        /// </summary>
        /// <returns>The frame, with no snapshot yet.</returns>
        RootFrame CaptureFrame()
        {
            var previous = pushed;
            var frame = new RootFrame(new PushLevel((previous?.Level.Depth ?? 0) + 1))
            {
                Previous = previous,
                Origin = Origin,
            };

            Graph.CaptureLiveQueries(frame);
            Graph.CaptureLiveSchedulers(frame);
            Graph.DrainForPush(frame.LiveOwners());
            Graph.CaptureDefinitions(frame);
            CaptureLocalRules(frame);
            Graph.CaptureSchedulers(frame);
            Graph.CaptureLowering(frame);
            CaptureSchedulerStates(frame);
            Graph.Values.CaptureTypes(frame);
            Graph.CaptureContainers(frame);
            Graph.Extraction.CaptureConstructors(frame);

            // Every root write takes the guard, which the push has held since its catch-up, so the save's own catch-up
            // merges nothing and runs no merge function under the locks held here.
            Debug.Assert(Engine.Context.NeedsCatchUp == false, "The root has work to catch up after the push's catch-up.");
            return frame;
        }

        /// <summary>
        /// Closes what a failed push opened, under the locks it holds: the level saved and not linked, whose save the
        /// engine restores at once, then the levels the call linked, innermost first, each as a pop closes it
        /// (<see cref="CloseLevel"/>). Each restore raises the engine's restore count, so the extractors made before
        /// the push are stale, as after a pop. A failure here faults the root, since the levels it did not close stay
        /// open, and is thrown with the push's failure as its inner exception.
        /// </summary>
        /// <param name="saved">The frame the engine saved and the call did not link; <c>null</c> for none.</param>
        /// <param name="opened">The number of levels the call linked.</param>
        /// <param name="failure">The push's failure.</param>
        /// <exception cref="InvalidOperationException">The levels could not be closed; the root is faulted.</exception>
        void RollBack(RootFrame? saved, int opened, Exception failure)
        {
            try
            {
                if (saved is not null)
                    Graph.Engine.RestoreRoot(saved.Snapshot);

                for (; opened > 0; opened--)
                    CloseLevel(pushed!, faultOnFailure: false);
            }
            catch (Exception rollback)
            {
                var fault = new InvalidOperationException(
                    $"Scope '{Path}' could not close the push levels of a push that failed: {rollback.GetType().Name}: {rollback.Message}",
                    failure);
                Fault(fault);
                throw fault;
            }
        }

        /// <summary>
        /// Closes the innermost open level, under the root's guard, the graph's definition lock and the value store's
        /// lock, as egglog's pop puts back the copy its push kept (src/lib.rs:715-728). The owners the frame lacks,
        /// each defined inside the level, are collected first, before the frame's catalogs replace the live ones and
        /// hide them. The engine then restores its copy of the root (<see cref="Relations.EGraph.RestoreRoot"/>), which
        /// takes the root as it is and drops the writes staged at it; the level is unlinked; the catalogs are put back
        /// as the frame holds them; the level is marked popped, then the owners collected first are marked popped too;
        /// and the root gets back the origin the push replaced. A failure before the restore changes nothing. After it
        /// every step is a reference write, a refill, a removal, a flag write or a wait for a lock that a call on
        /// another thread may hold, such as a query's, so only running out of memory, or an interrupt of the thread
        /// while it waits, fails one, which leaves the engine at the push and the catalogs partly put back.
        /// </summary>
        /// <param name="frame">The frame of the innermost open level.</param>
        /// <param name="faultOnFailure">Whether a failure after the restore faults the root here; a failed push's
        /// rollback faults it itself.</param>
        void CloseLevel(RootFrame frame, bool faultOnFailure)
        {
            PopHook?.Invoke(frame.Level.Depth);
            var schedulers = Graph.CollectPoppedSchedulers(frame);
            var queries = Graph.CollectPoppedQueries(frame);
            Graph.Engine.RestoreRoot(frame.Snapshot);
            try
            {
                Volatile.Write(ref pushed, frame.Previous);
                Graph.RestoreDefinitions(frame);
                RestoreLocalRules(frame);
                Graph.RestoreLowering(frame);
                Graph.RestoreQueries(frame);
                Graph.RestoreSchedulers(frame);
                RestoreSchedulerStates(frame);
                Graph.Values.RestoreTypes(frame);
                Graph.RestoreContainers(frame);
                Graph.Extraction.RestoreConstructors(frame);
                frame.Level.MarkPopped();
                foreach (var scheduler in schedulers)
                    scheduler.MarkPopped();

                foreach (var query in queries)
                    query.MarkPopped();

                Origin = frame.Origin;
            }
            catch (Exception failure) when (faultOnFailure)
            {
                Fault(failure);
                throw;
            }
        }

    }

}
