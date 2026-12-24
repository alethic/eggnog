namespace Eggnog
{

    /// <summary>
    /// Where a class value came from: a scope, or one host write batch of a scope. Every <see cref="ClassId"/> the
    /// library returns carries the origin of the scope (or batch) that served the call, and every entry point that takes
    /// a class value checks it (<see cref="ClassChecks.Require"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A scope's origin lives as long as the scope and is marked <see cref="Disposed"/> when the scope is disposed. Its
    /// values stay usable in the scope's calls already in progress and in its live descendants, which keep it from being
    /// released (<see cref="ClassChecks.Require"/>); the flag only chooses the message of a refusal. A batch's origin is
    /// valid within its batch, and afterwards only once <see cref="Committed"/>. The flags only ever go from false to
    /// true.
    /// </para>
    /// <para>
    /// An origin's parent is the origin it was taken under: a child scope's is its parent scope's origin, a batch's is
    /// its scope's origin when the batch was made, and a push origin's is the root's origin that the push replaced. A
    /// push origin is the root's while the level its push opened is the innermost open one, and records the graph's id
    /// counter at the push (<see cref="IdCounterAtPush"/>); the level's pop gives the root the replaced origin back.
    /// The graph's first origin (<see cref="EGraph.RootOrigin"/>) has no parent, and the root's chain is one push
    /// origin per open level, then the first.
    /// </para>
    /// </remarks>
    internal sealed class ScopeOrigin
    {

        volatile bool committed;
        volatile bool disposed;

        /// <summary>
        /// Initializes the origin of a scope or of a batch.
        /// </summary>
        /// <param name="graph">The graph the origin belongs to.</param>
        /// <param name="parent">The origin it is taken under: a child scope's, its parent scope's origin; a batch's,
        /// its scope's origin; <c>null</c> for the graph's first origin.</param>
        /// <param name="path">The path of the scope, for messages.</param>
        /// <param name="isBatch">Whether this is a host batch's origin rather than a scope's.</param>
        public ScopeOrigin(EGraph graph, ScopeOrigin? parent, string path, bool isBatch)
        {
            Graph = graph;
            Parent = parent;
            Path = path;
            IsBatch = isBatch;
            Depth = parent is null ? 0 : parent.Depth + 1;
        }

        /// <summary>
        /// Initializes a push origin: the root's origin while the level a push opens is its innermost open one.
        /// </summary>
        /// <param name="graph">The graph the origin belongs to.</param>
        /// <param name="parent">The root's origin that the push replaces.</param>
        /// <param name="path">The root's path, for messages.</param>
        /// <param name="idCounterAtPush">The graph's id counter at the push: every cell below it was given out
        /// before.</param>
        public ScopeOrigin(EGraph graph, ScopeOrigin parent, string path, long idCounterAtPush)
            : this(graph, parent, path, false)
        {
            IdCounterAtPush = idCounterAtPush;
        }

        /// <summary>
        /// Gets the graph the origin belongs to.
        /// </summary>
        public EGraph Graph { get; }

        /// <summary>
        /// Gets the origin this one was taken under: for a child scope, its parent scope's origin; for a batch, its
        /// scope's origin; for a push origin, the root's origin that the push replaced; <c>null</c> for the graph's
        /// first origin.
        /// </summary>
        public ScopeOrigin? Parent { get; }

        /// <summary>
        /// Gets the path of the scope (for a batch, of its scope), for messages.
        /// </summary>
        public string Path { get; }

        /// <summary>
        /// Gets whether this is a host batch's origin.
        /// </summary>
        public bool IsBatch { get; }

        /// <summary>
        /// Gets the number of origins above this one on its chain: 0 for the graph's first origin, its parent's plus
        /// one for every other.
        /// </summary>
        public int Depth { get; }

        /// <summary>
        /// Gets, for a push origin, the graph's id counter at its push: every cell below it was given out before the
        /// push, and the level's pop gives out the others again. -1 for every other origin.
        /// </summary>
        public long IdCounterAtPush { get; } = -1;

        /// <summary>
        /// Gets whether this is a push origin.
        /// </summary>
        public bool IsPush => IdCounterAtPush >= 0;

        /// <summary>
        /// Gets or sets, for a batch, whether it committed: its values are valid from then on.
        /// </summary>
        public bool Committed
        {
            get => committed;
            set => committed = value;
        }

        /// <summary>
        /// Gets or sets, for a scope, whether it was disposed. The flag does not change where the scope's values pass (the
        /// scope and its descendants, <see cref="ClassChecks.Check"/>); it only makes a refused value of the scope report
        /// that the scope is disposed.
        /// </summary>
        public bool Disposed
        {
            get => disposed;
            set => disposed = value;
        }

        /// <inheritdoc />
        public override string ToString() => IsBatch ? Path + " (batch)" : Path;

    }

}
