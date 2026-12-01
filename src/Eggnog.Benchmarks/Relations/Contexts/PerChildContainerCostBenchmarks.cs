using System;

using BenchmarkDotNet.Attributes;

namespace Eggnog.Relations.Benchmarks
{

    /// <summary>
    /// What one child costs in containers of classes, as its root's containers grow: over a frozen root of 20,000,
    /// 200,000 and 2,000,000 vectors (<see cref="ContainerRootWorkload"/>), a child's container pass. A child's work is
    /// proportional to the containers it touches, never to the root's count, so time and allocated bytes per invocation
    /// must stay flat within 1.5× across the three sizes; the setup checks what one child's layer holds and shadows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pass (<see cref="ChildPass"/>): a child of the root unions <c>x(2j)</c> and <c>x(2j+1)</c> for 100 pairs,
    /// so each loser <c>x(2j+1)</c> is held by two vectors, which the child's rebuild claims through the root's element
    /// index and rebuilds in its layer: 200 claims, then the child is disposed, so the root never changes.
    /// </para>
    /// <para>
    /// Each invocation creates and disposes its own child, so BenchmarkDotNet chooses the invocation count; the memory
    /// diagnoser's allocated bytes per operation are the per-child bytes. The class is not sealed because
    /// BenchmarkDotNet generates a class that derives from it.
    /// </para>
    /// </remarks>
    public class PerChildContainerCostBenchmarks : IItemsPerInvocation
    {

        /// <summary>
        /// The unions one child makes.
        /// </summary>
        public const int Unions = 100;

        ContainerRootWorkload? workload;

        /// <summary>
        /// Gets or sets the number of the root's vectors, and of its classes.
        /// </summary>
        [Params(20_000, 200_000, 2_000_000)]
        public int RootContainers { get; set; }

        /// <summary>
        /// Builds the frozen root, and checks that one child holds exactly what it should.
        /// </summary>
        /// <exception cref="InvalidOperationException">A child holds or shadows other containers than
        /// expected.</exception>
        [GlobalSetup]
        public void GlobalSetup()
        {
            workload = new ContainerRootWorkload(RootContainers);
            var (held, shadowed) = Pass(workload);
            if (held != 2 * Unions || shadowed != 2 * Unions)
                throw new InvalidOperationException($"A child's pass holds {held} vectors and shadows {shadowed}; expected {2 * Unions} and {2 * Unions}.");
        }

        /// <summary>
        /// One child: creation, 100 unions, a rebuild that claims and rebuilds 200 vectors, disposal.
        /// </summary>
        /// <returns>The vectors the child's layer holds.</returns>
        [Benchmark]
        public long ChildPass() => Pass(workload!).Held;

        /// <summary>
        /// Runs the pass workload once over <paramref name="root"/>: what the child's layer holds and shadows.
        /// </summary>
        static (long Held, long Shadowed) Pass(ContainerRootWorkload root)
        {
            var x = root.Classes;
            var child = root.Store.Root.CreateChild();
            for (var j = 0; j < Unions; j++)
                child.Union(x[2 * j], x[2 * j + 1]);

            child.Rebuild();
            var layer = child.ContainerLayers!.LayerAt(root.Env.TypeId)!;
            var result = ((long)layer.OwnBase.Count, (long)layer.Shadowed.Count);
            child.Dispose();
            return result;
        }

        /// <inheritdoc />
        /// <remarks>
        /// The unions one child makes.
        /// </remarks>
        long IItemsPerInvocation.ItemsPerInvocation(string benchmarkMethod) => benchmarkMethod is nameof(ChildPass) ? Unions : 0;

    }

}
