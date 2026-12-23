using System.Diagnostics;
using System.Threading;

namespace Eggnog
{

    /// <summary>
    /// An entry of the graph's deferred frees (<see cref="EGraph.DeferFree"/>): the variants to free, their owner (a
    /// disposed query's <see cref="CompiledQuery"/> or a removed <see cref="RuleScheduler"/>), and whether the entry is
    /// done, which it becomes once and stays.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The owner's state decides an entry, not the entry's place in the queue: the variants are freed only while the
    /// owner is freed when the entry is acted on (<see cref="OwnerFreedNow"/>), so an entry whose owner is live frees
    /// nothing. The owner is marked freed before its entry is queued: the call that leaves a query disposed and unused,
    /// its disposal or its last release, marks the query freed and queues its entry under the query's lock, and a
    /// scheduler's removal marks the scheduler removed and queues its entries under the graph's definition lock. So an
    /// entry may be acted on as soon as it is queued: whatever acts on it reads the owner's state then, a query's under
    /// the query's lock, and finds the owner freed, or live again when a pop has come between.
    /// </para>
    /// <para>
    /// The move to done is atomic, and a free goes only with it: an inline free, the graph's drain and the push drain
    /// each mark the entry done by exchange, and free only when it was not done before. So the variants are freed
    /// through an entry at most once. A done entry is dropped from the queue by the inline free that did it, with every
    /// other done entry (<see cref="EGraph.DropDoneFrees"/>), or by the next drain.
    /// </para>
    /// </remarks>
    internal sealed class DeferredFree
    {

        int done;

        /// <summary>
        /// Initializes the entry of a query left disposed and unused, which the call that left it so queues under the
        /// query's lock, once it has marked the query freed.
        /// </summary>
        /// <param name="variants">The query's variants.</param>
        /// <param name="owner">The query.</param>
        public DeferredFree(RuleVariants variants, CompiledQuery owner)
        {
            Variants = variants;
            Owner = owner;
        }

        /// <summary>
        /// Initializes the entry of a removed scheduler's scheduled form: the scheduler is marked removed before its
        /// entries are queued.
        /// </summary>
        /// <param name="variants">The query or action variants of the scheduled form.</param>
        /// <param name="owner">The scheduler.</param>
        public DeferredFree(RuleVariants variants, RuleScheduler owner)
        {
            Variants = variants;
            Owner = owner;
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
        /// Gets whether the entry is done: acted on once, by an inline free or a drain, and never again.
        /// </summary>
        public bool IsDone => Volatile.Read(ref done) != 0;

        /// <summary>
        /// Gets whether the owner is freed now: the query disposed and unused (<see cref="CompiledQuery.IsFreed"/>),
        /// the scheduler removed (<see cref="RuleScheduler.WasRemoved"/>).
        /// </summary>
        public bool OwnerFreedNow => Owner is CompiledQuery query ? query.IsFreed : ((RuleScheduler)Owner).WasRemoved;

        /// <summary>
        /// Acts on the entry, for an inline free or the graph's drain: marks it done by exchange, and when it was not
        /// done before and the owner is freed now, frees the variants. A done entry is left as it is. The caller
        /// guarantees that no engine call is using the variants.
        /// </summary>
        /// <param name="graph">The graph.</param>
        public void Free(EGraph graph)
        {
            if (Interlocked.Exchange(ref done, 1) == 0 && OwnerFreedNow)
                Variants.Free(graph);
        }

        /// <summary>
        /// Acts on an entry whose owner a push did not capture live, for the push drain: marks it done by exchange,
        /// and frees the variants unless it was done already. Such an owner was disposed or removed before the capture,
        /// so it is freed now (asserted in DEBUG); were it not, nothing would be freed.
        /// </summary>
        /// <param name="graph">The graph.</param>
        public void FreeForPush(EGraph graph)
        {
            if (Interlocked.Exchange(ref done, 1) != 0)
                return;

            var freed = OwnerFreedNow;
            Debug.Assert(freed, $"The push drain met an entry of {Owner}, which it did not capture live and which is not freed.");
            if (freed)
                Variants.Free(graph);
        }

    }

}
