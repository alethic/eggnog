using System;
using System.Text;

namespace Eggnog.Relations
{

    /// <summary>
    /// An atom with no variables (every entry a constant or a wildcard) that the executor must check once, before the
    /// join: some visible row of the atom's header subset satisfies <see cref="SlowConstraints"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No stage ever scans such an atom, so egglog only checks that its header subset is non-empty
    /// (core-relations/src/free_join/plan.rs:1502-1505). That subset may hold tombstones, and the atom's slow
    /// constraints (an equality on an uncacheable column, a range on an unsorted one) are never applied, so in egglog a
    /// deleted or non-matching fact still fires the rule. The template lists these atoms explicitly so the executor
    /// checks for a visible row that satisfies every constraint.
    /// </para>
    /// <para>
    /// egglog's tree decomposition drops atoms without variables from every bag
    /// (core-relations/src/free_join/plan.rs:498-506, 591-596), so a decomposed egglog plan loses even their headers.
    /// Here they keep their headers and checks in both plan kinds.
    /// </para>
    /// </remarks>
    internal sealed class ExistenceCheck
    {

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="atom">The atom.</param>
        /// <param name="slowConstraints">Its slow constraints; owned by the new instance.</param>
        public ExistenceCheck(AtomId atom, Constraint[] slowConstraints)
        {
            ArgumentNullException.ThrowIfNull(slowConstraints);
            Atom = atom;
            SlowConstraints = slowConstraints;
        }

        /// <summary>
        /// Gets the atom.
        /// </summary>
        public AtomId Atom { get; }

        /// <summary>
        /// Gets the slow constraints a row must also satisfy. Callers must not modify the array.
        /// </summary>
        public Constraint[] SlowConstraints { get; }

        /// <summary>
        /// Formats as <c>exists a0{c1 &gt; 2}</c>.
        /// </summary>
        /// <returns>The text.</returns>
        public override string ToString()
        {
            var b = new StringBuilder();
            AppendTo(b, null);
            return b.ToString();
        }

        /// <summary>
        /// Appends the text of <see cref="ToString"/>, with the names of <paramref name="symbols"/> in place of ids
        /// (<see cref="PlanText"/>).
        /// </summary>
        /// <param name="b">The builder.</param>
        /// <param name="symbols">The rule's names, or <c>null</c> to write ids.</param>
        public void AppendTo(StringBuilder b, SymbolMap? symbols)
        {
            b.Append("exists ");
            PlanText.AppendAtom(b, Atom, symbols);
            PlanText.AppendConstraints(b, SlowConstraints);
        }

    }

}
