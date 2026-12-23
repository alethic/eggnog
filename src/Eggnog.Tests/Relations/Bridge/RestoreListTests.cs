using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// The restore list: every field of the types whose objects hold the root's state across a save and a restore has
    /// an entry that gives its <see cref="RestoreClass"/>, what the restore does with it, and why. The engine saves and
    /// restores the root (<see cref="EGraph.SaveRoot"/>, <see cref="EGraph.RestoreRoot"/>); the library's push and pop
    /// of a level (<see cref="Eggnog.EGraph.Push"/>, <see cref="Eggnog.EGraph.Pop"/>) call them, keep the library's
    /// catalogs beside the engine's save, and put them back, so for a library field the restore is the pop. A field
    /// added to a listed type fails the list until it has an entry, so whoever adds it says what a restore, the
    /// engine's or the library's, does with it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The fields are read by reflection, as the runtime declares them: <see cref="Type.GetFields(BindingFlags)"/> with
    /// <see cref="BindingFlags.DeclaredOnly"/>, instance and static, public and not, literals skipped. A partial class
    /// comes back whole, a generic type is read open (<c>typeof(ContainerEnv&lt;&gt;)</c>), and an auto-property's
    /// backing field (<c>&lt;Name&gt;k__BackingField</c>) is listed under the property's name.
    /// <see cref="BindingFlags.DeclaredOnly"/> never returns a base type's private fields, so an inherited field is
    /// seen only through the type that declares it, which is listed too.
    /// </para>
    /// <para>
    /// The engine's types are the root's storage and the bridge beside it; the objects a restore keeps although a level
    /// writes them (the intern tables, the cached plans); and the records of the restore count that extractors and
    /// rule builders keep. A restore takes the copy's tables whole, so a table field's class is what the table's copy
    /// constructor does with it. A type derived from a listed one, a new kind of table or of column type say, fails the
    /// list until it is listed too, or excluded with the reason the root never holds it.
    /// </para>
    /// <para>
    /// The library's types are the graph and its root; the catalogs whose state a push captures into the level's frame
    /// (<see cref="Eggnog.RootFrame"/>) and its pop puts back after the engine's restore, each through members beside
    /// the catalog's fields: the tables and rulesets with their rules, the root's local rules, the queries, the lowered
    /// forms, the schedulers with their records, states, instances and worklists, the value store's types and
    /// containers, and the constructors extraction knows; the frame, the level's token, the origins and the root's
    /// runtime; the objects a pop keeps although a level writes them (the column types, the function values' targets,
    /// the deferred frees, and the call sites the engine registers, whose caches of table actions serve only the handle
    /// each entry records); and the record of the restore count the library's extractor keeps. The table handles are
    /// not listed: a handle's fields, the level it records among them, are set once, before the handle is published,
    /// and lie outside the copy.
    /// </para>
    /// </remarks>
    public class RestoreListTests
    {

        /// <summary>
        /// The fields of each listed type by class, with the reason.
        /// </summary>
        static readonly (Type Type, RestoreClass Class, string[] Fields, string Reason)[] Rows =
        [
            // The root database, with its partials: Database.RestoreFrom and NoteRestore.
            (typeof(Database), RestoreClass.OutsideTheCopy, ["parallelism"],
                "Fixed at construction; the copy shares it."),
            (typeof(Database), RestoreClass.MovedInPlace, ["catalog"],
                "DatabaseView finds a database's view by its catalog object, so the live catalog stays: it publishes the copy's " +
                "table map, and its notification list is drained and notified of the copy's ids, none after the save's catch-up " +
                "(TableCatalog.RestoreFrom)."),
            (typeof(Database), RestoreClass.Copied, ["tables"],
                "The copy's map; each entry holds only its table and that table's indexes."),
            (typeof(Database), RestoreClass.MovedInPlace, ["counters"],
                "The store and the library's column types hold the set, which takes the copy's values (CounterSet.RestoreFrom): " +
                "ids and timestamps are minted again from the save's values, as egglog's are."),
            (typeof(Database), RestoreClass.Copied, ["externalFunctions"],
                "The copy's registry, with its free list, read only through ExternalFunctions."),
            (typeof(Database), RestoreClass.Copied, ["deps"],
                "The copy's strata, read only through the database."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["view"],
                "The live read-only view, registered under the live catalog; it reads everything through the database."),
            (typeof(Database), RestoreClass.Copied, ["totalSizeEstimate"],
                "The copy's estimate, of the copy's rows."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["failure"],
                "A failure recorded and not taken stays for the next run, as egglog's copies share their panic channel " +
                "(egglog-bridge/src/lib.rs:122)."),
            (typeof(Database), RestoreClass.Reset, ["notified", "stratumInfos"],
                "Merge scratch, cleared."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["roundOrder"],
                "Sort keys each merge round writes before it reads them; it holds no objects."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["unionFindLast"],
                "Child-only: set only while a child's database merges with its layers, and cleared after."),
            (typeof(Database), RestoreClass.Reset, ["idleSerialJoin"],
                "The parked serial join holds the replaced tables and their indexes: dropped, so the next serial run starts a " +
                "new one, as a clone's does."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["executorCounts", "ParallelRuleSetsOverride"],
                "Diagnostics, and a test hook, of the live database."),
            (typeof(Database), RestoreClass.MovedInPlace, ["containers"],
                "The library holds it (a scope's ContainerView) and its environments: it takes the copy's types, and the " +
                "environment of each type the save knew takes the copy's containers (ContainerValues.RestoreFrom)."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["containersTakenOut"],
                "False at rest: true only while RebuildContainers runs, and the restore refuses a database merging or rebuilding."),
            (typeof(Database), RestoreClass.MovedInPlace, ["baseValues"],
                "The library holds the registry, which takes the copy's types (BaseValues.RestoreFrom)."),
            (typeof(Database), RestoreClass.Copied, ["classConstantIds", "classConstantValues"],
                "The copy's arrays: the ids it shares, which a new constant replaces rather than writes, and the values it " +
                "copied, which a rebuild pass refreshes in place."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["owner"],
                "The root context."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["idBlocks", "layers", "RetractionGuard"],
                "Child-only: null at the root."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["clockRep", "idRep"],
                "The store's designated clock and id counter, which the copy carries too."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["changeStamp"],
                "Never goes back, so a stamp never repeats: the restore moves it once if it moved since the save (NoteRestore)."),
            (typeof(Database), RestoreClass.OutsideTheCopy, ["frozen"],
                "False: a frozen root refuses a save and a restore."),
            (typeof(Database), RestoreClass.Reset, ["contextView"],
                "The root's view caches table views over the replaced entries: cleared, and made again on first use (View)."),

            // The catalog and the tables: TableCatalog.RestoreFrom, and the copy's entries and tables.
            (typeof(TableCatalog), RestoreClass.Copied, ["tables"],
                "The copy's map, published with a volatile write, as Publish publishes."),
            (typeof(TableCatalog), RestoreClass.MovedInPlace, ["Notifications"],
                "The same list, drained and then notified of the copy's ids."),
            (typeof(TableCatalog), RestoreClass.OutsideTheCopy, ["Resolver"],
                "Set at construction, by a child's database: null at the root."),
            (typeof(NotificationList<>), RestoreClass.MovedInPlace, ["notified", "count", "segments"],
                "The catalog's live list: Reset drains it, and Notify gives it the copy's ids."),
            (typeof(NotificationList<>), RestoreClass.OutsideTheCopy, ["growLock"],
                "The lock the flag directory grows under; the restore leaves it as it is."),
            (typeof(TableInfo), RestoreClass.Copied, ["Name", "Spec", "Table", "Indexes", "ColumnIndexes"],
                "The copy's objects: the clone holds the name and spec, a copy of the table, and each cached index refreshed, " +
                "deep-copied and re-armed (TableInfo.Clone)."),
            (typeof(SortedWritesTable), RestoreClass.Copied,
                ["keyCount", "sortColumn", "toRebuild", "merge", "parallelism", "spec", "hash", "data", "staleRows", "generation",
                    "runValues", "runStarts", "runCount", "pending"],
                "The copy constructor copies them, or shares what never changes, as egglog's clone " +
                "(core-relations/src/table/mod.rs:154-171); nothing is pending after the save's catch-up."),
            (typeof(SortedWritesTable), RestoreClass.Copied, ["rebuiltAt"],
                "The copy constructor copies the rebuild marks: the copy holds the same rows in the same order, in the same " +
                "generation, so each mark names the same rows."),
            (typeof(SortedWritesTable), RestoreClass.Reset, ["mergeOutput", "scratch"],
                "Merge scratch, new in the copy."),
            (typeof(SortedWritesTable), RestoreClass.Reset, ["subsetTracker", "rebuildIndex"],
                "Started over in the copy, as egglog's clone resets them (core-relations/src/table/mod.rs:154-171): its next " +
                "rebuild against a rebuilder reads that rebuilder's whole table as new."),
            (typeof(SortedWritesTable), RestoreClass.Reset, ["lastRebuildRows", "lastRebuildIncremental"],
                "Diagnostics of the last rebuild, unset in the copy."),
            (typeof(SortedWritesTable), RestoreClass.Reset, ["layer", "layerScratch", "isShared"],
                "Child-only, or set only by a freeze: null and false in the copy, as at a writable root."),
            (typeof(SortedWritesTable), RestoreClass.OutsideTheCopy, ["keyScratch"],
                "Thread-static lookup scratch."),
            (typeof(DisplacedTable), RestoreClass.Copied, ["uf", "generation"],
                "Clone copies the union-find and keeps its generation."),
            (typeof(DisplacedTable), RestoreClass.Reset, ["pending"],
                "Staged unions are dropped, as egglog's clone drops them (core-relations/src/uf/mod.rs:210-220); the save's " +
                "catch-up leaves none."),
            (typeof(DisplacedTable), RestoreClass.Reset, ["frozen"],
                "False in the copy."),
            (typeof(DisplacedTable), RestoreClass.OutsideTheCopy, ["DisplacedSpec"],
                "Static: the spec every union-find table shares."),
            (typeof(Table), RestoreClass.Copied, ["Kind", "Arity"],
                "Set by the base constructor from each copy constructor."),

            // Counters, external functions and strata, which the database's restore takes from the copy.
            (typeof(CounterSet), RestoreClass.Copied, ["values", "count"],
                "The copy's array, which Clone made for it, and its count (CounterSet.RestoreFrom): a counter added since the " +
                "save is past the count, and unknown again."),
            (typeof(ExternalFunctionRegistry), RestoreClass.Copied, ["sync", "free", "functions"],
                "The copy's registry replaces the live one (Clone), with its own lock, free list and functions."),
            (typeof(DependencyGraph), RestoreClass.Copied, ["levels", "toLevel", "writeDeps", "levelSnapshot"],
                "The copy's graph replaces the live one (Clone)."),

            // The store and the root context: Store.RestoreRoot and Context.RestoreRoot.
            (typeof(Store), RestoreClass.OutsideTheCopy, ["definitionLock"],
                "The lock definitions are added under, which a save and a restore take."),
            (typeof(Store), RestoreClass.OutsideTheCopy, ["hasHadChildren"],
                "False at a writable root, and asserted: children need a frozen parent, and a frozen root never thaws."),
            (typeof(Store), RestoreClass.OutsideTheCopy, ["restores"],
                "The restore count (RestoreCount), which every restore raises and none puts back."),
            (typeof(Store), RestoreClass.OutsideTheCopy, ["openLevels"],
                "The saves committed and not yet restored: a save's commit raises it, and a restore lowers it."),
            (typeof(Store), RestoreClass.MovedInPlace, ["Root", "Schema"],
                "The root context, which takes the save's marks and a find over the copy's union-find (Context.RestoreRoot), " +
                "and the schema, which takes entries over the copy's tables, the save's registered ids and an empty root-view " +
                "array (LayeredSchema.InstallRoot)."),
            (typeof(Store), RestoreClass.OutsideTheCopy, ["UnionFindTable", "IdCounter", "ClockCounter"],
                "Fixed ids: table 0, counters 0 and 1."),
            (typeof(Store), RestoreClass.RePointed, ["RootUnionFind"],
                "To the copy's table 0, which the restored database holds."),
            (typeof(Store), RestoreClass.OutsideTheCopy, ["Counters"],
                "The database's set, which the database's restore moves in place through its own field."),
            (typeof(Context), RestoreClass.OutsideTheCopy,
                ["store", "parent", "ancestors", "options", "children", "createdAt", "domain", "host"],
                "The same objects; at the root the parent is null, there are no children, and createdAt is 0."),
            (typeof(Context), RestoreClass.MovedInPlace, ["database"],
                "The root's database, into which the store's restore moves the copy's contents (Database.RestoreFrom)."),
            (typeof(Context), RestoreClass.OutsideTheCopy,
                ["idBlocks", "tables", "containerLayers", "parentFinder", "overlayTable", "overlay", "journal",
                    "parentDisplacedAtCreation", "displacedInParentView"],
                "Child-only: null or 0 at the root."),
            (typeof(Context), RestoreClass.RePointed, ["finder"],
                "A new find over the copy's union-find, as the root's constructor makes one."),
            (typeof(Context), RestoreClass.RePointed, ["finderForChildren"],
                "The same find as finder, as the root's constructor sets it, written with a volatile write."),
            (typeof(Context), RestoreClass.OutsideTheCopy, ["flattened"],
                "Null at a writable root: only a child's freeze sets it."),
            (typeof(Context), RestoreClass.Copied, ["journalMark"],
                "The save's, which equals the restored displaced count, so the root is clean after the restore."),
            (typeof(Context), RestoreClass.Copied, ["semiNaiveFloor", "lastEpoch"],
                "The save's: they go back with the clock, or the progress check and every later floor would sit above the " +
                "restored clock."),
            (typeof(Context), RestoreClass.Reset, ["lastRebuildPasses"],
                "0: no rebuild has run since the restore."),
            (typeof(Context), RestoreClass.OutsideTheCopy, ["frozen", "disposed", "faulted"],
                "False: a frozen root refuses a restore, and the root is never disposed or faulted."),

            // The containers: ContainerValues.RestoreFrom, which moves each saved environment in place.
            (typeof(ContainerValues), RestoreClass.OutsideTheCopy, ["parallelism"],
                "Fixed at construction; the copy shares it."),
            (typeof(ContainerValues), RestoreClass.Copied, ["subsetTracker"],
                "The copy's tracker, with the versions of the union-find the database takes back; a live one would ask that " +
                "union-find for rows past its count at the next container rebuild."),
            (typeof(ContainerValues), RestoreClass.OutsideTheCopy, ["sync"],
                "The registration lock, which the restore takes."),
            (typeof(ContainerValues), RestoreClass.Copied, ["envs"],
                "The map the save read (Environments), which is never written after publication: its environments are the live " +
                "objects, each taking the copy's containers, and types registered since the save leave it."),
            (typeof(ContainerValues), RestoreClass.Copied, ["bySlot"],
                "The copy's slot table, which is the save's: clones share it, and it is never written after publication."),
            (typeof(ContainerValues), RestoreClass.Copied, ["hasEqContainers"],
                "The copy's flag."),
            (typeof(ContainerEnvBase), RestoreClass.Copied, ["holdsIds"],
                "From the copy's environment: a type that came to hold ids since the save goes back."),
            (typeof(ContainerEnvBase), RestoreClass.OutsideTheCopy, ["TypeId"],
                "Fixed at construction; the copy's environment has the same id."),
            (typeof(ContainerEnv<>), RestoreClass.OutsideTheCopy, ["merge", "counter", "parallelism", "shardData"],
                "Fixed at construction; the copy shares them."),
            (typeof(ContainerEnv<>), RestoreClass.MovedInPlace, ["toId", "byId"],
                "The live shard arrays take the copy's shards, one by one."),
            (typeof(ContainerEnv<>), RestoreClass.MovedInPlace, ["valIndex"],
                "The live index takes the copy's shards (ContainerValueIndex.RestoreFrom)."),
            (typeof(ContainerEnv<>), RestoreClass.OutsideTheCopy, ["scratchIds", "scratchEntries", "scratchReinserts"],
                "Rebuild scratch, empty between calls."),
            (typeof(ContainerValueIndex), RestoreClass.OutsideTheCopy, ["shardData"],
                "Fixed at construction; the copy shares the layout."),
            (typeof(ContainerValueIndex), RestoreClass.MovedInPlace, ["shards"],
                "The live shard array takes the copy's shards."),
            (typeof(SubsetTracker), RestoreClass.Copied, ["lastRebuiltAt"],
                "With its tracker, which the restore takes from the copy whole."),

            // The base values: BaseValues.RestoreFrom; the intern tables are shared, as egglog's are.
            (typeof(BaseValues), RestoreClass.OutsideTheCopy, ["sync"],
                "The registration lock, which the restore takes."),
            (typeof(BaseValues), RestoreClass.Copied, ["idsByCodec"],
                "The copy's dictionary, made by the clone."),
            (typeof(BaseValues), RestoreClass.Copied, ["tables", "tablesBySlot"],
                "The save's arrays, which the copy shares and nothing writes after publication: their intern tables are the " +
                "live ones, so a value interned since the save keeps its value, and the types registered since go."),
            (typeof(BaseValues), RestoreClass.OutsideTheCopy, ["slotCount"],
                "Static: the process-wide slot numbering."),
            (typeof(BaseValueTable), RestoreClass.OutsideTheCopy, ["Id", "CodecType", "ValueType"],
                "Shared by a registry and its clones, as egglog's intern tables are: the copy holds the live table of each " +
                "type the save knew."),
            (typeof(BaseInternTable<,>), RestoreClass.OutsideTheCopy, ["table"],
                "The intern storage the copy shares: a value interned since the save keeps its value after the restore."),

            // The schema and the views: LayeredSchema.RebuildRoot and InstallRoot.
            (typeof(LayeredSchema), RestoreClass.OutsideTheCopy, ["store", "sync"],
                "Fixed at construction."),
            (typeof(LayeredSchema), RestoreClass.RePointed, ["byId"],
                "New entries over the copy's table entries, built from the save's array before the restore writes, with the " +
                "save's ids, privacy and strata; a freeze after the restore layers children over them."),
            (typeof(LayeredSchema), RestoreClass.Copied, ["functionTables"],
                "The save's array of registered ids, which is replaced whole and never changed in place."),
            (typeof(LayeredSchema), RestoreClass.Reset, ["rootViews"],
                "A new empty array: the root's views are built again on first use."),
            (typeof(LayeredTableSchema), RestoreClass.Copied, ["Id", "IsContextPrivate", "Stratum"],
                "From the save's entry, into the entry built again over the copy's table."),
            (typeof(LayeredTableSchema), RestoreClass.RePointed, ["RootInfo", "Root"],
                "The copy's table entry and its table."),
            (typeof(ContextView), RestoreClass.Reset,
                ["database", "source", "context", "depth", "sync", "rootViews", "rootSnapshot"],
                "The root's view goes with the database's, which the restore clears; a new one is made on first use."),
            (typeof(DatabaseView), RestoreClass.OutsideTheCopy, ["database", "isChild"],
                "The live view, registered under the live catalog, which stays; isChild is false at the root."),
            (typeof(DatabaseView), RestoreClass.OutsideTheCopy, ["byCatalog"],
                "Static: each database's view by its catalog object, and the root's catalog stays."),

            // The bridge: EGraph.SaveRoot and RestoreRoot.
            (typeof(EGraph), RestoreClass.MovedInPlace, ["store"],
                "The store, into which the restore moves the save's storage (Store.RestoreRoot)."),
            (typeof(EGraph), RestoreClass.OutsideTheCopy, ["db"],
                "The root's database, which the store's restore moves in place through the root context."),
            (typeof(EGraph), RestoreClass.MovedInPlace, ["root"],
                "The root context, which takes the save's rule progress (RestoreProgress) and drops the host writes staged " +
                "since (ClearHostWrites)."),
            (typeof(EGraph), RestoreClass.OutsideTheCopy, ["ufTable", "idCounter", "timestampCounter"],
                "Fixed ids: table 0, counters 0 and 1."),
            (typeof(EGraph), RestoreClass.RePointed, ["unionFind"],
                "To the store's union-find table, the copy's table 0 (Store.RootUnionFind)."),
            (typeof(EGraph), RestoreClass.MovedInPlace, ["actionRegistry"],
                "The same object, whose map the restore puts back (ActionRegistry.Restore)."),
            (typeof(EGraph), RestoreClass.OutsideTheCopy, ["containerMerge", "definitionGate"],
                "Fixed at construction; the gate is a lock a save and a restore take."),
            (typeof(EGraph), RestoreClass.Copied, ["functions", "functionTables"],
                "The save's arrays, published copy-on-write and never written after; FunctionInfo is immutable. Function ids " +
                "handed out since the save are handed out again."),
            (typeof(EGraph), RestoreClass.Copied, ["ReportLevel"],
                "The save's, as egglog's clone carries report_level (egglog-bridge/src/lib.rs:129)."),
            (typeof(EGraph), RestoreClass.OutsideTheCopy, ["localSlotCount"],
                "Context-local slots stay registered; the library registers its slot at construction."),
            (typeof(EGraph), RestoreClass.MovedInPlace, ["rules"],
                "The same table, whose contents the restore puts back (RuleTable.RestoreFrom)."),
            (typeof(EGraph), RestoreClass.OutsideTheCopy, ["panicMessage"],
                "The root's panic side channel, which egglog's copies share (egglog-bridge/src/lib.rs:122)."),
            (typeof(EGraph), RestoreClass.OutsideTheCopy, ["registrationGate"],
                "The lock of panic registrations, which a save and a restore take."),
            (typeof(EGraph), RestoreClass.Copied, ["panicFuncs", "panicFuncMessages"],
                "Copies the save took under the registration gate, which the restore installs, as egglog's clone copies " +
                "panic_funcs."),
            (typeof(EGraphContext), RestoreClass.OutsideTheCopy, ["owner", "parent", "context"],
                "Fixed at construction."),
            (typeof(EGraphContext), RestoreClass.Reset, ["hostWrites"],
                "Host writes staged at the root since the save are dropped (ClearHostWrites); the save's catch-up leaves none."),
            (typeof(EGraphContext), RestoreClass.OutsideTheCopy, ["localsGate", "locals"],
                "Context-local values stay: the library keeps its scope runtime there."),
            (typeof(EGraphContext), RestoreClass.Copied, ["progressKeys", "progressValues", "progressCount"],
                "Copies the save took (SaveProgress), which the restore installs, as egglog's clone carries last_run_at in each " +
                "rule's copy."),
            (typeof(HostWrites), RestoreClass.Reset,
                ["cells", "cellCount", "functions", "offsets", "canonicalize", "subsumed", "removes", "rowCount", "unions",
                    "unionCount"],
                "Clear drops what is staged: the counts go to 0, storage within the retention limits stays for the next batch, " +
                "and larger arrays are released."),
            (typeof(RuleTable), RestoreClass.OutsideTheCopy, ["gate"],
                "The table's lock."),
            (typeof(RuleTable), RestoreClass.MovedInPlace, ["free"],
                "The live list, cleared and refilled with the copy's free ids (RuleTable.RestoreFrom)."),
            (typeof(RuleTable), RestoreClass.Copied, ["slots", "reserved"],
                "The copy's, copied into arrays as long as the table's, which NewRestoreArrays allocates before the restore " +
                "writes: the generations keep their length, and the three arrays grow together."),
            (typeof(RuleTable), RestoreClass.Copied, ["next", "count"],
                "The copy's: ids handed out since the save are handed out again."),
            (typeof(RuleTable), RestoreClass.OutsideTheCopy, ["generations"],
                "They keep rising, so progress recorded for a rule defined since the save never applies to the rule that " +
                "reuses its id. The restore raises once more the generation of a slot the copy holds reserved and unbuilt " +
                "whose generation moved since the save, which spends the reservation made since."),
            (typeof(RuleInfo), RestoreClass.OutsideTheCopy, ["planGate", "owner", "Generation", "Query", "Description"],
                "Immutable: the live table and the saved one share the rule."),
            (typeof(RuleInfo), RestoreClass.Copied, ["cachedPlan", "allowInheritance"],
                "As at the save: ForgetPlan returns a rule the save found unplanned to no plan and no inheritance, and a plan " +
                "made before the save is never replaced."),
            (typeof(CachedPlan), RestoreClass.OutsideTheCopy, ["variantGate", "variants"],
                "The constant-variant memo, a cache keyed by canonical constants, which a plan kept across a restore keeps."),
            (typeof(CachedPlan), RestoreClass.OutsideTheCopy,
                ["Plan", "Description", "Symbols", "Actions", "IdConstants", "ExtraConstraints", "WrittenConstants"],
                "Immutable: a plan kept across a restore is the live object."),
            (typeof(ActionRegistry), RestoreClass.OutsideTheCopy, ["sync", "UnionAction", "DefaultPanicId"],
                "Fixed at construction; sync is the registration lock."),
            (typeof(ActionRegistry), RestoreClass.Copied, ["tableActions"],
                "The map the save read (Snapshot), never written after publication, published again (Restore). A departure " +
                "from egglog, whose copies share one registry (egglog-bridge/src/lib.rs:130-135)."),
            (typeof(SideChannel<>), RestoreClass.OutsideTheCopy, ["sync", "value", "hasValue"],
                "Shared, as egglog's Arc is: a message recorded and not taken stays."),

            // The records of the restore count that extractors and rule builders keep.
            (typeof(ExtractionWatch), RestoreClass.OutsideTheCopy, ["levels", "tables", "marks", "unionFinds"],
                "Per extractor: the levels it watches and the versions it read at its creation."),
            (typeof(ExtractionWatch), RestoreClass.OutsideTheCopy, ["store", "restores"],
                "Per extractor: the store and its restore count at the extractor's creation, when the root is a watched level; " +
                "every restore raises the count, so the extractor goes stale."),
            (typeof(EGraphRuleBuilder), RestoreClass.OutsideTheCopy, ["egraph", "description", "query", "generation", "built"],
                "Per builder: the e-graph, the rule it records, the generation of its reserved id, and whether Build ran."),
            (typeof(EGraphRuleBuilder), RestoreClass.OutsideTheCopy, ["restores"],
                "Per builder: the store's restore count at its creation, which every restore raises, so Build refuses after a " +
                "restore."),

            // The library's graph: Eggnog.EGraph.Push and Pop, through the root's PushLevels and PopLevels. A push
            // captures the library's catalogs into the level's frame and has the engine save the root; the pop has the
            // engine restore it, then puts the catalogs back.
            (typeof(Eggnog.EGraph), RestoreClass.OutsideTheCopy, ["graphs", "Number"],
                "Static: the process-wide count of graphs; and the graph's number in it, fixed at construction."),
            (typeof(Eggnog.EGraph), RestoreClass.MovedInPlace, ["Engine"],
                "The bridge e-graph, into which the pop moves the engine's save the frame holds (Relations.EGraph.RestoreRoot)."),
            (typeof(Eggnog.EGraph), RestoreClass.MovedInPlace, ["Root"],
                "The root, which the pop puts back through its own fields: the frame link, the local rules, the scheduler " +
                "states and the origin (Scope.PopLevels)."),
            (typeof(Eggnog.EGraph), RestoreClass.MovedInPlace, ["Values"],
                "The value store, which takes the frame's type maps and container environments, and gives each function sort " +
                "the frame holds the types it had noted at the push (ValueStore.RestoreTypes)."),
            (typeof(Eggnog.EGraph), RestoreClass.MovedInPlace, ["Extraction"],
                "The extraction catalog, which drops the constructors declared since the push " +
                "(ExtractionCatalog.RestoreConstructors)."),
            (typeof(Eggnog.EGraph), RestoreClass.Copied, ["tables", "tablesView", "tablesByFunction", "rulesets", "rulesetsView"],
                "Published copy-on-write and never written after: the frame keeps the push's references, which the pop writes " +
                "back, with volatile writes where lookups read without the lock (RestoreDefinitions)."),
            (typeof(Eggnog.EGraph), RestoreClass.Copied, ["tablesByName", "rulesetsByName"],
                "The frame's copies, which the pop installs as the live maps, so a name taken inside the level is free again."),
            (typeof(Eggnog.EGraph), RestoreClass.MovedInPlace, ["queriesByName"],
                "The live map stays: the pop writes each query of the frame back under its name with the indexer, over a query " +
                "that took the name inside the level, and forgets by key and value each query the frame lacks " +
                "(CompiledQuery.RestoreLive, MarkPopped)."),
            (typeof(Eggnog.EGraph), RestoreClass.OutsideTheCopy, ["deferredFrees"],
                "Each entry is decided by its owner's state, not by the frame (DeferredFree), so the pop leaves the queue as " +
                "it is: an entry of an owner the frame makes live again frees nothing, and variants made inside the level " +
                "are inert."),
            (typeof(Eggnog.EGraph), RestoreClass.MovedInPlace, ["VariantsByDescription"],
                "The lowering log, which only tests read: cleared and refilled with the pairs the push found (RestoreLowering)."),
            (typeof(Eggnog.EGraph), RestoreClass.Copied, ["schedulers", "freeWorklists"],
                "The frame's copies of the list and of the worklist pool, each stack in its order, which the pop installs " +
                "(RestoreSchedulers): the list holds no scheduler added inside the level, and the pool no worklist defined " +
                "there."),
            (typeof(Eggnog.EGraph), RestoreClass.Copied, ["schedulerCount"],
                "The push's value, written back: a scheduler added after the pop takes the number of one that went with the " +
                "level, as egglog's pop gives its scheduler ids out again (src/lib.rs:288)."),
            (typeof(Eggnog.EGraph), RestoreClass.OutsideTheCopy, ["serial", "scopeSerial", "schedulerSlots", "worklistCount"],
                "Fresh numbers for descriptions, paths, scheduled rules' slots and worklists, never put back, as egglog's pop " +
                "keeps its symbol generator (src/lib.rs:722): none is given out twice, so a slot names one scheduled rule."),
            (typeof(Eggnog.EGraph), RestoreClass.Copied, ["valueContainers"],
                "The frame's copy, which the pop installs with a volatile write, since lookups read the map without the lock " +
                "(RestoreContainers): an environment first registered inside the level is registered again at its next use."),
            (typeof(Eggnog.EGraph), RestoreClass.OutsideTheCopy, ["BaseValues"],
                "The engine's base value registry, which the engine's restore moves in place through the database's own field."),
            (typeof(Eggnog.EGraph), RestoreClass.OutsideTheCopy, ["Unit", "NotEqual", "Equal"],
                "Registered at construction, before any push, so every save holds them."),
            (typeof(Eggnog.EGraph), RestoreClass.OutsideTheCopy, ["DefinitionLock", "RuntimeSlot", "Options", "RootOrigin"],
                "Fixed at construction: the lock a push and a pop hold, the slot of the scope runtimes, which stays " +
                "registered, the options, and the graph's first origin, the last of every chain."),
            (typeof(Eggnog.EGraph), RestoreClass.OutsideTheCopy, ["engineCalls", "InheritWatermarks"],
                "The engine calls in progress that may run user delegates, counted as each starts and ends; and a test knob, " +
                "read when a child is made."),

            // The root: Scope.CaptureFrame and OpenLevels, CloseLevel and RollBack.
            (typeof(Eggnog.Scope), RestoreClass.Copied, ["pushed"],
                "The root's link to its innermost open level: the frame keeps the link the push replaced, which the pop writes " +
                "back right after the engine's restore."),
            (typeof(Eggnog.Scope), RestoreClass.Copied, ["origin"],
                "The frame keeps the origin the push replaced, which the pop gives the root back last, so the push origin and " +
                "every origin made under it fall off the root's chain."),
            (typeof(Eggnog.Scope), RestoreClass.Copied, ["localCompiled", "localRulesView"],
                "The root's local rules, published copy-on-write: the frame keeps the push's references, which the pop writes " +
                "back with volatile writes (RestoreLocalRules)."),
            (typeof(Eggnog.Scope), RestoreClass.Copied, ["schedulerStates"],
                "The frame's dictionary, which the pop installs without a copy: the push marks each state taken, nothing " +
                "writes a taken state, and the root copies one before it steps it (TakeSchedulerState)."),
            (typeof(Eggnog.Scope), RestoreClass.OutsideTheCopy, ["failure", "engineFailure"],
                "The root's fault: a push and a pop refuse a faulted root; a pop that fails after the engine's restore faults " +
                "it, and so does a failed push whose rollback fails (RollBack)."),
            (typeof(Eggnog.Scope), RestoreClass.OutsideTheCopy, ["disposed", "calls", "openBatch", "guard"],
                "The root is never disposed; each call counts itself in and out, a push and a pop among them; a push and a " +
                "pop refuse a call from inside a Write batch, so no batch is open across them; and both hold the guard."),
            (typeof(Eggnog.Scope), RestoreClass.OutsideTheCopy, ["Graph", "IsRoot", "Path", "Engine", "ContainerView", "Runtime"],
                "Fixed at construction: the root context's adapter, the root's view of the containers, whose environments the " +
                "engine's restore moves in place, and the root context's runtime, a context-local value, which stays."),
            (typeof(Eggnog.Scope), RestoreClass.OutsideTheCopy, ["PushHook", "PopHook"],
                "Test hooks, which the restore leaves as they are."),
            (typeof(Eggnog.Scope), RestoreClass.OutsideTheCopy,
                ["Parent", "schedulerSnapshot", "childrenLock", "children", "transientChildren", "released"],
                "Child-only, or empty at a writable root: the root has no parent and takes no parent's states, only a frozen " +
                "scope has children, transient ones included, and the root is never released."),

            // What describes a class's origin, a call or a level rather than a catalog.
            (typeof(Eggnog.ScopeOrigin), RestoreClass.OutsideTheCopy,
                ["Graph", "Parent", "Path", "IsBatch", "Depth", "IdCounterAtPush", "committed", "disposed"],
                "An origin describes where a class came from, not a catalog: fixed at construction, and its flags only ever go " +
                "from false to true."),
            (typeof(Eggnog.ScopeRuntime), RestoreClass.OutsideTheCopy, ["sync", "Owner"],
                "The lock of the failure, and the scope the runtime belongs to, set when the scope is made; the root's runtime " +
                "is its context's local value, which stays."),
            (typeof(Eggnog.ScopeRuntime), RestoreClass.OutsideTheCopy, ["failure"],
                "A failure recorded and not taken stays, as the engine's does (Database.failure), and a push takes neither: " +
                "the call that takes the engine's, inside the level or after its pop, reports it with this record."),
            (typeof(Eggnog.ScopeRuntime), RestoreClass.OutsideTheCopy, ["NoDetail"],
                "Static: the record that a failure the engine holds has no detail here."),
            (typeof(Eggnog.ScopeRuntime), RestoreClass.OutsideTheCopy,
                ["QueryMatches", "StopAtFirstQueryMatch", "SchedulerMatches"],
                "Set for one engine call and cleared after it, so empty at a push and a pop."),
            (typeof(Eggnog.PushLevel), RestoreClass.OutsideTheCopy, ["Depth"],
                "Fixed at construction: the number of levels open while this one is the innermost."),
            (typeof(Eggnog.PushLevel), RestoreClass.OutsideTheCopy, ["popped"],
                "Set by a rule of its own: the level's pop marks it popped once the catalogs are back, and nothing clears it, " +
                "so a handle that records the level is refused from then on (PoppedHandles)."),

            // The frame: the save of one level, which CaptureFrame and the engine's save write and CloseLevel reads.
            (typeof(Eggnog.RootFrame), RestoreClass.OutsideTheCopy, ["Level"],
                "The level's token, which the pop marks popped. The frame is the save: written before the push links it and " +
                "never after, then read by its pop and dropped, so the frames of the levels outside stay as their pushes left " +
                "them."),
            (typeof(Eggnog.RootFrame), RestoreClass.OutsideTheCopy, ["Previous", "Origin", "Snapshot"],
                "Part of the save, written before the push links the frame: the root's frame link and origin the push " +
                "replaced, which the pop writes back, and the engine's save of the root, which the pop has the engine restore."),
            (typeof(Eggnog.RootFrame), RestoreClass.OutsideTheCopy,
                ["Tables", "TablesView", "TablesByFunction", "TablesByName", "Rulesets", "RulesetsView", "RulesetsByName",
                    "RulesetRules", "LocalCompiled", "LocalRulesView", "Queries", "Forms", "LoweringLog", "Schedulers",
                    "SchedulerCount", "SchedulerRules", "WorklistFlags", "FreeWorklists", "SchedulerStates", "TypesByClrType",
                    "TypesByName", "Containers", "NotedTypes", "ValueContainers", "ConstructorCount"],
                "Part of the save, written before the push links the frame: the catalogs as the push found them, which the pop " +
                "puts back, each through members beside the catalog's fields; the live field's entry gives each one's class."),

            // The catalogs beside the graph: the value store's types, the constructors extraction knows, the rulesets.
            (typeof(Eggnog.ValueStore), RestoreClass.OutsideTheCopy, ["graph", "sync", "FnTargets"],
                "Fixed at construction: the graph, the registration lock, which a push and a pop hold (DefinitionSync), and " +
                "the function values' targets, which stay."),
            (typeof(Eggnog.ValueStore), RestoreClass.OutsideTheCopy, ["values"],
                "The engine's base value registry, which the engine's restore moves in place through the database's own field."),
            (typeof(Eggnog.ValueStore), RestoreClass.Copied, ["byType", "byName"],
                "The frame's copies, which the pop installs, the map by CLR type with a volatile write, since lookups read it " +
                "without the lock; never cleared and refilled, since TypeOf throws on a miss (RestoreTypes)."),
            (typeof(Eggnog.ValueStore), RestoreClass.Copied, ["containers"],
                "The container environments, published copy-on-write: the frame keeps the push's reference, which the pop " +
                "writes back with a volatile write."),
            (typeof(Eggnog.ValueStore), RestoreClass.OutsideTheCopy, ["ResolveHook"],
                "A test hook, which the restore leaves as it is."),
            (typeof(Eggnog.ExtractionCatalog), RestoreClass.OutsideTheCopy, ["graph", "sync"],
                "Fixed at construction; the pop takes the lock to drop the constructors."),
            (typeof(Eggnog.ExtractionCatalog), RestoreClass.MovedInPlace, ["constructors", "byFunction"],
                "The live list and map stay: the pop cuts the list back to the count the frame kept and unmaps the engine " +
                "function of each constructor it drops, so both hold what they held at the push (RestoreConstructors)."),
            (typeof(Eggnog.ExtractionCatalog), RestoreClass.Reset, ["schemas", "engineCosts"],
                "Cleared: a schema holds every constructor declared, and a conversion the engine functions of its model's " +
                "heads, so each is made again at its next use."),
            (typeof(Eggnog.ExtractionCatalog), RestoreClass.OutsideTheCopy, ["currentScope"],
                "Thread-static: the scope of the extraction running on the thread, set around each."),
            (typeof(Eggnog.Ruleset), RestoreClass.Copied, ["compiled", "rules", "rulesView"],
                "The global rules, published copy-on-write: the frame keeps each push-time ruleset's references, which the pop " +
                "writes back, the compiled rules and the view with volatile writes (RestoreRules)."),
            (typeof(Eggnog.Ruleset), RestoreClass.OutsideTheCopy, ["Graph", "Name", "Level"],
                "Fixed at definition, with the root's innermost open level then, which describes the ruleset: a ruleset of a " +
                "popped level is refused (PoppedHandles)."),

            // The queries and the lowered forms: CaptureLiveQueries and CaptureLowering, and their restores.
            (typeof(Eggnog.CompiledQuery), RestoreClass.Copied, ["disposed", "freed"],
                "False at the push for each query of the frame, which holds only live ones (CaptureIfLive), and written false " +
                "again by the pop under the query's lock, undoing a disposal inside the level (RestoreLive). A query defined " +
                "inside the level is in no save: its pop marks it disposed and freed, and frees nothing (MarkPopped)."),
            (typeof(Eggnog.CompiledQuery), RestoreClass.OutsideTheCopy, ["users"],
                "0 at a push and a pop: every call that uses a query at the writable root acquires it under the root's guard, " +
                "which both hold (asserted in DEBUG at the capture)."),
            (typeof(Eggnog.CompiledQuery), RestoreClass.OutsideTheCopy,
                ["sync", "graph", "columns", "Query", "Program", "Variants", "Serial", "Columns", "SortColumns"],
                "Fixed at definition; the variants' lowered forms have their own entry."),
            (typeof(Eggnog.CompiledQuery), RestoreClass.OutsideTheCopy, ["FreeHook"],
                "A test hook, which the restore leaves as it is."),
            (typeof(Eggnog.RuleVariants), RestoreClass.Copied, ["semiNaiveVariant", "naiveVariant"],
                "The frame keeps the pair, read under the lock, of the variants of every owner it holds, which the pop writes " +
                "back under the lock: a variant freed inside the level comes back with the engine's rule table, and one first " +
                "lowered there is forgotten with its rule (CaptureForms, RestoreForms)."),
            (typeof(Eggnog.RuleVariants), RestoreClass.OutsideTheCopy,
                ["sync", "program", "rule", "description", "naive", "Level"],
                "Fixed at construction, with the root's innermost open level then, by which the variants are inert once it is " +
                "popped."),
            (typeof(Eggnog.DeferredFree), RestoreClass.OutsideTheCopy, ["done", "Variants", "Owner"],
                "Decided by its owner's state, not by the frame: an entry becomes done once and stays, and the pop leaves " +
                "every entry and the graph's queue as they are."),

            // The schedulers: CaptureLiveSchedulers, CaptureSchedulers and CaptureSchedulerStates, and their restores.
            (typeof(Eggnog.RuleScheduler), RestoreClass.Copied, ["rules"],
                "The frame's copy of the map, which a removal clears in place, installed by the pop as the live map " +
                "(RestoreRules)."),
            (typeof(Eggnog.RuleScheduler), RestoreClass.Copied, ["removed"],
                "False at the push for each scheduler of the frame, since a removal takes a scheduler out of the graph's list " +
                "the frame copies, and written false again by the pop, undoing a removal inside the level (RestoreRules). A " +
                "scheduler added inside the level is in no save: its pop marks it removed and frees nothing (MarkPopped)."),
            (typeof(Eggnog.RuleScheduler), RestoreClass.OutsideTheCopy, ["Graph", "Prototype", "Name", "Level"],
                "Fixed when the scheduler is added, with the root's innermost open level then, which describes it: a scheduler " +
                "of a popped level is refused (PoppedHandles)."),
            (typeof(Eggnog.ScheduledRule), RestoreClass.Copied, ["worklistMayHoldRows"],
                "The frame keeps the flag of each scheduled rule of its schedulers, which the pop writes back " +
                "(RestoreSchedulers)."),
            (typeof(Eggnog.ScheduledRule), RestoreClass.OutsideTheCopy,
                ["Compiled", "Slot", "Variables", "Types", "ClassColumns", "Worklist", "Query", "Action"],
                "Fixed when the scheduled form is built; the lowered forms of its query and action variants have their own " +
                "entry."),
            (typeof(Eggnog.SchedulerState), RestoreClass.Copied, ["Instance", "Rules", "Seeded"],
                "The frame keeps the states the push marked taken, and nothing writes a taken state: a scope copies one before " +
                "it steps it (Scope.TakeSchedulerState), so the pop installs them as the push found them."),
            (typeof(Eggnog.SchedulerState), RestoreClass.OutsideTheCopy, ["captured"],
                "Set when the state is taken and never cleared, so it stays set after the pop, and the root copies the state " +
                "before it steps it again."),
            (typeof(Eggnog.ScheduledRuleState), RestoreClass.Copied, ["Pending", "ShouldSeek", "Progress", "Decided"],
                "An immutable record, which a taken state shares with the copies made from it, since a copy copies the " +
                "dictionary, not the records in it (SchedulerState.Copy): a step replaces a record, with arrays of its own, " +
                "and never writes one."),
            (typeof(Eggnog.ScheduledRuleState), RestoreClass.OutsideTheCopy, ["Initial"],
                "Static: the state of a rule never stepped."),
            (typeof(Eggnog.BackOffScheduler), RestoreClass.Copied, ["stats"],
                "The counts of a taken state's scheduler, which nothing writes: the root steps a clone (SchedulerState.Copy), " +
                "whose copy constructor copies each rule's counts, so the state the pop installs holds them as the push found " +
                "them."),
            (typeof(Eggnog.BackOffScheduler), RestoreClass.OutsideTheCopy, ["MatchLimit", "BanLength"],
                "Fixed at construction."),
            (typeof(Eggnog.BackOffRuleStats), RestoreClass.Copied,
                ["Iteration", "TimesApplied", "BannedUntil", "TimesBanned", "MatchLimit", "BanLength"],
                "Each rule's counts, which the scheduler's clone copies whole (Copy), so the counts of a taken state's " +
                "scheduler are never written."),

            // The column types and the function values' targets, which a pop keeps although a level writes them. A
            // type registered before the push has its engine parts in the save; one registered inside the level goes
            // with it.
            (typeof(Eggnog.ColumnType), RestoreClass.OutsideTheCopy, ["Name", "Kind", "ClrType"],
                "Fixed at construction."),
            (typeof(Eggnog.ColumnType), RestoreClass.OutsideTheCopy, ["Store", "Level"],
                "Set once, when the store adds the type (ValueStore.Add): the store, which the pop moves in place through the " +
                "graph's own field, and the root's innermost open level then, which describes the type: once that level is " +
                "popped, the type is in no type map and is refused (PoppedHandles)."),
            (typeof(Eggnog.BaseColumnType<,>), RestoreClass.OutsideTheCopy, ["values", "format", "order", "engineType", "sort"],
                "Fixed at registration: the engine's base value registry, which its restore moves in place, the delegates, and " +
                "the engine type and sort, over a base value type every save made since holds."),
            (typeof(Eggnog.DoubleColumnType), RestoreClass.OutsideTheCopy, ["values", "engineType", "sort"],
                "Fixed at registration: the engine's base value registry, which its restore moves in place, and the engine " +
                "type and sort, over a base value type every save made since holds."),
            (typeof(Eggnog.WidenedColumnType<>), RestoreClass.OutsideTheCopy,
                ["values", "widen", "narrow", "format", "engineType", "sort"],
                "Fixed at registration: the engine's base value registry, which its restore moves in place, the delegates, and " +
                "the engine type and sort, over a base value type every save made since holds."),
            (typeof(Eggnog.UnitColumnType), RestoreClass.OutsideTheCopy, ["engineType", "sort", "Unit"],
                "Fixed at construction, before any push: the engine type and sort, and the unit value's cell, which every save " +
                "holds."),
            (typeof(Eggnog.SortColumnType<>), RestoreClass.OutsideTheCopy, ["sort"],
                "Fixed at registration: the sort's extraction sort."),
            (typeof(Eggnog.SetColumnType<>), RestoreClass.OutsideTheCopy, ["element", "rebuild", "env", "counters", "sort"],
                "Fixed at registration: the element type and its flag, the type's environment and the database's counters, " +
                "which the engine's restore moves in place, and the extraction sort."),
            (typeof(Eggnog.SetColumnType<>), RestoreClass.OutsideTheCopy, ["rootCellOrder"],
                "Made on first use over the root's view of the containers, whose environments the engine's restore moves in " +
                "place, and the element type: nothing in it depends on an id a pop gives out again."),
            (typeof(Eggnog.SetColumnType<>), RestoreClass.OutsideTheCopy, ["valueOrder"],
                "Made on first use over the element type alone, which reads the graph's cells at each comparison: nothing " +
                "in it depends on an id a pop gives out again."),
            (typeof(Eggnog.MultiSetColumnType<>), RestoreClass.OutsideTheCopy, ["element", "rebuild", "env", "counters", "sort"],
                "Fixed at registration: the element type and its flag, the type's environment and the database's counters, " +
                "which the engine's restore moves in place, and the extraction sort."),
            (typeof(Eggnog.MultiSetColumnType<>), RestoreClass.OutsideTheCopy, ["rootEntryOrder"],
                "Made on first use over the root's view of the containers, whose environments the engine's restore moves in " +
                "place, and the element type: nothing in it depends on an id a pop gives out again."),
            (typeof(Eggnog.MultiSetColumnType<>), RestoreClass.OutsideTheCopy, ["valueEntryOrder"],
                "Made on first use over the element type alone, which reads the graph's cells at each comparison: nothing " +
                "in it depends on an id a pop gives out again."),
            (typeof(Eggnog.MapColumnType<,>), RestoreClass.OutsideTheCopy,
                ["key", "value", "rebuildKeys", "rebuildValues", "env", "counters", "sort"],
                "Fixed at registration: the key and value types and their flags, the type's environment and the database's " +
                "counters, which the engine's restore moves in place, and the extraction sort."),
            (typeof(Eggnog.MapColumnType<,>), RestoreClass.OutsideTheCopy, ["rootKeyOrder"],
                "Made on first use over the root's view of the containers, whose environments the engine's restore moves in " +
                "place, and the key type: nothing in it depends on an id a pop gives out again."),
            (typeof(Eggnog.MapColumnType<,>), RestoreClass.OutsideTheCopy, ["valueKeyOrder"],
                "Made on first use over the key type alone, which reads the graph's cells at each comparison: nothing in it " +
                "depends on an id a pop gives out again."),
            (typeof(Eggnog.PairColumnType<,>), RestoreClass.OutsideTheCopy,
                ["first", "second", "rebuildFirst", "rebuildSecond", "env", "counters", "sort"],
                "Fixed at registration: the element types and their flags, the type's environment and the database's " +
                "counters, which the engine's restore moves in place, and the extraction sort."),
            (typeof(Eggnog.VecColumnType<>), RestoreClass.OutsideTheCopy, ["element", "holdsClasses", "env", "counters", "sort"],
                "Fixed at registration: the element type and its flag, the type's environment and the database's counters, " +
                "which the engine's restore moves in place, and the extraction sort."),
            (typeof(Eggnog.FnColumnType<>), RestoreClass.OutsideTheCopy,
                ["inputs", "output", "wrap", "env", "counters", "targets", "sync"],
                "Fixed at registration: the signature and the wrapper, the function values' environment and the database's " +
                "counters, which the engine's restore moves in place, the graph's targets, and the lock under which a note " +
                "of a target's types writes partialTypes and the sort's inner sorts, a push reads the two and a pop writes " +
                "them back."),
            (typeof(Eggnog.FnColumnType<>), RestoreClass.MovedInPlace, ["sort"],
                "The extraction sort, fixed at registration, into which the pop moves the inner sorts the frame holds " +
                "(RestoreNotedTypes, FunctionSort.RestoreInnerSorts)."),
            (typeof(Eggnog.FnColumnType<>), RestoreClass.Copied, ["partialTypes"],
                "The element types noted, whose sorts are the sort's inner sorts, both published copy-on-write: the frame " +
                "keeps the push's references to the two arrays, read under the type's lock (CaptureNotedTypes), and the pop " +
                "writes both back under it (RestoreNotedTypes), so a type first noted inside the level goes at its pop, " +
                "whether it was registered there or before the push, and a note takes only the types the store holds " +
                "(NoteTypes). egglog's copies share partial_arcsorts (src/sort/fn.rs:79), which keep the sorts the values " +
                "made inside a popped level added, and its extractor walks sorts by name in their order " +
                "(src/extract.rs:246-286), so there the popped level goes on deciding later extractions, which a copy taken " +
                "at the push would not let it: an egglog defect fixed here (defect 30 of the engine map's list)."),
            (typeof(Eggnog.FnTargets), RestoreClass.OutsideTheCopy, ["graph", "sync"],
                "Fixed at construction."),
            (typeof(Eggnog.FnTargets), RestoreClass.OutsideTheCopy, ["byTarget", "byId"],
                "A pop leaves both as they are, as egglog's resolved functions are base values (src/lib.rs:1363), interned " +
                "in tables an e-graph and its push's copy share: byId only grows, so no id is given out twice; a target keeps " +
                "its id, which decides no order, since function values order by the cells the graph minted for them, as " +
                "egglog's do, cells which the pop gives back; and a target is taken again while its types are, " +
                "by reference, the ones the store holds (Resolve). One over a type a pop " +
                "dropped is replaced in byTarget, under a new id, when it is resolved once the type is registered again, and " +
                "until then its resolution fails, as the type is not registered; resolving a table defined inside a popped " +
                "level is refused (PoppedHandles). byTarget is keyed by the table's handle or the primitive, by reference, " +
                "where egglog's resolved functions are equal when their table actions and the names of their partially " +
                "applied arguments' sorts are, and a table action holds the table's id, layout and default " +
                "(src/sort/fn.rs:486-511, 515-529, egglog-bridge/src/lib.rs:1251-1257), so there a function value over a " +
                "table defined after a pop under the id, layout and default of one defined inside the level, and partially " +
                "applied arguments of sorts with the same names, names that one, where here the table is a target of its own " +
                "(defect 31 of the engine map's list)."),

            // The call sites, external functions the engine registers and the copy's registry shares, and their caches.
            (typeof(Eggnog.PrimitiveCall), RestoreClass.OutsideTheCopy,
                ["graph", "ruleName", "primitive", "parameters", "result", "argumentNames", "inBody", "joins", "overClasses",
                    "unionAction", "context"],
                "Fixed at construction; the union action holds only fixed ids (table 0, counter 1)."),
            (typeof(Eggnog.PrimitiveCall), RestoreClass.OutsideTheCopy, ["actions"],
                "Table actions by function id, a cache the restore keeps: each entry serves only the handle it records " +
                "(CachedTableAction), so one left under an id a pop gives out again is made again for the table that takes it."),
            (typeof(Eggnog.FilterCall), RestoreClass.OutsideTheCopy,
                ["graph", "ruleName", "primitive", "parameters", "boolean", "trueCell", "unit", "argumentNames", "overClasses",
                    "context"],
                "Fixed at construction; the bool type and the unit value are the graph's from its construction, before any " +
                "push, so every save holds the cells of true and of the unit value."),
            (typeof(Eggnog.FilterCall), RestoreClass.OutsideTheCopy, ["actions"],
                "Table actions by function id, a cache the restore keeps: each entry serves only the handle it records " +
                "(CachedTableAction), so one left under an id a pop gives out again is made again for the table that takes it."),
            (typeof(Eggnog.RuleCallbackCall), RestoreClass.OutsideTheCopy,
                ["graph", "ruleName", "definition", "names", "Types", "Variables"],
                "Fixed at construction."),
            (typeof(Eggnog.RuleCallbackCall), RestoreClass.OutsideTheCopy, ["actions"],
                "Table actions by function id, a cache the restore keeps: each entry serves only the handle it records " +
                "(CachedTableAction), so one left under an id a pop gives out again is made again for the table that takes it."),
            (typeof(Eggnog.MergePrimitiveCall), RestoreClass.OutsideTheCopy,
                ["graph", "functionName", "mergeName", "primitive", "parameters", "result", "overClasses", "unionAction"],
                "Fixed at construction; the union action holds only fixed ids (table 0, counter 1)."),
            (typeof(Eggnog.MergePrimitiveCall), RestoreClass.OutsideTheCopy, ["actions"],
                "Table actions by function id, a cache the restore keeps: each entry serves only the handle it records " +
                "(CachedTableAction), so one left under an id a pop gives out again is made again for the table that takes it."),

            // The record of the restore count that the library's extractor keeps.
            (typeof(Eggnog.Extractor), RestoreClass.OutsideTheCopy,
                ["engine", "sync", "constructorsAtCreation", "Scope", "Costs"],
                "Per extractor: the engine's extractor over the scope, the lock its calls take, the number of constructors " +
                "declared at its creation, the scope and the cost model."),
            (typeof(Eggnog.Extractor), RestoreClass.OutsideTheCopy, ["restoresAtCreation"],
                "Per extractor: the store's restore count at its creation, which every restore raises, a pop's and a failed " +
                "push's, so every call refuses after one (ThrowIfRestored)."),
        ];

        /// <summary>
        /// The types that derive from a listed type but are not listed, since the root never holds them, and why.
        /// </summary>
        static readonly (Type Type, string Reason)[] Excluded =
        [
            (typeof(OverlayDisplacedTable),
                "Child-only: the union-find table a child builds over its parent's. It cannot be cloned, so a root, whose " +
                "save clones every table, never holds one."),
        ];

        /// <summary>
        /// Every field a listed type declares has an entry: a field added to a listed type fails here until it has its
        /// class and reason.
        /// </summary>
        [Fact]
        public void EveryFieldHasAClass()
        {
            var classified = Rows.SelectMany(row => row.Fields.Select(field => (row.Type, field))).ToHashSet();
            var missing = new List<string>();
            foreach (var type in ListedTypes())
            {
                foreach (var field in DeclaredFields(type))
                {
                    if (classified.Contains((type, NameOf(field))) == false)
                        missing.Add($"{Describe(type)}.{NameOf(field)}");
                }
            }

            if (missing.Count > 0)
                Assert.Fail($"{missing.Count} field(s) have no restore class; give each a class and reason:\n{string.Join("\n", missing)}");
        }

        /// <summary>
        /// Every entry names fields its type declares, each once, with a reason, and lists a generic type open: an
        /// entry for a field removed or renamed fails here.
        /// </summary>
        [Fact]
        public void EveryEntryNamesAFieldOnce()
        {
            var problems = new List<string>();
            var seen = new HashSet<(Type, string)>();
            foreach (var (type, _, fields, reason) in Rows)
            {
                if (type.IsConstructedGenericType)
                    problems.Add($"{type}: list the generic type open");

                if (fields.Length == 0 || string.IsNullOrWhiteSpace(reason))
                    problems.Add($"{Describe(type)}: an entry with no field or no reason");

                var declared = DeclaredFields(type).Select(NameOf).ToHashSet(StringComparer.Ordinal);
                foreach (var field in fields)
                {
                    if (declared.Contains(field) == false)
                        problems.Add($"{Describe(type)}.{field}: the type declares no such field");
                    else if (seen.Add((type, field)) == false)
                        problems.Add($"{Describe(type)}.{field}: listed twice");
                }
            }

            if (problems.Count > 0)
                Assert.Fail($"{problems.Count} entry problem(s):\n{string.Join("\n", problems)}");
        }

        /// <summary>
        /// Every base type of a listed type, up to <see cref="object"/>, is listed when it declares a field:
        /// <see cref="BindingFlags.DeclaredOnly"/> never returns a base type's private fields, so an inherited field is
        /// seen only through the type that declares it.
        /// </summary>
        [Fact]
        public void EveryBaseTypeThatDeclaresAFieldIsListed()
        {
            var types = ListedTypes();
            var listed = types.ToHashSet();
            var missing = new List<string>();
            foreach (var type in types)
            {
                foreach (var baseType in BaseTypes(type))
                {
                    if (listed.Contains(baseType) == false && DeclaredFields(baseType).Any())
                        missing.Add($"{Describe(baseType)}, a base type of {Describe(type)}");
                }
            }

            if (missing.Count > 0)
                Assert.Fail($"{missing.Count} base type(s) that declare fields are not listed:\n{string.Join("\n", missing)}");
        }

        /// <summary>
        /// Every type of the Eggnog assembly that is not abstract and derives from a listed type is listed, or excluded
        /// with the reason the root never holds it; an excluded type derives from a listed one and is not listed. A new
        /// kind of table, container environment, intern table or column type fails here until it is listed or excluded.
        /// </summary>
        [Fact]
        public void EveryDerivedTypeIsListedOrExcluded()
        {
            var listed = ListedTypes().ToHashSet();
            var excluded = Excluded.Select(entry => entry.Type).ToHashSet();
            var problems = new List<string>();
            foreach (var type in typeof(Database).Assembly.GetTypes())
            {
                if (type.IsAbstract || listed.Contains(type) || excluded.Contains(type))
                    continue;

                if (BaseTypes(type).FirstOrDefault(listed.Contains) is { } listedBase)
                    problems.Add($"{Describe(type)}, derived from {Describe(listedBase)}: list it, or exclude it with the reason");
            }

            foreach (var (type, reason) in Excluded)
            {
                if (listed.Contains(type))
                    problems.Add($"{Describe(type)}: excluded and listed");
                else if (BaseTypes(type).Any(listed.Contains) == false)
                    problems.Add($"{Describe(type)}: excluded, but derives from no listed type");

                if (string.IsNullOrWhiteSpace(reason))
                    problems.Add($"{Describe(type)}: excluded with no reason");
            }

            if (problems.Count > 0)
                Assert.Fail($"{problems.Count} derived type problem(s):\n{string.Join("\n", problems)}");
        }

        /// <summary>
        /// Gets the listed types, in the order of their first entry.
        /// </summary>
        static List<Type> ListedTypes() => Rows.Select(row => row.Type).Distinct().ToList();

        /// <summary>
        /// Gets the base types of <paramref name="type"/> short of <see cref="object"/>, nearest first, each generic
        /// one by its definition.
        /// </summary>
        static IEnumerable<Type> BaseTypes(Type type)
        {
            for (var baseType = type.BaseType; baseType is not null && baseType != typeof(object); baseType = baseType.BaseType)
                yield return baseType.IsGenericType ? baseType.GetGenericTypeDefinition() : baseType;
        }

        /// <summary>
        /// Gets the fields <paramref name="type"/> declares, instance and static, public and not, skipping literals.
        /// </summary>
        static IEnumerable<FieldInfo> DeclaredFields(Type type)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly;
            return type.GetFields(flags).Where(field => field.IsLiteral == false);
        }

        /// <summary>
        /// Gets the name a field is listed under: an auto-property's backing field under the property's name, any other
        /// field under its own.
        /// </summary>
        static string NameOf(FieldInfo field)
        {
            const string suffix = ">k__BackingField";
            var name = field.Name;
            return name.StartsWith('<') && name.EndsWith(suffix, StringComparison.Ordinal) ? name[1..^suffix.Length] : name;
        }

        /// <summary>
        /// Names a type for a message, a generic one with its parameters.
        /// </summary>
        static string Describe(Type type)
        {
            if (type.IsGenericTypeDefinition == false)
                return type.Name;

            var parameters = string.Join(", ", type.GetGenericArguments().Select(parameter => parameter.Name));
            return $"{type.Name[..type.Name.IndexOf('`')]}<{parameters}>";
        }

    }

}
