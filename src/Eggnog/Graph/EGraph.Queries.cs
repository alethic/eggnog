using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;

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
        /// Called under the query's lock with its disposal (<see cref="CompiledQuery.Dispose"/>), or with the pop that
        /// marks it popped (<see cref="CompiledQuery.MarkPopped"/>), so whoever reads the query under that lock sees
        /// its name forgotten whenever it sees it disposed. By key and value, so it does nothing where another query
        /// holds the name. A query no call uses is forgotten only once it is freed (asserted in DEBUG): its disposal
        /// queues the variants' entry first, so a push that does not find the query by its name meets the entry
        /// (<see cref="CaptureLiveQueries"/>).
        /// </summary>
        /// <param name="query">The disposed query.</param>
        internal void ForgetQuery(Query query)
        {
            Debug.Assert(query.Compiled.Users > 0 || query.Compiled.IsFreed, $"Query {query.Compiled} is forgotten unused before its variants' entry is queued.");
            queriesByName.TryRemove(new KeyValuePair<string, Query>(query.Name, query));
        }

        /// <summary>
        /// Writes a query's name back for a pop that makes it live again, with the indexer, which overwrites the entry
        /// of a query that took the name inside the level. Called under the query's lock with the restore of its flags
        /// (<see cref="CompiledQuery.RestoreLive"/>), as <see cref="ForgetQuery"/> is with its disposal.
        /// </summary>
        /// <param name="query">The query made live again.</param>
        internal void RestoreQueryName(Query query) => queriesByName[query.Name] = query;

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
        /// scheduler, so freeing them while other threads run engine calls is safe. A pop of the root leaves the queue
        /// as it is: the owners its frame holds are live again, so their entries free nothing, and the variants of an
        /// owner defined inside the level are inert (<see cref="RuleVariants"/>).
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

        /// <summary>
        /// Captures the live queries for a push's frame, before its drain: each query of the catalog that is neither
        /// disposed nor defined inside a popped level, read under its lock (<see cref="CompiledQuery.CaptureIfLive"/>).
        /// A disposal takes only the query's lock, so one that lands after the read leaves the query in the frame, and
        /// the drain keeps its entry queued (<see cref="DrainForPush"/>); the copy the push saves then holds its forms,
        /// and the pop brings back both. A query whose disposal took it out of the catalog has had its entry queued, so
        /// the drain frees its forms before the save unless they are gone already: the disposal of a query that no call
        /// uses queues the entry before it forgets the name (<see cref="CompiledQuery.Dispose"/>), and otherwise the
        /// last call that uses it queues the entry (<see cref="CompiledQuery.Release"/>) under the root's guard, before
        /// the push takes the guard. A query defined inside a popped level is out of the catalog too, and its pop
        /// queued no entry for it (<see cref="CompiledQuery.MarkPopped"/>): the pop's restore dropped its forms. Called
        /// under the definition lock, which every query's definition takes.
        /// </summary>
        /// <param name="frame">The frame being built.</param>
        internal void CaptureLiveQueries(RootFrame frame)
        {
            foreach (var query in queriesByName.Values)
                query.Compiled.CaptureIfLive(frame);
        }

        /// <summary>
        /// Collects the queries of the catalog that a push's frame lacks, for its pop: each was defined inside the
        /// level, and the pop marks it popped once the level is (<see cref="CompiledQuery.MarkPopped"/>). Collected
        /// before the pop writes the names of the frame's queries back (<see cref="RestoreQueries"/>), which overwrites
        /// the entry of a query defined inside the level under the name of a push-time one disposed there. Called under
        /// the definition lock.
        /// </summary>
        /// <param name="frame">The frame being popped.</param>
        /// <returns>The queries.</returns>
        internal List<CompiledQuery> CollectPoppedQueries(RootFrame frame)
        {
            var captured = new HashSet<CompiledQuery>(frame.Queries, ReferenceEqualityComparer.Instance);
            var popped = new List<CompiledQuery>();
            foreach (var query in queriesByName.Values)
                if (captured.Contains(query.Compiled) == false)
                    popped.Add(query.Compiled);

            return popped;
        }

        /// <summary>
        /// Puts back the queries a push's frame captured (<see cref="CaptureLiveQueries"/>), for its pop: each is live
        /// again, under its name (<see cref="CompiledQuery.RestoreLive"/>). Called under the definition lock.
        /// </summary>
        /// <param name="frame">The frame being popped.</param>
        internal void RestoreQueries(RootFrame frame)
        {
            foreach (var query in frame.Queries)
                query.RestoreLive();
        }

    }

}
