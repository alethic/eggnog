using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Xunit;

namespace Eggnog.Tests.Differential
{

    /// <summary>
    /// The scope differential: random scope trees up to four deep, each child under a frozen parent, with host writes
    /// and runs in the writable scopes, local rules, and host queries, all over value-only tables, run with scopes as
    /// contexts and checked against the program's literal encoding at one root (<see cref="LiteralOracle"/>). At every
    /// check each scope's view and every query's answer must equal the oracle's facts for its context constant, except
    /// in a scope frozen as it is (<see cref="ScopedCommandKind.FreezeAsIs"/>), whose rules may not have matched its
    /// newest rows; its descendants, which saturate over those rows, are compared. With 300 seeds or more, some scope
    /// frozen as it is must differ from the oracle at a check, as only an unsaturated one can. 300 seeds by default;
    /// <c>EGGNOG_SEEDS</c> raises it. A failing program prints itself.
    /// </summary>
    public sealed class ScopeDifferentialTests
    {

        /// <summary>
        /// The number of seeds without <c>EGGNOG_SEEDS</c>.
        /// </summary>
        const int DefaultSeeds = 300;

        /// <summary>
        /// Every seed's program agrees with its literal encoding at every check. At most three failing programs are
        /// reported. With the default number of seeds or more, some scope frozen as it is differs from the encoding at
        /// a check, which shows that the driver freezes such a scope without saturating it.
        /// </summary>
        [Fact]
        public void ScopesAgreeWithTheLiteralEncoding()
        {
            var failures = new List<string>();
            var unsaturated = 0;
            for (var seed = 0; seed < Seeds() && failures.Count < 3; seed++)
                if (Run(seed, ref unsaturated) is { } failure)
                    failures.Add(failure);

            Assert.True(failures.Count == 0, string.Join("\n\n", failures));

            // Fewer seeds than the default may hold no scope frozen as it is that differs.
            if (Seeds() >= DefaultSeeds)
                Assert.True(unsaturated > 0, "no scope frozen as it is differs from the literal encoding");
        }

        /// <summary>
        /// The generator produces every shape the comparison relies on: trees four deep, at least two freezes, local
        /// rules, a scope's first run below rows frozen before any rule matched them, and a final check in every
        /// program.
        /// </summary>
        [Fact]
        public void TheGeneratedProgramsCoverEveryShapeUnderTest()
        {
            var programs = Enumerable.Range(0, DefaultSeeds).Select(s => ScopedProgram.Generate(s, false)).ToList();
            var creates = programs.SelectMany(p => p.Commands.Where(c => c.Kind == ScopedCommandKind.Create)).ToList();

            // Trees four deep, frozen prefixes, local rules, a first run below unmatched frozen rows.
            Assert.Contains(programs, p => Depths(p).Max() == 4);
            Assert.Contains(programs, p => p.Commands.Count(c => c.Kind == ScopedCommandKind.Freeze) >= 2);
            Assert.Contains(creates, c => c.Rules.Length > 0);
            Assert.Contains(programs, RunsAScopeBelowUnmatchedFrozenRows);
            Assert.All(programs, p => Assert.Equal(ScopedCommandKind.Check, p.Commands[^1].Kind));
        }

        /// <summary>
        /// Runs one seed; returns a description of the first disagreement, or <c>null</c>, and counts in
        /// <paramref name="unsaturated"/> the views of scopes frozen as they are that differ from the encoding.
        /// </summary>
        static string? Run(int seed, ref int unsaturated)
        {
            var program = ScopedProgram.Generate(seed, false);
            var scoped = new ScopedDriver(program, inheritWatermarks: true);
            var oracle = new LiteralOracle(program);
            var asIs = new HashSet<int>();
            for (var i = 0; i < program.Commands.Length; i++)
            {
                var command = program.Commands[i];
                Dictionary<int, string>? actual;
                Dictionary<int, string>? expected;
                try
                {
                    actual = scoped.Execute(command, named: false);
                    expected = oracle.Execute(command);
                }
                catch (Exception exception)
                {
                    return $"seed {seed}, command {i} ({command}) threw {exception}\n{program}";
                }

                if (command.Kind == ScopedCommandKind.FreezeAsIs)
                    asIs.Add(command.Scope);

                if (actual is null || expected is null)
                    continue;

                foreach (var (scope, rendering) in expected)
                {
                    // The oracle's fixpoint is not the view of a scope frozen as it is: count the views that differ.
                    if (asIs.Contains(scope))
                    {
                        if (string.Equals(actual[scope], rendering, StringComparison.Ordinal) == false)
                            unsaturated++;

                        continue;
                    }

                    if (string.Equals(actual[scope], rendering, StringComparison.Ordinal) == false)
                    {
                        return $"seed {seed}, check at command {i}, scope s{scope.ToString(CultureInfo.InvariantCulture)} ({scoped.Scopes[scope].Path}):\n"
                            + $"scoped:\n{actual[scope]}literal:\n{rendering}\nprogram:\n{program}";
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Gets each scope's depth.
        /// </summary>
        static int[] Depths(ScopedProgram program)
        {
            var parents = program.Parents();
            return parents.Select((_, s) =>
            {
                var depth = 0;
                for (var p = parents[s]; p >= 0; p = parents[p])
                    depth++;

                return depth;
            }).ToArray();
        }

        /// <summary>
        /// Gets whether a program runs a scope for the first time below a scope frozen as it is that holds rows assumed
        /// after a run at or above it, with no scope between the two that ran: the run inherits a watermark above 0 and
        /// below those rows, so it must match them itself. A run is a <see cref="ScopedCommandKind.Run"/>, a
        /// <see cref="ScopedCommandKind.Freeze"/>, or a check's saturation of a writable scope.
        /// </summary>
        static bool RunsAScopeBelowUnmatchedFrozenRows(ScopedProgram program)
        {
            var parents = program.Parents();
            var ran = new bool[parents.Length];
            var frozen = new bool[parents.Length];
            var unmatched = new bool[parents.Length];
            var frozenUnmatched = new bool[parents.Length];
            var created = 1;
            foreach (var command in program.Commands)
            {
                switch (command.Kind)
                {
                    case ScopedCommandKind.Create:
                        created++;
                        break;
                    case ScopedCommandKind.Assume:
                        unmatched[command.Scope] = true;
                        break;
                    case ScopedCommandKind.FreezeAsIs:
                        frozen[command.Scope] = true;
                        frozenUnmatched[command.Scope] = unmatched[command.Scope] && Ancestry(command.Scope).Any(s => ran[s]);
                        break;
                    case ScopedCommandKind.Check:
                        for (var s = 0; s < created; s++)
                            if (frozen[s] == false && Run(s))
                                return true;

                        break;
                    default:
                        if (Run(command.Scope))
                            return true;

                        if (command.Kind == ScopedCommandKind.Freeze)
                            frozen[command.Scope] = true;

                        break;
                }
            }

            return false;

            // Runs a scope; returns whether it is the scope's first run and inherits its watermark from at or above a
            // scope that froze unmatched rows.
            bool Run(int scope)
            {
                var first = ran[scope] == false && InheritsBelowUnmatchedRows(parents[scope]);
                ran[scope] = true;
                unmatched[scope] = false;
                return first;
            }

            // Whether, going up from a scope, one that froze unmatched rows comes before, or is, the first that ran.
            bool InheritsBelowUnmatchedRows(int scope)
            {
                for (var s = scope; s >= 0; s = parents[s])
                {
                    if (frozenUnmatched[s])
                        return true;

                    if (ran[s])
                        return false;
                }

                return false;
            }

            // The scope and its ancestors; none for -1.
            IEnumerable<int> Ancestry(int scope)
            {
                for (var s = scope; s >= 0; s = parents[s])
                    yield return s;
            }
        }

        /// <summary>
        /// The number of seeds: <c>EGGNOG_SEEDS</c>, or <see cref="DefaultSeeds"/>.
        /// </summary>
        static int Seeds() =>
            int.TryParse(Environment.GetEnvironmentVariable("EGGNOG_SEEDS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seeds) && seeds > 0
                ? seeds
                : DefaultSeeds;

    }

}
