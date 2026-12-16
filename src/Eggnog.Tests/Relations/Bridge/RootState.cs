using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// The state that a save of the root copies and its restore puts back, as lines of text, for the root restore
    /// tests: <see cref="OfDatabase"/> reads a database by content, down to each table's storage order and hash layout,
    /// and <see cref="OfBridge"/> reads what the e-graph keeps beside its database. The objects a restore keeps or
    /// shares (rules and their plans, functions, handles, external functions, intern tables) are named by identity, so
    /// a restore that put back an equal copy of one instead shows. <see cref="AssertEqual"/> reports the first line
    /// that differs.
    /// </summary>
    /// <remarks>
    /// What lies outside the copy is left out: the change stamp, the restore count, a recorded failure, the rule
    /// generations, and the contents of the intern tables, which the copy shares for the types registered before the
    /// save, so that a value interned inside a level in one of those types stays interned after its restore.
    /// </remarks>
    sealed class RootState
    {

        /// <summary>
        /// The identity of every object a capture named, numbered in the order first seen.
        /// </summary>
        static readonly ConditionalWeakTable<object, StrongBox<long>> Identities = new();

        /// <summary>
        /// The generic <see cref="DescribeEnvironment{TContainer}"/>, closed over each environment's container type.
        /// </summary>
        static readonly MethodInfo DescribeEnvironmentMethod = typeof(RootState).GetMethod(nameof(DescribeEnvironment), BindingFlags.NonPublic | BindingFlags.Static)!;

        /// <summary>
        /// The last identity given out.
        /// </summary>
        static long lastIdentity;

        readonly string[] lines;

        RootState(List<string> lines)
        {
            this.lines = lines.ToArray();
        }

        /// <summary>
        /// Captures a database by content: each table's entry, rows in storage order with their stale flags, hash
        /// layout in slot order and rebuild watermark; the union-find's arrays; the strata and the size estimate; the
        /// counters; each container environment's hash-cons, reverse map and element index; the base value types by
        /// codec and the intern tables by identity, not by contents; the class constants; the external functions by
        /// identity with the free list; and the notified tables.
        /// </summary>
        /// <param name="database">The database: a root's, or a clone of one.</param>
        /// <returns>The state.</returns>
        public static RootState OfDatabase(Database database)
        {
            ArgumentNullException.ThrowIfNull(database);
            var lines = new List<string>();
            var catalog = database.Catalog;
            var deps = database.Dependencies;
            var unionFind = TableId.Dummy;
            lines.Add($"tables {database.TableCount}, catalog {catalog.Count}, strata {deps.StratumCount}, size estimate {database.TotalSizeEstimate}");
            for (var i = 0; i < database.TableCount; i++)
            {
                var id = new TableId(i);
                if (database.TryGetTableInfo(id, out var info) == false)
                {
                    lines.Add($"{id}: none");
                    continue;
                }

                var table = info.Table;
                var listed = catalog.TryGetTable(id, out var entry) && ReferenceEquals(entry, table);
                var level = deps.Contains(id) ? deps.LevelOf(id).ToString() : "none";
                lines.Add($"{id}: {info.Name} {table.GetType().Name}, in the catalog {listed}, level {level}, writes {JoinSpan(deps.WriteDependencies(id))}, {table.Version}, pending {table.HasPendingWrites}");
                if (table is DisplacedTable displaced)
                {
                    unionFind = id;
                    DescribeUnionFind(id, displaced, lines);
                }
                else if (table is SortedWritesTable sorted)
                {
                    DescribeTable(id, sorted, unionFind, lines);
                }
            }

            for (var level = 0; level < deps.StratumCount; level++)
                lines.Add($"stratum {level}: {JoinSpan(deps.Stratum(level))}");

            var counters = database.Counters;
            for (var i = 0; i < counters.Count; i++)
                lines.Add($"counter {i}: {counters.Read(new CounterId(i))}");

            DescribeContainers(database.Containers, lines);
            DescribeBaseValues(database.BaseValues, lines);
            lines.Add($"class constants: ids {JoinArray(Field<uint[]>(database, "classConstantIds"))}; values {JoinArray(Field<uint[]>(database, "classConstantValues"))}");
            var external = database.ExternalFunctions;
            foreach (var (id, function) in Field<DenseIdMap<ExternalFunctionId, ExternalFunction>>(external, "functions"))
                lines.Add($"external {id}: {Identity(function)}");

            lines.Add($"external free: {string.Join(" ", Field<List<ExternalFunctionId>>(external, "free"))}");
            var notifications = catalog.Notifications;
            var notified = Field<List<TableId>>(notifications, "notified").OrderBy(id => id.Rep);
            lines.Add($"notified: {string.Join(" ", notified)}; empty {notifications.IsEmpty}");
            return new RootState(lines);
        }

        /// <summary>
        /// Captures what an e-graph keeps beside its database: the rule table's slots (rules and their plans by
        /// identity), reservations, free list and counts; the root's rule progress; the schema's entries, and whether
        /// each is over the database's own entry; the functions by identity; the action map; the panic cache; the
        /// report level; the root's journal mark, semi-naive floor and latest epoch; and whether the e-graph's
        /// union-find is the store's.
        /// </summary>
        /// <param name="egraph">The e-graph.</param>
        /// <returns>The state.</returns>
        public static RootState OfBridge(EGraph egraph)
        {
            ArgumentNullException.ThrowIfNull(egraph);
            var lines = new List<string>();
            var rules = egraph.Rules;
            var slots = Field<RuleInfo?[]>(rules, "slots");
            var reserved = Field<bool[]>(rules, "reserved");
            var next = Field<int>(rules, "next");
            lines.Add($"rules: count {Field<int>(rules, "count")}, next {next}, free {string.Join(" ", Field<List<int>>(rules, "free"))}");
            for (var i = 0; i < next; i++)
                lines.Add($"rule {i}: {Identity(slots[i])}, reserved {reserved[i]}, plan {Identity(slots[i]?.CachedPlan)}, inheritance {slots[i]?.AllowInheritance}");

            var clear = true;
            for (var i = next; i < slots.Length; i++)
                clear &= slots[i] is null && reserved[i] == false;

            lines.Add($"rule slots past the next id clear: {clear}");
            var (keys, values, count) = egraph.Root.SaveProgress();
            lines.Add($"progress: {count} of {keys.Length}");
            for (var i = 0; i < keys.Length; i++)
                lines.Add($"progress {i}: key {keys[i]}, {values[i]}, inherited {values[i].Inherited}, constants {JoinArray(values[i].Constants)}");

            var database = egraph.Database;
            var schema = egraph.Store.Schema;
            lines.Add($"schema: tables {schema.TableCount}, function tables {JoinSpan(schema.FunctionTables)}");
            for (var i = 0; i < schema.TableCount; i++)
            {
                var id = new TableId(i);
                if (schema[id] is not { } entry)
                {
                    lines.Add($"schema {id}: none");
                    continue;
                }

                var own = database.TryGetTableInfo(id, out var info) && ReferenceEquals(entry.RootInfo, info) && ReferenceEquals(entry.Root, info.Table);
                lines.Add($"schema {id}: id {entry.Id}, private {entry.IsContextPrivate}, stratum {entry.Stratum}, over the database's entry {own}");
            }

            var functions = Field<FunctionInfo[]>(egraph, "functions");
            for (var f = 0; f < functions.Length; f++)
                lines.Add($"function {f}: {Identity(functions[f])}, {functions[f].Name}, {functions[f].Table}");

            lines.Add($"function tables: {JoinSpan(egraph.FunctionTables)}");
            foreach (var (name, action) in egraph.ActionRegistry.Snapshot.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                lines.Add($"action {name}: {Identity(action)}, {action.Table}");

            foreach (var (message, id) in Field<Dictionary<string, ExternalFunctionId>>(egraph, "panicFuncs").OrderBy(pair => pair.Key, StringComparer.Ordinal))
                lines.Add($"panic {message}: {id}");

            foreach (var (id, message) in Field<DenseIdMap<ExternalFunctionId, string>>(egraph, "panicFuncMessages"))
                lines.Add($"panic message {id}: {message}");

            lines.Add($"report level {egraph.ReportLevel}");
            lines.Add($"root marks {egraph.Root.Context.SaveRootMarks()}, clean {egraph.Root.IsClean}");
            lines.Add($"union-find is the store's {ReferenceEquals(Field<DisplacedTable>(egraph, "unionFind"), egraph.Store.RootUnionFind)}, unions {egraph.UnionCount}");
            return new RootState(lines);
        }

        /// <summary>
        /// Asserts that two states are equal, reporting the first line that differs.
        /// </summary>
        /// <param name="expected">The expected state.</param>
        /// <param name="actual">The state found.</param>
        public static void AssertEqual(RootState expected, RootState actual)
        {
            ArgumentNullException.ThrowIfNull(expected);
            ArgumentNullException.ThrowIfNull(actual);
            var common = Math.Min(expected.lines.Length, actual.lines.Length);
            for (var i = 0; i < common; i++)
            {
                if (expected.lines[i] != actual.lines[i])
                    Assert.Fail($"The states differ at line {i}.\nExpected: {expected.lines[i]}\nActual:   {actual.lines[i]}");
            }

            if (expected.lines.Length != actual.lines.Length)
            {
                var extra = expected.lines.Length > common ? "expected " + expected.lines[common] : "actual " + actual.lines[common];
                Assert.Fail($"The states have {expected.lines.Length} and {actual.lines.Length} lines; the first extra is the {extra}.");
            }
        }

        /// <summary>
        /// Returns the state's lines, one per line of text.
        /// </summary>
        /// <returns>The text.</returns>
        public override string ToString() => string.Join("\n", lines);

        /// <summary>
        /// Reads the instance field <paramref name="name"/> of <paramref name="owner"/>, declared on its type or a base
        /// type.
        /// </summary>
        /// <typeparam name="T">The field's type.</typeparam>
        /// <param name="owner">The object.</param>
        /// <param name="name">The field's name.</param>
        /// <returns>The field's value.</returns>
        public static T Field<T>(object owner, string name)
        {
            ArgumentNullException.ThrowIfNull(owner);
            for (var type = owner.GetType(); type is not null; type = type.BaseType)
            {
                if (type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) is { } field)
                    return (T)field.GetValue(owner)!;
            }

            throw new MissingFieldException(owner.GetType().FullName, name);
        }

        /// <summary>
        /// Describes a sorted table: its rows in storage order, its stale and run counts, its rebuild watermark against
        /// <paramref name="unionFind"/>, and its hash index shard by shard in slot order.
        /// </summary>
        static void DescribeTable(TableId id, SortedWritesTable table, TableId unionFind, List<string> lines)
        {
            var rows = table.Rows;
            var since = unionFind == TableId.Dummy ? "unknown" : table.HasRowsSinceRebuild(unionFind).ToString();
            lines.Add($"{id} rows {rows.Count}, stale {table.StaleCount}, sort runs {table.SortRunCount}, rows since the rebuild {since}");
            for (var row = 0; row < rows.Count; row++)
                lines.Add($"{id} row {row}: {JoinSpan(rows.GetRow(row))}{(rows.IsStale(row) ? ", stale" : "")}");

            var index = table.Index;
            for (var s = 0; s < index.ShardCount; s++)
            {
                var shard = index.GetShard(s);
                lines.Add($"{id} shard {s}: {Layout(shard)}");
                for (var slot = shard.NextFullSlot(0); slot >= 0; slot = shard.NextFullSlot(slot + 1))
                {
                    var entry = shard.GetEntry(slot);
                    lines.Add($"{id} shard {s} slot {slot}: hash {entry.Hash:x16}, row {entry.Row}");
                }
            }
        }

        /// <summary>
        /// Describes the union-find table: its displaced rows (children and timestamps) and its parent array.
        /// </summary>
        static void DescribeUnionFind(TableId id, DisplacedTable table, List<string> lines)
        {
            var displaced = table.UnionFind;
            lines.Add($"{id} displaced {displaced.Count}: children {JoinSpan(displaced.Children)}; timestamps {JoinSpan(displaced.Timestamps)}; pending {table.HasPendingUnions}");
            var unionFind = displaced.UnionFind;
            lines.Add($"{id} parents {unionFind.IdCount}: {JoinSpan(unionFind.Parents)}");
        }

        /// <summary>
        /// Describes the container values: the type count, each environment's type, size and flag, and its contents
        /// (<see cref="DescribeEnvironment{TContainer}"/>).
        /// </summary>
        static void DescribeContainers(ContainerValues containers, List<string> lines)
        {
            var environments = containers.Environments;
            lines.Add($"container types {containers.TypeCount}, environments {environments.IdCount}, eq containers {containers.HasEqContainers}");
            foreach (var (typeId, environment) in environments)
            {
                lines.Add($"{typeId}: {environment.ContainerType.Name}, id {environment.TypeId}, count {environment.Count}, holds ids {environment.HoldsIds}");
                DescribeEnvironmentMethod.MakeGenericMethod(environment.ContainerType).Invoke(null, [typeId, environment, lines]);
            }
        }

        /// <summary>
        /// Describes a container environment's hash-cons and reverse map shard by shard in slot order, and its element
        /// index.
        /// </summary>
        static void DescribeEnvironment<TContainer>(ContainerTypeId typeId, ContainerEnvBase environment, List<string> lines)
            where TContainer : struct, IContainerValue<TContainer>
        {
            var env = (ContainerEnv<TContainer>)environment;
            DescribeShards($"{typeId} hash-cons", Field<RawHashTable<ContainerEntry<TContainer>>[]>(env, "toId"), lines);
            DescribeShards($"{typeId} by id", Field<RawHashTable<ContainerEntry<TContainer>>[]>(env, "byId"), lines);
            foreach (var ((element, id), count) in env.ValueIndex.Snapshot().OrderBy(pair => pair.Key.Element).ThenBy(pair => pair.Key.Id))
                lines.Add($"{typeId} index: {element} in {id}, {count} time(s)");
        }

        /// <summary>
        /// Describes the shards of a container map in slot order.
        /// </summary>
        static void DescribeShards<TContainer>(string name, RawHashTable<ContainerEntry<TContainer>>[] shards, List<string> lines)
            where TContainer : struct, IContainerValue<TContainer>
        {
            for (var s = 0; s < shards.Length; s++)
            {
                var shard = shards[s];
                lines.Add($"{name} {s}: {Layout(shard)}");
                for (var slot = shard.NextFullSlot(0); slot >= 0; slot = shard.NextFullSlot(slot + 1))
                {
                    var entry = shard.GetEntry(slot);
                    lines.Add($"{name} {s} slot {slot}: hash {entry.Hash:x16}, id {entry.Id}, {entry.Container}");
                }
            }
        }

        /// <summary>
        /// Describes the base values: the type ids by codec, and the intern tables by identity, by id and by slot.
        /// </summary>
        static void DescribeBaseValues(BaseValues values, List<string> lines)
        {
            foreach (var (codec, id) in Field<Dictionary<Type, BaseValueTypeId>>(values, "idsByCodec").OrderBy(pair => pair.Key.FullName, StringComparer.Ordinal))
                lines.Add($"base type {codec.FullName}: {id}");

            lines.Add($"base tables: {string.Join(" ", Field<BaseValueTable[]>(values, "tables").Select(Identity))}");
            lines.Add($"base tables by slot: {string.Join(" ", Field<BaseValueTable?[]>(values, "tablesBySlot").Select(Identity))}");
        }

        /// <summary>
        /// Describes a hash table's layout: its slot count, size, growth left and control bytes.
        /// </summary>
        static string Layout<TEntry>(RawHashTable<TEntry> table)
            where TEntry : struct
        {
            return $"slots {table.SlotCount}, count {table.Count}, growth left {table.GrowthLeft}, control {Convert.ToHexString(table.Control)}";
        }

        /// <summary>
        /// Names an object by identity: the same object gets the same name in every capture.
        /// </summary>
        static string Identity(object? value)
        {
            if (value is null)
                return "none";

            return "#" + Identities.GetValue(value, static _ => new StrongBox<long>(Interlocked.Increment(ref lastIdentity))).Value;
        }

        /// <summary>
        /// Joins the items of a span with spaces.
        /// </summary>
        static string JoinSpan<T>(ReadOnlySpan<T> items)
        {
            var text = new StringBuilder();
            foreach (var item in items)
            {
                if (text.Length > 0)
                    text.Append(' ');

                text.Append(item);
            }

            return text.ToString();
        }

        /// <summary>
        /// Joins the items of an array with spaces, or names a missing one.
        /// </summary>
        static string JoinArray(uint[]? items) => items is null ? "none" : JoinSpan<uint>(items);

    }

}
