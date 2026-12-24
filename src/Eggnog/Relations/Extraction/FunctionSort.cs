using System;
using System.Collections.Generic;
using System.Threading;

namespace Eggnog.Relations
{

    /// <summary>
    /// A function sort over <see cref="FunctionContainer"/>: egglog's <c>FunctionSort</c> as extraction sees it
    /// (src/sort/fn.rs:72-241), whose elements are a value's partially applied arguments and whose term is
    /// <c>(unstable-fn "name" args)</c>. Its inner sorts are those of the partially applied arguments of the values
    /// made so far, as egglog's <c>partial_arcsorts</c> collects them, and after a pop of the library's root those its
    /// push found (<see cref="RestoreInnerSorts"/>). Thread-safe.
    /// </summary>
    internal sealed class FunctionSort : ContainerSort
    {

        readonly Func<int, (string Name, Sort[] Partial)> target;
        readonly BaseValueTypeId stringType;

        /// <summary>
        /// Serializes the writes of <see cref="inner"/>, which is published copy-on-write and read without it.
        /// </summary>
        readonly object sync = new();

        Sort[] inner = [];

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="name">The sort's name.</param>
        /// <param name="target">Gets the name and the partially applied arguments' sorts of a target's id.</param>
        /// <param name="stringType">The base value type of strings, whose literal names the function.</param>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
        public FunctionSort(string name, Func<int, (string Name, Sort[] Partial)> target, BaseValueTypeId stringType)
            : base(name)
        {
            this.target = target;
            this.stringType = stringType;
        }

        /// <inheritdoc />
        public override IReadOnlyList<Sort> InnerSorts => Volatile.Read(ref inner);

        /// <summary>
        /// Adds the sorts of a target's partially applied arguments to the inner sorts, as egglog's <c>unstable-fn</c>
        /// extends <c>partial_arcsorts</c>.
        /// </summary>
        /// <param name="sorts">The sorts.</param>
        public void AddInnerSorts(ReadOnlySpan<Sort> sorts)
        {
            lock (sync)
            {
                var current = inner;
                List<Sort>? grown = null;
                foreach (var sort in sorts)
                {
                    if (Array.IndexOf(current, sort) >= 0 || (grown is not null && grown.Contains(sort)))
                        continue;

                    (grown ??= new List<Sort>(current)).Add(sort);
                }

                if (grown is not null)
                    Volatile.Write(ref inner, grown.ToArray());
            }
        }

        /// <summary>
        /// Gets the inner sorts for a push's frame of the library's root: published copy-on-write, so the frame keeps
        /// the array by reference.
        /// </summary>
        /// <returns>The inner sorts.</returns>
        public Sort[] CaptureInnerSorts() => Volatile.Read(ref inner);

        /// <summary>
        /// Puts back the inner sorts a push's frame captured (<see cref="CaptureInnerSorts"/>), for the pop of the
        /// library's root that closes its level, or a failed push's rollback, once the engine's restore
        /// (<see cref="EGraph.RestoreRoot"/>) has dropped the values made inside the level: the sorts added since the
        /// push go, whether their types were registered inside the level or before its push, and the others keep their
        /// order. egglog's copies of the e-graph share <c>partial_arcsorts</c> (src/sort/fn.rs:79), so its pop keeps
        /// the sorts a popped level added, which a copy taken at the push would not hold, and its extractor walks the
        /// inner sorts by name, in their order (src/extract.rs:246-286): the popped level goes on deciding which of the
        /// terms of equal cost an extraction picks, and the sort of a type registered inside it hides one of its name
        /// declared after the pop. Put back, the inner sorts are those the push found, so over the same rows an
        /// extraction after the pop picks as one with no push (defect 30 of the engine map's list).
        /// </summary>
        /// <param name="sorts">The inner sorts the frame captured.</param>
        public void RestoreInnerSorts(Sort[] sorts)
        {
            lock (sync)
                Volatile.Write(ref inner, sorts);
        }

        /// <inheritdoc />
        public override void AppendInnerValues(ContainerView containers, Value value, List<SortedValue> destination)
        {
            if (containers.TryGetContainer<FunctionContainer>(value.Rep, out var fn) == false)
                throw new InvalidOperationException($"No function value of sort {Name} has id {value}.");

            var sorts = target(fn.Target).Partial;
            var arguments = fn.Arguments;
            for (var i = 0; i < arguments.Length; i++)
                destination.Add(new SortedValue(sorts[i], new Value(arguments[i])));
        }

        /// <inheritdoc />
        /// <remarks>egglog's <c>reconstruct_termdag_container</c> (fn.rs:226-240): the name's literal, then the
        /// arguments.</remarks>
        public override TermId Reconstruct(ContainerView containers, Value value, TermDag dag, ReadOnlySpan<TermId> elements)
        {
            return Reconstruct(TargetName(containers, value), dag, elements);
        }

        /// <summary>
        /// Gets the name of the target of the function value <paramref name="value"/>, which its term names.
        /// </summary>
        /// <param name="containers">The containers of the context extracted from (<see cref="ContainerView"/>).</param>
        /// <param name="value">The function value's id.</param>
        /// <returns>The target's name.</returns>
        /// <exception cref="InvalidOperationException">No function value of this sort has the id.</exception>
        internal string TargetName(ContainerView containers, Value value)
        {
            if (containers.TryGetContainer<FunctionContainer>(value.Rep, out var fn) == false)
                throw new InvalidOperationException($"No function value of sort {Name} has id {value}.");

            return target(fn.Target).Name;
        }

        /// <summary>
        /// Adds a function value of the target named <paramref name="name"/> to <paramref name="dag"/>, given the terms
        /// of its partially applied arguments: <c>(unstable-fn "name" args)</c>, the term
        /// <see cref="Reconstruct(ContainerView, Value, TermDag, ReadOnlySpan{TermId})"/> adds. An extracted term
        /// (<see cref="ExtractedTerm"/>) adds it with the name it kept at extraction, so that it renders without
        /// reading the containers again.
        /// </summary>
        /// <param name="name">The target's name (<see cref="TargetName"/>).</param>
        /// <param name="dag">The term DAG.</param>
        /// <param name="elements">The terms of the partially applied arguments.</param>
        /// <returns>The function value's term.</returns>
        internal TermId Reconstruct(string name, TermDag dag, ReadOnlySpan<TermId> elements)
        {
            var children = new TermId[elements.Length + 1];
            children[0] = dag.Lit(new TermLiteral(stringType, default, LiteralText.String(name)));
            elements.CopyTo(children.AsSpan(1));
            return dag.App("unstable-fn", children);
        }

    }

}
