using System;
using System.Collections.Generic;
using System.Linq;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// The context differential, over <see cref="ContextPair"/>. Random programs of id mints, unions, constructor
    /// get-or-adds, rows of functions, lattices and relations, rebuilds, children three deep, random freezes, disposal
    /// and retractions run on the engine and the naive <see cref="ReferenceContext"/> at once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only a frozen context has children. A step that makes a child picks its parent among the context it steps and
    /// that context's ancestors, which are frozen, and freezes the context first when it is the one picked; so a
    /// context is written only until its first child, every child starts as a copy of a parent that no longer
    /// changes, and every writable context is a leaf. When every live context is frozen, the program goes on in a new
    /// child of one of them (<see cref="PickWritable"/>).
    /// </para>
    /// <para>
    /// The id pool is kept small so keys collide and congruence cascades. Every writable context may retract, since it
    /// has no children and its parent, if any, is frozen. Checks compare views (exactly with the reference), lookups,
    /// column scans (in a child, from its own layer read apart from its view and from its view's ancestor layers) and
    /// scans since a clock reading; every rebuild runs the engine's invariant checker, and every write the lookup-path
    /// comparison.
    /// </para>
    /// <para>
    /// <c>EGGNOG_CONTEXT_SEEDS</c> sets the number of seeds (400 by default). A failing program prints itself.
    /// </para>
    /// </remarks>
    public class ContextDifferentialTests
    {

        /// <summary>
        /// The seeds to run: 400 by default, or as many as <c>EGGNOG_CONTEXT_SEEDS</c> says.
        /// </summary>
        public static TheoryData<int> Seeds()
        {
            var count = int.TryParse(Environment.GetEnvironmentVariable("EGGNOG_CONTEXT_SEEDS"), out var n) && n > 0 ? n : 400;
            var data = new TheoryData<int>();
            for (var seed = 0; seed < count; seed++)
                data.Add(seed);

            return data;
        }

        /// <summary>
        /// Random programs of 150 steps, contexts three deep: the engine agrees with the reference at every check. Odd
        /// seeds pass the rows written in children raw (<see cref="ContextProgram.RawChildWrites"/>).
        /// </summary>
        [Theory]
        [MemberData(nameof(Seeds))]
        public void RandomProgramsAgreeWithTheReference(int seed)
        {
            Run(seed, 150, rawChildWrites: seed % 2 == 1);
        }

        /// <summary>
        /// Longer programs, where classes grow, the rebuild's hide-and-copy step copies many rows, and deep chains
        /// freeze on top of each other; the coverage counters show the programs reach every branch of the child's
        /// rebuild.
        /// </summary>
        [Fact]
        public void LongProgramsAgree()
        {
            var coverage = new Coverage();
            for (var seed = 0; seed < 24; seed++)
                Run(100_000 + seed, 600, rawChildWrites: seed % 3 != 0, coverage);

            Assert.True(coverage.RowsCopied > 0, "no ancestor row was copied into a child");
#if DEBUG
            // Why a row was hidden is recorded in DEBUG builds of the engine only (TableLayer.ReasonFor).
            Assert.True(coverage.Mentions > 0, "no ancestor row was copied for naming a loser");
            Assert.True(coverage.KeyHeld > 0, "no ancestor row was copied for its key");
#endif
            Assert.True(coverage.AncestorRowsExamined > 0, "step 4 examined no ancestor row");
            Assert.True(coverage.Retractions > 0, "no child retracted a row");
            Assert.True(coverage.FrozenChildren > 0, "no child was frozen");
        }

        /// <summary>
        /// The root alone: a plain e-graph, with no contexts in play.
        /// </summary>
        [Theory]
        [MemberData(nameof(Seeds))]
        public void RandomRootProgramsAgree(int seed)
        {
            var root = ContextPair.Root();
            var live = new List<ContextPair> { root };
            var random = new Random(seed);
            try
            {
                for (var step = 0; step < 150; step++)
                    Step(random, root, live, allowChildren: false, retractions: true);

                root.Check();
            }
            catch (Exception e)
            {
                throw new Xunit.Sdk.XunitException($"seed {seed}: {e.Message}{Environment.NewLine}Program:{Environment.NewLine}{root.Program.Trace}", e);
            }
        }

        /// <summary>
        /// Runs one program and checks every live pair at the end.
        /// </summary>
        /// <param name="seed">The program's seed.</param>
        /// <param name="steps">The number of steps.</param>
        /// <param name="rawChildWrites">Whether rows written in children are passed raw
        /// (<see cref="ContextProgram.RawChildWrites"/>).</param>
        /// <param name="coverage">Accumulates what the program exercised, or <c>null</c>.</param>
        static void Run(int seed, int steps, bool rawChildWrites, Coverage? coverage = null)
        {
            var random = new Random(seed);
            var root = ContextPair.Root();
            root.Program.RawChildWrites = rawChildWrites;
            var live = new List<ContextPair> { root };
            var freezeAt = random.Next(3) == 0 ? random.Next(steps / 3, steps) : -1;
            try
            {
                for (var step = 0; step < steps; step++)
                {
                    if (step == freezeAt && root.IsFrozen == false)
                    {
                        root.Freeze();
                        root.Check();
                    }

                    if (PickWritable(random, live, coverage) is not { } pair)
                        break;

                    Step(random, pair, live, allowChildren: true, retractions: true, coverage);
                }

                foreach (var pair in live)
                {
                    pair.Check();
                    coverage?.Add(pair);
                }
            }
            catch (Exception e)
            {
                throw new Xunit.Sdk.XunitException($"seed {seed}: {e.Message}{Environment.NewLine}Program:{Environment.NewLine}{root.Program.Trace}", e);
            }
        }

        /// <summary>
        /// Picks the pair the next step of a program runs on: a writable pair of <paramref name="live"/>, at random.
        /// When every live pair is frozen, the program goes on in a new child of one of them above the deepest level,
        /// made after the disposal of a frozen leaf when <paramref name="live"/> is full.
        /// </summary>
        /// <param name="random">The program's generator.</param>
        /// <param name="live">The live pairs the program drives; a pair whose parent is not among them is the top of
        /// the program's tree.</param>
        /// <param name="coverage">Accumulates what a disposed pair exercised, or <c>null</c>.</param>
        /// <returns>The pair, or <c>null</c> when the program cannot go on.</returns>
        internal static ContextPair? PickWritable(Random random, List<ContextPair> live, Coverage? coverage = null)
        {
            var writable = live.Where(p => p.IsFrozen == false).ToList();
            if (writable.Count > 0)
                return writable[random.Next(writable.Count)];

            if (live.Count >= 8)
            {
                var leaves = live.Where(p => p.Children.Count == 0 && p.Parent is not null && live.Contains(p.Parent)).ToList();
                if (leaves.Count == 0)
                    return null;

                var leaf = leaves[random.Next(leaves.Count)];
                coverage?.Add(leaf);
                leaf.Dispose();
                live.Remove(leaf);
            }

            var parents = live.Where(p => p.Depth < 3).ToList();
            if (parents.Count == 0)
                return null;

            var child = parents[random.Next(parents.Count)].CreateChild();
            live.Add(child);
            return child;
        }

        /// <summary>
        /// One random step of <paramref name="pair"/>, a writable pair: mints, unions, rows, children, rebuilds and
        /// checks, plus freezes, retractions and the disposal of the pair, a leaf.
        /// </summary>
        internal static void Step(Random random, ContextPair pair, List<ContextPair> live, bool allowChildren, bool retractions, Coverage? coverage = null)
        {
            var schema = pair.Program.Schema;
            var ids = pair.VisibleIds();
            ulong Pick() => ids[random.Next(ids.Count)];

            var roll = random.Next(100);
            if (ids.Count < 2 || (roll < 12 && ids.Count < 14))
            {
                pair.NewId();
                return;
            }

            switch (roll)
            {
                case < 26:
                    pair.Union((uint)Pick(), (uint)Pick());
                    break;
                case < 44:
                    pair.GetOrAdd(schema.Pair, [Pick(), Pick()]);
                    break;
                case < 52:
                    pair.GetOrAdd(schema.Wrap, [Pick()]);
                    break;
                case < 58:
                    pair.Insert(schema.Pair, [Pick(), Pick()], Pick());
                    break;
                case < 63:
                    pair.Insert(schema.Low, [Pick()], (ulong)random.Next(10));
                    break;
                case < 66:
                    pair.Insert(schema.Bits, [Pick()], 1UL << random.Next(4));
                    break;
                case < 72:
                    pair.Insert(schema.Tag, [Pick(), (ulong)random.Next(3)]);
                    break;
                case < 76:
                    pair.GetOrAdd(schema.Named, [(ulong)random.Next(4)]);
                    break;
                case < 84:
                    if (allowChildren && live.Count < 8)
                        AddChild(random, pair, live);
                    break;
                case < 88:
                    pair.Rebuild();
                    break;
                case < 92:
                    foreach (var other in live.Where(p => p.Engine.IsDisposed == false))
                        other.Check();
                    break;
                case < 94:
                    if (allowChildren && pair.Parent is not null)
                    {
                        pair.Freeze();
                        pair.Check();
                    }

                    break;
                case < 98:
                    if (retractions)
                        Retract(random, pair, schema, Pick, coverage);
                    break;
                default:
                    if (allowChildren && pair.Parent is not null)
                    {
                        coverage?.Add(pair);
                        pair.Dispose();
                        live.Remove(pair);
                    }

                    break;
            }
        }

        /// <summary>
        /// Makes a child of <paramref name="pair"/> or of one of its ancestors in <paramref name="live"/>, at random
        /// among those above the deepest level, and adds it to <paramref name="live"/>. The ancestors are frozen; the
        /// pair, the writable leaf of its chain, is frozen first when it is picked.
        /// </summary>
        static void AddChild(Random random, ContextPair pair, List<ContextPair> live)
        {
            var parents = new List<ContextPair>();
            for (var p = pair; p is not null && live.Contains(p); p = p.Parent)
                if (p.Depth < 3)
                    parents.Add(p);

            if (parents.Count == 0)
                return;

            var parent = parents[random.Next(parents.Count)];
            if (parent.IsFrozen == false)
                parent.Freeze();

            live.Add(parent.CreateChild());
        }

        /// <summary>
        /// A retraction: of a key (usually one the pair sees), or of a whole table.
        /// </summary>
        static void Retract(Random random, ContextPair pair, ContextTestSchema schema, Func<ulong> pick, Coverage? coverage)
        {
            var table = schema.Tables[random.Next(schema.Tables.Count)];
            if (random.Next(8) == 0)
            {
                pair.Clear(table);
                return;
            }

            var key = new ulong[table.KeyCount];
            var rows = pair.Reference.View().Rows(table);
            if (rows.Count > 0 && random.Next(4) != 0)
            {
                rows[random.Next(rows.Count)].AsSpan(0, table.KeyCount).CopyTo(key);
            }
            else
            {
                for (var i = 0; i < key.Length; i++)
                    key[i] = table.IsId[i] ? pick() : (ulong)random.Next(4);
            }

            if (pair.Parent is not null && coverage is not null)
                coverage.Retractions++;

            pair.Delete(table, key);
        }

    }

}
