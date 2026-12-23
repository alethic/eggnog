using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Rules
{

    /// <summary>
    /// Host conjunctive queries: <c>Any</c>, <c>Count</c> and <c>ForEachMatch</c>. Queries write nothing, so they move
    /// neither the version nor an extractor, and a failure in one leaves the scope usable; matches come in content
    /// order, with classes canonical in the queried scope; <c>Dispose</c> frees the engine rule once no call uses it,
    /// inline or through the graph's deferred frees, whose entries their owners' state decides; a pop of the root
    /// brings back a query disposed inside its level, with its engine rule, and takes away one defined there, which
    /// then reports itself disposed; and a query allocates per match no more than the engine run it wraps.
    /// </summary>
    [Collection(Relations.Tests.AllocationProbeCollection.Name)]
    public sealed class QueryTests
    {

        /// <summary>
        /// A graph with an <c>edge</c> relation over numbers and a query for its rows.
        /// </summary>
        static (NodeTheory T, Relation<long, long> Edge, Query Edges, Var<long> From, Var<long> To) Edges()
        {
            var t = new NodeTheory();
            var edge = t.Graph.DefineRelation<long, long>("edge");
            Var<long> from = null!;
            Var<long> to = null!;
            var edges = t.Graph.DefineQuery("edges", q =>
            {
                (from, to) = q.Vars<long, long>("from", "to");
                q.When(edge.Of(from, to));
            });
            return (t, edge, edges, from, to);
        }

        [Fact]
        public void AnyCountAndForEachMatchReadTheMatches()
        {
            var (t, edge, edges, from, to) = Edges();
            Assert.False(t.Root.Any(edges));
            Assert.Equal(0, t.Root.Count(edges));

            t.Root.Assume(edge.Of(3L, 1L), edge.Of(1L, 2L), edge.Of(10L, 1L), edge.Of(1L, 10L));

            Assert.True(t.Root.Any(edges));
            Assert.Equal(4, t.Root.Count(edges));
            var seen = new List<(long, long)>();
            t.Root.ForEachMatch(edges, m =>
            {
                seen.Add((m.Get(from), m.Get(to)));
                return true;
            });

            // Content order: numerically, the first column first.
            Assert.Equal(new[] { (1L, 2L), (1L, 10L), (3L, 1L), (10L, 1L) }, seen);
            Assert.Equal("edges", edges.Name);
            Assert.Equal(new Term[] { from, to }, edges.Variables);
        }

        [Fact]
        public void ForEachMatchStopsWhenTheCallbackReturnsFalse()
        {
            var (t, edge, edges, from, _) = Edges();
            t.Root.Assume(edge.Of(1L, 1L), edge.Of(2L, 2L), edge.Of(3L, 3L));
            var seen = new List<long>();
            t.Root.ForEachMatch(edges, m =>
            {
                seen.Add(m.Get(from));
                return seen.Count < 2;
            });

            Assert.Equal(new[] { 1L, 2L }, seen);
        }

        [Fact]
        public void AnyStopsTheEngineEarly()
        {
            var t = new NodeTheory();
            var visits = 0;
            var any = t.Graph.DefineQuery("any number", q =>
            {
                var x = q.Var<long>("x");
                q.When(t.Num.Of(x));
                q.Where(x, _ =>
                {
                    Interlocked.Increment(ref visits);
                    return true;
                });
            });
            var facts = new Fact[5000];
            for (var i = 0; i < facts.Length; i++)
                facts[i] = t.Num.Of((long)i);

            t.Root.Assume(facts);

            Assert.True(t.Root.Any(any));
            var afterAny = visits;
            Assert.InRange(afterAny, 1, facts.Length - 1);

            Assert.Equal(facts.Length, t.Root.Count(any));
            Assert.Equal(afterAny + facts.Length, visits);
        }

        [Fact]
        public void CountCountsDistinctFullBindings()
        {
            var (t, edge, edges, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L), edge.Of(1L, 3L), edge.Of(1L, 2L));
            var sources = t.Graph.DefineQuery("sources", q =>
            {
                var x = q.Var<long>("x");
                q.When(Fact.Exists(t.Lit.Of(x)));
            });

            // Two bindings of (from, to), though both have from = 1; a repeated fact is one row.
            Assert.Equal(2, t.Root.Count(edges));

            // Lit(1) and Lit(2) are one class after a union, but each binding of x is still one match.
            t.Root.Assume(t.Lit.Of(1L).Is(t.Lit.Of(2L)));
            Assert.Equal(2, t.Root.Count(sources));
        }

        [Fact]
        public void AQueryBindsClassesCanonicallyWithTheScopeAsOrigin()
        {
            var t = new NodeTheory();
            Var<Node> n = null!;
            Var<long> x = null!;
            var lits = t.Graph.DefineQuery("lits", q =>
            {
                (n, x) = q.Vars<Node, long>("n", "x");
                q.When(n.Is(t.Lit.Of(x)));
            });
            var one = t.Root.Make(t.Lit.Of(1L));
            var two = t.Root.Make(t.Lit.Of(2L));
            t.Root.Union(one, two);

            var classes = new List<Node>();
            t.Root.ForEachMatch(lits, m =>
            {
                classes.Add(m.Get(n));
                return true;
            });

            Assert.Equal(2, classes.Count);
            Assert.Equal(classes[0], classes[1]);
            Assert.Equal(t.Root.Find(one), classes[0]);
            Assert.True(t.Root.AreEqual(classes[0], t.Lit.Of(2L)));
        }

        [Fact]
        public void AQueryMatchesConstantsAndFilters()
        {
            var (t, edge, _, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L), edge.Of(1L, 3L), edge.Of(2L, 3L), edge.Of(3L, 4L));
            Var<long> to = null!;
            var fromOne = t.Graph.DefineQuery("from one", q =>
            {
                to = q.Var<long>("to");
                q.When(edge.Of(1L, to));
                q.Where(Int64Primitives.Greater.Of(to, 2L));
            });

            var seen = new List<long>();
            t.Root.ForEachMatch(fromOne, m =>
            {
                seen.Add(m.Get(to));
                return true;
            });

            Assert.Equal(new[] { 3L }, seen);
            Assert.Equal("(query ((edge 1 to) (> to 2)) (to))", fromOne.ToString());
        }

        [Fact]
        public void AQueryWithoutVariablesHasOneMatchOrNone()
        {
            var t = new NodeTheory();
            var hasOne = t.Graph.DefineQuery("has one", q => q.When(t.Num.Of(1L)));
            Assert.False(t.Root.Any(hasOne));
            Assert.Equal(0, t.Root.Count(hasOne));
            t.Root.Assume(t.Num.Of(1L));
            Assert.True(t.Root.Any(hasOne));
            Assert.Equal(1, t.Root.Count(hasOne));
            Assert.Empty(hasOne.Variables);
        }

        [Fact]
        public void QueriesDoNotMoveTheVersion()
        {
            var (t, edge, edges, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L));
            var version = t.Root.Version;

            t.Root.Any(edges);
            t.Root.Count(edges);
            t.Root.ForEachMatch(edges, _ => true);

            Assert.Equal(version, t.Root.Version);
        }

        [Fact]
        public void AnExtractorStillExtractsAfterQueries()
        {
            var (t, edge, edges, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L));
            var a = t.Root.Make(t.Wrap.Of(t.A.Of()));
            var extractor = t.Root.CreateExtractor();

            Assert.True(t.Root.Any(edges));
            Assert.Equal("(Wrap (A))", extractor.Extract(a).ToString());
            Assert.Equal(1, t.Root.Count(edges));
            Assert.Equal("(Wrap (A))", extractor.Extract(a).ToString());
            t.Root.ForEachMatch(edges, _ => true);
            Assert.Equal("(Wrap (A))", extractor.Extract(a).ToString());
        }

        [Fact]
        public void AFailingFilterThrowsAndLeavesTheScopeUsable()
        {
            var (t, edge, edges, _, _) = Edges();
            var boom = Primitive.Create<long, bool>("boom", x => x == 2 ? throw new InvalidOperationException("two") : true);
            var failing = t.Graph.DefineQuery("failing", q =>
            {
                var (x, y) = q.Vars<long, long>("x", "y");
                q.When(edge.Of(x, y));
                q.Where(boom.Of(y));
            });
            t.Root.Assume(edge.Of(1L, 2L));
            var version = t.Root.Version;

            var error = Assert.Throws<RuleEvaluationException>(() => t.Root.Count(failing));

            Assert.Equal("failing", error.RuleName);
            Assert.Equal("y=2", error.Bindings);
            Assert.IsType<InvalidOperationException>(error.InnerException);
            Assert.False(t.Root.IsFaulted);
            Assert.Null(t.Root.Failure);
            Assert.Equal(version, t.Root.Version);
            Assert.Equal(1, t.Root.Count(edges));
            Assert.Throws<RuleEvaluationException>(() => t.Root.Any(failing));
            Assert.Throws<RuleEvaluationException>(() => t.Root.ForEachMatch(failing, _ => true));

            // The scope runs and writes as before.
            t.Root.Assume(edge.Of(5L, 6L));
            Assert.Equal(2, t.Root.Count(edges));
            Assert.Equal(RunStopReason.Completed, t.Root.Run(t.Rules).StopReason);
        }

        [Fact]
        public void DisposeFreesTheRuleAndLaterUseThrows()
        {
            var (t, edge, edges, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L));
            Assert.Equal(1, t.Root.Count(edges));
            var variant = edges.Compiled.Variants.Default!;
            Assert.True(t.Graph.VariantsByDescription.ContainsKey(variant.Description));
            Assert.StartsWith("$query/edges#", variant.Description);

            edges.Dispose();

            Assert.True(edges.IsDisposed);
            Assert.False(t.Graph.VariantsByDescription.ContainsKey(variant.Description));
            Assert.Null(edges.Compiled.Variants.Default);
            Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(variant.Id));
            Assert.Throws<ObjectDisposedException>(() => t.Root.Any(edges));
            Assert.Throws<ObjectDisposedException>(() => t.Root.Count(edges));
            Assert.Throws<ObjectDisposedException>(() => t.Root.ForEachMatch(edges, _ => true));
            edges.Dispose();

            // A disposed query's name may be defined again.
            var again = t.Graph.DefineQuery("edges", q =>
            {
                var (x, y) = q.Vars<long, long>("x", "y");
                q.When(edge.Of(x, y));
            });
            Assert.Equal(1, t.Root.Count(again));
        }

        [Fact]
        public async Task DisposalDuringACallOnAnotherThreadWaitsForIt()
        {
            var t = new NodeTheory();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var blocking = t.Graph.DefineQuery("blocking", q =>
            {
                var x = q.Var<long>("x");
                q.When(t.Num.Of(x));
                q.Where(x, _ =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                    return true;
                });
            });
            t.Root.Assume(t.Num.Of(1L));
            var variant = blocking.Compiled.Variants.Default!;

            var call = Task.Factory.StartNew(() => t.Root.Count(blocking), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

            blocking.Dispose();
            Assert.True(blocking.IsDisposed);
            Assert.True(t.Graph.VariantsByDescription.ContainsKey(variant.Description));
            Assert.Equal(1, blocking.Compiled.Users);

            release.Set();
            Assert.Equal(1, await call);
            Assert.False(t.Graph.VariantsByDescription.ContainsKey(variant.Description));
            Assert.Equal(0, blocking.Compiled.Users);
            Assert.Throws<ObjectDisposedException>(() => t.Root.Count(blocking));
        }

        [Fact]
        public void DisposalWhileAnotherThreadRunsDoesNotWaitForTheRun()
        {
            using var run = new BlockingRun();
            var seeds = run.Graph.DefineQuery("seeds", q =>
            {
                var x = q.Var<long>("x");
                q.When(run.Seed.Of(x));
            });
            var variant = seeds.Compiled.Variants.Default!;
            run.Start();

            // The run holds the engine lock inside its blocking filter: the disposal hands the variant to the graph.
            seeds.Dispose();
            Assert.True(seeds.IsDisposed);
            Assert.True(run.Graph.VariantsByDescription.ContainsKey(variant.Description));

            run.Finish();

            // The graph's next engine call frees it.
            run.Graph.Root.Run(run.Rules);
            Assert.False(run.Graph.VariantsByDescription.ContainsKey(variant.Description));
            Assert.Throws<ArgumentException>(() => run.Graph.Engine.GetRuleInfo(variant.Id));
        }

        /// <summary>
        /// A disposed query run on a root that another thread's run holds reports the busy root, not the disposal: a
        /// call enters the scope's guard before it acquires the query, so every acquisition at the writable root is
        /// made under its guard.
        /// </summary>
        [Fact]
        public void ADisposedQueryOnABusyRootReportsTheBusyRoot()
        {
            using var run = new BlockingRun();
            var seeds = run.Graph.DefineQuery("seeds", q =>
            {
                var x = q.Var<long>("x");
                q.When(run.Seed.Of(x));
            });
            seeds.Dispose();
            run.Start();

            const string Busy = "Scope 'root' is in use on another thread; only children of a frozen scope may run concurrently";
            Assert.Equal(Busy, Assert.Throws<InvalidOperationException>(() => run.Graph.Root.Any(seeds)).Message);
            Assert.Equal(Busy, Assert.Throws<InvalidOperationException>(() => run.Graph.Root.Count(seeds)).Message);
            Assert.Equal(Busy, Assert.Throws<InvalidOperationException>(() => run.Graph.Root.ForEachMatch(seeds, _ => true)).Message);
            Assert.Equal(0, seeds.Compiled.Users);

            run.Finish();
            Assert.Throws<ObjectDisposedException>(() => run.Graph.Root.Any(seeds));
            Assert.Throws<ObjectDisposedException>(() => run.Graph.Root.ForEachMatch(seeds, _ => true));
        }

        [Fact]
        public void DisposalFromAPrimitiveIsDeferredToTheNextEngineCall()
        {
            var (t, edge, edges, _, _) = Edges();
            var variant = edges.Compiled.Variants.Default!;
            t.Rules.DefineRule("dispose from a filter", r =>
            {
                var (x, y) = r.Vars<long, long>("x", "y");
                r.When(edge.Of(x, y));
                r.Where(x, _ =>
                {
                    edges.Dispose();
                    return true;
                });
                r.Then(t.Num.Of(y));
            });
            t.Root.Assume(edge.Of(1L, 2L));

            t.Root.Run(t.Rules);

            Assert.True(edges.IsDisposed);
            Assert.True(t.Root.Check(t.Num.Of(2L)));
            Assert.True(t.Graph.VariantsByDescription.ContainsKey(variant.Description));
            t.Root.Run(t.Rules);
            Assert.False(t.Graph.VariantsByDescription.ContainsKey(variant.Description));
        }

        [Fact]
        public void DisposalInsideACallbackWaitsForTheCallToEnd()
        {
            var (t, edge, edges, from, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L), edge.Of(2L, 3L));
            var variant = edges.Compiled.Variants.Default!;
            var seen = new List<long>();
            t.Root.ForEachMatch(edges, m =>
            {
                edges.Dispose();
                Assert.True(t.Graph.VariantsByDescription.ContainsKey(variant.Description));
                seen.Add(m.Get(from));
                return true;
            });

            Assert.Equal(new[] { 1L, 2L }, seen);
            Assert.False(t.Graph.VariantsByDescription.ContainsKey(variant.Description));
        }

        /// <summary>
        /// A disposal leaves its free to the graph's next drain while this thread or another holds the definition lock,
        /// and does not wait for the lock: the inline free takes it only when it is free at once. The entries stay
        /// queued, not done, until the drain frees them.
        /// </summary>
        [Fact]
        public void DisposalUnderTheDefinitionLockIsDeferredToTheNextEngineCall()
        {
            var (t, edge, edges, _, _) = Edges();
            var mine = t.Graph.DefineQuery("mine", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            var theirs = t.Graph.DefineQuery("theirs", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            var mineVariant = mine.Compiled.Variants.Default!;
            var theirsVariant = theirs.Compiled.Variants.Default!;

            // This thread holds the lock.
            lock (t.Graph.DefinitionLock)
                mine.Dispose();

            // Another thread holds it.
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                lock (t.Graph.DefinitionLock)
                {
                    held.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                }
            });
            holder.Start();
            try
            {
                Assert.True(held.Wait(TimeSpan.FromSeconds(30)));
                theirs.Dispose();
            }
            finally
            {
                release.Set();
                Assert.True(holder.Join(TimeSpan.FromSeconds(30)));
            }

            Assert.True(mine.IsDisposed);
            Assert.True(theirs.IsDisposed);
            Assert.True(mine.Compiled.IsFreed);
            Assert.True(theirs.Compiled.IsFreed);
            var entries = t.Graph.DeferredFrees;
            Assert.Equal(new object[] { mine.Compiled, theirs.Compiled }, entries.Select(entry => entry.Owner));
            Assert.All(entries, entry => Assert.False(entry.IsDone));
            Assert.True(t.Graph.VariantsByDescription.ContainsKey(mineVariant.Description));
            Assert.True(t.Graph.VariantsByDescription.ContainsKey(theirsVariant.Description));

            // The next engine call's drain frees both.
            t.Root.Assume(edge.Of(1L, 2L));
            Assert.Equal(1, t.Root.Count(edges));
            Assert.All(entries, entry => Assert.True(entry.IsDone));
            Assert.Empty(t.Graph.DeferredFrees);
            Assert.False(t.Graph.VariantsByDescription.ContainsKey(mineVariant.Description));
            Assert.False(t.Graph.VariantsByDescription.ContainsKey(theirsVariant.Description));
            Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(mineVariant.Id));
            Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(theirsVariant.Id));
        }

        /// <summary>
        /// A disposal freed inline leaves no done entry queued: the inline free drops its own entry, done, with every
        /// other done entry, and queues the others again, in their order, for a drain to decide. So disposals with no
        /// engine call between them leave queued only the entries that are not done, however many they free.
        /// </summary>
        [Fact]
        public void AnInlineFreeDropsTheEntriesThatAreDone()
        {
            var (t, edge, edges, _, _) = Edges();
            var ofFirst = LowerByHand(t, edges, "$test/first");
            var ofSecond = LowerByHand(t, edges, "$test/second");
            var ofDone = LowerByHand(t, edges, "$test/done");
            var first = new DeferredFree(ofFirst, edges.Compiled);
            var second = new DeferredFree(ofSecond, edges.Compiled);
            var done = new DeferredFree(ofDone, edges.Compiled);
            lock (t.Graph.DefinitionLock)
                done.Free(t.Graph);

            foreach (var entry in new[] { first, done, second })
                t.Graph.DeferFree(entry);

            var freed = new List<LoweredRule>();
            for (var i = 0; i < 3; i++)
            {
                var gone = t.Graph.DefineQuery("gone" + i, q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
                freed.Add(gone.Compiled.Variants.Default!);
                gone.Dispose();
                Assert.True(gone.Compiled.IsFreed);
                Assert.Equal(new[] { first, second }, t.Graph.DeferredFrees);
            }

            Assert.False(first.IsDone);
            Assert.False(second.IsDone);
            Assert.NotNull(ofFirst.Default);
            Assert.NotNull(ofSecond.Default);
            Assert.All(freed, variant => Assert.False(t.Graph.VariantsByDescription.ContainsKey(variant.Description)));
            Assert.All(freed, variant => Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(variant.Id)));
        }

        /// <summary>
        /// A drain marks done and drops an entry whose owner is live, a query not disposed or a scheduler not removed,
        /// and frees nothing: the variants stay lowered.
        /// </summary>
        [Fact]
        public void TheDrainDropsAnEntryWhoseOwnerIsLive()
        {
            var (t, edge, edges, _, _) = Edges();
            var scheduler = t.Graph.AddScheduler(new BackOffScheduler());
            var ofQuery = LowerByHand(t, edges, "$test/live query");
            var ofScheduler = LowerByHand(t, edges, "$test/live scheduler");
            var queryVariant = ofQuery.Default!;
            var schedulerVariant = ofScheduler.Default!;
            var byQuery = new DeferredFree(ofQuery, edges.Compiled);
            var byScheduler = new DeferredFree(ofScheduler, scheduler);
            Assert.False(byQuery.IsDone);
            Assert.False(byScheduler.IsDone);
            t.Graph.DeferFree(byQuery);
            t.Graph.DeferFree(byScheduler);

            t.Root.Assume(edge.Of(1L, 2L));
            Assert.Equal(1, t.Root.Count(edges));

            Assert.True(byQuery.IsDone);
            Assert.True(byScheduler.IsDone);
            Assert.Empty(t.Graph.DeferredFrees);
            Assert.Same(queryVariant, ofQuery.Default);
            Assert.Same(schedulerVariant, ofScheduler.Default);
            Assert.Same(queryVariant, t.Graph.VariantsByDescription[queryVariant.Description]);
            Assert.Same(schedulerVariant, t.Graph.VariantsByDescription[schedulerVariant.Description]);
        }

        /// <summary>
        /// A drain frees the variants of an entry whose owner is freed, a query disposed with no call using it or a
        /// removed scheduler, and marks it done; acted on again, inline or by a later drain, the entry frees nothing,
        /// though the variants were lowered again since.
        /// </summary>
        [Fact]
        public void AnEntryWhoseOwnerIsFreedFreesOnce()
        {
            var (t, edge, edges, _, _) = Edges();
            var gone = t.Graph.DefineQuery("gone", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            gone.Dispose();
            var removed = t.Graph.AddScheduler(new BackOffScheduler());
            Assert.True(t.Graph.RemoveScheduler(removed));
            var ofQuery = LowerByHand(t, edges, "$test/freed query");
            var ofScheduler = LowerByHand(t, edges, "$test/removed scheduler");
            var queryVariant = ofQuery.Default!;
            var schedulerVariant = ofScheduler.Default!;
            var byQuery = new DeferredFree(ofQuery, gone.Compiled);
            var byScheduler = new DeferredFree(ofScheduler, removed);
            t.Graph.DeferFree(byQuery);
            t.Graph.DeferFree(byScheduler);

            t.Root.Assume(edge.Of(1L, 2L));
            Assert.Equal(1, t.Root.Count(edges));

            Assert.True(byQuery.IsDone);
            Assert.True(byScheduler.IsDone);
            Assert.Empty(t.Graph.DeferredFrees);
            Assert.Null(ofQuery.Default);
            Assert.Null(ofScheduler.Default);
            Assert.False(t.Graph.VariantsByDescription.ContainsKey(queryVariant.Description));
            Assert.False(t.Graph.VariantsByDescription.ContainsKey(schedulerVariant.Description));
            Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(queryVariant.Id));
            Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(schedulerVariant.Id));

            // Lowered again, the variants stay lowered: the done entries free nothing more.
            var queryAgain = LowerAgain(t, ofQuery);
            var schedulerAgain = LowerAgain(t, ofScheduler);
            lock (t.Graph.DefinitionLock)
            {
                byQuery.Free(t.Graph);
                byScheduler.Free(t.Graph);
            }

            t.Graph.DeferFree(byQuery);
            t.Graph.DeferFree(byScheduler);
            Assert.Equal(1, t.Root.Count(edges));
            Assert.Empty(t.Graph.DeferredFrees);
            Assert.Same(queryAgain, ofQuery.Default);
            Assert.Same(schedulerAgain, ofScheduler.Default);
            Assert.Same(queryAgain, t.Graph.VariantsByDescription[queryAgain.Description]);
            Assert.Same(schedulerAgain, t.Graph.VariantsByDescription[schedulerAgain.Description]);
        }

        /// <summary>
        /// The push drain, given the live owners, queues their entries again and frees nothing of theirs; it frees the
        /// variants of every other entry at once and marks it done, so that an inline free that comes to it later frees
        /// nothing; and it drops the entries already done, a live owner's included.
        /// </summary>
        [Fact]
        public void ThePushDrainKeepsTheEntriesOfLiveOwnersAndFreesTheRest()
        {
            var (t, edge, edges, _, _) = Edges();
            var scheduler = t.Graph.AddScheduler(new BackOffScheduler());
            var gone = t.Graph.DefineQuery("gone", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            gone.Dispose();
            var removed = t.Graph.AddScheduler(new BackOffScheduler());
            Assert.True(t.Graph.RemoveScheduler(removed));
            Assert.Empty(t.Graph.DeferredFrees);

            var ofLiveQuery = LowerByHand(t, edges, "$test/live query");
            var ofLiveScheduler = LowerByHand(t, edges, "$test/live scheduler");
            var ofFreedQuery = LowerByHand(t, edges, "$test/freed query");
            var ofRemovedScheduler = LowerByHand(t, edges, "$test/removed scheduler");
            var ofDone = LowerByHand(t, edges, "$test/done");
            var liveQueryVariant = ofLiveQuery.Default!;
            var liveSchedulerVariant = ofLiveScheduler.Default!;
            var freedQueryVariant = ofFreedQuery.Default!;
            var removedSchedulerVariant = ofRemovedScheduler.Default!;
            var doneVariant = ofDone.Default!;
            var keptByQuery = new DeferredFree(ofLiveQuery, edges.Compiled);
            var keptByScheduler = new DeferredFree(ofLiveScheduler, scheduler);
            var freedByQuery = new DeferredFree(ofFreedQuery, gone.Compiled);
            var freedByScheduler = new DeferredFree(ofRemovedScheduler, removed);
            var done = new DeferredFree(ofDone, edges.Compiled);
            lock (t.Graph.DefinitionLock)
                done.Free(t.Graph);

            Assert.True(done.IsDone);
            foreach (var entry in new[] { done, keptByQuery, keptByScheduler, freedByQuery, freedByScheduler })
                t.Graph.DeferFree(entry);

            lock (t.Graph.DefinitionLock)
                t.Graph.DrainForPush(new HashSet<object> { edges.Compiled, scheduler });

            Assert.Equal(new[] { keptByQuery, keptByScheduler }, t.Graph.DeferredFrees);
            Assert.False(keptByQuery.IsDone);
            Assert.False(keptByScheduler.IsDone);
            Assert.Same(liveQueryVariant, ofLiveQuery.Default);
            Assert.Same(liveSchedulerVariant, ofLiveScheduler.Default);
            Assert.Same(doneVariant, ofDone.Default);
            Assert.True(t.Graph.VariantsByDescription.ContainsKey(liveQueryVariant.Description));
            Assert.True(t.Graph.VariantsByDescription.ContainsKey(liveSchedulerVariant.Description));
            Assert.True(t.Graph.VariantsByDescription.ContainsKey(doneVariant.Description));
            Assert.True(freedByQuery.IsDone);
            Assert.True(freedByScheduler.IsDone);
            Assert.Null(ofFreedQuery.Default);
            Assert.Null(ofRemovedScheduler.Default);
            Assert.False(t.Graph.VariantsByDescription.ContainsKey(freedQueryVariant.Description));
            Assert.False(t.Graph.VariantsByDescription.ContainsKey(removedSchedulerVariant.Description));
            Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(freedQueryVariant.Id));
            Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(removedSchedulerVariant.Id));

            // Done, the entry frees nothing when an inline free comes to it, though the variants were lowered again.
            var again = LowerAgain(t, ofFreedQuery);
            lock (t.Graph.DefinitionLock)
                freedByQuery.Free(t.Graph);

            Assert.True(freedByQuery.IsDone);
            Assert.Same(again, ofFreedQuery.Default);
            Assert.Same(again, t.Graph.VariantsByDescription[again.Description]);
        }

        /// <summary>
        /// A drain, a pop, or both, between a disposal's queueing of its query's entry and its inline free
        /// (<see cref="CompiledQuery.FreeHook"/> runs them there) leave the query as a disposal with neither between
        /// does, or as the pop alone does. The drain acts on the entry at once, and drops it: it frees the variants
        /// while the query is freed, and nothing once the pop has made the query live again; the pop makes the query
        /// live again with its variants, and leaves the queue as it is. So with no level open, the variants are freed
        /// once; with the query defined before a push and disposed inside the level, the query is live after the pop,
        /// the drain before or after it, and runs on its variants. Either way no entry stays queued.
        /// </summary>
        [Theory]
        [InlineData("drain")]
        [InlineData("pop, drain")]
        [InlineData("drain, pop")]
        public void ADrainOrAPopBetweenADisposalsQueueingAndItsInlineFreeLeavesTheQueryRight(string between)
        {
            var (t, edge, edges, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L));
            var pops = between.Contains("pop", StringComparison.Ordinal);
            var gone = t.Graph.DefineQuery("gone", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            var variant = gone.Compiled.Variants.Default!;
            if (pops)
                t.Graph.Push();

            var steps = new List<string>();
            gone.Compiled.FreeHook = () =>
            {
                gone.Compiled.FreeHook = null;
                Assert.True(gone.Compiled.IsFreed);
                Assert.Same(gone.Compiled, Assert.Single(t.Graph.DeferredFrees).Owner);
                foreach (var step in between.Split(", "))
                {
                    if (step == "pop")
                    {
                        // The pop makes the query live again with its variants, and leaves the queue as it is.
                        t.Graph.Pop();
                        Assert.False(gone.Compiled.IsFreed);
                        Assert.Same(variant, gone.Compiled.Variants.Default);
                        if (steps.Contains("drain"))
                            Assert.Empty(t.Graph.DeferredFrees);
                        else
                            Assert.Same(gone.Compiled, Assert.Single(t.Graph.DeferredFrees).Owner);
                    }
                    else
                    {
                        // A host call drains the deferred frees first, and the drain acts on the entry at once: it
                        // frees the variants of the query disposed, or nothing of the query the pop made live again,
                        // and drops the entry.
                        Assert.Equal(1, t.Root.Count(edges));
                        Assert.Empty(t.Graph.DeferredFrees);
                        if (steps.Contains("pop"))
                            Assert.Same(variant, gone.Compiled.Variants.Default);
                        else
                            Assert.Null(gone.Compiled.Variants.Default);
                    }

                    steps.Add(step);
                }
            };

            gone.Dispose();

            Assert.Equal(between, string.Join(", ", steps));
            Assert.Null(t.Root.CurrentLevel);
            Assert.Empty(t.Graph.DeferredFrees);
            if (pops)
            {
                Assert.False(gone.IsDisposed);
                Assert.False(gone.Compiled.IsFreed);
                Assert.Same(variant, gone.Compiled.Variants.Default);
                Assert.Same(variant, t.Graph.VariantsByDescription[variant.Description]);
                Assert.Equal(1, t.Root.Count(gone));
            }
            else
            {
                Assert.True(gone.IsDisposed);
                Assert.True(gone.Compiled.IsFreed);
                Assert.Null(gone.Compiled.Variants.Default);
                Assert.False(t.Graph.VariantsByDescription.ContainsKey(variant.Description));
                Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(variant.Id));
            }
        }

        /// <summary>
        /// A query defined before a push and disposed inside the level comes back at its pop, as egglog's pop puts back
        /// the clone its push kept: its disposal freed its engine rule inline, and the pop puts back the rule and the
        /// variant with the query, which is live, holds its name, and runs on the rows of the push. Disposed again, it
        /// frees the rule.
        /// </summary>
        [Fact]
        public void AQueryDisposedInsideALevelComesBackAtItsPop()
        {
            var (t, edge, edges, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L), edge.Of(2L, 3L));
            var variant = edges.Compiled.Variants.Default!;

            t.Graph.Push();
            t.Root.Assume(edge.Of(3L, 4L));
            edges.Dispose();
            Assert.True(edges.IsDisposed);
            Assert.True(edges.Compiled.IsFreed);
            Assert.Null(edges.Compiled.Variants.Default);
            Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(variant.Id));
            Assert.Throws<ObjectDisposedException>(() => t.Root.Count(edges));
            t.Graph.Pop();

            Assert.False(edges.IsDisposed);
            Assert.False(edges.Compiled.IsFreed);
            Assert.Same(variant, edges.Compiled.Variants.Default);
            Assert.Same(variant, t.Graph.VariantsByDescription[variant.Description]);
            Assert.NotNull(t.Graph.Engine.GetRuleInfo(variant.Id));
            Assert.Contains(edges, t.Graph.Queries);
            Assert.Empty(t.Graph.DeferredFrees);
            Assert.Equal(2, t.Root.Count(edges));
            Assert.True(t.Root.Any(edges));
            var taken = Assert.Throws<ArgumentException>(() => t.Graph.DefineQuery("edges", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y")))));
            Assert.Equal(Refused("A query named 'edges' is already defined.", "name"), taken.Message);

            edges.Dispose();
            Assert.True(edges.IsDisposed);
            Assert.Null(edges.Compiled.Variants.Default);
            Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(variant.Id));
            Assert.Throws<ObjectDisposedException>(() => t.Root.Count(edges));
        }

        /// <summary>
        /// A query defined inside a push level goes at its pop: it reports itself disposed, every call refuses it with
        /// the message that names it and the popped level, the graph holds it no more, and its name, taken inside the
        /// level, is free again.
        /// </summary>
        [Fact]
        public void AQueryDefinedInsideALevelGoesAtItsPop()
        {
            var (t, edge, _, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L));
            t.Graph.Push();
            var inside = t.Graph.DefineQuery("inside", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            Assert.Equal(1, t.Root.Count(inside));
            var taken = Assert.Throws<ArgumentException>(() => t.Graph.DefineQuery("inside", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y")))));
            Assert.Equal(Refused("A query named 'inside' is already defined.", "name"), taken.Message);
            t.Graph.Pop();

            const string Popped = "Query 'inside' is not defined: it was defined inside a push level that has been popped.";
            Assert.True(inside.IsDisposed);
            Assert.DoesNotContain(inside, t.Graph.Queries);
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Any(inside)).Message);
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Count(inside)).Message);
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.ForEachMatch(inside, _ => true)).Message);
            inside.Dispose();
            Assert.True(inside.IsDisposed);

            var again = t.Graph.DefineQuery("inside", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            Assert.False(again.IsDisposed);
            Assert.Equal(1, t.Root.Count(again));
        }

        /// <summary>
        /// A query disposed after a pop stays disposed, through a later level too, and its engine rule is freed once:
        /// the entry its disposal inside the level left queued, which the pop leaves as it is, frees nothing once the
        /// disposal after the pop has freed the rule, so a query defined since, whose rule may take the freed id, keeps
        /// its rule.
        /// </summary>
        [Fact]
        public void AQueryDisposedAfterAPopStaysDisposedAndIsFreedOnce()
        {
            var (t, edge, edges, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L));
            var variant = edges.Compiled.Variants.Default!;

            // Under the definition lock the disposal's inline free leaves its entry queued, not done.
            t.Graph.Push();
            lock (t.Graph.DefinitionLock)
                edges.Dispose();

            var inside = Assert.Single(t.Graph.DeferredFrees);
            Assert.Same(edges.Compiled, inside.Owner);
            Assert.False(inside.IsDone);
            t.Graph.Pop();
            Assert.False(edges.IsDisposed);
            Assert.Same(inside, Assert.Single(t.Graph.DeferredFrees));
            Assert.False(inside.IsDone);

            // Disposed after the pop, it is freed inline, and the entry of the disposal inside the level stays queued.
            edges.Dispose();
            Assert.True(edges.IsDisposed);
            Assert.True(edges.Compiled.IsFreed);
            Assert.Null(edges.Compiled.Variants.Default);
            Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(variant.Id));
            Assert.Same(inside, Assert.Single(t.Graph.DeferredFrees));

            // A query defined since is lowered at once; the next call's drain marks the entry done and frees nothing.
            var later = t.Graph.DefineQuery("later", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            var laterVariant = later.Compiled.Variants.Default!;
            Assert.Equal(1, t.Root.Count(later));
            Assert.True(inside.IsDone);
            Assert.Empty(t.Graph.DeferredFrees);
            Assert.Same(laterVariant, later.Compiled.Variants.Default);
            Assert.NotNull(t.Graph.Engine.GetRuleInfo(laterVariant.Id));
            Assert.Equal(1, t.Root.Count(later));

            // A later level does not bring it back.
            t.Graph.Push();
            Assert.True(edges.IsDisposed);
            t.Graph.Pop();
            Assert.True(edges.IsDisposed);
            Assert.Throws<ObjectDisposedException>(() => t.Root.Count(edges));
            Assert.Empty(t.Graph.DeferredFrees);
            Assert.Equal(1, t.Root.Count(later));
        }

        /// <summary>
        /// A query defined inside a push level under the name of a push-time query disposed there goes at the pop,
        /// which gives the name back to the push-time query: the level's query reports itself disposed and is refused
        /// with the popped text, and the push-time query is live, runs, and holds its name.
        /// </summary>
        [Fact]
        public void AQueryDefinedInsideALevelUnderTheNameOfOneDisposedThereGoesAtThePop()
        {
            var (t, edge, edges, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L));

            t.Graph.Push();
            edges.Dispose();
            var shadow = t.Graph.DefineQuery("edges", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            t.Root.Assume(edge.Of(2L, 3L));
            Assert.Equal(2, t.Root.Count(shadow));
            t.Graph.Pop();

            const string Popped = "Query 'edges' is not defined: it was defined inside a push level that has been popped.";
            Assert.True(shadow.IsDisposed);
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Count(shadow)).Message);
            Assert.Equal(Refused(Popped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Any(shadow)).Message);
            Assert.DoesNotContain(shadow, t.Graph.Queries);
            Assert.False(edges.IsDisposed);
            Assert.Contains(edges, t.Graph.Queries);
            Assert.Equal(1, t.Root.Count(edges));
            var taken = Assert.Throws<ArgumentException>(() => t.Graph.DefineQuery("edges", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y")))));
            Assert.Equal(Refused("A query named 'edges' is already defined.", "name"), taken.Message);
        }

#if DEBUG

        /// <summary>
        /// A query no call uses is forgotten only once it is freed, which DEBUG asserts: its disposal queues the
        /// variants' entry before it forgets the name, so a push that does not find the query by its name meets the
        /// entry. Here a scope turns a failed assertion into an exception: forgetting the name of a live query throws,
        /// and so would a disposal that forgot the name first.
        /// </summary>
        [Fact]
        public void ADisposalQueuesTheEntryBeforeItForgetsTheName()
        {
            var (t, edge, edges, _, _) = Edges();
            var gone = t.Graph.DefineQuery("gone", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            using var asserts = new Relations.Tests.DebugAssertScope();
            Assert.Throws<Relations.Tests.DebugAssertFailedException>(() => t.Graph.ForgetQuery(edges));
            Assert.Contains(edges, t.Graph.Queries);

            // Under the definition lock the inline free leaves the entry queued, not done.
            lock (t.Graph.DefinitionLock)
                gone.Dispose();

            Assert.True(gone.Compiled.IsFreed);
            Assert.DoesNotContain(gone, t.Graph.Queries);
            var entry = Assert.Single(t.Graph.DeferredFrees);
            Assert.Same(gone.Compiled, entry.Owner);
            Assert.False(entry.IsDone);
        }

#endif

        /// <summary>
        /// Variants made inside a push level are inert once it is popped: freeing them frees nothing, since the engine
        /// ids they name may be other rules' by then, and getting a variant throws. An entry of theirs frees nothing
        /// either.
        /// </summary>
        [Fact]
        public void VariantsMadeInsideAPoppedLevelAreInert()
        {
            var (t, edge, edges, _, _) = Edges();
            var level = new PushLevel(1);
            var variants = LowerByHand(t, edges, "$test/inside", level);
            var variant = variants.Default!;
            level.MarkPopped();

            variants.Free(t.Graph);
            Assert.Same(variant, variants.Default);
            Assert.Same(variant, t.Graph.VariantsByDescription[variant.Description]);
            var refusal = Assert.Throws<InvalidOperationException>(() => variants.Get(t.Graph, false));
            Assert.Equal("The engine variants of '$test/inside' were made inside a push level that has been popped.", refusal.Message);

            var gone = t.Graph.DefineQuery("gone", q => q.When(edge.Of(q.Var<long>("x"), q.Var<long>("y"))));
            gone.Dispose();
            var entry = new DeferredFree(variants, gone.Compiled);
            t.Graph.DeferFree(entry);
            t.Root.Assume(edge.Of(1L, 2L));
            Assert.Equal(1, t.Root.Count(edges));
            Assert.True(entry.IsDone);
            Assert.Empty(t.Graph.DeferredFrees);
            Assert.Same(variant, variants.Default);
            Assert.Same(variant, t.Graph.VariantsByDescription[variant.Description]);
        }

        /// <summary>
        /// Freeing a variant removes its own entry from the graph's lowering log, by description and variant: a later
        /// variant lowered under the same description keeps its entry.
        /// </summary>
        [Fact]
        public void FreeingAVariantKeepsTheEntryOfALaterOneUnderTheSameDescription()
        {
            var (t, _, edges, _, _) = Edges();
            var first = LowerByHand(t, edges, "$test/same");
            var second = LowerByHand(t, edges, "$test/same");
            var later = second.Default!;
            Assert.NotSame(first.Default, later);
            Assert.Same(later, t.Graph.VariantsByDescription["$test/same"]);

            first.Free(t.Graph);
            Assert.Null(first.Default);
            Assert.Same(later, t.Graph.VariantsByDescription["$test/same"]);

            second.Free(t.Graph);
            Assert.False(t.Graph.VariantsByDescription.ContainsKey("$test/same"));
        }

        /// <summary>
        /// Makes variants of <paramref name="query"/>'s program under a description of their own and lowers them by
        /// hand, under the definition lock as a definition does, for an entry to free.
        /// </summary>
        /// <param name="t">The theory.</param>
        /// <param name="query">The query whose program is lowered.</param>
        /// <param name="description">The variants' description.</param>
        /// <param name="level">The push level the variants are made in; <c>null</c> for none.</param>
        /// <returns>The variants.</returns>
        static RuleVariants LowerByHand(NodeTheory t, Query query, string description, PushLevel? level = null)
        {
            var variants = new RuleVariants(query.Compiled.Program, null, description, true, level);
            LowerAgain(t, variants);
            return variants;
        }

        /// <summary>
        /// Lowers <paramref name="variants"/> by hand, under the definition lock, unless they are lowered already.
        /// </summary>
        /// <param name="t">The theory.</param>
        /// <param name="variants">The variants.</param>
        /// <returns>The variant.</returns>
        static LoweredRule LowerAgain(NodeTheory t, RuleVariants variants)
        {
            lock (t.Graph.DefinitionLock)
                return variants.Get(t.Graph, false);
        }

        /// <summary>
        /// The message of an <see cref="ArgumentException"/> of <paramref name="message"/> for a parameter.
        /// </summary>
        /// <param name="message">The exception's own message.</param>
        /// <param name="parameter">The parameter's name.</param>
        /// <returns>The message with the parameter's name.</returns>
        static string Refused(string message, string parameter) => new ArgumentException(message, parameter).Message;

        [Fact]
        public void AClassConstantThatLostAUnionIsMatchedCanonically()
        {
            var t = new NodeTheory();
            var link = t.Graph.DefineRelation<Node, long>("link");
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            Var<long> n = null!;
            var fromB = t.Graph.DefineQuery("from b", q =>
            {
                n = q.Var<long>("n");
                q.When(link.Of(b, n));
            });
            t.Root.Assume(link.Of(a, 3L), link.Of(b, 1L));
            Assert.Equal(1, t.Root.Count(fromB));
            var original = fromB.Compiled.Variants.Default!;

            t.Root.Union(a, b);

            // The engine runs the constant in its canonical form, so the variant lowered at definition serves on.
            Assert.Equal(2, t.Root.Count(fromB));
            Assert.Same(original, fromB.Compiled.Variants.Default);
            Assert.True(t.Graph.VariantsByDescription.ContainsKey(original.Description));
        }

        [Fact]
        public void ClassConstantsAreCheckedAtEachCall()
        {
            var t = new NodeTheory();
            Node made = default;
            t.Root.Write(w =>
            {
                made = w.Make(t.A.Of());
                BatchRejection.FromAnotherThread(w, t.Num.Of(1L));
            });

            // The batch never committed: the query compiles, and refuses the class when it runs.
            var wrapped = t.Graph.DefineQuery("wrapped", q =>
            {
                var w = q.Var<Node>("w");
                q.When(w.Is(t.Wrap.Of(made)));
            });
            var error = Assert.Throws<ArgumentException>(() => t.Root.Any(wrapped));
            Assert.Contains("was made by a Write batch that did not commit", error.Message);

            var none = Assert.Throws<RuleDefinitionException>(() => t.Graph.DefineQuery("default", q =>
            {
                var w = q.Var<Node>("w");
                q.When(w.Is(t.Wrap.Of(default(Node))));
            }));
            Assert.Equal("a class constant is default(ClassId), which names no class", none.Message);

            var other = new NodeTheory();
            var foreign = other.Root.Make(other.A.Of());
            var otherGraph = Assert.Throws<RuleDefinitionException>(() => t.Graph.DefineQuery("foreign", q =>
            {
                var w = q.Var<Node>("w");
                q.When(w.Is(t.Wrap.Of(foreign)));
            }));
            Assert.Equal($"class {foreign.Id} belongs to another graph", otherGraph.Message);
        }

        [Fact]
        public void DefinitionErrorsAreRuleDefinitionExceptions()
        {
            var t = new NodeTheory();
            var unbound = Assert.Throws<RuleDefinitionException>(() => t.Graph.DefineQuery("unbound", q =>
            {
                var (x, y) = q.Vars<long, long>("x", "y");
                q.When(t.Num.Of(x));
            }));
            Assert.Equal("unbound", unbound.RuleName);
            Assert.Equal("variable 'y' is not bound by any When clause", unbound.Message);

            var twice = Assert.Throws<RuleDefinitionException>(() => t.Graph.DefineQuery("twice", q =>
            {
                q.Var<long>("x");
                q.Var<long>("x");
            }));
            Assert.Equal("variable 'x' is declared twice", twice.Message);

            QueryBuilder? escaped = null;
            t.Graph.DefineQuery("first", q =>
            {
                escaped = q;
                var x = q.Var<long>("x");
                q.When(t.Num.Of(x));
            });
            Assert.Throws<InvalidOperationException>(() => escaped!.Var<long>("late"));
            Assert.Throws<ArgumentException>(() => t.Graph.DefineQuery("first", q => q.When(t.Num.Of(1L))));
            Assert.Throws<ArgumentException>(() => t.Graph.DefineQuery("", q => q.When(t.Num.Of(1L))));
            Assert.Throws<ArgumentNullException>(() => t.Graph.DefineQuery("null", null!));
            var nullFact = Assert.Throws<ArgumentNullException>(() => t.Graph.DefineQuery("null fact", q => q.When(t.Num.Of(1L), null!)));
            Assert.Equal("facts", nullFact.ParamName);

            // A failed definition registers nothing: its name is still free.
            t.Graph.DefineQuery("unbound", q => q.When(t.Num.Of(1L)));
            t.Graph.DefineQuery("null fact", q => q.When(t.Num.Of(1L)));
        }

        [Fact]
        public void AQueryOfAnotherGraphOrAnotherQuerysVariableIsRefused()
        {
            var (t, edge, edges, _, _) = Edges();
            var other = new NodeTheory();
            Assert.Throws<ArgumentException>(() => other.Root.Any(edges));
            Assert.Throws<ArgumentException>(() => other.Root.ForEachMatch(edges, _ => true));

            Var<long> foreign = null!;
            t.Graph.DefineQuery("other", q =>
            {
                foreign = q.Var<long>("x");
                q.When(t.Num.Of(foreign));
            });
            t.Root.Assume(edge.Of(1L, 2L));
            Exception? caught = null;
            t.Root.ForEachMatch(edges, m =>
            {
                try
                {
                    m.Get(foreign);
                }
                catch (ArgumentException exception)
                {
                    caught = exception;
                }

                return true;
            });
            Assert.IsType<ArgumentException>(caught);
            Assert.Throws<InvalidOperationException>(() => default(QueryMatch).Get(foreign));
        }

        [Fact]
        public void ACallbackMayCallTheScope()
        {
            var (t, edge, edges, from, to) = Edges();
            t.Root.Assume(edge.Of(1L, 2L), edge.Of(2L, 3L));
            t.Root.ForEachMatch(edges, m =>
            {
                Assert.True(t.Root.Check(edge.Of(m.Get(from), m.Get(to))));
                t.Root.Assume(t.Num.Of(m.Get(to)));
                return true;
            });

            Assert.True(t.Root.Check(t.Num.Of(2L), t.Num.Of(3L)));
        }

        [Fact]
        public void ForEachMatchOrdersStringsOrdinallyAndNumbersNumerically()
        {
            var g = new EGraph();
            var pair = g.DefineRelation<long, string>("pair");
            Var<long> n = null!;
            Var<string> s = null!;
            var pairs = g.DefineQuery("pairs", q =>
            {
                (n, s) = q.Vars<long, string>("n", "s");
                q.When(pair.Of(n, s));
            });

            // Cells of negative and large numbers are interned in insertion order, which is not their numeric order;
            // strings are interned too. Content order is numeric, then ordinal ("B" < "a" < "b").
            var rows = new (long, string)[] { (5_000_000_000, "b"), (-3, "a"), (7, "b"), (-3, "B"), (long.MinValue, ""), (7, "a"), (2_147_483_648, "z") };
            g.Root.Assume(rows.Select(r => pair.Of(r.Item1, r.Item2)).ToArray());
            var seen = new List<(long, string)>();
            g.Root.ForEachMatch(pairs, m =>
            {
                seen.Add((m.Get(n), m.Get(s)));
                return true;
            });

            Assert.Equal(rows.OrderBy(r => r.Item1).ThenBy(r => r.Item2, StringComparer.Ordinal), seen);
            Assert.Equal(seen, g.Root.Rows(pair).Select(r => ((long)r.Keys[0], (string)r.Keys[1])));
        }

        [Fact]
        public void AClassReadAfterACallbackUnionIsCanonical()
        {
            var t = new NodeTheory();
            var one = t.Root.Make(t.Lit.Of(1L));
            var two = t.Root.Make(t.Lit.Of(2L));
            Var<Node> n = null!;
            var lits = t.Graph.DefineQuery("lits", q =>
            {
                n = q.Var<Node>("n");
                q.When(n.Is(t.Lit.Of(q.Var<long>("x"))));
            });

            var classes = new List<Node>();
            t.Root.ForEachMatch(lits, m =>
            {
                classes.Add(m.Get(n));
                if (classes.Count == 1)
                    t.Root.Union(one, two);

                return true;
            });

            // Both matches were collected before the union; the second, read after it, is canonical, and names the
            // first's class.
            Assert.Equal(2, classes.Count);
            Assert.Equal(t.Root.Find(classes[1]), classes[1]);
            Assert.True(t.Root.AreEqual(classes[0], classes[1]));
        }

        [Fact]
        public void QueriesAllocateNothingPerMatchBeyondTheEngineRun()
        {
            const int small = 1_000;
            const int large = 21_000;
            var (a, aQuery, aVariable) = Numbers(small);
            var (b, bQuery, bVariable) = Numbers(large);
            var sink = 0L;

            double PerMatch(Func<NodeTheory, Query, Var<long>, long> call) =>
                (Allocated(() => sink += call(b, bQuery, bVariable)) - Allocated(() => sink += call(a, aQuery, aVariable))) / (double)(large - small);

            var engine = PerMatch((t, q, _) =>
            {
                var compiled = q.Compiled;
                var variant = t.Root.Engine.PrepareVariant(compiled.Variants, compiled.Program.WrittenIdConstants, false);
                t.Root.Runtime.QueryMatches = null;
                t.Root.Engine.RunQuery(variant);
                return 0;
            });
            var count = PerMatch((t, q, _) => t.Root.Count(q));
            var each = PerMatch((t, q, x) =>
            {
                var total = 0L;
                t.Root.ForEachMatch(q, m =>
                {
                    total += m.Get(x);
                    return true;
                });
                return total;
            });
            var any = PerMatch((t, q, _) => t.Root.Any(q) ? 1 : 0);

            Assert.True(count <= engine + 16, $"Count allocates {count:0.#} bytes per match; the engine run {engine:0.#}.");
            Assert.True(each <= engine + 16, $"ForEachMatch allocates {each:0.#} bytes per match; the engine run {engine:0.#}.");
            Assert.True(any <= engine + 4, $"Any allocates {any:0.#} bytes per row; a full engine run {engine:0.#}.");
            Assert.NotEqual(0, sink);
        }

        /// <summary>
        /// A graph whose <c>num</c> relation holds <paramref name="rows"/> numbers, and a query over it.
        /// </summary>
        static (NodeTheory T, Query Query, Var<long> X) Numbers(int rows)
        {
            var t = new NodeTheory();
            Var<long> x = null!;
            var query = t.Graph.DefineQuery("nums", q =>
            {
                x = q.Var<long>("x");
                q.When(t.Num.Of(x));
            });
            var facts = new Fact[rows];
            for (var i = 0; i < rows; i++)
                facts[i] = t.Num.Of((long)i);

            t.Root.Assume(facts);
            return (t, query, x);
        }

        /// <summary>
        /// The bytes the second of two calls of <paramref name="action"/> allocates on this thread: the graph is
        /// serial, so the engine runs on this thread, and the first call fills the pools the second reuses.
        /// </summary>
        static long Allocated(Action action)
        {
            action();
            var before = GC.GetAllocatedBytesForCurrentThread();
            action();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        [Fact]
        public void QueriesAreRefusedInsideAWriteAndFromAPrimitive()
        {
            var (t, edge, edges, _, _) = Edges();
            t.Root.Assume(edge.Of(1L, 2L));
            t.Root.Write(w => Assert.Throws<InvalidOperationException>(() => t.Root.Count(edges)));

            Exception? fromPrimitive = null;
            t.Rules.DefineRule("query from a filter", r =>
            {
                var (x, y) = r.Vars<long, long>("x", "y");
                r.When(edge.Of(x, y));
                r.Where(x, _ =>
                {
                    fromPrimitive = Record.Exception(() => t.Root.Count(edges));
                    Record.Exception(() => t.Graph.DefineQuery("from a filter", q => q.When(t.Num.Of(1L))));
                    return false;
                });
            });
            t.Root.Run(t.Rules);

            Assert.IsType<InvalidOperationException>(fromPrimitive);
            Assert.Equal("Not allowed from a primitive, lattice, filter, cost function or scheduler", fromPrimitive!.Message);
            Assert.DoesNotContain(t.Graph.Queries, q => q.Name == "from a filter");
        }

        [Fact]
        public void QueriesOnAFrozenScopeRunFromEightThreads()
        {
            var t = new NodeTheory();
            var edge = t.Graph.DefineRelation<long, long>("edge");
            var from = t.Graph.DefineQuery("from", q =>
            {
                var (x, y) = q.Vars<long, long>("x", "y");
                q.When(edge.Of(x, y));
                q.Where(x, x => x % 2 == 0);
            });
            var any = t.Graph.DefineQuery("any", q => q.When(edge.Of(q.Var<long>("x"), 7L)));
            for (var i = 0L; i < 200; i++)
                t.Root.Assume(edge.Of(i, i % 13));

            t.Root.Freeze();
            var version = t.Root.Version;
            var counts = new long[8 * 25];
            var anys = new bool[counts.Length];
            var sums = new long[counts.Length];
            var threads = Support.DedicatedThreads.For(8, counts.Length, i =>
            {
                counts[i] = t.Root.Count(from);
                anys[i] = t.Root.Any(any);
                var sum = 0L;
                t.Root.ForEachMatch(from, m =>
                {
                    sum += m.Get((Var<long>)from.Variables[0]);
                    return true;
                });
                sums[i] = sum;
            });

            Assert.Equal(8, threads);
            Assert.All(counts, c => Assert.Equal(100, c));
            Assert.All(anys, Assert.True);
            Assert.All(sums, s => Assert.Equal(Enumerable.Range(0, 100).Sum(i => 2L * i), s));
            Assert.Equal(version, t.Root.Version);
            Assert.Equal(0, t.Root.Engine.Context.Context.ChildCount);
        }

        /// <summary>
        /// The engine's own allocation for running a query's rule to completion with a collector that keeps nothing.
        /// </summary>
        static long EngineOnly(NodeTheory t, Query query) => Allocated(() =>
        {
            var compiled = query.Compiled;
            var variant = t.Root.Engine.PrepareVariant(compiled.Variants, compiled.Program.WrittenIdConstants, false);
            t.Root.Runtime.QueryMatches = null;
            t.Root.Engine.RunQuery(variant);
        });

        /// <summary>
        /// Hot paths allocate nothing per row, per match or per probe: <c>Count</c> allocates per match no more than
        /// the engine run it wraps, within 16 bytes.
        /// </summary>
        [Fact]
        public void CountAllocatesNoMoreThanTheEnginePerMatch()
        {
            const int small = 1_000;
            const int large = 21_000;
            var (a, qa, _) = Numbers(small);
            var (b, qb, _) = Numbers(large);

            var count = (Allocated(() => b.Root.Count(qb)) - Allocated(() => a.Root.Count(qa))) / (double)(large - small);
            var engine = (EngineOnly(b, qb) - EngineOnly(a, qa)) / (double)(large - small);

            Assert.True(count <= engine + 16, $"Count allocates {count:0.#} bytes per match; the engine run allocates {engine:0.#}.");
        }

        /// <summary>
        /// As <see cref="CountAllocatesNoMoreThanTheEnginePerMatch"/>, for ForEachMatch with a callback that reads each
        /// match.
        /// </summary>
        [Fact]
        public void ForEachMatchAllocatesNoMoreThanTheEnginePerMatch()
        {
            const int small = 1_000;
            const int large = 21_000;
            var (a, qa, xa) = Numbers(small);
            var (b, qb, xb) = Numbers(large);
            long sink = 0;

            var each = (Allocated(() => b.Root.ForEachMatch(qb, m => { sink += m.Get(xb); return true; }))
                - Allocated(() => a.Root.ForEachMatch(qa, m => { sink += m.Get(xa); return true; }))) / (double)(large - small);
            var engine = (EngineOnly(b, qb) - EngineOnly(a, qa)) / (double)(large - small);

            Assert.True(each <= engine + 16, $"ForEachMatch allocates {each:0.#} bytes per match; the engine run allocates {engine:0.#}.");
            Assert.NotEqual(0, sink);
        }

        /// <summary>
        /// <c>Any</c> stops the engine at the first match; per row of the scanned table it allocates no more than an
        /// engine run to completion, within 4 bytes.
        /// </summary>
        [Fact]
        public void AnyAllocatesNoMoreThanAFullEngineRunPerRow()
        {
            const int small = 1_000;
            const int large = 21_000;
            var (a, qa, _) = Numbers(small);
            var (b, qb, _) = Numbers(large);

            var any = (Allocated(() => b.Root.Any(qb)) - Allocated(() => a.Root.Any(qa))) / (double)(large - small);
            var engine = (EngineOnly(b, qb) - EngineOnly(a, qa)) / (double)(large - small);

            Assert.True(any <= engine + 4, $"Any allocates {any:0.#} bytes per row; a full engine run allocates {engine:0.#}.");
        }

        /// <summary>
        /// <c>QueryMatch.Get</c> returns a class canonical in the queried scope, and a <c>ForEachMatch</c> callback may
        /// call the scope: after a union made from the callback, later matches still return canonical classes.
        /// </summary>
        [Fact]
        public void LaterMatchesAreCanonicalAfterTheCallbackWrites()
        {
            var t = new NodeTheory();
            Var<Node> n = null!;
            var lits = t.Graph.DefineQuery("lits", q =>
            {
                n = q.Var<Node>("n");
                q.When(Fact.Exists(t.Lit.Of(q.Var<long>("x"))), n.Is(t.Lit.Of(q.Var<long>("y"))));
            });
            var one = t.Root.Make(t.Lit.Of(1L));
            var two = t.Root.Make(t.Lit.Of(2L));
            var classes = new List<Node>();
            t.Root.ForEachMatch(lits, m =>
            {
                classes.Add(m.Get(n));
                if (classes.Count == 1)
                    t.Root.Union(one, two);

                return true;
            });

            foreach (var c in classes)
                Assert.Equal(t.Root.Find(c), c);
        }

    }

}
