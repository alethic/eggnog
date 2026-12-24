using System.Runtime.CompilerServices;

namespace Eggnog.Relations
{

    /// <summary>
    /// Identifies a function declared in an <see cref="EGraph"/>: egglog-bridge's <c>FunctionId</c>
    /// (egglog-bridge/src/lib.rs:105). Function ids are dense, in declaration order; the ids of the functions declared
    /// inside a level are given out again after its restore (<see cref="EGraph.RestoreRoot"/>), as egglog's pop gives
    /// them out again.
    /// </summary>
    /// <param name="Rep">The raw index.</param>
    internal readonly record struct FunctionId(int Rep) : INumericId<FunctionId>
    {

        /// <inheritdoc />
        public int Index
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Rep;
        }

        /// <inheritdoc />
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static FunctionId FromIndex(int index) => new(index);

        /// <inheritdoc />
        public override string ToString() => "fn" + Rep;

    }

}
