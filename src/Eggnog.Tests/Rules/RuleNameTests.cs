using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Rules
{

    /// <summary>
    /// A rule's name is its own in its ruleset. egglog's <c>add_rule</c> (src/lib.rs:1123-1169) builds a rule, looks
    /// its name up in the ruleset and refuses it when it is taken; the four definitions here do the same, with egglog
    /// 3.0.0's words. Which rules a definition is compared with, the lock it holds, what a refused one leaves behind,
    /// the callback rules that may share a name, and definitions made while a run is under way.
    /// </summary>
    public sealed class RuleNameTests
    {

        /// <summary>
        /// egglog 3.0.0's <c>test_duplicate_rule_name_errors</c> (src/lib.rs:3429-3440 at 8879605c): <c>(relation foo
        /// (i64)) (rule ((foo x)) ((foo (+ x 1))) :name "r") (rule ((foo x)) ((foo (+ x 2))) :name "r")</c> gives
        /// <c>Error::RuleAlreadyExists</c>.
        /// </summary>
        [Fact]
        public void TestDuplicateRuleNameErrors()
        {
            var graph = new EGraph();
            var foo = graph.DefineRelation<long>("foo");
            var rules = graph.DefineRuleset("rules");
            Rule Define(long by) => rules.DefineRule("r", r =>
            {
                var x = r.Var<long>("x");
                r.When(foo.Of(x));
                r.Then(foo.Of(Int64Primitives.Add.Of(x, by)));
            });

            var first = Define(1L);
            AssertTaken("r", () => Define(2L));

            Assert.Equal(new[] { first }, rules.Rules);
        }

        /// <summary>
        /// Each of the four definitions refuses the name of a rule that any of the four made: a global rule and one
        /// local to the root are compared with the ruleset's global rules and with the root's own. A birewrite both of
        /// whose names are taken is refused for its first, which egglog would add first.
        /// </summary>
        [Fact]
        public void EachOfTheFourDefinitionsRefusesATakenName()
        {
            var t = new NodeTheory();
            t.Rules.DefineRule("a", Wraps);
            t.Root.DefineRule(t.Rules, "b", Wraps);
            t.Rules.DefineBiRewrite<Node>("c", Commutes);
            t.Root.DefineBiRewrite<Node>(t.Rules, "d", Commutes);
            t.Rules.DefineRule("e<=", Wraps);
            t.Rules.DefineRule("e=>", Wraps);

            foreach (var taken in new[] { "a", "b", "c=>", "c<=", "d=>", "d<=" })
            {
                AssertTaken(taken, () => t.Rules.DefineRule(taken, Wraps));
                AssertTaken(taken, () => t.Root.DefineRule(t.Rules, taken, Wraps));
            }

            foreach (var name in new[] { "c", "d", "e" })
            {
                AssertTaken(name + "=>", () => t.Rules.DefineBiRewrite<Node>(name, Commutes));
                AssertTaken(name + "=>", () => t.Root.DefineBiRewrite<Node>(t.Rules, name, Commutes));
            }

            Assert.Equal(new[] { "a", "c=>", "c<=", "e<=", "e=>" }, t.Rules.Rules.Select(r => r.Name));
            Assert.Equal(new[] { "b", "d=>", "d<=" }, t.Root.LocalRules.Select(r => r.Name));

            void Wraps(RuleBuilder r)
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x));
                r.Then(t.Tag.Of(t.Wrap.Of(x)));
            }

            (Term<Node> Left, Term<Node> Right) Commutes(RuleBuilder r)
            {
                var (x, y) = r.Vars<Node, Node>("x", "y");
                return (t.Add.Of(x, y), t.Add.Of(y, x));
            }
        }

        /// <summary>
        /// egglog looks a name up in the rule's own ruleset alone, so two rulesets may each have a rule of one name,
        /// and a run of both steps both. So does one scheduler here, whose rules are kept by handle; egglog keeps them
        /// by name alone (src/scheduler.rs:198-203, 278-282), so its scheduler would run the rule of the ruleset it
        /// stepped first in place of the other's.
        /// </summary>
        [Fact]
        public void TwoRulesetsEachHaveARuleOfOneName()
        {
            var t = new ScopeTheory();
            var other = t.Graph.DefineRuleset("other");
            t.Rules.DefineRule("r", Marks(t, "1"));
            other.DefineRule("r", Marks(t, "2"));

            t.Root.Assume(t.Fact.Of("a"));
            t.Root.Run(Schedule.Run(t.Rules, other));
            AssertSeen(t, t.Root, "a1", "a2");

            var scheduler = t.Graph.AddScheduler(new FirstNScheduler(10));
            t.Root.Assume(t.Fact.Of("b"));
            t.Root.Run(Schedule.Sequence(Schedule.RunWith(scheduler, t.Rules), Schedule.RunWith(scheduler, other)));
            AssertSeen(t, t.Root, "a1", "a2", "b1", "b2");
        }

        /// <summary>
        /// A child's rule is compared with the rules the child has: its own, those local to its ancestors, and the
        /// global ones that its parent had when it was made.
        /// </summary>
        [Fact]
        public void AChildsRuleIsComparedWithTheRulesTheChildHas()
        {
            var t = new ScopeTheory();
            t.Rules.DefineRule("global", Marks(t, "1"));
            t.Root.DefineRule(t.Rules, "root", Marks(t, "2"));
            t.Root.Freeze();
            var parent = t.Root.CreateChild();
            parent.DefineRule(t.Rules, "parent", Marks(t, "3"));
            parent.Freeze();
            var child = parent.CreateChild();
            child.DefineRule(t.Rules, "child", Marks(t, "4"));

            foreach (var taken in new[] { "global", "root", "parent", "child" })
                AssertTaken(taken, () => child.DefineRule(t.Rules, taken, Marks(t, "5")));

            Assert.Equal(new[] { "child" }, child.LocalRules.Select(r => r.Name));
        }

        /// <summary>
        /// A child's rule is no rule of its siblings, as egglog's pop drops what its push defined: each may define one
        /// of the same name, and so may a child made after the first is disposed.
        /// </summary>
        [Fact]
        public void SiblingsEachHaveARuleOfOneName()
        {
            var t = new ScopeTheory();
            t.Root.Freeze();
            var one = t.Root.CreateChild();
            var two = t.Root.CreateChild();
            one.DefineRule(t.Rules, "r", Marks(t, "1"));
            two.DefineRule(t.Rules, "r", Marks(t, "2"));

            one.Dispose();
            var three = t.Root.CreateChild();
            three.DefineRule(t.Rules, "r", Marks(t, "3"));

            foreach (var (scope, mark) in new[] { (two, "2"), (three, "3") })
            {
                scope.Assume(t.Fact.Of("a"));
                scope.Run(Schedule.RunWith(t.Graph.AddScheduler(new FirstNScheduler(10)), t.Rules));
                AssertSeen(t, scope, "a" + mark);
            }
        }

        /// <summary>
        /// A child is a copy of its parent, so a global rule defined after the child was made is no rule of it, and a
        /// child's rule is none of the root's: neither definition refuses the other's name, whichever comes first. A
        /// run in the child steps both, since a global rule reaches every scope, but a scheduler, which knows rules by
        /// name, cannot: its step is refused when the run starts.
        /// </summary>
        /// <param name="globalFirst">Whether the global rule is defined before the child's.</param>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AGlobalRuleDefinedAfterAChildIsNotComparedWithTheChildsRule(bool globalFirst)
        {
            var t = new ScopeTheory();
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            if (globalFirst)
                t.Rules.DefineRule("r", Marks(t, "1"));

            child.DefineRule(t.Rules, "r", Marks(t, "2"));
            if (globalFirst == false)
                t.Rules.DefineRule("r", Marks(t, "1"));

            child.Assume(t.Fact.Of("a"));
            child.Run(t.Rules);
            AssertSeen(t, child, "a1", "a2");

            var scheduler = t.Graph.AddScheduler(new FirstNScheduler(10));
            var e = Assert.Throws<ArgumentException>(() => child.Run(Schedule.RunWith(scheduler, t.Rules)));
            Assert.Equal("Ruleset 'rules' has two rules named 'r', which scheduler0 cannot tell apart: a scheduler knows rules by name.",
                e.Message);

            var later = t.Root.CreateChild();
            AssertTaken("r", () => later.DefineRule(t.Rules, "r", Marks(t, "3")));
        }

        /// <summary>
        /// A child of a child copies its parent, so it has the global rules its parent has: one defined after the
        /// parent was made is no rule of either, though it was there when the child was made.
        /// </summary>
        [Fact]
        public void AChildOfAChildHasTheGlobalRulesItsParentHas()
        {
            var t = new ScopeTheory();
            t.Rules.DefineRule("before", Marks(t, "1"));
            t.Root.Freeze();
            var parent = t.Root.CreateChild();
            parent.Freeze();
            t.Rules.DefineRule("after", Marks(t, "2"));
            var child = parent.CreateChild();

            AssertTaken("before", () => child.DefineRule(t.Rules, "before", Marks(t, "3")));
            child.DefineRule(t.Rules, "after", Marks(t, "4"));

            Assert.Equal(new[] { "after" }, child.LocalRules.Select(r => r.Name));
        }

        /// <summary>
        /// A name is looked up once the rule is collected and compiled, so a definition whose delegate defines a rule
        /// of the same name is refused: the inner rule is added first and keeps the name. A child made while a global
        /// rule is being defined, before the rule takes its number, does not have the rule.
        /// </summary>
        [Fact]
        public void TheDefinitionThatAddsItsRuleFirstKeepsTheName()
        {
            var t = new ScopeTheory();
            t.Root.Freeze();
            Rule? first = null;
            AssertTaken("r", () => t.Rules.DefineRule("r", r =>
            {
                first = t.Rules.DefineRule("r", Marks(t, "1"));
                Marks(t, "2")(r);
            }));

            Scope? child = null;
            var second = t.Rules.DefineRule("s", r =>
            {
                child = t.Root.CreateChild();
                Marks(t, "3")(r);
            });

            Assert.Equal(new[] { first!, second }, t.Rules.Rules);
            AssertTaken("r", () => child!.DefineRule(t.Rules, "r", Marks(t, "4")));
            child!.DefineRule(t.Rules, "s", Marks(t, "5"));
            Assert.Equal(new[] { "s" }, child.LocalRules.Select(r => r.Name));
        }

        /// <summary>
        /// A rule takes its number, has its name looked up and is added in one hold of the definition lock. So whoever
        /// takes the lock next finds the rule in its ruleset: a definition of the same name on another thread is
        /// refused, and the last number given out when a child of the root is made tells which global rules the child
        /// has. One thread defines rules while another takes the lock whenever it is free: were there two holds, that
        /// would be between them too.
        /// </summary>
        [Fact]
        public void ARuleIsNumberedAndAddedInOneHoldOfTheDefinitionLock()
        {
            const int looks = 1000;
            var t = new ScopeTheory();
            t.Rules.DefineRule("r0", Marks(t, "1"));
            var looked = 0;
            var missing = 0;

            DedicatedThreads.For(2, 2, thread =>
            {
                if (thread == 0)
                {
                    try
                    {
                        // Until the other thread has looked after enough of the rules; no further if it hardly runs.
                        for (var i = 1; i < 10 * looks && Volatile.Read(ref looked) < looks; i++)
                            t.Rules.DefineRule($"r{i}", Marks(t, "1"));
                    }
                    finally
                    {
                        Volatile.Write(ref looked, looks);
                    }

                    return;
                }

                var last = 0;
                while (Volatile.Read(ref looked) < looks)
                {
                    if (Monitor.TryEnter(t.Graph.DefinitionLock) == false)
                        continue;

                    var serial = t.Rules.Compiled[^1].Serial;
                    if (serial != t.Graph.LastSerial)
                        missing++;

                    Monitor.Exit(t.Graph.DefinitionLock);
                    if (serial != last)
                    {
                        last = serial;
                        Interlocked.Increment(ref looked);
                    }
                }
            });

            Assert.Equal(0, missing);
        }

        /// <summary>
        /// The name is looked up last, as egglog's <c>add_rule</c> looks it up once the rule is built
        /// (src/lib.rs:1143-1163): a rule that does not compile is refused for that, whatever its name.
        /// </summary>
        [Fact]
        public void ARuleThatDoesNotCompileIsRefusedForThat()
        {
            var t = new ScopeTheory();
            var kept = t.Rules.DefineRule("r", Marks(t, "1"));

            Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineRule("r", r =>
            {
                var (x, y) = r.Vars<string, string>("x", "y");
                r.When(t.Fact.Of(x));
                r.Then(t.Seen.Of(y));
            }));

            Assert.Equal(new[] { kept }, t.Rules.Rules);
        }

        /// <summary>
        /// A refused rule compiled first, as egglog's <c>add_rule</c> builds a rule before it looks its name up. It
        /// leaves its constants interned, as egglog does, and nothing else: its engine rule and the functions it
        /// registered are freed, where egglog keeps them. The ruleset runs on, by itself and under a scheduler.
        /// </summary>
        /// <param name="local">Whether the rules are local to the root rather than global.</param>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ARefusedRuleLeavesOnlyItsConstants(bool local)
        {
            var t = new ScopeTheory();
            Rule Define(Action<RuleBuilder> define) => local ? t.Root.DefineRule(t.Rules, "r", define) : t.Rules.DefineRule("r", define);
            var kept = Define(Marks(t, "1"));
            var functions = t.Graph.Engine.Store.Root.Database.ExternalFunctions.Count;
            var engineRules = t.Graph.Engine.RuleCount;
            var variants = t.Graph.VariantsByDescription.Count;
            var interned = t.Graph.Values.InternedCount;

            AssertTaken("r", () => Define(r =>
            {
                var x = r.Var<string>("x");
                r.When(t.Fact.Of(x));
                r.Where(x, s => s.Length > 0);
                r.Then(t.Seen.Of(x), t.Seen.Of("only in the refused rule"));
            }));

            Assert.Equal(new[] { kept }, local ? t.Root.LocalRules : t.Rules.Rules);
            Assert.Equal(functions, t.Graph.Engine.Store.Root.Database.ExternalFunctions.Count);
            Assert.Equal(engineRules, t.Graph.Engine.RuleCount);
            Assert.Equal(variants, t.Graph.VariantsByDescription.Count);
            Assert.Equal(interned + 1, t.Graph.Values.InternedCount);

            t.Root.Assume(t.Fact.Of("a"));
            t.Root.Run(t.Rules);
            AssertSeen(t, t.Root, "a1");

            t.Root.Assume(t.Fact.Of("b"));
            t.Root.Run(Schedule.RunWith(t.Graph.AddScheduler(new FirstNScheduler(10)), t.Rules));
            AssertSeen(t, t.Root, "a1", "b1");
        }

        /// <summary>
        /// egglog's <c>rust_rule</c> and <c>rust_rule_full</c> give each rule a fresh name (src/prelude.rs:496, 598),
        /// so a rule whose whole head is one callback is compared with none, and none with it: such rules share a
        /// label, one another's and an ordinary rule's, in either order, and all of them run. A callback beside another
        /// head item is no <c>rust_rule</c>, and its rule is compared. A scheduler would know them all by the label, so
        /// its step is refused when the run starts, which egglog's is not.
        /// </summary>
        [Fact]
        public void RulesThatAreOneCallbackMayShareALabel()
        {
            var t = new ScopeTheory();
            var scheduler = t.Graph.AddScheduler(new FirstNScheduler(10));
            t.Rules.DefineRule("demo", Calls("1", false));
            t.Rules.DefineRule("demo", Calls("2", true));
            t.Root.Assume(t.Fact.Of("a"));
            t.Root.Run(t.Rules);
            AssertSeen(t, t.Root, "a1", "a2");
            AssertUnscheduled();

            t.Rules.DefineRule("demo", Marks(t, "3"));
            t.Rules.DefineRule("demo", Calls("4", true));
            t.Root.DefineRule(t.Rules, "demo", Calls("5", false));
            AssertTaken("demo", () => t.Rules.DefineRule("demo", Marks(t, "6")));
            AssertTaken("demo", () => t.Rules.DefineRule("demo", r =>
            {
                Calls("7", false)(r);
                r.Then(t.Seen.Of("b"));
            }));

            t.Root.Assume(t.Fact.Of("c"));
            t.Root.Run(t.Rules);
            AssertSeen(t, t.Root, "a1", "a2", "a3", "a4", "a5", "c1", "c2", "c3", "c4", "c5");
            AssertUnscheduled();

            Action<RuleBuilder> Calls(string mark, bool full) => r =>
            {
                var x = r.Var<string>("x");
                r.When(t.Fact.Of(x));
                if (full)
                    r.ThenCallFull(ctx => ctx.Insert(t.Seen, ctx.Get(x) + mark));
                else
                    r.ThenCall(ctx => ctx.Insert(t.Seen, ctx.Get(x) + mark));
            };

            void AssertUnscheduled()
            {
                var e = Assert.Throws<ArgumentException>(() => t.Root.Run(Schedule.RunWith(scheduler, t.Rules)));
                Assert.Contains("two rules named 'demo'", e.Message, StringComparison.Ordinal);
            }
        }

        /// <summary>
        /// A rule that an observer of a scheduled run defines is compared too: one whose name is taken is refused, so
        /// the scheduler is not offered its matches, and one of a name of its own joins the run's next step.
        /// </summary>
        [Fact]
        public void ARuleDefinedByARunsObserverIsCompared()
        {
            var t = new ScopeTheory();
            t.Rules.DefineRule("r", Marks(t, "1"));
            t.Root.Assume(t.Fact.Of("a"));
            var offered = new List<string>();
            var scheduler = t.Graph.AddScheduler(new DelegateScheduler((rule, matches) =>
            {
                offered.Add(rule);
                matches.ChooseAll();
                return true;
            }));
            var steps = 0;

            t.Root.Run(Schedule.Repeat(2, Schedule.RunWith(scheduler, t.Rules)), new RunOptions
            {
                Observer = _ =>
                {
                    if (steps++ > 0)
                        return;

                    AssertTaken("r", () => t.Rules.DefineRule("r", Marks(t, "2")));
                    t.Rules.DefineRule("s", Marks(t, "3"));
                },
            });

            Assert.Equal(2, steps);
            Assert.Equal(new[] { "r", "r", "s" }, offered);
            AssertSeen(t, t.Root, "a1", "a3");
        }

        /// <summary>
        /// A rule defined on one thread while another runs the ruleset is compared as any other.
        /// </summary>
        [Fact]
        public void ARuleDefinedDuringARunOfAnotherThreadIsCompared()
        {
            using var run = new BlockingRun();
            run.Start();

            AssertTaken("block once", () => run.Rules.DefineRule("block once", r =>
            {
                var x = r.Var<long>("x");
                r.When(run.Seed.Of(x));
                r.Then(run.Done.Of(Int64Primitives.Add.Of(x, 1L)));
            }));

            run.Finish();
            Assert.Single(run.Rules.Rules);
            Assert.True(run.Graph.Root.Check(run.Done.Of(1L)));
            Assert.False(run.Graph.Root.Check(run.Done.Of(2L)));
        }

        /// <summary>
        /// The rule <c>fact(x) → seen(x + mark)</c>.
        /// </summary>
        static Action<RuleBuilder> Marks(ScopeTheory t, string mark) => r =>
        {
            var x = r.Var<string>("x");
            r.When(t.Fact.Of(x));
            r.Then(t.Seen.Of(StringPrimitives.Concat.Of(x, mark)));
        };

        /// <summary>
        /// Asserts that <c>seen</c> holds <paramref name="expected"/>, given in ordinal order, and nothing else in a
        /// scope.
        /// </summary>
        static void AssertSeen(ScopeTheory t, Scope scope, params string[] expected) =>
            Assert.Equal(expected, scope.Rows(t.Seen).Select(row => (string)row.Keys[0]).Order(StringComparer.Ordinal));

        /// <summary>
        /// Asserts that a definition is refused because its ruleset has a rule named <paramref name="name"/>, as the
        /// definition of a second table or ruleset of one name is.
        /// </summary>
        static void AssertTaken(string name, Action define) =>
            Assert.Equal(new ArgumentException($"Rule already exists: {name}", "name").Message, Assert.Throws<ArgumentException>("name", define).Message);

    }

}
