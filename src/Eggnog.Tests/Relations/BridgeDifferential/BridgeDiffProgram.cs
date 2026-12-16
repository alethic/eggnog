using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// A whole-program differential test of the bridge: a signature, seeds, rules and an iteration budget, generated
    /// from a seed (<see cref="BridgeDiffGenerator"/>), run by <see cref="BridgeDiffRunner"/> semi-naively, naively and
    /// through the oracle, shrunk when they disagree (<see cref="BridgeDiffShrinker"/>), and printed as the failure's
    /// reproduction.
    /// </summary>
    /// <param name="Seed">The seed it was generated from.</param>
    /// <param name="SortCount">The number of eq sorts.</param>
    /// <param name="Functions">The functions, in declaration order.</param>
    /// <param name="Seeds">The seeds, in order (their phases do not decrease).</param>
    /// <param name="Rules">The rules.</param>
    /// <param name="Schedule">The rules each iteration runs, by index, one entry per iteration: all of them, or a
    /// subset, as a schedule of rule sets would run them.</param>
    /// <param name="Iterations">The most iterations to run; fewer when the rules saturate or the tables outgrow
    /// <paramref name="RowCap"/>.</param>
    /// <param name="RowCap">The number of rows past which no further iteration runs.</param>
    /// <param name="MatchBudget">The most matches the oracle enumerates in one iteration; a program whose next
    /// iteration needs more stops before it.</param>
    /// <param name="Parallel">Whether both e-graphs use a parallel configuration (four threads, and the parallel
    /// rule-set executor whatever the database's size) rather than the serial one.</param>
    sealed record BridgeDiffProgram(int Seed, int SortCount, BridgeDiffFunction[] Functions, BridgeDiffSeed[] Seeds, BridgeDiffRule[] Rules, int[][] Schedule, int Iterations, int RowCap, int MatchBudget, bool Parallel)
    {

        /// <summary>
        /// Gets the frames: the iterations around which the root is saved and restored, egglog's push and pop
        /// (<see cref="BridgeDiffFrame"/>). Valid for the program (<see cref="HasValidFrames"/>), in any order; none by
        /// default.
        /// </summary>
        public BridgeDiffFrame[] Frames { get; init; } = [];

        /// <summary>
        /// Gets the frames in the order their pushes run: by <see cref="BridgeDiffFrame.PushBefore"/>, and of the
        /// frames pushed before one iteration, the outer one first. Each pops after its last iteration, and of the
        /// frames popped after one iteration, the inner one first.
        /// </summary>
        public IEnumerable<BridgeDiffFrame> FramesInPushOrder => Frames.OrderBy(f => f.PushBefore).ThenByDescending(f => f.PopAfter);

        /// <summary>
        /// Gets whether the frames are valid: each within the iterations
        /// (<c>1 &lt;= PushBefore &lt;= PopAfter &lt;= Iterations</c>), with no seed inside it (none whose phase is in
        /// <c>PushBefore + 1 .. PopAfter</c>), and any two of them nested or disjoint. Generation and shrinking keep
        /// them so.
        /// </summary>
        /// <returns><c>true</c> if the frames are valid.</returns>
        public bool HasValidFrames()
        {
            for (var i = 0; i < Frames.Length; i++)
            {
                var frame = Frames[i];
                if (frame.PushBefore < 1 || frame.PushBefore > frame.PopAfter || frame.PopAfter > Iterations)
                    return false;

                if (Seeds.Any(s => s.Phase > frame.PushBefore && s.Phase <= frame.PopAfter))
                    return false;

                for (var j = 0; j < i; j++)
                {
                    var other = Frames[j];
                    if (frame.Contains(other) == false && other.Contains(frame) == false && frame.IsDisjointFrom(other) == false)
                        return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Lists the program egglog-style: declarations, seeds (with their phases), rules (with their plan settings),
        /// and the run, with <c>(push)</c> before the first iteration of each frame, which runs after that iteration's
        /// seeds, and <c>(pop)</c> after its last.
        /// </summary>
        /// <returns>The listing.</returns>
        public override string ToString()
        {
            var b = new StringBuilder();
            b.Append("; bridge differential program, seed ").Append(Seed).Append(Parallel ? ", e-graphs parallel" : "").AppendLine();
            foreach (var function in Functions)
                b.AppendLine(function.ToString());

            for (var i = 0; i < Seeds.Length; i++)
                b.AppendLine(Seeds[i].Format(i, Functions));

            foreach (var rule in Rules)
                b.AppendLine(rule.Format(Functions));

            // The run, split where frames push and pop: each stretch of iterations between is listed as a run.
            var parts = new List<string>();
            var frames = FramesInPushOrder.ToArray();
            var first = 1;
            for (var iteration = 1; iteration <= Iterations && frames.Length > 0; iteration++)
            {
                var pushes = frames.Count(f => f.PushBefore == iteration);
                if (pushes > 0)
                {
                    if (first < iteration)
                        parts.Add(FormatRun(first, iteration - 1));

                    parts.AddRange(Enumerable.Repeat("(push)", pushes));
                    first = iteration;
                }

                var pops = frames.Count(f => f.PopAfter == iteration);
                if (pops > 0 || iteration == Iterations)
                {
                    parts.Add(FormatRun(first, iteration));
                    parts.AddRange(Enumerable.Repeat("(pop)", pops));
                    first = iteration + 1;
                }
            }

            if (frames.Length == 0)
                parts.Add(FormatRun(1, Iterations));

            b.AppendJoin(" ", parts);
            b.Append(" ; at most ").Append(RowCap).Append(" rows, ").Append(MatchBudget).AppendLine(" matches per iteration");
            return b.ToString();
        }

        /// <summary>
        /// Formats iterations <paramref name="first"/> to <paramref name="last"/> as one run: <c>(run n)</c> when each
        /// of them runs every rule, else a <c>(run-schedule ...)</c> of the rules each runs.
        /// </summary>
        string FormatRun(int first, int last)
        {
            var steps = Schedule.Skip(first - 1).Take(last - first + 1).ToArray();
            if (steps.All(s => s.Length == Rules.Length))
                return "(run " + (last - first + 1) + ")";

            var b = new StringBuilder("(run-schedule");
            foreach (var step in steps)
                b.Append(" (run (").AppendJoin(" ", step.Select(r => Rules[r].Name)).Append("))");

            return b.Append(')').ToString();
        }

    }

}
