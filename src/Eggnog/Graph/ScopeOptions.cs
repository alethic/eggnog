namespace Eggnog
{

    /// <summary>
    /// How a child scope runs: passed to <see cref="Scope.CreateChild"/>.
    /// </summary>
    public sealed class ScopeOptions
    {

        /// <summary>
        /// Gets the default options: <see cref="DegreeOfParallelism"/> unset, so the child runs serially.
        /// </summary>
        public static ScopeOptions Default { get; } = new();

        /// <summary>
        /// Gets the scope's degree of parallelism (how many threads the engine may use for it); <c>null</c>, the
        /// default, for serial, since the children of a frozen scope may run concurrently, one host thread each; 0 for
        /// every processor of the machine (<see cref="System.Environment.ProcessorCount"/>), as egglog's <c>-j 0</c>
        /// when <c>RAYON_NUM_THREADS</c> is unset. Must not be negative
        /// (<see cref="System.ArgumentOutOfRangeException"/> from <see cref="Scope.CreateChild"/>). More than 1: the
        /// scope's facts are equal modulo renaming of classes, but fresh ids, and so extraction ties, may differ
        /// between runs.
        /// </summary>
        public int? DegreeOfParallelism { get; init; }

    }

}
