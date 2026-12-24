using System;
using System.Diagnostics;
using System.Linq;

using Xunit;

namespace Eggnog.Tests.Values
{

    /// <summary>
    /// A property of containers of classes in child scopes: random programs (<see cref="ContainerProgramGenerator"/>)
    /// of vectors, sets, maps, multisets, pairs and function values of classes and vectors of vectors, written,
    /// unioned, made by rules with container primitives and host batches, at the root and in children and grandchildren
    /// of frozen scopes, each scope freezing before its first child, agree in every child, modulo ids, with a fresh
    /// root replaying the same commands: the rows of every table, the outcomes of reads, queries and extractions, and
    /// the costs of every class (<see cref="ContainerProgramRunner"/>). While the root writes, it pushes and pops
    /// levels: the root agrees with the replay at each push and before each pop, a pop gives back the root as its push
    /// found it, and the replays after a pop leave out what the pop took back. The invariants of every live context are
    /// checked after every step.
    /// </summary>
    /// <remarks>
    /// The expectation is a fresh root's replay of the commands of a child's chain, the copy egglog's push makes, not
    /// egglog's binary. Environment variables:
    /// <c>EGGNOG_CHILD_CONTAINERS_SOAK</c> runs <see cref="Soak"/> for that many seconds over fresh seeds, from
    /// <c>EGGNOG_CHILD_CONTAINERS_SEED_BASE</c> if set (otherwise a random base, printed); <c>EGGNOG_CHILD_CONTAINERS_SEED</c>
    /// replays one seed in <see cref="Replay"/> and prints its program.
    /// </remarks>
    public sealed class ChildContainerPropertyTests
    {

        /// <summary>
        /// The seeds every run checks.
        /// </summary>
        static readonly int[] Seeds = Enumerable.Range(1, 12).ToArray();

        readonly ITestOutputHelper output;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        public ChildContainerPropertyTests(ITestOutputHelper output)
        {
            this.output = output;
        }

        /// <summary>
        /// The fixed seeds' programs agree with their replays, and between them reach children's operations, snapshots
        /// of every shape, and pops of the root that take back operations.
        /// </summary>
        [Fact]
        public void ChildrensContainersAgreeWithAFreshRootReplayingTheSameCommands()
        {
            var snapshots = 0;
            var childOperations = 0;
            var pops = 0;
            var popped = 0;
            foreach (var seed in Seeds)
            {
                var runner = RunOne(seed);
                snapshots += runner.Snapshots;
                childOperations += runner.ChildOperations;
                pops += runner.Pops;
                popped += runner.PoppedOperations;
            }

            output.WriteLine($"seeds {Seeds[0]}..{Seeds[^1]}: {snapshots} snapshots, {childOperations} operations in children, "
                + $"{pops} pops of the root, {popped} operations popped");
            Assert.True(childOperations > 10 * Seeds.Length, $"too few operations in children: {childOperations}");
            Assert.True(pops > 0 && popped > 0, $"too few pops of the root: {pops}, taking back {popped} operations");
        }

        /// <summary>
        /// A time-boxed soak over fresh seeds, for <c>EGGNOG_CHILD_CONTAINERS_SOAK</c> seconds.
        /// </summary>
        [Fact]
        public void Soak()
        {
            var seconds = int.TryParse(Environment.GetEnvironmentVariable("EGGNOG_CHILD_CONTAINERS_SOAK"), out var s) && s > 0 ? s : 0;
            Assert.SkipUnless(seconds > 0, "Set EGGNOG_CHILD_CONTAINERS_SOAK to a number of seconds to soak the child containers property.");

            var start = int.TryParse(Environment.GetEnvironmentVariable("EGGNOG_CHILD_CONTAINERS_SEED_BASE"), out var b) ? b : Random.Shared.Next(1 << 30);
            output.WriteLine($"soaking from seed {start} for {seconds} s");
            var clock = Stopwatch.StartNew();
            var seed = start;
            while (clock.Elapsed.TotalSeconds < seconds)
                RunOne(seed++);

            output.WriteLine($"seeds {start}..{seed - 1} agree");
        }

        /// <summary>
        /// Replays the program of the seed <c>EGGNOG_CHILD_CONTAINERS_SEED</c> names and prints it.
        /// </summary>
        [Fact]
        public void Replay()
        {
            var spec = Environment.GetEnvironmentVariable("EGGNOG_CHILD_CONTAINERS_SEED");
            Assert.SkipUnless(int.TryParse(spec, out var seed), "Set EGGNOG_CHILD_CONTAINERS_SEED to a seed to replay one child containers program.");

            var steps = ContainerProgramGenerator.Generate(seed, out var shape);
            output.WriteLine($"seed {seed}, {shape}:");
            foreach (var step in steps)
                output.WriteLine("  " + step);

            RunOne(seed);
        }

        /// <summary>
        /// Runs the program of <paramref name="seed"/> and fails with its seed, shape and first failures if it does not
        /// agree with its replays.
        /// </summary>
        static ContainerProgramRunner RunOne(int seed)
        {
            var steps = ContainerProgramGenerator.Generate(seed, out var shape);
            var runner = new ContainerProgramRunner(steps);
            runner.Run();
            if (runner.Failures.Count > 0)
                Assert.Fail($"seed {seed} ({shape}, {steps.Count} steps; replay it with EGGNOG_CHILD_CONTAINERS_SEED={seed}): {runner.Failures.Count} failures, first:\n{string.Join("\n", runner.Failures.Take(3))}");

            return runner;
        }

    }

}
