using System.Linq;

using Xunit;

using static Eggnog.Relations.Tests.LayeredTestUtil;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Tests for <see cref="RetractionGuard"/> and its enforcement points. Only a frozen context has children, so a
    /// context that can be written has no child and a child's parent is frozen: the root and a child retract rows of
    /// shared and context-private tables alike, and the guard, a child's alone, records a child's retractions and
    /// refuses none on its descendants' account. A subsumption is a value change, not a retraction, and is not recorded
    /// (<see cref="ChildSubsumeAndDeleteTests"/>). The guard execution states carry, a child's guard recording at each
    /// enforcement point, and a child's deletes and clears.
    /// </summary>
    public class RetractionTests
    {

        /// <summary>
        /// A state always carries its database's guard, which records a removal when it is staged: a bare database and
        /// the root have none, a child has its own, and a state's clone carries the same guard.
        /// </summary>
        [Fact]
        public void AStoreStateAlwaysCarriesItsDatabasesGuard()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            Assert.Null(new Database().CreateExecutionState().Guard);
            Assert.Null(root.Database.RetractionGuard);

            // The root's states carry no guard, and stage a removal with nothing to record.
            var early = root.Database.CreateExecutionState();
            Assert.Null(early.Guard);
            early.StageRemove(f, [1u]);

            // A child's states carry the child's guard, and their clones the same; the root's still carry none.
            root.Freeze();
            var child = root.CreateChild();
            var guard = child.Tables!.Guard;
            Assert.Same(guard, child.Database.RetractionGuard);
            var state = child.Database.CreateExecutionState();
            Assert.Same(guard, state.Guard);
            Assert.Same(guard, state.Clone().Guard);
            Assert.Null(root.Database.CreateExecutionState().Guard);
        }

        /// <summary>
        /// Under a frozen parent a child deletes and clears, and each of its enforcement points records the retraction
        /// through its guard: a removal staged through an execution state, a rule's remove, a buffer of
        /// <see cref="Database.NewBuffer"/> and its fresh handle, and a clear.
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
            // retraction on the table's layer (HasRetractions), and nothing else records one before a merge applies a
            // removal: read with nothing flushed or merged, the record shows that the guard was consulted.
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
