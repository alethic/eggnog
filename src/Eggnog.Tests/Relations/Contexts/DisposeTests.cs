using System;
using System.Runtime.CompilerServices;

using Xunit;

using static Eggnog.Relations.Tests.LayeredTestUtil;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Tests for <see cref="Context.Dispose"/> in full: the rules (the root and a context with live children refuse, a
    /// second call does nothing, every later call throws <see cref="ObjectDisposedException"/>), what it releases, its
    /// container layers' own environments included, the gates it exits, disposing faulted and frozen contexts, and the
    /// refusal of a dispose from inside a write batch.
    /// </summary>
    public class DisposeTests
    {

        /// <summary>
        /// A second dispose does nothing; every later call to another member throws
        /// <see cref="ObjectDisposedException"/>.
        /// </summary>
        [Fact]
        public void EveryLaterCallThrowsObjectDisposed()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            var a = root.NewId();
            root.Freeze();
            var child = root.CreateChild();
            Insert(child, f, a, 1, 0);
            child.Dispose();
            Assert.True(child.IsDisposed);
            child.Dispose();

            Assert.Throws<ObjectDisposedException>(() => child.Find(a));
            Assert.Throws<ObjectDisposedException>(() => child.Union(a, a));
            Assert.Throws<ObjectDisposedException>(() => child.Rebuild());
            Assert.Throws<ObjectDisposedException>(() => child.Freeze());
            Assert.Throws<ObjectDisposedException>(() => child.CreateChild());
            Assert.Throws<ObjectDisposedException>(() => child.GetView(f));
            Assert.Throws<ObjectDisposedException>(() => Row(child, f, a));
            Assert.Throws<ObjectDisposedException>(() => Insert(child, f, a, 2, 0));
            Assert.Throws<ObjectDisposedException>(() => child.ClearTable(f));
            Assert.Throws<ObjectDisposedException>(() => child.NewId());
            Assert.Throws<ObjectDisposedException>(() => child.CheckInvariants());
        }

        /// <summary>
        /// The root is never disposed, and a context with live children is not until they are.
        /// </summary>
        [Fact]
        public void TheRootAndAParentWithLiveChildrenRefuse()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var root = store.Root;
            root.Freeze();
            var child = root.CreateChild();
            child.Freeze();
            var grandchild = child.CreateChild();
            Assert.Throws<InvalidOperationException>(() => root.Dispose());
            Assert.Throws<InvalidOperationException>(() => child.Dispose());
            Assert.False(child.IsDisposed);
            grandchild.Dispose();
            child.Dispose();
            Assert.Equal(0, root.ChildCount);
        }

        /// <summary>
        /// Disposing releases the context's structures and host, and exits every ancestor's gate.
        /// </summary>
        [Fact]
        public void DisposeReleasesAndExitsTheGates()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            var a = root.NewId();
            Insert(root, f, a, 1, 0);
            root.Freeze();
            var child = root.CreateChild();
            child.Freeze();
            var grandchild = child.CreateChild();
            grandchild.Host = new object();
            Insert(grandchild, f, a, 2, 0);
            Assert.Equal(2, root.Gate.LiveDescendants);
            Assert.Equal(1, child.Gate.LiveDescendants);

            grandchild.Dispose();
            Assert.Null(grandchild.Host);
            Assert.Null(grandchild.Tables!.TryGetLayer(f));
            Assert.Equal(1, root.Gate.LiveDescendants);
            Assert.Equal(0, child.Gate.LiveDescendants);
            child.Dispose();
            Assert.Equal(0, root.Gate.LiveDescendants);
        }

        /// <summary>
        /// Disposing a child drops its container layers, and with them their own environments, which can then be
        /// collected while the child is still referenced.
        /// </summary>
        [Fact]
        public void ADisposedChildLetsGoOfItsContainerLayersEnvironments()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var root = store.Root;
            var values = root.Database.Containers;
            values.RegisterType<VecContainer>(store.IdCounter, new UnionContainerMerge(store.UnionFindTable, store.ClockCounter));
            var env = values.GetEnvironment<VecContainer>();
            var a = root.NewId();
            var x = root.Database.WithExecutionState(state => state.Containers.GetOrInsert(new VecContainer(a), state));
            root.Freeze();
            var child = root.CreateChild();
            var own = PlaceAndTrackOwn(child, env, new VecContainer(a, a), x);
            child.Dispose();

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.False(own.IsAlive);
            GC.KeepAlive(child);
        }

        /// <summary>
        /// Places <paramref name="container"/> under <paramref name="id"/> in <paramref name="child"/>'s layer and
        /// returns a weak reference to the layer's own environment; apart, so that no local of the caller holds it.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference PlaceAndTrackOwn(Context child, ContainerEnv<VecContainer> env, VecContainer container, uint id)
        {
            child.ContainerLayers!.Place(env, container, id);
            return new WeakReference(child.ContainerLayers.LayerOf(env)!.OwnBase);
        }

        /// <summary>
        /// A faulted context is disposed like any other; so is a frozen one, while its siblings live.
        /// </summary>
        [Fact]
        public void FaultedAndFrozenContextsAreDisposed()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            var a = root.NewId();
            root.Freeze();

            // An exception escaping a write batch faults the child.
            var faulted = root.CreateChild();
            Assert.Throws<InvalidOperationException>(() => faulted.Write<int>(_ => throw new InvalidOperationException("inside")));
            Assert.True(faulted.IsFaulted);
            Assert.Throws<InvalidOperationException>(() => faulted.Rebuild());
            faulted.Dispose();

            var frozen = root.CreateChild();
            var sibling = root.CreateChild();
            Insert(frozen, f, a, 3, 0);
            frozen.Freeze();
            frozen.Dispose();
            Insert(sibling, f, a, 4, 0);
            Assert.Equal(4u, Row(sibling, f, a)![1]);
            sibling.Dispose();
        }

        /// <summary>
        /// A re-entrant dispose from a write batch of the context is refused; once the batch is done, the dispose
        /// succeeds.
        /// </summary>
        [Fact]
        public void ADisposeDuringABatchIsRefused()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            var a = root.NewId();
            Insert(root, f, a, 1, 0);
            root.Freeze();

            var child = root.CreateChild();
            Assert.Throws<InvalidOperationException>(() => child.Write(state =>
            {
                child.Dispose();
                return 0;
            }));
            Assert.False(child.IsDisposed);
            child.Dispose();
            Assert.True(child.IsDisposed);
        }

    }

}
