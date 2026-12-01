using System;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// The push/pop harness of the translated egglog programs (<see cref="EggPushPopProgram"/>): a pop rebuilds the
    /// e-graph its push saw, as egglog's pop restores the copy its push saved, so ids rewind, what the push defined is
    /// gone, and interned base values stay, as egglog's copies share their intern tables. The harness's own checks fail
    /// a pop whose replay returns something else, a pop after a command that threw, and a command that runs another.
    /// </summary>
    public class EggPushPopProgramTests
    {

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
        /// A command that throws leaves the program unable to pop: what it wrote before it threw is in no log.
        /// </summary>
        [Fact]
        public void AProgramWhoseCommandThrewRefusesToPop()
        {
            var p = new EggPushPopProgram();
            var num = p.Constructor("Num", p.I64);
            p.Push();
            Assert.ThrowsAny<ArgumentException>(() => p.Term(num));
            Assert.Contains("a command threw", Assert.Throws<Xunit.Sdk.FalseException>(p.Pop).Message);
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
