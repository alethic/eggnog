using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Eggnog
{

    /// <summary>
    /// A theory and its database: column types, tables, rulesets, queries, and the root of a tree of scopes.
    /// Holds only managed memory; not disposable.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Threads: rule, ruleset and query definitions may be made from any thread at any time and take part from the next
    /// iteration of every run, in the iterations where they may run. A table definition may be made from any thread
    /// once the root is frozen; while it is not, it throws <see cref="InvalidOperationException"/> if another thread is
    /// using the root at that moment. Sorts and value types may be registered from any thread. While a push or pop of
    /// the root (<see cref="Push"/>, <see cref="Pop"/>) copies or restores the graph, the rulesets, global rules,
    /// queries, sorts, value types and container types of a kind whose environment is registered that other threads
    /// define, and the schedulers they add or remove, wait for it. A rule local to the root throws while a push or pop
    /// runs, as while a run uses the root; a table definition, the first container type of a kind or the first of a
    /// kind that holds classes throws so when it comes before the copy, while a push brings the root up to date, and
    /// one that comes during the copy or restore waits for it, then throws if the push or pop still holds the root, and
    /// otherwise proceeds. User delegates the engine invokes (primitives, lattices, filters, cost functions) must not
    /// call into a graph.
    /// </para>
    /// <para>
    /// Every scope is a context of one e-graph, the <see cref="Root"/> included, and a child costs in proportion to
    /// what it touches. A graph defined with nothing written at its root serves an empty frozen root, a frozen
    /// scope per schema (children of the root), and a transient child per query beneath it.
    /// </para>
    /// <para>
    /// Push and pop: <see cref="Push"/> and <see cref="Pop"/> are egglog's, at the writable root. The tables, rulesets,
    /// rules, queries, schedulers, sorts and value and container types defined while the root holds a push level belong
    /// to that level and go at its pop, so their names may be used again; a query disposed or a scheduler removed while
    /// the level is open comes back at its pop; and the ids, epochs and scheduler numbers given out while it is open
    /// are given out again after it. A definition or registration that waits for a push or pop on another thread
    /// belongs to the level open when it lands.
    /// </para>
    /// </remarks>
    public sealed partial class EGraph
    {

        static long graphs;

        int serial;
        int scopeSerial;
        int engineCalls;

        /// <summary>
        /// Gets the engine's heuristics for a degree of parallelism of at least 0: 0 for every processor of the machine,
        /// as egglog's <c>-j 0</c> when <c>RAYON_NUM_THREADS</c> is unset (<c>set_num_threads</c> passes it to rayon's
        /// <c>num_threads</c>, src/lib.rs:540-550, and rayon reads that variable first; it is not carried over), and 1
        /// for serial.
        /// </summary>
        /// <param name="degree">The degree of parallelism, at least 0.</param>
        /// <returns>The heuristics.</returns>
        internal static Relations.ParallelHeuristics Parallelism(int degree) => degree switch
        {
            0 => Relations.ParallelHeuristics.Default,
            1 => Relations.ParallelHeuristics.Serial,
            _ => new Relations.ParallelHeuristics(degree),
        };

        /// <summary>
        /// Gets the graph's number in the process, in creation order: the order of classes of two graphs, which no
        /// container holds together, so that one never equals the other.
        /// </summary>
        internal long Number { get; }

        /// <summary>
        /// Initializes an empty graph: its value types and its root.
        /// </summary>
        /// <param name="options">The graph's options; <c>null</c> for <see cref="EGraphOptions.Default"/>.</param>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="EGraphOptions.DegreeOfParallelism"/> is
        /// negative.</exception>
        public EGraph(EGraphOptions? options = null)
        {
            EngineCallMarker.ThrowIfActive();
            Number = System.Threading.Interlocked.Increment(ref graphs);
            options ??= EGraphOptions.Default;
            if (options.DegreeOfParallelism < 0)
                throw new ArgumentOutOfRangeException(nameof(options), options.DegreeOfParallelism, "The degree of parallelism must not be negative.");

            Options = options;
            Engine = new Relations.EGraph(Parallelism(options.DegreeOfParallelism));
            if (options.RecordPlans)
                Engine.ReportLevel = Relations.ReportLevel.WithPlan;

            BaseValues = Engine.BaseValues;
            Values = new ValueStore(this);
            Unit = new UnitColumnType(BaseValues);
            Values.AddUnit(Unit);
            NotEqual = Engine.RegisterExternalFunction(new NotEqualFunction(Unit.Unit));
            Equal = Engine.RegisterExternalFunction(new EqualFunction(Unit.Unit));
            Extraction = new ExtractionCatalog(this);
            RuntimeSlot = Engine.NewLocalSlot(static _ => new ScopeRuntime());
            RootOrigin = new ScopeOrigin(this, null, "root", false);
            Root = new Scope(this);
            Values.RegisterBuiltInSets();
        }

        /// <summary>
        /// Gets the graph's column types.
        /// </summary>
        public ValueStore Values { get; }

        /// <summary>
        /// Gets the root scope: what holds unconditionally. Freeze it empty so that schema scopes can be sibling children.
        /// </summary>
        public Scope Root { get; }

        /// <summary>
        /// Gets the user's tables, in declaration order (a snapshot); the tables the library makes for itself (the
        /// schedulers' worklists) are not listed.
        /// </summary>
        public IReadOnlyList<TableHandle> Tables => Volatile.Read(ref tablesView);

        /// <summary>
        /// Gets every ruleset, in definition order (a snapshot).
        /// </summary>
        public IReadOnlyList<Ruleset> Rulesets => Volatile.Read(ref rulesetsView);

        /// <summary>
        /// Gets how far the graph has used its interned values, ids and epochs, none of which a disposed scope gives
        /// back, while a pop of the root (<see cref="Pop"/>) gives back the ids and epochs used inside its levels, the
        /// containers made there and the types registered there with their values: a snapshot, from any thread, at the
        /// cost of two counter reads and a sum over the intern pools. A host that keeps a graph for a long time watches
        /// <see cref="GraphUsage.FractionUsed"/> and retires the graph before it reaches 1, when the next write, run or
        /// child that needs an id or an epoch throws <see cref="OverflowException"/>.
        /// </summary>
        public GraphUsage Usage
        {
            get
            {
                var store = Engine.Store;
                return new GraphUsage(Values.InternedCount, store.IdsReserved, Relations.Store.IdLimit, store.EpochsUsed, Relations.Store.EpochLimit);
            }
        }

        /// <summary>
        /// Gets the bridge e-graph the graph runs on.
        /// </summary>
        internal Relations.EGraph Engine { get; }

        /// <summary>
        /// Gets the lock of definitions: table, sort, ruleset, query and rule definitions take it, and so does a
        /// container or function sort registration that registers its type, from before it looks up its types until the
        /// type is registered; so do the schedulers' additions and removals, the building of a rule's scheduled form at
        /// its first step and its freeing when the scope of a local rule is released; so does a scope's freeze around
        /// the engine freeze, which lists the schedulers' rules it plans under it; and so do the root's push and pop,
        /// with the value store's lock inside it (<see cref="ValueStore.DefinitionSync"/>), from a push's first capture
        /// until its last level is linked or, when the push fails, until the levels it opened are closed again, and
        /// around a pop's restores, so no definition or registration lands in the middle of a copy or a restore. A push
        /// takes it only once it has brought the root up to date, so the merge functions its
        /// catch-up runs hold no lock of the graph's. A disposed query's inline free takes it only when it is free at
        /// once, and otherwise leaves the free to the graph's next drain (<see cref="CompiledQuery"/>), so a disposal
        /// never waits for it. Nothing blocks while holding it except engine definitions, a freeze's engine work, and a
        /// push's copies and a pop's restores; guards never block.
        /// </summary>
        internal object DefinitionLock { get; } = new();

        /// <summary>
        /// Gets whether the graph has run out of ids: an <see cref="OverflowException"/> thrown then is the store's limit,
        /// which faults nothing (architecture, section 2.11), and the calls that catch a delegate's exceptions let it
        /// through rather than report it as the delegate's failure.
        /// </summary>
        internal bool IdsExhausted => Engine.Store.IdsExhausted;

        /// <summary>
        /// Gets the per-context slot of <see cref="ScopeRuntime"/>s: every engine context of the graph
        /// holds its own, built on first use.
        /// </summary>
        internal Relations.ContextLocalSlot<ScopeRuntime> RuntimeSlot { get; }

        /// <summary>
        /// Gets or sets whether children and transient children are created with watermark inheritance
        /// (<c>ContextOptions.InheritWatermarks</c>): <c>true</c> by default; differential tests compare
        /// runs with it off. Read when a child is created.
        /// </summary>
        internal bool InheritWatermarks { get; set; } = true;

        /// <summary>
        /// Gets the number of engine calls that may run user delegates (runs, queries, flushes, freezes) in progress on
        /// any thread: while it is not zero, a disposed query leaves its variants to the graph's next drain instead of
        /// freeing them inline (<see cref="FreeDeferred"/>). One volatile read.
        /// </summary>
        internal int ActiveEngineCalls => Volatile.Read(ref engineCalls);

        /// <summary>
        /// Counts an engine call that may run user delegates as started. One interlocked increment.
        /// </summary>
        internal void EnterEngineCall() => Interlocked.Increment(ref engineCalls);

        /// <summary>
        /// Counts an engine call as ended. One interlocked decrement.
        /// </summary>
        internal void ExitEngineCall() => Interlocked.Decrement(ref engineCalls);

        /// <summary>
        /// Gets the next graph-unique serial number of a scope, for paths: <c>root/scope#2/scope#7</c>.
        /// </summary>
        /// <returns>The serial number.</returns>
        internal int NextScopeSerial() => Interlocked.Increment(ref scopeSerial);

        /// <summary>
        /// Gets the engine's base value registry.
        /// </summary>
        internal Relations.BaseValues BaseValues { get; }

        /// <summary>
        /// Gets egglog's <c>Unit</c> sort: the output of relations, and the value type of <see cref="ValueTuple"/>.
        /// </summary>
        internal UnitColumnType Unit { get; }

        /// <summary>
        /// Gets the extraction schemas and cost conversions.
        /// </summary>
        internal ExtractionCatalog Extraction { get; }

        /// <summary>
        /// Gets the graph's not-equal filter.
        /// </summary>
        internal Relations.ExternalFunctionId NotEqual { get; }

        /// <summary>
        /// Gets the graph's equal filter: for class-constant comparisons left to run time, and for two different value
        /// constants a body equates, which never hold.
        /// </summary>
        internal Relations.ExternalFunctionId Equal { get; }

        /// <summary>
        /// Gets every live engine variant, by description.
        /// </summary>
        internal ConcurrentDictionary<string, LoweredRule> VariantsByDescription { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Gets the graph's options.
        /// </summary>
        internal EGraphOptions Options { get; }

        /// <summary>
        /// Gets the graph's first origin: the root's while it holds no push level (<see cref="Scope.Origin"/>), and the
        /// last of every origin's chain of parents.
        /// </summary>
        internal ScopeOrigin RootOrigin { get; }

        /// <summary>
        /// Gets the next graph-unique serial number, for descriptions.
        /// </summary>
        /// <returns>The serial number.</returns>
        internal int NextSerial() => Interlocked.Increment(ref serial);

        /// <summary>
        /// Gets the table of an engine function.
        /// </summary>
        /// <param name="function">The engine function.</param>
        /// <returns>The table.</returns>
        /// <exception cref="ArgumentException">The function is not a table of this graph.</exception>
        internal TableHandle TableOf(Relations.FunctionId function)
        {
            var byFunction = Volatile.Read(ref tablesByFunction);
            if ((uint)function.Rep < (uint)byFunction.Length && byFunction[function.Rep] is { } table)
                return table;

            throw new ArgumentException($"Function {function} is not a table of this graph.", nameof(function));
        }

        /// <summary>
        /// Captures the lowered forms and the lowering log for a push's frame, after its drain and after the captures
        /// of the owners (<see cref="CaptureDefinitions"/>, <see cref="Scope.CaptureLocalRules"/>,
        /// <see cref="CaptureLiveQueries"/>, <see cref="CaptureSchedulers"/>): the variants of every owner the frame
        /// holds (<see cref="RuleVariants.CaptureForms"/>), the rulesets' rules, the root's local rules, the live
        /// queries, and the query and action of every scheduled rule of a live scheduler; and the pairs of
        /// <see cref="VariantsByDescription"/>. Called under the definition lock and the root's guard, which keep out
        /// every lowering and every free of a variant while the root is writable.
        /// </summary>
        /// <param name="frame">The frame being built.</param>
        internal void CaptureLowering(RootFrame frame)
        {
            foreach (var (_, compiled, _, _) in frame.RulesetRules)
                foreach (var rule in compiled)
                    rule.Variants.CaptureForms(frame);

            foreach (var rule in frame.LocalCompiled)
                rule.Variants.CaptureForms(frame);

            foreach (var query in frame.Queries)
                query.Variants.CaptureForms(frame);

            foreach (var (_, rules) in frame.SchedulerRules)
            {
                foreach (var scheduled in rules.Values)
                {
                    scheduled.Query.CaptureForms(frame);
                    scheduled.Action.CaptureForms(frame);
                }
            }

            frame.LoweringLog = VariantsByDescription.ToArray();
        }

        /// <summary>
        /// Puts back the lowered forms and the lowering log a push's frame captured (<see cref="CaptureLowering"/>),
        /// for its pop: each owner's variants (<see cref="RuleVariants.RestoreForms"/>), then the log, cleared and
        /// refilled in place, since only tests read it. Called under the definition lock and the root's guard.
        /// </summary>
        /// <param name="frame">The frame being popped.</param>
        internal void RestoreLowering(RootFrame frame)
        {
            foreach (var (variants, semiNaive, naive) in frame.Forms)
                variants.RestoreForms(semiNaive, naive);

            VariantsByDescription.Clear();
            foreach (var (description, variant) in frame.LoweringLog)
                VariantsByDescription[description] = variant;
        }

    }

}
