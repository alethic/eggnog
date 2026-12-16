using System;
using System.Collections.Generic;
using System.Linq;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Runs a bridge differential program three ways in lockstep, each iteration running the rules its schedule lists,
    /// and compares them after the seeds, after every iteration and after every pop of a frame: the bridge with
    /// semi-naive rules, the bridge with naive rules, and the naive oracle (<see cref="BridgeDiffOracle"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The views must agree modulo renaming (<see cref="BridgeDiffComparer"/>): equivalence classes over every id, and
    /// every function's rows. Each iteration's change flag (<see cref="IterationReport.Changed"/>, whether the rules'
    /// writes changed the e-graph) must agree with the oracle's. Iterations stop at the program's budget, when nothing
    /// changes in an iteration that ran every rule and no seed is left to run (saturation), when the tables outgrow the
    /// program's row cap, before an iteration the oracle cannot enumerate within its match budget, or after a panic.
    /// </para>
    /// <para>
    /// Panics: a right-hand-side read of a function without a default at a key it lacks panics. Every evaluation must
    /// panic in the same iteration, which does not depend on the evaluation (a match whose read misses is new when it
    /// first exists, so semi-naive evaluation sees it too). What a panicking iteration merged stays and is rebuilt
    /// (<see cref="EGraph.RunRules"/>), so each e-graph must still be well formed: canonical ids, one row per key,
    /// every class derived from the seeds. The run stops there, as the oracle applies nothing of a panicking iteration.
    /// </para>
    /// <para>
    /// Frames (<see cref="BridgeDiffProgram.Frames"/>): each evaluation saves its e-graph after the seeds that run
    /// before a frame's first iteration, before the row cap is tested, and restores it after the frame's last
    /// iteration has been compared; the restored views are compared at once, and in every iteration after. Saturation
    /// inside a frame does not stop the run, since the frame's pop takes back what its iterations changed: the run goes
    /// on to the pop, and the iteration after the pop tests saturation again. Any other stop pops every frame still
    /// open, innermost first, comparing after each: a panic's pops take back what the panicking iteration merged in
    /// the bridges, and the pops make an oracle that panicked or ran out of its match budget usable again.
    /// </para>
    /// <para>
    /// With <see cref="BridgeDiffProgram.Parallel"/>, both e-graphs run with parallel settings
    /// (<see cref="BridgeDiffBridge"/>). A disagreement throws <see cref="BridgeDiffMismatchException"/>; anything else
    /// the bridge throws (a validation error) propagates as it is.
    /// </para>
    /// </remarks>
    static class BridgeDiffRunner
    {

        /// <summary>
        /// Runs <paramref name="program"/>.
        /// </summary>
        /// <param name="program">The program.</param>
        /// <param name="stats">Receives what the program exercised.</param>
        /// <returns>The semi-naive e-graph's last view, which the others agree with.</returns>
        /// <exception cref="ArgumentException">The program's frames are not valid
        /// (<see cref="BridgeDiffProgram.HasValidFrames"/>).</exception>
        /// <exception cref="BridgeDiffMismatchException">The evaluations disagree.</exception>
        public static BridgeDiffView Run(BridgeDiffProgram program, BridgeDiffStats stats)
        {
            if (program.HasValidFrames() == false)
                throw new ArgumentException("The program's frames are not valid: each must lie within its iterations, hold no seed phase, and nest in or stay apart from every other.", nameof(program));

            var semi = new BridgeDiffBridge(program, semiNaive: true, program.Parallel);
            var naive = new BridgeDiffBridge(program, semiNaive: false, program.Parallel);
            var oracle = new BridgeDiffOracle(program, semi.Unit);
            if (naive.Unit != semi.Unit)
                throw new BridgeDiffMismatchException($"The two e-graphs store the unit value as {semi.Unit} and {naive.Unit}.");

            stats.Programs++;
            stats.LateSeedPrograms += program.Seeds.Any(s => s.Phase > 0) ? 1 : 0;
            stats.ParallelPrograms += program.Parallel ? 1 : 0;

            BridgeDiffView? last = null;
            void Check(string where)
            {
                var expected = oracle.View();
                last = semi.View();
                BridgeDiffComparer.Compare(program, expected, last, "the oracle", "the semi-naive bridge", where);
                BridgeDiffComparer.Compare(program, expected, naive.View(), "the oracle", "the naive bridge", where);
            }

            void RunSeeds(int phase)
            {
                semi.RunSeeds(phase);
                naive.RunSeeds(phase);
                oracle.RunSeeds(phase);
            }

            // The frames push in order and pop innermost first; the open ones are stacked, the innermost on top. Once
            // one has popped, the iterations run on from a restored root.
            var frames = program.FramesInPushOrder.ToArray();
            var pushed = 0;
            var open = new Stack<BridgeDiffFrame>();
            var poppedBefore = false;
            void Pop(string where)
            {
                open.Pop();
                semi.Pop();
                naive.Pop();
                oracle.Pop();
                stats.Pops++;
                Check(where);
            }

            RunSeeds(0);
            Check("after the seeds");
            semi.BuildRules();
            naive.BuildRules();

            for (var iteration = 1; iteration <= program.Iterations; iteration++)
            {
                if (program.Seeds.Any(s => s.Phase == iteration))
                {
                    RunSeeds(iteration);
                    Check($"after the seeds before iteration {iteration}");
                }

                for (; pushed < frames.Length && frames[pushed].PushBefore == iteration; pushed++)
                {
                    semi.Push();
                    naive.Push();
                    oracle.Push();
                    open.Push(frames[pushed]);
                    stats.Pushes++;
                }

                if (oracle.TotalRows > program.RowCap)
                {
                    stats.Capped++;
                    break;
                }

                var scheduled = program.Schedule[iteration - 1];
                var where = $"after iteration {iteration}";
                var unionsBefore = semi.EGraph.UnionCount;
                var incrementalBefore = poppedBefore ? IncrementalFlags(semi.EGraph.Database) : null;
                bool? expectedChanged;
                string? oraclePanic = null;
                try
                {
                    expectedChanged = oracle.Step(scheduled);
                }
                catch (BridgeDiffPanicException e)
                {
                    expectedChanged = false;
                    oraclePanic = e.Message;
                }

                if (expectedChanged is not bool changed)
                {
                    stats.OverBudget++;
                    break;
                }

                var (semiReport, semiPanic) = Step(semi, scheduled);
                var (naiveReport, naivePanic) = Step(naive, scheduled);
                if ((oraclePanic is null) != (semiPanic is null) || (oraclePanic is null) != (naivePanic is null))
                    throw new BridgeDiffMismatchException($"{where}: the oracle {Panicked(oraclePanic)}, the semi-naive bridge {Panicked(semiPanic)}, the naive bridge {Panicked(naivePanic)}.");

                if (oraclePanic is not null)
                {
                    last = semi.View();
                    BridgeDiffComparer.Compare(program, last, last, "the semi-naive bridge", "itself", where + ", which panicked");
                    var naiveView = naive.View();
                    BridgeDiffComparer.Compare(program, naiveView, naiveView, "the naive bridge", "itself", where + ", which panicked");
                    stats.Iterations++;
                    stats.Panicked++;
                    stats.PanicsInsideFrames += open.Count > 0 ? 1 : 0;
                    break;
                }

                Check(where);
                if (semiReport!.Changed != changed || naiveReport!.Changed != changed)
                    throw new BridgeDiffMismatchException($"{where}: the oracle {(changed ? "changed" : "did not change")}, the semi-naive bridge reports changed {semiReport.Changed}, the naive bridge {naiveReport!.Changed}.");

                stats.Iterations++;
                stats.ChangedIterations += changed ? 1 : 0;
                stats.ChangedInsideFrames += changed && open.Count > 0 ? 1 : 0;
                stats.ChangedAfterPops += changed && poppedBefore ? 1 : 0;
                stats.RebuildingIterations += semi.EGraph.UnionCount != unionsBefore ? 1 : 0;
                stats.RebuildingAfterPops += poppedBefore && semi.EGraph.UnionCount != unionsBefore ? 1 : 0;
                stats.IncrementalRebuildsAfterPops += incrementalBefore is not null && TurnedIncremental(incrementalBefore, IncrementalFlags(semi.EGraph.Database)) ? 1 : 0;
                stats.Minted += oracle.LastMinted;
                stats.OracleMatches += oracle.LastMatches;
                stats.PartialIterations += scheduled.Length < program.Rules.Length ? 1 : 0;
                foreach (var r in scheduled.Distinct())
                {
                    stats.SemiNaiveMatches += semiReport.RuleSetReport.NumMatches(program.Rules[r].Name);
                    stats.NaiveMatches += naiveReport.RuleSetReport.NumMatches(program.Rules[r].Name);
                }

                var popped = false;
                while (open.TryPeek(out var frame) && frame.PopAfter == iteration)
                {
                    Pop($"after the pop after iteration {iteration} of the frame pushed before iteration {frame.PushBefore}");
                    popped = true;
                    poppedBefore = true;
                }

                // Saturated: every rule ran and changed nothing, no seed is left, and no frame is open or just popped.
                // A pop puts back the root saved before the frame's iterations, whose saturation the next iteration
                // tests.
                if (changed == false && scheduled.Length == program.Rules.Length && program.Seeds.All(s => s.Phase <= iteration) && open.Count == 0 && popped == false)
                {
                    stats.Saturated++;
                    break;
                }
            }

            // A run that stopped early (the row cap, the match budget or a panic) pops the frames left open, innermost
            // first, which also takes back what a panicking iteration merged and makes an oracle usable again.
            while (open.TryPeek(out var frame))
                Pop($"after the pop of the frame pushed before iteration {frame.PushBefore}, at the end of the run");

            var final = oracle.View();
            stats.MergedIds += final.IdCount - Enumerable.Range(0, final.IdCount).Select(id => final.Find((uint)id)).Distinct().Count();
            for (var f = 0; f < program.Functions.Length; f++)
            {
                var function = program.Functions[f];
                var rows = final.Rows(f);
                stats.SubsumedRows += rows.Count(r => r.Subsumed);
                stats.KeylessRows += function.KeyCount == 0 ? rows.Count : 0;
                stats.WideRows += function.KeyCount > 3 ? rows.Count : 0;
                switch (function.Kind)
                {
                    case BridgeDiffFunctionKind.Min:
                    case BridgeDiffFunctionKind.Max:
                        stats.LatticeRows += rows.Count;
                        break;
                    case BridgeDiffFunctionKind.Relation:
                        stats.RelationRows += rows.Count;
                        break;
                }
            }

            return last!;
        }

        /// <summary>
        /// Runs one iteration of <paramref name="bridge"/>, catching a panic.
        /// </summary>
        /// <returns>The report, or the panic's message.</returns>
        static (IterationReport? Report, string? Panic) Step(BridgeDiffBridge bridge, int[] scheduled)
        {
            try
            {
                return (bridge.Step(scheduled), null);
            }
            catch (PanicException e)
            {
                return (null, e.Message);
            }
        }

        /// <summary>
        /// Whether each table of <paramref name="database"/> took the incremental path at its last rebuild
        /// (<see cref="SortedWritesTable.LastRebuildWasIncremental"/>), by table id.
        /// </summary>
        static bool[] IncrementalFlags(Database database)
        {
            var flags = new bool[database.TableCount];
            for (var i = 0; i < flags.Length; i++)
                flags[i] = database.TryGetTableInfo(new TableId(i), out var info) && info.Table is SortedWritesTable { LastRebuildWasIncremental: true };

            return flags;
        }

        /// <summary>
        /// Whether a table's flag in <paramref name="after"/> is set where <paramref name="before"/>'s is not: a table
        /// rebuilt incrementally between the two reads.
        /// </summary>
        static bool TurnedIncremental(bool[] before, bool[] after)
        {
            for (var i = 0; i < after.Length; i++)
            {
                if (after[i] && (i >= before.Length || before[i] == false))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Describes whether an evaluation panicked, for a disagreement's message.
        /// </summary>
        static string Panicked(string? panic) => panic is null ? "did not panic" : $"panicked ({panic})";

    }

}
