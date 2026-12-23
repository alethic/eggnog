using System;
using System.Collections.Generic;
using System.Threading;

namespace Eggnog
{

    /// <summary>
    /// The function values' targets of a graph (<see cref="FnTarget"/>), by id, which their containers hold: each table or
    /// primitive once per number of partially applied arguments, resolved against a function sort as egglog's
    /// <c>resolve_function_container_target_with_context</c> (src/lib.rs:2275-2393) resolves a name. Thread-safe.
    /// </summary>
    /// <remarks>
    /// The targets lie outside every push level of the root (<see cref="EGraph.Push"/>), as egglog's resolved functions
    /// are base values (src/lib.rs:1363), interned in tables that an e-graph and its push's copy share: a target
    /// resolved inside a level keeps its id after the level's pop, and no id is given out twice. An id decides no
    /// order: function values order by the cells the graph minted for them
    /// (<see cref="FnColumnType{TFn}.CompareValues"/>), which the pop gives back. A pop can drop a column type a target
    /// was resolved over, a type registered inside the level, so a target is taken again only while its types are the
    /// ones the store holds (<see cref="Resolve"/>), and a target that is a table defined inside a popped level is
    /// refused. A target is keyed by its table's handle or its primitive, by reference, where egglog's resolved
    /// functions are equal when their table actions and the names of their partially applied arguments' sorts are, and
    /// a table action holds the table's id, layout and default and nothing else of the table (src/sort/fn.rs:486-511,
    /// 515-529, egglog-bridge/src/lib.rs:1251-1257): there a constructor or function defined after a pop under the
    /// table id of one defined inside the level, with its layout and default and partially applied arguments of sorts
    /// with the same names, resolves to the value interned for that one and is named for it (src/sort/fn.rs:442-467),
    /// and here it is a target of its own (defect 31 of the engine map's list).
    /// </remarks>
    internal sealed class FnTargets
    {

        readonly EGraph graph;
        readonly object sync = new();
        readonly Dictionary<object, List<FnTarget>> byTarget = new(ReferenceEqualityComparer.Instance);
        FnTarget[] byId = [];

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="graph">The graph.</param>
        public FnTargets(EGraph graph)
        {
            this.graph = graph;
        }

        /// <summary>
        /// Gets the target of an id.
        /// </summary>
        /// <param name="id">The id.</param>
        /// <returns>The target.</returns>
        public FnTarget this[int id] => Volatile.Read(ref byId)[id];

        /// <summary>
        /// Gets or resolves the target of a function value of a function sort: its partially applied arguments are the
        /// target's first parameters, and the sort's inputs and output must be its other parameters and its result, by
        /// type, as egglog's resolution requires. A target resolved before is taken when its column types are, by
        /// reference, the target's signature as the store holds it now and the sort's inputs and output; one resolved
        /// over a type a pop has dropped since is resolved again in its place, under a new id.
        /// </summary>
        /// <param name="target">A constructor or a function of the graph, or a primitive.</param>
        /// <param name="inputs">The function sort's inputs.</param>
        /// <param name="output">The function sort's output.</param>
        /// <returns>The target.</returns>
        /// <exception cref="ArgumentException">The target is not a table of the graph or a primitive, is a table
        /// defined inside a push level that has been popped, or is a primitive whose parameter or result type is not
        /// registered, or its signature does not end with the sort's inputs and output.</exception>
        public FnTarget Resolve(object target, ColumnType[] inputs, ColumnType output)
        {
            ArgumentNullException.ThrowIfNull(target);
            var (kind, parameters, result) = Signature(target);
            var partial = parameters.Length - inputs.Length;
            if (partial < 0 || ReferenceEquals(result, output) == false || Matches(parameters, partial, inputs) == false)
                throw new ArgumentException(
                    $"function container lookup for '{Name(target)}' expected ({Names(parameters, 0, Math.Max(partial, 0))}{(partial > 0 && inputs.Length > 0 ? ", " : "")}{Names(inputs, 0, inputs.Length)}) -> {output.Name}, found ({Names(parameters, 0, parameters.Length)}) -> {result.Name}.",
                    nameof(target));

            lock (sync)
            {
                if (byTarget.TryGetValue(target, out var resolved) == false)
                    byTarget.Add(target, resolved = new List<FnTarget>());

                for (var i = 0; i < resolved.Count; i++)
                {
                    var existing = resolved[i];
                    if (existing.Partial.Length != partial)
                        continue;

                    // A target resolved inside a push level that has been popped may hold a column type registered
                    // there, one the store does not hold: it is resolved again here, under a new id, since no id is
                    // given out twice.
                    if (IsOver(existing, parameters, output))
                        return existing;

                    return resolved[i] = Add(kind, target, parameters, partial, inputs, output);
                }

                var made = Add(kind, target, parameters, partial, inputs, output);
                resolved.Add(made);
                return made;
            }
        }

        /// <summary>
        /// Makes a target under the next id. Called under the lock.
        /// </summary>
        FnTarget Add(FnTargetKind kind, object target, ColumnType[] parameters, int partial, ColumnType[] inputs, ColumnType output)
        {
            var made = new FnTarget(byId.Length, kind, target, parameters[..partial], inputs, output);
            Volatile.Write(ref byId, [.. byId, made]);
            return made;
        }

        /// <summary>
        /// Gets whether a target was resolved over the column types of a signature, by reference: its partially applied
        /// arguments' and its inputs' are the signature's parameters, and its output is the sort's.
        /// </summary>
        static bool IsOver(FnTarget target, ColumnType[] parameters, ColumnType output)
        {
            if (ReferenceEquals(target.Output, output) == false || target.Parameters.Length != parameters.Length)
                return false;

            for (var i = 0; i < parameters.Length; i++)
                if (ReferenceEquals(target.Parameters[i], parameters[i]) == false)
                    return false;

            return true;
        }

        /// <summary>
        /// Gets a target's kind, parameters and result.
        /// </summary>
        (FnTargetKind Kind, ColumnType[] Parameters, ColumnType Result) Signature(object target)
        {
            switch (target)
            {
                case TableHandle table:
                {
                    if (ReferenceEquals(table.Graph, graph) == false)
                        throw new ArgumentException($"Table '{table.Name}' belongs to another graph.", nameof(target));

                    if (PoppedHandles.IsPopped(table))
                        throw new ArgumentException(PoppedHandles.Message(table), nameof(target));

                    if (table.IsRelation)
                        throw FnValue.RelationIsNoTarget(table);

                    return (table.Kind == TableKind.Constructor ? FnTargetKind.Constructor : FnTargetKind.Function, table.KeyArray, table.Output!);
                }
                case Primitive primitive:
                {
                    var parameters = new ColumnType[primitive.ParameterTypes.Count];
                    for (var i = 0; i < parameters.Length; i++)
                        parameters[i] = graph.Values.TypeOf(primitive.ParameterTypes[i]);

                    return (FnTargetKind.Primitive, parameters, graph.Values.TypeOf(primitive.ResultType));
                }
                default:
                    throw new ArgumentException($"A function value applies a constructor, a function or a primitive, not a {target.GetType().Name}.", nameof(target));
            }
        }

        /// <summary>
        /// Gets whether a target's parameters end with the inputs.
        /// </summary>
        static bool Matches(ColumnType[] parameters, int partial, ColumnType[] inputs)
        {
            for (var i = 0; i < inputs.Length; i++)
                if (ReferenceEquals(parameters[partial + i], inputs[i]) == false)
                    return false;

            return true;
        }

        /// <summary>
        /// Gets a target's name.
        /// </summary>
        static string Name(object target) => target is TableHandle table ? table.Name : ((Primitive)target).Name;

        /// <summary>
        /// Lists column types' names.
        /// </summary>
        static string Names(ColumnType[] types, int start, int count) =>
            string.Join(", ", Array.ConvertAll(types[start..(start + count)], type => type.Name));

    }

}
