using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Eggnog.Relations
{

    internal sealed partial class EGraph
    {

        /// <summary>
        /// Saves the root and opens a level, which <see cref="RestoreRoot"/> closes: egglog's push, which clones the
        /// e-graph (src/lib.rs:704-709). The root database is copied (<see cref="Relations.Store.SaveRoot"/>), and what
        /// the bridge's clone copies besides it (egglog-bridge/src/lib.rs:113-136) is kept with the copy: the
        /// functions, the rules (<see cref="RuleTable.Clone"/>) with the ones that have no plan, the panic cache, the
        /// report level and the root's rule progress (<see cref="EGraphContext.SaveProgress"/>). The action map is kept
        /// too (<see cref="ActionRegistry.Snapshot"/>), which egglog's copies share (egglog-bridge/src/lib.rs:130-135).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The root catches up first (<see cref="EGraphContext.CatchUpForSave"/>): every write staged at the root and
        /// not merged is merged, and a union-find that grew since the last rebuild is rebuilt, so the copy holds
        /// merged rows only, with no union left unrebuilt, as egglog's push finds them after a command that completes;
        /// a raw write that names an id displaced before the last rebuild leaves its row stale until the next rebuild,
        /// as anywhere at the root. A failure recorded and not taken stays for the next run, as egglog's push takes no
        /// panic. A merge of the catch-up that throws propagates, and nothing is saved; nor is anything saved when a
        /// merge function stages a host write during the catch-up, which the save refuses, leaving the write staged.
        /// The level opens last (<see cref="Relations.Store.CommitSave"/>), so a save that throws opens none.
        /// With nothing pending, a save takes no epoch: the clock is where it was.
        /// </para>
        /// <para>
        /// Locks. The save enters the root's thread domain first, which is never waited for: another thread holding it
        /// makes the save throw. It catches up holding the domain alone, as every flush does, so a merge function's
        /// call on another thread (a parallel merge's worker, or a thread it waits for) that defines a table, saves or
        /// restores is refused at the domain, as in any flush, rather than left waiting for a lock the save holds. For
        /// the copy it then takes the e-graph's definition gate and the store's definition lock
        /// (<see cref="Relations.Store.DefinitionLock"/>), in the order <see cref="AddTable"/> takes them before it
        /// enters the domain; as the domain is never waited for, the two orders cannot deadlock. The domain keeps out
        /// every write, run and rebuild of the root, and the locks keep out tables and counters added on other threads
        /// while the copy is taken. The caller keeps out the rest for the whole call, since they take only their own
        /// locks, or none, which the save takes at most briefly, around its copy of each piece: rules defined and
        /// freed; external functions registered and freed, and panic functions made; container and base value types
        /// registered; containers interned from another thread; ids minted (<see cref="FreshId"/>, whose mint during
        /// the copy is in it or not by chance); reads that take no domain, such as an extractor made through the root
        /// API; and a buffer (<see cref="Database.NewBuffer"/>) or an execution state of the root database held open
        /// across the call. A rule builder made before the save does not build after the level's restore
        /// (<see cref="EGraphRuleBuilder.Build"/>). <see cref="GetCanonInUf"/> may read beside a restore, and beside a
        /// save with nothing to catch up, and sees the root before or after it; beside a catch-up it reads the
        /// union-find that the catch-up's merges change, as beside any flush. DEBUG builds compare
        /// <see cref="DescribeRootCounts"/> before and after the copy, so a registration made on another thread during
        /// the save shows, and check the root's invariants after the catch-up.
        /// </para>
        /// <para>
        /// O(database size), the copy's cost.
        /// </para>
        /// </remarks>
        /// <returns>The snapshot, for the restore that closes the level it opened.</returns>
        /// <exception cref="InvalidOperationException">The root is frozen; the call comes from inside an operation of
        /// the root's thread domain (a write batch's or raw escape's action, a visitor, a rule's action or external, a
        /// merge); the domain is held by another thread; a merge function the catch-up ran staged a host write at the
        /// root; or a container type registered on another thread during the copy landed after the copy took the
        /// container values (in DEBUG builds, any change during the copy to what <see cref="DescribeRootCounts"/>
        /// counts).</exception>
        /// <exception cref="OverflowException">The clock or the ids ran out during the catch-up; nothing is
        /// saved.</exception>
        internal RootSnapshot SaveRoot()
        {
            var context = store.Root;
            Store.ThrowIfRootFrozen(context);
            root.ThrowIfReentrant(nameof(SaveRoot));
            using var scope = context.Domain.Enter();

            // A freeze on another thread can complete before the enter: it holds the domain until its frozen flag is
            // written.
            Store.ThrowIfRootFrozen(context);

            // The catch-up runs merge functions, so it runs before the locks, as every flush runs without them. A host
            // write one of them staged stays staged, and the save refuses it.
            root.CatchUpForSave();
            if (root.IsClean == false)
                throw new InvalidOperationException("A merge function staged a write at the root during the save's catch-up; flush the root and save again.");

            lock (definitionGate)
            {
                lock (store.DefinitionLock)
                {
                    string? counts = null;
#if DEBUG
                    root.CheckInvariants();
                    counts = DescribeRootCounts();
#endif
                    var storage = store.SaveRoot();
                    var savedRules = rules.Clone();
                    var unplanned = new List<RuleInfo>();
                    savedRules.CopyLive(unplanned);
                    unplanned.RemoveAll(rule => rule.CachedPlan is not null);
                    Dictionary<string, ExternalFunctionId> savedPanics;
                    DenseIdMap<ExternalFunctionId, string> savedMessages;
                    lock (registrationGate)
                    {
                        savedPanics = new Dictionary<string, ExternalFunctionId>(panicFuncs, StringComparer.Ordinal);
                        savedMessages = panicFuncMessages.Clone();
                    }

                    var snapshot = new RootSnapshot(this, storage, Volatile.Read(ref functions), Volatile.Read(ref functionTables), savedRules, unplanned.ToArray(), savedPanics,
                        savedMessages, actionRegistry.Snapshot, ReportLevel, root.SaveProgress(), counts);
                    CheckRootCounts(counts, "while the root was saved");
                    store.CommitSave(storage);
                    return snapshot;
                }
            }
        }

        /// <summary>
        /// Restores the root to <paramref name="snapshot"/>, the save of the innermost open level, and closes the
        /// level: egglog's pop, which puts back the clone its push kept (src/lib.rs:715-728), but in place. The root
        /// database takes the copy's contents (<see cref="Relations.Store.RestoreRoot"/>): its rows and unions, its
        /// tables, counters, external functions, container types and containers, base value types and class constants,
        /// so the ids, timestamps and table ids the level took are given out again. The e-graph's union-find is the
        /// restored table 0; the functions, the rules (<see cref="RuleTable.RestoreFrom"/>), the panic cache, the
        /// action map, the report level and the root's rule progress are as they were at the save; a rule that had no
        /// plan at the save forgets a plan built since (<see cref="RuleInfo.ForgetPlan"/>); and host writes staged at
        /// the root since are dropped.
        /// </summary>
        /// <remarks>
        /// <para>
        /// What lies outside the copy stays: the change stamp (<see cref="EGraphContext.Version"/>) never goes back,
        /// and moves once if it moved since the save; <see cref="Relations.Store.RestoreCount"/> rises, so every
        /// extractor that watches the root is stale (<see cref="ExtractionWatch"/>); a failure recorded and not taken
        /// stays for the next run, as egglog's copies share their panic channel; base values interned in the level, in
        /// types registered before the save, keep their values, since the copy shares those types' intern tables, as
        /// egglog's copies share theirs; rule generations keep rising
        /// (<see cref="RuleTable"/>); and context-local slots and values stay. The action map is put back, where
        /// egglog's copies share one registry (<see cref="ActionRegistry"/>).
        /// </para>
        /// <para>
        /// The objects that hold the root's state stay the ones their holders hold: the e-graph, its root context, the
        /// root database with its catalog, counters, container values and environments, and base values. A value, id or
        /// function id taken before the restore names what the restored root names by it.
        /// </para>
        /// <para>
        /// Locks. The restore takes the e-graph's definition gate, the store's definition lock and the root's thread
        /// domain, the order <see cref="AddTable"/> takes them, and runs no merge function. The caller's part is that
        /// of <see cref="SaveRoot"/>; besides, a mint that races the restore's counters is lost and its id is given out
        /// again. A rule builder made before the restore does not build after it
        /// (<see cref="EGraphRuleBuilder.Build"/>), since the level may have made ids it recorded. Every refusal and
        /// every allocation comes before the first write, and the writes only store references and copy into the
        /// arrays allocated, so a restore that passes its checks completes. The snapshot is consumed. DEBUG builds
        /// check the root's invariants afterwards, and compare <see cref="DescribeRootCounts"/> with the save's, so a
        /// piece the restore missed shows. O(tables + container types × shards + rules).
        /// </para>
        /// </remarks>
        /// <param name="snapshot">The snapshot of the innermost open level.</param>
        /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">The snapshot is another e-graph's.</exception>
        /// <exception cref="InvalidOperationException">The snapshot was restored already, or its level is not the
        /// innermost open one; the root is frozen; the call comes from inside an operation of the root's thread domain;
        /// or the domain is held by another thread.</exception>
        internal void RestoreRoot(RootSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (ReferenceEquals(snapshot.Owner, this) == false)
                throw new ArgumentException("The snapshot was saved from another e-graph.", nameof(snapshot));

            store.ThrowIfNotRestorable(snapshot.Storage);
            root.ThrowIfReentrant(nameof(RestoreRoot));
            lock (definitionGate)
            {
                lock (store.DefinitionLock)
                {
                    using var scope = store.Root.Domain.Enter();

                    // Allocated before the first write; the store checks the snapshot again inside the domain before
                    // its own first write.
                    var (slots, reserved) = rules.NewRestoreArrays();
                    store.RestoreRoot(snapshot.Storage);
                    unionFind = store.RootUnionFind;
                    Volatile.Write(ref functionTables, snapshot.FunctionTables);
                    Volatile.Write(ref functions, snapshot.Functions);
                    rules.RestoreFrom(snapshot.Rules, slots, reserved);
                    foreach (var rule in snapshot.Unplanned)
                        rule.ForgetPlan();

                    lock (registrationGate)
                    {
                        panicFuncs = snapshot.PanicFuncs;
                        panicFuncMessages = snapshot.PanicFuncMessages;
                    }

                    actionRegistry.Restore(snapshot.Actions);
                    ReportLevel = snapshot.ReportLevel;
                    root.RestoreProgress(snapshot.Progress);
                    root.ClearHostWrites();
#if DEBUG
                    root.CheckInvariants();
#endif
                    CheckRootCounts(snapshot.Counts, "across the restore");
                }
            }
        }

        /// <summary>
        /// Describes, on one line, the sizes of what a save copies and a restore puts back: the root database's tables
        /// and counters, the rule table's count and capacity, the external functions, the panic functions, the action
        /// map, the container types with each environment's size, and the base value types. DEBUG builds compare it
        /// before and after a save's copy, and after a restore with the save's (<see cref="SaveRoot"/>,
        /// <see cref="RestoreRoot"/>). Reads without the domain, so it is a snapshot while other threads define.
        /// </summary>
        /// <returns>The description.</returns>
        internal string DescribeRootCounts()
        {
            var containers = db.Containers;
            var text = new StringBuilder()
                .Append("tables ").Append(db.TableCount)
                .Append(", counters ").Append(db.Counters.Count)
                .Append(", rules ").Append(rules.Count).Append(" of ").Append(rules.Capacity)
                .Append(", external functions ").Append(db.ExternalFunctions.Count)
                .Append(", panic functions ").Append(PanicFunctionCount)
                .Append(", actions ").Append(actionRegistry.Count)
                .Append(", container types ").Append(containers.TypeCount)
                .Append(" (");

            var first = true;
            foreach (var (_, environment) in containers.Environments)
            {
                if (first == false)
                    text.Append(' ');

                text.Append(environment.Count);
                first = false;
            }

            return text.Append("), base value types ").Append(db.BaseValues.TypeCount).ToString();
        }

        /// <summary>
        /// Adds to <paramref name="violations"/> every holder of the e-graph that does not name the root's own, each
        /// starting with <c>holders:</c>: the e-graph's union-find is the store's
        /// (<see cref="Relations.Store.RootUnionFind"/>); its function tables are its functions' tables, each
        /// registered with the schema; and every handle of the action registry is a declared function's, under that
        /// function's name and over its table, which catches a name whose table the root lacks or has given to another
        /// function. All hold by construction, and the root's restore points every holder at the restored state
        /// (<see cref="RestoreRoot"/>). The root context's checker calls it
        /// (<see cref="EGraphContext.CheckInvariants"/>). The holders are read together under the definition gate,
        /// which <see cref="AddTable"/> publishes them under, so a declaration made on another thread at a frozen root
        /// shows whole or not at all. O(functions).
        /// </summary>
        /// <param name="violations">Receives one line per violation.</param>
        internal void CollectHolderViolations(List<string> violations)
        {
            ArgumentNullException.ThrowIfNull(violations);
            DisplacedTable finder;
            FunctionInfo[] current;
            TableId[] tables;
            Dictionary<string, TableAction> actions;
            lock (definitionGate)
            {
                finder = unionFind;
                current = functions;
                tables = functionTables;
                actions = actionRegistry.Snapshot;
            }

            if (ReferenceEquals(finder, store.RootUnionFind) == false)
                Context.Report(violations, "holders: the e-graph's union-find is not the store's");

            if (tables.Length != current.Length)
                Context.Report(violations, $"holders: the e-graph lists {tables.Length} function tables for {current.Length} functions");

            var schema = store.Schema;
            var declared = new HashSet<(string Name, TableId Table)>();
            for (var f = 0; f < current.Length; f++)
            {
                var info = current[f];
                declared.Add((info.Name, info.Table));
                if (f < tables.Length && tables[f] != info.Table)
                    Context.Report(violations, $"holders: the e-graph lists table {tables[f]} for function {f} ({info.Name}), whose table is {info.Table}");

                if (schema[info.Table] is null)
                    Context.Report(violations, $"holders: the table {info.Table} of function {f} ({info.Name}) is not registered with the schema");
            }

            foreach (var (name, action) in actions)
            {
                if (declared.Contains((name, action.Table)) == false)
                    Context.Report(violations, $"holders: the action registry's handle for {name} is over table {action.Table}, which no function of that name has");
            }
        }

        /// <summary>
        /// Throws when <see cref="DescribeRootCounts"/> differs from <paramref name="expected"/>: the DEBUG check of a
        /// save and a restore (<see cref="SaveRoot"/>, <see cref="RestoreRoot"/>).
        /// </summary>
        /// <param name="expected">The description to compare with; <c>null</c> compares nothing.</param>
        /// <param name="when">When the counts changed, for the message.</param>
        [Conditional("DEBUG")]
        void CheckRootCounts(string? expected, string when)
        {
            var actual = DescribeRootCounts();
            if (expected is not null && actual != expected)
                throw new InvalidOperationException($"The root's counts changed {when}: {expected}; now {actual}.");
        }

    }

}
