using System;

using Xunit;

using static Eggnog.Relations.Tests.LayeredTestUtil;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// The tables part of the context checker and its container-layers part catch violations: each test corrupts one
    /// invariant deliberately, through internal members no correct operation uses that way, and asserts that
    /// <see cref="Context.CheckInvariants"/> reports it under the checker's label for that invariant.
    /// </summary>
    public class CheckInvariantsCatchesViolations
    {

        /// <summary>
        /// Builds a store with <c>f(id) → value</c> and a frozen root holding <c>f(a) = 1</c>.
        /// </summary>
        static (Store Store, TableId F, uint A, uint B) Setup()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            var a = root.NewId();
            var b = root.NewId();
            Insert(root, f, a, 1, 0);
            root.Freeze();
            return (store, f, a, b);
        }

        /// <summary>
        /// Asserts that the checker throws naming <paramref name="invariant"/>, and returns its message.
        /// </summary>
        static string AssertViolates(Context context, string invariant)
        {
            var e = Assert.Throws<InvalidOperationException>(context.CheckInvariants);
            Assert.Contains(invariant + ":", e.Message);
            return e.Message;
        }

        /// <summary>
        /// Builds a store with the vector type registered at the root, as holding e-class ids, and returns its root
        /// environment.
        /// </summary>
        static (Store Store, ContainerEnv<VecContainer> Env) SetupContainers()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var containers = store.Root.Database.Containers;
            containers.RegisterType<VecContainer>(store.IdCounter, new UnionContainerMerge(store.UnionFindTable, store.ClockCounter));
            return (store, containers.GetEnvironment<VecContainer>());
        }

        /// <summary>
        /// Interns <paramref name="container"/> at the root.
        /// </summary>
        static uint Intern(Context root, VecContainer container) =>
            root.Database.WithExecutionState(state => state.Containers.GetOrInsert(container, state));

        /// <summary>
        /// An own row names an id the context displaced, and the context was marked rebuilt without rewriting it: a
        /// clean context's visible rows name canonical ids only.
        /// </summary>
        [Fact]
        public void AStaleOwnRowBreaksCanonicalIds()
        {
            var (store, f, a, b) = Setup();
            var child = store.Root.CreateChild();
            Insert(child, f, b, 5, 0);
            child.Union(a, b);
            child.JournalMark = child.Journal!.Count;
            child.ContainerLayers!.ContainerMark = child.JournalMark;
            Assert.True(child.IsClean);
            AssertViolates(child, "canonical ids");
        }

        /// <summary>
        /// An ancestor row hidden with no visible row carrying its information.
        /// </summary>
        [Fact]
        public void AHideWithoutACarrierBreaksHiddenContent()
        {
            var (store, f, a, _) = Setup();
            var child = store.Root.CreateChild();
            var row = store.Schema[f]!.Root.FindRow([a]);
            child.Tables!.GetOrCreateLayer(f).Hide(0, row, HideReason.KeyHeld);
            child.Tables.SealHidden();
            AssertViolates(child, "hidden content");
        }

        /// <summary>
        /// A hidden set left unsealed outside a merge: the read paths probe sealed sets only, so they would miss the
        /// hide.
        /// </summary>
        [Fact]
        public void AnUnsealedHideBreaksSealing()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            var a = root.NewId();
            var b = root.NewId();
            Insert(root, f, a, 1, 0);
            Insert(root, f, b, 1, 0);
            root.Freeze();
            var child = root.CreateChild();
            Insert(child, f, a, 5, 0);
            Assert.True(child.Tables!.TryGetLayer(f)!.HiddenOver(0)!.IsSealed);

            // A hide outside a merge, with no seal after it: the sealed set reopens its tail.
            child.Tables.TryGetLayer(f)!.Hide(0, store.Schema[f]!.Root.FindRow([b]), HideReason.KeyHeld);
            Assert.Equal(1, child.Tables.UnsealedCount);
            AssertViolates(child, "sealing");
        }

        /// <summary>
        /// The key of an own row was rewritten in place to the key of a visible ancestor row, past the hide a write of
        /// that key makes, so two visible rows hold one key.
        /// </summary>
        [Fact]
        public void TwoVisibleRowsWithOneKeyBreakUniqueKeys()
        {
            var (store, f, a, b) = Setup();
            var child = store.Root.CreateChild();
            Insert(child, f, b, 5, 0);
            var own = child.Tables!.TryGetLayer(f)!.Own;
            Assert.Equal(1, own.Rows.Count);
            own.Rows.Data[0] = a;
            Assert.True(child.IsClean);
            AssertViolates(child, "unique keys");
        }

        /// <summary>
        /// An ancestor row names an id local to the context (the tables part of the check that local ids stay local):
        /// the root wrote a row naming an id no mint had returned, and the child's first block reserved it.
        /// </summary>
        [Fact]
        public void AnAncestorRowNamingALocalIdBreaksLocalIds()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            var local = (uint)store.IdsReserved;
            Insert(root, f, local, 2, 0);
            root.Freeze();
            var child = root.CreateChild();
            Assert.Equal(local, child.NewId());
            Assert.True(child.IsClean);
            AssertViolates(child, "local ids");
        }

        /// <summary>
        /// An own layer holding staged writes outside a merge (staged without notifying the database).
        /// </summary>
        [Fact]
        public void StagedWritesInALayerBreakAdoption()
        {
            var (store, f, a, _) = Setup();
            var child = store.Root.CreateChild();
            Insert(child, f, a, 5, 0);
            var buffer = child.Tables!.TryGetLayer(f)!.Own.NewBuffer();
            buffer.StageInsert([a, 9, store.ReadClock()]);
            buffer.Flush();
            Assert.True(child.IsClean);
            AssertViolates(child, "adoption");
        }

        /// <summary>
        /// An eq-sort container of the root holds the child's loser, and the child was marked rebuilt without its
        /// container pass, which would have claimed the container: the child's view holds a container naming an id
        /// that is not canonical in it.
        /// </summary>
        [Fact]
        public void AnEqContainerHoldingAnOwnLoserIsReported()
        {
            var (store, _) = SetupContainers();
            var root = store.Root;
            var x = root.NewId();
            var y = root.NewId();
            Intern(root, new VecContainer(y));
            root.Freeze();
            var child = root.CreateChild();
            child.Union(x, y);
            child.JournalMark = child.Journal!.Count;
            child.ContainerLayers!.ContainerMark = child.JournalMark;
            Assert.True(child.IsClean);
            Assert.Contains($"holds {y}, which is not canonical in the context", AssertViolates(child, "container view"));
        }

        /// <summary>
        /// The child's layer holds a container whose contents are not canonical in the child: its container pass
        /// claimed and rebuilt the root's <c>v = [w]</c> when it displaced <c>w</c>, and a test then placed <c>[w]</c>
        /// under another root id, which no pass rebuilt.
        /// </summary>
        [Fact]
        public void AStaleContainerInALayerBreaksTheContainerView()
        {
            var (store, env) = SetupContainers();
            var root = store.Root;
            var x = root.NewId();
            var w = root.NewId();
            var y = root.NewId();
            Intern(root, new VecContainer(w));
            var u = Intern(root, new VecContainer(y));
            root.Freeze();
            var child = root.CreateChild();
            child.Union(x, w);
            child.Rebuild();
            child.CheckInvariants();

            child.ContainerLayers!.Place(env, new VecContainer(w), u);
            Assert.True(child.IsClean);
            Assert.Contains($"under {u}, whose contents are", AssertViolates(child, "container view"));
        }

        /// <summary>
        /// The child's view holds one content under two ids: a test placed the root's <c>[a]</c>, which the root holds
        /// under <c>v1</c>, in the child's layer under the root's <c>v2</c>.
        /// </summary>
        [Fact]
        public void AContentSeenUnderTwoIdsBreaksTheContainerView()
        {
            var (store, env) = SetupContainers();
            var root = store.Root;
            var a = root.NewId();
            var b = root.NewId();
            var v1 = Intern(root, new VecContainer(a));
            var v2 = Intern(root, new VecContainer(b));
            root.Freeze();
            var child = root.CreateChild();
            child.ContainerLayers!.Place(env, new VecContainer(a), v2);
            Assert.True(child.IsClean);
            Assert.Contains($"sees it at a level below under {v1} too", AssertViolates(child, "container view"));
        }

        /// <summary>
        /// The child sees a root container under an id it displaced: it unioned the ids of two root containers and was
        /// marked rebuilt without its container pass, which would have claimed the loser's container.
        /// </summary>
        [Fact]
        public void ARootContainerUnderAnOwnLoserBreaksTheContainerView()
        {
            var (store, _) = SetupContainers();
            var root = store.Root;
            var a = root.NewId();
            var b = root.NewId();
            var v1 = Intern(root, new VecContainer(a));
            var v2 = Intern(root, new VecContainer(b));
            root.Freeze();
            var child = root.CreateChild();
            child.Union(v1, v2);
            child.JournalMark = child.Journal!.Count;
            child.ContainerLayers!.ContainerMark = child.JournalMark;
            Assert.True(child.IsClean);
            Assert.Contains($"under {v2}, which is not canonical in the context", AssertViolates(child, "container view"));
        }

        /// <summary>
        /// The child's container pass has not consumed its journal: the container mark lies behind the journal's rows,
        /// which a rebuild cut short leaves, so the child is not clean.
        /// </summary>
        [Fact]
        public void AContainerMarkBehindTheJournalLeavesTheChildUnclean()
        {
            var (store, _) = SetupContainers();
            var root = store.Root;
            var a = root.NewId();
            var b = root.NewId();
            root.Freeze();
            var child = root.CreateChild();
            child.Union(a, b);
            child.Rebuild();
            Assert.True(child.IsClean);
            child.ContainerLayers!.ContainerMark = 0;
            Assert.False(child.IsClean);
            Assert.False(child.IsViewCurrent);
            child.Rebuild();
            Assert.Equal(child.Journal!.Count, child.ContainerLayers.ContainerMark);
            Assert.True(child.IsClean);
        }

        /// <summary>
        /// A clean, correct context passes, and so does its frozen form.
        /// </summary>
        [Fact]
        public void ACorrectContextPasses()
        {
            var (store, f, a, b) = Setup();
            var child = store.Root.CreateChild();
            Insert(child, f, a, 5, 0);
            Insert(child, f, b, 2, 0);
            child.Union(a, b);
            child.Rebuild();
            child.CheckInvariants();
            child.Freeze();
            child.CheckInvariants();
        }

        /// <summary>
        /// An own row whose timestamp lies below the context's creation stamp.
        /// </summary>
        [Fact]
        public void AnOwnRowStampedBeforeTheContextBreaksStamps()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            var a = root.NewId();
            root.Freeze();
            var child = root.CreateChild();
            Insert(child, f, a, 5, 0);
            child.CheckInvariants();

            var own = child.Tables!.TryGetLayer(f)!.Own;
            var sort = store.Schema[f]!.SortColumn;
            Assert.True(child.CreatedAt > 0);
            own.Rows.Data[sort] = 0;
            AssertViolates(child, "stamps");
        }

        /// <summary>
        /// The ancestor half of the canonical-ids check: the context displaced an id and was marked rebuilt without the
        /// rebuild step that hides the ancestor rows naming its losers, so the ancestor row naming the loser stays
        /// visible.
        /// </summary>
        [Fact]
        public void AVisibleAncestorRowNamingAnOwnLoserBreaksCanonicalIds()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            var a = root.NewId();
            var b = root.NewId();
            Insert(root, f, b, 1, 0);
            root.Freeze();
            var child = root.CreateChild();
            child.Union(a, b);
            child.JournalMark = child.Journal!.Count;
            child.ContainerLayers!.ContainerMark = child.JournalMark;
            Assert.True(child.IsClean);
            AssertViolates(child, "canonical ids");
        }

        /// <summary>
        /// A grandchild hides its parent's row while a row with the same key stays visible below it (here the root's,
        /// which the parent never hid: the key of the parent's own row was rewritten in place to the root row's, past
        /// the hide a write of that key makes): a hidden row must not let a row of its key show through from below.
        /// </summary>
        [Fact]
        public void AHiddenRowWhoseKeyIsVisibleBelowIsReported()
        {
            var store = new Store(ParallelHeuristics.Serial);
            var f = store.AddTable(MaxFunction(1), name: "f");
            var root = store.Root;
            var b = root.NewId();
            var c = root.NewId();
            Insert(root, f, b, 3, 0);
            root.Freeze();
            var child = root.CreateChild();
            Insert(child, f, c, 5, 0);

            // The child's own row takes the root row's key without hiding it, so both rows stay visible.
            var own = child.Tables!.TryGetLayer(f)!.Own;
            Assert.Equal(1, own.Rows.Count);
            own.Rows.Data[0] = b;
            Assert.True(child.IsClean);
            child.Freeze();

            var grandchild = child.CreateChild();
            grandchild.Tables!.GetOrCreateLayer(f).Hide(1, 0, HideReason.KeyHeld);
            grandchild.Tables.SealHidden();
            AssertViolates(grandchild, "keys below a hide");
        }

    }

}
