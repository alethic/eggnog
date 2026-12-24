namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// A frame of a bridge differential program: the root saved before an iteration and restored after that iteration
    /// or a later one, as egglog's <c>(push)</c> and <c>(pop)</c> save and restore the e-graph around commands
    /// (egglog/src/lib.rs:704-728). Each evaluation saves and restores its own e-graph: the bridges through the engine
    /// (<see cref="BridgeDiffBridge.Push"/>), the oracle by copying its own (<see cref="BridgeDiffOracle.Push"/>).
    /// </summary>
    /// <remarks>
    /// A frame is valid in a program when <c>1 &lt;= PushBefore &lt;= PopAfter &lt;=</c> its iterations and no seed
    /// runs inside it (<see cref="BridgeDiffProgram.HasValidFrames"/>). The push runs after the seeds of iteration
    /// <see cref="PushBefore"/>, so no seed may have a phase in <c>PushBefore + 1 .. PopAfter</c>: seeds name the
    /// classes of earlier seeds, and each evaluation runs every seed once, in order, so a seed run inside a frame would
    /// leave the seeds after the pop naming a class the pop took back.
    /// </remarks>
    /// <param name="PushBefore">The iteration before which the root is saved, counting from 1.</param>
    /// <param name="PopAfter">The iteration after which it is restored.</param>
    sealed record BridgeDiffFrame(int PushBefore, int PopAfter)
    {

        /// <summary>
        /// Gets whether <paramref name="other"/> lies inside this frame: pushed before no earlier iteration and popped
        /// after no later one.
        /// </summary>
        /// <param name="other">Another frame.</param>
        /// <returns><c>true</c> if this frame contains <paramref name="other"/>.</returns>
        public bool Contains(BridgeDiffFrame other) => PushBefore <= other.PushBefore && other.PopAfter <= PopAfter;

        /// <summary>
        /// Gets whether <paramref name="other"/> and this frame share no iteration.
        /// </summary>
        /// <param name="other">Another frame.</param>
        /// <returns><c>true</c> if one frame pops before the other pushes.</returns>
        public bool IsDisjointFrom(BridgeDiffFrame other) => PopAfter < other.PushBefore || other.PopAfter < PushBefore;

    }

}
