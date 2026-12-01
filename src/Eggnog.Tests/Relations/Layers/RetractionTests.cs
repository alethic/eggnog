using System;
using System.Linq;

using Xunit;

using static Eggnog.Relations.Tests.LayeredTestUtil;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Tests for <see cref="RetractionGuard"/> and its enforcement points. Only a frozen context has children, so a
    /// context that can be written has no live descendants and a child's parent is frozen: the root and a child retract
    /// rows of shared and context-private tables alike. A subsumption is a value change, not a retraction, and is not
    /// checked (<see cref="ChildSubsumeAndDeleteTests"/>). Every cell of the guard's table a writable context reaches,
    /// the guard execution states carry, a child's guard consulted at each enforcement point, and a child's deletes and
    /// clears.
    /// </summary>
    public class RetractionTests
    {

        /// <summary>
        /// Whether a check passes.
        /// </summary>
        static bool Allowed(Action check)
        {
            try
            {
                check();
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        /// <summary>
        /// Asserts the two checks of <paramref name="guard"/> for a shared and a private table.
        /// </summary>
        static void AssertCell(RetractionGuard guard, TableId shared, TableId @private, bool remove, bool clear)
        {
            Assert.Equal(remove, Allowed(() => guard.CheckRemove(shared)));
            Assert.Equal(clear, Allowed(() => guard.CheckClear(shared)));
            guard.CheckRemove(@private);
            guard.CheckClear(@private);
        }

        [Fact]
        public void EveryCellOfTheTableHolds()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var p = store.AddTable(MaxFunction(1), name: "p", contextPrivate: true);
            var root = store.Root;
            var rootGuard = store.Schema.RootGuard;
            Assert.Same(rootGuard, root.Database.RetractionGuard);

            // Root, no live descendants: everything.
            AssertCell(rootGuard, f, p, true, true);

            // Child, no live descendants, parent frozen: everything.
            root.Freeze();
            var child = root.CreateChild();
            var guard = child.Tables!.Guard;
            Assert.Same(guard, child.Database.RetractionGuard);
            AssertCell(guard, f, p, true, true);
        }

        /// <summary>
        /// A bare database's states carry no guard; a store's always carry their database's, which decides when a
        /// removal is staged. The root guard returns after one gate read while the root has no live descendants.
        /// </summary>
        [Fact]
        public void AStoreStateAlwaysCarriesItsDatabasesGuard()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            Assert.Null(new Database().CreateExecutionState().Guard);
            Assert.Same(store.Schema.RootGuard, root.Database.GuardForNewState());

            // Without a descendant the root's guard allows everything.
            var early = root.Database.CreateExecutionState();
            Assert.Same(store.Schema.RootGuard, early.Guard);
            early.StageRemove(f, [1u]);

            // The root's states and their clones carry the root's guard, a child's states the child's.
            root.Freeze();
            var child = root.CreateChild();
            var state = root.Database.CreateExecutionState();
            Assert.Same(store.Schema.RootGuard, state.Guard);
            Assert.Same(state.Guard, state.Clone().Guard);
            Assert.Same(child.Tables!.Guard, child.Database.CreateExecutionState().Guard);
        }

        /// <summary>
        /// Under a frozen parent a child deletes and clears, and each of its enforcement points consults its guard: a
        /// removal staged through an execution state, a rule's remove, a buffer of <see cref="Database.NewBuffer"/>
        /// and its fresh handle, and a clear.
        /// </summary>
        [Fact]
        public void EveryEnforcementPointConsultsTheGuard()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var p = store.AddTable(MaxFunction(1), name: "p", contextPrivate: true);
            var points = Enumerable.Range(0, 5).Select(i => store.AddTable(MaxFunction(1), name: $"point{i}")).ToArray();
            var root = store.Root;
            var a = root.NewId();
            Insert(root, f, a, 1, 0);
            Insert(root, p, a, 1, 0);

            // Under a frozen parent the child may delete and clear.
            root.Freeze();
            var allowed = root.CreateChild();
            Remove(allowed, f, a);
            Assert.Null(Row(allowed, f, a));
            allowed.ClearTable(p);
            allowed.ClearTable(f);
            Assert.Equal(0, allowed.GetView(f).VisibleCount);
            Assert.Equal(1u, Row(root, f, a)![1]);

            // Each enforcement point of a sibling stages into a shared table of its own. The guard records each
            // retraction it allows on the table's layer (HasRetractions), and nothing else records one before a merge
            // applies a removal: read with nothing flushed or merged, the record shows that the guard was consulted.
            var staging = root.CreateChild();
            var state = staging.Database.CreateExecutionState();
            state.StageRemove(points[0], [a]);
            Assert.True(staging.Tables!.TryGetLayer(points[0])!.HasRetractions);

            var bindings = new Bindings();
            bindings.Insert(new Variable(0), [a]);
            state.RunInstrs([new RemoveInstr(points[1], [QueryEntry.Var(new Variable(0))])], bindings);
            Assert.True(staging.Tables.TryGetLayer(points[1])!.HasRetractions);

            staging.Database.NewBuffer(points[2]).StageRemove([a]);
            Assert.True(staging.Tables.TryGetLayer(points[2])!.HasRetractions);

            // Creating the buffer records nothing; its fresh handle's removal does.
            var buffer = staging.Database.NewBuffer(points[3]);
            Assert.False(staging.Tables.TryGetLayer(points[3])!.HasRetractions);
            buffer.FreshHandle().StageRemove([a]);
            Assert.True(staging.Tables.TryGetLayer(points[3])!.HasRetractions);

            staging.ClearTable(points[4]);
            Assert.True(staging.Tables.TryGetLayer(points[4])!.HasRetractions);
        }

    }

}
