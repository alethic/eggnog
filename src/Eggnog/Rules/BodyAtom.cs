using System;

namespace Eggnog
{

    /// <summary>
    /// An atom of a body while the body is compiled, as egglog's core rule holds it (src/core.rs, <c>GenericAtom</c>):
    /// a call, its inputs and its output. Two atoms are equal when they are one call of equal inputs, whatever their
    /// outputs: the key by which egglog's <c>remove_dup_vars</c> finds repeated calls (src/core.rs:1048-1057).
    /// </summary>
    /// <param name="Kind">What the atom states.</param>
    /// <param name="Head">What it calls: a row's <see cref="TableHandle"/>, the <see cref="Primitive"/> of a call or a
    /// filter, or a constant's <see cref="ColumnType"/>; <c>null</c> for the others, which take any type.</param>
    /// <param name="Inputs">The operands it takes: a row's key, a call's arguments, two sides, the held class itself,
    /// or a constant's parts, which for a map with entries are the map without its last, that entry's key and its
    /// value.</param>
    /// <param name="Output">The operand it gives; the unit value for an equality, whose sides are its inputs.</param>
    internal sealed record BodyAtom(BodyAtomKind Kind, object? Head, Operand[] Inputs, Operand Output)
    {

        /// <inheritdoc />
        public bool Equals(BodyAtom? other) =>
            other is not null && Kind == other.Kind && ReferenceEquals(Head, other.Head) && Inputs.AsSpan().SequenceEqual(other.Inputs);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Kind);
            hash.Add(Head);
            foreach (var input in Inputs)
                hash.Add(input);

            return hash.ToHashCode();
        }

    }

}
