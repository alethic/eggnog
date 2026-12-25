using System;
using System.Collections.Generic;
using System.Threading;

namespace Eggnog
{

    /// <summary>
    /// A rule as one scheduler steps it: egglog's <c>SchedulerRuleInfo</c> (<c>src/scheduler.rs</c>), the rule split in
    /// two over a worklist. Its query rule is the rule's body, semi-naive, whose head collects the match's columns
    /// (<see cref="RuleProgram.MatchColumns"/>) into the rule's slot; its action rule matches the worklist, runs the
    /// rule's head and deletes the worklist row it fired. Built once per scheduler and rule, and shared by every scope.
    /// </summary>
    /// <remarks>
    /// As egglog at 5e655cae builds it, the query matches subsumed rows too (<see cref="RuleProgram.IncludeSubsumed"/>).
    /// The worklist is context-private, so a child's is its own; its rows are canonical when staged and deleted by the
    /// bits the action rule matched. A column may be a constant, which the query collects, and the action rule matches
    /// and deletes: a class constant as its canonical id in the scope that runs the two, which the row holds too.
    /// </remarks>
    internal sealed class ScheduledRule
    {

        bool worklistMayHoldRows;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        ScheduledRule(CompiledRule compiled, int slot, ColumnType[] types, int[] classColumns, TableHandle worklist, RuleVariants query,
            RuleVariants action)
        {
            Compiled = compiled;
            Slot = slot;
            Types = types;
            ClassColumns = classColumns;
            Worklist = worklist;
            Query = query;
            Action = action;
        }

        /// <summary>
        /// Gets the rule, as compiled.
        /// </summary>
        public CompiledRule Compiled { get; }

        /// <summary>
        /// Gets the rule's slot: the key of its query's buffer in <see cref="ScopeRuntime.SchedulerMatches"/>, unique in
        /// the graph.
        /// </summary>
        public int Slot { get; }

        /// <summary>
        /// Gets the columns of a match.
        /// </summary>
        public MatchColumns Columns => Compiled.Program.MatchColumns;

        /// <summary>
        /// Gets the column types of a match's values.
        /// </summary>
        public ColumnType[] Types { get; }

        /// <summary>
        /// Gets the columns of a match that hold classes, which a step canonicalizes in the matches it offers: egglog's
        /// held-back matches keep the ids they were found with (defect 9 of <c>history/egglog-engine-map.md</c>).
        /// </summary>
        public int[] ClassColumns { get; }

        /// <summary>
        /// Gets the worklist: a context-private relation of the matches chosen for one step.
        /// </summary>
        public TableHandle Worklist { get; }

        /// <summary>
        /// Gets or sets whether a step of the rule failed after it chose matches, so that a scope's worklist may still
        /// hold rows: such a worklist is never given to another rule (<see cref="RuleScheduler"/>). Set by any scope's
        /// step, read when the scheduler is removed.
        /// </summary>
        public bool WorklistMayHoldRows
        {
            get => Volatile.Read(ref worklistMayHoldRows);
            set => Volatile.Write(ref worklistMayHoldRows, value);
        }

        /// <summary>
        /// Gets the query rule's variants, of which the semi-naive one runs.
        /// </summary>
        public RuleVariants Query { get; }

        /// <summary>
        /// Gets the action rule's variants, of which the naive one runs; its statistics are the rule's.
        /// </summary>
        public RuleVariants Action { get; }

        /// <summary>
        /// Builds the scheduled form of <paramref name="compiled"/> for <paramref name="scheduler"/>, defining its
        /// worklist. Called under the graph's definition lock.
        /// </summary>
        /// <param name="graph">The graph.</param>
        /// <param name="scheduler">The scheduler.</param>
        /// <param name="compiled">The rule.</param>
        /// <param name="slot">The rule's slot.</param>
        /// <returns>The scheduled rule.</returns>
        /// <exception cref="ArgumentException">The rule's match has no column.</exception>
        /// <exception cref="InvalidOperationException">Another thread is using the writable root.</exception>
        public static ScheduledRule Create(EGraph graph, RuleScheduler scheduler, CompiledRule compiled, int slot)
        {
            var program = compiled.Program;
            if (HasColumns(program) == false)
                throw new ArgumentException(NoColumns(compiled.Rule));

            var operands = program.MatchColumns.Operands;
            var types = new ColumnType[operands.Length];
            var classColumns = new List<int>();
            for (var i = 0; i < types.Length; i++)
            {
                types[i] = operands[i].Type;
                if (types[i].InvolvesClasses)
                    classColumns.Add(i);
            }

            var description = compiled.Variants.Description + "@" + scheduler.Name;
            // A worklist is an internal table, never entered among the user's table names, so a user's table of the same
            // name is another table; its name holds a space, so it is never an egglog symbol.
            var worklist = graph.TakeWorklist("$worklist " + description, types);
            var query = new RuleProgram(program.Name, program.Registers, program.Atoms, program.Steps,
                [new HeadOp(HeadOpKind.Collect, null, operands, slot, null)], program.WrittenIdConstants, program.IdConstantOrigins)
            {
                IncludeSubsumed = true,
                BodyContext = program.BodyContext,
                HeadContext = program.HeadContext,
            };

            var head = new HeadOp[program.Head.Length + 1];
            program.Head.CopyTo(head, 0);
            head[^1] = new HeadOp(HeadOpKind.Delete, worklist, operands, -1, null);
            var action = new RuleProgram(program.Name, program.Registers, [new ProgramAtom(worklist, operands)], [], head,
                program.WrittenIdConstants, program.IdConstantOrigins)
            {
                BodyContext = program.BodyContext,
                HeadContext = program.HeadContext,
            };
            return new ScheduledRule(compiled, slot, types, classColumns.ToArray(), worklist,
                new RuleVariants(query, null, description + ":query", false),
                new RuleVariants(action, compiled.Rule, description + ":action", true));
        }

        /// <summary>
        /// Gets why <paramref name="rule"/> cannot be scheduled when its match has no column.
        /// </summary>
        /// <param name="rule">The rule.</param>
        /// <returns>The message.</returns>
        public static string NoColumns(Rule rule) =>
            $"Rule '{rule.Name}' cannot be scheduled: its match has no column, since its head uses no variable of its body and no class "
            + "constant, and no equality or repeated call of its body leaves one. egglog at 5e655cae divides by the length of a match, and "
            + "panics on one without columns; egglog 3.0.0 fires such a rule.";

        /// <summary>
        /// Gets whether a rule can be scheduled: its match has a column.
        /// </summary>
        /// <param name="program">The rule's program.</param>
        /// <returns>Whether it has one.</returns>
        public static bool HasColumns(RuleProgram program) => program.MatchColumns.Operands.Length > 0;

    }

}
