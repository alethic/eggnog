using System;
using System.Collections.Generic;
using System.Linq;

namespace Eggnog.Tests.Values
{

    /// <summary>
    /// Generates random container programs from a seed (<see cref="Generate"/>): operations over containers of classes
    /// (<see cref="ContainerProgramOp"/>) in a tree of scopes up to three levels below the root, with snapshots to
    /// compare. Only a frozen scope has children, so every scope freezes before its first child and then only reads. A
    /// program has one of three shapes: a root that writes until it makes its first child, beside which it then reads
    /// and makes more children; a root that writes a little and freezes, with two or three subtrees of children beneath
    /// it, each with its own frozen and writable levels; or a root that writes a little and freezes, with one subtree
    /// beside which it reads and makes more children. While the root writes, it pushes and pops levels, at most
    /// <see cref="MaxDepth"/> deep, and it pops every level before it freezes, since a root that holds one does not
    /// freeze. Deterministic for a seed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every write takes a key fresh in its scope's range, or one whose write a pop took back, so no write conflicts
    /// with another, at the root or in the replay. A scope that writes has no children, so an operation that reads the
    /// scope's own facts to decide what it writes, a run of the rules or a host <c>vec-union</c>, sees in the replay
    /// of the scope's chain what it saw in the program.
    /// </para>
    /// <para>
    /// Pushes and pops are drawn from a stream of their own, seeded from the seed, so a program that draws none is the
    /// program the rest of the generator makes from its seed. A pop gives the root's model back the keys it held at the
    /// push: the keys the level's writes took are fresh again, and the reads after the pop leave its containers out.
    /// </para>
    /// <para>
    /// Keys read (<c>K1</c>, <c>K2</c>) are mostly keys the scope's chain gave a container (a vector, for the
    /// operations that read <c>fv</c>), sometimes a key that holds nothing, so reads, rule triggers and host
    /// <c>vec-union</c>s mostly meet a container. Unions are rarer than writes, so containers survive long enough to be
    /// rebuilt. Every live scope ends with a snapshot.
    /// </para>
    /// </remarks>
    static class ContainerProgramGenerator
    {

        /// <summary>
        /// The number of operations.
        /// </summary>
        const int OperationCount = (int)ContainerProgramOp.Query + 1;

        /// <summary>
        /// The most push levels the root holds open at once: each push copies the graph.
        /// </summary>
        const int MaxDepth = 3;

        /// <summary>
        /// Mixed into the seed of the stream that pushes and pops are drawn from.
        /// </summary>
        const int LevelSalt = 0x5A17ED;

        /// <summary>
        /// Generates the program of <paramref name="seed"/>.
        /// </summary>
        /// <param name="seed">The seed.</param>
        /// <param name="shape">Receives the program's shape, for messages.</param>
        /// <returns>The steps.</returns>
        public static List<ContainerProgramStep> Generate(int seed, out string shape)
        {
            var rng = new Random(seed);
            var mode = rng.Next(3);
            var nextId = 0;
            var root = new ContainerProgramScopeModel(0, null);

            // The setup writes key 0 of every function.
            root.Keys.Add(0);
            root.VectorKeys.Add(0);
            var steps = new List<ContainerProgramStep>();
            var levels = new Random(seed ^ LevelSalt);
            var saved = new Stack<(long[] Keys, long[] VectorKeys, int NextKey)>();
            for (var i = rng.Next(0, 6); i > 0; i--)
            {
                steps.Add(RandomOperation(rng, root));
                Level(levels, root, saved, steps);
            }

            if (mode == 0)
            {
                // The root writes on until it makes its first child, which it freezes for: its steps are drawn as those
                // of a subtree's scope are, a disposal or a freeze leaving it as it is.
                shape = "root that writes until its first child";
                for (var roll = rng.Next(100); roll >= 8; roll = rng.Next(100))
                {
                    if (roll >= 17)
                        steps.Add(RandomOperation(rng, root));
                    else if (roll >= 13)
                        steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Snapshot, 0, 0, default, 0, 0, 0, 0, 0, 0));

                    Level(levels, root, saved, steps);
                }
            }
            else
            {
                shape = mode == 1 ? "frozen root" : "root frozen after its setup";
            }

            while (saved.Count > 0)
                Pop(root, saved, steps);

            root.Frozen = true;
            steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Freeze, 0, 0, default, 0, 0, 0, 0, 0, 0));
            for (var t = mode == 1 ? rng.Next(2, 4) : 1; t > 0; t--)
            {
                var top = new ContainerProgramScopeModel(++nextId, root);
                steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Create, top.Id, 0, default, 0, 0, 0, 0, 0, 0));
                steps.AddRange(Subtree(rng, root, top, mode != 1, mode == 1 ? 33 : 56, ref nextId));
            }

            return steps;
        }

        /// <summary>
        /// Generates the steps of the subtree under <paramref name="top"/>, and of the frozen root too when
        /// <paramref name="rootActs"/>: it reads and makes more children.
        /// </summary>
        static List<ContainerProgramStep> Subtree(Random rng, ContainerProgramScopeModel root, ContainerProgramScopeModel top,
            bool rootActs, int count, ref int nextId)
        {
            var steps = new List<ContainerProgramStep>();
            var nodes = new List<ContainerProgramScopeModel> { top };
            if (rootActs)
                nodes.Add(root);

            for (var step = 0; step < count; step++)
            {
                var live = nodes.Where(n => n.Disposed == false).ToList();
                var node = live[rng.Next(live.Count)];
                var roll = rng.Next(100);
                if (roll < 8)
                {
                    // A scope freezes before its first child, which its parent, frozen as every parent is, allows.
                    if (node.Chain().Count < 4)
                    {
                        if (node.Frozen == false)
                        {
                            node.Frozen = true;
                            steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Freeze, node.Id, 0, default, 0, 0, 0, 0, 0, 0));
                        }

                        var child = new ContainerProgramScopeModel(++nextId, node);
                        nodes.Add(child);
                        steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Create, child.Id, node.Id, default, 0, 0, 0, 0, 0, 0));
                    }

                    continue;
                }

                if (roll < 11)
                {
                    if (node != root && node != top)
                    {
                        steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Snapshot, node.Id, 0, default, 0, 0, 0, 0, 0, 0));
                        steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Dispose, node.Id, 0, default, 0, 0, 0, 0, 0, 0));
                        node.Disposed = true;
                    }

                    continue;
                }

                if (roll < 13)
                {
                    if (node.Frozen == false)
                    {
                        node.Frozen = true;
                        steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Freeze, node.Id, 0, default, 0, 0, 0, 0, 0, 0));
                    }

                    continue;
                }

                if (roll < 17)
                {
                    steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Snapshot, node.Id, 0, default, 0, 0, 0, 0, 0, 0));
                    continue;
                }

                steps.Add(RandomOperation(rng, node));
            }

            foreach (var node in nodes.Where(n => n.Disposed == false))
                steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Snapshot, node.Id, 0, default, 0, 0, 0, 0, 0, 0));

            return steps;
        }

        /// <summary>
        /// Draws whether the writable root opens or closes a push level here, from the stream of levels: now and then a
        /// push while the root holds fewer than <see cref="MaxDepth"/>, a little more often a pop while it holds one.
        /// </summary>
        static void Level(Random levels, ContainerProgramScopeModel root, Stack<(long[] Keys, long[] VectorKeys, int NextKey)> saved,
            List<ContainerProgramStep> steps)
        {
            var roll = levels.Next(10);
            if (roll < 2 && saved.Count < MaxDepth)
            {
                saved.Push((root.Keys.ToArray(), root.VectorKeys.ToArray(), root.NextKey));
                steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Push, 0, 0, default, 0, 0, 0, 0, 0, 0));
            }
            else if (roll is >= 2 and < 5 && saved.Count > 0)
            {
                Pop(root, saved, steps);
            }
        }

        /// <summary>
        /// Closes the root's innermost push level and gives the root's model back the keys it held at the push.
        /// </summary>
        static void Pop(ContainerProgramScopeModel root, Stack<(long[] Keys, long[] VectorKeys, int NextKey)> saved, List<ContainerProgramStep> steps)
        {
            var (keys, vectorKeys, nextKey) = saved.Pop();
            root.Keys.Clear();
            root.Keys.AddRange(keys);
            root.VectorKeys.Clear();
            root.VectorKeys.AddRange(vectorKeys);
            root.NextKey = nextKey;
            steps.Add(new ContainerProgramStep(ContainerProgramStepKind.Pop, 0, 0, default, 0, 0, 0, 0, 0, 0));
        }

        /// <summary>
        /// Generates an operation the scope may apply, one that only reads in a frozen scope, and records the key a
        /// container write takes.
        /// </summary>
        static ContainerProgramStep RandomOperation(Random rng, ContainerProgramScopeModel node)
        {
            var chain = node.Chain();
            while (true)
            {
                var op = (ContainerProgramOp)rng.Next(OperationCount);
                if (op is ContainerProgramOp.Union or ContainerProgramOp.UnionAdd && rng.Next(3) == 0)
                    continue;

                var step = new ContainerProgramStep(ContainerProgramStepKind.Operation, node.Id, 0, op, rng.Next(6), rng.Next(6), rng.Next(6), 0, 0, 0);
                if (node.Frozen && step.ReadsOnly == false)
                    continue;

                // A key of the chain that holds a container (a vector for the operations that read fv), or now and then
                // one that holds nothing, past every key a scope's range gives out.
                var vectors = op is ContainerProgramOp.HostVectorUnion or ContainerProgramOp.CheckVectors or ContainerProgramOp.CheckConstantVector
                    or ContainerProgramOp.VectorUnion;
                var keys = chain.SelectMany(n => vectors ? n.VectorKeys : n.Keys).ToArray();
                long Read() => keys.Length == 0 || rng.Next(8) == 0 ? chain[rng.Next(chain.Count)].Base + 98 : keys[rng.Next(keys.Length)];
                var key = step.ReadsOnly ? node.Base : node.Base + node.NextKey++;
                var k1 = rng.Next(10) == 0 ? 99 : Read();
                step = step with { K = key, K1 = k1, K2 = Read() };
                if (op is ContainerProgramOp.Vector or ContainerProgramOp.VectorOfAdd or ContainerProgramOp.Batch)
                    node.VectorKeys.Add(key);

                if (op is ContainerProgramOp.Vector or ContainerProgramOp.VectorOfAdd or ContainerProgramOp.Batch or ContainerProgramOp.NestedVector
                    or ContainerProgramOp.Set or ContainerProgramOp.Map or ContainerProgramOp.MultiSet or ContainerProgramOp.Pair or ContainerProgramOp.Function)
                    node.Keys.Add(key);

                return step;
            }
        }

    }

}
