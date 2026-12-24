namespace Eggnog
{

    /// <summary>
    /// The refusals of a handle defined inside a push level that has been popped: the checks and their messages. A
    /// table, column type, ruleset, scheduler or query records the root's innermost open level when it is defined
    /// (<see cref="Scope.CurrentLevel"/>), and every use of it is refused once that level is popped
    /// (<see cref="PushLevel"/>). A handle defined while the root held no level is never refused.
    /// </summary>
    /// <remarks>
    /// Each check sits beside the refusal of another graph's handle at the same use, and its message reads like that
    /// one: a sentence where that refusal is a sentence, a clause where it is part of a longer message.
    /// </remarks>
    internal static class PoppedHandles
    {

        /// <summary>
        /// Where a refused handle was defined: the end of every refusal.
        /// </summary>
        const string Inside = "inside a push level that has been popped";

        /// <summary>
        /// Gets whether a table was defined inside a push level that has been popped.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <returns>Whether it was.</returns>
        public static bool IsPopped(TableHandle table) => table.Level is { IsPopped: true };

        /// <summary>
        /// Gets whether a column type was registered inside a push level that has been popped.
        /// </summary>
        /// <param name="type">The column type.</param>
        /// <returns>Whether it was.</returns>
        public static bool IsPopped(ColumnType type) => type.Level is { IsPopped: true };

        /// <summary>
        /// Gets whether a ruleset was defined inside a push level that has been popped.
        /// </summary>
        /// <param name="ruleset">The ruleset.</param>
        /// <returns>Whether it was.</returns>
        public static bool IsPopped(Ruleset ruleset) => ruleset.Level is { IsPopped: true };

        /// <summary>
        /// Gets whether a scheduler was added inside a push level that has been popped.
        /// </summary>
        /// <param name="scheduler">The scheduler.</param>
        /// <returns>Whether it was.</returns>
        public static bool IsPopped(RuleScheduler scheduler) => scheduler.Level is { IsPopped: true };

        /// <summary>
        /// Gets whether a query was defined inside a push level that has been popped.
        /// </summary>
        /// <param name="query">The compiled query.</param>
        /// <returns>Whether it was.</returns>
        public static bool IsPopped(CompiledQuery query) => query.Level is { IsPopped: true };

        /// <summary>
        /// Gets the refusal of a table defined inside a popped level, as a sentence.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <returns>The message.</returns>
        public static string Message(TableHandle table) => $"Table '{table.Name}' was defined {Inside}.";

        /// <summary>
        /// Gets the refusal of a table defined inside a popped level, as a clause of a longer message.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <returns>The clause.</returns>
        public static string Clause(TableHandle table) => $"table '{table.Name}' was defined {Inside}";

        /// <summary>
        /// Gets the refusal of a column type registered inside a popped level, as a sentence.
        /// </summary>
        /// <param name="type">The column type.</param>
        /// <returns>The message.</returns>
        public static string Message(ColumnType type) => $"Column type {type.Name} was registered {Inside}.";

        /// <summary>
        /// Gets the refusal of a column type registered inside a popped level, as a clause of a longer message.
        /// </summary>
        /// <param name="type">The column type.</param>
        /// <returns>The clause.</returns>
        public static string Clause(ColumnType type) => $"column type {type.Name} was registered {Inside}";

        /// <summary>
        /// Gets the refusal of a ruleset defined inside a popped level.
        /// </summary>
        /// <param name="ruleset">The ruleset.</param>
        /// <returns>The message.</returns>
        public static string Message(Ruleset ruleset) => $"Ruleset '{ruleset.Name}' was defined {Inside}.";

        /// <summary>
        /// Gets the refusal of a scheduler added inside a popped level.
        /// </summary>
        /// <param name="scheduler">The scheduler.</param>
        /// <returns>The message.</returns>
        public static string Message(RuleScheduler scheduler) => $"Scheduler {scheduler.Name} was added {Inside}.";

        /// <summary>
        /// Gets the refusal of a query defined inside a popped level.
        /// </summary>
        /// <param name="query">The query.</param>
        /// <returns>The message.</returns>
        public static string Message(Query query) => $"Query '{query.Name}' is not defined: it was defined {Inside}.";

    }

}
