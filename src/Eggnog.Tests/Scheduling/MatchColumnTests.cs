using System;
using System.Collections.Generic;
using System.Linq;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Scheduling
{

    /// <summary>
    /// The columns of the matches a scheduler is offered. The equal matches a step chooses are one row of the rule's
    /// worklist, so the columns decide how often a scheduled rule fires. egglog's are the variables the head is left to
    /// read (<c>get_free_vars</c>, src/core.rs:527-572) once each equality has replaced a variable by its other side,
    /// and each repeated call's result the first's (<c>canonicalize</c> and <c>remove_dup_vars</c>,
    /// src/core.rs:933-1081): a column for each class of the body's terms that the head reads or that a replacement
    /// leaves, unless it ends in a literal. The numbers are egglog's at 5e655cae for the same rule over the same facts,
    /// unless a test says otherwise.
    /// </summary>
    public sealed class MatchColumnTests
    {

        [Theory]
        [InlineData("(R x) (S y)", 2, 1, 2, 1)]
        [InlineData("(R x) (= e (Add a b))", 2, 2, 2, 2)]
        [InlineData("(R x) (S y) (= z (f y))", 1, 2, 2, 2)]
        [InlineData("(R x) (S y) (= y z)", 2, 2, 2, 2)]
        [InlineData("(R x) (S y) (= y 1)", 1, 1, 1, 1)]
        [InlineData("(R x) (Foo (Add a b)) (Bar (Add a b))", 1, 2, 2, 2)]
        [InlineData("(R x) (S y) (S y)", 2, 2, 2, 2)]
        [InlineData("(R x) (Foo (Add a b)) (Bar (Add c d)) (= a c) (= b d)", 1, 4, 2, 2)]
        public void ARuleFiresOncePerMatchThatDiffersInAColumn(string body, long plain, int columns, int offered, long scheduled)
        {
            Assert.Equal(new MatchCounts(plain, columns, offered, scheduled), Run(t => t.DefineRule(body)));
        }

        /// <summary>
        /// A subsuming rewrite reads the variables of the calls inside its left side, whose arguments egglog's head
        /// evaluates again (src/ast/desugar.rs:320-334): two <c>Mul</c> rows of one class are two matches of
        /// <c>(rewrite (Add (Mul a b) c) (F c) :subsume)</c> and one of the plain rewrite. A column that is no
        /// variable's, such as the class of the call of <c>Mul</c>, answers to its label.
        /// </summary>
        [Fact]
        public void ASubsumingRewriteIsOfferedEachRowOfTheCallsInItsLeftSide()
        {
            static MatchCounts Rewrite(bool subsume) => Run(
                t =>
                {
                    var product = t.Mul.Of(t.Num.Of(1L), t.Num.Of(2L));
                    t.Root.Make(t.Add.Of(product, t.Num.Of(5L)));
                    t.Root.Assume(product.Is(t.Mul.Of(t.Num.Of(3L), t.Num.Of(4L))));
                    t.Rules.DefineRule("rewrite", rule =>
                    {
                        var (a, b, c) = rule.Vars<Node, Node, Node>("a", "b", "c");
                        rule.Rewrite(t.Add.Of(t.Mul.Of(a, b), c), t.Wrap.Of(c), subsume);
                    });
                },
                matches => Assert.All(matches.Variables, name => Assert.IsType<Node>(matches[0].Get(name))));

            Assert.Equal(2, Rewrite(subsume: true).Offered);
            Assert.Equal(1, Rewrite(subsume: false).Offered);
        }

        /// <summary>
        /// A subsuming rewrite reads a class that the caller holds inside its left side as it reads the variables
        /// there.
        /// </summary>
        [Fact]
        public void ASubsumingRewriteHasAColumnForAClassItsLeftSideHolds()
        {
            // (rewrite (Add (Mul a $v) c) (F c) :subsume): the class it rewrites, c, a and $v, as in egglog, and the
            // class of the call of Mul, which the head reads only here
            var counts = Run(t =>
            {
                var held = t.Root.Make(t.Num.Of(7L));
                t.Root.Make(t.Add.Of(t.Mul.Of(t.Num.Of(1L), held), t.Num.Of(5L)));
                t.Rules.DefineRule("rewrite", rule =>
                {
                    var (a, c) = rule.Vars<Node, Node>("a", "c");
                    rule.Rewrite(t.Add.Of(t.Mul.Of(a, held), c), t.Wrap.Of(c), subsume: true);
                });
            });

            Assert.Equal(new MatchCounts(0, 5, 1, 0), counts);
        }

        /// <summary>
        /// A class the caller holds is a global in egglog, whose value a head that uses it takes from the match
        /// (src/ast/remove_globals.rs:130-186): it has a column, one however often the head uses it, and here the only
        /// one.
        /// </summary>
        [Fact]
        public void AClassTheHeadHoldsHasAColumn()
        {
            // (rule ((S y)) ((set (count 1) 1) (Seen $v) (Seen (F $v))))
            var counts = Run(t =>
            {
                var held = t.Root.Make(t.Num.Of(7L));
                t.Rules.DefineRule("rule", rule =>
                {
                    rule.When(t.S.Of(rule.Var<long>("y")));
                    rule.Then(t.Count.Of(1L).Is(1L), t.Seen.Of(held), t.Seen.Of(t.Wrap.Of(held)));
                });
            });

            Assert.Equal(new MatchCounts(2, 1, 2, 1), counts);
        }

        /// <summary>
        /// Each use of a held class in a body is a call of its global, and a repeated call has a column; one alone has
        /// none, since nothing reads its result.
        /// </summary>
        [Fact]
        public void AClassTheBodyHoldsTwiceHasAColumn()
        {
            // (rule ((S x) (Foo $v) (Bar $v)) ((set (count x) 1))), and without (Bar $v)
            static MatchCounts Hold(bool twice) => Run(t =>
            {
                var held = t.Root.Make(t.Num.Of(7L));
                t.Root.Assume(t.Foo.Of(held), t.Bar.Of(held));
                t.Rules.DefineRule("rule", rule =>
                {
                    var x = rule.Var<long>("x");
                    rule.When(t.S.Of(x), t.Foo.Of(held));
                    if (twice)
                        rule.When(t.Bar.Of(held));

                    rule.Then(t.Count.Of(x).Is(1L));
                });
            });

            Assert.Equal(new MatchCounts(2, 1, 2, 2), Hold(twice: false));
            Assert.Equal(new MatchCounts(2, 2, 2, 2), Hold(twice: true));
        }

        /// <summary>
        /// A container constant is the call egglog writes it as, so a repeated one has a column, and so has one that is
        /// equated with itself, where an equality of one literal with itself leaves nothing.
        /// </summary>
        [Fact]
        public void AContainerConstantStatedTwiceHasAColumn()
        {
            // (rule ((S x) (Has (set-of 1 2)) (Too (set-of 1 2))) ((set (count x) 1))), and without (Too (set-of 1 2))
            static MatchCounts Hold(bool twice) => Run(t =>
            {
                var has = t.Graph.DefineRelation<Set<long>>("Has");
                var too = t.Graph.DefineRelation<Set<long>>("Too");
                t.Root.Assume(has.Of(Set.Of([1L, 2L])), too.Of(Set.Of([1L, 2L])));
                t.Rules.DefineRule("rule", rule =>
                {
                    var x = rule.Var<long>("x");
                    rule.When(t.S.Of(x), has.Of(Set.Of([1L, 2L])));
                    if (twice)
                        rule.When(too.Of(Set.Of([1L, 2L])));

                    rule.Then(t.Count.Of(x).Is(1L));
                });
            });

            Assert.Equal(new MatchCounts(2, 1, 2, 2), Hold(twice: false));
            Assert.Equal(new MatchCounts(2, 2, 2, 2), Hold(twice: true));

            // (rule ((S x) (= (set-of 1 2) (set-of 1 2))) ((set (count x) 1)))
            var equated = Run(t => t.Rules.DefineRule("rule", rule =>
            {
                var x = rule.Var<long>("x");
                rule.When(t.S.Of(x), ((Term<Set<long>>)Set.Of([1L, 2L])).Is(Set.Of([1L, 2L])));
                rule.Then(t.Count.Of(x).Is(1L));
            }));

            Assert.Equal(new MatchCounts(2, 2, 2, 2), equated);
        }

        /// <summary>
        /// A map constant is egglog's chain of calls, each of which inserts an entry into the map of those before it,
        /// from <c>(map-empty)</c> on (src/sort/map.rs:157-171). So two maps share the calls of the entries that both
        /// begin with, and each shared call has a column, which is enough to schedule a rule whose head reads
        /// nothing.
        /// </summary>
        [Fact]
        public void TwoMapConstantsShareTheCallsOfTheEntriesTheyBeginWith()
        {
            // (rule ((S x) (Has first) (Too second)) ((set (count 1) 1))), or ((set (count x) 1))
            static MatchCounts Hold(Map<long, long> first, Map<long, long> second, bool read = false) => Run(t =>
            {
                t.Graph.Values.RegisterMap<long, long>();
                var has = t.Graph.DefineRelation<Map<long, long>>("Has");
                var too = t.Graph.DefineRelation<Map<long, long>>("Too");
                t.Root.Assume(has.Of(first), too.Of(second));
                t.Rules.DefineRule("rule", rule =>
                {
                    var x = rule.Var<long>("x");
                    rule.When(t.S.Of(x), has.Of(first), too.Of(second));
                    rule.Then(t.Count.Of(read ? x : 1L).Is(1L));
                });
            });

            var one = Map.Of((1L, 1L));
            var three = Map.Of((1L, 1L), (3L, 3L));

            Assert.Equal(new MatchCounts(1, 1, 1, 1), Hold(one, Map.Of((2L, 1L))));
            Assert.Equal(new MatchCounts(1, 2, 1, 1), Hold(one, three));
            Assert.Equal(new MatchCounts(1, 2, 1, 1), Hold(Map.Of((1L, 1L), (2L, 2L)), three));
            Assert.Equal(new MatchCounts(2, 3, 2, 2), Hold(one, one, read: true));
        }

        /// <summary>
        /// The calls inside a constant count as the constant's own does, so of a repeated constant each has a column.
        /// The library makes the whole constant only: the column of a call inside it holds the unit value, where
        /// egglog's holds the number.
        /// </summary>
        [Fact]
        public void TheCallsInsideARepeatedConstantHaveColumns()
        {
            // (rule ((S x) (Has r) (Too r)) ((set (count x) 1))), r being (bigrat (from-string "3") (from-string "4"))
            var ratio = new BigRational(3, 4);
            var values = new List<object>();
            var counts = Run(
                t =>
                {
                    var has = t.Graph.DefineRelation<BigRational>("Has");
                    var too = t.Graph.DefineRelation<BigRational>("Too");
                    t.Root.Assume(has.Of(ratio), too.Of(ratio));
                    t.Rules.DefineRule("rule", rule =>
                    {
                        var x = rule.Var<long>("x");
                        rule.When(t.S.Of(x), has.Of(ratio), too.Of(ratio));
                        rule.Then(t.Count.Of(x).Is(1L));
                    });
                },
                matches => values.AddRange(matches.Variables.Skip(1).Select(name => matches[0].Get(name))));

            Assert.Equal(new MatchCounts(2, 4, 2, 2), counts);
            Assert.Equal(new object[] { default(ValueTuple), default(ValueTuple), ratio }, values);
        }

        /// <summary>
        /// A primitive's call stated twice has a column for its result, which tells matches apart that agree on what
        /// the head reads.
        /// </summary>
        [Fact]
        public void APrimitivesCallStatedTwiceHasAColumn()
        {
            // (rule ((R x) (S y) (< (+ y 1) 10) (< 0 (+ y 1))) ((set (count x) 1))), and without the second filter
            static MatchCounts Compute(bool twice) => Run(t => t.Rules.DefineRule("rule", rule =>
            {
                var (x, y) = rule.Vars<long, long>("x", "y");
                rule.When(t.R.Of(x), t.S.Of(y));
                rule.Where(Int64Primitives.Less.Of(Int64Primitives.Add.Of(y, 1L), 10L));
                if (twice)
                    rule.Where(Int64Primitives.Less.Of(0L, Int64Primitives.Add.Of(y, 1L)));

                rule.Then(t.Count.Of(x).Is(1L));
            }));

            Assert.Equal(new MatchCounts(2, 1, 2, 1), Compute(twice: false));
            Assert.Equal(new MatchCounts(2, 2, 2, 2), Compute(twice: true));
        }

        /// <summary>
        /// A condition without a fallible form is a call whose result egglog's <c>guard</c> takes. Stated twice it
        /// has a column for the call's result and one for the guard's; named and then guarded it has the first, which
        /// answers to the name.
        /// </summary>
        /// <param name="named">Whether the condition is named and guarded, rather than guarded twice.</param>
        /// <param name="columns">The columns of a match.</param>
        [Theory]
        [InlineData(false, 3)]
        [InlineData(true, 2)]
        public void AConditionReadTwiceHasAColumn(bool named, int columns)
        {
            // (rule ((R x) (S y) (guard (bool-< y 10)) (guard (bool-< y 10))) ((set (count x) 1))), and with
            // (= b (bool-< y 10)) (guard b) in place of the two guards
            var small = Primitive.Create<long, bool>("small", static y => y < 10L);
            var counts = Run(
                t => t.Rules.DefineRule("rule", rule =>
                {
                    var (x, y) = rule.Vars<long, long>("x", "y");
                    var b = rule.Var<bool>("b");
                    rule.When(t.R.Of(x), t.S.Of(y));
                    if (named)
                        rule.When(b.Is(small.Of(y)));
                    else
                        rule.Where(small.Of(y));

                    rule.Where(named ? b : small.Of(y));
                    rule.Then(t.Count.Of(x).Is(1L));
                }),
                matches =>
                {
                    if (named)
                        Assert.True(matches[0].Get<bool>("b"));
                });

            Assert.Equal(new MatchCounts(2, columns, 2, 1), counts);
        }

        /// <summary>
        /// A filter and a disequality are calls whose result is egglog's unit value: one stated twice has a column for
        /// it, the same in every match, which is enough to schedule a rule whose head reads nothing.
        /// </summary>
        /// <param name="filter">Whether the repeated fact is the filter.</param>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AFilterOrADisequalityStatedTwiceHasAColumn(bool filter)
        {
            // (rule ((S y) (< y 10) (< y 10)) ((set (count 1) 1))), and with (!= y 5) in place of (< y 10)
            MatchCounts Test(int times) => Run(t => t.Rules.DefineRule("rule", rule =>
            {
                var y = rule.Var<long>("y");
                rule.When(t.S.Of(y));
                for (var i = 0; i < times; i++)
                {
                    if (filter)
                        rule.Where(Int64Primitives.Less.Of(y, 10L));
                    else
                        rule.When(y.IsNot(5L));
                }

                rule.Then(t.Count.Of(1L).Is(1L));
            }));

            Assert.Equal(new MatchCounts(2, 0, 0, null), Test(times: 1));
            Assert.Equal(new MatchCounts(2, 1, 2, 1), Test(times: 2));
        }

        /// <summary>
        /// A disequality and a filter by <see cref="Primitives.NotEqual{T}"/> are one call in egglog, its <c>!=</c>,
        /// so a rule that states both states it twice.
        /// </summary>
        [Fact]
        public void ADisequalityAndAFilterByItsPrimitiveAreOneCall()
        {
            // (rule ((S y) (!= y 5) (!= y 5)) ((set (count 1) 1)))
            var counts = Run(t => t.Rules.DefineRule("rule", rule =>
            {
                var y = rule.Var<long>("y");
                rule.When(t.S.Of(y), y.IsNot(5L));
                rule.Where(Primitives.NotEqual<long>().Of(y, 5L));
                rule.Then(t.Count.Of(1L).Is(1L));
            }));

            Assert.Equal(new MatchCounts(2, 1, 2, 1), counts);
        }

        /// <summary>
        /// A filter on a condition and a call of <see cref="BooleanPrimitives.Guard"/> on it are one call in egglog,
        /// its <c>guard</c>, so a rule that states both states it twice, also where a variable has the call's result or
        /// a fact takes it. A result that is equated with the unit value is a literal, which has no column.
        /// </summary>
        /// <param name="first">How the body states the guard first.</param>
        /// <param name="second">How it states it again.</param>
        /// <param name="columns">The columns of a match; none for a rule that is refused.</param>
        [Theory]
        [InlineData("filter", "call", 1)]
        [InlineData("call", "filter", 1)]
        [InlineData("named", "filter", 1)]
        [InlineData("argument", "filter", 1)]
        [InlineData("unit", "filter", 0)]
        public void AFilterAndACallOfGuardAreOneCall(string first, string second, int columns)
        {
            // (rule ((HasB b) (guard b) (guard b)) ((set (count 1) 1))) over (HasB true), (HasB false) and (HasU ()),
            // and with (= u (guard b)), (HasU (guard b)) or (= (guard b) ()) in place of the first guard
            var counts = Run(
                t =>
                {
                    var hasB = t.Graph.DefineRelation<bool>("HasB");
                    var hasU = t.Graph.DefineRelation<ValueTuple>("HasU");
                    t.Root.Assume(hasB.Of(true), hasB.Of(false), hasU.Of(default(ValueTuple)));
                    t.Rules.DefineRule("rule", rule =>
                    {
                        var b = rule.Var<bool>("b");
                        rule.When(hasB.Of(b), State(first), State(second));
                        rule.Then(t.Count.Of(1L).Is(1L));

                        Fact State(string form) => form switch
                        {
                            "filter" => Fact.True(b),
                            "call" => Fact.Exists(BooleanPrimitives.Guard.Of(b)),
                            "named" => rule.Var<ValueTuple>("u").Is(BooleanPrimitives.Guard.Of(b)),
                            "argument" => hasU.Of(BooleanPrimitives.Guard.Of(b)),
                            "unit" => BooleanPrimitives.Guard.Of(b).Is(default(ValueTuple)),
                            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null),
                        };
                    });
                },
                matches =>
                {
                    if (first == "named")
                        Assert.Equal(default(ValueTuple), matches[0].Get("u"));
                });

            Assert.Equal(columns == 0 ? new MatchCounts(1, 0, 0, null) : new MatchCounts(1, columns, 1, 1), counts);
        }

        /// <summary>
        /// A relation's row has no id here, where egglog's fact is a call with one: the arguments of a fact stated
        /// twice have columns in its place, and tell the same matches apart. A fact without a variable has one column
        /// of the same value in every match, as egglog's id is there.
        /// </summary>
        [Fact]
        public void TheArgumentsOfARepeatedFactStandInForItsRow()
        {
            // (rule ((R x) (P y z) (P y z)) ((set (count x) 1))), where egglog has two columns, x and the row
            IReadOnlyList<string> names = [];
            var pair = Run(
                t => t.Rules.DefineRule("rule", rule =>
                {
                    var (x, y, z) = rule.Vars<long, long, long>("x", "y", "z");
                    rule.When(t.R.Of(x), t.P.Of(y, z), t.P.Of(y, z));
                    rule.Then(t.Count.Of(x).Is(1L));
                }),
                matches => names = matches.Variables);

            Assert.Equal(new MatchCounts(2, 3, 2, 2), pair);
            Assert.Equal(new[] { "x", "y", "z" }, names);

            // (rule ((S y) (Nil) (Nil)) ((set (count 1) 1))), and with (R 1) in place of (Nil)
            foreach (var number in new[] { false, true })
            {
                var constant = Run(t => t.Rules.DefineRule("rule", rule =>
                {
                    var fact = number ? t.R.Of(1L) : t.Nil.Of();
                    rule.When(t.S.Of(rule.Var<long>("y")), fact, fact);
                    rule.Then(t.Count.Of(1L).Is(1L));
                }));

                Assert.Equal(new MatchCounts(2, 1, 2, 1), constant);
            }
        }

        /// <summary>
        /// An equality of variables that no fact binds leaves no column: they have no value. egglog refuses the rule.
        /// </summary>
        [Fact]
        public void AnEqualityOfVariablesNothingBindsLeavesNoColumn()
        {
            var counts = Run(t => t.DefineRule("(R x) (= y z)"), matches => Assert.Throws<ArgumentException>(() => matches[0].Get("y")));

            Assert.Equal(new MatchCounts(1, 1, 1, 1), counts);
        }

        /// <summary>
        /// A match answers to each declared variable it has a value for: to every variable of a column's class, and to
        /// one an equality binds to a constant. egglog's <c>get_value</c> (src/scheduler.rs:53-59) panics on a variable
        /// that a replacement removed, here <c>y</c>, <c>w</c> and <c>e</c>, though its documentation promises the
        /// value.
        /// </summary>
        [Fact]
        public void AMatchAnswersToEachVariableItHasAValueFor()
        {
            // (rule ((R x) (S y) (= y z) (= w 5) (= e $v) (P u 1)) ((set (count x) 1)))
            var seen = new List<long>();
            Run(
                t =>
                {
                    var held = t.Root.Make(t.Num.Of(7L));
                    t.Rules.DefineRule("rule", rule =>
                    {
                        var (x, y, z, w) = rule.Vars<long, long, long, long>("x", "y", "z", "w");
                        var (e, u) = rule.Vars<Node, long>("e", "u");
                        rule.When(t.R.Of(x), t.S.Of(y), y.Is(z), w.Is(5L), e.Is(held), t.P.Of(u, 1L));
                        rule.Then(t.Count.Of(x).Is(1L));
                    });
                },
                matches =>
                {
                    Assert.Equal(new[] { "x", "y", "e" }, matches.Variables);
                    for (var i = 0; i < matches.Count; i++)
                    {
                        Assert.Equal(1L, matches[i].Get<long>("x"));
                        Assert.Equal(matches[i].Get<long>("y"), matches[i].Get<long>("z"));
                        Assert.Equal(5L, matches[i].Get<long>("w"));
                        Assert.IsType<Node>(matches[i].Get("e"));
                        seen.Add(matches[i].Get<long>("y"));
                    }

                    Assert.Throws<ArgumentException>(() => matches[0].Get("u"));
                });

            seen.Sort();
            Assert.Equal(new[] { 1L, 2L }, seen);
        }

        /// <summary>
        /// A rewrite's class variable has no name that a variable of the rule's could meet: a user's <c>$rw0</c> stands
        /// beside two rewrites, and a match answers to it with its own value rather than with the class of the rewrite
        /// that renders so.
        /// </summary>
        [Fact]
        public void AVariableMayBeNamedAsARewritesClassRenders()
        {
            var seen = new List<object>();
            var counts = Run(
                t =>
                {
                    t.Root.Make(t.Mul.Of(t.Num.Of(1L), t.Num.Of(2L)));
                    t.Rules.DefineRule("rule", rule =>
                    {
                        var (a, b) = rule.Vars<Node, Node>("a", "b");
                        rule.Rewrite(t.Mul.Of(a, b), t.Mul.Of(b, a));
                        rule.Rewrite(t.Add.Of(a, b), t.Add.Of(b, a));
                        var own = rule.Var<long>("$rw0");
                        rule.When(t.S.Of(own));
                        rule.Then(t.Count.Of(own).Is(1L));
                    });
                },
                matches =>
                {
                    Assert.Equal(matches.TupleLength, matches.Variables.Count);
                    for (var i = 0; i < matches.Count; i++)
                        seen.Add(matches[i].Get("$rw0"));
                });

            Assert.Equal(new MatchCounts(2, 5, 2, 2), counts);
            Assert.Equal(new HashSet<object> { 1L, 2L }, new HashSet<object>(seen));
        }

        /// <summary>
        /// A label does not answer for a variable of the rule that has its name and no value in the match.
        /// </summary>
        [Fact]
        public void ALabelDoesNotAnswerForAVariableWithoutAValue()
        {
            // (rule ((R x) (S y) (f y) (f y)) ((set (count x) 1))), and a variable with the label of (f y) for its name
            var counts = Run(
                t => t.Rules.DefineRule("rule", rule =>
                {
                    var (x, y, _) = rule.Vars<long, long, long>("x", "y", "$f2");
                    rule.When(t.R.Of(x), t.S.Of(y), Fact.Exists(t.F.Of(y)), Fact.Exists(t.F.Of(y)));
                    rule.Then(t.Count.Of(x).Is(1L));
                }),
                matches =>
                {
                    Assert.Equal(new[] { "x", "$f2" }, matches.Variables);
                    var e = Assert.Throws<ArgumentException>(() => matches[0].Get("$f2"));
                    Assert.Contains("no value for '$f2'; its columns are x, $f2.", e.Message, StringComparison.Ordinal);
                });

            Assert.Equal(new MatchCounts(1, 2, 2, 2), counts);
        }

        /// <summary>
        /// A held class is its canonical member wherever the scope that steps reads it: in a match held back over a
        /// union of the class, in the worklist's row, and in the action rule that fires the row and deletes it. So the
        /// matches fire once, and nothing is left for the next step, at the root and in a child that made the union.
        /// egglog offers as many matches at each step, but fires twice: the matches it held back keep the id they were
        /// found with, which the union displaced.
        /// </summary>
        /// <param name="child">Whether a child steps after the union, rather than the root.</param>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AMatchOfAHeldClassIsHeldBackOverAUnion(bool child)
        {
            // (rule ((S y)) ((Seen $v))), and between its steps (union $u $v), $u the older class
            var t = new FiringTheory();
            var older = t.Root.Make(t.Num.Of(0L));
            var held = t.Root.Make(t.Num.Of(7L));
            t.Root.Assume(t.S.Of(1L), t.S.Of(2L));
            var rule = t.Rules.DefineRule("rule", rule =>
            {
                rule.When(t.S.Of(rule.Var<long>("y")));
                rule.Then(t.Seen.Of(held));
            });
            var offered = new List<int>();
            var scheduler = t.Graph.AddScheduler(new DelegateScheduler((_, matches) =>
            {
                offered.Add(matches.Count);
                if (offered.Count > 1)
                    matches.ChooseAll();

                return true;
            }));
            t.Root.Run(Schedule.RunWith(scheduler, t.Rules));
            Assert.Equal(0, t.Root.CountRows(t.Seen));

            var scope = t.Root;
            if (child)
            {
                t.Root.Freeze();
                scope = t.Root.CreateChild();
            }

            scope.Assume(((Term<Node>)held).Is(older));
            var second = scope.Run(Schedule.RunWith(scheduler, t.Rules));
            var third = scope.Run(Schedule.RunWith(scheduler, t.Rules));

            // The union changes the row of the held class's global, so the query finds both matches again, beside those
            // left.
            Assert.Equal(new[] { 2, 4, 0 }, offered);
            Assert.Equal(1L, second.Rules[rule].Matches);
            Assert.Equal(0L, third.Rules[rule].Matches);
            Assert.True(scope.Check(t.Seen.Of(older)));
            Assert.Equal(1, scope.CountRows(t.Seen));
        }

        /// <summary>
        /// Runs one rule over the facts <c>(R 1)</c>, <c>(S 1)</c>, <c>(S 2)</c>, <c>(P 1 1)</c>, <c>(P 2 2)</c>,
        /// <c>(Nil)</c>, <c>(set (f 1) 10)</c>, <c>(set (f 2) 20)</c>, and <c>(Foo n)</c> and <c>(Bar n)</c> for
        /// <c>n</c> of <c>(Add (Num 1) (Num 2))</c> and <c>(Add (Num 3) (Num 4))</c>.
        /// </summary>
        /// <param name="define">Adds the facts of its own and defines the rule.</param>
        /// <param name="look">Looks at the matches offered; <c>null</c> for nothing.</param>
        /// <returns>How often the rule fired.</returns>
        static MatchCounts Run(Action<FiringTheory> define, Action<RuleMatches>? look = null) => FiringTheory.Run(
            t =>
            {
                var one = t.Add.Of(t.Num.Of(1L), t.Num.Of(2L));
                var two = t.Add.Of(t.Num.Of(3L), t.Num.Of(4L));
                t.Root.Assume(
                    t.R.Of(1L), t.S.Of(1L), t.S.Of(2L), t.P.Of(1L, 1L), t.P.Of(2L, 2L), t.Nil.Of(), t.F.Of(1L).Is(10L), t.F.Of(2L).Is(20L),
                    t.Foo.Of(one), t.Foo.Of(two), t.Bar.Of(one), t.Bar.Of(two));
                define(t);
            },
            look);

    }

}
