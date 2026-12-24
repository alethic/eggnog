namespace Eggnog.Tests.Differential
{

    /// <summary>
    /// What a command of a random program does.
    /// </summary>
    internal enum DiffCommandKind
    {

        /// <summary>
        /// Host writes of ground facts, one batch.
        /// </summary>
        Assume,

        /// <summary>
        /// A host-made term, whose class becomes the next handle.
        /// </summary>
        Make,

        /// <summary>
        /// A host union of two handles.
        /// </summary>
        Union,

        /// <summary>
        /// Defines a rule.
        /// </summary>
        DefineRule,

        /// <summary>
        /// Runs a schedule.
        /// </summary>
        Run,

        /// <summary>
        /// Asks a query.
        /// </summary>
        Query,

        /// <summary>
        /// Defines a query after the first command, so that it may hold classes the host made (a query accepts a class
        /// value made in the scope it runs in or an ancestor); it takes the next query number.
        /// </summary>
        DefineQuery,

        /// <summary>
        /// Opens push levels at the root, as many as the command's count (<see cref="EGraph.Push"/>), each saving a
        /// copy of the database, the rules and the queries, as egglog's <c>(push n)</c> does.
        /// </summary>
        Push,

        /// <summary>
        /// Closes push levels, as many as the command's count, the innermost first (<see cref="EGraph.Pop"/>): the
        /// rows, unions, rules, queries and handles of each go. A count above the levels open closes those, then fails
        /// with egglog's "Tried to pop too much".
        /// </summary>
        Pop,

    }

}
