using System.Collections.Concurrent;

using Xunit;

namespace Eggnog.Tests.Rules
{

    /// <summary>
    /// The table actions a call site keeps, through <see cref="EngineTables.Action"/>: one is made once per table and
    /// reused, and an entry kept under a table's function id for another handle (<see cref="CachedTableAction"/>), as
    /// one is once a restore of the root has given the id out again, is made again for the table asked for.
    /// </summary>
    public sealed class CachedTableActionTests
    {

        /// <summary>
        /// An action made for a table is kept with its handle and reused for it, by every call over the call site's
        /// actions.
        /// </summary>
        [Fact]
        public void AnEntryForTheSameHandleIsReused()
        {
            var graph = new EGraph();
            var r = graph.DefineRelation<long>("r");
            var actions = new ConcurrentDictionary<Relations.FunctionId, CachedTableAction>();

            graph.Engine.WithExecutionState(state =>
            {
                var first = new EngineTables(graph.Root, state, actions, "A test").Action(r);

                Assert.Same(first, new EngineTables(graph.Root, state, actions, "A test").Action(r));
                var entry = Assert.Single(actions);
                Assert.Equal(r.Function, entry.Key);
                Assert.Same(r, entry.Value.Table);
                Assert.Same(first, entry.Value.Action);
                return 0;
            });
        }

        /// <summary>
        /// An entry under a table's function id that was made for another handle is not used for the table, even when
        /// that handle has the table's name and index as well: only the reference tells them apart. The action is made
        /// again, over the table's own function, and kept with the table in the entry's place.
        /// </summary>
        [Fact]
        public void AnEntryWhoseHandleIsNotTheTableAskedForIsBuiltAgain()
        {
            var graph = new EGraph();
            var r = graph.DefineRelation<long>("r");
            var s = graph.DefineRelation<long, long>("s");
            var actions = new ConcurrentDictionary<Relations.FunctionId, CachedTableAction>();

            // The twin's action is over s, so that it differs from r's.
            var twin = new UntypedRelation { Graph = graph, Name = r.Name, Index = r.Index, Kind = r.Kind, Function = r.Function };
            var other = new Relations.TableAction(graph.Engine, s.Function);
            actions[r.Function] = new CachedTableAction(twin, other);

            graph.Engine.WithExecutionState(state =>
            {
                var action = new EngineTables(graph.Root, state, actions, "A test").Action(r);

                Assert.NotSame(other, action);
                Assert.Equal(graph.Engine.GetFunctionInfo(r.Function).Table, action.Table);
                Assert.NotEqual(other.Table, action.Table);
                var entry = Assert.Single(actions);
                Assert.Same(r, entry.Value.Table);
                Assert.Same(action, entry.Value.Action);
                return 0;
            });
        }

    }

}
