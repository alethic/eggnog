using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Soundness tests for the layered union-find: random programs run concurrently under a frozen chain against the
    /// naive model, and the checker of a frozen context while its children come and go.
    /// </summary>
    public class LayeredUnionFindSoundnessTests
    {

        /// <summary>
        /// Children of a frozen chain run random union programs concurrently, each with a grandchild under it once it
        /// has frozen, and every find is checked against the naive model of the chain.
        /// </summary>
        [Fact]
        public void ConcurrentProgramsUnderAFrozenChainAgreeWithTheModel()
        {
            var store = new Store();
            var root = store.Root;
            var model = new ReferenceUnionFindContext();
            var setup = new Random(5);
            for (var i = 0; i < 300; i++)
                model.Mint(root.NewId());

            var rootIds = model.VisibleIds();
            for (var i = 0; i < 190; i++)
            {
                var a = rootIds[setup.Next(rootIds.Length)];
                var b = rootIds[setup.Next(rootIds.Length)];
                Assert.Equal(model.Union(a, b), root.Union(a, b));
            }

            root.Rebuild();
            root.Freeze();
            var middle = root.CreateChild();
            var middleModel = model.CreateChild();
            for (var i = 0; i < 20; i++)
                middleModel.Mint(middle.NewId());

            var middleIds = middleModel.VisibleIds();
            for (var i = 0; i < 120; i++)
            {
                var a = middleIds[setup.Next(middleIds.Length)];
                var b = middleIds[setup.Next(middleIds.Length)];
                Assert.Equal(middleModel.Union(a, b), middle.Union(a, b));
            }

            middle.Freeze();
            middle.CheckInvariants();

            var failures = new List<string>();
            Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 8 }, seed =>
            {
                try
                {
                    RunChild(middle, middleModel, seed);
                }
                catch (Exception e)
                {
                    lock (failures)
                        failures.Add($"seed {seed}: {e}");
                }
            });

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(3)));
            Assert.Equal(0, middle.Gate.LiveDescendants);
            Assert.Equal(1, root.Gate.LiveDescendants);
        }

        /// <summary>
        /// A frozen context is readable from any thread without its domain, and the checker requires only that it be
        /// clean, which a frozen context always is. Checking it while its children are created and disposed
        /// on other threads (as concurrent-children harnesses do) must not report violations that do not exist.
        /// </summary>
        [Fact]
        public void CheckingAFrozenContextWhileItsChildrenComeAndGoReportsNothing()
        {
            var store = new Store();
            var root = store.Root;
            var ids = Enumerable.Range(0, 4).Select(_ => root.NewId()).ToArray();
            root.Union(ids[1], ids[0]);
            root.Rebuild();
            root.Freeze();

            using var stop = new System.Threading.CancellationTokenSource();
            var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                while (stop.IsCancellationRequested == false)
                {
                    var child = root.CreateChild();
                    child.Dispose();
                }
            })).ToArray();

            Exception? error = null;
            try
            {
                for (var i = 0; i < 20_000 && error is null; i++)
                    error = Record.Exception(() => root.CheckInvariants());
            }
            finally
            {
                stop.Cancel();
                Task.WaitAll(workers);
            }

            Assert.True(error is null, error?.Message);
        }

        /// <summary>
        /// Runs a random union program in a new child of <paramref name="parent"/>, freezing the child at a random
        /// step, and, from a random step after the freeze on, in a grandchild of the frozen child; every check compares
        /// each find with the model.
        /// </summary>
        static void RunChild(Context parent, ReferenceUnionFindContext parentModel, int seed)
        {
            var random = new Random(seed);
            var child = parent.CreateChild();
            var model = parentModel.CreateChild();
            Context? grandchild = null;
            ReferenceUnionFindContext? grandModel = null;

            void Check(Context context, ReferenceUnionFindContext m)
            {
                context.Rebuild();
                foreach (var (id, canonical) in m.Canonicals())
                    Assert.True(canonical == context.Find(id), $"find({id}) = {context.Find(id)}, the model says {canonical}");

                context.CheckInvariants();
            }

            for (var step = 0; step < 300; step++)
            {
                var useGrandchild = grandchild is not null && random.Next(2) == 0;
                var context = useGrandchild ? grandchild! : child;
                var m = useGrandchild ? grandModel! : model;
                var roll = random.Next(100);
                if (context.IsFrozen)
                {
                    // The grandchild is created only under the frozen child.
                    if (roll >= 75 && roll < 80 && grandchild is null)
                    {
                        grandchild = child.CreateChild();
                        grandModel = model.CreateChild();
                    }
                    else if (roll < 20)
                    {
                        Check(context, m);
                    }

                    continue;
                }

                var ids = m.VisibleIds();
                if (roll < 15 || ids.Length < 2)
                {
                    m.Mint(context.NewId());
                    continue;
                }

                if (roll < 75)
                {
                    var a = ids[random.Next(ids.Length)];
                    var b = ids[random.Next(ids.Length)];
                    Assert.Equal(m.Union(a, b), context.Union(a, b));
                }
                else if (roll >= 80 && roll < 82 && context == child && child.IsFrozen == false)
                {
                    child.Freeze();
                    model.IsFrozen = true;
                }
                else
                {
                    Check(context, m);
                }
            }

            if (grandchild is not null)
            {
                Check(grandchild, grandModel!);
                grandchild.Dispose();
            }

            Check(child, model);
            child.Dispose();
        }

    }

}
