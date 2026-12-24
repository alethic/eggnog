using System;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Graph
{

    /// <summary>
    /// Class values carry the scope that returned them, their origin, and are refused where that origin is not usable:
    /// <c>default(ClassId)</c>, another graph's class, a value of a batch that did not commit, a class of a sibling, a
    /// class of a disposed scope used outside its subtree, and a class a rule holds from a scope it cannot run in. A
    /// class made inside a push level passes at that level and deeper, and once the level is popped only when its cell
    /// was given out before the level's push, wherever it is used: in a call, in a rule or merge, or in a child.
    /// </summary>
    /// <remarks>
    /// Most levels here are built by hand, as a push sets the root's origin and its pop sets it back
    /// (<see cref="PushByHand"/>, <see cref="PopByHand"/>), with nothing of the graph saved or restored, so the classes
    /// made inside stay in the graph under ids that a pop would give out again. One test opens and closes its levels
    /// with Push and Pop, which put the graph back, so a class made inside a level is gone after the pop, and its id
    /// is given out again.
    /// </remarks>
    public sealed class ClassIdTests
    {

        /// <summary>
        /// The refusal of a class made inside a popped level, after its id.
        /// </summary>
        const string Popped = "was made inside a push level that has been popped, which gives its id out again";

        [Fact]
        public void DefaultNamesNoClassAndEveryEntryPointRefusesIt()
        {
            var t = new NodeTheory();
            var root = t.Graph.Root;
            var a = root.Make(t.A.Of());
            var none = default(Node);
            Assert.True(none.Id.IsDefault);
            Assert.False(a.Id.IsDefault);
            Assert.Equal("default(ClassId)", none.Id.ToString());

            Assert.Contains("names no class", Assert.Throws<ArgumentException>(() => root.Find(none)).Message);
            Assert.Throws<ArgumentException>(() => root.AreEqual(none, a));
            Assert.Throws<ArgumentException>(() => root.AreEqual(a, none));
            Assert.Throws<ArgumentException>(() => root.Union(none, a));
            Assert.Throws<ArgumentException>(() => root.Make(t.Wrap.Of(none)));
            Assert.Throws<ArgumentException>(() => root.Assume(t.Tag.Of(none)));
            Assert.Throws<ArgumentException>(() => root.Extract(none));
            Assert.Throws<ArgumentException>(() => root.Check(t.Tag.Of(none)));
            var e = Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineRule("holds default", r => r.When(t.Tag.Of(none))));
            Assert.Equal("a class constant is default(ClassId), which names no class", e.Message);
            Assert.Empty(t.Rules.Rules);
            Assert.False(root.IsFaulted);
        }

        [Fact]
        public void AnotherGraphsClassIsRefused()
        {
            var t = new NodeTheory();
            var other = new NodeTheory();
            var foreign = other.Graph.Root.Make(other.A.Of());
            var root = t.Graph.Root;

            var e = Assert.Throws<ArgumentException>(() => root.Find(foreign));
            Assert.Contains($"class {foreign.Id} belongs to another graph", e.Message);
            Assert.Throws<ArgumentException>(() => root.Assume(t.Tag.Of(foreign)));
            Assert.Throws<ArgumentException>(() => root.Make(t.Wrap.Of(foreign)));
            var definition = Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineRule("holds foreign", r => r.When(t.Tag.Of(foreign))));
            Assert.Equal($"class {foreign.Id} belongs to another graph", definition.Message);
        }

        [Fact]
        public void ARejectedWriteLeavesTheValuesItsMakeReturnedUnusable()
        {
            var t = new NodeTheory();
            var root = t.Graph.Root;
            var made = default(Node);
            root.Write(w =>
            {
                made = w.Make(t.A.Of());
                BatchRejection.FromAnotherThread(w, t.Num.Of(1L));
            });

            Assert.False(made.Id.IsDefault);
            var e = Assert.Throws<ArgumentException>(() => root.Find(made));
            Assert.Contains("was made by a Write batch that did not commit", e.Message);
            Assert.False(root.Check(Fact.Exists(t.A.Of())));
            var definition = Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineRule("holds uncommitted", r => r.When(t.Tag.Of(made))));
            Assert.Equal($"class {made.Id} was made by a Write batch that did not commit", definition.Message);
        }

        [Fact]
        public void AWriteThatCommitsLeavesTheValuesItsMakeReturnedUsable()
        {
            var t = new NodeTheory();
            var root = t.Graph.Root;
            var a = default(Node);
            var wrapped = default(Node);
            root.Write(w =>
            {
                a = w.Make(t.A.Of());
                wrapped = w.Make(t.Wrap.Of(a));
                w.Assume(t.Tag.Of(wrapped));
            });

            Assert.Equal(a, root.Find(a));
            Assert.True(root.AreEqual(a, t.A.Of()));
            Assert.True(root.AreEqual(wrapped, t.Wrap.Of(t.A.Of())));
            Assert.True(root.Check(t.Tag.Of(wrapped)));
            t.Rules.DefineRule("holds committed", r => r.When(t.Tag.Of(wrapped)));
        }

        [Fact]
        public void AWriteThatChangesNothingStillCommitsItsValues()
        {
            var t = new NodeTheory();
            var root = t.Graph.Root;
            root.Make(t.A.Of());
            var a = default(Node);
            root.Write(w => a = w.Make(t.A.Of()));
            Assert.True(root.AreEqual(a, t.A.Of()));
        }

        [Fact]
        public void ValuesAreEqualByGraphAndIdentifier()
        {
            var t = new NodeTheory();
            var root = t.Graph.Root;
            var a = root.Make(t.A.Of());
            var again = root.Make(t.A.Of());
            var b = root.Make(t.B.Of());
            Assert.Equal(a.Id, again.Id);
            Assert.True(a.Id == again.Id);
            Assert.True(a.Id != b.Id);
            Assert.Equal(a.Id.GetHashCode(), again.Id.GetHashCode());
            Assert.StartsWith("#", a.Id.ToString());

            var other = new NodeTheory();
            var foreign = other.Graph.Root.Make(other.A.Of());
            Assert.NotEqual(a.Id, foreign.Id);
        }

        [Fact]
        public void ASiblingQuerysClassIsRefused()
        {
            var t = new NodeTheory();
            t.Root.Freeze();
            var schema = t.Root.CreateChild();
            schema.Freeze();
            using var one = schema.CreateChild();
            using var two = schema.CreateChild();
            var a = one.Make(t.A.Of());

            var e = Assert.Throws<ArgumentException>(() => two.Find(a));
            Assert.Contains($"class {a.Id} came from scope '{one.Path}', which is not '{two.Path}' or an ancestor of it", e.Message);
            Assert.Throws<ArgumentException>(() => two.Assume(t.Tag.Of(a)));
            Assert.Throws<ArgumentException>(() => schema.Find(a));

            // A descendant may use it.
            one.Freeze();
            var child = one.CreateChild();
            Assert.True(child.AreEqual(a, a));
            Assert.Equal(child.Find(a), child.Find(child.Make(t.A.Of())));
        }

        [Fact]
        public void AQuerysClassIsRefusedAfterTheQueryIsDisposed()
        {
            var t = new NodeTheory();
            t.Root.Freeze();
            var schema = t.Root.CreateChild();
            var b = schema.Make(t.B.Of());
            schema.Freeze();
            var query = schema.CreateChild();
            var a = query.Make(t.A.Of());
            Assert.True(query.AreEqual(a, a));

            query.Dispose();

            Assert.Contains("which is disposed", Assert.Throws<ArgumentException>(() => schema.CreateChild().Find(a)).Message);

            // The schema's own class lives on.
            Assert.Equal(b, schema.Find(b));
        }

        [Fact]
        public void AGlobalRuleHoldingANonRootClassIsRefusedAndALocalRuleMayHoldItsOwners()
        {
            var t = new NodeTheory();
            var hit = t.Graph.DefineRelation<long>("hit");
            var root = t.Root.Make(t.A.Of());
            t.Root.Freeze();
            var schema = t.Root.CreateChild();
            var b = schema.Make(t.B.Of());

            Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineRule("global", r => r.When(t.Tag.Of(b))));
            t.Rules.DefineRule("global root", r =>
            {
                r.When(t.Tag.Of(root));
                r.Then(hit.Of(1L));
            });
            schema.DefineRule(t.Rules, "local", r =>
            {
                r.When(t.Tag.Of(b));
                r.Then(hit.Of(2L));
            });
            schema.Assume(t.Tag.Of(root), t.Tag.Of(b));
            schema.Run(Schedule.Saturate(t.Rules));

            Assert.True(schema.Check(hit.Of(1L), hit.Of(2L)));
        }

        /// <summary>
        /// A value made by a batch whose call was rejected, from another thread, is invalid afterwards: nothing of the
        /// batch is written, its <c>Make</c> calls included. A call that only fails leaves the value valid.
        /// </summary>
        [Fact]
        public void AMakeOfABatchWithARejectedCallIsInvalidAfterwards()
        {
            var t = new NodeTheory();
            var f = t.Graph.DefineFunction<string, long>("f");
            t.Root.Assume(f.Of("k").Is(1L));
            var made = default(Node);
            var kept = default(Node);
            t.Root.Write(w =>
            {
                kept = w.Make(t.B.Of());
                try
                {
                    w.Assume(f.Of("k").Is(2L));
                }
                catch (FactConflictException)
                {
                }
            });
            t.Root.Write(w =>
            {
                made = w.Make(t.A.Of());
                BatchRejection.FromAnotherThread(w, t.Num.Of(1L));
            });

            Assert.True(t.Root.AreEqual(t.Root.Find(kept), t.B.Of()));
            Assert.Throws<ArgumentException>(() => t.Root.Find(made));
        }

        [Fact]
        public void AClassMadeBeforeAnyPushPassesAtEveryLevelAndAfterThePops()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            PushByHand(t);
            Assert.True(t.Root.AreEqual(a, t.A.Of()));
            PushByHand(t);
            Assert.True(t.Root.AreEqual(a, t.A.Of()));
            t.Root.Assume(t.Tag.Of(a));
            PopByHand(t);
            Assert.True(t.Root.AreEqual(a, t.A.Of()));
            PopByHand(t);
            Assert.True(t.Root.AreEqual(a, t.A.Of()));
            Assert.True(t.Root.Check(t.Tag.Of(a)));
        }

        /// <summary>
        /// A class made inside a level passes at that level and deeper. After the level's pop, the level's value of a
        /// class that existed before the push passes, and a class the level made is refused at every entry point.
        /// </summary>
        [Fact]
        public void AClassMadeInsideALevelPassesAfterItsPopOnlyWhenItExistedBeforeThePush()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var level = PushByHand(t);
            var existing = t.Root.Make(t.A.Of());
            var made = t.Root.Make(t.B.Of());
            Assert.Equal(a, existing);
            Assert.True(existing.Id.Cell < level.IdCounterAtPush);
            Assert.True(made.Id.Cell >= level.IdCounterAtPush);
            Assert.True(t.Root.AreEqual(made, t.B.Of()));
            PushByHand(t);
            Assert.True(t.Root.AreEqual(made, t.B.Of()));
            t.Root.Assume(t.Tag.Of(made));
            PopByHand(t);
            Assert.Equal(made, t.Root.Find(made));
            PopByHand(t);

            Assert.Equal(a, t.Root.Find(existing));
            Assert.True(t.Root.AreEqual(existing, t.A.Of()));
            var refused = Assert.Throws<ArgumentException>(() => t.Root.Find(made));
            Assert.StartsWith($"class {made.Id} {Popped}", refused.Message, StringComparison.Ordinal);
            Assert.Throws<ArgumentException>(() => t.Root.AreEqual(made, t.B.Of()));
            Assert.Throws<ArgumentException>(() => t.Root.Union(existing, made));
            Assert.Throws<ArgumentException>(() => t.Root.Make(t.Wrap.Of(made)));
            Assert.Throws<ArgumentException>(() => t.Root.Assume(t.Tag.Of(made)));
            Assert.Throws<ArgumentException>(() => t.Root.Check(t.Tag.Of(made)));
            Assert.False(t.Root.IsFaulted);
        }

        /// <summary>
        /// With nested levels popped, the outermost popped level's counter decides. A class made in level 1 passes
        /// after level 2's pop, under level 2's value too, and is refused once level 1 is popped as well; one made in
        /// level 2 is refused after level 2's pop.
        /// </summary>
        [Fact]
        public void NestedPoppedLevelsPassACellBelowTheOutermostPoppedLevelsCounter()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var one = PushByHand(t);
            var b = t.Root.Make(t.B.Of());
            var two = PushByHand(t);
            var lit = t.Root.Make(t.Lit.Of(2L));
            var bInTwo = t.Root.Find(b);
            var aInTwo = t.Root.Find(a);
            Assert.True(a.Id.Cell < one.IdCounterAtPush);
            Assert.InRange((long)b.Id.Cell, one.IdCounterAtPush, two.IdCounterAtPush - 1);
            Assert.True(lit.Id.Cell >= two.IdCounterAtPush);

            PopByHand(t);
            Assert.Equal(b, t.Root.Find(bInTwo));
            Assert.Equal(a, t.Root.Find(aInTwo));
            Assert.Equal(b, t.Root.Find(b));
            Assert.StartsWith($"class {lit.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(lit)).Message, StringComparison.Ordinal);

            PopByHand(t);
            Assert.Equal(a, t.Root.Find(aInTwo));
            Assert.StartsWith($"class {b.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(bInTwo)).Message, StringComparison.Ordinal);
            Assert.StartsWith($"class {b.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(b)).Message, StringComparison.Ordinal);
            Assert.StartsWith($"class {lit.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(lit)).Message, StringComparison.Ordinal);
        }

        /// <summary>
        /// The rule holds across levels that Push and Pop open and close, which save the graph and put it back: with
        /// nested levels popped, a class of a popped level passes when its cell was given out before the outermost
        /// popped level's push, under that level's value too, and is refused otherwise at every entry point, as the
        /// restored graph does not hold its class. The next class made takes the refused one's cell and passes, while
        /// the refused value, though equal to it, stays refused, at the root and in a child made after a freeze.
        /// </summary>
        [Fact]
        public void APoppedLevelsClassPassesOnlyBelowTheOutermostPoppedPushsCounter()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            t.Graph.Push();
            var b = t.Root.Make(t.B.Of());
            t.Graph.Push();
            var lit = t.Root.Make(t.Lit.Of(2L));
            var aInTwo = t.Root.Find(a);
            var bInTwo = t.Root.Find(b);
            Assert.True(aInTwo.Id.Origin!.IsPush);
            Assert.True(t.Root.AreEqual(lit, t.Lit.Of(2L)));

            t.Graph.Pop();
            Assert.Equal(b, t.Root.Find(bInTwo));
            Assert.Equal(b, t.Root.Find(b));
            Assert.True(t.Root.AreEqual(bInTwo, t.B.Of()));
            Assert.StartsWith($"class {lit.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(lit)).Message, StringComparison.Ordinal);
            Assert.False(t.Root.Check(Fact.Exists(t.Lit.Of(2L))));

            t.Graph.Pop();
            Assert.Equal(a, t.Root.Find(aInTwo));
            Assert.True(t.Root.AreEqual(aInTwo, t.A.Of()));
            Assert.StartsWith($"class {b.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(bInTwo)).Message, StringComparison.Ordinal);
            Assert.StartsWith($"class {b.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(b)).Message, StringComparison.Ordinal);
            Assert.StartsWith($"class {lit.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(lit)).Message, StringComparison.Ordinal);
            Assert.Throws<ArgumentException>(() => t.Root.AreEqual(b, t.B.Of()));
            Assert.Throws<ArgumentException>(() => t.Root.Union(a, b));
            Assert.Throws<ArgumentException>(() => t.Root.Make(t.Wrap.Of(b)));
            Assert.Throws<ArgumentException>(() => t.Root.Assume(t.Tag.Of(b)));
            Assert.Throws<ArgumentException>(() => t.Root.Check(t.Tag.Of(bInTwo)));
            Assert.False(t.Root.Check(Fact.Exists(t.B.Of())));

            // The cell is given out again.
            var next = t.Root.Make(t.Wrap.Of(a));
            Assert.Equal(b, next);
            Assert.Equal(next, t.Root.Find(next));
            Assert.StartsWith($"class {b.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(b)).Message, StringComparison.Ordinal);
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            Assert.Equal(a, child.Find(aInTwo));
            Assert.Equal(next, child.Find(next));
            Assert.StartsWith($"class {b.Id} {Popped}", Assert.Throws<ArgumentException>(() => child.Find(bInTwo)).Message, StringComparison.Ordinal);
            Assert.False(t.Root.IsFaulted);
        }

        /// <summary>
        /// A popped level's class is judged inside a later level as after the pop: the later level's chain does not
        /// hold the popped origin, whatever the later level's own counter.
        /// </summary>
        [Fact]
        public void APoppedLevelsClassIsJudgedInsideALaterLevelAsAfterThePop()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            PushByHand(t);
            var existing = t.Root.Find(a);
            var made = t.Root.Make(t.B.Of());
            PopByHand(t);
            var later = PushByHand(t);
            Assert.True(made.Id.Cell < later.IdCounterAtPush);

            Assert.Equal(a, t.Root.Find(existing));
            Assert.StartsWith($"class {made.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(made)).Message, StringComparison.Ordinal);
            var own = t.Root.Make(t.Lit.Of(1L));
            Assert.Equal(own, t.Root.Find(own));
        }

        /// <summary>
        /// A Write batch's value is judged as its scope's once the batch committed, inside a level and after its pop; a
        /// batch that did not commit is refused as such first.
        /// </summary>
        [Fact]
        public void ABatchsValueMadeInsideALevelIsJudgedAsItsScopesOnceCommitted()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            PushByHand(t);
            var existing = default(Node);
            var made = default(Node);
            t.Root.Write(w =>
            {
                existing = w.Make(t.A.Of());
                made = w.Make(t.B.Of());
            });
            var uncommitted = default(Node);
            t.Root.Write(w =>
            {
                uncommitted = w.Make(t.Lit.Of(1L));
                BatchRejection.FromAnotherThread(w, t.Num.Of(1L));
            });
            Assert.True(t.Root.AreEqual(made, t.B.Of()));
            Assert.Contains("was made by a Write batch that did not commit", Assert.Throws<ArgumentException>(() => t.Root.Find(uncommitted)).Message);
            PopByHand(t);

            Assert.Equal(a, t.Root.Find(existing));
            Assert.StartsWith($"class {made.Id} {Popped}", Assert.Throws<ArgumentException>(() => t.Root.Find(made)).Message, StringComparison.Ordinal);
            Assert.Contains("was made by a Write batch that did not commit", Assert.Throws<ArgumentException>(() => t.Root.Find(uncommitted)).Message);
        }

        /// <summary>
        /// After the pops and a freeze, a child, and its own child, judge a popped level's classes as the root does.
        /// </summary>
        [Fact]
        public void AChildAfterThePopsAndAFreezeJudgesAPoppedLevelsClassAsTheRoot()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            PushByHand(t);
            var existing = t.Root.Find(a);
            var made = t.Root.Make(t.B.Of());
            PopByHand(t);
            t.Root.Freeze();
            var child = t.Root.CreateChild();

            Assert.Equal(a, child.Find(existing));
            Assert.StartsWith($"class {made.Id} {Popped}", Assert.Throws<ArgumentException>(() => child.Find(made)).Message, StringComparison.Ordinal);
            child.Freeze();
            var grandchild = child.CreateChild();
            Assert.Equal(a, grandchild.Find(existing));
            Assert.StartsWith($"class {made.Id} {Popped}", Assert.Throws<ArgumentException>(() => grandchild.Find(made)).Message, StringComparison.Ordinal);
        }

        /// <summary>
        /// A global rule holds the classes the root may use when it is defined: inside a level, the level's own, as
        /// egglog's may; after the pop, a pre-push class under the level's value, and not a class the level made.
        /// </summary>
        [Fact]
        public void AGlobalRuleHoldsTheClassesTheRootMayUseWhenItIsDefined()
        {
            var t = new NodeTheory();
            var hit = t.Graph.DefineRelation<long>("hit");
            var a = t.Root.Make(t.A.Of());
            PushByHand(t);
            var existing = t.Root.Find(a);
            var made = t.Root.Make(t.B.Of());
            t.Rules.DefineRule("inside", r => r.When(t.Tag.Of(made)));
            PopByHand(t);

            var refused = Assert.Throws<RuleDefinitionException>(() => t.Rules.DefineRule("popped", r => r.When(t.Tag.Of(made))));
            Assert.Equal($"class {made.Id} {Popped}", refused.Message);
            t.Rules.DefineRule("before", r =>
            {
                r.When(t.Tag.Of(existing));
                r.Then(hit.Of(1L));
            });
            Assert.Equal(2, t.Rules.Rules.Count);
            t.Root.Assume(t.Tag.Of(a));
            t.Root.Run(Schedule.Saturate(t.Rules));
            Assert.True(t.Root.Check(hit.Of(1L)));
        }

        /// <summary>
        /// A rule local to the root holds the classes the root may use, as a write does.
        /// </summary>
        [Fact]
        public void ARootLocalRuleHoldsTheClassesTheRootMayUse()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            PushByHand(t);
            var existing = t.Root.Find(a);
            var made = t.Root.Make(t.B.Of());
            t.Root.DefineRule(t.Rules, "inside", r => r.When(t.Tag.Of(made)));
            PopByHand(t);

            var refused = Assert.Throws<RuleDefinitionException>(() => t.Root.DefineRule(t.Rules, "popped", r => r.When(t.Tag.Of(made))));
            Assert.Equal($"class {made.Id} {Popped}", refused.Message);
            t.Root.DefineRule(t.Rules, "before", r => r.When(t.Tag.Of(existing)));
            Assert.Equal(2, t.Root.LocalRules.Count);
        }

        /// <summary>
        /// A child's local rule, after the pops and a freeze, holds a popped level's class as a write in the child
        /// does.
        /// </summary>
        [Fact]
        public void AChildsLocalRuleAfterThePopsAndAFreezeHoldsWhatTheChildMayUse()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            PushByHand(t);
            var existing = t.Root.Find(a);
            var made = t.Root.Make(t.B.Of());
            PopByHand(t);
            t.Root.Freeze();
            var child = t.Root.CreateChild();
            var local = child.Make(t.Lit.Of(1L));

            child.DefineRule(t.Rules, "before", r => r.When(t.Tag.Of(existing), t.Tag.Of(local)));
            var refused = Assert.Throws<RuleDefinitionException>(() => child.DefineRule(t.Rules, "popped", r => r.When(t.Tag.Of(made))));
            Assert.Equal($"class {made.Id} {Popped}", refused.Message);
            Assert.Single(child.LocalRules);
        }

        /// <summary>
        /// A merge holds the classes the root may use when its function is defined, as a global rule does.
        /// </summary>
        [Fact]
        public void AMergeHoldsTheClassesTheRootMayUseWhenItsFunctionIsDefined()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            PushByHand(t);
            var existing = t.Root.Find(a);
            var made = t.Root.Make(t.B.Of());
            t.Graph.DefineFunction<string, Node>("inside", FunctionMerge.Expression<Node>((old, @new) => t.Add.Of(old, made)));
            PopByHand(t);

            var tables = t.Graph.Tables.Count;
            var refused = Assert.Throws<ArgumentException>(() => t.Graph.DefineFunction<string, Node>("popped", FunctionMerge.Expression<Node>((old, @new) => t.Add.Of(old, made))));
            Assert.Contains($"holds a class constant it may not: class {made.Id} {Popped}.", refused.Message, StringComparison.Ordinal);
            Assert.Equal(tables, t.Graph.Tables.Count);
            t.Graph.DefineFunction<string, Node>("before", FunctionMerge.Expression<Node>((old, @new) => t.Add.Of(old, existing)));
        }

        /// <summary>
        /// Opens a push level on the root by hand, as a push sets the root's origin: a push origin over the root's
        /// origin and the graph's id counter now. Nothing of the graph is saved.
        /// </summary>
        /// <param name="t">The theory.</param>
        /// <returns>The push origin.</returns>
        static ScopeOrigin PushByHand(NodeTheory t)
        {
            var pushed = new ScopeOrigin(t.Graph, t.Root.Origin, "root", t.Graph.Usage.IdsReserved);
            t.Root.Origin = pushed;
            return pushed;
        }

        /// <summary>
        /// Closes the innermost level opened by hand, as a pop sets the root's origin back to the one its push
        /// replaced. Nothing of the graph is restored.
        /// </summary>
        /// <param name="t">The theory.</param>
        static void PopByHand(NodeTheory t) => t.Root.Origin = t.Root.Origin.Parent!;

    }

}
