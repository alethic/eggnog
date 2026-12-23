using System;
using System.Threading;
using System.Threading.Tasks;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Rules
{

    /// <summary>
    /// Class constants in rules and queries. A constant that loses a union is matched in its canonical form wherever
    /// the rule runs, the engine canonicalizing it in every context. Two constants equated in a body are compared where
    /// the rule runs: at definition when that scope can be read then, and at run time otherwise. A constant that
    /// changes forces a full run, so watermarks never hide its new matches. A constant a popped push level returned is
    /// held, by a rule local to the root after the pop or to a child after the pops and a freeze, when its class was
    /// made before the push, and refused otherwise.
    /// </summary>
    public sealed class IdConstantTests
    {

        /// <summary>
        /// The refusal of a class made inside a popped level, after its id.
        /// </summary>
        const string Popped = "was made inside a push level that has been popped, which gives its id out again";

        [Fact]
        public void ARuleWithAClassConstantMatchesTheClassAfterTheConstantLosesAUnion()
        {
            var t = new NodeTheory();
            var link = t.Graph.DefineRelation<Node, long>("link");
            var hit = t.Graph.DefineRelation<long>("hit");
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Rules.DefineRule("watch b", r =>
            {
                var n = r.Var<long>("n");
                r.When(link.Of(b, n));
                r.Then(hit.Of(n));
            });
            t.Root.Assume(link.Of(a, 3L), link.Of(b, 1L));
            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.True(t.Root.Check(hit.Of(1L)));
            Assert.False(t.Root.Check(hit.Of(3L)));

            Assert.True(t.Root.Union(a, b));
            Assert.Equal(a.Id, t.Root.Find(b).Id);
            t.Root.Assume(link.Of(a, 2L));
            t.Root.Run(Schedule.Saturate(t.Rules));

            Assert.True(t.Root.Check(hit.Of(2L)));
            Assert.True(t.Root.Check(hit.Of(3L)));
        }

        [Fact]
        public void AnActionWritingSuchAConstantWritesTheCanonicalCell()
        {
            var t = new NodeTheory();
            var trigger = t.Graph.DefineRelation<long>("trigger");
            var mark = t.Graph.DefineRelation<Node>("mark");
            var both = t.Graph.DefineRelation<Node>("both");
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Rules.DefineRule("mark b", r =>
            {
                var n = r.Var<long>("n");
                r.When(trigger.Of(n));
                r.Then(mark.Of(b));
            });
            t.Rules.DefineRule("both", r =>
            {
                var x = r.Var<Node>("x");
                r.When(mark.Of(x), t.Tag.Of(x));
                r.Then(both.Of(x));
            });
            t.Root.Assume(t.Tag.Of(a));
            t.Root.Union(a, b);
            Assert.Equal(a.Id, t.Root.Find(b).Id);
            t.Root.Assume(trigger.Of(5L));

            t.Root.Run(Schedule.Saturate(t.Rules));

            Assert.True(t.Root.Check(mark.Of(a)));
            Assert.True(t.Root.Check(both.Of(a)));
        }

        /// <summary>
        /// <c>c1.Is(c2)</c> of class constants is evaluated when the rule is defined, and dropped when true: two class
        /// constants already in one class are equal, so the rule compiles and matches.
        /// </summary>
        [Fact]
        public void ClassConstantsAlreadyEqualAtDefinitionMatch()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Union(a, b);
            t.Root.Assume(t.Tag.Of(a));
            t.Rules.DefineRule("both constants", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.Is(a), x.Is(b));
                r.Then(t.Num.Of(1L));
            });
            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.True(t.Root.Check(t.Num.Of(1L)));
        }

        /// <summary>
        /// The variable-free form of the same: <c>a.Is(b)</c> of two class constants that are equal now.
        /// </summary>
        [Fact]
        public void TwoEqualClassConstantsEquatedDirectlyAreDropped()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Union(a, b);
            t.Rules.DefineRule("equal constants", r =>
            {
                r.When(((Term<Node>)a).Is(b));
                r.Then(t.Num.Of(2L));
            });
            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.True(t.Root.Check(t.Num.Of(2L)));
        }

        /// <summary>
        /// A class constant in a <c>NotEqual</c> step that lost a union is compared canonically.
        /// </summary>
        [Fact]
        public void AClassConstantInANotEqualIsCanonical()
        {
            var t = new NodeTheory();
            var other = t.Graph.DefineRelation<Node>("other");
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Assume(t.Tag.Of(a));
            t.Root.Union(a, b);
            Assert.Equal(a.Id, t.Root.Find(b).Id);
            t.Rules.DefineRule("not b", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.IsNot(b));
                r.Then(other.Of(x));
            });
            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.False(t.Root.Check(other.Of(a)));
        }

        /// <summary>
        /// A query may hold classes of any scope; its origin checks run at each call, against the scope it runs in. Two
        /// class constants that are one class in that scope match there, even when the root never saw them unioned.
        /// </summary>
        [Fact]
        public void AQuerysEquatedClassConstantsCompareInTheScopeItRunsIn()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Freeze();
            var schema = t.Root.CreateChild();
            schema.Union(a, b);
            schema.Assume(t.Num.Of(1L));

            var query = t.Graph.DefineQuery("equated in the child", q =>
            {
                q.When(t.Num.Of(q.Var<long>("n")), ((Term<Node>)a).Is(b));
            });

            Assert.Equal(1, schema.Count(query));
        }

        /// <summary>
        /// The same with classes minted in the child: the root has never seen either id.
        /// </summary>
        [Fact]
        public void AQuerysEquatedClassConstantsMintedInAChildCompareThere()
        {
            var t = new NodeTheory();
            t.Root.Freeze();
            var schema = t.Root.CreateChild();
            var a = schema.Make(t.A.Of());
            var b = schema.Make(t.B.Of());
            schema.Union(a, b);
            schema.Assume(t.Num.Of(1L));

            var query = t.Graph.DefineQuery("minted in the child", q =>
            {
                q.When(t.Num.Of(q.Var<long>("n")), ((Term<Node>)a).Is(b));
            });

            Assert.Equal(1, schema.Count(query));
        }

        /// <summary>
        /// A query that holds one cell twice, once as the frozen root's class and once as a child's value of it, is
        /// refused at the root for the child's value in either order, while the root's value alone runs there, and runs
        /// in the child, where both may be used: its operands keep one constant per cell, and its call checks every
        /// constant as written.
        /// </summary>
        [Fact]
        public void AQueryHoldingACellFromTheRootAndFromAChildIsRefusedAtTheRootInEitherOrder()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            t.Root.Assume(t.Tag.Of(a), t.Num.Of(1L));
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            var inChild = child.Find(a);
            Assert.Equal(a, inChild);

            var rootFirst = t.Graph.DefineQuery("root first", q => q.When(t.Num.Of(q.Var<long>("n")), t.Tag.Of(a), t.Tag.Of(inChild)));
            var childFirst = t.Graph.DefineQuery("child first", q => q.When(t.Num.Of(q.Var<long>("n")), t.Tag.Of(inChild), t.Tag.Of(a)));
            var rootOnly = t.Graph.DefineQuery("root only", q => q.When(t.Num.Of(q.Var<long>("n")), t.Tag.Of(a)));
            var refusal = $"class {inChild.Id} came from scope '{child.Path}', which is not 'root' or an ancestor of it";

            Assert.StartsWith($"Query 'root first': {refusal}", Assert.Throws<ArgumentException>(() => t.Root.Count(rootFirst)).Message, StringComparison.Ordinal);
            Assert.StartsWith($"Query 'child first': {refusal}", Assert.Throws<ArgumentException>(() => t.Root.Count(childFirst)).Message, StringComparison.Ordinal);
            Assert.Equal(1, t.Root.Count(rootOnly));
            Assert.Equal(1, child.Count(rootFirst));
            Assert.Equal(1, child.Count(childFirst));
        }

        /// <summary>
        /// A query that holds one cell twice, once as a class made inside a push level that has been popped and once as
        /// the root's class of that cell, as the class that takes the id again after a pop is, is refused for the
        /// popped one in either order: its operands keep one constant per cell, and its call checks every constant as
        /// written. The level is built by hand, as a push sets the root's origin and its pop sets it back, with nothing
        /// of the graph saved or restored, and the root's value of the cell is made with the root's origin.
        /// </summary>
        [Fact]
        public void AQueryHoldingACellFromAPoppedLevelAndFromTheRootIsRefusedForThePoppedOne()
        {
            var t = new NodeTheory();
            var first = t.Root.Origin;
            t.Root.Origin = new ScopeOrigin(t.Graph, first, "root", t.Graph.Usage.IdsReserved);
            var popped = t.Root.Make(t.A.Of());
            t.Root.Origin = first;
            var live = Node.FromId(new ClassId(popped.Id.Cell, first));
            Assert.Equal(popped, live);
            t.Root.Assume(t.Tag.Of(live), t.Num.Of(1L));

            var liveFirst = t.Graph.DefineQuery("live first", q => q.When(t.Num.Of(q.Var<long>("n")), t.Tag.Of(live), t.Tag.Of(popped)));
            var poppedFirst = t.Graph.DefineQuery("popped first", q => q.When(t.Num.Of(q.Var<long>("n")), t.Tag.Of(popped), t.Tag.Of(live)));
            var liveOnly = t.Graph.DefineQuery("live only", q => q.When(t.Num.Of(q.Var<long>("n")), t.Tag.Of(live)));
            var refusal = $"class {popped.Id} was made inside a push level that has been popped, which gives its id out again";

            Assert.StartsWith($"Query 'live first': {refusal}", Assert.Throws<ArgumentException>(() => t.Root.Count(liveFirst)).Message, StringComparison.Ordinal);
            Assert.StartsWith($"Query 'popped first': {refusal}", Assert.Throws<ArgumentException>(() => t.Root.Count(poppedFirst)).Message, StringComparison.Ordinal);
            Assert.Equal(1, t.Root.Count(liveOnly));
        }

        /// <summary>
        /// A rule local to the root, defined after a pop, holds a class value the popped level returned for a class
        /// made before the push, and matches that class, as a write after the pop may use the value; and it refuses a
        /// class the level made, with the popped text, since the pop gives that class's id out again.
        /// </summary>
        [Fact]
        public void ARootLocalRuleDefinedAfterAPopHoldsAPrePushClassOfThePoppedLevel()
        {
            var t = new NodeTheory();
            var hit = t.Graph.DefineRelation<long>("hit");
            var a = t.Root.Make(t.A.Of());
            t.Graph.Push();
            var existing = t.Root.Find(a);
            var made = t.Root.Make(t.B.Of());
            Assert.True(existing.Id.Origin!.IsPush);
            t.Graph.Pop();

            var refused = Assert.Throws<RuleDefinitionException>(() => t.Root.DefineRule(t.Rules, "popped", r =>
            {
                r.When(t.Tag.Of(made));
                r.Then(hit.Of(2L));
            }));
            Assert.Equal($"class {made.Id} {Popped}", refused.Message);
            t.Root.DefineRule(t.Rules, "before", r =>
            {
                r.When(t.Tag.Of(existing));
                r.Then(hit.Of(1L));
            });
            Assert.Single(t.Root.LocalRules);
            t.Root.Assume(t.Tag.Of(a));
            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.True(t.Root.Check(hit.Of(1L)));
            Assert.False(t.Root.Check(hit.Of(2L)));
        }

        /// <summary>
        /// The same in a child made after the pops of nested levels and a freeze: its local rule holds a class value
        /// the inner popped level returned for a class made before the outer push, and matches it in the child, and
        /// refuses a class the inner level made.
        /// </summary>
        [Fact]
        public void AChildsLocalRuleAfterThePopsAndAFreezeHoldsAPrePushClassOfAPoppedLevel()
        {
            var t = new NodeTheory();
            var hit = t.Graph.DefineRelation<long>("hit");
            var a = t.Root.Make(t.A.Of());
            t.Graph.Push(2);
            var existing = t.Root.Find(a);
            var made = t.Root.Make(t.B.Of());
            Assert.Equal(2, existing.Id.Origin!.Depth);
            t.Graph.Pop(2);
            t.Root.Freeze();
            var child = t.Root.CreateChild();

            var refused = Assert.Throws<RuleDefinitionException>(() => child.DefineRule(t.Rules, "popped", r =>
            {
                r.When(t.Tag.Of(made));
                r.Then(hit.Of(2L));
            }));
            Assert.Equal($"class {made.Id} {Popped}", refused.Message);
            child.DefineRule(t.Rules, "before", r =>
            {
                r.When(t.Tag.Of(existing));
                r.Then(hit.Of(1L));
            });
            Assert.Single(child.LocalRules);
            child.Assume(t.Tag.Of(a));
            child.Run(Schedule.Saturate(t.Rules));
            Assert.True(child.Check(hit.Of(1L)));
            Assert.False(child.Check(hit.Of(2L)));
            Assert.False(t.Root.Check(hit.Of(1L)));
        }

        /// <summary>
        /// Rule definitions may be made from any thread at any time and join the next iteration: a global rule whose
        /// two class constants are one class at the root is defined without an error while the writable root runs on
        /// another thread.
        /// </summary>
        [Fact]
        public void AGlobalRuleWithEquatedClassConstantsMayBeDefinedWhileTheRootRuns()
        {
            using var run = new BlockingRun();
            run.Graph.DefineSort<Node>("Node");
            var a = run.Graph.DefineConstructor<Node>("A");
            var b = run.Graph.DefineConstructor<Node>("B");
            var num = run.Graph.DefineRelation<long>("num");
            var ca = run.Graph.Root.Make(a.Of());
            var cb = run.Graph.Root.Make(b.Of());
            run.Graph.Root.Union(ca, cb);
            run.Graph.Root.Assume(num.Of(1L));
            run.Start();

            var defined = Record.Exception(() => run.Rules.DefineRule("equated", r =>
            {
                r.When(num.Of(r.Var<long>("n")), ((Term<Node>)ca).Is(cb));
                r.Then(run.Done.Of(2L));
            }));

            run.Finish();
            Assert.Null(defined);
        }

        /// <summary>
        /// Under a frozen root a global rule can only ever run in children, so the root's answer is the wrong one to
        /// refuse on: the child unions the two root classes, and the rule is accepted and matches there.
        /// </summary>
        [Fact]
        public void AGlobalRulesClassConstantsUnionedInAChildOfAFrozenRootMatchThere()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Freeze();
            var schema = t.Root.CreateChild();
            schema.Union(a, b);
            schema.Assume(t.Tag.Of(a));

            var defined = Record.Exception(() => t.Rules.DefineRule("equated", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.Is(a), x.Is(b));
                r.Then(t.Num.Of(7L));
            }));

            Assert.Null(defined);
            schema.Run(Schedule.Saturate(t.Rules));
            Assert.True(schema.Check(t.Num.Of(7L)));
        }

        /// <summary>
        /// The same with the rule defined on a writable, idle root, which reads the two classes as different: the root
        /// then freezes, a child of it unions the two root classes, and the rule matches in the child and not at the
        /// root.
        /// </summary>
        [Fact]
        public void AGlobalRuleDefinedOnAWritableRootMatchesInAChildThatUnionsItsClassConstants()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());

            var defined = Record.Exception(() => t.Rules.DefineRule("equated", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.Is(a), x.Is(b));
                r.Then(t.Num.Of(7L));
            }));

            Assert.Null(defined);
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            child.Union(a, b);
            child.Assume(t.Tag.Of(a));
            child.Run(Schedule.Saturate(t.Rules));
            Assert.True(child.Check(t.Num.Of(7L)));
            Assert.False(t.Root.Check(t.Num.Of(7L)));
        }

        /// <summary>
        /// A local rule runs in its owner and its descendants: two classes that differ in the owner but are one class
        /// in a descendant match in the descendant. The owner defines the rule, then freezes, and its child unions the
        /// classes.
        /// </summary>
        [Fact]
        public void ALocalRulesClassConstantsUnionedInADescendantMatchThere()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Freeze();
            var owner = t.Root.CreateChild();

            var defined = Record.Exception(() => owner.DefineRule(t.Rules, "equated", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.Is(a), x.Is(b));
                r.Then(t.Num.Of(7L));
            }));

            Assert.Null(defined);
            owner.Freeze();
            var inner = owner.CreateChild();
            inner.Union(a, b);
            inner.Assume(t.Tag.Of(a));
            inner.Run(Schedule.Saturate(t.Rules));
            Assert.True(inner.Check(t.Num.Of(7L)));
        }

        /// <summary>
        /// A rule definition may be made from any thread at any time, and its outcome is the rule's own: the same
        /// global rule body, defined once while another thread runs the writable root and once after, gets the same
        /// answer.
        /// </summary>
        [Fact]
        public async Task TheSameRuleGetsTheSameAnswerWhetherOrNotTheRootIsBusy()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var blocking = t.Graph.DefineRuleset("blocking");
            blocking.DefineRule("block", r =>
            {
                var n = r.Var<long>("n");
                r.When(t.Num.Of(n));
                r.Where(n, _ =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                    return true;
                });
            });
            t.Root.Assume(t.Num.Of(1L));
            var run = Task.Factory.StartNew(() => t.Root.Run(blocking), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
            Exception? busy;
            try
            {
                busy = Record.Exception(() => t.Rules.DefineRule("while busy", r =>
                {
                    var x = r.Var<Node>("x");
                    r.When(t.Tag.Of(x), x.Is(a), x.Is(b));
                    r.Then(t.Num.Of(7L));
                }));
            }
            finally
            {
                release.Set();
            }

            await run;
            var idle = Record.Exception(() => t.Rules.DefineRule("while idle", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.Is(a), x.Is(b));
                r.Then(t.Num.Of(7L));
            }));

            Assert.True(busy?.GetType() == idle?.GetType(),
                $"while busy: {busy?.GetType().Name ?? "accepted"}; while idle: {idle?.GetType().Name ?? "accepted"} ({idle?.Message})");
        }

        /// <summary>
        /// A rule defined while the root is busy compares its equated constants at run time: it matches in a child that
        /// unions the two root classes, and not at the root. The child is a copy of the frozen root, and the root runs
        /// after it at the root of a fresh graph that runs the commands before the child again, the e-graph the child
        /// copied.
        /// </summary>
        [Fact]
        public async Task TheRunTimeComparisonMatchesInAChildThatUnionsTheClasses()
        {
            var (t, a, b) = await Program();
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            child.Union(a, b);
            child.Run(Schedule.Saturate(t.Rules));
            Assert.True(child.Check(t.Num.Of(7L)));

            (t, _, _) = await Program();
            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.False(t.Root.Check(t.Num.Of(7L)));

            // The commands before the child, in a fresh graph: the rule is defined while another thread runs the root,
            // and the root then tags a.
            static async Task<(NodeTheory T, Node A, Node B)> Program()
            {
                var t = new NodeTheory();
                var a = t.Root.Make(t.A.Of());
                var b = t.Root.Make(t.B.Of());
                using var entered = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var blocking = t.Graph.DefineRuleset("blocking");
                blocking.DefineRule("block", r =>
                {
                    var n = r.Var<long>("n");
                    r.When(t.Num.Of(n));
                    r.Where(n, _ =>
                    {
                        entered.Set();
                        release.Wait(TimeSpan.FromSeconds(30));
                        return true;
                    });
                });
                t.Root.Assume(t.Num.Of(1L));
                var run = Task.Factory.StartNew(() => t.Root.Run(blocking), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
                try
                {
                    t.Rules.DefineRule("while busy", r =>
                    {
                        var x = r.Var<Node>("x");
                        r.When(t.Tag.Of(x), x.Is(a), x.Is(b));
                        r.Then(t.Num.Of(7L));
                    });
                }
                finally
                {
                    release.Set();
                }

                await run;
                t.Root.Assume(t.Tag.Of(a));
                return (t, a, b);
            }
        }

        /// <summary>
        /// An <c>Equal</c> step of a global rule: no match at the root, then the root unions the two classes. The
        /// atom's row is old, so only the constants' change can make the rule run in full again.
        /// </summary>
        /// <param name="reversed">Whether the union names <c>lit</c> before <c>a</c>.</param>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AnEqualStepMatchesAfterTheRootUnionsItsConstants(bool reversed)
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var lit = t.Root.Make(t.Lit.Of(1L));
            t.Root.Assume(t.Tag.Of(a));
            t.Rules.DefineRule("through a variable", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.Is(a), x.Is(lit));
                r.Then(t.Num.Of(3L));
            });
            t.Rules.DefineRule("direct", r =>
            {
                r.When(((Term<Node>)a).Is(lit));
                r.Then(t.Num.Of(2L));
            });

            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.False(t.Root.Check(t.Num.Of(3L)));
            Assert.False(t.Root.Check(t.Num.Of(2L)));

            if (reversed)
                t.Root.Union(lit, a);
            else
                t.Root.Union(a, lit);

            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.True(t.Root.Check(t.Num.Of(3L)));
            Assert.True(t.Root.Check(t.Num.Of(2L)));
        }

        /// <summary>
        /// The same in a child that ran before its union: its watermarks do not hide the new match.
        /// </summary>
        /// <param name="reversed">Whether the union names <c>lit</c> before <c>a</c>.</param>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AnEqualStepMatchesAfterAChildThatAlreadyRanUnionsItsConstants(bool reversed)
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var lit = t.Root.Make(t.Lit.Of(1L));
            t.Root.Assume(t.Tag.Of(a));
            t.Rules.DefineRule("through a variable", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.Is(a), x.Is(lit));
                r.Then(t.Num.Of(3L));
            });
            t.Rules.DefineRule("direct", r =>
            {
                r.When(((Term<Node>)a).Is(lit));
                r.Then(t.Num.Of(2L));
            });
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            child.Run(Schedule.Saturate(t.Rules));
            Assert.False(child.Check(t.Num.Of(3L)));

            if (reversed)
                child.Union(lit, a);
            else
                child.Union(a, lit);

            child.Run(Schedule.Saturate(t.Rules));
            Assert.True(child.Check(t.Num.Of(3L)));
            Assert.True(child.Check(t.Num.Of(2L)));
        }

        /// <summary>
        /// A local rule's constants, different in the owner, unioned later in the owner itself after a run.
        /// </summary>
        [Fact]
        public void ALocalRulesEqualStepMatchesAfterTheOwnerUnionsItsConstants()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Freeze();
            var owner = t.Root.CreateChild();
            owner.Assume(t.Tag.Of(a));
            owner.DefineRule(t.Rules, "equated", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.Is(a), x.Is(b));
                r.Then(t.Num.Of(7L));
            });
            owner.Run(Schedule.Saturate(t.Rules));
            Assert.False(owner.Check(t.Num.Of(7L)));

            owner.Union(b, a);
            owner.Run(Schedule.Saturate(t.Rules));
            Assert.True(owner.Check(t.Num.Of(7L)));
        }

        /// <summary>
        /// A query's <c>Equal</c> step on a writable root, before and after the root unions the constants.
        /// </summary>
        [Fact]
        public void AQuerysEqualStepFollowsTheRootsUnions()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Assume(t.Tag.Of(a));
            var query = t.Graph.DefineQuery("equated", q =>
            {
                var x = q.Var<Node>("x");
                q.When(t.Tag.Of(x), x.Is(a), x.Is(b));
            });
            Assert.Equal(0, t.Root.Count(query));
            t.Root.Union(b, a);
            Assert.Equal(1, t.Root.Count(query));
        }

        /// <summary>
        /// A child inherits the root's watermarks: the root ran the rule without a match, froze, and the child unions
        /// the constants. The inherited watermark was stored with the root's constants, so the child runs in full.
        /// </summary>
        [Fact]
        public void AnInheritedWatermarkDoesNotHideAChildsUnionOfTheConstants()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var lit = t.Root.Make(t.Lit.Of(1L));
            t.Root.Assume(t.Tag.Of(a));
            t.Rules.DefineRule("through a variable", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.Is(a), x.Is(lit));
                r.Then(t.Num.Of(3L));
            });
            t.Rules.DefineRule("direct", r =>
            {
                r.When(((Term<Node>)a).Is(lit));
                r.Then(t.Num.Of(2L));
            });
            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.False(t.Root.Check(t.Num.Of(3L)));
            t.Root.Freeze();

            var child = t.Root.CreateChild();
            child.Union(lit, a);
            child.Run(Schedule.Saturate(t.Rules));
            Assert.True(child.Check(t.Num.Of(3L)));
            Assert.True(child.Check(t.Num.Of(2L)));
        }

        /// <summary>
        /// A definition from another thread while the writable root is inside an engine call gets the definition's own
        /// answer, never the engine's domain error: the root cannot be read then, so the comparison of the global
        /// rule's equated class constants is left to run time, where the two distinct classes never match.
        /// </summary>
        [Fact]
        public async Task AGlobalRuleWithEquatedClassConstantsDefinedDuringARunGetsItsOwnAnswer()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            t.Rules.DefineRule("block", r =>
            {
                var n = r.Var<long>("n");
                r.When(t.Num.Of(n));
                r.Where(n, _ =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                    return true;
                });
            });
            t.Root.Assume(t.Num.Of(1L));
            var run = Task.Factory.StartNew(() => t.Root.Run(t.Rules), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
            Exception? thrown;
            try
            {
                thrown = Record.Exception(() => t.Rules.DefineRule("distinct", r =>
                {
                    var x = r.Var<Node>("x");
                    r.When(t.Tag.Of(x), x.Is(a), x.Is(b));
                    r.Then(t.Num.Of(7L));
                }));
            }
            finally
            {
                release.Set();
            }

            await run;
            Assert.False(thrown is InvalidOperationException, thrown?.Message);
            Assert.Null(thrown);

            // Left to run time, the comparison keeps no match: a and b are two classes at the root.
            t.Root.Assume(t.Tag.Of(a), t.Tag.Of(b));
            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.False(t.Root.Check(t.Num.Of(7L)));
        }

        /// <summary>
        /// A rule's class constant that loses a union only in a child, after the child already ran the rule, still
        /// matches the rows the child had: a watermark is not used with changed constants. Both union directions, for
        /// global and local rules.
        /// </summary>
        /// <param name="local">Whether the rule is local to the frozen schema rather than global.</param>
        /// <param name="constantWins">Whether the query unions <c>b</c> with <c>a</c> rather than <c>a</c> with
        /// <c>b</c>.</param>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void AConstantThatLosesAUnionOnlyInAChildStillMatchesOldRows(bool local, bool constantWins)
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Freeze();
            var schema = t.Root.CreateChild();
            void Define(RuleBuilder r)
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x), x.Is(a));
                r.Then(t.Num.Of(1L));
            }

            if (local)
                schema.DefineRule(t.Rules, "tagged a", Define);
            else
                t.Rules.DefineRule("tagged a", Define);

            schema.Freeze();
            var query = schema.CreateChild();
            query.Assume(t.Tag.Of(b));
            query.Run(Schedule.Saturate(t.Rules));
            Assert.False(query.Check(t.Num.Of(1L)));

            if (constantWins)
                query.Union(b, a);
            else
                query.Union(a, b);

            query.Run(Schedule.Saturate(t.Rules));
            Assert.True(query.Check(t.Num.Of(1L)));
        }

    }

}
