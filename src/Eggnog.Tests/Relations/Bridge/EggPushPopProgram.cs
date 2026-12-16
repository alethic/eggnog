using System;
using System.Collections.Generic;
using System.IO;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// An egglog program translated by hand into <see cref="EGraph"/> and <see cref="EGraphContext"/> calls, for
    /// <see cref="EggPushPopTests"/> and <see cref="EggPushPopWebDemoTests"/>. Eggnog has no <c>.egg</c> reader
    /// (programs use the C# API only); this keeps the translations short and close to the source.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every command runs at the root of one writable e-graph, <see cref="EGraph"/>, for the program's life, and is
    /// recorded, in order, in the program's log: a definition (<see cref="Constructor"/>, <see cref="Relation"/>,
    /// <see cref="Function"/>, <see cref="Primitive"/>, <see cref="ContainerType{TContainer}"/>, <see cref="Rule"/>), a
    /// write (<see cref="Term"/>, <see cref="Container{TContainer}"/>, <see cref="Set"/>, <see cref="Fact"/>,
    /// <see cref="Union"/>, <see cref="VecUnion"/>) or one iteration of a <see cref="Run"/>. Reads are not commands and
    /// are not recorded. <c>(push)</c> (<see cref="Push"/>) saves the root (<see cref="EGraph.SaveRoot"/>) and marks
    /// the log's length, and commands go on at the same root, as egglog's go on in the e-graph its push copied.
    /// <c>(pop)</c> (<see cref="Pop"/>) restores the root to the innermost save (<see cref="EGraph.RestoreRoot"/>), as
    /// egglog's pop puts back the copy its push saved (src/lib.rs:704-728), and drops the commands recorded after the
    /// mark. Ids rewind with it, so the first id minted after the pop is the first one minted in the push, and what the
    /// push defined (functions, relations, rules, primitives, container types) is gone, as it is from egglog's copy; a
    /// value, id or handle taken before the push names after the pop what it named before.
    /// </para>
    /// <para>
    /// Each pop is checked against an oracle: the log, replayed into a fresh e-graph. The replay asserts, command by
    /// command, that each command returns what it returned when it first ran; the pop then asserts that the restored
    /// root has exactly the replay's functions, rows, union count, id counter and clock (<see cref="Describe"/>).
    /// Replays rely on serial e-graphs (<see cref="ParallelHeuristics.Serial"/>): a serial e-graph runs
    /// deterministically, so a replayed command returns what it returned when it first ran, and every id made before a
    /// push that a test holds across its pop (a <see cref="FunctionId"/>, an <see cref="EGraphRuleId"/>, an
    /// <see cref="ExternalFunctionId"/>, the <see cref="Value"/> of a class or a container) names the same thing in the
    /// fresh e-graph. Replays also rely on these programs' runs after a restore meeting their matches as runs with no
    /// save do: a command after an earlier pop that met one of the layout differences of a restored root (decisions
    /// row 24) could fail the check without a defect. The delegates a command takes (a rule's body, a primitive) run
    /// again at each replay, in the fresh e-graph and not in <see cref="EGraph"/>, so they reach an e-graph only
    /// through their arguments, take from this program only its sorts and values (<see cref="Unit"/>,
    /// <see cref="Int"/>, <see cref="Str"/>), which name the same in both e-graphs, and capture nothing that changes
    /// after the command, such as a <c>for</c> loop's variable.
    /// </para>
    /// <para>
    /// A command that throws is not recorded, and what it wrote before it threw is in no log, so the log does not
    /// rebuild the root: the program is tainted, and each push keeps the taint with its mark. A pop restores the root
    /// all the same, as egglog pops after an error, and puts the taint back to its push's, since the restore takes back
    /// what the level's commands wrote: a failure inside a level taints the program only until the level's pop. The
    /// oracle of a pop runs only when the program was not tainted at its push, and the root's invariants are checked
    /// before the restore only when the program is not tainted, since a merge that threw can leave the root unclean.
    /// </para>
    /// <para>
    /// Interned base values are not rewound: egglog's copies share their intern tables
    /// (<see cref="BaseValues.Clone"/>), as the root shares them with its save, so a string interned in a push keeps
    /// its value after the pop. <see cref="Int"/> and <see cref="Str"/> intern in <see cref="EGraph"/>. Each e-graph
    /// registers egglog's i64, unit and String sorts, in that order, and the oracle's fresh one interns the values
    /// <see cref="EGraph"/> interned, in their order, before the replay, so a value names the same in both.
    /// </para>
    /// <para>
    /// Commands map as follows. A top-level term is <see cref="EGraphContext.AddTerm"/>; a top-level <c>set</c> or fact
    /// stages its row and flushes (<see cref="EGraphContext.FlushUpdates"/>), and a top-level <c>union</c> stages the
    /// union (<see cref="EGraphContext.StageUnion"/>) and flushes; <c>print-size</c> is
    /// <see cref="EGraphContext.TableSize"/>, and a <c>check</c> of terms looks each term up without inserting it
    /// (<see cref="TryTerm"/>), as egglog's check queries them. <c>(run n :until facts)</c> is <see cref="Run"/>, which
    /// follows egglog's <c>run_schedule</c> (src/lib.rs:965-1046): up to n iterations, each preceded by the
    /// <c>until</c> check, stopping after an iteration whose rule application changed nothing.
    /// </para>
    /// <para>
    /// A global <c>(let $x (C))</c> of a nullary constructor stays a C# variable: egglog keeps it in a nullary function
    /// <c>$x</c>, which <c>print-size</c> does not list, and a rule that mentions <c>$x</c> matches <c>C()</c> instead,
    /// which binds the same class.
    /// </para>
    /// </remarks>
    sealed class EggPushPopProgram
    {

        readonly List<Action<EGraph>> log = new();

        /// <summary>
        /// The open levels, innermost last: each push's save of the root, the log's length at the push, and the taint
        /// at the push.
        /// </summary>
        readonly List<(RootSnapshot Snapshot, int Mark, bool Tainted)> levels = new();

        /// <summary>
        /// Whether a command is running, first or in a replay: a command that ran another would record it twice.
        /// </summary>
        bool running;

        /// <summary>
        /// Whether a command threw, so that the log does not rebuild the root: set by a command that throws, kept by
        /// each push with its mark, and put back by its pop.
        /// </summary>
        bool tainted;

        /// <summary>
        /// Initializes an empty program over a serial e-graph: golden tests run serially, since serial runs are
        /// deterministic, which the replay at a pop relies on too.
        /// </summary>
        public EggPushPopProgram()
        {
            EGraph = new EGraph(ParallelHeuristics.Serial);
            var (i64, unit, text) = RegisterSorts(EGraph, null);
            I64 = i64;
            UnitType = unit;
            StringType = text;
            Unit = EGraph.BaseValues.Get<UnitCodec, ValueTuple>(default);
        }

        /// <summary>
        /// Gets the e-graph commands run in, the same for the program's life: a pop restores its root in place.
        /// </summary>
        public EGraph EGraph { get; }

        public ColumnTy I64 { get; }

        public ColumnTy UnitType { get; }

        public ColumnTy StringType { get; }

        public Value Unit { get; }

        /// <summary>
        /// Gets the context commands run in: the root of <see cref="EGraph"/>.
        /// </summary>
        public EGraphContext Current => EGraph.Root;

        /// <summary>
        /// Gets the number of pushes not yet popped.
        /// </summary>
        public int Depth => levels.Count;

        /// <summary>
        /// <c>(push)</c>: saves the root and marks the log, and commands go on at the same root.
        /// </summary>
        public void Push()
        {
            Assert.False(running, "a command pushed");
            levels.Add((EGraph.SaveRoot(), log.Count, tainted));
        }

        /// <summary>
        /// <c>(pop)</c>: restores the root to the innermost push's save, drops the commands recorded since its mark,
        /// puts the taint back to the push's, and checks the restored root against the replay of the log
        /// (<see cref="CompareWithReplay"/>) unless the program was tainted at the push. The root's invariants are
        /// checked after the restore, and before it unless the program is tainted.
        /// </summary>
        public void Pop()
        {
            Assert.True(levels.Count > 0, "pop without push");
            Assert.False(running, "a command popped");

            // The checker refuses a root that is not clean, as a merge that threw before its rebuild can leave it.
            if (tainted == false)
                Current.CheckInvariants();

            var (snapshot, mark, taintedAtPush) = levels[^1];
            EGraph.RestoreRoot(snapshot);
            levels.RemoveAt(levels.Count - 1);
            Current.CheckInvariants();
            log.RemoveRange(mark, log.Count - mark);
            tainted = taintedAtPush;
            if (tainted == false)
                CompareWithReplay();
        }

        /// <summary>
        /// <c>(constructor name (keys...) Sort)</c>, or a <c>datatype</c> variant: fresh-id default, union-id merge.
        /// </summary>
        public FunctionId Constructor(string name, params ColumnTy[] keys)
        {
            return Function(new FunctionConfig
            {
                Schema = [.. keys, ColumnTy.Id],
                Default = DefaultVal.FreshId,
                Merge = MergeFn.UnionId,
                Name = name,
            });
        }

        /// <summary>
        /// <c>(relation name (keys...))</c>: a unit output with a constant default and an assert-eq merge, as egglog
        /// lowers relations.
        /// </summary>
        public FunctionId Relation(string name, params ColumnTy[] keys)
        {
            return Function(new FunctionConfig
            {
                Schema = [.. keys, UnitType],
                Default = DefaultVal.Const(Unit),
                Merge = MergeFn.AssertEq,
                Name = name,
            });
        }

        /// <summary>
        /// <c>(function name (keys...) Out ...)</c>, declared as <paramref name="config"/> says; each replay declares
        /// it from the same instance.
        /// </summary>
        public FunctionId Function(FunctionConfig config) => Record(egraph => egraph.AddTable(config));

        /// <summary>
        /// Registers an external function from a lambda over raw cells that returns <c>null</c> to produce nothing.
        /// </summary>
        public ExternalFunctionId Primitive(Func<ExecutionState, uint[], uint?> body)
        {
            return Record(egraph => BridgeTestUtil.Register(egraph, body));
        }

        /// <summary>
        /// Registers the container type <typeparamref name="TContainer"/> as one whose containers hold e-class ids: a
        /// <c>sort</c> of containers of an eq sort, such as <c>(sort VX (Vec X))</c>.
        /// </summary>
        public ContainerTypeId ContainerType<TContainer>()
            where TContainer : struct, IContainerValue<TContainer>
        {
            return Record(egraph => egraph.RegisterContainerType<TContainer>());
        }

        /// <summary>
        /// A top-level container term, such as <c>(vec-of (a))</c>: interns <paramref name="container"/> at the root
        /// and returns its id.
        /// </summary>
        public Value Container<TContainer>(TContainer container)
            where TContainer : struct, IContainerValue<TContainer>
        {
            return Record(egraph => egraph.GetContainerValue(container));
        }

        /// <summary>
        /// A rule, a <c>rewrite</c> or one direction of a <c>birewrite</c>: <paramref name="body"/> writes the query
        /// and the actions into a fresh semi-naive builder named <paramref name="name"/>, and the rule is built. The
        /// body runs again at each replay.
        /// </summary>
        public EGraphRuleId Rule(string name, Action<EGraphRuleBuilder> body)
        {
            return Record(egraph =>
            {
                var rb = egraph.NewRule(name, true);
                body(rb);
                return rb.Build();
            });
        }

        /// <summary>
        /// Boxes an i64. One that does not box inline is interned, and interned values outlive a pop, so this is not a
        /// command.
        /// </summary>
        public Value Int(long value) => EGraph.BaseValues.Get<Int64Codec, long>(value);

        /// <summary>
        /// Interns a string. Interned values outlive a pop, so this is not a command.
        /// </summary>
        public Value Str(string value) => EGraph.BaseValues.Get<StringCodec, string>(value);

        /// <summary>
        /// A top-level term (or <c>let</c>): inserts it at the root and returns its canonical id.
        /// </summary>
        public Value Term(FunctionId function, params Value[] keys)
        {
            Value[] key = [.. keys];
            return Record(egraph => egraph.Root.AddTerm(function, key));
        }

        /// <summary>
        /// A top-level <c>(set (function keys...) output)</c>, <paramref name="row"/> being the keys and the output:
        /// stages the row and flushes.
        /// </summary>
        public void Set(FunctionId function, params Value[] row)
        {
            Value[] cells = [.. row];
            Record(egraph =>
            {
                egraph.Root.StageRow(function, cells);
                egraph.Root.FlushUpdates();
            });
        }

        /// <summary>
        /// A top-level relation fact: <see cref="Set"/> of the keys and the unit output.
        /// </summary>
        public void Fact(FunctionId relation, params Value[] keys) => Set(relation, [.. keys, Unit]);

        /// <summary>
        /// A top-level <c>(union a b)</c>: stages the union and flushes, which rebuilds.
        /// </summary>
        public void Union(Value a, Value b)
        {
            Record(egraph =>
            {
                egraph.Root.StageUnion(a, b);
                egraph.Root.FlushUpdates();
            });
        }

        /// <summary>
        /// A top-level <c>(vec-union x y)</c>, egglog's write primitive run as a global action (its
        /// <c>WritePrim::apply</c>, src/sort/vec.rs:315-339): reads both vectors through the root's container view
        /// and, when their lengths agree, unions their elements pair by pair through the e-graph's union action on the
        /// root's execution state; then flushes, which rebuilds, as egglog's command does.
        /// </summary>
        /// <returns>Whether there is a result: <c>false</c> for two lengths, or an id that names no vector, as egglog's
        /// <c>None</c>; nothing is unioned then.</returns>
        public bool VecUnion(Value x, Value y)
        {
            return Record(egraph =>
            {
                var union = egraph.ActionRegistry.UnionAction;
                var found = egraph.Root.WithExecutionState(state =>
                {
                    if (state.Containers.TryGetContainer<VecContainer>(x.Rep, out var left) == false
                        || state.Containers.TryGetContainer<VecContainer>(y.Rep, out var right) == false
                        || left.Length != right.Length)
                        return false;

                    for (var i = 0; i < left.Length; i++)
                        union.Union(state, left.Values[i], right.Values[i]);

                    return true;
                });
                egraph.Root.FlushUpdates();
                return found;
            });
        }

        /// <summary>
        /// Looks a term up at the root without inserting it: <c>null</c> when an argument is missing or no row has the
        /// key. What a <c>check</c> of a term matches.
        /// </summary>
        public Value? TryTerm(FunctionId function, params Value?[] keys)
        {
            var key = new Value[keys.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                if (keys[i] is not { } k)
                    return null;

                key[i] = k;
            }

            return Current.TryLookup(function, key, out var value) ? Current.Find(value) : null;
        }

        /// <summary>
        /// <c>(check (= a b))</c> over looked-up terms: both exist and are equal at the root.
        /// </summary>
        public bool Equal(Value? a, Value? b) => a is { } x && b is { } y && Current.Find(x) == Current.Find(y);

        /// <summary>
        /// <c>(run limit :until facts)</c> on <paramref name="rules"/> (egglog's whole default ruleset) at the root:
        /// before each iteration the <paramref name="until"/> facts are checked and end the run when they hold; an
        /// iteration whose rule application changed nothing ends it too (egglog's <c>can_stop</c>, which is
        /// <c>!changed</c> of the iteration report, egglog-reports/src/lib.rs:248-249). Each iteration is a command,
        /// and the checks are reads. Returns the iterations run.
        /// </summary>
        public int Run(EGraphRuleId[] rules, int limit, Func<bool>? until = null)
        {
            EGraphRuleId[] ruleset = [.. rules];
            var iterations = 0;
            for (var i = 0; i < limit; i++)
            {
                if (until is not null && until())
                    break;

                var changed = Record(egraph => egraph.Root.RunRules(ruleset).Changed);
                iterations++;
                if (changed == false)
                    break;
            }

            return iterations;
        }

        /// <summary>
        /// <c>(print-size f)</c> at the root.
        /// </summary>
        public int Size(FunctionId function) => Current.TableSize(function);

        /// <summary>
        /// Runs <paramref name="command"/> in <see cref="EGraph"/> and records it, so that each replay runs it again in
        /// the replay's e-graph and asserts that it returns what it returned now.
        /// </summary>
        T Record<T>(Func<EGraph, T> command)
        {
            var result = Execute(() => command(EGraph));
            log.Add(egraph => Assert.Equal(result, command(egraph)));
            return result;
        }

        /// <summary>
        /// Runs <paramref name="command"/> in <see cref="EGraph"/> and records it, so that each replay runs it again in
        /// the replay's e-graph.
        /// </summary>
        void Record(Action<EGraph> command)
        {
            Execute(() =>
            {
                command(EGraph);
                return true;
            });
            log.Add(command);
        }

        /// <summary>
        /// Runs a command for the first time; one that throws taints the program.
        /// </summary>
        T Execute<T>(Func<T> command)
        {
            Assert.False(running, "a command ran another command");
            running = true;
            try
            {
                return command();
            }
            catch
            {
                tainted = true;
                throw;
            }
            finally
            {
                running = false;
            }
        }

        /// <summary>
        /// The oracle of a pop: replays the log into a fresh serial e-graph, which asserts command by command that each
        /// returns what it returned when it first ran, and asserts that the root of <see cref="EGraph"/> is what the
        /// replay built (<see cref="Describe"/>).
        /// </summary>
        void CompareWithReplay()
        {
            var replay = new EGraph(ParallelHeuristics.Serial);
            Assert.Equal((I64, UnitType, StringType), RegisterSorts(replay, EGraph));
            running = true;
            try
            {
                foreach (var command in log)
                    command(replay);
            }
            finally
            {
                running = false;
            }

            replay.Root.CheckInvariants();
            Assert.Equal(Describe(replay), Describe(EGraph));
        }

        /// <summary>
        /// Describes what the oracle compares: the functions with each one's size, the union count, the id counter and
        /// the clock, then every row of every function, timestamps included (<see cref="EGraph.DumpDebugInfo"/>).
        /// </summary>
        static string Describe(EGraph egraph)
        {
            var text = new StringWriter();
            text.WriteLine($"functions {egraph.FunctionCount}");
            for (var f = 0; f < egraph.FunctionCount; f++)
            {
                var function = new FunctionId(f);
                text.WriteLine($"{function} {egraph.GetFunctionName(function)}: {egraph.TableSize(function)} rows");
            }

            text.WriteLine($"unions {egraph.UnionCount}");
            text.WriteLine($"next id {egraph.Database.ReadCounter(egraph.IdCounter)}");
            text.WriteLine($"clock {egraph.NextTimestamp}");
            egraph.DumpDebugInfo(text);
            return text.ToString();
        }

        /// <summary>
        /// Registers egglog's i64, unit and String sorts in <paramref name="egraph"/>, in that order, and interns there
        /// the values <paramref name="from"/> interned of each, in their order; returns the three column types.
        /// </summary>
        static (ColumnTy, ColumnTy, ColumnTy) RegisterSorts(EGraph egraph, EGraph? from)
        {
            var sorts = (
                ColumnTy.Base(egraph.BaseValues.RegisterType<Int64Codec, long>()),
                ColumnTy.Base(egraph.BaseValues.RegisterType<UnitCodec, ValueTuple>()),
                ColumnTy.Base(egraph.BaseValues.RegisterType<StringCodec, string>()));

            // Unit values never intern.
            if (from is not null)
            {
                InternAgain<Int64Codec, long>(from, egraph);
                InternAgain<StringCodec, string>(from, egraph);
            }

            return sorts;
        }

        /// <summary>
        /// Interns in <paramref name="to"/>, which has interned no value of the base sort, the values of the sort that
        /// <paramref name="from"/> interned, in their order, so that each gets the same <see cref="Value"/> in both.
        /// </summary>
        static void InternAgain<TCodec, T>(EGraph from, EGraph to)
            where TCodec : struct, IBaseValueCodec<T>
            where T : notnull, IEquatable<T>
        {
            var interned = from.BaseValues.GetTable<TCodec, T>().Table;
            for (var i = 0; i < interned.Count; i++)
                to.BaseValues.Get<TCodec, T>(interned.Get((uint)i));

            Assert.Equal(interned.Count, to.BaseValues.GetTable<TCodec, T>().Table.Count);
        }

    }

}
