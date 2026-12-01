using System;

using Xunit;

using static Eggnog.Relations.Tests.LayeredTestUtil;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Tests for containers under colored contexts, storage part: a child's rebuild of the containers its own unions
    /// displace an element of, in its container layers; what a root holds when its unions rename a container onto
    /// another's id or make two containers equal; a frozen context interning no new eq-sort container; a child
    /// interning an eq-sort container in its own layers and one over base values globally; and a child's database
    /// refusing egglog's container rebuild.
    /// </summary>
    public class ContainerContextTests
    {

        /// <summary>
        /// A store with a container type of e-class ids (or of base values) registered at the root, and a table naming
        /// container ids.
        /// </summary>
        static (Store Store, TableId F) Setup(bool holdsIds = true)
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            store.Root.Database.Containers.RegisterType<VecContainer>(store.IdCounter, new UnionContainerMerge(store.UnionFindTable, store.ClockCounter), holdsIds);
            return (store, f);
        }

        /// <summary>
        /// Interns <paramref name="container"/> through <paramref name="context"/>'s database.
        /// </summary>
        static uint Intern(Context context, VecContainer container) =>
            context.Database.WithExecutionState(state => state.Containers.GetOrInsert(container, state));

        /// <summary>
        /// A child that displaces an id an eq-sort container of its frozen root holds rebuilds the container: it claims
        /// the container's id, so that it sees its own copy under it and no longer the root's, and rebuilds the copy in
        /// place, as egglog's push copy would; the root keeps the original. One that displaces the other id of the
        /// union claims nothing.
        /// </summary>
        [Fact]
        public void AChildRebuildsAContainerHoldingAnIdItDisplaces()
        {
            var (store, _) = Setup();
            var root = store.Root;
            var env = root.Database.Containers.GetEnvironment<VecContainer>();
            var x = root.NewId();
            var w = root.NewId();
            var y = root.NewId();
            var v = Intern(root, new VecContainer(w));
            root.Freeze();

            // w loses to x: the child's copy of v is [x], the root's stays [w].
            var child = root.CreateChild();
            child.Union(x, w);
            Assert.True(child.Rebuild());
            Assert.False(child.IsFaulted);
            var view = ContainerView.Of(child.Database);
            Assert.True(view.TryGetContainer(env, v, out var rebuilt));
            Assert.Equal(new VecContainer(x), rebuilt);
            Assert.True(view.TryGetId(env, new VecContainer(x), out var id));
            Assert.Equal(v, id);
            Assert.False(view.TryGetId(env, new VecContainer(w), out _));
            Assert.True(env.TryGetContainer(v, out var original));
            Assert.Equal(new VecContainer(w), original);
            Assert.True(child.ContainerLayers!.LayerAt(env.TypeId)!.Shadowed.Contains(v));
            child.CheckInvariants();
            child.Dispose();

            // y loses to w: no container holds y, so nothing is claimed.
            var other = root.CreateChild();
            other.Union(w, y);
            other.Rebuild();
            Assert.Equal(w, other.Find(y));
            Assert.True(other.ContainerLayers!.IsEmpty);
            other.CheckInvariants();
        }

        /// <summary>
        /// A root renames a container onto another's id: it holds <c>y = [w]</c> and <c>z = [a]</c>, and its unions of
        /// k and w and of y and z leave both contents, <c>[k]</c> and <c>[a]</c>, under one id, y.
        /// </summary>
        [Fact]
        public void ARootUnionThatRenamesAContainerOntoAnotherIdKeepsBothContents()
        {
            var (store, _) = Setup();
            var root = store.Root;
            var env = root.Database.Containers.GetEnvironment<VecContainer>();
            var k = root.NewId();
            var w = root.NewId();
            var a = root.NewId();
            var y = Intern(root, new VecContainer(w));
            var z = Intern(root, new VecContainer(a));
            root.Union(k, w);
            root.Union(y, z);
            root.Rebuild();
            Assert.True(env.TryGetId(new VecContainer(k), out var ofK));
            Assert.Equal(y, ofK);
            Assert.True(env.TryGetId(new VecContainer(a), out var ofA));
            Assert.Equal(y, ofA);
            Assert.Equal(y, root.Find(z));
        }

        /// <summary>
        /// A frozen context interns no new eq-sort container: it is read-only, and its children read its containers as
        /// they were when it froze. Looking one up, and interning one that exists or one over base values, stay
        /// allowed.
        /// </summary>
        [Fact]
        public void AFrozenContextInternsNoNewEqContainer()
        {
            var (store, _) = Setup();
            var root = store.Root;
            var w = root.NewId();
            var v = Intern(root, new VecContainer(w));
            root.Freeze();
            Assert.Equal(v, Intern(root, new VecContainer(w)));
            var refused = Assert.Throws<InvalidOperationException>(() => Intern(root, new VecContainer(w, w)));
            Assert.Contains("cannot be interned in a frozen context", refused.Message, StringComparison.Ordinal);
            Assert.False(root.Database.Containers.GetEnvironment<VecContainer>().TryGetId(new VecContainer(w, w), out _));
            root.CheckInvariants();

            var (baseStore, _) = Setup(holdsIds: false);
            baseStore.Root.Freeze();
            Intern(baseStore.Root, new VecContainer(false, 1, 2));
        }

        /// <summary>
        /// A child interns an eq-sort container its view does not hold in its own container layer, under an id local to
        /// it that no ancestor or sibling sees, and one its view holds it finds there, as egglog's push interns in its
        /// copy; a frozen child interns none. Containers over base values it interns in the root's environment, on the
        /// shared counter, so their ids are global.
        /// </summary>
        [Fact]
        public void AChildInternsEqContainersInItsLayersAndBaseValueContainersGlobally()
        {
            var (store, _) = Setup();
            var root = store.Root;
            var env = root.Database.Containers.GetEnvironment<VecContainer>();
            var w = root.NewId();
            var v = Intern(root, new VecContainer(w));
            root.Freeze();
            var child = root.CreateChild();
            Assert.Equal(v, Intern(child, new VecContainer(w)));
            Assert.True(child.ContainerLayers!.IsEmpty);

            var ww = Intern(child, new VecContainer(w, w));
            Assert.True(child.IsLocalId(ww));
            Assert.Equal(ww, Intern(child, new VecContainer(w, w)));
            Assert.Equal(1, child.ContainerLayers.LayerAt(env.TypeId)!.OwnBase.Count);
            Assert.True(ContainerView.Of(child.Database).TryGetContainer(env, ww, out var made));
            Assert.Equal(new VecContainer(w, w), made);
            Assert.False(env.TryGetId(new VecContainer(w, w), out _));
            Assert.Equal(1, env.Count);

            var sibling = root.CreateChild();
            Assert.False(ContainerView.Of(sibling.Database).TryGetId(env, new VecContainer(w, w), out _));
            child.CheckInvariants();

            // A frozen child finds what it holds, and makes nothing.
            sibling.Dispose();
            child.Freeze();
            Assert.Equal(ww, Intern(child, new VecContainer(w, w)));
            var refused = Assert.Throws<InvalidOperationException>(() => Intern(child, new VecContainer(w, w, w)));
            Assert.Contains("cannot be interned in a frozen context", refused.Message, StringComparison.Ordinal);
            Assert.Equal(1, child.ContainerLayers.LayerAt(env.TypeId)!.OwnBase.Count);

            var (baseStore, _) = Setup(holdsIds: false);
            baseStore.Root.Freeze();
            var baseChild = baseStore.Root.CreateChild();
            var id = Intern(baseChild, new VecContainer(false, 1, 2));
            Assert.False(baseChild.IsLocalId(id));
            Assert.Equal(id, Intern(baseStore.Root, new VecContainer(false, 1, 2)));
            Assert.True(baseChild.ContainerLayers!.IsEmpty);
            Assert.False(baseStore.Root.Database.Containers.HasEqContainers);
            Assert.True(store.Root.Database.Containers.HasEqContainers);
        }

        /// <summary>
        /// A child's database refuses egglog's container rebuild and egglog's pass: a child rebuilds containers only
        /// through its context's rebuild, in its container layers.
        /// </summary>
        [Fact]
        public void AChildsDatabaseRefusesTheContainerRebuild()
        {
            var (store, f) = Setup();
            store.Root.Freeze();
            var child = store.Root.CreateChild();
            Assert.Throws<InvalidOperationException>(() => child.Database.RebuildContainers(store.UnionFindTable));
            Assert.Throws<InvalidOperationException>(() => child.Database.RebuildPass(store.UnionFindTable, [f]));
        }

        static (Store Store, TableId F) ContainerSetup()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            store.Root.Database.Containers.RegisterType<VecContainer>(store.IdCounter, new UnionContainerMerge(store.UnionFindTable, store.ClockCounter), holdsIds: true);
            return (store, f);
        }

        /// <summary>
        /// A root whose union makes two eq-sort containers equal: it holds <c>[x]</c> and <c>[y]</c>, each named by a
        /// row, and its union of x and y unions the two container ids and meets their rows.
        /// </summary>
        [Fact]
        public void ARootUnionThatMakesTwoContainersEqualMergesTheirIdsAndRows()
        {
            var (store, f) = ContainerSetup();
            var root = store.Root;
            var x = root.NewId();
            var y = root.NewId();
            var kx = Intern(root, new VecContainer(x));
            var ky = Intern(root, new VecContainer(y));
            Insert(root, f, kx, 1, 0);
            Insert(root, f, ky, 2, 0);
            root.Union(x, y);
            root.Rebuild();
            Assert.True(root.AreEqual(kx, ky));
            Assert.Equal(kx, root.Find(ky));
            Assert.Equal(2u, Row(root, f, kx)![1]);
        }

    }

}
