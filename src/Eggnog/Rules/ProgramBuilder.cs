using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Eggnog
{

    /// <summary>
    /// The mutable state of one compilation: the registers and what replaced them, the body's atoms and steps, the
    /// class constants, and the head. <see cref="RuleCompiler"/> drives it; every error is a <see
    /// cref="RuleDefinitionException"/> naming the rule, with a fixed message saying what is wrong.
    /// </summary>
    /// <remarks>
    /// Before the body is resolved, operands name raw registers, one per variable and per call; an equality replaces a
    /// register by another or by a literal, and the registers that one stands for are a class. Resolution numbers the
    /// classes that stay registers (body registers first, then head registers), substitutes constants, places the
    /// steps, and checks range restriction. One instance per compilation; not thread-safe.
    /// </remarks>
    internal sealed partial class ProgramBuilder
    {

        readonly EGraph graph;
        readonly RuleDraft draft;
        readonly Scope? owner;
        readonly string ruleName;
        readonly bool query;

        /// <summary>
        /// The context of the body's primitives, and the body as a refusal names it.
        /// </summary>
        readonly PrimitiveAccess bodyContext;
        readonly string bodySite;

        /// <summary>
        /// The context of the head's primitives, and the head as a refusal names it.
        /// </summary>
        readonly PrimitiveAccess headContext;
        readonly string headSite;

        /// <summary>
        /// Whether the lowering interns its constants: <c>false</c> in a twin that only checks the draft, and in
        /// <see cref="Check"/>, which give a new constant a placeholder cell (<see cref="Placeholder"/>).
        /// </summary>
        bool interns = true;

        /// <summary>
        /// The placeholder cells of the new constants of a builder that interns nothing.
        /// </summary>
        readonly Dictionary<(ColumnType, object), uint> placeholders = new();

        /// <summary>
        /// The constants that have a placeholder cell, in the order they were met: the n-th has the cell
        /// <c>uint.MaxValue - n</c>.
        /// </summary>
        readonly List<(ColumnType Type, object Value)> newConstants = new();

        readonly List<ColumnType> rawTypes = new();
        readonly List<string> rawNames = new();
        readonly List<RegisterKind> rawKinds = new();

        /// <summary>
        /// The value the definition knows each raw register to have: a constant's, or the unit value of an atom that
        /// only holds; <c>null</c> for any other.
        /// </summary>
        readonly List<Operand?> known = new();

        /// <summary>
        /// The operand that replaced each raw register (<see cref="Canonicalize"/>); <c>null</c> for one that stands.
        /// </summary>
        readonly List<Operand?> replacedBy = new();

        readonly HashSet<string> variableNames = new(StringComparer.Ordinal);
        readonly Dictionary<Term, int> declared = new(ReferenceEqualityComparer.Instance);
        readonly Dictionary<Term, string> makeVariables = new(ReferenceEqualityComparer.Instance);
        readonly Dictionary<Term, int> made = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// The output of each call in the body, by the term that states it, for a rewrite's left side.
        /// </summary>
        readonly Dictionary<Term, Operand> outputs = new(ReferenceEqualityComparer.Instance);

        readonly Dictionary<string, int> headMemo = new(StringComparer.Ordinal);
        readonly Dictionary<Primitive, int> primitiveIds = new(ReferenceEqualityComparer.Instance);
        readonly List<uint> idCells = new();
        readonly List<ScopeOrigin> idOrigins = new();
        readonly Dictionary<uint, int> idIndex = new();
        readonly List<HeadOp> head = new();

        List<ProgramRegister> registers = new();
        int[] finalOf = Array.Empty<int>();
        bool[] bound = Array.Empty<bool>();
        ProgramAtom[] atoms = Array.Empty<ProgramAtom>();
        ProgramStep[] steps = Array.Empty<ProgramStep>();
        int fresh;

        /// <summary>
        /// Initializes a compilation of <paramref name="draft"/>.
        /// </summary>
        /// <param name="graph">The graph.</param>
        /// <param name="draft">The draft.</param>
        /// <param name="owner">The rule's owner scope; <c>null</c> for a global rule or a query.</param>
        /// <param name="query">Whether the draft is a query's: its class constants are checked at each call, against the
        /// scope it runs in, rather than against an owner here.</param>
        public ProgramBuilder(EGraph graph, RuleDraft draft, Scope? owner, bool query = false)
        {
            this.graph = graph;
            this.draft = draft;
            this.owner = owner;
            this.query = query;
            ruleName = draft.Name;

            // egglog's contexts: a semi-naive rule's body pure and its head write, a naive rule's body read and its head
            // full, a check-shaped query read.
            (bodyContext, bodySite, headContext, headSite) =
                query ? (PrimitiveAccess.Read, "a query", PrimitiveAccess.Read, "a query")
                : draft.Naive ? (PrimitiveAccess.Read, "a naive rule's body", PrimitiveAccess.Full, "a naive rule's head")
                : (PrimitiveAccess.Pure, "a semi-naive rule's body", PrimitiveAccess.Write, "a semi-naive rule's head");
        }

        /// <summary>
        /// Compiles the draft into a program: variables, body normalization, range restriction and step order, and the
        /// head.
        /// </summary>
        /// <returns>The program.</returns>
        /// <exception cref="RuleDefinitionException">The draft is not a valid rule.</exception>
        public RuleProgram Build()
        {
            InternLiterals(static builder => builder.CheckRule());
            CheckRule();
            return Program(Columns());
        }

        /// <summary>
        /// Checks the draft as <see cref="Build"/> does, short of interning its constants: what a definition of several
        /// rules runs on a rule before it interns any constant, so that a refused definition registers and interns none.
        /// The builder is spent afterwards.
        /// </summary>
        /// <exception cref="RuleDefinitionException">The draft is not a valid rule.</exception>
        public void Check()
        {
            interns = false;
            CheckRule();
        }

        /// <summary>
        /// Every check of <see cref="Build"/>: variables, body normalization, range restriction and step order, and the
        /// head.
        /// </summary>
        void CheckRule()
        {
            DeclareVariables();
            foreach (var fact in draft.Body)
                AddBodyFact(fact);

            ResolveBody();
            foreach (var item in draft.Head)
                AddHeadItem(item);
        }

        /// <summary>
        /// Compiles a query's draft: the body checked and normalized as a rule's, and a head of one
        /// <see cref="HeadOpKind.Collect"/> of the declared variables in declaration order. Each declared variable must be
        /// bound by the body or by an equality with a constant; a constant-bound one collects the constant.
        /// </summary>
        /// <returns>The program.</returns>
        /// <exception cref="RuleDefinitionException">The draft is not a valid query.</exception>
        public RuleProgram BuildQuery()
        {
            InternLiterals(static builder => builder.LowerQuery());
            LowerQuery();
            return Program(MatchColumns.None);
        }

        /// <summary>
        /// Makes the program of what the builder lowered.
        /// </summary>
        RuleProgram Program(MatchColumns columns) =>
            new(ruleName, registers.ToArray(), atoms, steps, head.ToArray(), idCells.ToArray(), idOrigins.ToArray())
            {
                MatchColumns = columns,
                BodyContext = bodyContext,
                HeadContext = headContext,
            };

        /// <summary>
        /// Lowers a query's draft: the body checked and normalized as a rule's, and the head's collector of the declared
        /// variables.
        /// </summary>
        void LowerQuery()
        {
            var columns = new Term[draft.Variables.Count];
            for (var i = 0; i < columns.Length; i++)
                columns[i] = draft.Variables[i].Variable;

            LowerCollect(columns);
        }

        /// <summary>
        /// Lowers a draft whose head collects <paramref name="columns"/>: a query's.
        /// </summary>
        void LowerCollect(IReadOnlyList<Term> columns)
        {
            DeclareVariables();
            foreach (var fact in draft.Body)
                AddBodyFact(fact);

            ResolveBody();
            var operands = new Operand[columns.Count];
            for (var i = 0; i < operands.Length; i++)
                operands[i] = EvalHead(columns[i]);

            head.Add(new HeadOp(HeadOpKind.Collect, null, operands, -1, null));
        }

        /// <summary>
        /// Interns the draft's value constants before it is lowered, in the order egglog interns a rule's: the body's,
        /// as its atoms are left (<see cref="InternBodyLiterals"/>), then those of the head's items (<see
        /// cref="LiteralOrder"/>); the lowering then finds them interned, where it would intern them in the order it
        /// meets them. First <paramref name="lower"/> checks the draft in a twin builder that interns nothing, as
        /// egglog typechecks a rule before it lowers it: a refused draft interns no constant, and the twin's atoms are
        /// the body's.
        /// </summary>
        /// <param name="lower">The lowering this builder is about to run.</param>
        /// <exception cref="RuleDefinitionException">The draft is not valid.</exception>
        void InternLiterals(Action<ProgramBuilder> lower)
        {
            var twin = new ProgramBuilder(graph, draft, owner, query) { interns = false };
            lower(twin);
            twin.InternBodyLiterals();
            var order = new LiteralOrder(InternConstant, Parts);
            foreach (var item in draft.Head)
            {
                switch (item.Kind)
                {
                    case HeadItemKind.Then:
                        order.Write(item.Fact!);
                        break;
                    case HeadItemKind.Make:
                        order.Call(item.Left!.Shape);
                        break;
                    case HeadItemKind.Rewrite:
                        order.Call(item.Right!.Shape);
                        break;
                    case HeadItemKind.Subsume or HeadItemKind.Delete when item.Fact is RelationFact row:
                        order.Action(row.Arguments, null);
                        break;
                    case HeadItemKind.Subsume or HeadItemKind.Delete when item.Left?.Shape is { Kind: TermShapeKind.Application } term:
                        order.Action(term.Arguments, null);
                        break;
                }
            }
        }

        /// <summary>
        /// Gets the parts of a constant egglog writes as a call (<see cref="LiteralOrder.Parts"/>); <c>null</c> for a
        /// plain one, or one of a type the lowering refuses.
        /// </summary>
        TermShape[]? Parts(TermShape shape) =>
            ConstantTypeOf(shape) is { } type ? LiteralOrder.Parts(type, shape.Constant!, graph.Values) : null;

        /// <summary>
        /// Gets a constant's column type, or <c>null</c> when it is not registered or belongs to another graph, which the
        /// lowering refuses.
        /// </summary>
        ColumnType? ConstantTypeOf(TermShape shape)
        {
            var type = shape.ConstantType ?? (graph.Values.TryGetType(shape.ClrType, out var known) ? known : null);
            return type is null || (type.Store is not null && ReferenceEquals(type.Store, graph.Values) == false) ? null : type;
        }

        /// <summary>
        /// Interns a constant's value ahead of the lowering. A constant the lowering refuses, of a type that is not
        /// registered or belongs to another graph, or that holds classes, is left to it, as is one its type refuses.
        /// </summary>
        void InternConstant(TermShape shape)
        {
            if (ConstantTypeOf(shape) is { InvolvesClasses: false } type)
                Intern(type, shape.Constant!);
        }

        /// <summary>
        /// Interns the constant that an operand of this builder, which interns nothing, is a placeholder for
        /// (<see cref="Placeholder"/>); nothing for any other operand.
        /// </summary>
        void InternPlaceholder(Operand operand)
        {
            var index = uint.MaxValue - operand.Bits;
            if (operand.Kind == OperandKind.Constant && index < newConstants.Count && ReferenceEquals(newConstants[(int)index].Type, operand.Type))
                Intern(operand.Type, newConstants[(int)index].Value);
        }

        /// <summary>
        /// Interns a value ahead of the lowering, unless its type refuses it.
        /// </summary>
        static void Intern(ColumnType type, object value)
        {
            try
            {
                type.EncodeObject(value);
            }
            catch (ArgumentException)
            {
                // ConstantOperand refuses it, with the rule's name.
            }
        }

        /// <summary>
        /// Makes a register per declared variable, in declaration order, and then per rewrite, for its class; and
        /// records the <c>Make</c> variables. Duplicate names and unknown types are errors. A rewrite's class variable
        /// has no name to be a duplicate of, only a label it renders as, as egglog's has a generated symbol
        /// (src/ast/desugar.rs:306-316).
        /// </summary>
        void DeclareVariables()
        {
            foreach (var (name, type, variable) in draft.Variables)
            {
                if (variableNames.Add(name) == false)
                    throw Error($"variable '{name}' is declared twice");

                var resolved = type ?? ResolveType(variable.ClrType);
                declared.Add(variable, NewRegister(resolved, name, RegisterKind.Declared));
            }

            foreach (var item in draft.Head)
            {
                if (item.Kind is not (HeadItemKind.Make or HeadItemKind.Rewrite))
                    continue;

                var name = item.Variable!.Shape.Name!;
                var type = ResolveType(item.Variable.ClrType);
                if (item.Kind == HeadItemKind.Rewrite)
                    declared.Add(item.Variable, NewRegister(type, name, RegisterKind.Declared));
                else if (variableNames.Add(name))
                    makeVariables.Add(item.Variable, name);
                else
                    throw Error($"variable '{name}' is declared twice");
            }
        }

        /// <summary>
        /// Flattens one body fact into atoms, as egglog's <c>Facts::to_query</c> does (src/ast/mod.rs:1397-1432): the
        /// calls of its terms, then the fact, a call itself whose output is a row or the unit value, or an equality of
        /// its two sides.
        /// </summary>
        void AddBodyFact(Fact fact)
        {
            switch (fact)
            {
                case RelationFact relation:
                {
                    CheckTable(relation.Table);
                    var key = new Operand[relation.Arguments.Length];
                    for (var i = 0; i < key.Length; i++)
                        key[i] = FlattenBody(relation.Arguments[i]);

                    AddCall(BodyAtomKind.Row, relation.Table, key, graph.Unit, relation.Table.Name, UnitValue);
                    break;
                }
                case EqualityFact equality when IsSameLiteral(equality.Left.Shape, equality.Right.Shape):
                    // egglog's canonicalize drops an equality of two equal literals before it interns either.
                    break;
                case EqualityFact equality:
                    Equate(FlattenBody(equality.Left), FlattenBody(equality.Right));
                    break;
                case NotEqualFact notEqual:
                    AddCall(BodyAtomKind.NotEqual, null, [FlattenBody(notEqual.Left), FlattenBody(notEqual.Right)], graph.Unit, "!=", UnitValue);
                    break;
                case ExistsFact exists:
                    FlattenBody(exists.Application);
                    break;
                case FilterFact filter:
                {
                    var shape = filter.Condition.Shape;
                    if (shape.Kind == TermShapeKind.Computation)
                    {
                        var primitive = shape.Primitive!;
                        var (parameters, result) = CheckPrimitive(primitive, body: true);
                        if (result.ClrType != typeof(bool))
                            throw Error($"primitive '{primitive.Name}' returns {result.Name}, not bool, so it cannot filter");

                        if (primitive.FilterName is { } name)
                        {
                            var arguments = FlattenArguments(shape.Arguments, parameters, primitive, body: true);

                            // Only the library gives a primitive a filter form, so this != is egglog's, the call
                            // that IsNot states too.
                            if (name == "!=")
                                AddCall(BodyAtomKind.NotEqual, null, arguments, graph.Unit, name, UnitValue);
                            else
                                AddCall(BodyAtomKind.Filter, primitive, arguments, graph.Unit, name, UnitValue);

                            break;
                        }
                    }

                    // Any other condition is a term that egglog's guard takes: (guard (p a)).
                    AddGuard(FlattenBody(filter.Condition));
                    break;
                }
                default:
                    throw Error($"a {fact.GetType().Name} cannot appear in a rule");
            }
        }

        /// <summary>
        /// Turns a body term into an operand, adding an atom for each call in it, after those of its arguments.
        /// </summary>
        Operand FlattenBody(Term term)
        {
            var shape = term.Shape;
            switch (shape.Kind)
            {
                case TermShapeKind.Variable:
                {
                    CheckOwner(shape);
                    if (declared.TryGetValue(term, out var register))
                        return Operand.Register(register, rawTypes[register]);

                    if (makeVariables.TryGetValue(term, out var made))
                        throw Error($"head variable '{made}' made by Make appears in When");

                    throw Error($"variable '{shape.Name}' belongs to another rule");
                }
                case TermShapeKind.Constant:
                    return FlattenConstant(shape);
                case TermShapeKind.Application:
                {
                    var table = shape.Table!;
                    CheckTable(table);
                    var key = new Operand[shape.Arguments.Length];
                    for (var i = 0; i < key.Length; i++)
                        key[i] = FlattenBody(shape.Arguments[i]);

                    return outputs[term] = AddCall(BodyAtomKind.Row, table, key, table.Output!, table.Name);
                }
                default:
                {
                    var primitive = shape.Primitive!;
                    var (parameters, result) = CheckPrimitive(primitive, body: true);
                    var arguments = FlattenArguments(shape.Arguments, parameters, primitive, body: true);
                    return outputs[term] = ReferenceEquals(primitive, BooleanPrimitives.Guard)
                        ? AddGuard(arguments[0])
                        : AddCall(BodyAtomKind.Compute, primitive, arguments, result, primitive.Name);
                }
            }
        }

        /// <summary>
        /// Turns a body constant into an operand: a literal, or the output of the call that egglog writes it as, whose
        /// value is the constant. A class the caller holds is a global there, a call of no argument
        /// (src/ast/remove_globals.rs), and a container, a <c>BigInt</c> or a <c>BigRat</c> a call of its parts.
        /// </summary>
        Operand FlattenConstant(TermShape shape)
        {
            var constant = ConstantOperand(shape);
            if (constant.Kind == OperandKind.IdConstant)
                return AddCall(BodyAtomKind.Constant, constant.Type, [constant], constant.Type, constant.Type.Name, constant);

            if (Parts(shape) is not { } parts)
                return constant;

            var output = FlattenCall(constant.Type, parts);
            known[output.Index] = constant;
            return output;
        }

        /// <summary>
        /// Adds the call that egglog writes a constant as, after the calls among its parts. A map's is a chain of
        /// calls, each of which inserts an entry into the map of the entries before it (src/sort/map.rs:157-171).
        /// egglog runs each of these calls. The library makes the whole constant only, so one inside it has no value.
        /// </summary>
        /// <param name="type">The constant's type.</param>
        /// <param name="parts">The constant's parts (<see cref="LiteralOrder.Parts"/>).</param>
        /// <returns>The output of the call.</returns>
        Operand FlattenCall(ColumnType type, TermShape[] parts)
        {
            if (type.ExtractionSort is not Relations.MapSort)
                return AddCall(BodyAtomKind.Constant, type, Array.ConvertAll(parts, FlattenPart), type, type.Name);

            var map = AddCall(BodyAtomKind.Constant, type, [], type, type.Name);
            for (var i = 0; i < parts.Length; i += 2)
                map = AddCall(BodyAtomKind.Constant, type, [map, FlattenPart(parts[i]), FlattenPart(parts[i + 1])], type, type.Name);

            return map;
        }

        /// <summary>
        /// Turns a part of a body constant into an operand: a literal, or the output of the call that egglog writes the
        /// part as.
        /// </summary>
        Operand FlattenPart(TermShape part) => Parts(part) is { } parts ? FlattenCall(part.ConstantType!, parts) : ConstantOperand(part);

        /// <summary>
        /// Flattens a computation's arguments, checking each against its parameter's type.
        /// </summary>
        Operand[] FlattenArguments(Term[] terms, ColumnType[] parameters, Primitive primitive, bool body)
        {
            var arguments = new Operand[terms.Length];
            for (var i = 0; i < terms.Length; i++)
            {
                arguments[i] = body ? FlattenBody(terms[i]) : EvalHead(terms[i]);
                if (ReferenceEquals(arguments[i].Type, parameters[i]) == false)
                    throw Error($"primitive '{primitive.Name}' takes {parameters[i].Name} as argument {i + 1}, not {arguments[i].Type.Name}");
            }

            return arguments;
        }

        /// <summary>
        /// Adds an equality of two operands to the body; their types must agree.
        /// </summary>
        void Equate(Operand left, Operand right)
        {
            if (ReferenceEquals(left.Type, right.Type) == false)
                throw Error($"variables '{Literal(left)}' ({left.Type.Name}) and '{Literal(right)}' ({right.Type.Name}) are equated");

            body.Add(new BodyAtom(BodyAtomKind.Equality, null, [left, right], UnitValue));
        }

        /// <summary>
        /// Leaves the body's atoms as egglog does (<see cref="NormalizeBody"/>), resolves the register classes, turns
        /// the atoms into the program's atoms and steps, orders the steps, and checks that every step's inputs are
        /// bound (range restriction).
        /// </summary>
        void ResolveBody()
        {
            NormalizeBody();

            // A class whose registers have a known value has it; of two, it keeps one, and the two are compared. Where
            // a literal replaced them, as in (= (guard b) ()), both are the unit value: no other known value is a
            // literal.
            var pending = new List<ProgramStep>();
            for (var i = 0; i < known.Count; i++)
            {
                var survivor = Survivor(Operand.Register(i, rawTypes[i]));
                if (known[i] is not { } value || survivor.IsRegister == false || survivor.Index == i)
                    continue;

                if (known[survivor.Index] is { } other)
                    EquateConstants(other, value, pending);
                else
                    known[survivor.Index] = value;
            }

            // A call inside a constant has no value here, so its column, the same in every match, holds the unit value.
            foreach (var atom in body)
                if (atom.Kind == BodyAtomKind.Constant)
                    known[atom.Output.Index] ??= UnitValue;

            finalOf = new int[rawTypes.Count];
            Array.Fill(finalOf, -1);
            registers = new List<ProgramRegister>();
            for (var i = 0; i < finalOf.Length; i++)
            {
                var survivor = Survivor(Operand.Register(i, rawTypes[i]));
                if (survivor.IsRegister == false || known[survivor.Index] is not null || finalOf[survivor.Index] >= 0)
                    continue;

                finalOf[survivor.Index] = registers.Count;
                registers.Add(new ProgramRegister(rawTypes[i], rawNames[i], rawKinds[i]));
            }

            var rows = new List<ProgramAtom>();
            for (var i = 0; i < body.Count; i++)
            {
                var atom = body[i];
                var inputs = Array.ConvertAll(atom.Inputs, Resolve);
                switch (atom.Kind)
                {
                    case BodyAtomKind.Row:
                        var table = (TableHandle)atom.Head!;
                        rows.Add(new ProgramAtom(table, table.IsRelation ? inputs : [.. inputs, Resolve(atom.Output)]));
                        break;
                    case BodyAtomKind.Compute:
                        pending.Add(new ProgramStep(ProgramStepKind.Let, (Primitive)atom.Head!, inputs, Resolve(atom.Output)));
                        break;
                    case BodyAtomKind.Filter when IsGuardOfItsOwnCall(i):
                        // The call is the step before: the two are one, a filter by the call.
                        pending[^1] = pending[^1] with { Kind = ProgramStepKind.Filter, Target = default };
                        break;
                    case BodyAtomKind.Filter:
                        pending.Add(new ProgramStep(ProgramStepKind.Filter, (Primitive)atom.Head!, inputs, default));
                        break;
                    case BodyAtomKind.NotEqual:
                        pending.Add(new ProgramStep(ProgramStepKind.NotEqual, null, inputs, default));
                        break;
                    case BodyAtomKind.Equal:
                        pending.Add(new ProgramStep(ProgramStepKind.Equal, null, inputs, default));
                        break;
                }
            }

            atoms = rows.ToArray();
            bound = new bool[registers.Count];
            foreach (var atom in atoms)
                foreach (var column in atom.Columns)
                    if (column.IsRegister)
                        bound[column.Index] = true;

            // The steps run in the order of their atoms, as egglog runs a query's primitives after its join
            // (egglog-bridge/src/rule.rs:448-470, 742-754), so no call runs for a match that a filter stated before it
            // drops. A step that takes what a later call gives waits for that call, where egglog panics.
            var placed = new List<ProgramStep>(pending.Count);
            while (pending.FindIndex(step => step.Arguments.All(IsBound)) is var next and >= 0)
            {
                var step = pending[next];
                if (step.Kind == ProgramStepKind.Let && step.Target.IsRegister)
                    bound[step.Target.Index] = true;

                placed.Add(step);
                pending.RemoveAt(next);
            }

            if (pending.Count > 0)
                throw Error($"variable '{UnboundName(pending[0], pending, 0)}' is not bound by any When clause");

            steps = placed.ToArray();
        }

        /// <summary>
        /// Gets whether an atom of the body is a guard of the call before it, whose output nothing else reads.
        /// </summary>
        bool IsGuardOfItsOwnCall(int index) =>
            index > 0 && ReferenceEquals(body[index].Head, Primitives.IsTrue)
                && body[index - 1] is { Kind: BodyAtomKind.Compute } call && call.Output == body[index].Inputs[0]
                && replacements.Exists(by => Survivor(by) == call.Output) == false;

        /// <summary>
        /// Names the first unbound input of an unplaced step, following generated registers to the step that would have
        /// bound them.
        /// </summary>
        string UnboundName(ProgramStep step, List<ProgramStep> pending, int depth)
        {
            foreach (var argument in step.Arguments)
            {
                if (IsBound(argument))
                    continue;

                var register = registers[argument.Index];
                if (register.Kind == RegisterKind.Fresh && depth < pending.Count)
                {
                    foreach (var other in pending)
                        if (other.Kind == ProgramStepKind.Let && other.Target.IsRegister && other.Target.Index == argument.Index)
                            return UnboundName(other, pending, depth + 1);
                }

                return register.Name;
            }

            return "?";
        }

        /// <summary>
        /// Processes one head item.
        /// </summary>
        void AddHeadItem(HeadItem item)
        {
            switch (item.Kind)
            {
                case HeadItemKind.Then:
                    AddHeadFact(item.Fact!);
                    break;
                case HeadItemKind.Make:
                {
                    var operand = EvalHead(item.Left!);
                    made[item.Variable!] = operand.Index;
                    break;
                }
                case HeadItemKind.Subsume:
                    AddSubsume(item);
                    break;
                case HeadItemKind.Delete:
                    AddDelete(item);
                    break;
                case HeadItemKind.Callback:
                    AddCallback(item.Callback!);
                    break;
                default:
                    // A rewrite's right side is made, and a function application there would be read, which egglog
                    // refuses in an action (LookupInRuleDisallowed, src/typechecking.rs:896-904); here it would be a write.
                    if (item.Right!.Shape is { Kind: TermShapeKind.Application, Table.Kind: TableKind.Function })
                        throw Error($"a rewrite's right side is made, and '{item.Right.Shape.Table.Name}' is a function, which a head does not read");

                    AddHeadFact(new EqualityFact(item.Variable!, item.Right));
                    break;
            }
        }

        /// <summary>
        /// Turns a rule callback into a <see cref="HeadOpKind.Callback"/> over the variables it sees: each declared
        /// variable the body binds, and each <c>Make</c> variable made before it, in declaration order.
        /// </summary>
        void AddCallback(RuleCallbackDefinition callback)
        {
            var variables = new List<Term>();
            var inputs = new List<Operand>();
            foreach (var (_, _, variable) in draft.Variables)
            {
                if (declared.TryGetValue(variable, out var raw) == false)
                    continue;

                var operand = Resolve(Operand.Register(raw, rawTypes[raw]));
                if (operand.IsRegister && bound[operand.Index] == false)
                    continue;

                variables.Add(variable);
                inputs.Add(operand);
                reads.Add(Operand.Register(raw, rawTypes[raw]));
            }

            foreach (var (variable, register) in made)
            {
                variables.Add(variable);
                inputs.Add(Operand.Register(register, registers[register].Type));
            }

            head.Add(new HeadOp(HeadOpKind.Callback, null, inputs.ToArray(), -1, null)
            {
                Callback = callback,
                CallbackVariables = variables.ToArray(),
            });
        }

        /// <summary>
        /// Turns a subsumption into a <see cref="HeadOpKind.Subsume"/> of the key of a subsumable relation row or
        /// constructor application. The key's terms are evaluated as head terms (egglog lowers <c>(subsume (f
        /// args...))</c> with the arguments evaluated as actions too), except for a rewrite's left side, whose
        /// arguments are the operands the body bound when it matched it: so the row the body matched is the one
        /// subsumed, and a left side that reads a function, which a head may not, is subsumed too (egglog's action
        /// would look the function up).
        /// </summary>
        void AddSubsume(HeadItem item)
        {
            TableHandle table;
            Term[] arguments;
            if (item.Fact is { } fact)
            {
                if (fact is not RelationFact relation)
                    throw Error($"Subsume takes relation rows and constructor terms; {fact} is not a relation row");

                table = relation.Table;
                arguments = relation.Arguments;
            }
            else
            {
                var shape = item.Left!.Shape;
                if (shape.Kind != TermShapeKind.Application)
                {
                    // egglog: "Subsumed rewrite must have a function call on the lhs" (src/ast/desugar.rs:320-333).
                    throw Error(item.Variable is null
                        ? $"Subsume takes relation rows and constructor terms; {item.Left} is not an application"
                        : $"a subsuming rewrite's left side must be a constructor application, not {item.Left}");
                }

                table = shape.Table!;
                arguments = shape.Arguments;
            }

            CheckTable(table);
            CheckWritable(table);
            if (table.Subsumable == false)
                throw Error($"'{table.Name}' is not subsumable: only relations and constructors are, unless defined with Subsumable false");

            Operand[] inputs;
            if (item.Fact is null && item.Variable is not null)
            {
                inputs = BodyOperands(arguments);
            }
            else
            {
                inputs = new Operand[arguments.Length];
                for (var i = 0; i < inputs.Length; i++)
                    inputs[i] = EvalHead(arguments[i]);
            }

            head.Add(new HeadOp(HeadOpKind.Subsume, table, inputs, -1, null));
        }

        /// <summary>
        /// Turns a deletion into a <see cref="HeadOpKind.Delete"/> of the key of a relation row or a function or
        /// constructor application. The key's terms are evaluated as head terms, as egglog lowers <c>(delete (f
        /// args...))</c> with the arguments evaluated as actions.
        /// </summary>
        void AddDelete(HeadItem item)
        {
            TableHandle table;
            Term[] arguments;
            if (item.Fact is { } fact)
            {
                if (fact is not RelationFact relation)
                    throw Error($"Delete takes relation rows and function or constructor applications; {fact} is not a relation row");

                table = relation.Table;
                arguments = relation.Arguments;
            }
            else
            {
                var shape = item.Left!.Shape;
                if (shape.Kind != TermShapeKind.Application)
                    throw Error($"Delete takes relation rows and function or constructor applications; {item.Left} is not an application");

                table = shape.Table!;
                arguments = shape.Arguments;
            }

            CheckTable(table);
            CheckWritable(table);
            var inputs = new Operand[arguments.Length];
            for (var i = 0; i < inputs.Length; i++)
                inputs[i] = EvalHead(arguments[i]);

            head.Add(new HeadOp(HeadOpKind.Delete, table, inputs, -1, null));
        }

        /// <summary>
        /// Gets the operands the body bound for the arguments of a rewrite's left side: a call's is its output. The
        /// head also reads the variables and the held classes inside a call, as egglog's does, which evaluates the
        /// arguments again (src/ast/desugar.rs:320-334).
        /// </summary>
        Operand[] BodyOperands(Term[] terms)
        {
            var operands = new Operand[terms.Length];
            for (var i = 0; i < operands.Length; i++)
            {
                if (outputs.TryGetValue(terms[i], out var output) == false)
                {
                    operands[i] = EvalHead(terms[i]);
                    continue;
                }

                ReadArguments(terms[i]);
                reads.Add(output);
                operands[i] = Resolve(output);
            }

            return operands;
        }

        /// <summary>
        /// Reads the variables and the held classes among the arguments of a call that the body states, and of the
        /// calls among them.
        /// </summary>
        void ReadArguments(Term call)
        {
            foreach (var argument in call.Shape.Arguments)
            {
                if (outputs.ContainsKey(argument))
                    ReadArguments(argument);
                else
                    EvalHead(argument);
            }
        }

        /// <summary>
        /// Turns a head fact into writes and unions.
        /// </summary>
        void AddHeadFact(Fact fact)
        {
            switch (fact)
            {
                case RelationFact relation:
                {
                    CheckTable(relation.Table);
                    CheckWritable(relation.Table);
                    var inputs = new Operand[relation.Arguments.Length];
                    for (var i = 0; i < inputs.Length; i++)
                        inputs[i] = EvalHead(relation.Arguments[i]);

                    head.Add(new HeadOp(HeadOpKind.Insert, relation.Table, inputs, -1, null));
                    break;
                }
                case EqualityFact equality:
                {
                    var left = equality.Left.Shape;
                    var right = equality.Right.Shape;
                    if (IsApplication(left, TableKind.Function))
                        Write(left, equality.Right);
                    else if (IsApplication(right, TableKind.Function))
                        Write(right, equality.Left);
                    else if (IsApplication(left, TableKind.Constructor) && IsApplication(right, TableKind.Constructor) == false)
                        Write(left, equality.Right);
                    else if (IsApplication(right, TableKind.Constructor) && IsApplication(left, TableKind.Constructor) == false)
                        Write(right, equality.Left);
                    else if (ResolveType(equality.Left.ClrType).Kind == ColumnKind.Sort)
                        head.Add(new HeadOp(HeadOpKind.Union, null, new[] { EvalHead(equality.Left), EvalHead(equality.Right) }, -1, null));
                    else
                        throw Error($"equality of two values that is not a function write: {equality.Left} = {equality.Right}");

                    break;
                }
                case NotEqualFact:
                    throw Error("head facts are writes; 'IsNot' is a filter");
                case ExistsFact exists:
                    // egglog's action of an expression for its effect alone: a let of its value, never used
                    // (src/core.rs:765-770). A function's application reads, which a head does not.
                    EvalHead(exists.Application);
                    break;
                case FilterFact:
                    throw Error("head facts are writes; 'True' is a filter");
                default:
                    throw Error($"a {fact.GetType().Name} cannot appear in a rule");
            }
        }

        /// <summary>
        /// Writes a function or constructor row: the application's keys, then <paramref name="value"/>.
        /// </summary>
        void Write(TermShape application, Term value)
        {
            var table = application.Table!;
            CheckTable(table);
            CheckWritable(table);
            var inputs = new Operand[application.Arguments.Length + 1];
            for (var i = 0; i < application.Arguments.Length; i++)
                inputs[i] = EvalHead(application.Arguments[i]);

            inputs[^1] = EvalHead(value);
            head.Add(new HeadOp(HeadOpKind.Write, table, inputs, -1, null));
        }

        /// <summary>
        /// Turns a head term into an operand: a bound register, a constant, a get-or-add or a computation.
        /// </summary>
        Operand EvalHead(Term term)
        {
            var shape = term.Shape;
            switch (shape.Kind)
            {
                case TermShapeKind.Variable:
                {
                    CheckOwner(shape);
                    if (declared.TryGetValue(term, out var raw))
                    {
                        var read = Operand.Register(raw, rawTypes[raw]);
                        var operand = Resolve(read);
                        if (operand.IsRegister && bound[operand.Index] == false)
                            throw Error($"variable '{shape.Name}' is not bound by any When clause");

                        reads.Add(read);
                        return operand;
                    }

                    if (makeVariables.TryGetValue(term, out var name))
                    {
                        if (made.TryGetValue(term, out var register))
                            return Operand.Register(register, registers[register].Type);

                        throw Error($"head variable '{name}' is used before its Make");
                    }

                    throw Error($"variable '{shape.Name}' belongs to another rule");
                }
                case TermShapeKind.Constant:
                {
                    var constant = ConstantOperand(shape);
                    if (constant.Kind == OperandKind.IdConstant)
                        reads.Add(HeldClass(constant));

                    return constant;
                }
                case TermShapeKind.Application:
                {
                    var table = shape.Table!;
                    CheckTable(table);
                    CheckWritable(table);
                    if (table.Kind != TableKind.Constructor)
                        throw Error($"actions do not read; match '{table.Name}' in When");

                    var inputs = new Operand[shape.Arguments.Length];
                    for (var i = 0; i < inputs.Length; i++)
                        inputs[i] = EvalHead(shape.Arguments[i]);

                    var key = "g" + table.Index.ToString(CultureInfo.InvariantCulture) + Key(inputs);
                    if (headMemo.TryGetValue(key, out var shared))
                        return Operand.Register(shared, registers[shared].Type);

                    var target = NewHeadRegister(table.Output!, "$" + table.Name);
                    head.Add(new HeadOp(HeadOpKind.GetOrAdd, table, inputs, target, null));
                    headMemo.Add(key, target);
                    return Operand.Register(target, table.Output!);
                }
                default:
                {
                    var primitive = shape.Primitive!;
                    var (parameters, result) = CheckPrimitive(primitive);
                    var inputs = FlattenArguments(shape.Arguments, parameters, primitive, body: false);

                    // A primitive over the tables runs once per call, as egglog gives each call of an action its own
                    // binding: two calls of one that writes write twice.
                    var pure = primitive.Access == PrimitiveAccess.Pure && primitive.DispatchesOnContext == false;
                    var key = "c" + PrimitiveId(primitive).ToString(CultureInfo.InvariantCulture) + Key(inputs);
                    if (pure && headMemo.TryGetValue(key, out var shared))
                        return Operand.Register(shared, registers[shared].Type);

                    var target = NewHeadRegister(result, "$" + primitive.Name);
                    head.Add(new HeadOp(HeadOpKind.Compute, null, inputs, target, primitive));
                    if (pure)
                        headMemo.Add(key, target);

                    return Operand.Register(target, result);
                }
            }
        }

        /// <summary>
        /// Checks that a rule local to a scope below the root, which never runs at the root, writes no function whose
        /// merge is not a lattice.
        /// </summary>
        void CheckWritable(TableHandle table)
        {
            if (owner is { IsRoot: false } && table is FunctionHandle { Merge: { } merge })
                throw Error($"'{table.Name}' has the merge '{merge.Name}', which is not a lattice, so only the root may write it, and a rule local to '{owner.Path}' never runs there");
        }

        /// <summary>
        /// Turns a constant into a value constant or a class constant. A class must name a class of this graph; outside a
        /// query, the scope that returned it must also be committed (for a batch) and one the rule may hold classes from
        /// (<see cref="ClassChecks.AllowedInRule"/>), disposed or not; a refused class of a disposed scope is reported as
        /// disposed.
        /// </summary>
        Operand ConstantOperand(TermShape shape)
        {
            var type = shape.ConstantType ?? ResolveType(shape.ClrType);
            CheckStore(type);

            // egglog has no literal for a container of classes or a function value; a rule builds one from terms with its
            // primitives.
            if (type is IFnColumnType)
                throw Error($"a constant {type.Name} is a function value, which egglog has no literal for; make it in the rule with Primitives.UnstableFn");

            if (type.HoldsClasses)
                throw Error($"a constant {type.Name} holds classes; build it in the rule with its primitives over terms, such as Primitives.VecOf, as egglog has no literal for one");

            if (type.Kind == ColumnKind.Sort)
            {
                var id = type.ClassOf(shape.Constant!);

                // A query's constants are checked at each call, against the scope it runs in.
                var refusal = query
                    ? ClassChecks.CheckConstant(graph, id)
                    : ClassChecks.CheckRuleConstant(owner, graph, id, "a global rule may hold only classes from the root; define the rule on that scope");
                if (refusal is not null)
                    throw Error(refusal);

                return IdConstant(id, id.Origin!, type);
            }

            try
            {
                return Operand.Constant(type, interns ? type.EncodeObject(shape.Constant!) : Placeholder(type, shape.Constant!));
            }
            catch (ArgumentException exception)
            {
                throw Error(exception.Message, exception);
            }
        }

        /// <summary>
        /// Gets whether two terms are one literal, of a type this graph knows: an equality of them holds whatever the
        /// match, and egglog drops it. A constant that egglog writes as a call is none.
        /// </summary>
        bool IsSameLiteral(TermShape left, TermShape right) =>
            left.Kind == TermShapeKind.Constant && right.Kind == TermShapeKind.Constant && left.ClrType == right.ClrType
                && ConstantTypeOf(left) is { InvolvesClasses: false } && Equals(left.Constant, right.Constant) && Parts(left) is null;

        /// <summary>
        /// Gets the cell a value constant has in a builder that interns nothing: its cell when it is interned already,
        /// else one of its own above every cell a pool hands out, the same for equal constants, so that the checks that
        /// compare constants' cells answer as they will for the interned ones.
        /// </summary>
        uint Placeholder(ColumnType type, object value)
        {
            // A rule's constant holds no classes (decisions row 9), so the root's container view finds it in any scope.
            if (type.TryEncodeExistingObject(value, default, out var cell))
                return cell;

            if (placeholders.TryGetValue((type, value), out cell) == false)
            {
                placeholders.Add((type, value), cell = uint.MaxValue - (uint)newConstants.Count);
                newConstants.Add((type, value));
            }

            return cell;
        }

        /// <summary>
        /// Gets the operand of a class constant, one index per distinct cell.
        /// </summary>
        Operand IdConstant(ClassId id, ScopeOrigin origin, ColumnType type)
        {
            if (idIndex.TryGetValue(id.Cell, out var index) == false)
            {
                index = idCells.Count;
                idCells.Add(id.Cell);
                idOrigins.Add(origin);
                idIndex.Add(id.Cell, index);
            }

            return Operand.IdConstant(index, type);
        }

        /// <summary>
        /// Gets the column types of a primitive's parameters and result, values or sorts; the primitive's access must be
        /// one the body's or the head's context allows, as egglog's typechecker accepts a primitive only in the contexts it
        /// is valid in: a semi-naive rule neither reads nor writes in its body and only writes in its head, a naive rule
        /// reads in its body and both in its head, and a query only reads.
        /// </summary>
        (ColumnType[] Parameters, ColumnType Result) CheckPrimitive(Primitive primitive, bool body = false)
        {
            var (context, site) = body ? (bodyContext, bodySite) : (headContext, headSite);
            if (Primitive.Allows(context, primitive.Access) == false)
                throw Error(Primitive.Refusal(primitive, site, context));

            var parameters = new ColumnType[primitive.ParameterTypes.Count];
            for (var i = 0; i < parameters.Length; i++)
                parameters[i] = ResolveType(primitive.ParameterTypes[i]);

            // A primitive may take and return classes, as egglog's take any sort: it sees them as their canonical ids.
            var result = ResolveType(primitive.ResultType);
            return (parameters, result);
        }

        /// <summary>
        /// Gets the column type of a CLR type; an unknown type is an error.
        /// </summary>
        ColumnType ResolveType(Type clrType)
        {
            try
            {
                return graph.Values.TypeOf(clrType);
            }
            catch (ArgumentException exception)
            {
                throw Error($"type {ValueStore.DisplayName(clrType)} is not registered; call {ValueStore.RegisterMethod(clrType)}", exception);
            }
        }

        /// <summary>
        /// Checks that a table belongs to the graph.
        /// </summary>
        void CheckTable(TableHandle table)
        {
            if (ReferenceEquals(table.Graph, graph) == false)
                throw Error($"table '{table.Name}' belongs to another graph");
        }

        /// <summary>
        /// Checks that a column type belongs to the graph.
        /// </summary>
        void CheckStore(ColumnType type)
        {
            if (type.Store is not null && ReferenceEquals(type.Store, graph.Values) == false)
                throw Error($"column type {type.Name} belongs to another graph");
        }

        /// <summary>
        /// Checks that a variable belongs to this rule's builder.
        /// </summary>
        void CheckOwner(TermShape shape)
        {
            if (ReferenceEquals(shape.Owner, draft.Owner) == false)
                throw Error($"variable '{shape.Name}' belongs to another rule");
        }

        /// <summary>
        /// Gets whether a shape is an application of a table of <paramref name="kind"/>.
        /// </summary>
        static bool IsApplication(TermShape shape, TableKind kind) => shape.Kind == TermShapeKind.Application && shape.Table!.Kind == kind;

        /// <summary>
        /// Gets whether an operand is bound: a constant, or a bound register.
        /// </summary>
        bool IsBound(Operand operand) => operand.IsRegister == false || bound[operand.Index];

        /// <summary>
        /// Maps a raw operand to its final form: its class's literal, known value or final register.
        /// </summary>
        Operand Resolve(Operand operand)
        {
            var survivor = Survivor(operand);
            if (survivor.IsRegister == false)
                return survivor;

            return known[survivor.Index] ?? Operand.Register(finalOf[survivor.Index], survivor.Type);
        }

        /// <summary>
        /// Adds a raw body register.
        /// </summary>
        int NewRegister(ColumnType type, string name, RegisterKind kind)
        {
            var index = rawTypes.Count;
            rawTypes.Add(type);
            rawNames.Add(name);
            rawKinds.Add(kind);
            known.Add(null);
            replacedBy.Add(null);
            return index;
        }

        /// <summary>
        /// Adds a head register, after the body registers.
        /// </summary>
        int NewHeadRegister(ColumnType type, string name)
        {
            var index = registers.Count;
            registers.Add(new ProgramRegister(type, name + index.ToString(CultureInfo.InvariantCulture), RegisterKind.Head));
            return index;
        }

        /// <summary>
        /// Gets a per-compilation id for a primitive instance, for memo keys.
        /// </summary>
        int PrimitiveId(Primitive primitive)
        {
            if (primitiveIds.TryGetValue(primitive, out var id) == false)
            {
                id = primitiveIds.Count;
                primitiveIds.Add(primitive, id);
            }

            return id;
        }

        /// <summary>
        /// Makes a memo key of operands.
        /// </summary>
        static string Key(ReadOnlySpan<Operand> operands)
        {
            var builder = new StringBuilder();
            foreach (var operand in operands)
                builder.Append('|').Append((int)operand.Kind).Append(':').Append(operand.Index).Append(':').Append(operand.Bits);

            return builder.ToString();
        }

        /// <summary>
        /// Compares two known values of one class of registers; the caller keeps the first. Equal ones need nothing. Of
        /// two containers that differ, an <see cref="ProgramStepKind.Equal"/> step never holds, so the program has no
        /// match, as egglog joins the two calls on one result. Class constants are compared where the rule runs: a
        /// global rule runs in every scope a run reaches and a local rule in its owner's descendants, and a child,
        /// which starts as a copy of its parent, may union two classes that differ where the rule's constants come
        /// from. When the two are already one class there (in the owner for a local rule; in the root for a global
        /// rule) and that can be read now, the union holds in every scope the rule runs in and nothing is added.
        /// Otherwise (different classes, a scope that cannot be read without racing another thread, or a query, whose
        /// classes may come from any scope and are checked against the scope it runs in) an <see
        /// cref="ProgramStepKind.Equal"/> step keeps only the matches where the two constants are one class in the
        /// running context, whose canonical forms the engine substitutes. So a definition's outcome never depends on
        /// another thread. Cost: one <c>Find</c> per class at definition, and one comparison per match when the step is
        /// added.
        /// </summary>
        void EquateConstants(Operand x, Operand y, List<ProgramStep> pending)
        {
            if (x.Kind == OperandKind.Constant)
            {
                if (x.Bits == y.Bits)
                    return;
            }
            else if (x.Index == y.Index || TryCompareClasses(idCells[x.Index], idCells[y.Index]) == true)
            {
                return;
            }

            pending.Add(new ProgramStep(ProgramStepKind.Equal, null, [x, y], default));
        }

        /// <summary>
        /// Compares two class cells where the rule's constants come from, if that can be read now without racing another
        /// thread: a local rule's owner, whose guard the definition holds; the root when it is frozen (lock-free) or when
        /// this thread can take its guard. A query never compares here. Only a <c>true</c> answer is used (to drop the
        /// second constant); any other answer leaves the comparison to run time, so a definition's outcome never depends on
        /// whether another thread is using the root.
        /// </summary>
        /// <returns>Whether the cells are one class; <c>null</c> when the comparison is left to run time.</returns>
        bool? TryCompareClasses(uint a, uint b)
        {
            if (query)
                return null;

            var scope = owner ?? graph.Root;
            if (owner is null && scope.IsFrozen == false)
            {
                if (scope.Guard.TryEnter() == false)
                    return null;

                try
                {
                    return Compare(scope, a, b);
                }
                finally
                {
                    scope.Guard.Exit();
                }
            }

            return Compare(scope, a, b);
        }

        /// <summary>
        /// Compares two class cells by their canonical forms in <paramref name="scope"/>, which the caller may read.
        /// </summary>
        /// <returns>Whether they are one class; <c>null</c> when the scope cannot answer now (not clean, faulted, or inside
        /// an engine call of its domain).</returns>
        static bool? Compare(Scope scope, uint a, uint b)
        {
            try
            {
                return scope.Engine.Find(a) == scope.Engine.Find(b);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        /// <summary>
        /// Renders a raw operand: a constant, or a register's name.
        /// </summary>
        string Literal(Operand operand) => operand.Kind switch
        {
            OperandKind.Constant => operand.Type.FormatCell(operand.Bits, default),
            OperandKind.IdConstant => "#" + idCells[operand.Index].ToString(CultureInfo.InvariantCulture),
            _ => known[operand.Index] is { } value ? Literal(value) : rawNames[operand.Index],
        };

        /// <summary>
        /// Makes a definition error naming the rule.
        /// </summary>
        RuleDefinitionException Error(string message, Exception? inner = null) => new(ruleName, message, inner);

    }

}
