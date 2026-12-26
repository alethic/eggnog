using System;
using System.Globalization;

namespace Eggnog.Tests.Support
{

    /// <summary>
    /// A program of one rule that makes one call, for the tests of what a rule's body and head may do to the tables:
    /// for each <c>go(x)</c> the rule calls a primitive of one of egglog's four kinds, by name or through a function
    /// value, or applies the function value of a function or a constructor, and writes what the call gives.
    /// <c>go</c> holds 7 and <c>dbl</c> maps 7 to 14. The functions have lattices, so that a child may write them.
    /// </summary>
    internal sealed class OneCallProgram
    {

        static readonly Type[] Long = [typeof(long)];

        readonly Relation<long> go;
        readonly Function<long, long> numbers;
        readonly Function<long, Node> terms;

        /// <summary>
        /// Builds the program in a new graph.
        /// </summary>
        /// <param name="call">What the rule calls with <c>x</c>: the primitive <c>pure-p</c>, <c>read-p</c>,
        /// <c>write-p</c> or <c>full-p</c>; or, after a <c>$</c>, the function value of one of them, of the function
        /// <c>dbl</c> or of the constructor <c>Num</c>.</param>
        /// <param name="naive">Whether the rule is naive.</param>
        /// <param name="inBody">Whether the call is in the rule's body rather than its head.</param>
        public OneCallProgram(string call, bool naive, bool inBody)
        {
            Graph = new EGraph();
            Graph.DefineSort<Node>("Math");
            var num = Graph.DefineConstructor<long, Node>("Num");
            go = Graph.DefineRelation<long>("go");
            Called = Graph.DefineRelation<long>("called");
            Dbl = Graph.DefineFunction<long, long>("dbl", ValueLattice.Max<long>());
            numbers = Graph.DefineFunction<long, long>("out", ValueLattice.Max<long>());
            terms = Graph.DefineFunction<long, Node>("term");
            Graph.Values.RegisterFn<long, long>();
            Graph.Values.RegisterFn<long, Node>();
            Rules = Graph.DefineRuleset("rules");
            Graph.Root.Assume(go.Of(7L), Dbl.Of(7L).Is(14L));
            switch (call)
            {
                case "$Num":
                    Define(terms, Apply(Primitives.UnstableFn<long, Node>(num)), naive, inBody);
                    break;
                case "$dbl":
                    Define(numbers, Apply(Primitives.UnstableFn<long, long>(Dbl)), naive, inBody);
                    break;
                default:
                    var primitive = PrimitiveNamed(call.TrimStart('$'));
                    Define(numbers, call[0] == '$' ? Apply(Primitives.UnstableFn<long, long>(primitive)) : (_, x) => primitive.Of(x), naive, inBody);
                    break;
            }

            Step = Schedule.RunWith(Graph.AddScheduler(Scheduler), Rules);
        }

        /// <summary>
        /// Gets the graph.
        /// </summary>
        public EGraph Graph { get; }

        /// <summary>
        /// Gets the function <c>dbl</c>, which <c>read-p</c> and <c>full-p</c> read.
        /// </summary>
        public Function<long, long> Dbl { get; }

        /// <summary>
        /// Gets the relation of the arguments <c>write-p</c> and <c>full-p</c> were called with, which they write.
        /// </summary>
        public Relation<long> Called { get; }

        /// <summary>
        /// Gets the ruleset of the one rule.
        /// </summary>
        public Ruleset Rules { get; }

        /// <summary>
        /// Gets the scheduler of <see cref="Step"/>, which fires every match and always asks for new ones.
        /// </summary>
        public FirstNScheduler Scheduler { get; } = new(10);

        /// <summary>
        /// Gets a step of the ruleset under the scheduler.
        /// </summary>
        public Schedule Step { get; }

        /// <summary>
        /// Gets what the rule wrote for 7 in <paramref name="scope"/>, as egglog writes it: a number or a term.
        /// </summary>
        /// <param name="scope">The scope.</param>
        /// <returns>What the call gave, or <c>nothing</c>.</returns>
        public string Result(Scope scope) =>
            scope.TryGet(numbers.Of(7L), out var number) ? number.ToString(CultureInfo.InvariantCulture)
            : scope.TryGet(terms.Of(7L), out var term) ? scope.Extract(term).ToString()
            : "nothing";

        /// <summary>
        /// Gets a primitive of one of egglog's four kinds: <c>pure-p</c> adds 1000, <c>read-p</c> looks <c>dbl</c> up,
        /// <c>write-p</c> writes <c>called</c> and adds 2000, and <c>full-p</c> looks <c>dbl</c> up and writes
        /// <c>called</c>.
        /// </summary>
        PrimitiveN<long> PrimitiveNamed(string name) => name switch
        {
            "pure-p" => Primitive.Create<long>(name, Long, args => (long)args[0] + 1000),
            "read-p" => Primitive.CreateRead(name, Long, (ITableReader tables, ReadOnlySpan<object> args, out long result) => tables.TryLookup(Dbl, args, out result)),
            "write-p" => Primitive.CreateWrite(name, Long, (ITableWriter tables, ReadOnlySpan<object> args, out long result) =>
            {
                tables.Insert(Called, args[0]);
                result = (long)args[0] + 2000;
                return true;
            }),
            "full-p" => Primitive.CreateFull(name, Long, (ITables tables, ReadOnlySpan<object> args, out long result) =>
            {
                tables.Insert(Called, args[0]);
                return tables.TryLookup(Dbl, args, out result);
            }),
            _ => throw new ArgumentException($"No primitive '{name}'.", nameof(name)),
        };

        /// <summary>
        /// Gets the application of a function value to <c>x</c>. The value is the row of a table that the rule's body
        /// matches, as it matches the table of a value that egglog's <c>let</c> binds to a global.
        /// </summary>
        Func<RuleBuilder, Var<long>, Term<TOut>> Apply<TOut>(PrimitiveN<UnstableFn<long, TOut>> value)
            where TOut : notnull
        {
            var global = Graph.DefineFunction<UnstableFn<long, TOut>>("f");
            Graph.Root.Assume(global.Of().Is(value.Of()));
            return (rule, x) =>
            {
                var f = rule.Var<UnstableFn<long, TOut>>("f");
                rule.When(f.Is(global.Of()));
                return Primitives.UnstableApp<long, TOut>().Of(f, x);
            };
        }

        /// <summary>
        /// Defines the rule, whose call's result goes to <paramref name="output"/>.
        /// </summary>
        void Define<TOut>(Function<long, TOut> output, Func<RuleBuilder, Var<long>, Term<TOut>> call, bool naive, bool inBody)
            where TOut : notnull =>
            Rules.DefineRule("r", rule =>
            {
                var x = rule.Var<long>("x");
                if (naive)
                    rule.Naive();

                rule.When(go.Of(x));
                var made = call(rule, x);
                if (inBody)
                {
                    var y = rule.Var<TOut>("y");
                    rule.When(y.Is(made));
                    rule.Then(output.Of(x).Is(y));
                }
                else
                {
                    rule.Then(output.Of(x).Is(made));
                }
            });

    }

}
