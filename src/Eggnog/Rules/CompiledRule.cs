namespace Eggnog
{

    /// <summary>
    /// A compiled rule: its program and its engine variants.
    /// </summary>
    internal sealed class CompiledRule
    {

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="rule">The public rule.</param>
        /// <param name="program">The program.</param>
        /// <param name="variants">The engine variants.</param>
        /// <param name="serial">The graph-unique serial number.</param>
        public CompiledRule(Rule rule, RuleProgram program, RuleVariants variants, int serial)
        {
            Rule = rule;
            Program = program;
            Variants = variants;
            Serial = serial;
        }

        /// <summary>
        /// Gets the public rule.
        /// </summary>
        public Rule Rule { get; }

        /// <summary>
        /// Gets the program.
        /// </summary>
        public RuleProgram Program { get; }

        /// <summary>
        /// Gets the engine variants.
        /// </summary>
        public RuleVariants Variants { get; }

        /// <summary>
        /// Gets the graph-unique serial number, higher than that of any rule defined before: for descriptions, and for
        /// telling whether a global rule was defined before a child was made.
        /// </summary>
        public int Serial { get; }

        /// <summary>
        /// Gets whether the rule's whole head is one callback (<see cref="RuleBuilder.ThenCall"/>,
        /// <see cref="RuleBuilder.ThenCallFull"/>), as the head of the rule egglog's <c>rust_rule</c> or
        /// <c>rust_rule_full</c> makes is one call. They give each such rule a fresh name (src/prelude.rs:496, 598), so
        /// its name here is a label, which other rules of its ruleset may have too.
        /// </summary>
        public bool IsCallback => Rule.Draft.Head is [{ Kind: HeadItemKind.Callback }];

        /// <inheritdoc />
        public override string ToString() => Rule.Name + "#" + Serial;

    }

}
