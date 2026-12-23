using System.Collections.Generic;
using System.Linq;

namespace Eggnog.Tests.Values
{

    /// <summary>
    /// The fixture of <see cref="UnstableFnOrderTests"/>: a graph that holds function values of
    /// <c>(UnstableFn (i64) i64)</c> in the relation <see cref="Held"/>, which <see cref="Query"/> matches, and sets of
    /// them in <see cref="Sets"/>, with a function <see cref="Table"/> of that signature named <c>p</c>, the name the
    /// tests' primitives take, and the types of sets, multisets and maps of them.
    /// </summary>
    internal sealed class UnstableFnOrderTheory
    {

        public UnstableFnOrderTheory()
        {
            Type = Graph.Values.RegisterFn<long, long>();
            SetType = Graph.Values.RegisterSet<UnstableFn<long, long>>();
            MultiSetType = Graph.Values.RegisterMultiSet<UnstableFn<long, long>>();
            KeyMapType = Graph.Values.RegisterMap<UnstableFn<long, long>, long>();
            ValueMapType = Graph.Values.RegisterMap<long, UnstableFn<long, long>>();
            Table = Graph.DefineFunction<long, long>("p");
            Held = Graph.DefineRelation<UnstableFn<long, long>>("held");
            Sets = Graph.DefineRelation<Set<UnstableFn<long, long>>>("sets");
            Var<UnstableFn<long, long>> f = null!;
            Query = Graph.DefineQuery("held", q =>
            {
                f = q.Var<UnstableFn<long, long>>("f");
                q.When(Held.Of(f));
            });
            F = f;
        }

        public EGraph Graph { get; } = new();

        public Scope Root => Graph.Root;

        public ColumnType<UnstableFn<long, long>> Type { get; }

        public ColumnType<Set<UnstableFn<long, long>>> SetType { get; }

        public ColumnType<MultiSet<UnstableFn<long, long>>> MultiSetType { get; }

        /// <summary>
        /// Gets the type of maps whose keys are the function values.
        /// </summary>
        public ColumnType<Map<UnstableFn<long, long>, long>> KeyMapType { get; }

        /// <summary>
        /// Gets the type of maps whose values are the function values.
        /// </summary>
        public ColumnType<Map<long, UnstableFn<long, long>>> ValueMapType { get; }

        public Function<long, long> Table { get; }

        public Relation<UnstableFn<long, long>> Held { get; }

        public Relation<Set<UnstableFn<long, long>>> Sets { get; }

        public Query Query { get; }

        /// <summary>
        /// Gets the variable of <see cref="Query"/>: the function value a match binds.
        /// </summary>
        public Var<UnstableFn<long, long>> F { get; }

        /// <summary>
        /// Writes each value into <see cref="Held"/> at the root, one write each and in their order, so that the graph
        /// mints their cells in that order.
        /// </summary>
        /// <param name="values">The values.</param>
        public void Hold(params UnstableFn<long, long>[] values)
        {
            foreach (var value in values)
                Root.Assume(Held.Of(value));
        }

        /// <summary>
        /// Writes the set of each value alone into <see cref="Sets"/> at the root, one write each and in their order.
        /// </summary>
        /// <param name="values">The values.</param>
        public void HoldSets(params UnstableFn<long, long>[] values)
        {
            foreach (var value in values)
                Root.Assume(Sets.Of(Set.Of([value])));
        }

        /// <summary>
        /// Gets the function values the root lists in <see cref="Held"/>, in its order.
        /// </summary>
        public UnstableFn<long, long>[] Listed() => [.. Root.Rows(Held).Select(row => (UnstableFn<long, long>)row.Keys[0])];

        /// <summary>
        /// Gets the sets the root lists in <see cref="Sets"/>, in its order.
        /// </summary>
        public Set<UnstableFn<long, long>>[] ListedSets() => [.. Root.Rows(Sets).Select(row => (Set<UnstableFn<long, long>>)row.Keys[0])];

        /// <summary>
        /// Gets the function values the root's matches of <see cref="Query"/> bind, in the order it meets them.
        /// </summary>
        public UnstableFn<long, long>[] Matched()
        {
            var matched = new List<UnstableFn<long, long>>();
            Root.ForEachMatch(Query, match =>
            {
                matched.Add(match.Get(F));
                return true;
            });

            return [.. matched];
        }

        /// <summary>
        /// Reads at the root <c>set-get</c> of a set of the values at an index, a set no write interned.
        /// </summary>
        /// <param name="index">The index.</param>
        /// <param name="values">The set's elements.</param>
        /// <returns>The element at the index.</returns>
        public UnstableFn<long, long> SetGet(long index, params UnstableFn<long, long>[] values) =>
            Root.Get(Primitives.SetGet<UnstableFn<long, long>>().Of(Set.Of<UnstableFn<long, long>>(values), index));

    }

}
