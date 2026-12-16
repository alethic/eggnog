using System;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// The push/pop harness of the translated egglog programs (<see cref="EggPushPopProgram"/>): a pop restores the
    /// root its push saved, as egglog's pop puts back the copy its push saved, so ids rewind, what the push defined is
    /// gone, and interned base values stay, as egglog's copies share their intern tables. Each pop is checked against a
    /// replay of the program's log, which fails a pop whose replay returns something else or builds another root; a pop
    /// after a command that threw restores the root, and skips the replay only when its push came after a failure that
    /// no pop has undone; and a command that runs another fails.
    /// </summary>
    public class EggPushPopProgramTests
    {

        /// <summary>
        /// Declares <c>(function weight (i64) i64 :no-merge)</c>: a second value for a key is a conflict, which a flush
        /// records and then throws, after its epoch, as a <see cref="PanicException"/>.
        /// </summary>
        static FunctionId Weight(EggPushPopProgram p)
        {
            return p.Function(new FunctionConfig
            {
                Schema = [p.I64, p.I64],
                Default = DefaultVal.Fail,
                Merge = MergeFn.AssertEq,
                Name = "weight",
            });
        }

        /// <summary>
        /// A pop rewinds the ids its push took: a function, a primitive, a rule and a term made after the pop get the
        /// ids those made in the push got. The ids held across the pop name what they named: a function, a class, and a
        /// rule that calls a primitive, which still runs.
        /// </summary>
        [Fact]
        public void APopRewindsIds()
        {
            var p = new EggPushPopProgram();
            var num = p.Constructor("Num", p.I64);
            var seen = p.Relation("Seen", p.I64);
            var two = p.Term(num, p.Int(2));
            var identity = p.Primitive(static (_, args) => args[0]);
            var unit = RuleEntry.Const(p.Unit, p.UnitType);
            var copy = p.Rule("copy", rb =>
            {
                var (n, c, m) = (rb.NewVar(p.I64), rb.NewVar(ColumnTy.Id), rb.NewVar(p.I64));
                rb.QueryTable(num, [n, c], false);
                rb.QueryPrim(identity, [n, m], p.I64);
                rb.Set(seen, [m, unit]);
            });

            p.Push();
            var function = p.Constructor("InPush");
            var primitive = p.Primitive(static (_, args) => args[0]);
            var rule = p.Rule("in-push", rb => rb.QueryTable(num, [rb.NewVar(p.I64), rb.NewVar(ColumnTy.Id)], false));
            var three = p.Term(num, p.Int(3));
            p.Pop();

            Assert.Equal(function, p.Constructor("AfterPop"));
            Assert.Equal(primitive, p.Primitive(static (_, args) => args[0]));
            Assert.Equal(rule, p.Rule("after-pop", rb => rb.QueryTable(num, [rb.NewVar(p.I64), rb.NewVar(ColumnTy.Id)], false)));
            Assert.Equal(three, p.Term(num, p.Int(4)));
            Assert.Null(p.TryTerm(num, p.Int(3)));

            Assert.Equal("Num", p.EGraph.GetFunctionName(num));
            Assert.Equal(two, p.TryTerm(num, p.Int(2)));
            Assert.Equal("copy", p.EGraph.GetRuleInfo(copy).Description);
            Assert.Equal(1, p.Run([copy], 1));
            Assert.True(p.Current.ContainsKey(seen, [p.Int(2)]));
            Assert.True(p.Current.ContainsKey(seen, [p.Int(4)]));
            Assert.Equal(2, p.Size(seen));
        }

        /// <summary>
        /// A function and a rule defined in a push are gone after the pop: their ids name nothing the e-graph has, as
        /// egglog's pop drops what its push defined, and a function of the same name is a new, empty one.
        /// </summary>
        [Fact]
        public void APopDropsWhatThePushDefined()
        {
            var p = new EggPushPopProgram();
            var kept = p.Constructor("Kept");
            p.Term(kept);

            p.Push();
            var dropped = p.Relation("Dropped", p.I64);
            p.Fact(dropped, p.Int(1));
            var rule = p.Rule("dropped", rb => rb.QueryTable(dropped, [rb.NewVar(p.I64), rb.NewVar(p.UnitType)], false));
            Assert.Equal(1, p.Size(dropped));
            p.Pop();

            Assert.Equal(1, p.EGraph.FunctionCount);
            Assert.Throws<ArgumentException>(() => p.Size(dropped));
            Assert.Throws<ArgumentException>(() => p.EGraph.GetRuleInfo(rule));
            Assert.Equal(1, p.Size(kept));

            var again = p.Relation("Dropped", p.I64);
            Assert.Equal(dropped, again);
            Assert.Equal(0, p.Size(again));
        }

        /// <summary>
        /// Base values interned in a push keep their values after the pop, as egglog's copies share their intern
        /// tables, and a value interned after the pop takes none of their ids.
        /// </summary>
        [Fact]
        public void InternedValuesOutliveAPop()
        {
            var p = new EggPushPopProgram();
            var before = p.Str("before");

            p.Push();
            var inPush = p.Str("in push");
            var negative = p.Int(-1);
            p.Pop();

            Assert.Equal("in push", p.EGraph.BaseValues.Unwrap<StringCodec, string>(inPush));
            Assert.Equal(-1L, p.EGraph.BaseValues.Unwrap<Int64Codec, long>(negative));
            Assert.Equal(before, p.Str("before"));
            Assert.Equal(inPush, p.Str("in push"));
            Assert.NotEqual(inPush, p.Str("after the pop"));
        }

        /// <summary>
        /// A pop replays each command and asserts that it returns what it returned when it first ran. Here a primitive
        /// reads a flag that the test clears after the run, which a translated program's primitive must not do, so the
        /// replayed run matches nothing and changes nothing, and the pop fails.
        /// </summary>
        [Fact]
        public void APopFailsWhenAReplayedCommandReturnsSomethingElse()
        {
            var p = new EggPushPopProgram();
            var num = p.Constructor("Num", p.I64);
            var seen = p.Relation("Seen", p.I64);
            p.Term(num, p.Int(1));
            var answer = true;
            var maybe = p.Primitive((_, args) => answer ? args[0] : null);
            var unit = RuleEntry.Const(p.Unit, p.UnitType);
            var rule = p.Rule("maybe", rb =>
            {
                var (n, c, m) = (rb.NewVar(p.I64), rb.NewVar(ColumnTy.Id), rb.NewVar(p.I64));
                rb.QueryTable(num, [n, c], false);
                rb.QueryPrim(maybe, [n, m], p.I64);
                rb.Set(seen, [m, unit]);
            });
            Assert.Equal(1, p.Run([rule], 1));
            Assert.Equal(1, p.Size(seen));

            answer = false;
            p.Push();
            Assert.Throws<Xunit.Sdk.EqualException>(p.Pop);
        }

        /// <summary>
        /// A pop compares the restored root with the replay of the log: a row written at the root before the push
        /// without a command, so that no log holds it, survives the restore, and the replay lacks it, so the pop fails.
        /// </summary>
        [Fact]
        public void TheOracleDetectsARestoreThatDiffers()
        {
            var p = new EggPushPopProgram();
            var num = p.Constructor("Num", p.I64);
            p.Term(num, p.Int(1));
            var unlogged = p.Current.AddTerm(num, [p.Int(2)]);

            p.Push();
            p.Term(num, p.Int(3));
            Assert.Throws<Xunit.Sdk.EqualException>(p.Pop);

            Assert.Equal(0, p.Depth);
            Assert.Equal(2, p.Size(num));
            Assert.Equal(unlogged, p.TryTerm(num, p.Int(2)));
            Assert.Null(p.TryTerm(num, p.Int(3)));
        }

        /// <summary>
        /// A pop after a command that threw inside its level restores the root its push saved, as egglog pops after an
        /// error. Here a union's rebuild throws in a merge, which leaves the root unclean, so the pop does not check
        /// the root before the restore; it puts back the root from before the union, and its oracle runs, since no
        /// command had failed before the push.
        /// </summary>
        [Fact]
        public void APopAfterAFailedCommandInsideTheLevelRestores()
        {
            var p = new EggPushPopProgram();
            var num = p.Constructor("Num", p.I64);
            var fail = p.Primitive(static (_, _) => throw new InvalidOperationException("merge failed"));
            var weight = p.Function(new FunctionConfig
            {
                Schema = [ColumnTy.Id, p.I64],
                Default = DefaultVal.Fail,
                Merge = MergeFn.Primitive(fail, MergeFn.Old, MergeFn.New),
                Name = "weight",
            });
            var one = p.Term(num, p.Int(1));
            var two = p.Term(num, p.Int(2));
            p.Set(weight, one, p.Int(10));
            p.Set(weight, two, p.Int(20));

            p.Push();
            p.Term(num, p.Int(3));
            Assert.Contains("merge failed", Assert.Throws<InvalidOperationException>(() => p.Union(one, two)).Message);
            Assert.False(p.Current.IsClean);
            p.Pop();

            Assert.True(p.Current.IsClean);
            Assert.False(p.Equal(one, two));
            Assert.Null(p.TryTerm(num, p.Int(3)));
            Assert.Equal(2, p.Size(num));
            Assert.Equal(2, p.Size(weight));
            p.Current.CheckInvariants();
        }

        /// <summary>
        /// A pop after a command that threw inside its level runs its oracle, since the program was not tainted at its
        /// push: here a row written at the root before the push without a command, so that no log holds it, survives
        /// the restore, which takes back the epoch the failed flush took, and the replay lacks it, so the pop fails.
        /// </summary>
        [Fact]
        public void APopAfterAFailedCommandInsideTheLevelRunsItsOracle()
        {
            var p = new EggPushPopProgram();
            var weight = Weight(p);
            p.Set(weight, p.Int(1), p.Int(10));
            p.Current.StageRow(weight, [p.Int(2), p.Int(30)]);
            p.Current.FlushUpdates();
            var clock = p.EGraph.NextTimestamp;

            p.Push();
            Assert.Throws<PanicException>(() => p.Set(weight, p.Int(1), p.Int(20)));
            Assert.Throws<Xunit.Sdk.EqualException>(p.Pop);

            Assert.Equal(0, p.Depth);
            Assert.Equal(clock, p.EGraph.NextTimestamp);
            Assert.Equal(2, p.Size(weight));
        }

        /// <summary>
        /// A pop whose push came after a command that threw, outside any level popped since, restores the root but
        /// skips its oracle, since what the command wrote before it threw is in no log: here a flush that found a
        /// conflict took an epoch, which a replay of the log would not take, and no pop fails for it, then or at a
        /// later push and pop.
        /// </summary>
        [Fact]
        public void AFailedCommandBeforeTheMarkSkipsTheOracle()
        {
            var p = new EggPushPopProgram();
            var weight = Weight(p);
            p.Set(weight, p.Int(1), p.Int(10));
            var clock = p.EGraph.NextTimestamp;
            Assert.Throws<PanicException>(() => p.Set(weight, p.Int(1), p.Int(20)));
            Assert.Equal(clock + 1, p.EGraph.NextTimestamp);

            p.Push();
            p.Set(weight, p.Int(2), p.Int(30));
            p.Pop();
            Assert.Equal(clock + 1, p.EGraph.NextTimestamp);
            Assert.Equal(1, p.Size(weight));
            Assert.Equal(p.Int(10), p.Current.LookupId(weight, [p.Int(1)]));

            p.Push();
            p.Set(weight, p.Int(3), p.Int(40));
            p.Pop();
            Assert.Equal(1, p.Size(weight));
            p.Current.CheckInvariants();
        }

        /// <summary>
        /// A command that throws inside a level leaves the oracles of later levels on: the pop puts the taint back to
        /// its push's, and its own oracle runs and passes, since the restore takes back the epoch the failed flush
        /// took. The next pop replays too, and fails here for a row written at the root without a command.
        /// </summary>
        [Fact]
        public void AFailureInsideALevelLeavesLaterOraclesOn()
        {
            var p = new EggPushPopProgram();
            var weight = Weight(p);
            p.Set(weight, p.Int(1), p.Int(10));

            p.Push();
            Assert.Throws<PanicException>(() => p.Set(weight, p.Int(1), p.Int(20)));
            p.Pop();

            p.Current.StageRow(weight, [p.Int(2), p.Int(30)]);
            p.Current.FlushUpdates();
            p.Push();
            Assert.Throws<Xunit.Sdk.EqualException>(p.Pop);
        }

        /// <summary>
        /// A command that runs another fails: the inner one would be recorded besides the outer one, and run twice by a
        /// replay.
        /// </summary>
        [Fact]
        public void ACommandThatRunsAnotherFails()
        {
            var p = new EggPushPopProgram();
            var num = p.Constructor("Num", p.I64);
            var nested = Assert.Throws<Xunit.Sdk.FalseException>(() => p.Rule("nested", rb => p.Term(num, p.Int(1))));
            Assert.Contains("a command ran another command", nested.Message);
        }

    }

}
