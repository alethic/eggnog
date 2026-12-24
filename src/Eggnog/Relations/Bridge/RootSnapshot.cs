using System;
using System.Collections.Generic;

namespace Eggnog.Relations
{

    /// <summary>
    /// What <see cref="EGraph.SaveRoot"/> keeps of the root for <see cref="EGraph.RestoreRoot"/>, as egglog's push
    /// keeps a clone of its e-graph (src/lib.rs:704-709): the storage's snapshot (<see cref="StoreSnapshot"/>), and
    /// what the bridge's clone copies besides its database (egglog-bridge/src/lib.rs:113-136): the functions, the rules
    /// with the ones that had no plan, the panic cache, the report level and the root's rule progress; and the action
    /// map, which egglog's clone shares rather than copies. Only its e-graph reads it, but for the id counter the copy
    /// holds (<see cref="IdCounter"/>), which the library's push reads for the origin of the level it opens.
    /// </summary>
    /// <remarks>
    /// A save opens a level with the snapshot, and the restore of that level consumes it: the e-graph takes its arrays,
    /// maps and tables as its own and changes them from then on, so nothing of it is read again. Its properties never
    /// change.
    /// </remarks>
    internal sealed class RootSnapshot
    {

        /// <summary>
        /// Initializes a snapshot of <paramref name="owner"/>'s root.
        /// </summary>
        /// <param name="owner">The e-graph whose root the snapshot saves.</param>
        /// <param name="storage">The storage's snapshot (<see cref="Store.SaveRoot"/>).</param>
        /// <param name="functions">The functions, by id, as published.</param>
        /// <param name="functionTables">The functions' tables, as published with them.</param>
        /// <param name="rules">A copy of the rule table (<see cref="RuleTable.Clone"/>).</param>
        /// <param name="unplanned">The live rules that had no plan.</param>
        /// <param name="panicFuncs">A copy of the panic cache, by message.</param>
        /// <param name="panicFuncMessages">A copy of the panic cache's messages, by function.</param>
        /// <param name="actions">The action registry's map (<see cref="ActionRegistry.Snapshot"/>).</param>
        /// <param name="reportLevel">The report level.</param>
        /// <param name="progress">Copies of the root's rule progress
        /// (<see cref="EGraphContext.SaveProgress"/>).</param>
        /// <param name="counts">What <see cref="EGraph.DescribeRootCounts"/> returned for the root, or <c>null</c> when
        /// the build does not compare it.</param>
        internal RootSnapshot(EGraph owner, StoreSnapshot storage, FunctionInfo[] functions, TableId[] functionTables, RuleTable rules, RuleInfo[] unplanned, Dictionary<string, ExternalFunctionId> panicFuncs, DenseIdMap<ExternalFunctionId, string> panicFuncMessages, Dictionary<string, TableAction> actions, ReportLevel reportLevel, (int[] Keys, RuleProgress[] Values, int Count) progress, string? counts)
        {
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(storage);
            ArgumentNullException.ThrowIfNull(functions);
            ArgumentNullException.ThrowIfNull(functionTables);
            ArgumentNullException.ThrowIfNull(rules);
            ArgumentNullException.ThrowIfNull(unplanned);
            ArgumentNullException.ThrowIfNull(panicFuncs);
            ArgumentNullException.ThrowIfNull(panicFuncMessages);
            ArgumentNullException.ThrowIfNull(actions);
            ArgumentNullException.ThrowIfNull(progress.Keys, nameof(progress));
            ArgumentNullException.ThrowIfNull(progress.Values, nameof(progress));

            Owner = owner;
            Storage = storage;
            Functions = functions;
            FunctionTables = functionTables;
            Rules = rules;
            Unplanned = unplanned;
            PanicFuncs = panicFuncs;
            PanicFuncMessages = panicFuncMessages;
            Actions = actions;
            ReportLevel = reportLevel;
            Progress = progress;
            Counts = counts;
        }

        /// <summary>
        /// Gets the e-graph whose root the snapshot saves.
        /// </summary>
        internal EGraph Owner { get; }

        /// <summary>
        /// Gets the storage's snapshot: the root database's copy and what the store keeps with it.
        /// </summary>
        internal StoreSnapshot Storage { get; }

        /// <summary>
        /// Gets the store's id counter as the copy holds it: every id given out before the save is below it, and the
        /// restore gives out the others again. One counter read.
        /// </summary>
        internal long IdCounter => Storage.Copy.Counters.Read(Storage.Owner.IdCounter);

        /// <summary>
        /// Gets the functions at the save, by id: the array the e-graph then published, which is never written.
        /// </summary>
        internal FunctionInfo[] Functions { get; }

        /// <summary>
        /// Gets the functions' tables at the save, in function order: the array published with
        /// <see cref="Functions"/>.
        /// </summary>
        internal TableId[] FunctionTables { get; }

        /// <summary>
        /// Gets the copy of the rule table taken at the save, which shares the rules.
        /// </summary>
        internal RuleTable Rules { get; }

        /// <summary>
        /// Gets the rules that were live and had no plan at the save: the restore forgets a plan built since
        /// (<see cref="RuleInfo.ForgetPlan"/>).
        /// </summary>
        internal RuleInfo[] Unplanned { get; }

        /// <summary>
        /// Gets the copy of the eager panic functions by message taken at the save.
        /// </summary>
        internal Dictionary<string, ExternalFunctionId> PanicFuncs { get; }

        /// <summary>
        /// Gets the copy of the eager panic functions' messages by function taken at the save.
        /// </summary>
        internal DenseIdMap<ExternalFunctionId, string> PanicFuncMessages { get; }

        /// <summary>
        /// Gets the action registry's map at the save, which is never written.
        /// </summary>
        internal Dictionary<string, TableAction> Actions { get; }

        /// <summary>
        /// Gets the report level at the save.
        /// </summary>
        internal ReportLevel ReportLevel { get; }

        /// <summary>
        /// Gets the copies of the root's rule progress taken at the save.
        /// </summary>
        internal (int[] Keys, RuleProgress[] Values, int Count) Progress { get; }

        /// <summary>
        /// Gets what <see cref="EGraph.DescribeRootCounts"/> returned at the save, which DEBUG builds compare after the
        /// restore; <c>null</c> in other builds.
        /// </summary>
        internal string? Counts { get; }

    }

}
