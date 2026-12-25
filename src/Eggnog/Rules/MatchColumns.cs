using System;
using System.Collections.Generic;

namespace Eggnog
{

    /// <summary>
    /// The columns of a rule's match under a scheduler (<see cref="ScheduledRule"/>), and what the names of the rule's
    /// variables find in it (<see cref="RuleMatch.Get(string)"/>). Immutable.
    /// </summary>
    internal sealed class MatchColumns
    {

        readonly Dictionary<string, int> indexes;
        readonly Dictionary<string, Operand> literals;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="operands">The columns' operands.</param>
        /// <param name="names">The columns' names.</param>
        /// <param name="indexes">The column each name finds.</param>
        /// <param name="literals">The literal of each variable that the body binds to one.</param>
        public MatchColumns(Operand[] operands, string[] names, Dictionary<string, int> indexes, Dictionary<string, Operand> literals)
        {
            Operands = operands;
            Names = Array.AsReadOnly(names);
            this.indexes = indexes;
            this.literals = literals;
        }

        /// <summary>
        /// Gets the columns of a program that no scheduler steps: none.
        /// </summary>
        public static MatchColumns None { get; } = new([], [], new(), new());

        /// <summary>
        /// Gets each column's operand in the rule's program: a body register, or a constant, the same in every match.
        /// </summary>
        public Operand[] Operands { get; }

        /// <summary>
        /// Gets each column's name: the first of the rule's variables it is the value of, or else the label of a
        /// register that the compiler made, which another column or a variable may share.
        /// </summary>
        public IReadOnlyList<string> Names { get; }

        /// <summary>
        /// Gets the value a name finds in a match.
        /// </summary>
        /// <param name="name">A variable's name, or a column's.</param>
        /// <param name="match">The match's cells, one per column.</param>
        /// <param name="scope">The scope that steps, which decodes a class.</param>
        /// <returns>The value, or <c>null</c> when the name finds none.</returns>
        public object? Find(string name, ReadOnlySpan<uint> match, Scope scope)
        {
            if (indexes.TryGetValue(name, out var index))
                return Operands[index].Type.DecodeObject(match[index], scope);

            return literals.TryGetValue(name, out var literal) ? literal.Type.DecodeObject(literal.Bits, scope) : null;
        }

    }

}
