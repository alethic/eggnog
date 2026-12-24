using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Xunit;

namespace Eggnog.Tests.Differential
{

    /// <summary>
    /// The rule layer's differential test: random programs run three ways, Eggnog semi-naive, Eggnog with every rule's
    /// naive twin (the internal <c>RunOptions.SemiNaive = false</c>), and the <see cref="ReferenceInterpreter"/>, and
    /// every command's observation must agree: after every run its report (iterations, stop reason, saturation, change)
    /// and every table's rows (<see cref="Scope.Rows(TableHandle)"/>, values decoded and classes named by
    /// <see cref="TermNamer"/>), after every host write the rows, after every push and pop the root's depth and the
    /// rows, and every query's answer. Programs push and pop levels at the root (<see cref="EGraph.Push"/>,
    /// <see cref="EGraph.Pop"/>) with rules, queries and handles defined inside them, so a pop must put back the
    /// database, rules and queries its push found, and every run after it must go on from them as the reference's
    /// does. 300 seeds by default; <c>EGGNOG_SEEDS</c> raises it. A failing program prints itself as C# source.
    /// </summary>
    /// <remarks>
    /// A deeper check sets <c>EGGNOG_SEEDS=5000</c>.
    /// </remarks>
    public sealed class RuleLayerDifferentialTests
    {

        /// <summary>
        /// The number of seeds without <c>EGGNOG_SEEDS</c>.
        /// </summary>
        const int DefaultSeeds = 300;

        /// <summary>
        /// A program whose tables hold more rows than this after a run stops there: what it did so far was compared.
        /// </summary>
        const long RowCap = 2500;

        readonly ITestOutputHelper output;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        public RuleLayerDifferentialTests(ITestOutputHelper output)
        {
            this.output = output;
        }

        /// <summary>
        /// Every seed's program observes the same in all three runs: semi-naive, naive and the reference, and between
        /// them the programs compare pops, which a program stopped at the row cap does not reach. At most three failing
        /// programs are reported.
        /// </summary>
        [Fact]
        public void EggnogAgreesWithItsNaiveTwinAndTheReference()
        {
            var seeds = Seeds();
            var failures = new List<string>();
            var pops = 0;
            for (var seed = 0; seed < seeds && failures.Count < 3; seed++)
                if (Run(seed, ref pops) is { } failure)
                    failures.Add(failure);

            output.WriteLine($"seeds 0..{seeds - 1}: {pops} pops compared");
            Assert.True(failures.Count == 0, string.Join("\n\n", failures));
            Assert.True(pops >= seeds / 4, $"too few pops compared: {pops}");
        }

        /// <summary>
        /// The generator produces every shape the comparison relies on: two to four relations, one or two constructors
        /// and lattice functions, one host-only table and five to twelve rules held at the end of each program; naive
        /// rules; rewrite, make and class-union heads; bodies of four atoms or more; lambda and non-lambda primitives,
        /// as terms and as filters; disequalities and class constants in bodies; saturate, repeat, sequence and until
        /// schedules; host unions and queries in every program; lets checked against constants in rules and queries;
        /// queries defined after the host made classes; a query asked after a union; and push levels (see
        /// <see cref="ThePushesAndPopsCoverEveryShapeUnderTest"/>).
        /// </summary>
        [Fact]
        public void TheGeneratedProgramsCoverEveryShapeUnderTest()
        {
            var programs = Enumerable.Range(0, DefaultSeeds).Select(RandomProgram.Generate).ToList();
            var rules = programs.SelectMany(p => p.Commands.Where(c => c.Kind == DiffCommandKind.DefineRule).Select(c => c.Rule!)).ToList();
            var schedules = programs.SelectMany(p => p.Commands.Where(c => c.Kind == DiffCommandKind.Run).Select(c => c.Schedule!)).SelectMany(Nodes).ToList();
            var bodyTerms = rules.SelectMany(r => r.Body).SelectMany(Terms).ToList();

            Assert.All(programs, p => Assert.InRange(p.Tables.Count(t => t.Kind == TableKind.Relation), 2, 4));
            Assert.All(programs, p => Assert.InRange(p.Tables.Count(t => t.Kind == TableKind.Constructor), 1, 2));
            Assert.All(programs, p => Assert.InRange(p.Tables.Count(t => t.Kind == TableKind.Function && t.Lattice != DiffLattice.None), 1, 2));
            Assert.All(programs, p => Assert.Single(p.Tables, t => t.HostOnly));
            Assert.All(programs, p => Assert.InRange(RulesAtTheEnd(p), 5, 12));
            Assert.Contains(rules, r => r.Naive);
            Assert.Contains(rules, r => r.Head.Any(h => h.Kind == DiffHeadKind.Rewrite));
            Assert.Contains(rules, r => r.Head.Any(h => h.Kind == DiffHeadKind.Make));
            Assert.Contains(rules, r => r.Head.Any(h => h.Kind == DiffHeadKind.Then && h.Fact!.Kind == DiffFactKind.Equal && h.Fact.Left!.Type == DiffType.Node));
            Assert.Contains(rules, r => r.Body.Count(f => f.Kind is DiffFactKind.Relation or DiffFactKind.Equal) >= 4);
            Assert.Contains(bodyTerms, t => t.Kind == DiffTermKind.Prim && t.Primitive!.IsLambda);
            Assert.Contains(bodyTerms, t => t.Kind == DiffTermKind.Prim && t.Primitive!.IsLambda == false);
            Assert.Contains(rules, r => r.Body.Any(f => f.Kind == DiffFactKind.Filter && f.Left!.Primitive!.IsLambda));
            Assert.Contains(rules, r => r.Body.Any(f => f.Kind == DiffFactKind.Filter && f.Left!.Primitive!.IsLambda == false));
            Assert.Contains(rules, r => r.Body.Any(f => f.Kind == DiffFactKind.NotEqual));
            Assert.Contains(bodyTerms, t => t.Kind == DiffTermKind.Const && t.Type == DiffType.Node);
            Assert.Contains(schedules, s => s.Kind == DiffScheduleKind.Saturate);
            Assert.Contains(schedules, s => s.Kind == DiffScheduleKind.Repeat);
            Assert.Contains(schedules, s => s.Kind == DiffScheduleKind.Sequence);
            Assert.Contains(schedules, s => s.Kind == DiffScheduleKind.Until);
            Assert.Contains(programs, p => p.Commands.Any(c => c.Kind == DiffCommandKind.Union));
            Assert.All(programs, p => Assert.Contains(p.Commands, c => c.Kind == DiffCommandKind.Query));

            // Lets checked against constants (p(args).Is(c)), in rules and in queries; and queries defined after the
            // host made classes, holding some, asked after a union.
            var lateQueries = programs.SelectMany(p => p.Commands.Where(c => c.Kind == DiffCommandKind.DefineQuery).Select(c => c.Rule!)).ToList();
            var queries = programs.SelectMany(p => p.Queries).Concat(lateQueries).ToList();
            Assert.Contains(rules, r => r.Body.Any(IsConstantCheck));
            Assert.Contains(queries, q => q.Body.Any(IsConstantCheck));
            Assert.Contains(lateQueries, q => q.Body.SelectMany(Terms).Any(t => t.Kind == DiffTermKind.Const && t.Type == DiffType.Node));
            Assert.Contains(programs, p => AskedAfterAUnion(p));
        }

        /// <summary>
        /// Whether a body fact is a computation checked against a constant.
        /// </summary>
        static bool IsConstantCheck(DiffFact fact) => fact.Kind == DiffFactKind.Equal
            && ((fact.Left!.Kind == DiffTermKind.Prim && fact.Right!.Kind == DiffTermKind.Const)
                || (fact.Right!.Kind == DiffTermKind.Prim && fact.Left!.Kind == DiffTermKind.Const));

        /// <summary>
        /// Whether a program asks a late query holding a class after a union that follows the query's definition, with
        /// no pop between them that takes either back.
        /// </summary>
        static bool AskedAfterAUnion(RandomProgram program)
        {
            var number = program.Queries.Count;
            var holding = new HashSet<int>();
            var unioned = new HashSet<int>();
            var saved = new Stack<(int Number, int[] Holding, int[] Unioned)>();
            foreach (var command in program.Commands)
            {
                switch (command.Kind)
                {
                    case DiffCommandKind.DefineQuery:
                        if (command.Rule!.Body.SelectMany(Terms).Any(t => t.Kind == DiffTermKind.Const && t.Type == DiffType.Node))
                            holding.Add(number);

                        number++;
                        break;
                    case DiffCommandKind.Union:
                        unioned.UnionWith(holding);
                        break;
                    case DiffCommandKind.Query when unioned.Contains(command.First):
                        return true;
                    case DiffCommandKind.Push:
                        for (var i = 0; i < command.First; i++)
                            saved.Push((number, holding.ToArray(), unioned.ToArray()));

                        break;
                    case DiffCommandKind.Pop when saved.Count > 0:
                    {
                        var level = saved.Peek();
                        for (var i = 0; i < command.First && saved.Count > 0; i++)
                            level = saved.Pop();

                        number = level.Number;
                        holding = new HashSet<int>(level.Holding);
                        unioned = new HashSet<int>(level.Unioned);
                        break;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// The pushes and pops cover every shape the comparison relies on: programs with no level; pushes of one level
        /// and of two; nested levels, never more than <see cref="ProgramGenerator.MaxDepth"/> deep; pops only while a
        /// level is open, of one level and of several, and of more than are open, which closes them and fails; every
        /// program closing its levels; inside a level, host writes and unions, a handle made, a rule defined and run
        /// there, and a query defined; a semi-naive rule defined before a push and first run inside the level, where
        /// the naive run lowers its twin, then run again after a pop that closes the level and keeps the rule, so that
        /// the pop must put back the lowered forms its push found; a query defined after a pop under the name of one
        /// the pop took back; and a host write after a pop, before a run, which semi-naive evaluation must see as new.
        /// </summary>
        [Fact]
        public void ThePushesAndPopsCoverEveryShapeUnderTest()
        {
            var programs = Enumerable.Range(0, DefaultSeeds).Select(RandomProgram.Generate).ToList();
            var commands = programs.SelectMany(p =>
            {
                var depths = Depths(p);
                return p.Commands.Select((c, i) => (Command: c, Depth: depths[i]));
            }).ToList();

            Assert.Contains(programs, p => p.Commands.All(c => c.Kind != DiffCommandKind.Push));
            Assert.Contains(commands, c => c.Command.Kind == DiffCommandKind.Push && c.Command.First == 1);
            Assert.Contains(commands, c => c.Command.Kind == DiffCommandKind.Push && c.Command.First == 2);
            Assert.Contains(commands, c => c.Depth >= 2);
            Assert.All(programs, p => Assert.InRange(Depths(p).Max(), 0, ProgramGenerator.MaxDepth));
            Assert.All(commands.Where(c => c.Command.Kind == DiffCommandKind.Pop), c => Assert.True(c.Depth > 0));
            Assert.Contains(commands, c => c.Command.Kind == DiffCommandKind.Pop && c.Command.First == 1);
            Assert.Contains(commands, c => c.Command.Kind == DiffCommandKind.Pop && c.Command.First > 1 && c.Command.First <= c.Depth);
            Assert.Contains(commands, c => c.Command.Kind == DiffCommandKind.Pop && c.Command.First > c.Depth);
            Assert.All(programs, p => Assert.Equal(0, Depths(p)[^1]));
            foreach (var kind in new[] { DiffCommandKind.Assume, DiffCommandKind.Union, DiffCommandKind.Make, DiffCommandKind.DefineQuery })
                Assert.Contains(commands, c => c.Command.Kind == kind && c.Depth > 0);

            Assert.Contains(programs, RunsARuleDefinedInsideALevel);
            Assert.Contains(programs, RunsARuleFirstInsideALevelAndAgainAfterItsPop);

            // A query's number, and so its name, is given out again only once a pop took back the query that had it.
            Assert.Contains(programs, p => p.Commands.Where(c => c.Kind == DiffCommandKind.DefineQuery).GroupBy(c => c.Rule!.Name).Any(g => g.Count() > 1));
            Assert.Contains(programs, WritesAfterAPopBeforeARun);
        }

        /// <summary>
        /// The number of levels a program holds open as each command starts, and, last, at its end.
        /// </summary>
        static int[] Depths(RandomProgram program)
        {
            var depths = new int[program.Commands.Count + 1];
            for (var i = 0; i < program.Commands.Count; i++)
            {
                var command = program.Commands[i];
                depths[i + 1] = command.Kind switch
                {
                    DiffCommandKind.Push => depths[i] + command.First,
                    DiffCommandKind.Pop => Math.Max(0, depths[i] - command.First),
                    _ => depths[i],
                };
            }

            return depths;
        }

        /// <summary>
        /// The number of rules a program holds at its end: those it defined that no pop took back.
        /// </summary>
        static int RulesAtTheEnd(RandomProgram program)
        {
            var held = 0;
            var saved = new Stack<int>();
            foreach (var command in program.Commands)
            {
                switch (command.Kind)
                {
                    case DiffCommandKind.DefineRule:
                        held++;
                        break;
                    case DiffCommandKind.Push:
                        for (var i = 0; i < command.First; i++)
                            saved.Push(held);

                        break;
                    case DiffCommandKind.Pop:
                        for (var i = 0; i < command.First && saved.Count > 0; i++)
                            held = saved.Pop();

                        break;
                }
            }

            return held;
        }

        /// <summary>
        /// Whether a program defines a rule inside a level and runs a schedule before that level's pop.
        /// </summary>
        static bool RunsARuleDefinedInsideALevel(RandomProgram program)
        {
            var depths = Depths(program);
            for (var i = 0; i < program.Commands.Count; i++)
            {
                if (program.Commands[i].Kind != DiffCommandKind.DefineRule || depths[i] == 0)
                    continue;

                for (var j = i + 1; j < program.Commands.Count && depths[j] >= depths[i]; j++)
                    if (program.Commands[j].Kind == DiffCommandKind.Run)
                        return true;
            }

            return false;
        }

        /// <summary>
        /// Whether a program defines a semi-naive rule, first runs it inside a level pushed since, where the naive run
        /// lowers the rule's twin, and runs it again after a pop that closes that level and keeps the rule: that pop
        /// must put back the variants its push found, without the twin, so that the next naive run lowers it anew.
        /// </summary>
        static bool RunsARuleFirstInsideALevelAndAgainAfterItsPop(RandomProgram program)
        {
            var depths = Depths(program);
            for (var i = 0; i < program.Commands.Count; i++)
            {
                if (program.Commands[i] is not { Kind: DiffCommandKind.DefineRule, Rule: { Naive: false } rule })
                    continue;

                // The rule stays while the program holds the level it was defined in: firstRun is the depth at the
                // first run of its ruleset, and closed whether a pop has closed that run's level since.
                var firstRun = -1;
                var closed = false;
                for (var j = i + 1; j < program.Commands.Count && depths[j] >= depths[i]; j++)
                {
                    var command = program.Commands[j];
                    var runs = command.Kind == DiffCommandKind.Run
                        && Nodes(command.Schedule!).Any(n => n.Rulesets.Contains(rule.Ruleset));
                    if (firstRun < 0 && runs)
                    {
                        if (depths[j] == depths[i])
                            break;

                        firstRun = depths[j];
                    }
                    else if (firstRun >= 0 && closed == false)
                        closed = command.Kind == DiffCommandKind.Pop && depths[j + 1] < firstRun;
                    else if (closed && runs)
                        return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether a program writes facts after a pop, with no push between, and then runs.
        /// </summary>
        static bool WritesAfterAPopBeforeARun(RandomProgram program)
        {
            var popped = false;
            var written = false;
            foreach (var command in program.Commands)
            {
                switch (command.Kind)
                {
                    case DiffCommandKind.Pop:
                        popped = true;
                        written = false;
                        break;
                    case DiffCommandKind.Push:
                        popped = false;
                        written = false;
                        break;
                    case DiffCommandKind.Assume when popped:
                        written = true;
                        break;
                    case DiffCommandKind.Run when written:
                        return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Pushes and pops come from a stream of their own: a program that draws none is the program its seed gives
        /// without levels, and one that draws some is that program up to its first push, so the shapes the seeds gave
        /// with no level stay.
        /// </summary>
        [Fact]
        public void AProgramWithoutPushesIsTheProgramItsSeedGivesWithoutLevels()
        {
            var unchanged = 0;
            for (var seed = 0; seed < DefaultSeeds; seed++)
            {
                var program = RandomProgram.Generate(seed);
                var without = RandomProgram.GenerateWithoutLevels(seed);
                var first = program.Commands.FindIndex(c => c.Kind == DiffCommandKind.Push);
                if (first < 0)
                {
                    Assert.Equal(without.ToString(), program.ToString());
                    unchanged++;
                }
                else
                {
                    Assert.Equal(Prefix(without, first).ToString(), Prefix(program, first).ToString());
                }
            }

            Assert.InRange(unchanged, 1, DefaultSeeds - 1);
        }

        /// <summary>
        /// A program's first <paramref name="count"/> commands, with its tables, rulesets and first queries.
        /// </summary>
        static RandomProgram Prefix(RandomProgram program, int count) =>
            new(program.Seed, program.Tables, program.Rulesets, program.Queries, program.Commands.Take(count).ToList());

        /// <summary>
        /// A program prints itself as C# source, starting with its seed, and the same seed prints the same source. A
        /// program with levels prints its pushes and pops, and after a pop that takes back handles, forgets them, as
        /// the driver does, so a later handle names the class the driver's does.
        /// </summary>
        [Fact]
        public void AProgramPrintsItselfAsCSharp()
        {
            var program = RandomProgram.Generate(7);
            var source = program.ToString();
            Assert.StartsWith("// Random program, seed 7\nvar graph = new EGraph();\n", source);
            Assert.Contains(".DefineRule(\"rule0\", r =>", source);
            Assert.Contains("root.Run(Schedule.", source);
            Assert.Equal(source, RandomProgram.Generate(7).ToString());

            var levelled = Enumerable.Range(0, DefaultSeeds).Select(RandomProgram.Generate)
                .First(p => p.Commands.Any(c => c.Kind == DiffCommandKind.Push) && p.Commands.Any(c => c.Kind == DiffCommandKind.Make && Depths(p)[p.Commands.IndexOf(c)] > 0))
                .ToString();
            Assert.Contains("graph.Push(", levelled);
            Assert.Contains("graph.Pop(", levelled);
            Assert.Contains("handles.RemoveRange(", levelled);
        }

        /// <summary>
        /// Runs one seed's program three ways; the failure's description, or <c>null</c>.
        /// </summary>
        /// <param name="seed">The seed.</param>
        /// <param name="pops">Counts the pops whose observations agreed.</param>
        /// <returns>The failure, or <c>null</c>.</returns>
        internal static string? Run(int seed, ref int pops)
        {
            var program = RandomProgram.Generate(seed);
            var step = -1;
            try
            {
                var semiNaive = new EggnogDriver(program, true);
                var naive = new EggnogDriver(program, false);
                var reference = new ReferenceInterpreter(program);
                for (step = 0; step < program.Commands.Count; step++)
                {
                    var command = program.Commands[step];
                    var expected = reference.Execute(command);
                    var actual = semiNaive.Execute(command);
                    var twin = naive.Execute(command);
                    if (actual != expected)
                        return Describe(program, step, "semi-naive", expected, actual);

                    if (twin != expected)
                        return Describe(program, step, "naive", expected, twin);

                    if (command.Kind == DiffCommandKind.Pop)
                        pops++;

                    if (command.Kind == DiffCommandKind.Run && reference.TotalRows > RowCap)
                        break;
                }

                return null;
            }
            catch (Exception exception)
            {
                return $"Seed {seed} threw at command {step}: {exception}\n{program}";
            }
        }

        /// <summary>
        /// Describes a difference: the seed, the command, the first differing line, both observations and the program.
        /// </summary>
        static string Describe(RandomProgram program, int step, string mode, string expected, string actual)
        {
            var expectedLines = expected.Split('\n');
            var actualLines = actual.Split('\n');
            var first = 0;
            while (first < expectedLines.Length && first < actualLines.Length && expectedLines[first] == actualLines[first])
                first++;

            return $"Seed {program.Seed}, command {step} ({program.Commands[step].Kind}), Eggnog {mode} differs from the reference at line {first}:\n"
                + $"  reference: {(first < expectedLines.Length ? expectedLines[first] : "<end>")}\n"
                + $"  eggnog:    {(first < actualLines.Length ? actualLines[first] : "<end>")}\n"
                + $"Reference observation:\n{expected}\nEggnog observation:\n{actual}\nProgram:\n{program}";
        }

        /// <summary>
        /// The number of seeds: <c>EGGNOG_SEEDS</c>, or <see cref="DefaultSeeds"/>.
        /// </summary>
        static int Seeds() =>
            int.TryParse(Environment.GetEnvironmentVariable("EGGNOG_SEEDS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seeds) && seeds > 0
                ? seeds
                : DefaultSeeds;

        /// <summary>
        /// Every node of a schedule.
        /// </summary>
        static IEnumerable<DiffSchedule> Nodes(DiffSchedule schedule) => schedule.Steps.SelectMany(Nodes).Prepend(schedule);

        /// <summary>
        /// Every term of a fact, nested ones included.
        /// </summary>
        static IEnumerable<DiffTerm> Terms(DiffFact fact)
        {
            var roots = fact.Arguments.Concat(new[] { fact.Left, fact.Right }.Where(t => t is not null).Select(t => t!));
            return roots.SelectMany(Flatten);
        }

        /// <summary>
        /// A term and its subterms.
        /// </summary>
        static IEnumerable<DiffTerm> Flatten(DiffTerm term) => term.Arguments.SelectMany(Flatten).Prepend(term);

    }

}
