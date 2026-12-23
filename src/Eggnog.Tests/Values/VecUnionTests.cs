using System;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Values
{

    /// <summary>
    /// egglog's <c>vec-union</c>, the write primitive of a vector of an eq sort: a port of tests/vec.egg at 5e655cae,
    /// lines 45-62, and where it runs and does not.
    /// </summary>
    public sealed class VecUnionTests
    {

        sealed class Theory
        {

            public Theory()
            {
                Graph.DefineSort<Node>("X");
                Graph.Values.RegisterVec<Node>();
                A = Graph.DefineConstructor<Node>("a");
                B = Graph.DefineConstructor<Node>("b");
                P = Graph.DefineFunction<Vec<Node>>("p");
                Q = Graph.DefineFunction<Vec<Node>>("q");
                Root.Assume(P.Of().Is(Primitives.VecOf<Node>().Of(A.Of())), Q.Of().Is(Primitives.VecOf<Node>().Of(B.Of())));
            }

            public EGraph Graph { get; } = new();

            public Scope Root => Graph.Root;

            public Constructor<Node> A { get; }

            public Constructor<Node> B { get; }

            public Function<Vec<Node>> P { get; }

            public Function<Vec<Node>> Q { get; }

            public bool Merged => Root.AreEqual(Root.Make(A.Of()), Root.Make(B.Of()));

        }

        [Fact]
        public void AnActionUnionsTheVectorsClasses()
        {
            // (push) (vec-union $p $q) (check (= $p $q)) (check (= (a) (b))) (pop): the union run for its effect alone,
            // in a push level of the root, whose pop leaves the root as the push found it.
            var t = new Theory();
            Assert.False(t.Root.Check(t.P.Of().Is(t.Q.Of())));
            var before = ScopeFacts.Of(t.Root);

            t.Graph.Push();
            t.Root.Assume(Fact.Exists(Primitives.VecUnion<Node>().Of(t.P.Of(), t.Q.Of())));

            Assert.True(t.Root.Check(t.P.Of().Is(t.Q.Of())));
            Assert.True(t.Merged);
            t.Graph.Pop();

            Assert.Equal(before, ScopeFacts.Of(t.Root));
            Assert.False(t.Root.Check(t.P.Of().Is(t.Q.Of())));
            Assert.False(t.Merged);
        }

        [Fact]
        public void AWriteUnionsTheVectorsClasses()
        {
            // The union written as a value: (set (u) (vec-union $p $q)).
            var t = new Theory();
            var u = t.Graph.DefineFunction<Vec<Node>>("u");
            t.Root.Assume(u.Of().Is(Primitives.VecUnion<Node>().Of(t.P.Of(), t.Q.Of())));

            Assert.True(t.Root.Check(t.P.Of().Is(t.Q.Of())));
            Assert.True(t.Merged);
            Assert.True(t.Root.Check(u.Of().Is(t.P.Of())));
        }

        [Fact]
        public void VectorsOfTwoLengthsHaveNoUnion()
        {
            // (fail (vec-union (vec-of (a)) (vec-of (b) (a)))).
            var t = new Theory();
            var of = Primitives.VecOf<Node>();
            Assert.Throws<RuleEvaluationException>(() =>
                t.Root.Assume(Fact.Exists(Primitives.VecUnion<Node>().Of(of.Of(t.A.Of()), of.Of(t.B.Of(), t.A.Of())))));
            Assert.False(t.Merged);
            Assert.False(t.Root.IsFaulted);
        }

        [Fact]
        public void AMergeOfVectorsUnionsThem()
        {
            // (function ff () VX :merge (vec-union old new)) (set (ff) $p) (set (ff) $q) (check (= $p $q)) (check (= (a) (b))).
            var t = new Theory();
            var ff = t.Graph.DefineFunction<Vec<Node>>("ff", FunctionMerge.Expression<Vec<Node>>((old, @new) => Primitives.VecUnion<Node>().Of(old, @new)));
            t.Root.Assume(ff.Of().Is(t.P.Of()));
            t.Root.Assume(ff.Of().Is(t.Q.Of()));

            Assert.True(t.Root.Check(t.P.Of().Is(t.Q.Of())));
            Assert.True(t.Merged);
        }

        [Fact]
        public void ARuleHeadUnionsTheVectorsClasses()
        {
            var t = new Theory();
            var u = t.Graph.DefineFunction<Vec<Node>>("u");
            var rules = t.Graph.DefineRuleset("rules");
            var rule = rules.DefineRule("union", r =>
            {
                var (x, y) = r.Vars<Vec<Node>, Vec<Node>>("x", "y");
                r.When(x.Is(t.P.Of()), y.Is(t.Q.Of()));
                r.Then(u.Of().Is(Primitives.VecUnion<Node>().Of(x, y)));
            });
            Assert.Equal("(rule ((= x (p)) (= y (q))) ((set (u) (vec-union x y))) :ruleset rules)", rule.ToString());

            t.Root.Run(Schedule.Run(rules));

            Assert.True(t.Merged);
            Assert.True(t.Root.Check(u.Of().Is(t.Q.Of())));
        }

        [Fact]
        public void AUnionThatConflictsStandsAndFailsTheFactAfterItsRebuild()
        {
            // (function g (X) i64 :no-merge) (set (g (a)) 1) (set (g (b)) 2): the union of a and b gives g two values, and
            // egglog's rebuild after the command panics; probe v1.egg: the union stands, the rebuild keeps g's row of 1,
            // and the command's own write of u stands.
            var t = new Theory();
            var g = t.Graph.DefineFunction<Node, long>("g");
            var u = t.Graph.DefineFunction<Vec<Node>>("u");
            t.Root.Assume(g.Of(t.A.Of()).Is(1L), g.Of(t.B.Of()).Is(2L));

            Assert.Throws<FactConflictException>(() => t.Root.Assume(u.Of().Is(Primitives.VecUnion<Node>().Of(t.P.Of(), t.Q.Of()))));

            Assert.False(t.Root.IsFaulted);
            Assert.True(t.Merged);
            Assert.True(t.Root.Check(u.Of().Is(t.P.Of())));
            Assert.Equal(1, t.Root.CountRows(g));
            Assert.Equal(1L, t.Root.Get(g.Of(t.B.Of())));
        }

        [Fact]
        public void AMergeOfVectorsIsSimulatedByTheBatch()
        {
            // The vec-union merge's unions are the batch's: a conflict they make fails the fact after its rebuild, which
            // keeps the union and g's row of 1, and two lengths are refused before anything is written; egglog's commands
            // err the same ways (probe v1.egg).
            var t = new Theory();
            var g = t.Graph.DefineFunction<Node, long>("g");
            var ff = t.Graph.DefineFunction<Vec<Node>>("ff", FunctionMerge.Expression<Vec<Node>>((old, @new) => Primitives.VecUnion<Node>().Of(old, @new)));
            t.Root.Assume(g.Of(t.A.Of()).Is(1L), g.Of(t.B.Of()).Is(2L), ff.Of().Is(t.P.Of()));

            Assert.Throws<FactConflictException>(() => t.Root.Assume(ff.Of().Is(t.Q.Of())));
            Assert.True(t.Merged);
            Assert.Equal(1L, t.Root.Get(g.Of(t.B.Of())));
            var of = Primitives.VecOf<Node>();
            Assert.Throws<RuleEvaluationException>(() => t.Root.Assume(ff.Of().Is(of.Of(t.B.Of(), t.A.Of()))));

            Assert.False(t.Root.IsFaulted);
            Assert.True(t.Root.Check(ff.Of().Is(t.P.Of())));
        }

        [Fact]
        public void AFactsUnionsTakeEffectAfterIt()
        {
            // (set (u) (vec-union (vec-union (p) (q)) (vec-of (c)))) and (set (ff) (vec-union (p) (q))): egglog applies the
            // unions after the command, so nothing in it sees them.
            var t = new Theory();
            var c = t.Graph.DefineConstructor<Node>("c");
            var u = t.Graph.DefineFunction<Vec<Node>>("u");
            var union = Primitives.VecUnion<Node>();
            t.Root.Assume(u.Of().Is(union.Of(union.Of(t.P.Of(), t.Q.Of()), Primitives.VecOf<Node>().Of(c.Of()))));
            Assert.True(t.Merged);
            Assert.True(t.Root.AreEqual(t.Root.Make(t.A.Of()), t.Root.Make(c.Of())));

            var other = new Theory();
            var ff = other.Graph.DefineFunction<Vec<Node>>("ff", FunctionMerge.Expression<Vec<Node>>((old, @new) => Primitives.VecUnion<Node>().Of(old, @new)));
            other.Root.Assume(ff.Of().Is(Primitives.VecUnion<Node>().Of(other.P.Of(), other.Q.Of())));
            Assert.True(other.Merged);
        }

        [Fact]
        public void AChildUnionsVectors()
        {
            // Probe vec-union-child.egg, which egglog at 5e655cae runs clean: lines 45-62 of vec.egg, each block in a
            // push of its own: (set (u) (vec-union (p) (q))), the bare (vec-union (p) (q)) and a rule's (set (u)
            // (vec-union x y)) each make (a) and (b) one there and (p) and (q) with them; two lengths have no union; and
            // ff, which merges with vec-union, unions them too. After each pop they are apart. A child does each, but
            // for ff: only the root writes a function whose merge is not a lattice (decisions row 2), so a child refuses
            // the write before anything is written. The vector of two is the root's, made before the children, as egglog's
            // (two) is set before the pushes.
            var t = new Theory();
            var u = t.Graph.DefineFunction<Vec<Node>>("u");
            var two = t.Graph.DefineFunction<Vec<Node>>("two");
            var ff = t.Graph.DefineFunction<Vec<Node>>("ff", FunctionMerge.Expression<Vec<Node>>((old, @new) => Primitives.VecUnion<Node>().Of(old, @new)));
            var union = Primitives.VecUnion<Node>();
            var rules = t.Graph.DefineRuleset("rules");
            rules.DefineRule("union", r =>
            {
                var (x, y) = r.Vars<Vec<Node>, Vec<Node>>("x", "y");
                r.When(x.Is(t.P.Of()), y.Is(t.Q.Of()));
                r.Then(u.Of().Is(union.Of(x, y)));
            });
            t.Root.Assume(two.Of().Is(Primitives.VecOf<Node>().Of(t.B.Of(), t.A.Of())));
            var (a, b) = (t.Root.Make(t.A.Of()), t.Root.Make(t.B.Of()));
            t.Root.Freeze();

            bool Merged(Scope scope) => scope.AreEqual(a, b);

            using (var child = t.Root.CreateChild())
            {
                child.Assume(u.Of().Is(union.Of(t.P.Of(), t.Q.Of())));
                Assert.True(Merged(child));
                Assert.True(child.Check(t.P.Of().Is(t.Q.Of())));
                Assert.True(child.Check(u.Of().Is(t.P.Of())));
                child.Engine.Context.CheckInvariants();
            }

            Assert.False(Merged(t.Root));
            Assert.False(t.Root.Check(t.P.Of().Is(t.Q.Of())));
            using (var child = t.Root.CreateChild())
            {
                child.Assume(Fact.Exists(union.Of(t.P.Of(), t.Q.Of())));
                Assert.True(Merged(child));
                Assert.True(child.Check(t.P.Of().Is(t.Q.Of())));
            }

            using (var child = t.Root.CreateChild())
            {
                child.Run(Schedule.Run(rules));
                Assert.True(Merged(child));
                Assert.True(child.Check(u.Of().Is(t.Q.Of())));
            }

            using (var child = t.Root.CreateChild())
            {
                Assert.Throws<RuleEvaluationException>(() => child.Assume(Fact.Exists(union.Of(t.P.Of(), two.Of()))));
                Assert.False(Merged(child));
                var merge = Assert.Throws<InvalidOperationException>(() => child.Assume(ff.Of().Is(t.P.Of())));
                Assert.Contains("only the root may write it", merge.Message, StringComparison.Ordinal);
                Assert.False(child.IsFaulted);
                Assert.Equal(0, child.CountRows(ff));
            }

            Assert.False(Merged(t.Root));
            Assert.False(t.Root.Check(t.P.Of().Is(t.Q.Of())));
            Assert.Equal(0, t.Root.CountRows(u));
        }

        [Fact]
        public void VectorsUnionedInsideALevelAreApartAfterItsPop()
        {
            // Probe vec-union-child.egg, which egglog at 5e655cae runs clean, on one graph, each push a level of the
            // root: (set (u) (vec-union (p) (q))), the bare (vec-union (p) (q)) and a rule's (set (u) (vec-union x y))
            // each make (a) and (b) one there and (p) and (q) with them; two lengths have no union; and ff, which
            // merges with vec-union, unions them too, as the root writes a function whose merge is not a lattice. After
            // each pop they are apart, and u and ff have no row.
            var t = new Theory();
            var u = t.Graph.DefineFunction<Vec<Node>>("u");
            var ff = t.Graph.DefineFunction<Vec<Node>>("ff", FunctionMerge.Expression<Vec<Node>>((old, @new) => Primitives.VecUnion<Node>().Of(old, @new)));
            var union = Primitives.VecUnion<Node>();
            var of = Primitives.VecOf<Node>();
            var rules = t.Graph.DefineRuleset("rules");
            rules.DefineRule("union", r =>
            {
                var (x, y) = r.Vars<Vec<Node>, Vec<Node>>("x", "y");
                r.When(x.Is(t.P.Of()), y.Is(t.Q.Of()));
                r.Then(u.Of().Is(union.Of(x, y)));
            });
            var (a, b) = (t.Root.Make(t.A.Of()), t.Root.Make(t.B.Of()));

            // (push) (set (u) (vec-union (p) (q))) (check (= (p) (q))) (check (= (a) (b))) (check (= (u) (p))) (pop)
            t.Graph.Push();
            t.Root.Assume(u.Of().Is(union.Of(t.P.Of(), t.Q.Of())));
            Assert.True(t.Root.AreEqual(a, b));
            Assert.True(t.Root.Check(t.P.Of().Is(t.Q.Of())));
            Assert.True(t.Root.Check(u.Of().Is(t.P.Of())));
            t.Root.Engine.Context.CheckInvariants();
            t.Graph.Pop();
            Apart();

            // (push) (vec-union (p) (q)) (check (= (p) (q))) (check (= (a) (b))) (pop)
            t.Graph.Push();
            t.Root.Assume(Fact.Exists(union.Of(t.P.Of(), t.Q.Of())));
            Assert.True(t.Root.AreEqual(a, b));
            Assert.True(t.Root.Check(t.P.Of().Is(t.Q.Of())));
            t.Graph.Pop();
            Apart();

            // (push) (run rules 1) (check (= (a) (b))) (check (= (u) (q))) (pop)
            t.Graph.Push();
            t.Root.Run(Schedule.Run(rules));
            Assert.True(t.Root.AreEqual(a, b));
            Assert.True(t.Root.Check(u.Of().Is(t.Q.Of())));
            t.Graph.Pop();
            Apart();

            // (push) (fail (vec-union (vec-of (a)) (vec-of (b) (a)))) (check (!= (a) (b))) (pop)
            t.Graph.Push();
            Assert.Throws<RuleEvaluationException>(() => t.Root.Assume(Fact.Exists(union.Of(of.Of(t.A.Of()), of.Of(t.B.Of(), t.A.Of())))));
            Assert.False(t.Root.IsFaulted);
            Assert.False(t.Root.AreEqual(a, b));
            t.Graph.Pop();
            Apart();

            // (push) (set (ff) (p)) (set (ff) (q)) (check (= (p) (q))) (check (= (a) (b))) (pop)
            t.Graph.Push();
            t.Root.Assume(ff.Of().Is(t.P.Of()));
            t.Root.Assume(ff.Of().Is(t.Q.Of()));
            Assert.True(t.Root.Check(t.P.Of().Is(t.Q.Of())));
            Assert.True(t.Root.AreEqual(a, b));
            t.Graph.Pop();
            Apart();

            // (check (!= (p) (q))) (check (!= (a) (b))), after each pop.
            void Apart()
            {
                Assert.False(t.Root.AreEqual(a, b));
                Assert.False(t.Root.Check(t.P.Of().Is(t.Q.Of())));
                Assert.Equal(0, t.Root.CountRows(u));
                Assert.Equal(0, t.Root.CountRows(ff));
                t.Root.Engine.Context.CheckInvariants();
            }
        }

        [Fact]
        public void ARuleDefinedDuringAChildsRunUnionsVectorsThere()
        {
            // Probe vec-union-later-rule.egg, which egglog at 5e655cae runs clean: in a push (run rules 1) of a ruleset
            // whose one rule writes (seen), then (rule ((= x (p)) (= y (q))) ((vec-union x y)) :ruleset rules) and (run
            // rules 1), which makes (a) and (b) one there, and (p) and (q) with them; after the pop they are apart. Here
            // the rule is defined by a run observer after the child's first iteration, and takes part in its second.
            var t = new Theory();
            var seen = t.Graph.DefineRelation("seen");
            var rules = t.Graph.DefineRuleset("rules");
            rules.DefineRule("seen", r =>
            {
                r.When(r.Var<Vec<Node>>("x").Is(t.P.Of()));
                r.Then(seen.Of());
            });
            var (a, b) = (t.Root.Make(t.A.Of()), t.Root.Make(t.B.Of()));
            t.Root.Freeze();
            var defined = false;
            void Observe(RunStep step)
            {
                if (step.Kind != RunStepKind.Iteration || defined)
                    return;

                defined = true;
                Assert.False(step.Scope.AreEqual(a, b));
                rules.DefineRule("union", r =>
                {
                    var (x, y) = r.Vars<Vec<Node>, Vec<Node>>("x", "y");
                    r.When(x.Is(t.P.Of()), y.Is(t.Q.Of()));
                    r.Then(Fact.Exists(Primitives.VecUnion<Node>().Of(x, y)));
                });
            }

            using (var child = t.Root.CreateChild())
            {
                child.Run(Schedule.Repeat(2, Schedule.Run(rules)), new RunOptions { Observer = Observe });
                Assert.True(defined);
                Assert.True(child.AreEqual(a, b));
                Assert.True(child.Check(t.P.Of().Is(t.Q.Of())));
            }

            Assert.False(t.Root.AreEqual(a, b));
        }

        [Fact]
        public void ABodyAQueryAndAReadDoNotWrite()
        {
            // egglog rejects a write primitive in a rule's query.
            var t = new Theory();
            var union = Primitives.VecUnion<Node>();
            var rules = t.Graph.DefineRuleset("rules");
            var body = Assert.ThrowsAny<Exception>(() => rules.DefineRule("body", r =>
            {
                var (x, y, z) = r.Vars<Vec<Node>, Vec<Node>, Vec<Node>>("x", "y", "z");
                r.When(x.Is(t.P.Of()), y.Is(t.Q.Of()), z.Is(union.Of(x, y)));
                r.Then(t.P.Of().Is(z));
            }));
            Assert.Contains("writes tables, and a semi-naive rule's body neither reads nor writes", body.Message, StringComparison.Ordinal);
            Assert.Throws<ArgumentException>(() => t.Root.Check(t.P.Of().Is(union.Of(t.P.Of(), t.Q.Of()))));
            Assert.Throws<InvalidOperationException>(() => union.TryInvoke(Vec<Node>.Empty, Vec<Node>.Empty, out _));
            Assert.False(t.Merged);
        }


        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AFailedFactsVectorUnionIsRebuiltWhereEgglogLeavesItUnrebuilt(bool inChild)
        {
            // egglog at 5e655cae: (constructor c () X) (constructor d () X) (function g (X) i64 :no-merge)
            // (function k (i64) i64 :no-merge) (set (g (a)) 1) (set (g (b)) 2)
            // (fail (set (k 1) (+ (vec-length (vec-union (p) (q))) (/ 1 0)))): the command fails at (/ 1 0) before its
            // rebuild, so (check (= (a) (b))) fails and g holds both rows until the next (union (c) (d)), which fails
            // with "Illegal merge attempted for function g" and leaves one (probe r1.egg). Here the union is rebuilt with
            // the batch: the classes are one at once, and g keeps one row (architecture 2.12, item 7).
            var t = new Theory();
            var c = t.Graph.DefineConstructor<Node>("c");
            var d = t.Graph.DefineConstructor<Node>("d");
            var g = t.Graph.DefineFunction<Node, long>("g");
            var k = t.Graph.DefineFunction<long, long>("k");
            var s = t.Root;
            if (inChild)
            {
                t.Root.Freeze();
                s = t.Root.CreateChild();
            }

            s.Assume(g.Of(t.A.Of()).Is(1L), g.Of(t.B.Of()).Is(2L));
            var length = Primitives.VecLength<Node>().Of(Primitives.VecUnion<Node>().Of(t.P.Of(), t.Q.Of()));
            Assert.Throws<RuleEvaluationException>(() => s.Assume(k.Of(1L).Is(Int64Primitives.Add.Of(length, Int64Primitives.Divide.Of(1L, 0L)))));

            Assert.True(s.AreEqual(s.Make(t.A.Of()), s.Make(t.B.Of())));
            Assert.Equal(1, s.CountRows(g));
            Assert.Equal(1L, s.Get(g.Of(t.B.Of())));
            s.Union(s.Make(c.Of()), s.Make(d.Of()));
            Assert.False(s.IsFaulted);
        }
    }

}
