using System;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Rules
{

    /// <summary>
    /// egglog's <c>birewrite</c>: <see cref="Ruleset.DefineBiRewrite{TSort}"/> and
    /// <see cref="Scope.DefineBiRewrite{TSort}"/> define the two rewrites egglog desugars it into, <c>{name}=&gt;</c> and
    /// <c>{name}&lt;=</c>, under the same conditions, and register neither when one does not compile or one's name is
    /// taken.
    /// </summary>
    public sealed class BiRewriteTests
    {

        [Fact]
        public void ABiRewriteIsTwoRewritesNamedAsEgglogNamesThem()
        {
            var t = new NodeTheory();

            var (forward, backward) = t.Rules.DefineBiRewrite<Node>("zero", r =>
            {
                var x = r.Var<Node>("x");
                return (t.Add.Of(x, t.Lit.Of(0L)), t.Wrap.Of(x));
            });

            Assert.Equal("zero=>", forward.Name);
            Assert.Equal("zero<=", backward.Name);
            Assert.Equal(new[] { forward, backward }, t.Rules.Rules);
            Assert.Equal("(rule ((= $rw0 (Add x (Lit 0)))) ((union $rw0 (Wrap x))) :ruleset rules :name \"zero=>\")", forward.ToString());
            Assert.Equal("(rule ((= $rw0 (Wrap x))) ((union $rw0 (Add x (Lit 0)))) :ruleset rules :name \"zero<=\")", backward.ToString());
        }

        [Fact]
        public void ABiRewriteRewritesBothWays()
        {
            var t = new NodeTheory();
            t.Rules.DefineBiRewrite<Node>("zero", r =>
            {
                var x = r.Var<Node>("x");
                return (t.Add.Of(x, t.Lit.Of(0L)), t.Wrap.Of(x));
            });
            var plus = t.Root.Make(t.Add.Of(t.A.Of(), t.Lit.Of(0L)));
            var wrapped = t.Root.Make(t.Wrap.Of(t.B.Of()));

            t.Root.Run(Schedule.Saturate(t.Rules));

            Assert.True(t.Root.AreEqual(plus, t.Wrap.Of(t.A.Of())));
            Assert.True(t.Root.AreEqual(wrapped, t.Add.Of(t.B.Of(), t.Lit.Of(0L))));
        }

        [Fact]
        public void TheConditionsHoldInBothDirections()
        {
            var t = new NodeTheory();
            t.Rules.DefineBiRewrite<Node>("tagged", r =>
            {
                var x = r.Var<Node>("x");
                r.When(t.Tag.Of(x));
                return (t.Wrap.Of(x), t.Add.Of(x, x));
            });
            t.Root.Assume(t.Tag.Of(t.A.Of()));
            var tagged = t.Root.Make(t.Add.Of(t.A.Of(), t.A.Of()));
            var untagged = t.Root.Make(t.Wrap.Of(t.B.Of()));
            var untaggedSum = t.Root.Make(t.Add.Of(t.B.Of(), t.B.Of()));

            t.Root.Run(Schedule.Saturate(t.Rules));

            Assert.True(t.Root.AreEqual(tagged, t.Wrap.Of(t.A.Of())));
            Assert.False(t.Root.AreEqual(untagged, untaggedSum));
        }

        /// <summary>
        /// A bare variable is not a pattern, so <c>x &lt;= (Wrap x)</c> does not compile, and the direction that does is
        /// not registered either.
        /// </summary>
        [Fact]
        public void NeitherRuleIsRegisteredWhenOneDoesNotCompile()
        {
            var t = new NodeTheory();

            Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineBiRewrite<Node>("unwrap", r =>
            {
                var x = r.Var<Node>("x");
                return (t.Wrap.Of(x), x);
            }));

            Assert.Empty(t.Rules.Rules);
            var wrapped = t.Root.Make(t.Wrap.Of(t.A.Of()));
            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.False(t.Root.AreEqual(wrapped, t.A.Of()));
        }

        /// <summary>
        /// A birewrite with a rule that is not valid registers and interns nothing. The left-to-right rule would
        /// compile, interning its condition's literal, but the right-to-left one does not, so the pair is checked
        /// before either compiles; the same holds for a local birewrite.
        /// </summary>
        [Fact]
        public void ARefusedBiRewriteRegistersNothing()
        {
            var t = new ScopeTheory();
            t.Graph.DefineSort<Node>("Node");
            var wrap = t.Graph.DefineConstructor<Node, Node>("Wrap");
            var variants = t.Graph.VariantsByDescription.Count;
            var interned = t.Graph.Values.InternedCount;
            (Term<Node> Left, Term<Node> Right) Unwrap(RuleBuilder r)
            {
                var x = r.Var<Node>("x");
                r.When(t.Fact.Of("only in the refused pair"));
                return (wrap.Of(x), x);
            }

            Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineBiRewrite<Node>("unwrap", Unwrap));
            Assert.Throws<RuleDefinitionException>(() => t.Root.DefineBiRewrite<Node>(t.Rules, "unwrap", Unwrap));

            Assert.Equal(variants, t.Graph.VariantsByDescription.Count);
            Assert.Equal(interned, t.Graph.Values.InternedCount);
            Assert.Empty(t.Rules.Rules);
            Assert.Empty(t.Root.LocalRules);
        }

        /// <summary>
        /// A birewrite adds both of its rules or neither, since it returns both: one whose first or second name is
        /// taken adds none, where egglog adds <c>{name}=&gt;</c> before it refuses a taken <c>{name}&lt;=</c>. Both
        /// rules compiled first, as egglog builds a rule before it looks its name up, so the pair's constants stay
        /// interned; its engine rules and the functions they registered are freed, and the ruleset runs without them.
        /// </summary>
        /// <param name="direction">Which of the two names a rule has already.</param>
        /// <param name="local">Whether the birewrite is local to a child rather than global.</param>
        [Theory]
        [InlineData("=>", false)]
        [InlineData("=>", true)]
        [InlineData("<=", false)]
        [InlineData("<=", true)]
        public void NeitherRuleIsAddedWhenOnesNameIsTaken(string direction, bool local)
        {
            var t = new ScopeTheory();
            t.Graph.DefineSort<Node>("Node");
            var leaf = t.Graph.DefineConstructor<string, Node>("Leaf");
            var wrap = t.Graph.DefineConstructor<Node, Node>("Wrap");
            var box = t.Graph.DefineConstructor<Node, Node>("Box");
            var kept = t.Rules.DefineRule("pair" + direction, r =>
            {
                var x = r.Var<string>("x");
                r.When(t.Fact.Of(x));
                r.Then(t.Seen.Of(x));
            });
            var scope = t.Root;
            if (local)
            {
                t.Root.Freeze();
                scope = t.Root.CreateChild();
            }

            var functions = t.Graph.Engine.Store.Root.Database.ExternalFunctions.Count;
            var engineRules = t.Graph.Engine.RuleCount;
            var variants = t.Graph.VariantsByDescription.Count;
            var interned = t.Graph.Values.InternedCount;
            (Term<Node> Left, Term<Node> Right) Pair(RuleBuilder r)
            {
                var (n, x) = r.Vars<Node, string>("n", "x");
                r.When(t.Fact.Of("only in the refused pair"), t.Seen.Of(x));
                r.Where(x, s => s.Length > 0);
                return (wrap.Of(n), box.Of(n));
            }

            var e = Assert.Throws<ArgumentException>("name", () => local
                ? scope.DefineBiRewrite<Node>(t.Rules, "pair", Pair)
                : t.Rules.DefineBiRewrite<Node>("pair", Pair));

            Assert.StartsWith($"Rule already exists: pair{direction}", e.Message, StringComparison.Ordinal);
            Assert.Equal(new[] { kept }, t.Rules.Rules);
            Assert.Empty(scope.LocalRules);
            Assert.Equal(functions, t.Graph.Engine.Store.Root.Database.ExternalFunctions.Count);
            Assert.Equal(engineRules, t.Graph.Engine.RuleCount);
            Assert.Equal(variants, t.Graph.VariantsByDescription.Count);
            Assert.Equal(interned + 1, t.Graph.Values.InternedCount);

            scope.Assume(t.Fact.Of("only in the refused pair"));
            scope.Make(wrap.Of(leaf.Of("a")));
            scope.Make(box.Of(leaf.Of("b")));
            scope.Run(Schedule.Saturate(t.Rules));
            Assert.True(scope.Check(t.Seen.Of("only in the refused pair")));
            Assert.False(scope.TryGet(box.Of(leaf.Of("a")), out _));
            Assert.False(scope.TryGet(wrap.Of(leaf.Of("b")), out _));
        }

        /// <summary>
        /// egglog's <c>birewrite</c> has no head but the rewrite, so a <c>define</c> that adds a head item is refused, and
        /// nothing is registered.
        /// </summary>
        [Fact]
        public void ABiRewritesDefineAddsConditionsOnly()
        {
            var t = new NodeTheory();

            var e = Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineBiRewrite<Node>("tagging", r =>
            {
                var x = r.Var<Node>("x");
                r.Then(t.Tag.Of(x));
                return (t.Wrap.Of(x), t.Add.Of(x, x));
            }));

            Assert.Contains("define adds variables and conditions (When, Where) only", e.Message);
            Assert.Empty(t.Rules.Rules);
        }

        [Fact]
        public void ALocalBiRewriteRewritesOnlyInItsScope()
        {
            var t = new NodeTheory();
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            var sibling = t.Root.CreateChild();

            var (forward, backward) = child.DefineBiRewrite<Node>(t.Rules, "zero", r =>
            {
                var x = r.Var<Node>("x");
                return (t.Add.Of(x, t.Lit.Of(0L)), t.Wrap.Of(x));
            });
            var plus = child.Make(t.Add.Of(t.A.Of(), t.Lit.Of(0L)));
            var other = sibling.Make(t.Add.Of(t.A.Of(), t.Lit.Of(0L)));
            child.Run(Schedule.Saturate(t.Rules));
            sibling.Run(Schedule.Saturate(t.Rules));

            Assert.Equal(new[] { forward, backward }, child.LocalRules);
            Assert.Empty(t.Rules.Rules);
            Assert.True(child.AreEqual(plus, t.Wrap.Of(t.A.Of())));
            Assert.False(sibling.TryGet(t.Wrap.Of(t.A.Of()), out _));
            Assert.True(sibling.AreEqual(other, t.Add.Of(t.A.Of(), t.Lit.Of(0L))));
        }

        [Fact]
        public void ALocalBiRewriteRefusesAnotherGraphsRuleset()
        {
            var t = new NodeTheory();
            var other = new NodeTheory();

            Assert.Throws<ArgumentException>(() => t.Root.DefineBiRewrite<Node>(other.Rules, "zero", r =>
            {
                var x = r.Var<Node>("x");
                return (t.Add.Of(x, t.Lit.Of(0L)), t.Wrap.Of(x));
            }));
        }

    }

}
