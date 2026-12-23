using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Eggnog
{

    /// <summary>
    /// One push level the writable root holds open, linked from the root (<see cref="Scope.CurrentLevel"/>): the
    /// level's token, which the handles defined while it is the innermost open level record; the frame of the level
    /// outside it; the root origin that the push replaced; the engine's copy of the root
    /// (<see cref="Relations.EGraph.SaveRoot"/>); and the library's catalogs as the push found them, which the level's
    /// pop puts back, as egglog's pop puts back the copy its push kept (src/lib.rs:704-728).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A push builds the frame under the root's guard, the graph's definition lock and the value store's lock
    /// (<see cref="ValueStore.DefinitionSync"/>), before it saves the root, and nothing writes it once it is linked.
    /// The pop that drops it reads it under the same locks: it collects the owners the frame lacks, then has the
    /// engine restore its copy, then puts the catalogs back. Each catalog captures its part and puts it back through
    /// members beside its fields, named for the part: the live owners first (<see cref="EGraph.CaptureLiveQueries"/>,
    /// <see cref="EGraph.CaptureLiveSchedulers"/>), which the push's drain spares (<see cref="LiveOwners"/>), and the
    /// rest after the drain.
    /// </para>
    /// <para>
    /// An array published copy-on-write is kept by reference, since nothing writes it once published; a map or a list
    /// changed in place is copied, and the pop installs the copy as the live one, so a frame is put back once. A handle
    /// defined inside the level is in no copy, so the pop leaves it out of every catalog, and it marks popped each
    /// query and scheduler that the frame lacks.
    /// </para>
    /// </remarks>
    internal sealed class RootFrame
    {

        /// <summary>
        /// Initializes the frame of a level, with the level's token and nothing captured yet: a push captures the rest
        /// before it links the frame.
        /// </summary>
        /// <param name="level">The level's token.</param>
        public RootFrame(PushLevel level)
        {
            Level = level;
        }

        /// <summary>
        /// Gets the level's token, which the pop marks popped.
        /// </summary>
        public PushLevel Level { get; }

        /// <summary>
        /// Gets or sets the frame of the level outside this one: the root's link when the push opened this level,
        /// which the pop links back; <c>null</c> for the outermost level.
        /// </summary>
        public RootFrame? Previous { get; set; }

        /// <summary>
        /// Gets or sets the root origin that the push replaced (<see cref="Scope.Origin"/>): the parent of the level's
        /// push origin, which the pop gives the root back last.
        /// </summary>
        public ScopeOrigin Origin { get; set; } = null!;

        /// <summary>
        /// Gets or sets the engine's copy of the root (<see cref="Relations.EGraph.SaveRoot"/>), which the pop restores
        /// (<see cref="Relations.EGraph.RestoreRoot"/>) before it puts the catalogs back.
        /// </summary>
        public Relations.RootSnapshot Snapshot { get; set; } = null!;

        /// <summary>
        /// Gets or sets the graph's tables, by index, as published (<see cref="EGraph.CaptureDefinitions"/>).
        /// </summary>
        public TableHandle[] Tables { get; set; } = null!;

        /// <summary>
        /// Gets or sets the view of <see cref="Tables"/> that <see cref="EGraph.Tables"/> returns, as published.
        /// </summary>
        public ReadOnlyCollection<TableHandle> TablesView { get; set; } = null!;

        /// <summary>
        /// Gets or sets the graph's tables by engine function, the worklists included, as published.
        /// </summary>
        public TableHandle?[] TablesByFunction { get; set; } = null!;

        /// <summary>
        /// Gets or sets a copy of the graph's tables by name.
        /// </summary>
        public Dictionary<string, TableHandle> TablesByName { get; set; } = null!;

        /// <summary>
        /// Gets or sets the graph's rulesets, as published.
        /// </summary>
        public Ruleset[] Rulesets { get; set; } = null!;

        /// <summary>
        /// Gets or sets the view of <see cref="Rulesets"/> that <see cref="EGraph.Rulesets"/> returns, as published.
        /// </summary>
        public ReadOnlyCollection<Ruleset> RulesetsView { get; set; } = null!;

        /// <summary>
        /// Gets or sets a copy of the graph's rulesets by name.
        /// </summary>
        public Dictionary<string, Ruleset> RulesetsByName { get; set; } = null!;

        /// <summary>
        /// Gets the global rules of each ruleset, as published (<see cref="Ruleset.CaptureRules"/>).
        /// </summary>
        public List<(Ruleset Ruleset, CompiledRule[] Compiled, Rule[] Rules, ReadOnlyCollection<Rule> RulesView)> RulesetRules { get; } = new();

        /// <summary>
        /// Gets or sets the root's compiled local rules, as published (<see cref="Scope.CaptureLocalRules"/>).
        /// </summary>
        public CompiledRule[] LocalCompiled { get; set; } = null!;

        /// <summary>
        /// Gets or sets the view of the root's local rules that <see cref="Scope.LocalRules"/> returns, as published.
        /// </summary>
        public ReadOnlyCollection<Rule> LocalRulesView { get; set; } = null!;

        /// <summary>
        /// Gets the queries the push found live: neither disposed nor popped, each read under its lock
        /// (<see cref="EGraph.CaptureLiveQueries"/>). The pop makes each live again, under its name.
        /// </summary>
        public List<CompiledQuery> Queries { get; } = new();

        /// <summary>
        /// Gets the lowered variants of every owner the frame holds, each pair read under its variants' lock
        /// (<see cref="EGraph.CaptureLowering"/>): the rulesets' rules, the root's local rules, the live queries, and
        /// the query and action of every scheduled rule of a live scheduler.
        /// </summary>
        public List<(RuleVariants Variants, LoweredRule? SemiNaive, LoweredRule? Naive)> Forms { get; } = new();

        /// <summary>
        /// Gets or sets the pairs of the graph's lowering log (<see cref="EGraph.VariantsByDescription"/>).
        /// </summary>
        public KeyValuePair<string, LoweredRule>[] LoweringLog { get; set; } = null!;

        /// <summary>
        /// Gets the graph's schedulers, a copy of its list, which holds no removed scheduler
        /// (<see cref="EGraph.CaptureLiveSchedulers"/>). The pop installs it as the live list.
        /// </summary>
        public List<RuleScheduler> Schedulers { get; } = new();

        /// <summary>
        /// Gets or sets the number of schedulers added, which names the next one
        /// (<see cref="EGraph.CaptureSchedulers"/>).
        /// </summary>
        public int SchedulerCount { get; set; }

        /// <summary>
        /// Gets a copy of the scheduled rules of each live scheduler (<see cref="RuleScheduler.CaptureRules"/>).
        /// </summary>
        public List<(RuleScheduler Scheduler, Dictionary<CompiledRule, ScheduledRule> Rules)> SchedulerRules { get; } = new();

        /// <summary>
        /// Gets the worklist flag of every scheduled rule of a live scheduler
        /// (<see cref="ScheduledRule.WorklistMayHoldRows"/>).
        /// </summary>
        public List<(ScheduledRule Rule, bool MayHoldRows)> WorklistFlags { get; } = new();

        /// <summary>
        /// Gets or sets a copy of the graph's pool of free worklists, each stack in its order.
        /// </summary>
        public Dictionary<string, Stack<TableHandle>> FreeWorklists { get; set; } = null!;

        /// <summary>
        /// Gets or sets the root's scheduler states, each marked taken
        /// (<see cref="Scope.CaptureSchedulerStates(RootFrame)"/>); <c>null</c> when the root held none.
        /// </summary>
        public Dictionary<RuleScheduler, SchedulerState>? SchedulerStates { get; set; }

        /// <summary>
        /// Gets or sets a copy of the value store's types by CLR type (<see cref="ValueStore.CaptureTypes"/>).
        /// </summary>
        public ConcurrentDictionary<Type, ColumnType> TypesByClrType { get; set; } = null!;

        /// <summary>
        /// Gets or sets a copy of the value store's types by name.
        /// </summary>
        public Dictionary<string, ColumnType> TypesByName { get; set; } = null!;

        /// <summary>
        /// Gets or sets the container environments that <see cref="ValueStore.InternedCount"/> counts, as published.
        /// </summary>
        public Relations.ContainerEnvBase[] Containers { get; set; } = null!;

        /// <summary>
        /// Gets the element types each function sort the store holds has noted and its sort's inner sorts, as
        /// published, the two read under the type's lock (<see cref="IFnColumnType.CaptureNotedTypes"/>).
        /// </summary>
        public List<(IFnColumnType Type, ColumnType[] PartialTypes, Relations.Sort[] InnerSorts)> NotedTypes { get; } = new();

        /// <summary>
        /// Gets or sets a copy of the graph's environments of container types of values, by container type
        /// (<see cref="EGraph.CaptureContainers"/>).
        /// </summary>
        public ConcurrentDictionary<Type, Relations.ContainerEnvBase> ValueContainers { get; set; } = null!;

        /// <summary>
        /// Gets or sets the number of constructors declared for extraction
        /// (<see cref="ExtractionCatalog.CaptureConstructors"/>).
        /// </summary>
        public int ConstructorCount { get; set; }

        /// <summary>
        /// Gets the owners the push captured live, for its drain (<see cref="EGraph.DrainForPush"/>): the queries and
        /// the schedulers, compared by reference.
        /// </summary>
        /// <returns>The owners.</returns>
        public HashSet<object> LiveOwners()
        {
            var owners = new HashSet<object>(Queries, ReferenceEqualityComparer.Instance);
            owners.UnionWith(Schedulers);
            return owners;
        }

    }

}
