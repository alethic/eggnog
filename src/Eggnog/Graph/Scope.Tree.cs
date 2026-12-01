using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Eggnog
{

    public sealed partial class Scope
    {

        readonly object childrenLock = new();
        readonly List<Scope> children = new();
        int transientChildren;
        bool released;
        CompiledRule[] localCompiled = Array.Empty<CompiledRule>();
        ReadOnlyCollection<Rule> localRulesView = Array.AsReadOnly(Array.Empty<Rule>());

        /// <summary>
        /// Gets the parent scope; <c>null</c> for the root.
        /// </summary>
        public Scope? Parent { get; }

        /// <summary>
        /// Gets whether the scope is frozen: it never changes again; reads, queries and extractors on it are
        /// thread-safe, and it may have children (<see cref="CreateChild"/>), which each have their own thread domain
        /// and may run concurrently.
        /// </summary>
        public bool IsFrozen => Engine.IsFrozen;

        /// <summary>
        /// Gets whether the scope was released: disposed, with no live child, transient child or call in progress left
        /// to defer it, its local rules freed and its engine state disposed. Readable from any thread.
        /// </summary>
        internal bool IsReleased
        {
            get
            {
                lock (childrenLock)
                    return released;
            }
        }

        /// <summary>
        /// Gets the live children made by <see cref="CreateChild"/>, in creation order (a snapshot). Disposed children
        /// are not listed, even while their release waits, nor are the transient children made for queries on a frozen
        /// scope.
        /// </summary>
        public IReadOnlyList<Scope> Children
        {
            get
            {
                lock (childrenLock)
                {
                    var live = new List<Scope>(children.Count);
                    foreach (var child in children)
                        if (child.IsDisposed == false)
                            live.Add(child);

                    return live.AsReadOnly();
                }
            }
        }

        /// <summary>
        /// Gets the rules defined on this scope with <see cref="DefineRule"/>, in definition order (a snapshot).
        /// </summary>
        public IReadOnlyList<Rule> LocalRules => Volatile.Read(ref localRulesView);

        /// <summary>
        /// Creates a child of this frozen scope: it starts as a copy of this scope and costs in proportion to what it
        /// touches. Thread-safe: each child has a thread domain of its own, so the children of a scope may be used on
        /// threads of their own at once. A writable scope has no children: freeze it first (<see cref="Freeze"/>).
        /// </summary>
        /// <remarks>
        /// A writable scope is refused before the call enters it: it stays as it was, usable, with no new child and its
        /// <see cref="Version"/> unmoved.
        /// </remarks>
        /// <param name="options">The child's options; <c>null</c> for <see cref="ScopeOptions.Default"/>.</param>
        /// <returns>The child.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The options' degree of parallelism is negative.</exception>
        /// <exception cref="ObjectDisposedException">The scope is disposed.</exception>
        /// <exception cref="InvalidOperationException">The scope is writable or faulted; or the call comes from a run
        /// observer (a structural call), or from a primitive, lattice, filter or cost function.</exception>
        /// <exception cref="OverflowException">The graph has run out of epochs (<see cref="EGraph.Usage"/>): no child is
        /// created, the scope is not faulted, and from then on the graph creates no child at all.</exception>
        public Scope CreateChild(ScopeOptions? options = null)
        {
            if (options?.DegreeOfParallelism is < 0)
                throw new ArgumentOutOfRangeException(nameof(options), options.DegreeOfParallelism, "The degree of parallelism must not be negative.");

            // A frozen scope stays frozen, so one read as frozen here is entered as one, without its guard.
            if (IsFrozen == false)
                RefuseWritableParent();

            var held = EnterRead();
            try
            {
                var contextOptions = new Relations.ContextOptions
                {
                    Parallelism = options?.DegreeOfParallelism is { } degree ? EGraph.Parallelism(degree) : null,
                    InheritWatermarks = Graph.InheritWatermarks,
                };

                lock (childrenLock)
                {
                    if (IsDisposed)
                        throw new ObjectDisposedException(Path, $"Scope '{Path}' is disposed.");

                    var engine = CreateEngineChild(contextOptions);
                    var path = Path + "/scope#" + Graph.NextScopeSerial().ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var child = new Scope(this, engine, path);
                    children.Add(child);
                    return child;
                }
            }
            finally
            {
                Exit(held);
            }
        }

        /// <summary>
        /// Refuses <see cref="CreateChild"/> on this writable scope, after the checks the call makes as every call into
        /// a scope does: one from a primitive, lattice, filter or cost function, a disposed or faulted scope, and one
        /// from a run observer of this scope throw as they would. Nothing is entered, flushed, rebuilt or created, so
        /// the scope stays as it was.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The scope is disposed.</exception>
        /// <exception cref="InvalidOperationException">Otherwise, always.</exception>
        [DoesNotReturn]
        void RefuseWritableParent()
        {
            EngineCallMarker.ThrowIfActive();
            ThrowIfNotUsable();

            // A run observer runs on the thread that holds the running scope's guard, so only that thread can be inside
            // one of this scope's observers.
            if (Guard.Depth > 0 && Guard.InObserver)
                throw new InvalidOperationException("Not allowed inside a run observer");

            throw new InvalidOperationException($"Scope '{Path}' is writable; freeze it before creating a child of it.");
        }

        /// <summary>
        /// Freezes the scope: the engine flushes, rebuilds, below the root plans the rules this scope's descendants can
        /// run on its statistics, and freezes storage. The scope never changes again: its local rules are fixed, and
        /// children of it may be created (<see cref="CreateChild"/>). A second call does nothing.
        /// </summary>
        /// <remarks>
        /// Freezing compacts the scope's tables. A table keeps the rows that later writes replaced until it compacts:
        /// when they outnumber the rows still current and number more than 16, and always when its scope freezes.
        /// </remarks>
        /// <exception cref="ObjectDisposedException">The scope is disposed.</exception>
        /// <exception cref="InvalidOperationException">The scope is faulted or in use on another thread; or the call
        /// comes from a run observer ("Not allowed inside a run observer"), from inside another call of its thread
        /// domain (a query callback, a write), or from a primitive, lattice, filter or cost function.</exception>
        /// <exception cref="RuleEvaluationException">Below the root, a merge failure that an earlier write or run left
        /// pending when the graph's epochs ran out in its rebuild (<see cref="IsFaulted"/>); the scope is then
        /// faulted.</exception>
        /// <exception cref="OverflowException">The graph has run out of epochs (<see cref="EGraph.Usage"/>) while the freeze
        /// brought the scope up to date: the scope is neither frozen nor faulted.</exception>
        public void Freeze()
        {
            EngineCallMarker.ThrowIfActive();
            if (IsFrozen)
                return;

            if (Guard.Depth > 0)
            {
                if (Guard.InObserver)
                    throw new InvalidOperationException("Not allowed inside a run observer");

                throw new InvalidOperationException($"Scope '{Path}' cannot be frozen from inside another call of its thread domain.");
            }

            Enter();
            try
            {
                if (IsFrozen)
                    return;

                // A scope with a writable parent is caught up first, as a call into a scope is, and then refused.
                CatchUpUnderWritableParent();
                if (Parent is { IsFrozen: false })
                    throw new InvalidOperationException("A scope can be frozen only once its parent is");

                // A child catches up with what its parent wrote before it froze, left out of Version as at any entry.
                // The root is left to the engine's freeze, which rebuilds it.
                if (IsRoot == false)
                {
                    Runtime.TakeFailure();
                    try
                    {
                        CatchUp();
                    }
                    catch (Relations.PanicException panic)
                    {
                        throw FaultWith(panic);
                    }
                }

                // The engine freezes under the definition lock: every root definition and registration decides between
                // its writable path and the frozen root's append by reading Root.IsFrozen under that lock, so the root
                // cannot freeze between that read and the definition. Below the root, the lock also keeps the
                // schedulers' rules that the freeze lists to plan registered until the engine has planned them: a
                // scope's release frees the scheduled forms of its local rules, and a scheduler's removal gives up its
                // rules, under that lock.
                lock (Graph.DefinitionLock)
                    FreezeEngine();

                // Each child subtree that shares this scope's guard gets a guard of its own, as the engine gives each a
                // domain of its own when the parent freezes. This thread holds the shared guard and no other call of
                // the domain is in progress, so none of those subtrees is in use. A child that another thread created
                // once the engine context froze (IsFrozen was already true) has a guard of its own, which a call may
                // hold: it keeps it.
                var shared = Guard;
                lock (childrenLock)
                    foreach (var child in children)
                        if (ReferenceEquals(child.Guard, shared))
                            child.AssignGuard(new ScopeGuard());
            }
            finally
            {
                Exit(true);
            }
        }

        /// <summary>
        /// Defines a rule local to this scope: active in it and its descendants, scheduled with
        /// <paramref name="ruleset"/>. The engine rule is global; only the schedule's choice of rules makes it local.
        /// Its class constants may come from this scope or its ancestors. It is freed when the scope is released.
        /// </summary>
        /// <remarks>
        /// Its value constants are interned when it is defined, into the graph's pools, which every scope shares: they
        /// stay interned after the rule is freed (<see cref="ValueStore.InternedCount"/>). A host that defines rules per
        /// request keeps the pools flat only by reusing their constants.
        /// </remarks>
        /// <param name="ruleset">The ruleset that schedules it.</param>
        /// <param name="name">The rule's name.</param>
        /// <param name="define">Collects the rule.</param>
        /// <returns>The rule.</returns>
        /// <exception cref="ArgumentException">The ruleset belongs to another graph, or the name is empty.</exception>
        /// <exception cref="InvalidOperationException">The scope is frozen, faulted, or in use on another thread; or the
        /// call comes from a primitive, lattice, filter or cost function.</exception>
        /// <exception cref="ObjectDisposedException">The scope is disposed.</exception>
        /// <exception cref="RuleDefinitionException">The rule is not valid; nothing is registered.</exception>
        public Rule DefineRule(Ruleset ruleset, string name, Action<RuleBuilder> define)
        {
            ArgumentNullException.ThrowIfNull(ruleset);
            NameRules.ValidateName(name, nameof(name));
            ArgumentNullException.ThrowIfNull(define);
            if (ReferenceEquals(ruleset.Graph, Graph) == false)
                throw new ArgumentException($"Ruleset '{ruleset.Name}' belongs to another graph.", nameof(ruleset));

            EngineCallMarker.ThrowIfActive();
            ThrowIfNotUsable();
            if (IsFrozen)
                throw new InvalidOperationException($"Scope '{Path}' is frozen; its local rules are fixed");

            Enter();
            try
            {
                if (IsFrozen)
                    throw new InvalidOperationException($"Scope '{Path}' is frozen; its local rules are fixed");

                if (Guard.InObserver)
                    throw new InvalidOperationException("Not allowed inside a run observer");

                // A scope whose parent is writable is brought up to date first, so that a failure of its catch-up fails
                // the definition; a child of a frozen scope is caught up at its next read, write, run, CreateChild or
                // Freeze (see the remarks on Scope).
                CatchUpUnderWritableParent();
                var builder = new RuleBuilder(Graph, name);
                try
                {
                    define(builder);
                }
                finally
                {
                    builder.Close();
                }

                lock (Graph.DefinitionLock)
                {
                    var rule = RuleCompiler.Compile(Graph, builder.Draft, ruleset, this);
                    AddLocal(rule);
                    return rule.Rule;
                }
            }
            finally
            {
                Exit(true);
            }
        }

        /// <summary>
        /// Defines egglog's <c>birewrite</c> as two rules local to this scope, as
        /// <see cref="Ruleset.DefineBiRewrite{TSort}"/> defines two global ones: <c>{name}=&gt;</c> rewrites the left side
        /// to the right, and <c>{name}&lt;=</c> the right side to the left, each under the same conditions and local as
        /// <see cref="DefineRule"/> makes a rule. Both are compiled before either is registered.
        /// </summary>
        /// <typeparam name="TSort">The sort of both sides.</typeparam>
        /// <param name="ruleset">The ruleset that schedules them.</param>
        /// <param name="name">The name the two rules' names start with.</param>
        /// <param name="define">Called once for each rule with its builder: declares the variables, adds the conditions
        /// (When and Where) and returns the two sides, each of which must be a pattern.</param>
        /// <returns>The two rules.</returns>
        /// <exception cref="ArgumentException">The ruleset belongs to another graph, or the name is empty.</exception>
        /// <exception cref="InvalidOperationException">As for <see cref="DefineRule"/>.</exception>
        /// <exception cref="ObjectDisposedException">The scope is disposed.</exception>
        /// <exception cref="RuleDefinitionException">A rule is not valid; nothing is registered.</exception>
        public (Rule Forward, Rule Backward) DefineBiRewrite<TSort>(Ruleset ruleset, string name,
            Func<RuleBuilder, (Term<TSort> Left, Term<TSort> Right)> define)
            where TSort : struct, ISort<TSort>
        {
            ArgumentNullException.ThrowIfNull(ruleset);
            NameRules.ValidateName(name, nameof(name));
            ArgumentNullException.ThrowIfNull(define);
            if (ReferenceEquals(ruleset.Graph, Graph) == false)
                throw new ArgumentException($"Ruleset '{ruleset.Name}' belongs to another graph.", nameof(ruleset));

            EngineCallMarker.ThrowIfActive();
            ThrowIfNotUsable();
            if (IsFrozen)
                throw new InvalidOperationException($"Scope '{Path}' is frozen; its local rules are fixed");

            Enter();
            try
            {
                if (IsFrozen)
                    throw new InvalidOperationException($"Scope '{Path}' is frozen; its local rules are fixed");

                if (Guard.InObserver)
                    throw new InvalidOperationException("Not allowed inside a run observer");

                CatchUpUnderWritableParent();
                var (forward, backward) = BiRewrite.Draft(Graph, name, define);
                lock (Graph.DefinitionLock)
                {
                    var (first, second) = BiRewrite.Compile(Graph, forward, backward, ruleset, this);
                    AddLocal(first);
                    AddLocal(second);
                    return (first.Rule, second.Rule);
                }
            }
            finally
            {
                Exit(true);
            }
        }

        /// <summary>
        /// Appends a compiled local rule, copy-on-write. Called under the graph's definition lock.
        /// </summary>
        /// <param name="rule">The rule.</param>
        void AddLocal(CompiledRule rule)
        {
            var nextCompiled = new CompiledRule[localCompiled.Length + 1];
            localCompiled.CopyTo(nextCompiled, 0);
            nextCompiled[^1] = rule;
            var nextRules = new Rule[nextCompiled.Length];
            for (var i = 0; i < nextRules.Length; i++)
                nextRules[i] = nextCompiled[i].Rule;

            Volatile.Write(ref localCompiled, nextCompiled);
            Volatile.Write(ref localRulesView, Array.AsReadOnly(nextRules));
        }

        /// <summary>
        /// Gets the compiled local rules, in definition order (a snapshot read without locks).
        /// </summary>
        internal CompiledRule[] LocalCompiled => Volatile.Read(ref localCompiled);

        /// <summary>
        /// Creates a transient child for one query on this frozen scope: a new engine child, counted in this scope's
        /// transient children so that it defers the release, and not listed in <see cref="Children"/>. Its runtime's
        /// owner is this scope, so that the classes a query returns carry this scope's origin. Thread-safe.
        /// </summary>
        /// <returns>The child's engine side; give it back with <see cref="ReleaseTransient"/>.</returns>
        /// <exception cref="ObjectDisposedException">The scope is disposed.</exception>
        internal ContextEngineScope CreateTransient()
        {
            lock (childrenLock)
            {
                if (IsDisposed)
                    throw new ObjectDisposedException(Path, $"Scope '{Path}' is disposed.");

                var child = CreateEngineChild(new Relations.ContextOptions { InheritWatermarks = Graph.InheritWatermarks });
                child.Runtime.Owner = this;
                transientChildren++;
                return child;
            }
        }

        /// <summary>
        /// Disposes a transient child made by <see cref="CreateTransient"/>, then releases this scope if it is disposed and
        /// nothing else defers it. Never throws.
        /// </summary>
        /// <param name="child">The transient child.</param>
        internal void ReleaseTransient(ContextEngineScope child)
        {
            // A transient child holds no container itself: its query reads containers as this scope does.
            System.Diagnostics.Debug.Assert(child.Context.Context.ContainerLayers is not { IsEmpty: false }, "a transient child holds container layers");
            try
            {
                child.Dispose();
            }
            catch (InvalidOperationException)
            {
                // A transient child has no children and runs nothing once its query ends; nothing can refuse it here.
            }

            lock (childrenLock)
                transientChildren--;

            if (IsDisposed)
                TryRelease();
        }

        /// <summary>
        /// Releases the scope once nothing defers it: it must be disposed, have no live or transient children and no
        /// call in progress, and its thread domain must not be in use on another thread (then the release is handed to the
        /// domain's guard, whose last exit runs it). The release frees the local rules' variants, disposes the engine
        /// context, leaves the parent, and releases the parent if it is disposed. Runs on whichever thread removes the last
        /// obstacle; never throws; idempotent.
        /// </summary>
        internal void TryRelease()
        {
            // A loop up the chain rather than a recursion through the parent's release, so a chain of disposed scopes of
            // any depth needs no more stack than one level.
            for (var scope = this; scope is not null; scope = scope.TryReleaseOne())
            {

            }
        }

        /// <summary>
        /// Releases this scope alone, as <see cref="TryRelease"/> describes, and returns its parent when the release left
        /// it and the parent is disposed, for the caller to release next; <c>null</c> otherwise.
        /// </summary>
        Scope? TryReleaseOne()
        {
            if (IsRoot || IsDisposed == false)
                return null;

            // Inside an engine call of this scope's domain (a primitive that disposed it, say), the engine would refuse
            // the disposal as re-entrant: the domain's last exit runs it instead.
            if (Engine.Context.Context.Domain.Depth > 0)
            {
                Guard.DeferRelease(this);
                return null;
            }

            ScopeGuard entered;
            var spinner = new SpinWait();
            while (true)
            {
                lock (childrenLock)
                {
                    if (released || children.Count > 0 || transientChildren > 0 || Volatile.Read(ref calls) > 0)
                        return null;
                }

                entered = Guard;
                if (entered.TryEnterForRelease())
                {
                    // A freeze of the nearest writable ancestor may have given this scope a new guard meanwhile.
                    if (ReferenceEquals(entered, Guard))
                        break;

                    entered.ExitAfterRelease();
                    continue;
                }

                // The domain is busy on another thread, for a call or another release: its last exit runs this release. If
                // it was left meanwhile, the exit may already have taken the list, so try again.
                entered.DeferRelease(this);
                if (entered.IsHeldByAnotherThread)
                    return null;

                spinner.SpinOnce();
            }

            try
            {
                lock (childrenLock)
                {
                    if (released || children.Count > 0 || transientChildren > 0 || Volatile.Read(ref calls) > 0)
                        return null;

                    released = true;
                }

                foreach (var rule in LocalCompiled)
                    rule.Variants.Free(Graph);

                Graph.ForgetScheduledRules(LocalCompiled);

                try
                {
                    Engine.Dispose();
                }
                catch (InvalidOperationException)
                {
                    // Disposal never throws. The checks above leave nothing that can refuse it.
                }
            }
            finally
            {
                entered.ExitAfterRelease();
            }

            var parent = Parent!;
            lock (parent.childrenLock)
                parent.children.Remove(this);

            return parent.IsDisposed ? parent : null;
        }

        /// <summary>
        /// Gives this scope and its descendants a new guard: the subtree becomes its own thread domain, after its parent
        /// froze, as the engine gives the subtree's contexts a domain of their own.
        /// </summary>
        void AssignGuard(ScopeGuard next)
        {
            // A walk with a work list, not a recursion, so a subtree of any depth needs no more stack than one level.
            var work = new Stack<Scope>();
            work.Push(this);
            while (work.TryPop(out var scope))
            {
                scope.guard = next;
                lock (scope.childrenLock)
                    foreach (var child in scope.children)
                        work.Push(child);
            }
        }

        /// <summary>
        /// Creates an engine child, turning a failure recorded on this scope into a <see cref="RuleEvaluationException"/>
        /// that faults it.
        /// </summary>
        ContextEngineScope CreateEngineChild(Relations.ContextOptions options)
        {
            Runtime.TakeFailure();
            try
            {
                return Engine.CreateChild(options);
            }
            catch (Relations.PanicException panic)
            {
                throw FaultWith(panic);
            }
        }

        /// <summary>
        /// Freezes the engine context, planning a chosen set of rules: none for the root, whose statistics are empty by
        /// design; otherwise the default variants of every rule a descendant can run: every global rule, the local
        /// rules of this scope and its ancestors, the schedulers' query and action rules, and every live query. Sibling
        /// scopes' local rules are left to be planned on their own statistics. The listed queries are held
        /// (<see cref="CompiledQuery.Acquire"/>) until the engine has frozen, so a query disposed on another thread
        /// meanwhile cannot free a listed variant; one disposed before the list is built is left out. The schedulers'
        /// rules, the scheduled forms of a sibling's local rules among them, are listed and planned under the
        /// definition lock the caller holds, under which a scope's release frees the scheduled forms of its local rules
        /// and a scheduler's removal gives up its rules, so none is freed meanwhile. Global rules and ancestors' local
        /// rules are never freed while this scope lives.
        /// </summary>
        void FreezeEngine()
        {
            var held = new List<CompiledQuery>();
            try
            {
                var plans = IsRoot ? new List<Relations.EGraphRuleId>() : CollectPlanRules(held);
                Runtime.TakeFailure();
                try
                {
                    Engine.Freeze(plans);
                }
                catch (Relations.PanicException panic)
                {
                    throw FaultWith(panic);
                }
            }
            finally
            {
                foreach (var query in held)
                    query.Release();
            }
        }

        /// <summary>
        /// Lists the default variants of the rules this scope's descendants can run, holding each listed query in
        /// <paramref name="held"/>.
        /// </summary>
        List<Relations.EGraphRuleId> CollectPlanRules(List<CompiledQuery> held)
        {
            var plans = new List<Relations.EGraphRuleId>();
            var seen = new HashSet<Relations.EGraphRuleId>();
            void Add(LoweredRule? variant)
            {
                if (variant is not null && seen.Add(variant.Id))
                    plans.Add(variant.Id);
            }

            foreach (var ruleset in Graph.Rulesets)
                foreach (var rule in ruleset.Compiled)
                    Add(rule.Variants.Default);

            for (var scope = this; scope is not null; scope = scope.Parent)
                foreach (var rule in scope.LocalCompiled)
                    Add(rule.Variants.Default);

            // Schedulers' query and action rules, so that siblings stepping them share one plan.
            Graph.AddScheduledPlanRules(Add);

            foreach (var query in Graph.Queries)
            {
                var compiled = query.Compiled;
                try
                {
                    compiled.Acquire();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed meanwhile: its variants may be freed at any moment, and no descendant can run it.
                    continue;
                }

                held.Add(compiled);
                Add(compiled.Variants.Default);
            }

            return plans;
        }

        /// <summary>
        /// Turns a failure the engine recorded on this scope into a <see cref="RuleEvaluationException"/>, with the
        /// runtime's record of it when there is one, and faults the scope.
        /// </summary>
        /// <param name="panic">The engine's panic.</param>
        /// <returns>The exception, to throw.</returns>
        internal RuleEvaluationException FaultWith(Relations.PanicException panic)
        {
            var exception = FailWith(panic);
            Fault(exception);
            return exception;
        }

        /// <summary>
        /// Turns a failure the engine recorded on this scope into a <see cref="RuleEvaluationException"/>, as
        /// <see cref="FaultWith"/> does, but leaves the scope usable: egglog's failed run or command, whose writes the
        /// engine merged and rebuilt before it threw, after which egglog's e-graph goes on.
        /// </summary>
        /// <param name="panic">The engine's panic.</param>
        /// <returns>The exception, to throw.</returns>
        internal RuleEvaluationException FailWith(Relations.PanicException panic)
        {
            var failure = Runtime.TakeFailure();
            return new RuleEvaluationException(failure?.RuleName, failure?.Bindings, failure?.What ?? panic.PanicMessage, failure?.Exception ?? panic);
        }

    }

}
