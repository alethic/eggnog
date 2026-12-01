using System;

using BenchmarkDotNet.Attributes;

namespace Eggnog.Relations.Benchmarks
{

    /// <summary>
    /// <c>find</c> in a child: the root's find (one hop on a frozen, compressed root), and the find of a child under a
    /// frozen chain: the root's find, then the levels of its frozen ancestors flattened into one map (one dense load or
    /// probe), then one probe of its own level. Chains of depth 1 and 3 over a frozen root of 1,000,000 ids with
    /// 500,000 unions; each level makes 1,000 unions of its own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each invocation finds the same 1,000,000 ids drawn from a fixed seed, through the raw finds
    /// (<see cref="LayeredUnionFind.Find"/>), which is what the engine's rewrites and lookups call, and through
    /// <see cref="Context.Find"/>, which adds the readability checks (and, for a context that is not frozen, the
    /// thread-domain enter). Every level above the leaf is frozen before its child is created, so the leaf finds
    /// through one flattened map for them (none at depth 1) and its own level, which is not frozen. Every case checks
    /// its checksum in the setup against a reference model, a union-find over the same unions in which a class's
    /// canonical id is its smallest, so a wrong find fails the run.
    /// </para>
    /// <para>The class is not sealed because BenchmarkDotNet generates a class that derives from it.</para>
    /// </remarks>
    public class ChildFindBenchmarks : IItemsPerInvocation
    {

        /// <summary>
        /// The number of root ids.
        /// </summary>
        public const int Ids = 1_000_000;

        /// <summary>
        /// The number of finds per invocation.
        /// </summary>
        public const int Finds = 1_000_000;

        /// <summary>
        /// The seed the unions and the ids to find are drawn from.
        /// </summary>
        public const int Seed = 0x5EED;

        Store? store;
        Context? leaf;
        uint[]? toFind;

        /// <summary>
        /// Gets or sets the depth of the leaf child.
        /// </summary>
        [Params(1, 3)]
        public int Depth { get; set; }

        /// <summary>
        /// Builds the frozen root and the chain, and checks every find against the reference model.
        /// </summary>
        /// <exception cref="InvalidOperationException">A find disagrees with the model.</exception>
        [GlobalSetup]
        public void GlobalSetup()
        {
            var random = new Random(Seed);
            store = new Store(ParallelHeuristics.Serial);
            var root = store.Root;
            for (var i = 0; i < Ids; i++)
                root.NewId();

            var rootUnions = Draw(random, Ids / 2);
            Stage(root, rootUnions);
            root.Rebuild();
            root.Freeze();

            var levels = new (uint, uint)[Depth][];
            for (var level = 0; level < Depth; level++)
                levels[level] = Draw(random, 1000);

            leaf = Chain(root, levels);
            toFind = new uint[Finds];
            for (var i = 0; i < Finds; i++)
                toFind[i] = (uint)random.Next(Ids);

            var model = new uint[Ids];
            for (var i = 0; i < Ids; i++)
                model[i] = (uint)i;

            Union(model, rootUnions);
            var atRoot = Sum(model);
            foreach (var unions in levels)
                Union(model, unions);

            var inLeaf = Sum(model);
            if (Root() != atRoot || FlattenedChain() != inLeaf || FlattenedChainChecked() != inLeaf)
                throw new InvalidOperationException("A find disagrees with the reference model.");
        }

        /// <summary>
        /// The frozen root's find.
        /// </summary>
        /// <returns>A checksum of the canonical ids.</returns>
        [Benchmark(Baseline = true)]
        public long Root() => Sum(store!.Root.UnionFind);

        /// <summary>
        /// The leaf's layered find under the frozen, flattened chain.
        /// </summary>
        /// <returns>A checksum of the canonical ids.</returns>
        [Benchmark]
        public long FlattenedChain() => Sum(leaf!.UnionFind);

        /// <summary>
        /// The leaf's layered find through <see cref="Context.Find"/>: checks and the domain enter included.
        /// </summary>
        /// <returns>A checksum of the canonical ids.</returns>
        [Benchmark]
        public long FlattenedChainChecked()
        {
            var context = leaf!;
            long sum = 0;
            foreach (var id in toFind!)
                sum += context.Find(id);

            return sum;
        }

        /// <summary>
        /// Builds a chain of <c>levels.Length</c> children under <paramref name="root"/>, each making its level's unions;
        /// every level above the leaf is frozen before its child is created.
        /// </summary>
        static Context Chain(Context root, (uint A, uint B)[][] levels)
        {
            var parent = root;
            Context? context = null;
            for (var level = 0; level < levels.Length; level++)
            {
                context = parent.CreateChild();
                Stage(context, levels[level]);
                context.Rebuild();
                if (level + 1 < levels.Length)
                    context.Freeze();

                parent = context;
            }

            return context!;
        }

        /// <summary>
        /// Draws <paramref name="count"/> unions of two root ids each.
        /// </summary>
        static (uint A, uint B)[] Draw(Random random, int count)
        {
            var unions = new (uint, uint)[count];
            for (var i = 0; i < count; i++)
                unions[i] = ((uint)random.Next(Ids), (uint)random.Next(Ids));

            return unions;
        }

        /// <summary>
        /// Stages <paramref name="unions"/> into the union-find of <paramref name="context"/>, in one write.
        /// </summary>
        static void Stage(Context context, (uint A, uint B)[] unions)
        {
            context.Write((unions, context.Store.UnionFindTable), static (state, args) =>
            {
                Span<uint> row = stackalloc uint[3];
                foreach (var (a, b) in args.unions)
                {
                    row[0] = a;
                    row[1] = b;
                    row[2] = state.Timestamp;
                    state.StageInsert(args.UnionFindTable, row);
                }

                return 0;
            });
        }

        /// <summary>
        /// Finds every id of the workload through <paramref name="find"/>.
        /// </summary>
        long Sum(LayeredUnionFind find)
        {
            long sum = 0;
            foreach (var id in toFind!)
                sum += find.Find(id);

            return sum;
        }

        /// <summary>
        /// Finds every id of the workload in the reference model.
        /// </summary>
        long Sum(uint[] model)
        {
            long sum = 0;
            foreach (var id in toFind!)
                sum += Find(model, id);

            return sum;
        }

        /// <summary>
        /// Applies <paramref name="unions"/> to the reference model: the larger of two canonical ids joins the smaller.
        /// </summary>
        static void Union(uint[] model, (uint A, uint B)[] unions)
        {
            foreach (var (a, b) in unions)
            {
                var ra = Find(model, a);
                var rb = Find(model, b);
                if (ra < rb)
                    model[rb] = ra;
                else if (rb < ra)
                    model[ra] = rb;
            }
        }

        /// <summary>
        /// Finds the canonical id of <paramref name="id"/> in the reference model, halving the path.
        /// </summary>
        static uint Find(uint[] model, uint id)
        {
            while (model[id] != id)
            {
                model[id] = model[model[id]];
                id = model[id];
            }

            return id;
        }

        /// <inheritdoc />
        /// <remarks>
        /// The finds of an invocation.
        /// </remarks>
        long IItemsPerInvocation.ItemsPerInvocation(string benchmarkMethod) => Finds;

    }

}
