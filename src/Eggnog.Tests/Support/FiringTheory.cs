using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Eggnog.Tests.Support
{

    /// <summary>
    /// Tables for rules that count how often they fire: relations over numbers and over classes, constructors, a
    /// function <c>f</c>, and a function <c>count</c> whose merge adds, so that a head with <c>(set (count x) 1)</c>
    /// counts its firings for <c>x</c>.
    /// </summary>
    internal sealed class FiringTheory
    {

        /// <summary>
        /// Defines the tables in a new graph.
        /// </summary>
        public FiringTheory()
        {
            Graph = new EGraph();
            Graph.DefineSort<Node>("Math");
            Num = Graph.DefineConstructor<long, Node>("Num");
            Add = Graph.DefineConstructor<Node, Node, Node>("Add");
            Mul = Graph.DefineConstructor<Node, Node, Node>("Mul");
            Wrap = Graph.DefineConstructor<Node, Node>("F");
            Foo = Graph.DefineRelation<Node>("Foo");
            Bar = Graph.DefineRelation<Node>("Bar");
            Seen = Graph.DefineRelation<Node>("Seen");
            R = Graph.DefineRelation<long>("R");
            S = Graph.DefineRelation<long>("S");
            P = Graph.DefineRelation<long, long>("P");
            Nil = Graph.DefineRelation("Nil");
            F = Graph.DefineFunction<long, long>("f");
            Count = Graph.DefineFunction<long, long>("count", FunctionMerge.Of<long>("+", static (a, b) => a + b));
            Rules = Graph.DefineRuleset("rules");
        }

        /// <summary>Gets the graph.</summary>
        public EGraph Graph { get; }

        /// <summary>Gets the root.</summary>
        public Scope Root => Graph.Root;

        /// <summary>Gets <c>(Num n)</c>.</summary>
        public Constructor<long, Node> Num { get; }

        /// <summary>Gets <c>(Add a b)</c>.</summary>
        public Constructor<Node, Node, Node> Add { get; }

        /// <summary>Gets <c>(Mul a b)</c>.</summary>
        public Constructor<Node, Node, Node> Mul { get; }

        /// <summary>Gets <c>(F a)</c>.</summary>
        public Constructor<Node, Node> Wrap { get; }

        /// <summary>Gets the relation <c>Foo</c> over classes.</summary>
        public Relation<Node> Foo { get; }

        /// <summary>Gets the relation <c>Bar</c> over classes.</summary>
        public Relation<Node> Bar { get; }

        /// <summary>Gets the relation <c>Seen</c> over classes, for heads.</summary>
        public Relation<Node> Seen { get; }

        /// <summary>Gets the relation <c>R</c> over numbers.</summary>
        public Relation<long> R { get; }

        /// <summary>Gets the relation <c>S</c> over numbers.</summary>
        public Relation<long> S { get; }

        /// <summary>Gets the relation <c>P</c> over two numbers.</summary>
        public Relation<long, long> P { get; }

        /// <summary>Gets the relation <c>Nil</c> of no argument.</summary>
        public Relation Nil { get; }

        /// <summary>Gets the function <c>f</c>.</summary>
        public Function<long, long> F { get; }

        /// <summary>Gets the function <c>count</c>, whose merge adds.</summary>
        public Function<long, long> Count { get; }

        /// <summary>Gets the ruleset of the rule that is counted.</summary>
        public Ruleset Rules { get; }

        /// <summary>
        /// Runs one rule plain in one graph, and in another for a step of a scheduler that fires every match.
        /// </summary>
        /// <param name="define">Adds the facts and defines the rule.</param>
        /// <param name="look">Looks at the matches offered; <c>null</c> for nothing.</param>
        /// <returns>How often the rule fired in each.</returns>
        public static MatchCounts Run(Action<FiringTheory> define, Action<RuleMatches>? look = null)
        {
            var plain = new FiringTheory();
            define(plain);
            plain.Root.Run(plain.Rules);

            var stepped = new FiringTheory();
            define(stepped);
            var (columns, offered) = (0, 0);
            var scheduler = stepped.Graph.AddScheduler(new DelegateScheduler((_, matches) =>
            {
                (columns, offered) = (matches.TupleLength, matches.Count);
                look?.Invoke(matches);
                matches.ChooseAll();
                return true;
            }));
            try
            {
                stepped.Root.Run(Schedule.RunWith(scheduler, stepped.Rules));
            }
            catch (ArgumentException e) when (e.Message.Contains("cannot be scheduled", StringComparison.Ordinal))
            {
                return new MatchCounts(plain.Fired(), 0, 0, null);
            }

            return new MatchCounts(plain.Fired(), columns, offered, stepped.Fired());
        }

        /// <summary>
        /// Defines the rule <c>(rule (body) ((set (count x) 1)))</c>, its variables <c>x</c>, <c>y</c>, <c>z</c> and
        /// <c>w</c> numbers and the others classes.
        /// </summary>
        /// <param name="body">The body as egglog's program text.</param>
        public void DefineRule(string body) => Rules.DefineRule("rule", rule =>
        {
            var numbers = new Dictionary<string, Term<long>>();
            var classes = new Dictionary<string, Term<Node>>();
            var facts = BodyNode.Read(body);
            foreach (var name in facts.SelectMany(fact => fact.Atoms()).Distinct())
            {
                if (name is "x" or "y" or "z" or "w")
                    numbers.Add(name, rule.Var<long>(name));
                else if (name is "a" or "b" or "c" or "d" or "e" or "g")
                    classes.Add(name, rule.Var<Node>(name));
            }

            Term<long> Number(BodyNode node)
            {
                if (node.Atom is { } atom)
                    return numbers.TryGetValue(atom, out var variable) ? variable : long.Parse(atom, CultureInfo.InvariantCulture);

                return node.Items[0].Atom == "f" ? F.Of(Number(node.Items[1])) : Int64Primitives.Add.Of(Number(node.Items[1]), Number(node.Items[2]));
            }

            Term<Node> Class(BodyNode node) => node.Atom is { } atom ? classes[atom] : Add.Of(Class(node.Items[1]), Class(node.Items[2]));

            foreach (var fact in facts)
            {
                var items = fact.Items;
                rule.When(items[0].Atom switch
                {
                    "R" => R.Of(Number(items[1])),
                    "S" => S.Of(Number(items[1])),
                    "Foo" => Foo.Of(Class(items[1])),
                    "Bar" => Bar.Of(Class(items[1])),
                    "Add" => Fact.Exists(Class(fact)),
                    "=" when items[1].Atom is { } left && classes.TryGetValue(left, out var variable) => variable.Is(Class(items[2])),
                    "=" => Number(items[1]).Is(Number(items[2])),
                    var other => throw new ArgumentException($"A body has no '{other}'.", nameof(body)),
                });
            }

            rule.Then(Count.Of(numbers["x"]).Is(1L));
        });

        /// <summary>
        /// Gets how often the rule fired: what <c>count</c> added up, over every <c>x</c>.
        /// </summary>
        /// <returns>The sum.</returns>
        public long Fired() => Root.Rows(Count).Sum(row => (long)row.Output!);

    }

}
