using System.Collections.Generic;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// What <see cref="BridgeDiffOracle.Push"/> saves of the oracle's e-graph, which <see cref="BridgeDiffOracle.Pop"/>
    /// puts back: the oracle's own copy of egglog's push, independent of the engine's save
    /// (<see cref="EGraph.SaveRoot"/>), which the bridges use. The seeds are not saved: none runs inside a frame
    /// (<see cref="BridgeDiffFrame"/>).
    /// </summary>
    /// <param name="Parent">A copy of the union-find: the parent of every id minted.</param>
    /// <param name="Tables">A copy of each function's rows by canonical key. A row is a value, and the oracle never
    /// changes the cells of a key it stored (<see cref="BridgeDiffKey"/>), so a copy of each dictionary is a copy of
    /// the rows; the pop takes these copies as the oracle's own.</param>
    /// <param name="UnionsSinceClose">The unions since the last close of the e-graph: none between iterations.</param>
    sealed record BridgeDiffOracleSnapshot(uint[] Parent, Dictionary<BridgeDiffKey, (uint Output, bool Subsumed)>[] Tables, int UnionsSinceClose);

}
