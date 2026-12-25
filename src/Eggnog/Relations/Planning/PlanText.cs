using System.Text;

namespace Eggnog.Relations
{

    /// <summary>
    /// Shared text formatting for plan types. The format is compact and stable, because golden tests compare stage
    /// lists as text.
    /// </summary>
    /// <remarks>
    /// The same text comes in two forms. With a rule's names it is what a run records of the rule's plan
    /// (<see cref="PlanTemplate.ToReport"/>): each atom is the name of its table and each variable its own, as in
    /// egglog's report of a plan, so two atoms over one table read alike. Without (<c>null</c>) it is what
    /// <c>ToString</c> gives, for the debugger and the golden tests: both are ids, <c>a0</c> and <c>v0</c>, and the
    /// text carries the same information as egglog's <c>Debug</c> output.
    /// </remarks>
    internal static class PlanText
    {

        /// <summary>
        /// Appends an atom: the name of its table, or egglog's stand-in when the table has none, <c>@RAtomId(0)</c>.
        /// egglog's <c>get_atom</c> (core-relations/src/free_join/plan.rs:306-312).
        /// </summary>
        /// <param name="b">The builder.</param>
        /// <param name="atom">The atom.</param>
        /// <param name="symbols">The rule's names, or <c>null</c> to write the id.</param>
        public static void AppendAtom(StringBuilder b, AtomId atom, SymbolMap? symbols)
        {
            if (symbols is null)
                b.Append(atom);
            else if (symbols.TryGetAtomName(atom, out var name))
                b.Append(name);
            else
                b.Append("@RAtomId(").Append(atom.Index).Append(')');
        }

        /// <summary>
        /// Appends a variable: its name, or egglog's stand-in when it has none, <c>@xVar(0)</c>. egglog's
        /// <c>get_var</c> (core-relations/src/free_join/plan.rs:299-305).
        /// </summary>
        /// <param name="b">The builder.</param>
        /// <param name="variable">The variable.</param>
        /// <param name="symbols">The rule's names, or <c>null</c> to write the id.</param>
        public static void AppendVariable(StringBuilder b, Variable variable, SymbolMap? symbols)
        {
            if (symbols is null)
                b.Append(variable);
            else if (symbols.TryGetVariableName(variable, out var name))
                b.Append(name);
            else
                b.Append("@xVar(").Append(variable.Index).Append(')');
        }

        /// <summary>
        /// Appends variables separated by commas.
        /// </summary>
        /// <param name="b">The builder.</param>
        /// <param name="variables">The variables.</param>
        /// <param name="symbols">The rule's names, or <c>null</c> to write ids.</param>
        public static void AppendVariables(StringBuilder b, Variable[] variables, SymbolMap? symbols)
        {
            for (var i = 0; i < variables.Length; i++)
            {
                if (i > 0)
                    b.Append(',');
                AppendVariable(b, variables[i], symbols);
            }
        }

        /// <summary>
        /// Appends <c>{c1 == c0, c1 &gt; 2}</c>, or nothing when there are no constraints.
        /// </summary>
        /// <param name="b">The builder.</param>
        /// <param name="constraints">The constraints.</param>
        public static void AppendConstraints(StringBuilder b, Constraint[] constraints)
        {
            if (constraints.Length == 0)
                return;

            b.Append('{');
            for (var i = 0; i < constraints.Length; i++)
            {
                if (i > 0)
                    b.Append(", ");
                b.Append(constraints[i]);
            }

            b.Append('}');
        }

        /// <summary>
        /// Appends <c>bind[c0-&gt;v1, c1-&gt;v2]</c>, preceded by a space, or nothing when there are no bindings.
        /// </summary>
        /// <param name="b">The builder.</param>
        /// <param name="bind">The bindings.</param>
        /// <param name="symbols">The rule's names, or <c>null</c> to write ids.</param>
        public static void AppendBind(StringBuilder b, StageBinding[] bind, SymbolMap? symbols)
        {
            if (bind.Length == 0)
                return;

            b.Append(" bind[");
            for (var i = 0; i < bind.Length; i++)
            {
                if (i > 0)
                    b.Append(", ");
                bind[i].AppendTo(b, symbols);
            }

            b.Append(']');
        }

        /// <summary>
        /// Appends <c>probe[a0[c1] key[0], ...]</c>, preceded by a space, or nothing when there are no probes.
        /// </summary>
        /// <param name="b">The builder.</param>
        /// <param name="probes">The probes.</param>
        /// <param name="symbols">The rule's names, or <c>null</c> to write ids.</param>
        public static void AppendProbes(StringBuilder b, Probe[] probes, SymbolMap? symbols)
        {
            if (probes.Length == 0)
                return;

            b.Append(" probe[");
            for (var i = 0; i < probes.Length; i++)
            {
                if (i > 0)
                    b.Append(", ");
                probes[i].AppendTo(b, symbols);
            }

            b.Append(']');
        }

    }

}
