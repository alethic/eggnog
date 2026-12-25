using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;

namespace Eggnog
{

    /// <summary>
    /// A named set of rules that schedules run together (<see cref="Schedule.Run(ReadOnlySpan{Ruleset})"/>). Made by
    /// <see cref="EGraph.DefineRuleset(string)"/>.
    /// </summary>
    public sealed class Ruleset
    {

        CompiledRule[] compiled = Array.Empty<CompiledRule>();
        Rule[] rules = Array.Empty<Rule>();
        ReadOnlyCollection<Rule> rulesView = Array.AsReadOnly(Array.Empty<Rule>());

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="graph">The graph.</param>
        /// <param name="name">The name, unique among the graph's rulesets.</param>
        internal Ruleset(EGraph graph, string name)
        {
            Graph = graph;
            Name = name;
        }

        /// <summary>
        /// Gets the graph the ruleset belongs to.
        /// </summary>
        public EGraph Graph { get; }

        /// <summary>
        /// Gets the name.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets the global rules, in definition order (a snapshot).
        /// </summary>
        public IReadOnlyList<Rule> Rules => Volatile.Read(ref rulesView);

        /// <summary>
        /// Defines a global rule, compiled immediately. Any thread, any time: the rule takes part from the next iteration of
        /// every run.
        /// </summary>
        /// <remarks>
        /// The name is looked up once the rule is compiled, as in egglog, so a rule refused for a taken one leaves its
        /// constants interned and nothing else. A rule whose whole head is one callback
        /// (<see cref="RuleBuilder.ThenCall"/>, <see cref="RuleBuilder.ThenCallFull"/>) may share its name with other
        /// rules of the ruleset, since egglog's <c>rust_rule</c> gives each such rule a fresh one; but a scheduler
        /// cannot step a ruleset in which two rules share a name (<see cref="Schedule.RunWith"/>).
        /// </remarks>
        /// <param name="name">The rule's name, unique among the ruleset's global rules and those local to the root. A
        /// scheduler knows the rule by it, and rendering, statistics and messages show it.</param>
        /// <param name="define">Collects the rule: When/Where make the body, Then/Make/Rewrite the head.</param>
        /// <returns>The rule.</returns>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or taken.</exception>
        /// <exception cref="RuleDefinitionException">The rule is not valid; nothing is registered.</exception>
        /// <exception cref="InvalidOperationException">Called from a primitive, lattice, filter or cost function.</exception>
        public Rule DefineRule(string name, Action<RuleBuilder> define)
        {
            EngineCallMarker.ThrowIfActive();
            NameRules.ValidateName(name, nameof(name));
            ArgumentNullException.ThrowIfNull(define);
            var builder = new RuleBuilder(Graph, name);
            try
            {
                define(builder);
            }
            finally
            {
                builder.Close();
            }

            lock (Graph.DefinitionLock)
            {
                var rule = RuleCompiler.Compile(Graph, builder.Draft, this, null);
                Graph.Root.RefuseTakenNames(this, nameof(name), rule);
                Add(rule);
                return rule.Rule;
            }
        }

        /// <summary>
        /// Defines egglog's <c>birewrite</c> as two global rules, as egglog desugars it: <c>{name}=&gt;</c> rewrites the
        /// left side to the right, and <c>{name}&lt;=</c> the right side to the left
        /// (<see cref="RuleBuilder.Rewrite{TSort}(Term{TSort}, Term{TSort})"/>), each under the same conditions. Both are
        /// compiled before either is registered.
        /// </summary>
        /// <typeparam name="TSort">The sort of both sides.</typeparam>
        /// <param name="name">The name the two rules' names start with.</param>
        /// <param name="define">Called once for each rule with its builder: declares the variables, adds the conditions
        /// (When and Where) and returns the two sides, each of which must be a pattern.</param>
        /// <returns>The two rules.</returns>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty, or one of the two rules' names is
        /// taken, as for <see cref="DefineRule"/>; neither rule is registered.</exception>
        /// <exception cref="RuleDefinitionException">A rule is not valid; nothing is registered.</exception>
        /// <exception cref="InvalidOperationException">As for <see cref="DefineRule"/>.</exception>
        public (Rule Forward, Rule Backward) DefineBiRewrite<TSort>(string name, Func<RuleBuilder, (Term<TSort> Left, Term<TSort> Right)> define)
            where TSort : struct, ISort<TSort>
        {
            EngineCallMarker.ThrowIfActive();
            NameRules.ValidateName(name, nameof(name));
            ArgumentNullException.ThrowIfNull(define);
            var (forward, backward) = BiRewrite.Draft(Graph, name, define);
            lock (Graph.DefinitionLock)
            {
                var (first, second) = BiRewrite.Compile(Graph, forward, backward, this, null);
                Graph.Root.RefuseTakenNames(this, nameof(name), first, second);
                Add(first, second);
                return (first.Rule, second.Rule);
            }
        }

        /// <summary>
        /// Gets a schedule of one iteration of this ruleset: <see cref="Schedule.Run(ReadOnlySpan{Ruleset})"/>.
        /// </summary>
        /// <param name="ruleset">The ruleset.</param>
        public static implicit operator Schedule(Ruleset ruleset) => Schedule.Run(ruleset);

        /// <summary>
        /// Gets the name.
        /// </summary>
        /// <returns>The name.</returns>
        public override string ToString() => Name;

        /// <summary>
        /// Gets the compiled global rules, in definition order (a snapshot read without locks).
        /// </summary>
        internal CompiledRule[] Compiled => Volatile.Read(ref compiled);

        /// <summary>
        /// Appends compiled rules in one copy-on-write publication, so that a run sees all of them or none. Called under
        /// the definition lock.
        /// </summary>
        /// <param name="added">The rules.</param>
        internal void Add(params CompiledRule[] added)
        {
            var nextCompiled = new CompiledRule[compiled.Length + added.Length];
            compiled.CopyTo(nextCompiled, 0);
            added.CopyTo(nextCompiled, compiled.Length);
            var nextRules = new Rule[rules.Length + added.Length];
            rules.CopyTo(nextRules, 0);
            for (var i = 0; i < added.Length; i++)
                nextRules[rules.Length + i] = added[i].Rule;

            rules = nextRules;
            Volatile.Write(ref compiled, nextCompiled);
            Volatile.Write(ref rulesView, Array.AsReadOnly(nextRules));
        }

    }

}
