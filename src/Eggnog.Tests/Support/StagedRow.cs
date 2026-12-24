using System;

namespace Eggnog.Tests.Support
{

    /// <summary>
    /// Stages a row on a scope's engine directly, through the internal <see cref="Scope.Engine"/>, as the engine's own
    /// writers stage one: nothing checks or flushes it, so it waits for the scope's next catch-up, which merges it.
    /// </summary>
    internal static class StagedRow
    {

        /// <summary>
        /// Stages a row of <paramref name="table"/> on <paramref name="scope"/>'s engine, its cells encoded through the
        /// table's column types.
        /// </summary>
        /// <param name="scope">The scope.</param>
        /// <param name="table">The table.</param>
        /// <param name="values">One value per column, the output last; a relation's output is
        /// <c>default(ValueTuple)</c>.</param>
        /// <exception cref="ArgumentException">The values are not one per column.</exception>
        public static void Stage(Scope scope, TableHandle table, params object[] values)
        {
            var columns = table.Columns;
            if (values.Length != columns.Length)
                throw new ArgumentException($"Table '{table.Name}' has {columns.Length} columns, not {values.Length}.", nameof(values));

            var cells = new uint[columns.Length];
            for (var i = 0; i < cells.Length; i++)
                cells[i] = columns[i].EncodeObject(values[i]);

            scope.Engine.StageRow(table.Function, cells);
        }

    }

}
