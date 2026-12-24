using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// <see cref="RuleTable"/>: reservation and publication, id reuse last freed first with a new generation, lock-free
    /// reads, definitions from many threads, and the copy the root's save takes and its restore puts back.
    /// </summary>
    public class RuleTableTests
    {

        static RuleInfo Info(EGraphRuleId id, int generation) => new(new BridgeQuery(new TableId(0), new CounterId(0), new CounterId(1), id, true), "r" + id.Rep, null, generation);

        /// <summary>
        /// Puts <paramref name="copy"/> back into <paramref name="table"/>, as the root's restore does: the arrays
        /// first, then the restore.
        /// </summary>
        static void Restore(RuleTable table, RuleTable copy)
        {
            var (slots, reserved) = table.NewRestoreArrays();
            table.RestoreFrom(copy, slots, reserved);
        }

        [Fact]
        public void IdsAreReservedPublishedAndReusedLastFreedFirst()
        {
            var table = new RuleTable();
            var (a, ga) = table.Reserve();
            var (b, gb) = table.Reserve();
            Assert.Equal(new EGraphRuleId(0), a);
            Assert.Equal(new EGraphRuleId(1), b);
            Assert.Equal(1, ga);
            Assert.Equal(1, gb);
            Assert.Equal(0, table.Count);
            Assert.Equal(2, table.Capacity);
            Assert.False(table.TryGet(a, out _));

            table.Publish(a, Info(a, ga));
            table.Publish(b, Info(b, gb));
            Assert.Equal(2, table.Count);
            Assert.True(table.TryGet(a, out var found));
            Assert.Equal(a, found.Id);

            Assert.True(table.Remove(b, out var removed));
            Assert.Equal(b, removed.Id);
            Assert.True(table.Remove(a, out _));
            Assert.False(table.Remove(a, out _));
            Assert.Equal(0, table.Count);

            // Last freed first, each with the next generation of its slot.
            Assert.Equal((a, 2), table.Reserve());
            Assert.Equal((b, 2), table.Reserve());
            Assert.Equal((new EGraphRuleId(2), 1), table.Reserve());
        }

        [Fact]
        public void PublishChecksTheReservation()
        {
            var table = new RuleTable();
            Assert.Throws<InvalidOperationException>(() => table.Publish(new EGraphRuleId(0), Info(new EGraphRuleId(0), 1)));
            var (id, generation) = table.Reserve();
            Assert.Throws<InvalidOperationException>(() => table.Publish(id, Info(id, generation + 1)));
            table.Publish(id, Info(id, generation));
            Assert.Throws<InvalidOperationException>(() => table.Publish(id, Info(id, generation)));

            // A reserved id that was never built is left alone by a removal, as egglog's free_rule leaves it.
            var (unbuilt, _) = table.Reserve();
            Assert.False(table.Remove(unbuilt, out _));
            Assert.Equal(new EGraphRuleId(2), table.Reserve().Id);
        }

        [Fact]
        public void AddReservesAndPublishesInOneStep()
        {
            var table = new RuleTable();
            var id = table.Add((rule, generation) => Info(rule, generation));
            Assert.True(table.TryGet(id, out var info));
            Assert.Equal(1, info.Generation);
            var live = new List<RuleInfo>();
            table.CopyLive(live);
            Assert.Single(live);
            Assert.False(table.TryGet(new EGraphRuleId(5), out _));
            Assert.False(table.TryGet(new EGraphRuleId(-1), out _));
        }

        /// <summary>
        /// Rules may be defined from any thread at any time: definitions from many threads get distinct ids, and
        /// readers on other threads never see a torn table.
        /// </summary>
        [Fact]
        public void ConcurrentDefinitionsAndReadsAgree()
        {
            var table = new RuleTable();
            var ids = new ConcurrentBag<EGraphRuleId>();
            var stop = false;
            var seen = 0;
            Exception? failure = null;

            // A dedicated thread, so it reads while the definitions run however busy the pool is; it scans at least
            // once.
            var reader = new System.Threading.Thread(() =>
            {
                try
                {
                    do
                    {
                        var capacity = table.Capacity;
                        for (var i = 0; i < capacity; i++)
                            if (table.TryGet(new EGraphRuleId(i), out var info) && info.Id.Rep != i)
                                throw new InvalidOperationException("a slot holds another rule");

                        seen++;
                    }
                    while (System.Threading.Volatile.Read(ref stop) == false);
                }
                catch (Exception e)
                {
                    failure = e;
                }
            });
            reader.Start();

            Parallel.For(0, 2000, i =>
            {
                var id = table.Add((rule, generation) => Info(rule, generation));
                ids.Add(id);
                if (i % 3 == 0)
                    table.Remove(id, out _);
            });

            System.Threading.Volatile.Write(ref stop, true);
            reader.Join();
            Assert.Null(failure);
            Assert.True(seen > 0);
            Assert.Equal(2000, ids.Count);
            var live = new List<RuleInfo>();
            table.CopyLive(live);
            Assert.Equal(table.Count, live.Count);
            Assert.Equal(live.Count, live.Select(r => r.Id).Distinct().Count());
        }

        /// <summary>
        /// A restore brings back the clone's slots, free list and counts: the rules built since the clone are gone, the
        /// id freed before it is handed out first again, and then the ids the clone had not handed out.
        /// </summary>
        [Fact]
        public void ARestoreBringsBackTheSlotsTheFreeListAndTheCounts()
        {
            var table = new RuleTable();
            var a = table.Add((rule, generation) => Info(rule, generation));
            var b = table.Add((rule, generation) => Info(rule, generation));
            var c = table.Add((rule, generation) => Info(rule, generation));
            Assert.True(table.Remove(b, out _));
            Assert.True(table.TryGet(a, out var ruleA));
            Assert.True(table.TryGet(c, out var ruleC));
            var copy = table.Clone();

            Assert.Equal(b, table.Add((rule, generation) => Info(rule, generation)));
            var added = table.Add((rule, generation) => Info(rule, generation));
            Assert.Equal(new EGraphRuleId(3), added);
            Assert.Equal(4, table.Count);
            Assert.Equal(4, table.Capacity);

            Restore(table, copy);
            Assert.Equal(2, table.Count);
            Assert.Equal(3, table.Capacity);
            Assert.False(table.TryGet(b, out _));
            Assert.False(table.TryGet(added, out _));
            var live = new List<RuleInfo>();
            table.CopyLive(live);
            Assert.Equal([ruleA, ruleC], live);

            // The free list is the clone's; each id gets a generation above the ones it had since.
            Assert.Equal((b, 3), table.Reserve());
            Assert.Equal((added, 2), table.Reserve());
            Assert.Equal((new EGraphRuleId(4), 1), table.Reserve());
        }

        /// <summary>
        /// A rule freed after the clone comes back with the restore, also when its id was reused since: the slot holds
        /// the rule again, its generation and all, and the id is no longer free.
        /// </summary>
        [Fact]
        public void ARuleFreedAfterTheCloneComesBack()
        {
            var table = new RuleTable();
            var a = table.Add((rule, generation) => Info(rule, generation));
            var b = table.Add((rule, generation) => Info(rule, generation));
            Assert.True(table.TryGet(a, out var ruleA));
            Assert.True(table.TryGet(b, out var ruleB));
            var copy = table.Clone();

            Assert.True(table.Remove(a, out _));
            Assert.True(table.Remove(b, out _));
            Assert.Equal(b, table.Add((rule, generation) => Info(rule, generation)));
            Assert.True(table.TryGet(b, out var reuse));
            Assert.Equal(2, reuse.Generation);
            Assert.Equal(1, table.Count);

            Restore(table, copy);
            Assert.Equal(2, table.Count);
            Assert.True(table.TryGet(a, out var backA));
            Assert.Same(ruleA, backA);
            Assert.True(table.TryGet(b, out var backB));
            Assert.Same(ruleB, backB);
            Assert.Equal(1, backB.Generation);
            Assert.Equal(new EGraphRuleId(2), table.Reserve().Id);
        }

        /// <summary>
        /// The generations are not put back: an id reserved after a restore gets a generation above every one its slot
        /// had, also the ones handed out since the clone, and a reservation made since the clone is gone, so its
        /// publication is refused.
        /// </summary>
        [Fact]
        public void AnIdReservedAfterARestoreGetsAGenerationAboveEveryOneUsedBefore()
        {
            var table = new RuleTable();
            var a = table.Add((rule, generation) => Info(rule, generation));
            var copy = table.Clone();

            // Since the clone: slot 0 freed and built twice more, slot 1 reserved and never built.
            Assert.True(table.Remove(a, out _));
            Assert.Equal(a, table.Add((rule, generation) => Info(rule, generation)));
            Assert.True(table.Remove(a, out _));
            Assert.Equal(a, table.Add((rule, generation) => Info(rule, generation)));
            var (stale, staleGeneration) = table.Reserve();
            Assert.Equal((new EGraphRuleId(1), 1), (stale, staleGeneration));

            Restore(table, copy);
            Assert.True(table.TryGet(a, out var back));
            Assert.Equal(1, back.Generation);
            Assert.Throws<InvalidOperationException>(() => table.Publish(stale, Info(stale, staleGeneration)));

            Assert.True(table.Remove(a, out _));
            Assert.Equal((a, 4), table.Reserve());
            Assert.Equal((stale, 2), table.Reserve());
            Assert.Throws<InvalidOperationException>(() => table.Publish(stale, Info(stale, staleGeneration)));
            table.Publish(stale, Info(stale, 2));
            Assert.True(table.TryGet(stale, out _));
        }

        /// <summary>
        /// A slot the clone holds reserved and unbuilt stays reserved after the restore, and a
        /// <see cref="RuleTable.Publish"/> with the reservation's generation fills it; an e-graph's builder does not
        /// build after a restore (<see cref="EGraphRuleBuilder.Build"/>), so there the slot stays reserved for good.
        /// Once the slot was built, freed and reserved again since the clone, the reservation made since is gone with
        /// the restore, as every reservation made since is, and the slot stays reserved, as the clone holds it.
        /// </summary>
        [Fact]
        public void AnUnbuiltReservationTheCloneHoldsIsKeptOnlyForItsBuilder()
        {
            // Since the clone, another rule was built; the reserved slot was not touched.
            var table = new RuleTable();
            var (kept, keptGeneration) = table.Reserve();
            var copy = table.Clone();
            table.Add((rule, generation) => Info(rule, generation));
            Restore(table, copy);
            table.Publish(kept, Info(kept, keptGeneration));
            Assert.True(table.TryGet(kept, out _));

            // Since the clone, the builder built, its rule was freed, and the slot was reserved again.
            table = new RuleTable();
            var (spent, spentGeneration) = table.Reserve();
            copy = table.Clone();
            table.Publish(spent, Info(spent, spentGeneration));
            Assert.True(table.Remove(spent, out _));
            var (since, sinceGeneration) = table.Reserve();
            Assert.Equal((spent, 2), (since, sinceGeneration));

            Restore(table, copy);
            Assert.Throws<InvalidOperationException>(() => table.Publish(since, Info(since, sinceGeneration)));
            Assert.False(table.TryGet(since, out _));
            Assert.Equal(0, table.Count);
            Assert.False(table.Remove(since, out _));
            Assert.Equal((new EGraphRuleId(1), 1), table.Reserve());
        }

        /// <summary>
        /// The arrays keep their length when they grew after the clone: the restore fills arrays of the current length,
        /// so the generations stay parallel to the slots, the ids handed out since come back with their next
        /// generation, and the table grows again past them.
        /// </summary>
        [Fact]
        public void TheArraysKeepTheirLengthWhenTheyGrewAfterTheClone()
        {
            var table = new RuleTable();
            table.Add((rule, generation) => Info(rule, generation));
            table.Add((rule, generation) => Info(rule, generation));
            var copy = table.Clone();
            Assert.Equal(8, copy.NewRestoreArrays().Slots.Length);

            for (var i = 0; i < 20; i++)
                table.Add((rule, generation) => Info(rule, generation));

            var (slots, reserved) = table.NewRestoreArrays();
            Assert.Equal(32, slots.Length);
            Assert.Equal(32, reserved.Length);
            Assert.All(slots, slot => Assert.Null(slot));
            Assert.All(reserved, flag => Assert.False(flag));
            table.RestoreFrom(copy, slots, reserved);
            Assert.Equal(32, table.NewRestoreArrays().Slots.Length);
            Assert.Equal(2, table.Count);
            Assert.Equal(2, table.Capacity);

            // Ids 2 to 21 were handed out since the clone; the ids after them never were.
            for (var i = 2; i < 40; i++)
            {
                var id = table.Add((rule, generation) => Info(rule, generation));
                Assert.Equal(new EGraphRuleId(i), id);
                Assert.True(table.TryGet(id, out var info));
                Assert.Equal(i < 22 ? 2 : 1, info.Generation);
            }

            Assert.Equal(64, table.NewRestoreArrays().Slots.Length);
            Assert.Equal(40, table.Count);
        }

        /// <summary>
        /// The e-graph's rules live in a rule table: a freed id is reused with a new generation, and the rule info
        /// built in it carries that generation.
        /// </summary>
        [Fact]
        public void TheEGraphsRulesCarryTheirGeneration()
        {
            var g = new ContextGraph();
            var first = g.EdgeToPath(name: "first");
            Assert.Equal(1, g.EGraph.GetRuleInfo(first).Generation);
            Assert.Equal(1, g.EGraph.RuleCount);
            g.EGraph.FreeRule(first);
            Assert.Equal(0, g.EGraph.RuleCount);
            var second = g.EdgeToPath(name: "second");
            Assert.Equal(first, second);
            Assert.Equal(2, g.EGraph.GetRuleInfo(second).Generation);
            Assert.Equal("second", g.EGraph.GetRuleInfo(second).Description);
        }

    }

}
