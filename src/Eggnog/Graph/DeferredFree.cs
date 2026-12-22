using System.Diagnostics;
using System.Threading;

namespace Eggnog
{

    /// <summary>
    /// An entry of the graph's deferred frees (<see cref="EGraph.DeferFree"/>): the variants to free, their owner (a
    /// disposed query's <see cref="CompiledQuery"/> or a removed <see cref="RuleScheduler"/>), and the entry's state,
    /// which goes from pending to published and from either to done, never back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The owner's state decides an entry, not the entry's place in the queue: the variants are freed only while the
    /// owner is freed when the entry is acted on (<see cref="OwnerFreedNow"/>), so an entry whose owner is live frees
    /// nothing. The call that leaves a query disposed and unused, its disposal or its last release, queues the query's
    /// entry pending, under the query's lock, and publishes it once the lock is released; a scheduler's removal queues
    /// its entries published, under the graph's definition lock, after it has marked the scheduler removed.
    /// </para>
    /// <para>
    /// Every move of the state is atomic, and a free goes only with the entry's one move to done: a publish is a
    /// compare-and-swap from pending, so it never undoes a push drain's done; an inline free or the graph's drain frees
    /// only when its compare-and-swap from published to done succeeds, and the push drain only when its exchange to
    /// done finds the entry not done. So the variants are freed through an entry at most once. A done entry is dropped
    /// from the queue by the inline free that did it, with every other done entry (<see cref="EGraph.DropDoneFrees"/>),
    /// or by the next drain.
    /// </para>
    /// </remarks>
    internal sealed class DeferredFree
    {

        /// <summary>
        /// The state of an entry queued and not yet published by the call that queued it.
        /// </summary>
        const int Pending = 0;

        /// <summary>
        /// The state of an entry published and not yet acted on: an inline free or a drain decides it by its owner's
        /// state then.
        /// </summary>
        const int Published = 1;

        /// <summary>
        /// The state of an entry acted on, by an inline free or a drain; it never moves again.
        /// </summary>
        const int Done = 2;

        int state;

        /// <summary>
        /// Initializes the pending entry of a query left disposed and unused, which the call that queues it publishes
        /// once it has released the query's lock (<see cref="Publish"/>).
        /// </summary>
        /// <param name="variants">The query's variants.</param>
        /// <param name="owner">The query.</param>
        public DeferredFree(RuleVariants variants, CompiledQuery owner)
        {
            Variants = variants;
            Owner = owner;
            state = Pending;
        }

        /// <summary>
        /// Initializes the published entry of a removed scheduler's scheduled form: the scheduler is marked removed
        /// before its entries are queued.
        /// </summary>
        /// <param name="variants">The query or action variants of the scheduled form.</param>
        /// <param name="owner">The scheduler.</param>
        public DeferredFree(RuleVariants variants, RuleScheduler owner)
        {
            Variants = variants;
            Owner = owner;
            state = Published;
        }

        /// <summary>
        /// Gets the variants to free.
        /// </summary>
        public RuleVariants Variants { get; }

        /// <summary>
        /// Gets the owner: a <see cref="CompiledQuery"/> or a <see cref="RuleScheduler"/>.
        /// </summary>
        public object Owner { get; }

        /// <summary>
        /// Gets whether the entry is pending: queued by a call that has not published it yet.
        /// </summary>
        public bool IsPending => Volatile.Read(ref state) == Pending;

        /// <summary>
        /// Gets whether the entry is published and not done, for tests.
        /// </summary>
        public bool IsPublished => Volatile.Read(ref state) == Published;

        /// <summary>
        /// Gets whether the entry is done: acted on once, by an inline free or a drain, and never again.
        /// </summary>
        public bool IsDone => Volatile.Read(ref state) == Done;

        /// <summary>
        /// Gets whether the owner is freed now: the query disposed and unused (<see cref="CompiledQuery.IsFreed"/>),
        /// the scheduler removed (<see cref="RuleScheduler.WasRemoved"/>).
        /// </summary>
        public bool OwnerFreedNow => Owner is CompiledQuery query ? query.IsFreed : ((RuleScheduler)Owner).WasRemoved;

        /// <summary>
        /// Publishes a pending entry, by compare-and-swap from pending, so that an entry a push drain marked done
        /// meanwhile stays done.
        /// </summary>
        public void Publish() => Interlocked.CompareExchange(ref state, Published, Pending);

        /// <summary>
        /// Acts on a published entry, for an inline free or the graph's drain: marks it done by compare-and-swap from
        /// published, and when that succeeds and the owner is freed now, frees the variants. A pending or done entry is
        /// left as it is. The caller guarantees that no engine call is using the variants.
        /// </summary>
        /// <param name="graph">The graph.</param>
        public void FreeIfPublished(EGraph graph)
        {
            if (Interlocked.CompareExchange(ref state, Done, Published) == Published && OwnerFreedNow)
                Variants.Free(graph);
        }

        /// <summary>
        /// Acts on an entry whose owner a push did not capture live, for the push drain: marks it done, pending or
        /// published, and frees the variants unless it was done already. Such an owner was disposed or removed before
        /// the capture, so it is freed now (asserted in DEBUG); were it not, nothing would be freed.
        /// </summary>
        /// <param name="graph">The graph.</param>
        public void FreeForPush(EGraph graph)
        {
            if (Interlocked.Exchange(ref state, Done) == Done)
                return;

            var freed = OwnerFreedNow;
            Debug.Assert(freed, $"The push drain met an entry of {Owner}, which it did not capture live and which is not freed.");
            if (freed)
                Variants.Free(graph);
        }

    }

}
