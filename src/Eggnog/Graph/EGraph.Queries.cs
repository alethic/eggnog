using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Eggnog
{

    public sealed partial class EGraph
    {

        readonly ConcurrentDictionary<string, Query> queriesByName = new(StringComparer.Ordinal);
        readonly ConcurrentQueue<DeferredFree> deferredFrees = new();

        /// <summary>
        /// Defines a compiled conjunctive query for host reads (<see cref="Scope.Any(Query)"/>,
        /// <see cref="Scope.Count(Query)"/>, <see cref="Scope.ForEachMatch(Query, QueryCallback)"/>), compiled
        /// immediately like a rule body. Any thread, any time. Define a reusable query once; dispose one made for a
        /// single request. Its atoms skip subsumed rows (<see cref="RelationOptions.Subsumable"/>,
        /// <see cref="ConstructorOptions.Subsumable"/>), as a rule body's do.
        /// </summary>
        /// <remarks>
        /// Its value constants are interned when it is defined, into the graph's pools, and stay interned after it is
        /// disposed (<see cref="ValueStore.InternedCount"/>). Matching interns only the new results of the computations in
        /// its body, as a rule's body does.
        /// </remarks>
        /// <param name="name">The query's name, unique among the graph's live queries.</param>
        /// <param name="define">Declares the variables (the columns of a match) and the body.</param>
        /// <returns>The query.</returns>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty, or a live query has it.</exception>
        /// <exception cref="RuleDefinitionException">The query is not valid (the checks of a rule body); nothing is
        /// registered.</exception>
        /// <exception cref="InvalidOperationException">Called from a primitive, lattice, filter or cost function.</exception>
        public Query DefineQuery(string name, Action<QueryBuilder> define)
        {
            EngineCallMarker.ThrowIfActive();
            NameRules.ValidateName(name, nameof(name));
            ArgumentNullException.ThrowIfNull(define);
            var builder = new QueryBuilder(this, name);
            try
            {
                define(builder);
            }
            finally
            {
                builder.Close();
            }

            lock (DefinitionLock)
            {
                if (queriesByName.ContainsKey(name))
                    throw new ArgumentException($"A query named '{name}' is already defined.", nameof(name));

                var compiled = RuleCompiler.CompileQuery(this, builder.Draft);
                queriesByName[name] = compiled.Query;
                return compiled.Query;
            }
        }

        /// <summary>
        /// Gets the live queries (a snapshot), for the plans of a freeze and for tests.
        /// </summary>
        internal IReadOnlyCollection<Query> Queries => new List<Query>(queriesByName.Values);

        /// <summary>
        /// Forgets a disposed query's name, so that it may be defined again. Lock-free, so a disposal never waits.
        /// Called under the query's lock with its disposal (<see cref="CompiledQuery.Dispose"/>), so whoever reads the
        /// query under that lock sees its name forgotten whenever it sees it disposed.
        /// </summary>
        /// <param name="query">The disposed query.</param>
        internal void ForgetQuery(Query query) => queriesByName.TryRemove(new KeyValuePair<string, Query>(query.Name, query));

        /// <summary>
        /// Queues a deferred free: the variants of a query left disposed and unused, queued under the query's lock by
        /// the disposal or the last call that left it so, which then frees them inline when it can
        /// (<see cref="CompiledQuery"/>) and drops the entry (<see cref="DropDoneFrees"/>), and those of a removed
        /// scheduler's scheduled forms. What is not freed inline the graph's next drain frees
        /// (<see cref="FreeDeferred"/>). Each entry is decided by its owner's state, not by its place in the queue
        /// (<see cref="DeferredFree"/>).
        /// </summary>
        /// <param name="entry">The entry.</param>
        internal void DeferFree(DeferredFree entry) => deferredFrees.Enqueue(entry);

        /// <summary>
        /// Drops the queued entries that are done, for an inline free once it has acted on its own entry, so that a
        /// query freed inline leaves no entry behind to hold it until the next drain. It takes as many entries as were
        /// queued when it starts and queues every one that is not done again, for a drain to decide. Called under the
        /// definition lock, which the push drain holds, so the push drain meets every entry queued.
        /// </summary>
        internal void DropDoneFrees()
        {
            for (var count = deferredFrees.Count; count > 0 && deferredFrees.TryDequeue(out var entry); count--)
                if (entry.IsDone == false)
                    deferredFrees.Enqueue(entry);
        }

        /// <summary>
        /// Gets the queued deferred frees (a snapshot), for tests.
        /// </summary>
        internal IReadOnlyCollection<DeferredFree> DeferredFrees => deferredFrees.ToArray();

        /// <summary>
        /// The drain: frees the deferred frees whose owners are freed now, before every iteration and every query
        /// (<see cref="ContextEngineScope.PrepareRules"/>, <see cref="ContextEngineScope.PrepareVariant"/>), from a
        /// host call. It takes as many entries as were queued when it starts. A done entry is dropped; a pending one,
        /// which the call that queued it has not published yet, is queued again; a published one is marked done and its
        /// variants freed when its owner is freed now, and is dropped either way
        /// (<see cref="DeferredFree.FreeIfPublished"/>). No call uses the variants of a disposed query or a removed
        /// scheduler, so freeing them while other threads run engine calls is safe.
        /// </summary>
        internal void FreeDeferred()
        {
            for (var count = deferredFrees.Count; count > 0 && deferredFrees.TryDequeue(out var entry); count--)
            {
                if (entry.IsPending)
                    deferredFrees.Enqueue(entry);
                else
                    entry.FreeIfPublished(this);
            }
        }

        /// <summary>
        /// The push drain, for a push of the writable root: run under its guard, the definition lock and the value
        /// store's lock, once the push has captured the live owners and before it saves the root. It takes as many
        /// entries as were queued when it starts. A done entry is dropped. One whose owner is among
        /// <paramref name="liveOwners"/> is queued again, pending or published: the owner's forms are in the copy the
        /// push saves, and a later drain decides the entry by the owner's state then. Any other is marked done and its
        /// variants freed at once, pending or published (<see cref="DeferredFree.FreeForPush"/>): its owner was
        /// disposed or removed before the capture, and the copy the push saves holds no form of an owner that is gone.
        /// </summary>
        /// <param name="liveOwners">The owners the push captured live, compared by reference: the
        /// <see cref="CompiledQuery"/> of every query that is not disposed, and every scheduler in the graph's
        /// list.</param>
        internal void DrainForPush(IReadOnlySet<object> liveOwners)
        {
            for (var count = deferredFrees.Count; count > 0 && deferredFrees.TryDequeue(out var entry); count--)
            {
                if (entry.IsDone)
                    continue;

                if (liveOwners.Contains(entry.Owner))
                    deferredFrees.Enqueue(entry);
                else
                    entry.FreeForPush(this);
            }
        }

    }

}
