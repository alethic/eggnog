using System;
using System.Collections.Generic;
using System.Globalization;

namespace Eggnog
{

    /// <summary>
    /// The body's atoms, as egglog's lowering leaves a rule's (src/core.rs:1134-1161): every equality replaced by one
    /// of its sides and every repeated call stated once; and what depends on how that went, the order in which the
    /// body's literals are interned and the columns of a scheduler's match.
    /// </summary>
    internal sealed partial class ProgramBuilder
    {

        /// <summary>
        /// The operands that replaced a register, each as it was then, in the order of the replacements.
        /// </summary>
        readonly List<Operand> replacements = new();

        /// <summary>
        /// The body's registers the head reads, as egglog's head reads its variables, in the order it evaluates them.
        /// </summary>
        readonly List<Operand> reads = new();

        /// <summary>
        /// The body's atoms: each fact's calls, a call after those among its arguments, then the fact itself.
        /// </summary>
        List<BodyAtom> body = new();

        /// <summary>
        /// Gets the unit value: the output of an atom that only holds.
        /// </summary>
        Operand UnitValue => Operand.Constant(graph.Unit, graph.Unit.Unit);

        /// <summary>
        /// Adds a call to the body, with an output of its own, as egglog's <c>to_query</c> does (src/core.rs:803-849).
        /// </summary>
        /// <param name="kind">What the atom states.</param>
        /// <param name="head">What it calls.</param>
        /// <param name="inputs">Its inputs.</param>
        /// <param name="type">Its output's type.</param>
        /// <param name="name">The name its output's label takes.</param>
        /// <param name="value">Its output's value where the definition knows it: a constant, or the unit value.</param>
        /// <returns>The output.</returns>
        Operand AddCall(BodyAtomKind kind, object? head, Operand[] inputs, ColumnType type, string name, Operand? value = null)
        {
            var register = NewRegister(type, "$" + name + (fresh++).ToString(CultureInfo.InvariantCulture), RegisterKind.Fresh);
            known[register] = value;
            var output = Operand.Register(register, type);
            body.Add(new BodyAtom(kind, head, inputs, output));
            return output;
        }

        /// <summary>
        /// Adds egglog's <c>guard</c> of a condition to the body (src/sort/bool.rs:33): one call, whether the body
        /// states it as a filter or as a call of <see cref="BooleanPrimitives.Guard"/>.
        /// </summary>
        /// <param name="condition">The condition.</param>
        /// <returns>The call's output, which is the unit value.</returns>
        Operand AddGuard(Operand condition) =>
            AddCall(BodyAtomKind.Filter, Primitives.IsTrue, [condition], graph.Unit, "guard", UnitValue);

        /// <summary>
        /// Leaves the body as egglog lowers it: <c>canonicalize</c>, then <c>remove_dup_vars</c>, which canonicalizes
        /// what it equates and starts again until it equates nothing (src/core.rs:1156-1158).
        /// </summary>
        void NormalizeBody()
        {
            Canonicalize();
            while (RemoveDuplicates())
                Canonicalize();
        }

        /// <summary>
        /// egglog's <c>canonicalize</c> (src/core.rs:933-1004). Of the first equality whose sides differ, one of them a
        /// register, the first such side is replaced by the other in every atom, until there is none. Then an equality
        /// of equal sides goes, and one of two literals that differ becomes egglog's <c>value-eq</c> of them. egglog
        /// starts again at the first atom after each replacement; as the sides of an equality it is done with stay
        /// equal, or two literals, one pass replaces the same registers in the same order.
        /// </summary>
        void Canonicalize()
        {
            foreach (var atom in body)
            {
                if (atom.Kind != BodyAtomKind.Equality)
                    continue;

                var (left, right) = (Survivor(atom.Inputs[0]), Survivor(atom.Inputs[1]));
                if (left == right)
                    continue;

                if (left.IsRegister)
                    Replace(left, right);
                else if (right.IsRegister)
                    Replace(right, left);
            }

            var atoms = new List<BodyAtom>(body.Count);
            foreach (var atom in body)
            {
                var inputs = Array.ConvertAll(atom.Inputs, Survivor);
                if (atom.Kind != BodyAtomKind.Equality)
                    atoms.Add(atom with { Inputs = inputs, Output = Survivor(atom.Output) });
                else if (inputs[0] != inputs[1])
                    atoms.Add(new BodyAtom(BodyAtomKind.Equal, null, inputs, UnitValue));
            }

            body = atoms;
        }

        /// <summary>
        /// One round of egglog's <c>remove_dup_vars</c> (src/core.rs:1006-1081): of the atoms that are one call of
        /// equal inputs the first stays, and an equality of its output and each other's that differs goes in front of
        /// the atoms. egglog takes the calls in the order of a hash map, and the body's is one of them.
        /// </summary>
        /// <returns>Whether there is an equality, for <see cref="Canonicalize"/> to replace.</returns>
        bool RemoveDuplicates()
        {
            var calls = new HashSet<BodyAtom>(body.Count);
            var equalities = new List<BodyAtom>();
            var kept = new List<BodyAtom>(body.Count);
            foreach (var atom in body)
            {
                if (calls.TryGetValue(atom, out var first) == false)
                {
                    calls.Add(atom);
                    kept.Add(atom);
                }
                else if (first.Output != atom.Output)
                {
                    equalities.Add(new BodyAtom(BodyAtomKind.Equality, null, [first.Output, atom.Output], UnitValue));
                }
            }

            body = [.. equalities, .. kept];
            return equalities.Count > 0;
        }

        /// <summary>
        /// Replaces a register by another operand, in every atom: egglog's <c>subst</c>, which also binds the variable
        /// to the operand in front of the head (src/core.rs:511-521), where <see cref="Survivor"/> answers instead.
        /// </summary>
        void Replace(Operand register, Operand by)
        {
            replacedBy[register.Index] = by;
            replacements.Add(by);
        }

        /// <summary>
        /// Gets what stands for an operand: the register or the literal that its replacements end in, itself if none.
        /// </summary>
        Operand Survivor(Operand operand)
        {
            while (operand.IsRegister && replacedBy[operand.Index] is { } by)
                operand = by;

            return operand;
        }

        /// <summary>
        /// Interns the literals of the body that this builder, which interns nothing, gave a placeholder: those of the
        /// atoms, in order, each atom's inputs before its output, as egglog compiles a rule's query; then those that
        /// replaced a register, the last one first, as egglog's <c>subst</c> puts each binding in front of the head
        /// (src/core.rs:511-521).
        /// </summary>
        void InternBodyLiterals()
        {
            foreach (var atom in body)
            {
                foreach (var input in atom.Inputs)
                    InternPlaceholder(input);

                InternPlaceholder(atom.Output);
            }

            for (var i = replacements.Count - 1; i >= 0; i--)
                InternPlaceholder(replacements[i]);
        }

        /// <summary>
        /// Gets the call that gives the head a class the caller holds, adding it unless the body states it: egglog
        /// binds each global a head uses with a fact at the body's end (src/ast/remove_globals.rs:130-186).
        /// </summary>
        /// <param name="constant">The class constant.</param>
        /// <returns>The call's output.</returns>
        Operand HeldClass(Operand constant)
        {
            foreach (var atom in body)
                if (atom.Kind == BodyAtomKind.Constant && atom.Inputs is [var held] && held == constant)
                    return atom.Output;

            return AddCall(BodyAtomKind.Constant, constant.Type, [constant], constant.Type, constant.Type.Name, constant);
        }

        /// <summary>
        /// Gets the columns of the rule's match: egglog's are the variables its head is left to read
        /// (<c>get_free_vars</c>, src/core.rs:527-572), a column for each register the head reads and each that a
        /// replacement ends in, once, and none for a literal. A register that no atom binds has no value, so no column;
        /// egglog refuses its rule.
        /// </summary>
        /// <remarks>
        /// A relation's row has no id here, where egglog's fact is a call with one as its output. Where a replacement
        /// ends in one, as of a fact stated twice, the fact's arguments have columns instead: they tell the same rows
        /// apart. A fact of constants alone has one column of the unit value, as has a call inside a constant, whose
        /// value the library does not make.
        /// </remarks>
        MatchColumns Columns()
        {
            var columns = new List<Operand>();
            foreach (var read in reads)
                AddColumn(columns, read);

            foreach (var by in replacements)
            {
                var survivor = Survivor(by);
                var row = body.Find(atom => atom.Output == survivor && atom is { Kind: BodyAtomKind.Row, Head: RelationHandle });
                var arguments = Array.FindAll(row?.Inputs ?? [], input => Resolve(input).IsRegister);
                if (arguments.Length == 0)
                    AddColumn(columns, survivor);

                foreach (var argument in arguments)
                    AddColumn(columns, argument);
            }

            // Each declared variable that has a value is found by its name: a column's, or a literal's. The first
            // register of a class names the column, so a declared variable does where there is one.
            var names = new string?[columns.Count];
            var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
            var literals = new Dictionary<string, Operand>(StringComparer.Ordinal);
            for (var register = 0; register < rawNames.Count; register++)
            {
                var name = rawNames[register];
                var survivor = Survivor(Operand.Register(register, rawTypes[register]));
                var column = columns.IndexOf(survivor);
                if (column >= 0)
                    names[column] ??= name;

                if (register >= draft.Variables.Count)
                    continue;

                if (column >= 0)
                    indexes.Add(name, column);
                else if (survivor.IsRegister == false)
                    literals.Add(name, survivor);
            }

            // A label finds its column only where no variable of the rule has the name.
            for (var column = 0; column < names.Length; column++)
                if (variableNames.Contains(names[column]!) == false)
                    indexes.TryAdd(names[column]!, column);

            return new MatchColumns(columns.ConvertAll(Resolve).ToArray(), names!, indexes, literals);
        }

        /// <summary>
        /// Adds a column for what stands for an operand, unless it is a literal, has a column or has no value.
        /// </summary>
        void AddColumn(List<Operand> columns, Operand operand)
        {
            var survivor = Survivor(operand);
            if (survivor.IsRegister && IsBound(Resolve(survivor)) && columns.Contains(survivor) == false)
                columns.Add(survivor);
        }

    }

}
