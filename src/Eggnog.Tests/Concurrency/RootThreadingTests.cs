using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Concurrency
{

    /// <summary>
    /// Threads at the root: the root is one thread domain, so a call from a second thread while another holds it fails
    /// fast; a rule defined from another thread during a run joins the run's next iteration, while a table definition
    /// and a container type's registration throw as long as another thread uses the unfrozen root; user delegates the
    /// engine invokes (primitives, lattice merges, filters and cost functions, on the calling thread or on pool
    /// threads) may not call into a graph. A push brings the root up to date before it takes the graph's locks, so a
    /// merge function its catch-up runs holds none of them; a push and a pop wait for a definition or a registration
    /// on another thread that holds one, and are refused while a run holds the root. What another thread defines,
    /// disposes or removes while a level is open goes or comes back at its pop; a disposal that races a push is kept
    /// or brought back by where it lands; and a container type registration that races a push and its pop lands on one
    /// side of the level, or is refused as in use on another thread.
    /// </summary>
    [Collection(Relations.Tests.ThreadPoolProbeCollection.Name)]
    public sealed class RootThreadingTests
    {

        /// <summary>
        /// How long a test waits for another thread to reach a point or to finish.
        /// </summary>
        static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

        [Fact]
        public void TwoThreadsOnTheRootThrow()
        {
            using var run = new BlockingRun();
            run.Start();

            var root = run.Graph.Root;
            Assert.Contains("in use on another thread", Assert.Throws<InvalidOperationException>(() => root.Check(run.Seed.Of(1L))).Message);
            Assert.Throws<InvalidOperationException>(() => root.Assume(run.Seed.Of(2L)));
            Assert.Throws<InvalidOperationException>(() => root.Run(run.Rules));
            Assert.Throws<InvalidOperationException>(() => root.CreateExtractor());
            Assert.Equal("root", root.Path);

            var report = run.Finish();
            Assert.Equal(RunStopReason.Completed, report.StopReason);
            Assert.True(root.Check(run.Done.Of(1L)));
            Assert.False(root.Check(run.Seed.Of(2L)));
        }

        [Fact]
        public async Task ARuleDefinedFromAnotherThreadDuringARunJoinsTheNextIteration()
        {
            var t = new NodeTheory();
            var seen = t.Graph.DefineRelation<long>("seen");
            var started = new ManualResetEventSlim();
            var lateRan = new ManualResetEventSlim();
            var keepGoing = 1;
            t.Rules.DefineRule("tick", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Where(x, _ =>
                {
                    started.Set();
                    return Volatile.Read(ref keepGoing) == 1;
                });
                r.Then(t.Num.Of(Int64Primitives.Add.Of(x, 1L)));
            });
            t.Root.Assume(t.Num.Of(0L));

            var run = DedicatedThread.Run(() => t.Root.Run(Schedule.Saturate(t.Rules), new RunOptions { IterationLimit = 1_000_000 }));
            Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
            var late = await DedicatedThread.Run(() => t.Rules.DefineRule("late", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Where(x, _ =>
                {
                    lateRan.Set();
                    return true;
                });
                r.Then(seen.Of(x));
            }));
            Assert.True(lateRan.Wait(TimeSpan.FromSeconds(30)));
            Volatile.Write(ref keepGoing, 0);
            var report = await run;

            Assert.Equal(RunStopReason.Completed, report.StopReason);
            Assert.True(report.Rules[late].IterationsWithMatches > 0);
            Assert.True(t.Root.Check(seen.Of(0L)));
        }

        [Fact]
        public void ATableDefinedFromAnotherThreadDuringARunThrows()
        {
            using var run = new BlockingRun();
            run.Start();
            var e = Assert.Throws<InvalidOperationException>(() => run.Graph.DefineFunction<long, long>("late"));
            Assert.Contains("root", e.Message);
            var count = run.Graph.Tables.Count;
            run.Finish();
            Assert.Equal(count, run.Graph.Tables.Count);
            run.Graph.DefineFunction<long, long>("late");
        }

        /// <summary>
        /// A container type of classes registers only while no other thread uses the writable root, as a table does: its
        /// first registration, a type of classes or a type of values made to hold ids, takes the root's domain while the
        /// root is writable, so a pair type of classes, whose environment holds pairs of values, and a function sort
        /// throw while a run holds the root on another thread, and register once it is done. The run blocks in its
        /// filter until the test releases it, which it does whatever the test found.
        /// </summary>
        [Fact]
        public void AContainerTypeOfClassesRegisteredFromAnotherThreadDuringARunThrows()
        {
            var graph = new EGraph();
            graph.DefineSort<Node>("Math");
            graph.Values.RegisterPair<long, long>();
            var seed = graph.DefineRelation<long>("seed");
            var done = graph.DefineRelation<long>("done");
            var rules = graph.DefineRuleset("blocking");
            var started = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            rules.DefineRule("block once", r =>
            {
                var x = r.Var<long>("x");
                r.When(seed.Of(x));
                r.Where(x, _ =>
                {
                    started.Set();
                    release.Wait();
                    return true;
                });
                r.Then(done.Of(x));
            });
            graph.Root.Assume(seed.Of(1L));

            var run = DedicatedThread.Run(() => graph.Root.Run(rules));
            try
            {
                Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
                var pairs = Assert.Throws<InvalidOperationException>(() => graph.Values.RegisterPair<Node, Node>());
                Assert.Contains("in use on another thread", pairs.Message);
                var fns = Assert.Throws<InvalidOperationException>(() => graph.Values.RegisterFn<long, long>());
                Assert.Contains("in use on another thread", fns.Message);
            }
            finally
            {
                release.Set();
            }

            Assert.Equal(RunStopReason.Completed, run.GetAwaiter().GetResult().StopReason);
            var containers = graph.Engine.ContainerValues;
            Assert.False(containers.GetEnvironment<Relations.PairContainer>().HoldsIds);
            Assert.False(containers.TryGetEnvironment<Relations.FunctionContainer>(out _));
            Assert.False(containers.HasEqContainers);

            graph.Values.RegisterPair<Node, Node>();
            graph.Values.RegisterFn<long, long>();
            Assert.True(containers.GetEnvironment<Relations.PairContainer>().HoldsIds);
            Assert.True(containers.GetEnvironment<Relations.FunctionContainer>().HoldsIds);
            containers.CheckInvariants();
        }

        [Fact]
        public void APrimitiveThatCallsIntoTheGraphIsRefused()
        {
            var t = new NodeTheory();
            var refusals = new ConcurrentBag<Exception>();
            t.Rules.DefineRule("reentrant filter", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Where(x, _ =>
                {
                    refusals.Add(Assert.Throws<InvalidOperationException>(() => t.Root.Check(t.Num.Of(1L))));
                    refusals.Add(Assert.Throws<InvalidOperationException>(() => t.Graph.DefineRuleset("from a filter")));
                    return true;
                });
                r.Then(t.Num.Of(Compute.Of(x, v =>
                {
                    refusals.Add(Assert.Throws<InvalidOperationException>(() => t.Root.Assume(t.Num.Of(9L))));
                    refusals.Add(Assert.Throws<InvalidOperationException>(() => new EGraph()));
                    return v + 1;
                })));
            });
            t.Root.Assume(t.Num.Of(1L));

            t.Root.Run(t.Rules);

            Assert.Equal(4, refusals.Count);
            Assert.All(refusals, e => Assert.Equal("Not allowed from a primitive, lattice, filter, cost function or scheduler", e.Message));
            Assert.True(t.Root.Check(t.Num.Of(2L)));
            Assert.False(t.Root.Check(t.Num.Of(9L)));
        }

        [Fact]
        public void ALatticeMergeThatCallsIntoTheGraphIsRefused()
        {
            var t = new NodeTheory();
            var refusals = new ConcurrentBag<Exception>();
            var best = t.Graph.DefineFunction<string, long>("best", new ValueLattice<long>("reentrant max", (a, b) =>
            {
                refusals.Add(Assert.Throws<InvalidOperationException>(() => t.Root.Check(t.Num.Of(1L))));
                return Math.Max(a, b);
            }));
            t.Rules.DefineRule("write", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(best.Of("k").Is(x));
            });
            t.Root.Assume(best.Of("k").Is(1L), t.Num.Of(5L));

            t.Root.Run(t.Rules);

            Assert.NotEmpty(refusals);
            Assert.All(refusals, e => Assert.Equal("Not allowed from a primitive, lattice, filter, cost function or scheduler", e.Message));
            Assert.Equal(5L, t.Root.Get(best.Of("k")));
        }

        [Fact]
        public void ACostFunctionThatCallsIntoTheGraphIsRefused()
        {
            var t = new NodeTheory();
            var refusals = new ConcurrentBag<Exception>();
            var lit = t.Root.Make(t.Lit.Of(1L));
            var costs = CostModel.Default.With(t.Lit, node =>
            {
                refusals.Add(Assert.Throws<InvalidOperationException>(() => t.Root.Check(t.Num.Of(1L))));
                return 1;
            });

            Assert.Equal("(Lit 1)", t.Root.Extract(lit, costs).ToString());

            Assert.NotEmpty(refusals);
            Assert.All(refusals, e => Assert.Equal("Not allowed from a primitive, lattice, filter, cost function or scheduler", e.Message));
        }

        [Fact]
        public void DelegatesOnPoolThreadsAreRefusedToo()
        {
            var t = new NodeTheory(new EGraphOptions { DegreeOfParallelism = 4 });
            t.Graph.Engine.Database.ParallelRuleSetsOverride = true;
            var refusals = new ConcurrentBag<Exception>();
            var threads = new ConcurrentDictionary<int, bool>();
            var tagged = t.Graph.DefineRelation<long>("tagged");
            for (var i = 0; i < 8; i++)
            {
                t.Rules.DefineRule("slow " + i, r =>
                {
                    var x = r.Var<long>("x");
                    r.When(t.Num.Of(x));
                    r.Where(x, _ =>
                    {
                        threads[Environment.CurrentManagedThreadId] = Thread.CurrentThread.IsThreadPoolThread;
                        refusals.Add(Assert.Throws<InvalidOperationException>(() => t.Root.Check(t.Num.Of(1L))));

                        // Hold this rule until a second thread runs one. Under load the pool may otherwise run every
                        // rule inline on the calling thread, and the test would not observe a pool thread at all.
                        SpinWait.SpinUntil(() => threads.Count >= 2, TimeSpan.FromSeconds(10));
                        return true;
                    });
                    r.Then(tagged.Of(x));
                });
            }

            t.Root.Assume(t.Num.Of(1L));
            var caller = Environment.CurrentManagedThreadId;
            t.Root.Run(t.Rules);

            Assert.Equal(8, refusals.Count);
            Assert.All(refusals, e => Assert.Equal("Not allowed from a primitive, lattice, filter, cost function or scheduler", e.Message));
            Assert.Contains(threads, entry => entry.Key != caller && entry.Value);
            Assert.True(t.Root.Check(tagged.Of(1L)));
        }

        [Fact]
        public void LatticeMergesOnPoolThreadsAreRefusedToo()
        {
            // More than ParallelHeuristics.TableOpThreshold (20,000) writes into one lattice table in one merge: at a
            // degree of parallelism above 1 the table merges them on parallel tasks, so the lattice runs on pool
            // threads.
            const int count = 25_000;
            var t = new NodeTheory(new EGraphOptions { DegreeOfParallelism = 4 });
            var refusals = new ConcurrentDictionary<int, Exception?>();
            var poolThreads = new ConcurrentDictionary<int, bool>();
            var best = t.Graph.DefineFunction<long, long>("best", new ValueLattice<long>("reentrant max", (a, b) =>
            {
                var thread = Environment.CurrentManagedThreadId;
                if (refusals.ContainsKey(thread) == false)
                {
                    refusals[thread] = Record.Exception(() => t.Root.Check(t.Num.Of(1L)));
                    poolThreads[thread] = Thread.CurrentThread.IsThreadPoolThread;

                    // Hold this shard until a second thread merges one. Under load the pool may otherwise leave every
                    // shard to the calling thread, and the test would not observe a pool thread at all.
                    SpinWait.SpinUntil(() => poolThreads.Count >= 2, TimeSpan.FromSeconds(10));
                }

                return Math.Max(a, b);
            }));
            t.Rules.DefineRule("raise", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(best.Of(x).Is(x));
            });
            var facts = new Fact[2 * count];
            for (var i = 0; i < count; i++)
            {
                facts[2 * i] = t.Num.Of(i);
                facts[2 * i + 1] = best.Of((long)i).Is(-1L);
            }

            t.Root.Assume(facts);
            var caller = Environment.CurrentManagedThreadId;
            t.Root.Run(t.Rules);

            Assert.NotEmpty(refusals);
            Assert.All(refusals.Values, e => Assert.Equal("Not allowed from a primitive, lattice, filter, cost function or scheduler", Assert.IsType<InvalidOperationException>(e).Message));
            Assert.Contains(poolThreads, entry => entry.Key != caller && entry.Value);
            Assert.Equal(count - 1L, t.Root.Get(best.Of(count - 1L)));
            Assert.False(t.Root.IsFaulted);
        }

        [Fact]
        public async Task ACostFunctionOnAPoolThreadIsRefusedToo()
        {
            var t = new NodeTheory(new EGraphOptions { DegreeOfParallelism = 4 });
            var refusals = new ConcurrentBag<Exception?>();
            var onPool = new ConcurrentBag<bool>();
            var lit = t.Root.Make(t.Lit.Of(1L));
            var costs = CostModel.Default.With(t.Lit, node =>
            {
                onPool.Add(Thread.CurrentThread.IsThreadPoolThread);
                refusals.Add(Record.Exception(() => t.Root.Check(t.Num.Of(1L))));
                return 1;
            });

            var text = await Task.Run(() => t.Root.Extract(lit, costs).ToString());

            Assert.Equal("(Lit 1)", text);
            Assert.NotEmpty(refusals);
            Assert.All(onPool, Assert.True);
            Assert.All(refusals, e => Assert.Equal("Not allowed from a primitive, lattice, filter, cost function or scheduler", Assert.IsType<InvalidOperationException>(e).Message));
        }

        /// <summary>
        /// A push merges the writes left staged at the root before it takes the graph's definition lock and the value
        /// store's lock, so a merge function that its catch-up runs holds neither: a thread the merge starts and waits
        /// for defines a ruleset and registers a value type, and finishes. Both land before the level's capture, so its
        /// pop keeps them, as it keeps the merged value. A row staged on the root's engine and not flushed, whose key
        /// has another output, makes the catch-up run the merge.
        /// </summary>
        [Fact]
        public void APushsMergeFunctionDoesNotHoldTheLibraryLocks()
        {
            var t = new NodeTheory();
            var merges = 0;
            var joined = false;
            Exception? helperFailure = null;
            var acc = t.Graph.DefineFunction<long, long>("acc", FunctionMerge.Of<long>("sum", (a, b) =>
            {
                if (Interlocked.Increment(ref merges) == 1)
                {
                    var helper = new Thread(() =>
                    {
                        try
                        {
                            t.Graph.DefineRuleset("from a merge");
                            t.Graph.Values.Register<Opaque>("Opaque");
                        }
                        catch (Exception e)
                        {
                            helperFailure = e;
                        }
                    });
                    helper.Start();
                    joined = helper.Join(TimeSpan.FromSeconds(30));
                }

                return a + b;
            }));
            t.Root.Assume(acc.Of(1L).Is(10L));
            StagedRow.Stage(t.Root, acc, 1L, 20L);

            t.Graph.Push();

            Assert.Equal(1, Volatile.Read(ref merges));
            Assert.True(joined, "the merge's thread did not finish: the push held a lock it waited for");
            Assert.Null(helperFailure);
            Assert.Contains(t.Graph.Rulesets, ruleset => ruleset.Name == "from a merge");
            Assert.True(t.Graph.Values.TryGetType<Opaque>(out _));
            Assert.Equal(30L, t.Root.Get(acc.Of(1L)));

            t.Graph.Pop();

            Assert.Contains(t.Graph.Rulesets, ruleset => ruleset.Name == "from a merge");
            Assert.True(t.Graph.Values.TryGetType<Opaque>(out _));
            Assert.Equal(30L, t.Root.Get(acc.Of(1L)));
            Assert.Equal(1, Volatile.Read(ref merges));
        }

        /// <summary>
        /// Definitions another thread makes while a push level is open land inside the level, so its pop takes them
        /// away: a relation, a ruleset and a query defined on the other thread once the push has returned, and a row
        /// written there, are refused after the pop with the messages that name them and the popped level, and their
        /// names are free again.
        /// </summary>
        [Fact]
        public void ADefinitionFromAnotherThreadWhileALevelIsOpenGoesAtItsPop()
        {
            var t = new NodeTheory();
            var pushed = new ManualResetEventSlim();
            var errors = new ConcurrentQueue<Exception>();
            Relation<long>? seen = null;
            Ruleset? late = null;
            Query? found = null;
            var definer = new Thread(() =>
            {
                try
                {
                    if (pushed.Wait(Patience) == false)
                        throw new TimeoutException("The push did not return.");

                    var relation = t.Graph.DefineRelation<long>("seen");
                    late = t.Graph.DefineRuleset("late");
                    found = t.Graph.DefineQuery("found", q => q.When(relation.Of(q.Var<long>("x"))));
                    t.Root.Assume(relation.Of(1L));
                    seen = relation;
                }
                catch (Exception e)
                {
                    errors.Enqueue(e);
                }
            })
            { IsBackground = true };
            definer.Start();

            t.Graph.Push();
            pushed.Set();
            Assert.True(definer.Join(Patience));
            Assert.Empty(errors);
            Assert.Equal(1, t.Root.Count(found!));
            t.Graph.Pop();

            const string TablePopped = "Table 'seen' was defined inside a push level that has been popped.";
            const string RulesetPopped = "Ruleset 'late' was defined inside a push level that has been popped.";
            const string QueryPopped = "Query 'found' is not defined: it was defined inside a push level that has been popped.";
            Assert.Equal(Refused(TablePopped, "table"), Assert.Throws<ArgumentException>(() => t.Root.CountRows(seen!)).Message);
            Assert.Equal(Refused(RulesetPopped, "schedule"), Assert.Throws<ArgumentException>(() => t.Root.Run(late!)).Message);
            Assert.True(found!.IsDisposed);
            Assert.Equal(Refused(QueryPopped, "query"), Assert.Throws<ArgumentException>(() => t.Root.Count(found)).Message);

            var again = t.Graph.DefineRelation<long>("seen");
            t.Graph.DefineRuleset("late");
            var foundAgain = t.Graph.DefineQuery("found", q => q.When(again.Of(q.Var<long>("x"))));
            Assert.Equal(0, t.Root.CountRows(again));
            Assert.Equal(0, t.Root.Count(foundAgain));
        }

        /// <summary>
        /// A disposal on another thread that races a push is kept or brought back, by where it lands: disposed before
        /// the push's capture of the queries, the query stays disposed after the pop, its engine rule freed and not in
        /// the copy the push saved; disposed after it, inside the level, the pop brings back the query and its rule.
        /// Each of the rounds races the push of a graph of its own with the disposal of its query, after both threads
        /// meet: the push a little later in each of the first rounds, the disposal a little later in each of the rest,
        /// so the disposals land before the push, during it and after it, inside the level. Either way the query
        /// reports itself disposed exactly when it is refused, its rule is freed at most once, so it keeps it when it
        /// comes back and a query defined after the pop keeps its own through the next drain, and the root's invariants
        /// hold.
        /// </summary>
        [Fact]
        public void ADisposalFromAnotherThreadRacingAPushIsBroughtBackOrKept()
        {
            const int Rounds = 100;
            const int Lead = 20;
            var graphs = new NodeTheory[Rounds];
            var queries = new Query[Rounds];
            var variants = new LoweredRule[Rounds];
            for (var r = 0; r < Rounds; r++)
            {
                var t = new NodeTheory();
                t.Root.Assume(t.Num.Of(1L));
                graphs[r] = t;
                queries[r] = t.Graph.DefineQuery("nums", q => q.When(t.Num.Of(q.Var<long>("x"))));
                variants[r] = queries[r].Compiled.Variants.Default!;
            }

            var pushes = new Exception?[Rounds];
            using var meet = new Barrier(2);
            DedicatedThreads.For(2, 2 * Rounds, i =>
            {
                var r = i / 2;
                if (meet.SignalAndWait(Patience) == false)
                    throw new TimeoutException("The threads did not meet.");

                if (i % 2 == 0)
                {
                    Thread.SpinWait(Math.Max(0, Lead - r) * 20);
                    pushes[r] = Record.Exception(() => graphs[r].Graph.Push());
                }
                else
                {
                    Thread.SpinWait(Math.Max(0, r - Lead) * 15);
                    queries[r].Dispose();
                }
            });

            Assert.All(pushes, Assert.Null);
            for (var r = 0; r < Rounds; r++)
            {
                var t = graphs[r];
                var query = queries[r];
                var variant = variants[r];
                Assert.True(query.IsDisposed);
                t.Graph.Pop();

                var back = query.IsDisposed == false;
                if (back)
                {
                    Assert.False(query.Compiled.IsFreed);
                    Assert.Same(variant, query.Compiled.Variants.Default);
                    Assert.NotNull(t.Graph.Engine.GetRuleInfo(variant.Id));
                    Assert.Contains(query, t.Graph.Queries);
                    Assert.Equal(1, t.Root.Count(query));
                }
                else
                {
                    Assert.True(query.Compiled.IsFreed);
                    Assert.Null(query.Compiled.Variants.Default);
                    Assert.Throws<ArgumentException>(() => t.Graph.Engine.GetRuleInfo(variant.Id));
                    Assert.DoesNotContain(query, t.Graph.Queries);
                    Assert.Throws<ObjectDisposedException>(() => t.Root.Count(query));
                }

                // The query defined after the pop may take the freed rule's id; its count drains the queue.
                var later = t.Graph.DefineQuery("later", q => q.When(t.Num.Of(q.Var<long>("x"))));
                var laterVariant = later.Compiled.Variants.Default!;
                Assert.Equal(1, t.Root.Count(later));
                Assert.Empty(t.Graph.DeferredFrees);
                Assert.Same(laterVariant, later.Compiled.Variants.Default);
                Assert.NotNull(t.Graph.Engine.GetRuleInfo(laterVariant.Id));
                Assert.Equal(back, query.IsDisposed == false);
                if (back)
                {
                    Assert.Same(variant, query.Compiled.Variants.Default);
                    Assert.NotNull(t.Graph.Engine.GetRuleInfo(variant.Id));
                    Assert.Equal(1, t.Root.Count(query));
                }

                t.Root.Engine.Context.CheckInvariants();
            }
        }

        /// <summary>
        /// A push and a pop wait for a definition another thread is making under the graph's definition lock, and take
        /// the lock after it: the definition of a global rule whose constant's <c>GetHashCode</c>, which the definition
        /// calls under the lock while it interns the constant, waits on a gate. The rule defined while a push waits
        /// lands before the level's capture, so the pop keeps it, and it runs; the one defined while the level is open
        /// and its pop waits lands inside the level, and the pop takes it from its ruleset's rules.
        /// </summary>
        [Fact]
        public void PushAndPopWaitForADefinitionOnAnotherThread()
        {
            var t = new NodeTheory();
            t.Graph.Values.Register<HashProbe>("HashProbe");
            var probes = t.Graph.DefineRelation<HashProbe>("probes");

            var kept = DefineWhile(t, probes, 1, () => t.Graph.Push(), 0);
            Assert.Equal(1, t.Root.CurrentLevel?.Depth);
            Assert.Equal(new[] { kept }, t.Rules.Rules);
            t.Graph.Pop();
            Assert.Equal(new[] { kept }, t.Rules.Rules);

            t.Graph.Push();
            var dropped = DefineWhile(t, probes, 2, () => t.Graph.Pop(), 1);
            Assert.Null(t.Root.CurrentLevel);
            Assert.NotSame(kept, dropped);
            Assert.Equal(new[] { kept }, t.Rules.Rules);

            t.Root.Assume(probes.Of(new HashProbe(1)));
            t.Root.Run(t.Rules);
            Assert.True(t.Root.Check(t.Num.Of(1L)));
            Assert.False(t.Root.Check(t.Num.Of(2L)));
        }

        /// <summary>
        /// A push and a pop wait for another thread that holds the value store's lock, which every registration takes,
        /// and take it after: a type that thread registers under the lock while a push waits lands before the level's
        /// capture and stays after the pop; one it registers under the lock while the level is open and its pop waits
        /// lands inside the level and goes at the pop, its handle refused with the message that names it and the popped
        /// level.
        /// </summary>
        [Fact]
        public void PushAndPopWaitForAThreadThatHoldsTheValueStoresLock()
        {
            var t = new NodeTheory();

            var opaque = RegisterWhile(t, () => t.Graph.Values.Register<Opaque>("Opaque"), () => t.Graph.Push(), 0);
            Assert.Equal(1, t.Root.CurrentLevel?.Depth);
            t.Graph.Pop();
            Assert.True(t.Graph.Values.Holds(opaque));
            Assert.Equal(0, opaque.Compare(new Opaque(1), new Opaque(1)));
            var held = t.Graph.DefineRelation<Opaque>("held");
            t.Root.Assume(held.Of(new Opaque(1)));
            Assert.True(t.Root.Check(held.Of(new Opaque(1))));

            t.Graph.Push();
            var point = RegisterWhile(t, () => t.Graph.Values.Register<Point>("Point"), () => t.Graph.Pop(), 1);
            Assert.Null(t.Root.CurrentLevel);
            Assert.False(t.Graph.Values.TryGetType<Point>(out _));
            Assert.True(t.Graph.Values.Holds(opaque));
            var popped = "Column type Point was registered inside a push level that has been popped.";
            Assert.Equal(popped, Assert.Throws<InvalidOperationException>(() => point.Format(new Point(1, 2))).Message);
            Assert.Equal(popped, Assert.Throws<InvalidOperationException>(() => point.Compare(new Point(1, 2), new Point(1, 2))).Message);
        }

        /// <summary>
        /// A push from another thread while a run holds the root is refused as in use on another thread, as a pop is,
        /// and changes nothing: the level open before the run stays the only one, the run completes inside it, and its
        /// pop takes the run's writes away.
        /// </summary>
        [Fact]
        public void PushFromAnotherThreadDuringARunIsRefused()
        {
            using var run = new BlockingRun();
            run.Graph.Push();
            run.Start();

            var push = Assert.Throws<InvalidOperationException>(() => run.Graph.Push());
            Assert.Contains("in use on another thread", push.Message);
            var pop = Assert.Throws<InvalidOperationException>(() => run.Graph.Pop());
            Assert.Contains("in use on another thread", pop.Message);
            Assert.Equal(1, run.Graph.Root.CurrentLevel?.Depth);

            // Finish waits for the run without a bound: on a thread of its own, a run that never ends fails the test.
            var finished = DedicatedThread.Run(run.Finish);
            Assert.True(finished.Wait(Patience));
            Assert.Equal(RunStopReason.Completed, finished.Result.StopReason);
            Assert.Equal(1, run.Graph.Root.CurrentLevel?.Depth);
            Assert.True(run.Graph.Root.Check(run.Done.Of(1L)));
            run.Graph.Pop();
            Assert.Null(run.Graph.Root.CurrentLevel);
            Assert.False(run.Graph.Root.Check(run.Done.Of(1L)));
            Assert.True(run.Graph.Root.Check(run.Seed.Of(1L)));
        }

        /// <summary>
        /// A scheduler another thread removes while a push level is open comes back at the pop with its state of the
        /// push, though a run inside the level drained the frees its removal queued: it is not removed, and its next
        /// step offers the match it left waiting at the push.
        /// </summary>
        [Fact]
        public void ARemovalFromAnotherThreadInsideALevelComesBackAtItsPop()
        {
            var t = new NodeTheory();
            t.Rules.DefineRule("tag", r =>
            {
                var x = r.Var<long>("x");
                r.When(t.Num.Of(x));
                r.Then(t.Tag.Of(t.Lit.Of(x)));
            });
            t.Root.Assume(t.Num.Of(1L), t.Num.Of(2L));
            var first = new FirstNScheduler(1);
            var scheduler = t.Graph.AddScheduler(first);
            t.Root.Run(Schedule.RunWith(scheduler, t.Rules));
            Assert.Equal(1, t.Root.CountRows(t.Tag));

            t.Graph.Push();
            var removal = DedicatedThread.Run(() => t.Graph.RemoveScheduler(scheduler));
            Assert.True(removal.Wait(Patience));
            Assert.True(removal.Result);
            Assert.True(scheduler.IsRemoved);
            Assert.NotEmpty(t.Graph.DeferredFrees);
            t.Root.Run(t.Rules);
            Assert.Empty(t.Graph.DeferredFrees);
            Assert.Equal(2, t.Root.CountRows(t.Tag));
            t.Graph.Pop();

            Assert.False(scheduler.IsRemoved);
            Assert.Equal(1, t.Root.CountRows(t.Tag));
            t.Root.Run(Schedule.RunWith(scheduler, t.Rules));
            Assert.Equal(new[] { 2, 1 }, first.Offered);
            Assert.Equal(2, t.Root.CountRows(t.Tag));
            Assert.True(t.Graph.RemoveScheduler(scheduler));
        }

        /// <summary>
        /// Container type registrations on one thread race a push and its pop on another, each round on a graph of its
        /// own, after both threads meet. In the first half of the rounds they race the push: the push a little later in
        /// each of the first rounds and the registrations a little later in each of the rest, the pop a moment after
        /// the push. In the second half they start once the push has returned, and the pop waits until some of them are
        /// done, none in one round, one in the next, and so on to all but one, so it races the one after. Each
        /// registration is the first of its kind or the first of its kind that holds classes, but the last, which is of
        /// the first's kind. A registration lands before the push's capture and stays; inside the level and goes at the
        /// pop; or after the pop, over the types and the environments the pop leaves. One that needs the root's domain
        /// while the push or the pop holds it throws as in use on another thread and registers nothing, as the push or
        /// the pop does while a registration holds it. At the end every type a registration returned that no pop took
        /// holds the environment of its kind the graph holds then, which holds classes when the type does, and the
        /// element types the graph returns then; every one a pop took is refused with the message that names it and the
        /// popped level; and the containers' and the root's invariants hold.
        /// </summary>
        [Fact]
        public void AContainerRegistrationRacingAPushAndAPopKeepsTheEnvironmentOfTheGraphOrGoesWithTheLevel()
        {
            const int Rounds = 100;
            const int Lead = 20;
            var graphs = new NodeTheory[Rounds];
            var registrations = new (Func<ColumnType> Register, Type ClrType, object Sample, Func<Relations.ContainerEnvBase?> Environment)[Rounds][];
            for (var r = 0; r < Rounds; r++)
            {
                var t = new NodeTheory();
                var a = t.Root.Make(t.A.Of());
                var containers = t.Graph.Engine.ContainerValues;
                graphs[r] = t;
                registrations[r] =
                [
                    (() => t.Graph.Values.RegisterVec<long>(), typeof(Vec<long>), Vec.Of([1L]), () => EnvironmentOf<Relations.VecContainer>(containers)),
                    (() => t.Graph.Values.RegisterPair<Node, long>(), typeof(Pair<Node, long>), new Pair<Node, long>(a, 1L), () => EnvironmentOf<Relations.PairContainer>(containers)),
                    (() => t.Graph.Values.RegisterSet<Node>(), typeof(Set<Node>), Set.Of([a]), () => EnvironmentOf<Relations.SetContainer>(containers)),
                    (() => t.Graph.Values.RegisterMap<long, Node>(), typeof(Map<long, Node>), Map.Of((1L, a)), () => EnvironmentOf<Relations.MapContainer>(containers)),
                    (() => t.Graph.Values.RegisterMultiSet<long>(), typeof(MultiSet<long>), MultiSet.Of([1L]), () => EnvironmentOf<Relations.MultiSetContainer>(containers)),
                    (() => t.Graph.Values.RegisterVec<string>(), typeof(Vec<string>), Vec.Of(["x"]), () => EnvironmentOf<Relations.VecContainer>(containers)),
                ];
            }

            var pushes = new Exception?[Rounds];
            var pops = new Exception?[Rounds];
            var types = new ColumnType?[Rounds][];
            var refusals = new Exception?[Rounds][];
            var pushReturned = new int[Rounds];
            var progress = new int[Rounds];
            using var meet = new Barrier(2);
            DedicatedThreads.For(2, 2 * Rounds, i =>
            {
                var r = i / 2;
                if (meet.SignalAndWait(Patience) == false)
                    throw new TimeoutException("The threads did not meet.");

                var t = graphs[r];
                var racesThePop = r >= Rounds / 2;
                var count = registrations[r].Length;
                if (i % 2 == 0)
                {
                    if (racesThePop == false)
                        Thread.SpinWait(Math.Max(0, Lead - r) * 50);

                    pushes[r] = Record.Exception(() => t.Graph.Push());
                    Volatile.Write(ref pushReturned[r], 1);
                    if (racesThePop == false)
                        Thread.SpinWait(500);
                    else if (SpinWait.SpinUntil(() => Volatile.Read(ref progress[r]) >= r % count, Patience) == false)
                        throw new TimeoutException("The registrations did not go on.");

                    if (pushes[r] is null)
                        pops[r] = Record.Exception(() => t.Graph.Pop());

                    return;
                }

                if (racesThePop == false)
                    Thread.SpinWait(Math.Max(0, r - Lead) * 40);
                else if (SpinWait.SpinUntil(() => Volatile.Read(ref pushReturned[r]) != 0, Patience) == false)
                    throw new TimeoutException("The push did not return.");

                var registered = new ColumnType?[count];
                var refused = new Exception?[count];
                for (var k = 0; k < count; k++)
                {
                    try
                    {
                        registered[k] = registrations[r][k].Register();
                    }
                    catch (Exception e)
                    {
                        refused[k] = e;
                    }

                    Volatile.Write(ref progress[r], k + 1);
                }

                types[r] = registered;
                refusals[r] = refused;
            });

            for (var r = 0; r < Rounds; r++)
            {
                var t = graphs[r];
                foreach (var refusal in new[] { pushes[r], pops[r] })
                    if (refusal is not null)
                        Assert.Contains("in use on another thread", Assert.IsType<InvalidOperationException>(refusal).Message);

                // A pop refused leaves the level open; it goes now, with what landed inside it.
                if (pops[r] is not null)
                    t.Graph.Pop();

                Assert.Null(t.Root.CurrentLevel);
                for (var k = 0; k < registrations[r].Length; k++)
                {
                    var (_, clrType, sample, environment) = registrations[r][k];
                    var type = types[r][k];
                    if (type is null)
                    {
                        var refusal = Assert.IsType<InvalidOperationException>(refusals[r][k]);
                        Assert.Contains("in use on another thread", refusal.Message);
                        Assert.False(t.Graph.Values.TryGetType(clrType, out _));
                        continue;
                    }

                    Assert.Null(refusals[r][k]);
                    if (type.Level is { IsPopped: true })
                    {
                        Assert.False(t.Graph.Values.Holds(type));
                        var popped = $"Column type {type.Name} was registered inside a push level that has been popped.";
                        Assert.Equal(popped, Assert.Throws<InvalidOperationException>(() => type.Format(sample)).Message);
                        continue;
                    }

                    Assert.Null(type.Level);
                    Assert.True(t.Graph.Values.Holds(type));
                    var container = (IContainerColumnType)type;
                    var current = environment();
                    Assert.NotNull(current);
                    Assert.Same(current, container.Environment);
                    if (type.InvolvesClasses)
                        Assert.True(current.HoldsIds);

                    Assert.All(container.ElementTypes, element => Assert.Same(t.Graph.Values.TypeOf(element.ClrType), element));
                }

                t.Graph.Engine.ContainerValues.CheckInvariants();
                Assert.False(t.Root.Check(t.Num.Of(1L)));
                t.Root.Engine.Context.CheckInvariants();
            }
        }

        /// <summary>
        /// Defines a global rule of the theory's ruleset on another thread, over a constant whose <c>GetHashCode</c>
        /// waits on a gate the first time the definition calls it under the graph's definition lock, and runs a push or
        /// a pop while the definition holds the lock (<see cref="CallWhileHeld"/>).
        /// </summary>
        /// <param name="t">The theory.</param>
        /// <param name="probes">The relation the rule's body reads the constant from.</param>
        /// <param name="key">The constant's key, and the number the rule writes.</param>
        /// <param name="call">The push or the pop.</param>
        /// <param name="depth">The root's depth while the call waits.</param>
        /// <returns>The rule.</returns>
        static Rule DefineWhile(NodeTheory t, Relation<HashProbe> probes, int key, Action call, int depth)
        {
            var hashing = new ManualResetEventSlim();
            var gate = new ManualResetEventSlim();
            var once = 0;
            var probe = new HashProbe(key, () =>
            {
                if (Monitor.IsEntered(t.Graph.DefinitionLock) && Interlocked.Exchange(ref once, 1) == 0)
                {
                    hashing.Set();
                    gate.Wait(Patience);
                }
            });
            var definition = DedicatedThread.Run(() => t.Rules.DefineRule("probe " + key, r =>
            {
                r.When(probes.Of(probe));
                r.Then(t.Num.Of((long)key));
            }));
            CallWhileHeld(t, hashing, gate, call, depth);
            Assert.True(definition.Wait(Patience));
            return definition.Result;
        }

        /// <summary>
        /// Registers a type on another thread that holds the value store's lock from before the gate opens to after the
        /// registration, and runs a push or a pop while it holds the lock (<see cref="CallWhileHeld"/>).
        /// </summary>
        /// <typeparam name="T">The type's CLR type.</typeparam>
        /// <param name="t">The theory.</param>
        /// <param name="register">The registration.</param>
        /// <param name="call">The push or the pop.</param>
        /// <param name="depth">The root's depth while the call waits.</param>
        /// <returns>The column type.</returns>
        static ColumnType<T> RegisterWhile<T>(NodeTheory t, Func<ColumnType<T>> register, Action call, int depth)
        {
            var held = new ManualResetEventSlim();
            var gate = new ManualResetEventSlim();
            var registration = DedicatedThread.Run(() =>
            {
                lock (t.Graph.Values.DefinitionSync)
                {
                    held.Set();
                    gate.Wait(Patience);
                    return register();
                }
            });
            CallWhileHeld(t, held, gate, call, depth);
            Assert.True(registration.Wait(Patience));
            return registration.Result;
        }

        /// <summary>
        /// Runs a push or a pop on a thread of its own once another thread holds a lock the call takes, which that
        /// thread keeps until a gate opens: asserts that the call waits, the root's depth unchanged, then opens the
        /// gate, whatever it found, and asserts that the call finishes without a failure.
        /// </summary>
        /// <param name="t">The theory.</param>
        /// <param name="held">Set once the other thread holds the lock.</param>
        /// <param name="gate">The gate the other thread waits on while it holds the lock.</param>
        /// <param name="call">The push or the pop.</param>
        /// <param name="depth">The root's depth while the call waits.</param>
        static void CallWhileHeld(NodeTheory t, ManualResetEventSlim held, ManualResetEventSlim gate, Action call, int depth)
        {
            Exception? failure = null;
            var caller = new Thread(() =>
            {
                try
                {
                    call();
                }
                catch (Exception e)
                {
                    failure = e;
                }
            })
            { IsBackground = true };
            try
            {
                Assert.True(held.Wait(Patience), "the other thread did not take the lock");
                caller.Start();
                Assert.True(SpinWait.SpinUntil(() => Waits(caller) || caller.IsAlive == false, Patience));
                Assert.True(caller.IsAlive, "the call did not wait for the lock");
                Assert.Equal(depth, t.Root.CurrentLevel?.Depth ?? 0);
            }
            finally
            {
                gate.Set();
            }

            Assert.True(caller.Join(Patience));
            Assert.Null(failure);
        }

        /// <summary>
        /// Gets the engine's environment of a container kind, if it is registered.
        /// </summary>
        /// <typeparam name="TContainer">The container kind.</typeparam>
        /// <param name="containers">The engine's containers.</param>
        /// <returns>The environment; <c>null</c> when none is registered.</returns>
        static Relations.ContainerEnvBase? EnvironmentOf<TContainer>(Relations.ContainerValues containers)
            where TContainer : struct, Relations.IContainerValue<TContainer> =>
            containers.TryGetEnvironment<TContainer>(out var env) ? env : null;

        /// <summary>
        /// The message of an <see cref="ArgumentException"/> of <paramref name="message"/> for a parameter.
        /// </summary>
        /// <param name="message">The exception's own message.</param>
        /// <param name="parameter">The parameter's name.</param>
        /// <returns>The message with the parameter's name.</returns>
        static string Refused(string message, string parameter) => new ArgumentException(message, parameter).Message;

        /// <summary>
        /// Gets whether a thread waits: blocked on a lock, or in a wait, a sleep or a join.
        /// </summary>
        /// <param name="thread">The thread.</param>
        /// <returns>Whether it waits.</returns>
        static bool Waits(Thread thread) => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0;

    }

}
