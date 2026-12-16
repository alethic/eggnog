using System;
using System.Collections.Generic;
using System.Linq;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Hand-written programs run through the bridge differential harness (<see cref="BridgeDiffRunner"/>): egglog test
    /// programs and the bridge's own tests, rewritten as <see cref="BridgeDiffProgram"/>s so that the semi-naive
    /// bridge, the naive bridge and the oracle must agree on them, and their known answers checked on top; and programs
    /// with frames (<see cref="BridgeDiffFrame"/>), which save and restore the root around some of their iterations.
    /// Also checks that the harness is not vacuous: the comparison accepts a renaming and rejects real differences.
    /// </summary>
    public class BridgeDifferentialProgramTests
    {

        const int A = 0;
        const int I64 = BridgeDiffSort.I64;

        /// <summary>
        /// egglog's tests/merge-during-rebuild.egg: a <c>min</c> merge triggered by a rebuild, when unions make two
        /// keys of <c>distance</c> meet; the smaller distance must survive.
        /// </summary>
        [Fact]
        public void MergeDuringRebuildKeepsTheSmallerDistance()
        {
            BridgeDiffFunction[] functions =
            [
                new("Node", BridgeDiffFunctionKind.Constructor, [I64], A, false),
                new("distance", BridgeDiffFunctionKind.Min, [A, A], I64, false),
            ];
            BridgeDiffSeed[] seeds =
            [
                Term(0, Int(0)), Term(0, Int(1)), Term(0, Int(2)), Term(0, Int(3)),
                Set(1, Seed(2), Seed(3), Int(1)),
                Set(1, Seed(0), Seed(1), Int(2)),
                Union(0, 2),
                Union(1, 3),
            ];
            var view = Run(Program(functions, seeds, [], 0));

            var row = Assert.Single(view.Rows(1));
            Assert.Equal([view.Find(view.SeedId(0)), view.Find(view.SeedId(1)), 1u], row.Values);
        }

        /// <summary>
        /// egglog's tests/subsume-relation.egg: a subsumed relation row stays subsumed when a union makes it meet a row
        /// that is not, and rules that match only rows that are not subsumed stop seeing it.
        /// </summary>
        [Fact]
        public void SubsumptionSurvivesTheMergeOfARelationRow()
        {
            BridgeDiffFunction[] functions =
            [
                new("LeafA", BridgeDiffFunctionKind.Constructor, [], A, false),
                new("LeafB", BridgeDiffFunctionKind.Constructor, [], A, false),
                new("LeafC", BridgeDiffFunctionKind.Constructor, [], A, false),
                new("R", BridgeDiffFunctionKind.Relation, [A, A], BridgeDiffSort.Unit, true),
                new("Copy", BridgeDiffFunctionKind.Relation, [A, A], BridgeDiffSort.Unit, false),
            ];
            BridgeDiffSeed[] seeds =
            [
                Term(0), Term(1), Term(2),
                Set(3, Seed(0), Seed(2), Unit()),
                Union(1, 2) with { Phase = 2 },
            ];

            // r0: (subsume (R (A) (B))), a rule without atoms; r1: (R x y) => (Copy x y), over rows that are not
            // subsumed.
            var r0 = new BridgeDiffRule("r0", [A, A],
                [],
                [],
                [
                    new BridgeDiffAction(BridgeDiffActionKind.Lookup, 0, default, [], 0),
                    new BridgeDiffAction(BridgeDiffActionKind.Lookup, 1, default, [], 1),
                    new BridgeDiffAction(BridgeDiffActionKind.Subsume, 3, default, [Var(0), Var(1)], -1),
                ],
                PlanStrategy.Gj,
                false);
            var r1 = new BridgeDiffRule("r1", [A, A, BridgeDiffSort.Unit],
                [new BridgeDiffAtom(3, [Var(0), Var(1), Var(2, BridgeDiffSort.Unit)], false)],
                [],
                [new BridgeDiffAction(BridgeDiffActionKind.Set, 4, default, [Var(0), Var(1), Unit()], -1)],
                PlanStrategy.MinCover,
                false);
            var view = Run(Program(functions, seeds, [r0, r1], 3));

            // R(A, C) and the subsumed R(A, B) merged when B and C did: one row, subsumed. Copy saw R(A, C) before.
            var (a, c) = (view.Find(view.SeedId(0)), view.Find(view.SeedId(2)));
            var row = Assert.Single(view.Rows(3));
            Assert.Equal([a, c], row.Values.Take(2));
            Assert.True(row.Subsumed);
            Assert.Equal([a, c], Assert.Single(view.Rows(4)).Values.Take(2));
        }

        /// <summary>
        /// The bridge's <c>ac</c> test (egglog-bridge/src/tests.rs:30-104) with its subsumption variant: commutativity
        /// and associativity saturate, and the left-associated sum of five numbers meets the right-associated one.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AssociativityAndCommutativitySaturate(bool canSubsume)
        {
            BridgeDiffFunction[] functions =
            [
                new("Num", BridgeDiffFunctionKind.Constructor, [I64], A, canSubsume),
                new("Add", BridgeDiffFunctionKind.Constructor, [A, A], A, canSubsume),
            ];
            var seeds = new List<BridgeDiffSeed>();
            for (var i = 0u; i < 5; i++)
                seeds.Add(Term(0, Int(i)));

            // Left: (+ 4 (+ 3 (+ 2 (+ 1 0)))); right: (+ (+ (+ (+ 4 0) 1) 2) 3).
            var previous = 0;
            for (var i = 1; i < 5; i++)
            {
                seeds.Add(Term(1, Seed(i), Seed(previous)));
                previous = seeds.Count - 1;
            }

            var left = previous;
            previous = 4;
            for (var i = 0; i < 4; i++)
            {
                seeds.Add(Term(1, Seed(previous), Seed(i)));
                previous = seeds.Count - 1;
            }

            var right = previous;

            // (= id (Add x y)) => (set (Add y x) id); (= id (Add x t)) (= t (Add y z)) => (set (Add (Add x y) z) id).
            var comm = new BridgeDiffRule("comm", [A, A, A],
                [new BridgeDiffAtom(1, [Var(0), Var(1), Var(2)], false)],
                [],
                [new BridgeDiffAction(BridgeDiffActionKind.Set, 1, default, [Var(1), Var(0), Var(2)], -1)],
                PlanStrategy.MinCover,
                false);
            var assoc = new BridgeDiffRule("assoc", [A, A, A, A, A, A],
                [new BridgeDiffAtom(1, [Var(0), Var(3), Var(4)], false), new BridgeDiffAtom(1, [Var(1), Var(2), Var(3)], false)],
                [],
                [
                    new BridgeDiffAction(BridgeDiffActionKind.Lookup, 1, default, [Var(0), Var(1)], 5),
                    new BridgeDiffAction(BridgeDiffActionKind.Set, 1, default, [Var(5), Var(2), Var(4)], -1),
                ],
                PlanStrategy.Gj,
                false);
            var program = Program(functions, [.. seeds], [comm, assoc], 30) with { RowCap = 100_000, MatchBudget = 1_000_000 };
            var stats = new BridgeDiffStats();
            var view = BridgeDiffRunner.Run(program, stats);

            Assert.Equal(1, stats.Saturated);
            Assert.Equal(view.Find(view.SeedId(left)), view.Find(view.SeedId(right)));
        }

        /// <summary>
        /// Transitive closure, Datalog-style, over a chain and a cycle: semi-naive evaluation must find every path
        /// naive evaluation finds, in as many iterations.
        /// </summary>
        [Fact]
        public void TransitiveClosureSaturates()
        {
            BridgeDiffFunction[] functions =
            [
                new("Node", BridgeDiffFunctionKind.Constructor, [I64], A, false),
                new("edge", BridgeDiffFunctionKind.Relation, [A, A], BridgeDiffSort.Unit, false),
                new("path", BridgeDiffFunctionKind.Relation, [A, A], BridgeDiffSort.Unit, false),
            ];
            var seeds = new List<BridgeDiffSeed>();
            for (var i = 0u; i < 8; i++)
                seeds.Add(Term(0, Int(i)));

            for (var i = 0; i < 7; i++)
                seeds.Add(Set(1, Seed(i), Seed(i + 1), Unit()));

            seeds.Add(Set(1, Seed(7), Seed(4), Unit()));

            // (edge x y) => (path x y); (path x y) (edge y z) => (path x z).
            var copy = new BridgeDiffRule("copy", [A, A],
                [new BridgeDiffAtom(1, [Var(0), Var(1), Unit()], false)],
                [],
                [new BridgeDiffAction(BridgeDiffActionKind.Set, 2, default, [Var(0), Var(1), Unit()], -1)],
                PlanStrategy.MinCover,
                false);
            var step = new BridgeDiffRule("step", [A, A, A],
                [new BridgeDiffAtom(2, [Var(0), Var(1), Unit()], false), new BridgeDiffAtom(1, [Var(1), Var(2), Unit()], false)],
                [],
                [new BridgeDiffAction(BridgeDiffActionKind.Set, 2, default, [Var(0), Var(2), Unit()], -1)],
                PlanStrategy.Gj,
                false);
            var stats = new BridgeDiffStats();
            var view = BridgeDiffRunner.Run(Program(functions, [.. seeds], [copy, step], 20), stats);

            // Nodes 0..3 reach every later node; nodes 4..7 reach 4..7.
            Assert.Equal(1, stats.Saturated);
            Assert.Equal(4 * 7 - 6 + 16, view.Rows(2).Count);
        }

        /// <summary>
        /// Shortest distances by a <c>min</c> lattice propagated along terms, with unions arriving between iterations,
        /// as later top-level commands would; one rule runs only every other iteration.
        /// </summary>
        [Fact]
        public void LatticePropagationAgreesUnderAPartialSchedule()
        {
            BridgeDiffFunction[] functions =
            [
                new("Leaf", BridgeDiffFunctionKind.Constructor, [I64], A, false),
                new("Succ", BridgeDiffFunctionKind.Constructor, [A], A, false),
                new("dist", BridgeDiffFunctionKind.Min, [A], I64, false),
            ];
            var seeds = new List<BridgeDiffSeed> { Term(0, Int(0)), Term(0, Int(1)) };
            for (var i = 0; i < 6; i++)
                seeds.Add(Term(1, Seed(seeds.Count - 1)));

            seeds.Add(Set(2, Seed(0), Int(0)));
            seeds.Add(Union(0, 4) with { Phase = 3 });

            // (= r (Succ x)) (= d (dist x)) => (set (dist r) (+ d 1)); (= x (Leaf k)) => (set (dist x) (+ k 10)).
            var succ = new BridgeDiffRule("succ", [A, A, I64, I64],
                [new BridgeDiffAtom(1, [Var(0), Var(1)], false), new BridgeDiffAtom(2, [Var(0), Var(2, I64)], false)],
                [],
                [
                    new BridgeDiffAction(BridgeDiffActionKind.Call, -1, BridgeDiffPrimitive.Add, [Var(2, I64), Int(1)], 3),
                    new BridgeDiffAction(BridgeDiffActionKind.Set, 2, default, [Var(1), Var(3, I64)], -1),
                ],
                PlanStrategy.PureSize,
                false);
            var leaf = new BridgeDiffRule("leaf", [I64, A, I64],
                [new BridgeDiffAtom(0, [Var(0, I64), Var(1)], false)],
                [],
                [
                    new BridgeDiffAction(BridgeDiffActionKind.Call, -1, BridgeDiffPrimitive.Add, [Var(0, I64), Int(10)], 2),
                    new BridgeDiffAction(BridgeDiffActionKind.Set, 2, default, [Var(1), Var(2, I64)], -1),
                ],
                PlanStrategy.MinCover,
                false);
            int[][] schedule = Enumerable.Range(0, 12).Select(i => i % 2 == 0 ? new[] { 0, 1 } : [0]).ToArray();
            var program = Program(functions, [.. seeds], [succ, leaf], 12) with { Schedule = schedule };
            var view = BridgeDiffRunner.Run(program, new BridgeDiffStats());

            // Eight terms, seven classes once Leaf 0 and Succ^3(Leaf 1) merge, each with a distance.
            Assert.Equal(7, view.Rows(2).Count);
            Assert.Equal(0u, view.Rows(2).Single(r => r.Values[0] == view.Find(view.SeedId(0))).Values[1]);
        }

        /// <summary>
        /// The comparison accepts two views that differ only in how rule-minted ids are numbered, and rejects a merged
        /// class, a different output, a different subsumption flag, a missing row and a row left non-canonical.
        /// </summary>
        [Fact]
        public void TheComparisonIsModuloRenamingAndNothingElse()
        {
            BridgeDiffFunction[] functions =
            [
                new("Leaf", BridgeDiffFunctionKind.Constructor, [], A, true),
                new("F", BridgeDiffFunctionKind.Constructor, [A], A, true),
                new("G", BridgeDiffFunctionKind.Constructor, [A], A, false),
            ];
            var program = Program(functions, [Term(0)], [], 0);

            // Seeds minted id 0 (Leaf); rules minted F(0) and G(0), numbered 1 and 2 in one view, 2 and 1 in the other.
            BridgeDiffView View(uint[] find, uint f, uint g, bool subsumed = false, uint? fKey = null) => new(
                find,
                [[new BridgeDiffRow([0], false)], [new BridgeDiffRow([fKey ?? 0, f], subsumed)], [new BridgeDiffRow([0, g], false)]],
                [0],
                1);

            var expected = View([0, 1, 2], 1, 2);
            BridgeDiffComparer.Compare(program, expected, View([0, 1, 2], 2, 1), "a", "b", "test");
            BridgeDiffComparer.Compare(program, expected, expected, "a", "b", "test");

            void Rejects(BridgeDiffView actual) => Assert.Throws<BridgeDiffMismatchException>(() => BridgeDiffComparer.Compare(program, expected, actual, "a", "b", "test"));
            Rejects(View([0, 1, 1], 1, 1));
            Rejects(View([0, 1, 2], 1, 0));
            Rejects(View([0, 1, 2], 1, 2, subsumed: true));
            Rejects(View([0, 0, 2], 0, 2, fKey: 1));
            Rejects(new BridgeDiffView([0, 1, 2], [[new BridgeDiffRow([0], false)], [], [new BridgeDiffRow([0, 2], false)]], [0], 1));
        }

        static BridgeDiffView Run(BridgeDiffProgram program) => BridgeDiffRunner.Run(program, new BridgeDiffStats());

        static BridgeDiffProgram Program(BridgeDiffFunction[] functions, BridgeDiffSeed[] seeds, BridgeDiffRule[] rules, int iterations)
        {
            var all = Enumerable.Range(0, rules.Length).ToArray();
            return new BridgeDiffProgram(0, 1, functions, seeds, rules, Enumerable.Repeat(all, iterations).ToArray(), iterations, 10_000, 100_000, false);
        }

        static BridgeDiffSeed Term(int function, params BridgeDiffEntry[] args) => new(BridgeDiffSeedKind.Term, function, args, 0);

        static BridgeDiffSeed Set(int function, params BridgeDiffEntry[] row) => new(BridgeDiffSeedKind.Set, function, row, 0);

        static BridgeDiffSeed Union(int a, int b) => new(BridgeDiffSeedKind.Union, -1, [Seed(a), Seed(b)], 0);

        static BridgeDiffEntry Seed(int index) => BridgeDiffEntry.Variable(index, A);

        static BridgeDiffEntry Var(int index, int sort = A) => BridgeDiffEntry.Variable(index, sort);

        static BridgeDiffEntry Int(uint value) => BridgeDiffEntry.Const(value, I64);

        static BridgeDiffEntry Unit() => BridgeDiffEntry.Const(0, BridgeDiffSort.Unit);

        /// <summary>
        /// A min lattice, an id function and a relation without keys, written and read by rules.
        /// </summary>
        [Fact]
        public void KeylessFunctionsAgree()
        {
            BridgeDiffFunction[] functions =
            [
                new("NumA", BridgeDiffFunctionKind.Constructor, [I64], A, false),
                new("LeafA", BridgeDiffFunctionKind.Constructor, [], A, false),
                new("g", BridgeDiffFunctionKind.Min, [], I64, false),
                new("best", BridgeDiffFunctionKind.IdFunction, [], A, false),
                new("flag", BridgeDiffFunctionKind.Relation, [], BridgeDiffSort.Unit, true),
            ];
            var seeds = new List<BridgeDiffSeed>();
            for (var i = 0u; i < 4; i++)
                seeds.Add(new BridgeDiffSeed(BridgeDiffSeedKind.Term, 0, [BridgeDiffEntry.Const(i + 1, I64)], 0));

            seeds.Add(new BridgeDiffSeed(BridgeDiffSeedKind.Set, 2, [BridgeDiffEntry.Const(7, I64)], 0));
            seeds.Add(new BridgeDiffSeed(BridgeDiffSeedKind.Set, 3, [BridgeDiffEntry.Variable(3, A)], 0));

            var r0 = new BridgeDiffRule("r0", [I64, A],
                [new BridgeDiffAtom(0, [V(0, I64), V(1)], false)],
                [],
                [new BridgeDiffAction(BridgeDiffActionKind.Set, 2, default, [V(0, I64)], -1)],
                PlanStrategy.Gj, false);
            var r1 = new BridgeDiffRule("r1", [I64, A, BridgeDiffSort.Unit],
                [new BridgeDiffAtom(0, [V(0, I64), V(1)], false)],
                [new BridgeDiffPrim(BridgeDiffPrimitive.Less, V(0, I64), BridgeDiffEntry.Const(3, I64), V(2, BridgeDiffSort.Unit))],
                [new BridgeDiffAction(BridgeDiffActionKind.Set, 3, default, [V(1)], -1)],
                PlanStrategy.Gj, false);
            var r2 = new BridgeDiffRule("r2", [A, BridgeDiffSort.Unit],
                [new BridgeDiffAtom(3, [V(0)], false)],
                [],
                [new BridgeDiffAction(BridgeDiffActionKind.Lookup, 4, default, [], 1)],
                PlanStrategy.Gj, false);
            var r3 = new BridgeDiffRule("r3", [I64, A, A],
                [new BridgeDiffAtom(2, [V(0, I64)], false), new BridgeDiffAtom(0, [V(0, I64), V(1)], false)],
                [],
                [
                    new BridgeDiffAction(BridgeDiffActionKind.Lookup, 1, default, [], 2),
                    new BridgeDiffAction(BridgeDiffActionKind.Union, -1, default, [V(1), V(2)], -1),
                ],
                PlanStrategy.MinCover, false);
            var r4 = new BridgeDiffRule("r4", [BridgeDiffSort.Unit],
                [new BridgeDiffAtom(4, [V(0, BridgeDiffSort.Unit)], false)],
                [],
                [new BridgeDiffAction(BridgeDiffActionKind.Subsume, 4, default, [], -1)],
                PlanStrategy.Gj, false);
            BridgeDiffRule[] rules = [r0, r1, r2, r3, r4];
            var all = Enumerable.Range(0, rules.Length).ToArray();
            var program = new BridgeDiffProgram(0, 1, functions, [.. seeds], rules, Enumerable.Repeat(all, 10).ToArray(), 10, 10_000, 100_000, false);
            var stats = new BridgeDiffStats();
            BridgeDiffRunner.Run(program, stats);
            Assert.Equal(1, stats.Saturated);
        }

        /// <summary>
        /// A constructor with four keys (egglog functions often have more than three arguments), whose right-hand-side
        /// lookups take the engine's N-column key path. The oracle and the comparison key rows by
        /// <see cref="BridgeDiffKey"/>, of any length.
        /// </summary>
        [Fact]
        public void FourKeyFunctionsAgree()
        {
            BridgeDiffFunction[] functions =
            [
                new("NumA", BridgeDiffFunctionKind.Constructor, [I64], A, true),
                new("F", BridgeDiffFunctionKind.Constructor, [A, A, A, A], A, true),
            ];
            var seeds = new List<BridgeDiffSeed>();
            for (var i = 0u; i < 4; i++)
                seeds.Add(new BridgeDiffSeed(BridgeDiffSeedKind.Term, 0, [BridgeDiffEntry.Const(i, I64)], 0));

            seeds.Add(new BridgeDiffSeed(BridgeDiffSeedKind.Term, 1, [V(0), V(1), V(2), V(3)], 0));

            // (= r (F a b c d)) => (union r (F b a d c))
            var swap = new BridgeDiffRule("swap", [A, A, A, A, A, A],
                [new BridgeDiffAtom(1, [V(0), V(1), V(2), V(3), V(4)], false)],
                [],
                [
                    new BridgeDiffAction(BridgeDiffActionKind.Lookup, 1, default, [V(1), V(0), V(3), V(2)], 5),
                    new BridgeDiffAction(BridgeDiffActionKind.Union, -1, default, [V(4), V(5)], -1),
                ],
                PlanStrategy.Gj, false);
            var program = new BridgeDiffProgram(0, 1, functions, [.. seeds], [swap], [[0], [0], [0]], 3, 10_000, 100_000, false);
            var stats = new BridgeDiffStats();
            BridgeDiffRunner.Run(program, stats);
            Assert.Equal(1, stats.Saturated);
        }

        /// <summary>
        /// A frame over two iterations of <see cref="Chain"/>, each of which mints a leaf and unions it into the first
        /// leaf's class: the pop takes back both ids and both unions, as egglog's pop does, and the iterations after it
        /// mint the same ids again and saturate.
        /// </summary>
        [Fact]
        public void AFrameTakesBackTheIdsAndUnionsItsRulesMade()
        {
            // The frame ends the run: what is left is the e-graph after the first iteration.
            var stats = new BridgeDiffStats();
            var view = BridgeDiffRunner.Run(Chain(3) with { Frames = [new(2, 3)] }, stats);
            Assert.Equal((1L, 1L, 2L, 3L), (stats.Pushes, stats.Pops, stats.ChangedInsideFrames, stats.Minted));
            Assert.Equal(2, view.IdCount);
            Assert.Equal(view.Find(0), view.Find(1));

            // Iterations after the pop mint the leaves again, from the next id after the first iteration's.
            stats = new BridgeDiffStats();
            view = BridgeDiffRunner.Run(Chain(12) with { Frames = [new(2, 3)] }, stats);
            Assert.Equal((1L, 8L, 7L), (stats.Saturated, stats.Iterations, stats.Minted));
            Assert.Equal(6, view.IdCount);
            Assert.All(Enumerable.Range(0, 6), id => Assert.Equal(view.Find(0), view.Find((uint)id)));
        }

        /// <summary>
        /// Frames nested three deep over <see cref="Chain"/>: the two inner ones pop after the same iteration, each
        /// back to its own save, and every pop is compared with the oracle's.
        /// </summary>
        [Fact]
        public void NestedFramesPopEachToItsOwnSave()
        {
            var stats = new BridgeDiffStats();
            var view = BridgeDiffRunner.Run(Chain(12) with { Frames = [new(1, 4), new(2, 3), new(3, 3)] }, stats);
            Assert.Equal((3L, 3L, 4L), (stats.Pushes, stats.Pops, stats.ChangedInsideFrames));
            Assert.Equal((1L, 10L), (stats.Saturated, stats.Iterations));
            Assert.Equal(6, view.IdCount);
        }

        /// <summary>
        /// A panic inside a frame: what the panicking iteration merged in the bridges, which a run with no frame keeps,
        /// is taken back by the pop that ends the run, and the oracle, which applied nothing, agrees again.
        /// </summary>
        [Fact]
        public void APanicInsideAFrameIsTakenBackByItsPop()
        {
            // The third iteration mints (Num 3) and panics on (f (Num 2)).
            var stats = new BridgeDiffStats();
            var view = BridgeDiffRunner.Run(Chain(12, probe: true), stats);
            Assert.Equal((1L, 0L), (stats.Panicked, stats.PanicsInsideFrames));
            Assert.Equal(4, view.IdCount);

            stats = new BridgeDiffStats();
            view = BridgeDiffRunner.Run(Chain(12, probe: true) with { Frames = [new(3, 5)] }, stats);
            Assert.Equal((1L, 1L, 1L), (stats.Panicked, stats.PanicsInsideFrames, stats.Pops));
            Assert.Equal(3, view.IdCount);
        }

        /// <summary>
        /// Rules that saturate inside a frame: the run goes on to the frame's pop, and after it the rules run again on
        /// the restored e-graph until they saturate there.
        /// </summary>
        [Fact]
        public void AFrameOpenAtSaturationRunsOnToItsPopAndPast()
        {
            var stats = new BridgeDiffStats();
            var view = BridgeDiffRunner.Run(Chain(20) with { Frames = [new(1, 8)] }, stats);
            Assert.Equal((5L, 1L, 5L, 5L), (stats.ChangedInsideFrames, stats.Pops, stats.ChangedAfterPops, stats.RebuildingAfterPops));
            Assert.Equal((1L, 14L, 10L), (stats.Saturated, stats.Iterations, stats.Minted));
            Assert.Equal(6, view.IdCount);
        }

        /// <summary>
        /// A program with frames lists <c>(push)</c> before each frame's first iteration and <c>(pop)</c> after its
        /// last, splitting the run there, as <see cref="BridgeDifferentialTests.Replay"/> prints it; a generated
        /// program lists a push and a pop for each of its frames.
        /// </summary>
        [Fact]
        public void AProgramListsItsFramesAsPushesAndPops()
        {
            int[][] schedule = [[0, 1], [0, 1], [0, 1], [0], [0, 1], [0, 1]];
            var program = Chain(6, probe: true) with { Schedule = schedule, Frames = [new(3, 3), new(2, 3), new(5, 6)] };
            var run = program.ToString().Split(Environment.NewLine)[^2];
            Assert.Equal("(run 1) (push) (run 1) (push) (run 1) (pop) (pop) (run-schedule (run (chain))) (push) (run 2) (pop) ; at most 10000 rows, 100000 matches per iteration", run);
            Assert.Equal("(run 6) ; at most 10000 rows, 100000 matches per iteration", Chain(6).ToString().Split(Environment.NewLine)[^2]);

            var generated = Enumerable.Range(1, 100).Select(seed => BridgeDiffGenerator.Generate(seed)).Where(p => p.Frames.Length > 0).ToList();
            Assert.NotEmpty(generated);
            Assert.All(generated, p =>
            {
                var text = p.ToString();
                Assert.True(p.HasValidFrames(), text);
                Assert.Equal(p.Frames.Length, text.Split("(push)").Length - 1);
                Assert.Equal(p.Frames.Length, text.Split("(pop)").Length - 1);
            });
        }

        /// <summary>
        /// Frames that leave the iterations, hold a seed phase or overlap without nesting are refused before anything
        /// runs (<see cref="BridgeDiffProgram.HasValidFrames"/>); a frame may push right after a seed phase.
        /// </summary>
        [Fact]
        public void InvalidFramesAreRefused()
        {
            BridgeDiffFrame[][] invalid = [[new(0, 1)], [new(3, 2)], [new(5, 7)], [new(1, 3), new(2, 4)]];
            foreach (var frames in invalid)
                Assert.Throws<ArgumentException>(() => BridgeDiffRunner.Run(Chain(6) with { Frames = frames }, new BridgeDiffStats()));

            var late = Chain(6) with { Seeds = [Term(0, Int(0)), new BridgeDiffSeed(BridgeDiffSeedKind.Term, 0, [Int(9)], 3)] };
            Assert.Throws<ArgumentException>(() => BridgeDiffRunner.Run(late with { Frames = [new(2, 3)] }, new BridgeDiffStats()));
            Assert.True((late with { Frames = [new(3, 4), new(1, 2), new(1, 1)] }).HasValidFrames());
        }

        /// <summary>
        /// A chain of integer leaves over one seed, <c>(Num 0)</c>, run for <paramref name="iterations"/> iterations:
        /// <c>(rule ((= x (Num k)) (&lt; k 5)) ((union x (Num (+ k 1)))))</c>, so that iterations one to five each mint
        /// the next leaf and union it into the first leaf's class, and the sixth changes nothing. With
        /// <paramref name="probe"/>, also <c>(rule ((= x (Num 2))) ((let y (f x))))</c>, a read of an id function that
        /// holds nothing, which panics in the third iteration, the first whose matches see <c>(Num 2)</c>.
        /// </summary>
        static BridgeDiffProgram Chain(int iterations, bool probe = false)
        {
            BridgeDiffFunction[] functions =
            [
                new("Num", BridgeDiffFunctionKind.Constructor, [I64], A, false),
                new("f", BridgeDiffFunctionKind.IdFunction, [A], A, false),
            ];
            var chain = new BridgeDiffRule("chain", [I64, A, BridgeDiffSort.Unit, I64, A],
                [new BridgeDiffAtom(0, [V(0, I64), V(1)], false)],
                [new BridgeDiffPrim(BridgeDiffPrimitive.Less, V(0, I64), Int(5), V(2, BridgeDiffSort.Unit))],
                [
                    new BridgeDiffAction(BridgeDiffActionKind.Call, -1, BridgeDiffPrimitive.Add, [V(0, I64), Int(1)], 3),
                    new BridgeDiffAction(BridgeDiffActionKind.Lookup, 0, default, [V(3, I64)], 4),
                    new BridgeDiffAction(BridgeDiffActionKind.Union, -1, default, [V(1), V(4)], -1),
                ],
                PlanStrategy.Gj, false);
            var read = new BridgeDiffRule("probe", [A, A],
                [new BridgeDiffAtom(0, [Int(2), V(0)], false)],
                [],
                [new BridgeDiffAction(BridgeDiffActionKind.Lookup, 1, default, [V(0)], 1)],
                PlanStrategy.Gj, false);
            return Program(functions, [Term(0, Int(0))], probe ? [chain, read] : [chain], iterations);
        }

        static BridgeDiffEntry V(int index, int sort = A) => BridgeDiffEntry.Variable(index, sort);

    }

}
