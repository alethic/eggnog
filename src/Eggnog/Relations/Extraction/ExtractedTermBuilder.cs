using System;

namespace Eggnog.Relations
{

    /// <summary>
    /// Builds extracted terms as <see cref="ExtractedTerm"/> objects, each carrying its sort, value and cost.
    /// </summary>
    internal readonly struct ExtractedTermBuilder : IExtractionBuilder<ExtractedTerm>
    {

        readonly Extractor extractor;

        /// <summary>
        /// What the terms are extracted from, one for every node the builder makes.
        /// </summary>
        readonly ExtractedTermSource source;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="extractor">The extractor whose choices are built.</param>
        public ExtractedTermBuilder(Extractor extractor)
        {
            this.extractor = extractor;
            source = new ExtractedTermSource(extractor.Containers);
        }

        /// <inheritdoc />
        public ExtractedTerm Node(int sort, uint value, int node, ulong cost, ReadOnlySpan<ExtractedTerm> children)
        {
            return new ExtractedTerm(
                source,
                ExtractedTermKind.Node,
                extractor.SortAt(sort),
                new Value(value),
                extractor.FunctionOf(node),
                extractor.TermNameOf(node),
                cost,
                children.ToArray());
        }

        /// <inheritdoc />
        /// <remarks>The term keeps its literal's type and text, which its render reads instead of the
        /// registry.</remarks>
        public ExtractedTerm Base(int sort, uint value)
        {
            var s = extractor.SortAt(sort);
            var literal = s.Literal(extractor.EGraph.BaseValues, new Value(value));
            var cost = extractor.BaseCost(sort, value);
            var leaf = Array.Empty<ExtractedTerm>();
            return new ExtractedTerm(source, ExtractedTermKind.Base, s, new Value(value), default, literal.Text, cost, leaf, literalType: literal.Type);
        }

        /// <inheritdoc />
        /// <remarks>A function value's term keeps its target's name, which its render reads instead of the
        /// containers.</remarks>
        public ExtractedTerm Container(int sort, uint value, int container, ReadOnlySpan<ExtractedTerm> elements)
        {
            var s = extractor.SortAt(sort);
            extractor.TryGetContainerCost(container, out var cost);
            var children = elements.ToArray();
            var target = s is FunctionSort function ? function.TargetName(extractor.Containers, new Value(value)) : null;
            return new ExtractedTerm(source, ExtractedTermKind.Container, s, new Value(value), default, s.Name, cost, children, target: target);
        }

    }

}
