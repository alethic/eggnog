using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Graph
{

    /// <summary>
    /// egglog's push/pop programs at 5e655cae, ported at the root with <see cref="EGraph.Push"/> and
    /// <see cref="EGraph.Pop"/>: <c>tests/web-demo/push-pop.egg</c>, <c>tests/calc.egg</c>,
    /// <c>tests/tricky-type-checking.egg</c> and <c>tests/fail-typecheck/semi_naive_set_function.egg</c>. Each program
    /// runs on one graph as egglog writes it, the definitions a push block makes inside it, and what follows a pop runs
    /// on what the pop put back. The expected values are the programs' checks, their snapshots under
    /// <c>tests/snapshots</c>, and the egglog CLI's iteration counts and sizes that the engine's translations of
    /// calc.egg and tricky-type-checking.egg record (<c>Eggnog.Relations.Tests.EggPushPopTests</c>). A let of a class
    /// is the term it names, made where egglog's let is, as egglog's snapshots list no let; a let of a container is a
    /// nullary function, as in the library's other ports.
    /// </summary>
    public sealed class PushPopPortedTests
    {

        /// <summary>
        /// tests/web-demo/push-pop.egg: a function whose merge is max, set to 1, then to 2 in a push, reads 2 there and
        /// 1 after the pop, its one row, as egglog's snapshot <c>((foo 1))</c> lists.
        /// </summary>
        [Fact]
        public void PushPopsBlockRunsInAPushAtTheRoot()
        {
            // (function foo () i64 :merge (max old new)) (set (foo) 1) (check (= (foo) 1))
            var graph = new EGraph();
            var foo = graph.DefineFunction<long>("foo", ValueLattice.Max<long>());
            var root = graph.Root;
            root.Assume(foo.Of().Is(1L));
            Assert.True(root.Check(foo.Of().Is(1L)));

            // (push) (set (foo) 2) (check (= (foo) 2)) (pop)
            graph.Push();
            root.Assume(foo.Of().Is(2L));
            Assert.True(root.Check(foo.Of().Is(2L)));
            Assert.Equal(1, root.CountRows(foo));
            graph.Pop();

            // (check (= (foo) 1))
            Assert.True(root.Check(foo.Of().Is(1L)));
            Assert.Equal(1, root.CountRows(foo));
            root.Engine.Context.CheckInvariants();
        }

        /// <summary>
        /// tests/calc.egg: group axioms over a generator of order four, and four push blocks, each making a term,
        /// running until a goal equality holds and checking it. The runs take 0, 1, 2 and 1 iterations; inside the
        /// blocks <c>g*</c> holds 3, 11, 39 and 12 rows and <c>inv</c> 0, 0, 2 and 1, and each pop puts back the root's
        /// 3 rows of <c>g*</c>, none of <c>inv</c> and one of each constant, egglog's final sizes in its snapshot.
        /// </summary>
        [Fact]
        public void CalcsBlocksRunInPushesAtTheRoot()
        {
            // (datatype G) (constructor IConst () G) (let $I (IConst)) (constructor AConst () G) (let $A (AConst))
            // (constructor BConst () G) (let $B (BConst)) (constructor g* (G G) G) (constructor inv (G) G)
            var graph = new EGraph();
            graph.DefineSort<Node>("G");
            var iconst = graph.DefineConstructor<Node>("IConst");
            var i = iconst.Of();
            var aconst = graph.DefineConstructor<Node>("AConst");
            var a = aconst.Of();
            var bconst = graph.DefineConstructor<Node>("BConst");
            var mul = graph.DefineConstructor<Node, Node, Node>("g*");
            var inv = graph.DefineConstructor<Node, Node>("inv");
            var root = graph.Root;
            root.Make(i);
            root.Make(a);
            root.Make(bconst.Of());

            // (birewrite (g* (g* a b) c) (g* a (g* b c))) ; assoc
            var rules = graph.DefineRuleset("rules");
            rules.DefineBiRewrite<Node>("assoc", r =>
            {
                var (x, y, z) = r.Vars<Node, Node, Node>("a", "b", "c");
                return (mul.Of(mul.Of(x, y), z), mul.Of(x, mul.Of(y, z)));
            });

            // (rewrite (g* $I a) a) ; idl     (rewrite (g* a $I) a) ; idr
            rules.DefineRule("idl", r =>
            {
                var x = r.Var<Node>("a");
                r.Rewrite(mul.Of(i, x), x);
            });
            rules.DefineRule("idr", r =>
            {
                var x = r.Var<Node>("a");
                r.Rewrite(mul.Of(x, i), x);
            });

            // (rewrite (g* (inv a) a) $I) ; invl     (rewrite (g* a (inv a)) $I) ; invr
            rules.DefineRule("invl", r =>
            {
                var x = r.Var<Node>("a");
                r.Rewrite(mul.Of(inv.Of(x), x), i);
            });
            rules.DefineRule("invr", r =>
            {
                var x = r.Var<Node>("a");
                r.Rewrite(mul.Of(x, inv.Of(x)), i);
            });

            // (rewrite (g* $A (g* $A (g* $A $A))) $I) ; $A is cyclic of period 4
            rules.DefineRule("cyclic", r => r.Rewrite(mul.Of(a, mul.Of(a, mul.Of(a, a))), i));

            // (let $A2 (g* $A $A)) (let $A4 (g* $A2 $A2)) (let $A8 (g* $A4 $A4))
            var a2 = mul.Of(a, a);
            var a4 = mul.Of(a2, a2);
            root.Make(a2);
            root.Make(a4);
            root.Make(mul.Of(a4, a4));
            Constructor<Node>[] constants = [iconst, aconst, bconst];
            AtTheRoot();

            // (push) (g* $A4 $A4) (run 10000 :until (= (g* $A4 $A4) (g* (g* $A2 $A2) (g* $A2 $A2)))) (check ...) (pop)
            graph.Push();
            root.Make(mul.Of(a4, a4));
            var goal = mul.Of(a4, a4).Is(mul.Of(mul.Of(a2, a2), mul.Of(a2, a2)));
            Assert.Equal(0, root.Run(Schedule.Repeat(10000, Schedule.Until(rules, goal))).Iterations);
            Assert.True(root.Check(goal));
            Assert.Equal(3, root.CountRows(mul));
            Assert.Equal(0, root.CountRows(inv));
            graph.Pop();
            AtTheRoot();

            // (push) (g* (g* $A2 $A2) (g* $A2 $A2))
            // (run 10000 :until (= (g* (g* $A2 $A2) (g* $A2 $A2)) (g* $A2 (g* $A2 (g* $A2 $A2))))) (check ...) (pop)
            graph.Push();
            root.Make(mul.Of(mul.Of(a2, a2), mul.Of(a2, a2)));
            goal = mul.Of(mul.Of(a2, a2), mul.Of(a2, a2)).Is(mul.Of(a2, mul.Of(a2, mul.Of(a2, a2))));
            Assert.False(root.Check(goal));
            Assert.Equal(1, root.Run(Schedule.Repeat(10000, Schedule.Until(rules, goal))).Iterations);
            Assert.True(root.Check(goal));
            Assert.Equal(11, root.CountRows(mul));
            Assert.Equal(0, root.CountRows(inv));
            graph.Pop();
            AtTheRoot();

            // (constructor aConst () G) (constructor bConst () G) (let $a (aConst)) (let $b (bConst)), at the root.
            var lowerA = graph.DefineConstructor<Node>("aConst");
            var lowerB = graph.DefineConstructor<Node>("bConst");
            var la = lowerA.Of();
            var lb = lowerB.Of();
            root.Make(la);
            root.Make(lb);
            constants = [iconst, aconst, bconst, lowerA, lowerB];
            AtTheRoot();

            // (push) (g* (g* $b (g* (inv $a) $a)) (inv $b))
            // (run 100000 :until (= (g* (g* $b (g* (inv $a) $a)) (inv $b)) (g* $b (inv $b)))) (check ...) (pop)
            graph.Push();
            var left = mul.Of(mul.Of(lb, mul.Of(inv.Of(la), la)), inv.Of(lb));
            root.Make(left);
            goal = left.Is(mul.Of(lb, inv.Of(lb)));
            Assert.Equal(2, root.Run(Schedule.Repeat(100000, Schedule.Until(rules, goal))).Iterations);
            Assert.True(root.Check(goal));
            Assert.Equal(39, root.CountRows(mul));
            Assert.Equal(2, root.CountRows(inv));
            graph.Pop();
            AtTheRoot();

            // (push) (g* $b (inv $b)) (run 100000 :until (= (g* $b (inv $b)) $I)) (check (= (g* $b (inv $b)) $I)) (pop)
            graph.Push();
            root.Make(mul.Of(lb, inv.Of(lb)));
            goal = mul.Of(lb, inv.Of(lb)).Is(i);
            Assert.Equal(1, root.Run(Schedule.Repeat(100000, Schedule.Until(rules, goal))).Iterations);
            Assert.True(root.Check(goal));
            Assert.Equal(12, root.CountRows(mul));
            Assert.Equal(1, root.CountRows(inv));
            graph.Pop();

            // The snapshot's sizes: AConst, BConst, IConst, aConst and bConst 1, g* 3, inv 0, and no other function.
            AtTheRoot();
            Assert.Equal(7, graph.Tables.Count);
            root.Engine.Context.CheckInvariants();

            void AtTheRoot()
            {
                Assert.Equal(3, root.CountRows(mul));
                Assert.Equal(0, root.CountRows(inv));
                foreach (var constant in constants)
                    Assert.Equal(1, root.CountRows(constant));
            }
        }

        /// <summary>
        /// tests/tricky-type-checking.egg: eight push blocks on one graph, the rules of each defined inside it in a
        /// ruleset defined before the first, as egglog's rules go to its default ruleset. Rules over literals and a
        /// primitive with no table atom run once, the first three changing nothing and the next two each adding a row
        /// of a relation the block defines, under one name in both; issue #80's typing of a category's arrows, with
        /// conditional rewrites and birewrites, runs five iterations, the fifth changing nothing, to egglog's sizes and
        /// checks; and the two map sorts of issue #113 are registered inside a block and again, in the other order, in
        /// the next. Each pop drops what its block defined, its rules included, and keeps the string its block
        /// interned, a value of a type registered before the push; egglog's snapshot <c>()</c> lists no function at the
        /// end.
        /// </summary>
        [Fact]
        public void TrickyTypeCheckingsBlocksRunInPushesAtTheRoot()
        {
            var graph = new EGraph();
            var rules = graph.DefineRuleset("rules");
            var root = graph.Root;

            // repro-constraineq: (push) (rule ((= x 1) (= y x) (= z y)) ()) (run 1) (pop)
            graph.Push();
            rules.DefineRule("constraineq", r =>
            {
                var (x, y, z) = r.Vars<long, long, long>("x", "y", "z");
                r.When(x.Is(1L), y.Is(x), z.Is(y));
            });
            Assert.Equal(1, root.Run(rules).Iterations);
            graph.Pop();
            Assert.Empty(rules.Rules);

            // repro-constraineq2: (push) (rule ((= x 1) (= y x)) ()) (run 1) (pop)
            graph.Push();
            rules.DefineRule("constraineq2", r =>
            {
                var (x, y) = r.Vars<long, long>("x", "y");
                r.When(x.Is(1L), y.Is(x));
            });
            Assert.Equal(1, root.Run(rules).Iterations);
            graph.Pop();
            Assert.Empty(rules.Rules);

            // repro-constraineq3: (push) (relation f (i64)) (rule ((= x 1) (= x 2)) ((f x))) (run 1)
            // (print-function f 10) (pop): f prints empty.
            graph.Push();
            var f = graph.DefineRelation<long>("f");
            rules.DefineRule("constraineq3", r =>
            {
                var x = r.Var<long>("x");
                r.When(x.Is(1L), x.Is(2L));
                r.Then(f.Of(x));
            });
            Assert.Equal(1, root.Run(rules).Iterations);
            Assert.Equal(0, root.CountRows(f));
            graph.Pop();
            Assert.Empty(graph.Tables);

            // Issue #196: (push) (relation R (i64)) (rule ((= x y) (= y 1)) ((R x))) (run 1) (check (R 1)) (pop)
            graph.Push();
            var first = graph.DefineRelation<long>("R");
            rules.DefineRule("issue-196", r =>
            {
                var (x, y) = r.Vars<long, long>("x", "y");
                r.When(x.Is(y), y.Is(1L));
                r.Then(first.Of(x));
            });
            Assert.Equal(1, root.Run(rules).Iterations);
            Assert.True(root.Check(first.Of(1L)));
            Assert.Equal(1, root.CountRows(first));
            graph.Pop();

            // (push) (relation R (i64)), the name the pop freed, (rule ((= x (+ y 1)) (= y 1)) ((R x))) (run 1)
            // (check (R 2)) (pop)
            graph.Push();
            var second = graph.DefineRelation<long>("R");
            rules.DefineRule("issue-196-plus", r =>
            {
                var (x, y) = r.Vars<long, long>("x", "y");
                r.When(x.Is(Int64Primitives.Add.Of(y, 1L)), y.Is(1L));
                r.Then(second.Of(x));
            });
            Assert.Equal(1, root.Run(rules).Iterations);
            Assert.True(root.Check(second.Of(2L)));
            Assert.False(root.Check(second.Of(1L)));
            Assert.Equal(1, root.CountRows(second));
            graph.Pop();
            Assert.Empty(graph.Tables);
            Assert.Empty(rules.Rules);

            // Issue #80, in a push.
            graph.Push();
            Issue80(graph, rules);
            graph.Pop();
            Assert.Empty(graph.Tables);
            Assert.Empty(rules.Rules);
            Assert.False(graph.Values.TryGetType<Node>(out _));
            Assert.False(graph.Values.TryGetType<NodeList>(out _));

            // Issue #113: (push) (sort MyMap (Map i64 String)) (sort MyMap1 (Map i64 i64))
            // (let $my_map1 (map-insert (map-empty) 1 "one")) (pop)
            var interned = graph.Values.InternedCount;
            graph.Push();
            graph.Values.RegisterMap<long, string>();
            graph.Values.RegisterMap<long, long>();
            var map = graph.DefineFunction<Map<long, string>>("my_map1");
            root.Assume(map.Of().Is(Primitives.MapInsert<long, string>().Of(Primitives.MapEmpty<long, string>().Of(), 1L, "one")));
            Assert.Equal(Map.Of((1L, "one")), root.Get(map.Of()));
            graph.Pop();
            Assert.Empty(graph.Tables);
            Assert.False(graph.Values.TryGetType<Map<long, string>>(out _));
            Assert.False(graph.Values.TryGetType<Map<long, long>>(out _));
            Assert.Equal(interned + 1, graph.Values.InternedCount);

            // (push) (sort MyMap1 (Map i64 i64)) (sort MyMap (Map i64 String)), registered again in the other order,
            // (let $my_map1 (map-insert (map-empty) 1 "one")) (pop): "one" is interned already.
            graph.Push();
            graph.Values.RegisterMap<long, long>();
            graph.Values.RegisterMap<long, string>();
            map = graph.DefineFunction<Map<long, string>>("my_map1");
            root.Assume(map.Of().Is(Primitives.MapInsert<long, string>().Of(Primitives.MapEmpty<long, string>().Of(), 1L, "one")));
            Assert.Equal(Map.Of((1L, "one")), root.Get(map.Of()));
            graph.Pop();
            Assert.Empty(graph.Tables);
            Assert.False(graph.Values.TryGetType<Map<long, string>>(out _));
            Assert.False(graph.Values.TryGetType<Map<long, long>>(out _));
            Assert.Equal(interned + 1, graph.Values.InternedCount);
            root.Engine.Context.CheckInvariants();
        }

        /// <summary>
        /// tests/fail-typecheck/semi_naive_set_function.egg: egglog runs each command as it reads it, so the function,
        /// its rows and the three rules of the first push are defined, and the second push is open, when the rule whose
        /// head reads the function, <c>(f 3)</c>, is refused: egglog's "Value lookup of non-constructor function
        /// function in rule is disallowed.", here the library's refusal of a head that reads a function. The refusal
        /// registers nothing and leaves both levels open; egglog's program ends there, and the two pops leave the graph
        /// as it was before the first push, with no table and no rule.
        /// </summary>
        [Fact]
        public void SemiNaiveSetFunctionsRefusalComesWithTwoPushesOpenAtTheRoot()
        {
            var graph = new EGraph();
            var rules = graph.DefineRuleset("rules");
            var root = graph.Root;

            // (push) (function f (i64) i64 :merge (max old new)) (set (f 0) 0) (set (f 3) 0)
            graph.Push();
            var f = graph.DefineFunction<long, long>("f", ValueLattice.Max<long>());
            root.Assume(f.Of(0L).Is(0L), f.Of(3L).Is(0L));

            // (rule ((= f0 (f 0))) ((set (f 1) f0))) (rule ((= f1 (f 1))) ((set (f 2) f1)))
            // (rule ((= f2 (f 2))) ((set (f 3) 3)))
            rules.DefineRule("f1", r =>
            {
                var f0 = r.Var<long>("f0");
                r.When(f.Of(0L).Is(f0));
                r.Then(f.Of(1L).Is(f0));
            });
            rules.DefineRule("f2", r =>
            {
                var f1 = r.Var<long>("f1");
                r.When(f.Of(1L).Is(f1));
                r.Then(f.Of(2L).Is(f1));
            });
            rules.DefineRule("f3", r =>
            {
                var f2 = r.Var<long>("f2");
                r.When(f.Of(2L).Is(f2));
                r.Then(f.Of(3L).Is(3L));
            });

            // (push) (rule ((= f0 (f 0))) ((set (f 0) (f 3))))
            graph.Push();
            var refused = Assert.Throws<RuleDefinitionException>(() => rules.DefineRule("f0", r =>
            {
                var f0 = r.Var<long>("f0");
                r.When(f.Of(0L).Is(f0));
                r.Then(f.Of(0L).Is(f.Of(3L)));
            }));
            Assert.Equal("actions do not read; match 'f' in When", refused.Message);
            Assert.Equal(3, rules.Rules.Count);
            Assert.Equal(2, root.CountRows(f));

            graph.Pop(2);
            Assert.Empty(graph.Tables);
            Assert.Empty(rules.Rules);
            root.Engine.Context.CheckInvariants();
        }

        /// <summary>
        /// The issue #80 block of tricky-type-checking.egg, in the push level the caller opened: its sorts,
        /// constructors and constants defined there, and its rules in <paramref name="rules"/>.
        /// </summary>
        /// <param name="graph">The graph.</param>
        /// <param name="rules">The ruleset defined before the push.</param>
        static void Issue80(EGraph graph, Ruleset rules)
        {
            // (datatype TYPE) (datatype TERM) (constructor type (TERM) TYPE) (constructor Ob () TYPE)
            // (constructor Hom (TERM TERM) TYPE) (constructor id (TERM) TERM)
            graph.DefineSort<NodeList>("TYPE");
            graph.DefineSort<Node>("TERM");
            var type = graph.DefineConstructor<Node, NodeList>("type");
            var ob = graph.DefineConstructor<NodeList>("Ob");
            var hom = graph.DefineConstructor<Node, Node, NodeList>("Hom");
            var id = graph.DefineConstructor<Node, Node>("id");

            // (rule ((type (id A))) ((type A)))
            rules.DefineRule("type-id", r =>
            {
                var a = r.Var<Node>("A");
                r.When(Fact.Exists(type.Of(id.Of(a))));
                r.Then(Fact.Exists(type.Of(a)));
            });

            // (rewrite (type (id A)) (Hom A A) :when ((= (type A) (Ob))))
            rules.DefineRule("type-id-hom", r =>
            {
                var a = r.Var<Node>("A");
                r.When(type.Of(a).Is(ob.Of()));
                r.Rewrite(type.Of(id.Of(a)), hom.Of(a, a));
            });

            // (constructor compose (TERM TERM) TERM) (rule ((type (compose f g))) ((type f) (type g)))
            var compose = graph.DefineConstructor<Node, Node, Node>("compose");
            rules.DefineRule("type-compose", r =>
            {
                var (f, g) = r.Vars<Node, Node>("f", "g");
                r.When(Fact.Exists(type.Of(compose.Of(f, g))));
                r.Then(Fact.Exists(type.Of(f)), Fact.Exists(type.Of(g)));
            });

            // (rewrite (type (compose f g)) (Hom A C) :when ((= (type f) (Hom A B)) (= (type g) (Hom B C))))
            rules.DefineRule("type-compose-hom", r =>
            {
                var (f, g) = r.Vars<Node, Node>("f", "g");
                var (a, b, c) = r.Vars<Node, Node, Node>("A", "B", "C");
                r.When(type.Of(f).Is(hom.Of(a, b)), type.Of(g).Is(hom.Of(b, c)));
                r.Rewrite(type.Of(compose.Of(f, g)), hom.Of(a, c));
            });

            // (birewrite (compose (compose f g) h) (compose f (compose g h))
            //     :when ((= (type A) (Ob)) (= (type B) (Ob)) (= (type C) (Ob)) (= (type D) (Ob))
            //            (= (type f) (Hom A B)) (= (type g) (Hom B C)) (= (type h) (Hom C D))))
            rules.DefineBiRewrite<Node>("assoc", r =>
            {
                var (f, g, h) = r.Vars<Node, Node, Node>("f", "g", "h");
                var (a, b, c, d) = r.Vars<Node, Node, Node, Node>("A", "B", "C", "D");
                r.When(type.Of(a).Is(ob.Of()), type.Of(b).Is(ob.Of()), type.Of(c).Is(ob.Of()), type.Of(d).Is(ob.Of()),
                    type.Of(f).Is(hom.Of(a, b)), type.Of(g).Is(hom.Of(b, c)), type.Of(h).Is(hom.Of(c, d)));
                return (compose.Of(compose.Of(f, g), h), compose.Of(f, compose.Of(g, h)));
            });

            // (birewrite (compose f (id B)) f :when ((= (type A) (Ob)) (= (type B) (Ob)) (= (type f) (Hom A B))))
            rules.DefineBiRewrite<Node>("id-right", r =>
            {
                var f = r.Var<Node>("f");
                var (a, b) = r.Vars<Node, Node>("A", "B");
                r.When(type.Of(a).Is(ob.Of()), type.Of(b).Is(ob.Of()), type.Of(f).Is(hom.Of(a, b)));
                return (compose.Of(f, id.Of(b)), f);
            });

            // (birewrite (compose (id A) f) f :when ((= (type A) (Ob)) (= (type B) (Ob)) (= (type f) (Hom A B))))
            rules.DefineBiRewrite<Node>("id-left", r =>
            {
                var f = r.Var<Node>("f");
                var (a, b) = r.Vars<Node, Node>("A", "B");
                r.When(type.Of(a).Is(ob.Of()), type.Of(b).Is(ob.Of()), type.Of(f).Is(hom.Of(a, b)));
                return (compose.Of(id.Of(a), f), f);
            });

            // (constructor AConst () TERM) (let $A (AConst)) (constructor BConst () TERM) (let $B (BConst))
            // (constructor fConst () TERM) (let $f (fConst)) (constructor gConst () TERM) (let $g (gConst))
            // (let $fog (compose $g $f))
            var aconst = graph.DefineConstructor<Node>("AConst");
            var bconst = graph.DefineConstructor<Node>("BConst");
            var fconst = graph.DefineConstructor<Node>("fConst");
            var gconst = graph.DefineConstructor<Node>("gConst");
            var (ta, tb, tf, tg) = (aconst.Of(), bconst.Of(), fconst.Of(), gconst.Of());
            var fog = compose.Of(tg, tf);
            var root = graph.Root;
            root.Make(ta);
            root.Make(tb);
            root.Make(tf);
            root.Make(tg);
            root.Make(fog);

            // (union (type $f) (Hom $A $B)) (union (type $g) (Hom $B $A)) (union (type $A) (Ob)) (union (type $B) (Ob))
            root.Union(root.Make(type.Of(tf)), root.Make(hom.Of(ta, tb)));
            root.Union(root.Make(type.Of(tg)), root.Make(hom.Of(tb, ta)));
            root.Union(root.Make(type.Of(ta)), root.Make(ob.Of()));
            root.Union(root.Make(type.Of(tb)), root.Make(ob.Of()));

            // (type $fog) (run 10) (print-function type 10)
            root.Make(type.Of(fog));
            Assert.Equal(5, root.Run(Schedule.Repeat(10, rules)).Iterations);
            Assert.Equal(1, root.CountRows(aconst));
            Assert.Equal(1, root.CountRows(bconst));
            Assert.Equal(1, root.CountRows(ob));
            Assert.Equal(1, root.CountRows(fconst));
            Assert.Equal(1, root.CountRows(gconst));
            Assert.Equal(4, root.CountRows(hom));
            Assert.Equal(9, root.CountRows(compose));
            Assert.Equal(2, root.CountRows(id));
            Assert.Equal(7, root.CountRows(type));
            Assert.True(root.Check(type.Of(ta).Is(ob.Of()), type.Of(tb).Is(ob.Of())));
            Assert.True(root.Check(type.Of(tf).Is(hom.Of(ta, tb)), type.Of(tg).Is(hom.Of(tb, ta))));
            Assert.True(root.Check(type.Of(id.Of(ta)).Is(hom.Of(ta, ta)), type.Of(id.Of(tb)).Is(hom.Of(tb, tb))));

            // (check (= (type $f) (type (compose (id $A) (compose $f (id $B)))))) (check (= (type $fog) (Hom $B $B)))
            Assert.True(root.Check(type.Of(tf).Is(type.Of(compose.Of(id.Of(ta), compose.Of(tf, id.Of(tb)))))));
            Assert.True(root.Check(type.Of(fog).Is(hom.Of(tb, tb))));
        }

    }

}
