using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// A differential for raw writes. The context differential's facade canonicalizes every written id before it
    /// writes, so it never exercises raw writes; here rows and get-or-add keys are written raw (ids possibly stale) at
    /// every level. Rows a child writes are canonicalized and stamped when they merge, so a child's view is exactly the
    /// reference's (every visible id cell canonical), and so is the root's once it is frozen, since freezing settles
    /// it. The root's own unsettled view is egglog's and is not compared.
    /// </summary>
    /// <remarks>
    /// Only a frozen context has children: a step that makes a child picks its parent among the context it steps and
    /// that context's ancestors, which are frozen, and freezes the context first when it is the one picked. So a
    /// context is written only until its first child, and every writable context is a leaf; when every live context
    /// is frozen, the program goes on in a new child of one of them (<see cref="PickWritable"/>).
    /// </remarks>
    public class RawWriteDifferentialTests
    {

        /// <summary>
        /// One context of a program, with its reference and the ids minted in it.
        /// </summary>
        sealed class Node
        {

            /// <summary>
            /// Initializes a node over <paramref name="context"/> and its <paramref name="reference"/>.
            /// </summary>
            public Node(Context context, ReferenceContext reference, Node? parent)
            {
                Context = context;
                Reference = reference;
                Parent = parent;
                Depth = parent is null ? 0 : parent.Depth + 1;
            }

            /// <summary>
            /// Gets the engine's context.
            /// </summary>
            public Context Context { get; }

            /// <summary>
            /// Gets the reference context.
            /// </summary>
            public ReferenceContext Reference { get; }

            /// <summary>
            /// Gets the parent node, or <c>null</c> for the root.
            /// </summary>
            public Node? Parent { get; }

            /// <summary>
            /// Gets the depth; 0 for the root.
            /// </summary>
            public int Depth { get; }

            /// <summary>
            /// Gets the ids minted in this context.
            /// </summary>
            public List<uint> Own { get; } = new();

            /// <summary>
            /// Gets the live child nodes.
            /// </summary>
            public List<Node> Children { get; } = new();

            /// <summary>
            /// Gets the ids the context may name: those of its chain, root first.
            /// </summary>
            public List<uint> Ids()
            {
                var ids = Parent?.Ids() ?? new List<uint>();
                ids.AddRange(Own);
                return ids;
            }

        }

        /// <summary>
        /// The seeds to run: 300.
        /// </summary>
        public static TheoryData<int> Seeds()
        {
            var data = new TheoryData<int>();
            for (var seed = 0; seed < 300; seed++)
                data.Add(seed);

            return data;
        }

        /// <summary>
        /// Random programs of 200 steps with raw writes at every level: every child, and the root once frozen, holds
        /// only canonical id cells and agrees with the reference.
        /// </summary>
        [Theory]
        [MemberData(nameof(Seeds))]
        public void RawWritesGiveCanonicalChildViews(int seed)
        {
            var random = new Random(seed);
            var store = new Store(ParallelHeuristics.Serial);
            var schema = new ContextTestSchema(store);
            var root = new Node(store.Root, new ReferenceContext(schema.Tables, null, new HashSet<ulong>()), null);
            var live = new List<Node> { root };
            var trace = new StringBuilder();
            var freezeAt = random.Next(2) == 0 ? random.Next(40, 160) : -1;
            try
            {
                for (var step = 0; step < 200; step++)
                {
                    if (step == freezeAt && root.Context.IsFrozen == false)
                    {
                        trace.AppendLine("root: freeze");
                        root.Context.Freeze();
                        Check(root, schema, trace);
                    }

                    if (PickWritable(random, live, trace) is not { } node)
                        break;

                    Step(random, node, live, schema, trace);
                }

                foreach (var node in live)
                    if (node.Parent is not null || node.Context.IsFrozen)
                        Check(node, schema, trace);
            }
            catch (Exception e)
            {
                throw new Xunit.Sdk.XunitException($"seed {seed}: {e.Message}{Environment.NewLine}{trace}", e);
            }
        }

        /// <summary>
        /// Names a node by its path from the root, for the trace.
        /// </summary>
        static string Name(Node node) => node.Parent is null ? "r" : Name(node.Parent) + "." + node.Parent.Children.IndexOf(node);

        /// <summary>
        /// Picks the node the next step of a program runs on: a writable node of <paramref name="live"/>, at random.
        /// When every live node is frozen, the program goes on in a new child of one of them above the deepest level,
        /// made after the disposal of a frozen leaf when <paramref name="live"/> is full.
        /// </summary>
        /// <returns>The node, or <c>null</c> when the program cannot go on.</returns>
        static Node? PickWritable(Random random, List<Node> live, StringBuilder trace)
        {
            var writable = live.Where(n => n.Context.IsFrozen == false).ToList();
            if (writable.Count > 0)
                return writable[random.Next(writable.Count)];

            if (live.Count >= 8)
            {
                var leaves = live.Where(n => n.Parent is not null && n.Children.Count == 0).ToList();
                if (leaves.Count == 0)
                    return null;

                DisposeLeaf(leaves[random.Next(leaves.Count)], live, trace);
            }

            var parents = live.Where(n => n.Depth < 3).ToList();
            return parents.Count == 0 ? null : AddChild(parents[random.Next(parents.Count)], live, trace);
        }

        /// <summary>
        /// Makes a child of <paramref name="parent"/>, which is frozen first when it is writable, and adds it to
        /// <paramref name="live"/>.
        /// </summary>
        /// <returns>The child.</returns>
        static Node AddChild(Node parent, List<Node> live, StringBuilder trace)
        {
            var name = Name(parent);
            if (parent.Context.IsFrozen == false)
            {
                trace.AppendLine($"{name}: freeze");
                parent.Context.Freeze();
            }

            trace.AppendLine($"{name}: child");
            var child = new Node(parent.Context.CreateChild(), parent.Reference.CreateChild(parent.Ids().Select(i => (ulong)i)), parent);
            parent.Children.Add(child);
            live.Add(child);
            return child;
        }

        /// <summary>
        /// Disposes <paramref name="node"/>, a leaf below the root, and removes it from <paramref name="live"/>.
        /// </summary>
        static void DisposeLeaf(Node node, List<Node> live, StringBuilder trace)
        {
            trace.AppendLine($"{Name(node)}: dispose");
            node.Context.Dispose();
            node.Parent!.Children.Remove(node);
            live.Remove(node);
        }

        /// <summary>
        /// One random step of <paramref name="node"/>, a writable node: mints, unions, raw rows and get-or-adds,
        /// children (of the node, frozen first, or of one of its ancestors), rebuilds, checks, freezes and the disposal
        /// of the node, a leaf.
        /// </summary>
        static void Step(Random random, Node node, List<Node> live, ContextTestSchema schema, StringBuilder trace)
        {
            var ids = node.Ids();
            uint Pick() => ids[random.Next(ids.Count)];
            var roll = random.Next(100);
            var name = Name(node);
            if (ids.Count < 2 || (roll < 10 && ids.Count < 14))
            {
                var id = node.Context.NewId();
                node.Own.Add(id);
                trace.AppendLine($"{name}: new {id}");
                return;
            }

            switch (roll)
            {
                case < 28:
                {
                    var (a, b) = (Pick(), Pick());
                    trace.AppendLine($"{name}: union {a} {b}");
                    node.Context.Union(a, b);
                    node.Reference.Union(a, b);
                    break;
                }
                case < 44:
                    GetOrAdd(node, schema.Pair, [Pick(), Pick()], trace);
                    break;
                case < 50:
                    GetOrAdd(node, schema.Wrap, [Pick()], trace);
                    break;
                case < 58:
                    RawInsert(node, schema.Pair, [Pick(), Pick(), Pick()], trace);
                    break;
                case < 66:
                    RawInsert(node, schema.Low, [Pick(), (uint)random.Next(10)], trace);
                    break;
                case < 72:
                    RawInsert(node, schema.Tag, [Pick(), (uint)random.Next(3)], trace);
                    break;
                case < 76:
                    GetOrAdd(node, schema.Named, [(uint)random.Next(4)], trace);
                    break;
                case < 86:
                    if (live.Count < 8)
                    {
                        var parents = new List<Node>();
                        for (var n = node; n is not null; n = n.Parent)
                            if (n.Depth < 3)
                                parents.Add(n);

                        AddChild(parents[random.Next(parents.Count)], live, trace);
                    }

                    break;
                case < 90:
                    trace.AppendLine($"{name}: rebuild");
                    node.Context.Rebuild();
                    break;
                case < 94:
                    foreach (var other in live.ToArray())
                        if (other.Parent is not null || other.Context.IsFrozen)
                            Check(other, schema, trace);

                    break;
                case < 97:
                    if (node.Parent is not null)
                    {
                        trace.AppendLine($"{name}: freeze");
                        node.Context.Freeze();
                        Check(node, schema, trace);
                    }

                    break;
                default:
                    if (node.Parent is not null)
                        DisposeLeaf(node, live, trace);

                    break;
            }
        }

        /// <summary>
        /// Stages <paramref name="row"/> into <paramref name="table"/> as written, and asserts it in the reference.
        /// </summary>
        static void RawInsert(Node node, LogicalTable table, uint[] row, StringBuilder trace)
        {
            trace.AppendLine($"{Name(node)}: raw {table.Name}({string.Join(",", row)})");
            node.Context.Write(state =>
            {
                var cells = new uint[table.EngineArity];
                Array.Copy(row, cells, row.Length);
                cells[table.Arity] = state.Timestamp;
                state.StageInsert(table.Id, cells);
                return 0;
            });
            node.Reference.Insert(table, row.Select(c => (ulong)c).ToArray());
        }

        /// <summary>
        /// Looks <paramref name="key"/> up in <paramref name="table"/> as written, minting an id for a missing key, and
        /// asserts a new row in the reference.
        /// </summary>
        static void GetOrAdd(Node node, LogicalTable table, uint[] key, StringBuilder trace)
        {
            var store = node.Context.Store;
            var (output, made) = node.Context.Write(state =>
            {
                var before = state.PredictedCount;
                MergeVal[] values = [MergeVal.FromCounter(store.IdCounter), MergeVal.FromConstant(new Value(state.Timestamp))];
                var row = state.PredictRow(table.Id, key, values);
                return (row[table.KeyCount], state.PredictedCount > before);
            });

            trace.AppendLine($"{Name(node)}: raw {table.Name}({string.Join(",", key)}) -> {output}{(made ? " new" : "")}");
            if (made)
            {
                node.Own.Add(output);
                node.Reference.Insert(table, key.Select(c => (ulong)c).Append(output).ToArray());
            }
        }

        /// <summary>
        /// Rebuilds a writable context and checks its invariants, then compares its finds and visible rows with the
        /// reference, every visible id cell canonical, and its lookup paths.
        /// </summary>
        static void Check(Node node, ContextTestSchema schema, StringBuilder trace)
        {
            var context = node.Context;
            trace.AppendLine($"{Name(node)}: check");
            if (context.IsFrozen == false)
            {
                context.Rebuild();
                context.CheckInvariants();
            }

            var view = node.Reference.View();
            var ids = node.Ids();
            foreach (var id in ids)
                Assert.True(view.Find(id) == context.Find(id), $"{Name(node)}: find({id}) is {context.Find(id)}, the reference says {view.Find(id)}");

            foreach (var table in schema.Tables)
            {
                var actual = new List<string>();
                foreach (var (_, _, cells) in LayeredTestUtil.ScanVisible(context.GetView(table.Id)))
                {
                    for (var c = 0; c < table.Arity; c++)
                        if (table.IsId[c])
                            Assert.True(context.Find(cells[c]) == cells[c], $"{Name(node)}: {table.Name} holds the non-canonical id {cells[c]}: ({string.Join(",", cells)})");

                    actual.Add(string.Join(",", cells.Take(table.Arity)));
                }

                var expected = view.Rows(table).Select(r => string.Join(",", r)).ToList();
                actual.Sort(StringComparer.Ordinal);
                expected.Sort(StringComparer.Ordinal);
                Assert.True(expected.SequenceEqual(actual), $"{Name(node)}: {table.Name} is [{string.Join(" | ", actual)}], the reference [{string.Join(" | ", expected)}]");
            }

            LookupPaths.Check(context);
        }

    }

}
