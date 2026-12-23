using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Eggnog
{

    /// <summary>
    /// The engine side of one scope over one engine context: every scope, the root included, is an
    /// <c>EGraphContext</c>, and every member maps onto one context member.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Id constants are the engine's: every Store-backed context runs each class constant of a rule in its canonical
    /// form there, and uses a watermark only when the stored constants equal the current ones, so a rule's variant is
    /// lowered once, with the constants as written, and never again.
    /// </para>
    /// <para>
    /// Host batches stage on the context's bridge side (<c>StageRow</c>, <c>StageUnion</c>, <c>FreshId</c>), whose
    /// <c>FlushUpdates</c> canonicalizes the id cells of every staged row at every level.
    /// </para>
    /// <para>
    /// Engine calls that may run user delegates (runs, queries, flushes, a push's catch-up) are counted on the graph,
    /// so that a query disposed meanwhile on another thread hands its variants to the graph instead of freeing them
    /// under a running call. The adapter holds no state of its own beyond the context, and allocates nothing per row.
    /// </para>
    /// </remarks>
    internal sealed class ContextEngineScope : EngineScope
    {

        readonly EGraph graph;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="graph">The graph.</param>
        /// <param name="context">The engine context.</param>
        public ContextEngineScope(EGraph graph, Relations.EGraphContext context)
        {
            this.graph = graph;
            Context = context;
        }

        /// <summary>
        /// Gets the engine context.
        /// </summary>
        public Relations.EGraphContext Context { get; }

        /// <summary>
        /// Gets the runtime of this context: its value of the graph's context-local slot.
        /// </summary>
        public ScopeRuntime Runtime => Context.GetLocal(graph.RuntimeSlot);

        /// <inheritdoc />
        public override long Version => Context.Version;

        /// <inheritdoc />
        public override long OwnRowCount => Context.OwnRowCount;

        /// <inheritdoc />
        public override bool IsFrozen => Context.IsFrozen;

        /// <inheritdoc />
        public override bool IsDisposed => Context.IsDisposed;

        /// <inheritdoc />
        public override bool IsFaulted => Context.IsFaulted;

        /// <summary>
        /// Gets whether the context may be read: nothing staged in it and nothing left to rebuild
        /// (<see cref="Relations.EGraphContext.IsClean"/>). At the root after <see cref="CatchUpForSave"/>,
        /// <c>false</c> means that a merge function staged a write, which the engine's save refuses.
        /// </summary>
        public bool IsClean => Context.IsClean;

        /// <inheritdoc />
        public override void EnsureClean() => Context.EnsureClean();

        /// <summary>
        /// Brings the writable root up to date for a save, as the engine's save does before its copy
        /// (<see cref="Relations.EGraphContext.CatchUpForSave"/>): the writes staged at the root are merged and the
        /// root rebuilt, and a failure a merge records stays recorded, the runtime's record of it with the engine's,
        /// for the root's next engine call that takes a failure (<see cref="DropStaleFailure"/> keeps the runtime's).
        /// Counted as an engine call, as <see cref="Flush"/> is, since its merges run user delegates. The root's push
        /// calls it holding the root's guard alone, before it takes the graph's locks, so the save that follows finds
        /// nothing to merge.
        /// </summary>
        /// <exception cref="OverflowException">The clock or the ids ran out; nothing is saved, and the root is as a
        /// failed flush or rebuild leaves it.</exception>
        public void CatchUpForSave()
        {
            graph.EnterEngineCall();
            try
            {
                Context.CatchUpForSave();
            }
            finally
            {
                graph.ExitEngineCall();
            }
        }

        /// <summary>
        /// Drops the runtime's record of a failure before an engine call that may record one, unless the context holds
        /// a failure recorded and not taken: at the root, the e-graph's panic or the root database's failure, which
        /// the root's take reads (<see cref="Relations.EGraph.TryTakePanic"/>); in a child, its database's failure. A
        /// record with no failure held is stale, left by an engine call that an exception undid, which drops the
        /// failures it recorded, so it is dropped, and the call's own failure is reported with its own detail. With a
        /// failure held, as after a push's catch-up, which leaves one for the root's next call, the record stays as
        /// that failure's detail for the call that takes it (<see cref="Scope.FailWith"/>); with no record, the
        /// failure has no detail here, as egglog's illegal merge has none, and the runtime records that it has none
        /// (<see cref="ScopeRuntime.RecordNoDetail"/>), so that a failure the call records later, which the engine does
        /// not report since it keeps its first, does not pass for its detail. One volatile read, at the root a lock of
        /// the panic channel, and the runtime's lock.
        /// </summary>
        public void DropStaleFailure()
        {
            var held = Context.Context.Database.Failure is not null || (Context.IsRoot && graph.Engine.PanicChannel.HasValue);
            if (held)
                Runtime.RecordNoDetail();
            else
                Runtime.TakeFailure();
        }

        /// <inheritdoc />
        public override bool TryTakeRecordedFailure(out string message)
        {
            if (Context.Context.Database.Failure is null)
            {
                message = string.Empty;
                return false;
            }

            return Context.TakeFailure(out message);
        }

        /// <inheritdoc />
        public override LoweredRule[] PrepareRules(IReadOnlyList<CompiledRule> rules, bool semiNaive)
        {
            graph.FreeDeferred();
            var lowered = new LoweredRule[rules.Count];
            for (var i = 0; i < lowered.Length; i++)
            {
                var rule = rules[i];
                lowered[i] = rule.Variants.Get(graph, semiNaive && rule.Rule.IsNaive == false);
            }

            return lowered;
        }

        /// <inheritdoc />
        public override LoweredRule PrepareVariant(RuleVariants variants, uint[] writtenIdConstants, bool semiNaive)
        {
            graph.FreeDeferred();
            return variants.Get(graph, semiNaive);
        }

        /// <inheritdoc />
        public override EngineIteration RunRules(ReadOnlySpan<Relations.EGraphRuleId> rules)
        {
            graph.EnterEngineCall();
            try
            {
                var iteration = Context.RunRules(rules);
                return new EngineIteration(iteration.Changed, iteration.RebuildChanged, iteration.RuleSetReport, iteration.RebuildTime);
            }
            finally
            {
                graph.ExitEngineCall();
            }
        }

        /// <inheritdoc />
        public override bool TryGetProgress(Relations.EGraphRuleId rule, out Relations.RuleProgress progress) =>
            Context.TryOwn(rule, graph.Engine.GetRuleInfo(rule).Generation, out progress);


        /// <inheritdoc />
        public override void SetProgress(Relations.EGraphRuleId rule, Relations.RuleProgress progress) =>
            Context.SetProgress(rule, progress.AsInherited());

        /// <inheritdoc />
        public override uint FreshId() => Context.FreshId().Rep;

        /// <inheritdoc />
        public override void StageRow(Relations.FunctionId function, ReadOnlySpan<uint> row, bool subsume = false) =>
            Context.StageRow(function, MemoryMarshal.Cast<uint, Relations.Value>(row), subsume);

        /// <inheritdoc />
        public override void StageRemove(Relations.FunctionId function, ReadOnlySpan<uint> key) =>
            Context.StageRemove(function, MemoryMarshal.Cast<uint, Relations.Value>(key));

        /// <inheritdoc />
        public override void StageUnion(uint a, uint b) => Context.StageUnion(new Relations.Value(a), new Relations.Value(b));

        /// <inheritdoc />
        public override bool Flush()
        {
            graph.EnterEngineCall();
            try
            {
                var before = Context.Version;
                Context.FlushUpdates();
                return Context.Version != before;
            }
            finally
            {
                graph.ExitEngineCall();
            }
        }

        /// <inheritdoc />
        public override uint Find(uint id) => Context.Find(new Relations.Value(id)).Rep;

        /// <inheritdoc />
        public override bool CanonicalizeColumns(Span<uint> cells, int width, ReadOnlySpan<int> columns)
        {
            if (width == 0 || columns.IsEmpty || cells.IsEmpty)
                return false;

            var changed = false;
            for (var offset = 0; offset < cells.Length; offset += width)
            {
                foreach (var column in columns)
                {
                    ref var cell = ref cells[offset + column];
                    var canonical = Context.Find(new Relations.Value(cell)).Rep;
                    if (canonical != cell)
                    {
                        cell = canonical;
                        changed = true;
                    }
                }
            }

            return changed;
        }

        /// <inheritdoc />
        /// <remarks>
        /// The context canonicalizes the key's id cells; a class output is mapped through <see cref="Find"/>, which is
        /// the identity on a clean view's rows and keeps the result canonical in any case.
        /// </remarks>
        public override bool TryLookup(Relations.FunctionId function, ReadOnlySpan<uint> key, out uint output)
        {
            if (Context.TryLookup(function, MemoryMarshal.Cast<uint, Relations.Value>(key), out var value) == false)
            {
                output = 0;
                return false;
            }

            output = Canonical(function, value);
            return true;
        }

        /// <inheritdoc />
        public override bool TryLookup(Relations.FunctionId function, ReadOnlySpan<uint> key, out uint output, out bool subsumed)
        {
            if (Context.TryLookup(function, MemoryMarshal.Cast<uint, Relations.Value>(key), out var value, out subsumed) == false)
            {
                output = 0;
                return false;
            }

            output = Canonical(function, value);
            return true;
        }

        /// <summary>
        /// Gets a looked-up output's cell: a class, or a container of classes, through <see cref="Find"/>; a value as it
        /// is.
        /// </summary>
        uint Canonical(Relations.FunctionId function, Relations.Value value)
        {
            var columns = graph.TableOf(function).Columns;
            return columns[^1].InvolvesClasses ? Context.Find(value).Rep : value.Rep;
        }

        /// <inheritdoc />
        public override long TableSize(Relations.FunctionId function) => Context.TableSize(function);

        /// <inheritdoc />
        public override void ForEach(Relations.FunctionId function, Relations.FunctionRowCallback visit) => Context.ForEach(function, visit);

        /// <inheritdoc />
        /// <remarks>
        /// One iteration of the query's naive rule in the context: its collector stages nothing, so the merge
        /// changes nothing and <see cref="Version"/> stays.
        /// </remarks>
        public override void RunQuery(LoweredRule query)
        {
            graph.EnterEngineCall();
            try
            {
                Context.RunRules([query.Id]);
            }
            finally
            {
                graph.ExitEngineCall();
            }
        }

        /// <inheritdoc />
        public override Relations.Extractor CreateExtractor(Relations.ExtractionSchema schema, Relations.CostModel costs) =>
            Relations.Extractor.CreateOnDemand(schema, Context, costs);

        /// <inheritdoc />
        public override bool TryExtract(Relations.Extractor extractor, Relations.Sort sort, uint id, out Relations.ExtractedTerm? term) =>
            extractor.TryExtractTerm(sort, new Relations.Value(id), out term);

        /// <inheritdoc />
        public override IReadOnlyList<Relations.ExtractedTerm> ExtractVariants(Relations.Extractor extractor, Relations.Sort sort, uint id, int count) =>
            extractor.ExtractVariantTerms(sort, new Relations.Value(id), count);

        /// <inheritdoc />
        public override bool TryGetCost(Relations.Extractor extractor, Relations.Sort sort, uint id, out ulong cost) =>
            extractor.TryGetCost(sort, new Relations.Value(id), out cost);

        /// <inheritdoc />
        public override ContextEngineScope CreateChild(Relations.ContextOptions options) => new(graph, Context.CreateChild(options));

        /// <inheritdoc />
        public override void Freeze(IReadOnlyCollection<Relations.EGraphRuleId> planRules)
        {
            graph.EnterEngineCall();
            try
            {
                Context.Freeze(planRules);
            }
            finally
            {
                graph.ExitEngineCall();
            }
        }

        /// <inheritdoc />
        public override void Dispose() => Context.Dispose();

        /// <inheritdoc />
        public override string ToString() => Context.ToString();

    }

}
