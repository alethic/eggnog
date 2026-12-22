using System;
using System.Collections.Generic;

namespace Eggnog
{

    /// <summary>
    /// The engine variants of one compiled rule or query: the semi-naive variant (or the naive one for a naive program)
    /// and, on demand, the naive twin of a semi-naive program, which differential tests use.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each variant is lowered once, with the class constants as written: the engine runs every Id constant in its
    /// canonical form in the running context, and uses a watermark only with the constants it was stored with, so a
    /// variant never changes once lowered.
    /// </para>
    /// <para>
    /// Thread-safe: a lock-free read of the cached variant, then a double check under a per-rule lock. Lowering registers
    /// engine definitions, which the bridge publishes copy-on-write, so no engine lock is needed.
    /// </para>
    /// <para>
    /// Variants made inside a push level (<see cref="Level"/>) are inert once that level is popped: <see cref="Free"/>
    /// frees nothing and <see cref="Get"/> throws, since the engine ids they name may have been given out again, to
    /// other rules. Their owner is refused before it reaches them (<see cref="PoppedHandles"/>).
    /// </para>
    /// </remarks>
    internal sealed class RuleVariants
    {

        readonly object sync = new();
        readonly RuleProgram program;
        readonly Rule? rule;
        readonly string description;
        readonly bool naive;
        volatile LoweredRule? semiNaiveVariant;
        volatile LoweredRule? naiveVariant;

        /// <summary>
        /// Initializes a new instance; nothing is lowered yet.
        /// </summary>
        /// <param name="program">The program.</param>
        /// <param name="rule">The rule; <c>null</c> for a query.</param>
        /// <param name="description">The base description, unique in the graph; the naive twin of a semi-naive program
        /// appends <c>/naive</c>.</param>
        /// <param name="naive">Whether the program is naive: its default variant is the naive one.</param>
        /// <param name="level">The root's innermost open push level (<see cref="Scope.CurrentLevel"/>).</param>
        public RuleVariants(RuleProgram program, Rule? rule, string description, bool naive, PushLevel? level)
        {
            this.program = program;
            this.rule = rule;
            this.description = description;
            this.naive = naive;
            Level = level;
        }

        /// <summary>
        /// Gets the base description.
        /// </summary>
        public string Description => description;

        /// <summary>
        /// Gets the push level the variants were made in: the root's innermost open level when their rule, query or
        /// scheduled form was compiled (<see cref="Scope.CurrentLevel"/>); <c>null</c> when the root held none.
        /// </summary>
        public PushLevel? Level { get; }

        /// <summary>
        /// Gets every variant lowered and not freed.
        /// </summary>
        public IEnumerable<LoweredRule> All
        {
            get
            {
                if (semiNaiveVariant is { } semi)
                    yield return semi;

                if (naiveVariant is { } twin)
                    yield return twin;
            }
        }

        /// <summary>
        /// Gets the default variant (semi-naive, or naive for a naive program), for the list of rules a freeze plans;
        /// <c>null</c> before it exists or once the variants are freed.
        /// </summary>
        public LoweredRule? Default => naive ? naiveVariant : semiNaiveVariant;

        /// <summary>
        /// Gets the variant for the mode, lowering it with the written class constants the first time. O(1) once
        /// lowered: a test of the level, then one volatile read.
        /// </summary>
        /// <param name="graph">The graph.</param>
        /// <param name="semiNaive">Whether the semi-naive variant is wanted; a naive program has none.</param>
        /// <returns>The variant.</returns>
        /// <exception cref="InvalidOperationException">The variants were made inside a push level that has been
        /// popped.</exception>
        public LoweredRule Get(EGraph graph, bool semiNaive)
        {
            if (IsPopped)
                throw new InvalidOperationException($"The engine variants of '{description}' were made inside a push level that has been popped.");

            if (naive)
                semiNaive = false;

            var current = semiNaive ? semiNaiveVariant : naiveVariant;
            if (current is not null)
                return current;

            lock (sync)
            {
                current = semiNaive ? semiNaiveVariant : naiveVariant;
                if (current is not null)
                    return current;

                var name = description;
                if (semiNaive == false && naive == false)
                    name += "/naive";

                var lowered = RuleLowering.Lower(graph, program, rule, semiNaive, program.WrittenIdConstants, name);
                if (semiNaive)
                    semiNaiveVariant = lowered;
                else
                    naiveVariant = lowered;

                return lowered;
            }
        }

        /// <summary>
        /// Frees every variant: <c>FreeRule</c>, then <c>FreeExternalFunction</c> of its owned call sites. The caller
        /// guarantees that no engine call is using them. Idempotent: the variants are cleared under the lock, so a
        /// second call frees nothing. Variants made inside a push level that has been popped free nothing: the ids they
        /// name may be other rules' now.
        /// </summary>
        /// <param name="graph">The graph.</param>
        public void Free(EGraph graph)
        {
            if (IsPopped)
                return;

            lock (sync)
            {
                if (semiNaiveVariant is { } semi)
                    FreeVariant(graph, semi);

                if (naiveVariant is { } twin)
                    FreeVariant(graph, twin);

                semiNaiveVariant = null;
                naiveVariant = null;
            }
        }

        /// <summary>
        /// Adds the lowered variants to a push's frame, both read under the lock, so the pair is one state of the
        /// variants. Called for the variants of every owner the frame holds (<see cref="EGraph.CaptureLowering"/>).
        /// </summary>
        /// <param name="frame">The frame being built.</param>
        public void CaptureForms(RootFrame frame)
        {
            lock (sync)
                frame.Forms.Add((this, semiNaiveVariant, naiveVariant));
        }

        /// <summary>
        /// Puts back the variants a push's frame captured (<see cref="CaptureForms"/>), for its pop, under the lock: a
        /// variant freed inside the level comes back with the engine's rule table, and one first lowered inside it, a
        /// naive twin say, is forgotten, as the engine's restore forgets its rule.
        /// </summary>
        /// <param name="semiNaive">The semi-naive variant the frame captured, or <c>null</c>.</param>
        /// <param name="naive">The naive variant the frame captured, or <c>null</c>.</param>
        public void RestoreForms(LoweredRule? semiNaive, LoweredRule? naive)
        {
            lock (sync)
            {
                semiNaiveVariant = semiNaive;
                naiveVariant = naive;
            }
        }

        /// <summary>
        /// Gets whether the variants were made inside a push level that has been popped.
        /// </summary>
        bool IsPopped => Level is { IsPopped: true };

        /// <summary>
        /// Frees one variant: its engine rule, its owned call sites, and its entry of the graph's lowering log
        /// (<see cref="EGraph.VariantsByDescription"/>), removed by key and value, so that a later variant lowered
        /// under the same description keeps its entry.
        /// </summary>
        static void FreeVariant(EGraph graph, LoweredRule variant)
        {
            graph.Engine.FreeRule(variant.Id);
            foreach (var function in variant.Owned)
                graph.Engine.FreeExternalFunction(function);

            graph.VariantsByDescription.TryRemove(new KeyValuePair<string, LoweredRule>(variant.Description, variant));
        }

    }

}
