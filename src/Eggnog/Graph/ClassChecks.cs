using System;

namespace Eggnog
{

    /// <summary>
    /// The checks every class value passes before its cell reaches the engine.
    /// </summary>
    internal static class ClassChecks
    {

        /// <summary>
        /// Gets the cell of <paramref name="value"/>, checking that it may be used in <paramref name="scope"/>: it
        /// names a class, it belongs to the scope's graph, a batch origin is the open batch or committed, and its scope
        /// is <paramref name="scope"/> or an ancestor of it, or, for a class made inside push levels that have been
        /// popped, its cell was given out before the push of the outermost of them (<see cref="Check"/>). A disposed
        /// scope's classes pass in the scope and its live descendants: a call that starts on the disposed scope is
        /// refused at entry, and a live descendant or a call in progress keeps the scope from being released, so its
        /// cells stay valid wherever they pass.
        /// </summary>
        /// <param name="scope">The scope the value is used in.</param>
        /// <param name="value">The value.</param>
        /// <param name="parameter">The parameter name for exceptions.</param>
        /// <param name="openBatch">The origin of the host batch the call belongs to, whose values are valid before it
        /// commits; <c>null</c> outside a batch.</param>
        /// <returns>The value's cell.</returns>
        /// <exception cref="ArgumentException">The value fails a check.</exception>
        public static uint Require(Scope scope, ClassId value, string parameter, ScopeOrigin? openBatch = null)
        {
            var error = Check(scope.Origin, value, openBatch);
            if (error is not null)
                throw new ArgumentException(error, parameter);

            return value.Cell;
        }

        /// <summary>
        /// Gets the message of the first check <paramref name="value"/> fails when used under <paramref name="target"/>,
        /// or <c>null</c> when it passes (see <see cref="Require"/>): it names a class of the target's graph, and it
        /// passes <see cref="CheckOrigin"/> under <paramref name="target"/>.
        /// </summary>
        /// <param name="target">The origin of the scope the value is used in.</param>
        /// <param name="value">The value.</param>
        /// <param name="openBatch">The open batch's origin, or <c>null</c>.</param>
        /// <returns>The message, or <c>null</c>.</returns>
        public static string? Check(ScopeOrigin target, ClassId value, ScopeOrigin? openBatch)
        {
            var origin = value.Origin;
            if (origin is null)
                return "default(ClassId) names no class";

            if (ReferenceEquals(origin.Graph, target.Graph) == false)
                return $"class {value} belongs to another graph";

            return CheckOrigin(target, value, openBatch, null);
        }

        /// <summary>
        /// Gets the message of the first check a class constant held in <paramref name="graph"/> fails before any scope is
        /// asked of it, or <c>null</c> when it passes: it names a class, and the class belongs to the graph.
        /// </summary>
        /// <param name="graph">The graph the constant is held in.</param>
        /// <param name="value">The constant.</param>
        /// <returns>The message, or <c>null</c>.</returns>
        public static string? CheckConstant(EGraph graph, ClassId value)
        {
            if (value.Origin is not { } origin)
                return "a class constant is default(ClassId), which names no class";

            if (ReferenceEquals(origin.Graph, graph) == false)
                return $"class {value} belongs to another graph";

            return null;
        }

        /// <summary>
        /// Gets the message of the first check a class constant held by a rule owned by <paramref name="owner"/> fails,
        /// or <c>null</c> when it passes: <see cref="CheckConstant"/>, then <see cref="CheckOrigin"/> with no batch
        /// open, so that a batch origin must have committed. A local rule holds the classes its owner may use, under
        /// the owner's origin, which the definition has entered. A rule of the root, such as a global rule or a merge,
        /// has no owner and holds the classes the root may use when it is defined, under the root's origin, which the
        /// definition lock the caller holds keeps from changing.
        /// </summary>
        /// <param name="owner">The rule's owner scope; <c>null</c> for a rule of the root.</param>
        /// <param name="graph">The graph the constant is held in.</param>
        /// <param name="value">The constant.</param>
        /// <param name="rootOnly">What the message of a constant from a scope that is not the root says after the scope
        /// when <paramref name="owner"/> is <c>null</c>: that the rule may hold only classes from the root.</param>
        /// <returns>The message, or <c>null</c>.</returns>
        public static string? CheckRuleConstant(Scope? owner, EGraph graph, ClassId value, string rootOnly)
        {
            if (CheckConstant(graph, value) is { } error)
                return error;

            return owner is null
                ? CheckOrigin(graph.Root.Origin, value, null, rootOnly)
                : CheckOrigin(owner.Origin, value, null, null);
        }

        /// <summary>
        /// Gets the message of the first check a class value of <paramref name="target"/>'s graph fails under
        /// <paramref name="target"/>, or <c>null</c> when it passes. A batch origin must be
        /// <paramref name="openBatch"/> or committed, and stands for its scope's origin. The value then passes when
        /// that origin is on the target's chain (<see cref="ScopeOrigin.Parent"/>): the target or one of its ancestors.
        /// Otherwise, walking up from the origin, the last origin off the target's chain decides: when it is a push
        /// origin, whose level has been popped, the value passes if its cell is below the origin's id counter
        /// (<see cref="ScopeOrigin.IdCounterAtPush"/>), and is refused otherwise; with nested popped levels that origin
        /// is the outermost popped level's. A pop gives the graph back the id counter of its push, so a cell below it
        /// was given out before the push and names that cell's class in the graph the pop restored, while a cell at or
        /// above it is given out again. Any other origin off the chain is refused, as disposed when its scope is
        /// disposed, which only chooses the message.
        /// </summary>
        /// <param name="target">The origin of the scope the value is used in.</param>
        /// <param name="value">The value, which names a class of the target's graph.</param>
        /// <param name="openBatch">The open batch's origin, or <c>null</c>.</param>
        /// <param name="rootOnly">For a rule of the root, what the message of a refused class from another scope says
        /// after the scope; <c>null</c> for the message that names the target.</param>
        /// <returns>The message, or <c>null</c>.</returns>
        static string? CheckOrigin(ScopeOrigin target, ClassId value, ScopeOrigin? openBatch, string? rootOnly)
        {
            var origin = value.Origin!;
            if (origin.IsBatch)
            {
                if (ReferenceEquals(origin, openBatch) == false && origin.Committed == false)
                    return $"class {value} was made by a Write batch that did not commit";

                origin = origin.Parent!;
            }

            // Both chains end at the graph's first origin. The deeper side climbs to the other's depth, then both climb
            // together until they meet; the origin's side climbs only when the origin is off the target's chain, and
            // the last origin it leaves is the one below the meeting point.
            var on = target;
            while (on.Depth > origin.Depth)
                on = on.Parent!;

            ScopeOrigin? last = null;
            var walk = origin;
            while (walk.Depth > on.Depth)
            {
                last = walk;
                walk = walk.Parent!;
            }

            while (ReferenceEquals(walk, on) == false)
            {
                last = walk;
                walk = walk.Parent!;
                on = on.Parent!;
            }

            if (last is null)
                return null;

            if (last.IsPush)
                return value.Cell < last.IdCounterAtPush ? null : $"class {value} was made inside a push level that has been popped, which gives its id out again";

            if (origin.Disposed)
                return $"class {value} came from scope '{origin.Path}', which is disposed";

            if (rootOnly is not null)
                return $"class {value} came from scope '{origin.Path}'; {rootOnly}";

            return $"class {value} came from scope '{origin.Path}', which is not '{target.Path}' or an ancestor of it";
        }

    }

}
