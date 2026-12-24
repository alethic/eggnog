namespace Eggnog.Relations
{

    /// <summary>
    /// What the terms of one extraction were extracted from, shared by every <see cref="ExtractedTerm"/> node it builds
    /// (<see cref="ExtractedTermBuilder"/>): the containers of the context extracted from
    /// (<see cref="ContainerView"/>), which a container sort's <see cref="ContainerSort.Reconstruct"/> takes. One per
    /// extraction, so that a node holds one reference rather than the view's two.
    /// </summary>
    /// <remarks>
    /// Immutable and thread-safe.
    /// </remarks>
    internal sealed class ExtractedTermSource
    {

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="containers">The containers of the context the terms are extracted from.</param>
        public ExtractedTermSource(ContainerView containers)
        {
            Containers = containers;
        }

        /// <summary>
        /// Gets the containers of the context the terms were extracted from, which a container sort's
        /// <see cref="ContainerSort.Reconstruct"/> takes.
        /// </summary>
        public ContainerView Containers { get; }

    }

}
