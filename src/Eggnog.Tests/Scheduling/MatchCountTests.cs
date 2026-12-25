using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Scheduling
{

    /// <summary>
    /// How often a rule fires, plain and in a scheduler's step, for each body of <c>Scheduling/MatchCounts.txt</c>,
    /// which holds egglog's numbers at 5e655cae. They depend on the atoms the body leaves once its equalities are
    /// replaced and its repeated calls are one (<c>canonicalize</c> and <c>remove_dup_vars</c>, src/core.rs:933-1081),
    /// and a step's also on the columns of a match, since the equal matches it chooses are one row of the rule's
    /// worklist.
    /// </summary>
    public sealed class MatchCountTests
    {

        [Fact]
        public void EveryBodyFiresAsOftenAsInEgglog()
        {
            var bodies = 0;
            var wrong = new List<string>();
            foreach (var line in Lines())
            {
                // The plain total, the columns, the matches offered, the scheduled total, and the body.
                var fields = line.Split(' ', 5);
                var columns = fields[1].Split('/')[^1];
                var body = fields[4];
                var expected = new MatchCounts(Number(fields[0]), (int)Number(columns), (int)Number(fields[2]),
                    fields[3] == "-" ? null : Number(fields[3]));
                var actual = FiringTheory.Run(theory =>
                {
                    AssumeFacts(theory);
                    theory.DefineRule(body);
                });
                bodies++;
                if (actual != expected)
                    wrong.Add($"{body}: {actual}, not {expected}");
            }

            Assert.Equal(759, bodies);
            Assert.True(wrong.Count == 0, $"{wrong.Count} of {bodies} bodies differ:\n  " + string.Join("\n  ", wrong.Take(20)));
        }

        /// <summary>
        /// Adds the facts that <c>Scheduling/MatchCounts.txt</c> names.
        /// </summary>
        static void AssumeFacts(FiringTheory t)
        {
            var one = t.Add.Of(t.Num.Of(1L), t.Num.Of(2L));
            var two = t.Add.Of(t.Num.Of(3L), t.Num.Of(4L));
            var three = t.Add.Of(t.Num.Of(1L), t.Num.Of(4L));
            t.Root.Assume(
                t.R.Of(1L), t.S.Of(1L), t.S.Of(2L), t.S.Of(3L), t.F.Of(1L).Is(10L), t.F.Of(2L).Is(10L), t.F.Of(3L).Is(1L),
                t.Foo.Of(one), t.Foo.Of(two), t.Foo.Of(three), t.Bar.Of(one), t.Bar.Of(three));
            t.Root.Assume(one.Is(two));
        }

        /// <summary>
        /// Gets the lines of <c>Scheduling/MatchCounts.txt</c> that hold a body.
        /// </summary>
        static IEnumerable<string> Lines()
        {
            using var stream = typeof(MatchCountTests).Assembly.GetManifestResourceStream("Eggnog.Tests.Scheduling.MatchCounts.txt")
                ?? throw new InvalidOperationException("The match counts are not embedded.");
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
                if (line.Length > 0 && line[0] != '#')
                    yield return line;
        }

        static long Number(string text) => long.Parse(text, CultureInfo.InvariantCulture);

    }

}
