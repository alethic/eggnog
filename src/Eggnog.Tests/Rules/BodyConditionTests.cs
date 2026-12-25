using System;

using Xunit;

namespace Eggnog.Tests.Rules
{

    /// <summary>
    /// A condition of a body keeps the matches that it drops from the calls that the body states after it, however it
    /// is stated: egglog runs a query's primitives after its join, in the order of its atoms, and none of them for a
    /// match that one before it dropped (egglog-bridge/src/rule.rs:448-470, 742-754).
    /// </summary>
    public sealed class BodyConditionTests
    {

        static readonly Primitive<long, bool> Zero = Primitive.Create<long, bool>("zero", static x => x == 0);
        static readonly Primitive<long, bool> NonZero = Primitive.Create<long, bool>("nonzero", static x => x != 0);
        static readonly Primitive<bool, bool> Not = Primitive.Create<bool, bool>("negate", static x => x == false);

        /// <summary>
        /// Throws on 0, as egglog's <c>log2</c> panics there.
        /// </summary>
        static readonly Primitive<long, long> TenOver = Primitive.Create<long, long>("ten-over", static x => 10 / x);

        /// <summary>
        /// A rule and a query over <c>S</c> of 0, 1 and 2 call <c>ten-over</c> on 1 and 2 only. egglog does so for the
        /// same bodies with <c>(not (bool-&lt;= y 0))</c> as the condition and <c>(= z (log2 y))</c> after it.
        /// </summary>
        /// <param name="form">How the body states the condition.</param>
        [Theory]
        [InlineData("once")]
        [InlineData("twice")]
        [InlineData("then named")]
        [InlineData("named, then guarded")]
        [InlineData("over another call")]
        public void AConditionKeepsItsMatchesFromTheCallsAfterIt(string form)
        {
            var graph = new EGraph();
            var s = graph.DefineRelation<long>("S");
            var p = graph.DefineRelation<long, long>("P");
            var rules = graph.DefineRuleset("rules");
            rules.DefineRule("rule", r =>
            {
                var (y, z) = r.Vars<long, long>("y", "z");
                r.When(s.Of(y));
                r.When(Condition(form, y, () => r.Var<bool>("c")));
                r.When(z.Is(TenOver.Of(y)));
                r.Then(p.Of(y, z));
            });
            var query = graph.DefineQuery("query", q =>
            {
                var (y, z) = q.Vars<long, long>("y", "z");
                q.When(s.Of(y));
                q.When(Condition(form, y, () => q.Var<bool>("c")));
                q.When(z.Is(TenOver.Of(y)));
            });
            graph.Root.Assume(s.Of(0L), s.Of(1L), s.Of(2L));

            Assert.Equal(2, graph.Root.Count(query));
            graph.Root.Run(rules);

            Assert.Equal(2, graph.Root.CountRows(p));
            Assert.True(graph.Root.Check(p.Of(1L, 10L), p.Of(2L, 5L)));
        }

        /// <summary>
        /// Gets the facts that state that <paramref name="y"/> is not 0.
        /// </summary>
        /// <param name="form">How they state it.</param>
        /// <param name="y">The variable.</param>
        /// <param name="named">Declares a variable for the condition.</param>
        static Fact[] Condition(string form, Var<long> y, Func<Var<bool>> named)
        {
            switch (form)
            {
                case "once":
                    return [Fact.True(NonZero.Of(y))];
                case "twice":
                    return [Fact.True(NonZero.Of(y)), Fact.True(NonZero.Of(y))];
                case "then named":
                    return [Fact.True(NonZero.Of(y)), named().Is(NonZero.Of(y))];
                case "named, then guarded":
                    var condition = named();
                    return [condition.Is(NonZero.Of(y)), Fact.True(condition)];
                case "over another call":
                    return [Fact.True(Not.Of(Zero.Of(y)))];
                default:
                    throw new ArgumentOutOfRangeException(nameof(form), form, null);
            }
        }

    }

}
