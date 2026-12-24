namespace Eggnog
{

    /// <summary>
    /// The engine-independent normal form of a rule: its registers, atoms, body steps and head operations, and its class
    /// constants. Immutable once built.
    /// </summary>
    internal sealed class RuleProgram
    {

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="name">The rule's name.</param>
        /// <param name="registers">The registers: body registers first, then head registers.</param>
        /// <param name="atoms">The atoms, in flattening order: the engine's variant order.</param>
        /// <param name="steps">The body steps, in a valid placement order.</param>
        /// <param name="head">The head operations, in builder-call order.</param>
        /// <param name="writtenIdConstants">The class constants' cells as written, by <see cref="OperandKind.IdConstant"/>
        /// index.</param>
        /// <param name="idConstantValues">The class constants as written, with the origins of the scopes that returned
        /// them, one per distinct cell and origin.</param>
        /// <param name="namedRegisters">The registers of the declared body variables, then of the <c>Make</c> variables;
        /// -1 for a variable bound to a constant or unused.</param>
        public RuleProgram(string name, ProgramRegister[] registers, ProgramAtom[] atoms, ProgramStep[] steps, HeadOp[] head,
            uint[] writtenIdConstants, ClassId[] idConstantValues, int[] namedRegisters)
        {
            Name = name;
            Registers = registers;
            Atoms = atoms;
            Steps = steps;
            Head = head;
            WrittenIdConstants = writtenIdConstants;
            IdConstantValues = idConstantValues;
            NamedRegisters = namedRegisters;
            foreach (var op in head)
            {
                if (op.Kind is HeadOpKind.Write or HeadOpKind.Delete && op.Table is FunctionHandle { Merge: not null } function)
                    RootOnlyWrite ??= function;
            }
        }

        /// <summary>
        /// Gets the rule's name.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets the registers: body registers first, then head registers.
        /// </summary>
        public ProgramRegister[] Registers { get; }

        /// <summary>
        /// Gets the atoms, in flattening order: the engine's variant order.
        /// </summary>
        public ProgramAtom[] Atoms { get; }

        /// <summary>
        /// Gets the body steps (lets, filters and not-equals), in a valid placement order.
        /// </summary>
        public ProgramStep[] Steps { get; }

        /// <summary>
        /// Gets the head operations, in builder-call order.
        /// </summary>
        public HeadOp[] Head { get; }

        /// <summary>
        /// Gets the class constants' cells as written, by <see cref="OperandKind.IdConstant"/> index.
        /// </summary>
        public uint[] WrittenIdConstants { get; }

        /// <summary>
        /// Gets the class constants as written, with the origins of the scopes that returned them: one per distinct
        /// cell and origin, in the order the program first holds each, where <see cref="WrittenIdConstants"/> has one
        /// per cell. A query checks every one against the scope it runs in at each call (<see cref="QueryRunner"/>), so
        /// that a cell held from two origins, such as a class made inside a push level that has been popped and the
        /// class that took its id after the pop, is refused when either value is. A rule's constants are checked at its
        /// definition, each where it is written.
        /// </summary>
        public ClassId[] IdConstantValues { get; }

        /// <summary>
        /// Gets the registers of the declared body variables, then of the <c>Make</c> variables; -1 for a variable bound
        /// to a constant or unused.
        /// </summary>
        public int[] NamedRegisters { get; }

        /// <summary>
        /// Gets the first function the head writes or deletes from whose merge is not a lattice
        /// (<see cref="FunctionMerge"/>), which only the root may write, so that the program runs only there; <c>null</c>
        /// when there is none.
        /// </summary>
        public FunctionHandle? RootOnlyWrite { get; }

        /// <summary>
        /// Gets whether the atoms match subsumed rows too: a scheduler's query, as egglog at 5e655cae builds it
        /// (<c>src/scheduler.rs</c>, <c>query(&amp;rule.body, true)</c>); every other program matches only rows that are not
        /// subsumed.
        /// </summary>
        public bool IncludeSubsumed { get; init; }

        /// <summary>
        /// Gets the context of the body's primitives, egglog's: <see cref="PrimitiveAccess.Pure"/> for a semi-naive rule's
        /// body, <see cref="PrimitiveAccess.Read"/> for a naive rule's and a query's.
        /// </summary>
        public PrimitiveAccess BodyContext { get; init; } = PrimitiveAccess.Pure;

        /// <summary>
        /// Gets the context of the head's primitives, egglog's: <see cref="PrimitiveAccess.Write"/> for a semi-naive rule's
        /// head, <see cref="PrimitiveAccess.Full"/> for a naive rule's.
        /// </summary>
        public PrimitiveAccess HeadContext { get; init; } = PrimitiveAccess.Write;

        /// <summary>
        /// Gets the number of body registers: the head registers follow them.
        /// </summary>
        public int BodyRegisterCount
        {
            get
            {
                var count = 0;
                foreach (var register in Registers)
                    if (register.Kind != RegisterKind.Head)
                        count++;

                return count;
            }
        }

        /// <inheritdoc />
        public override string ToString() => $"{Name}: {Atoms.Length} atoms, {Steps.Length} steps, {Head.Length} head operations";

    }

}
