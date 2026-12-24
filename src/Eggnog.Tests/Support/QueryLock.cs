using System.Reflection;

namespace Eggnog.Tests.Support
{

    /// <summary>
    /// Reads a query's private lock (<see cref="CompiledQuery"/>), for the threading tests that hold it as a call on
    /// another thread that starts or ends a use of the query, or disposes it, holds it: a freeze that lists the query
    /// to plan waits for it, and so does a pop that makes the query live again, as the level's push captured it.
    /// </summary>
    internal static class QueryLock
    {

        /// <summary>
        /// Gets a query's private lock.
        /// </summary>
        /// <param name="query">The query.</param>
        /// <returns>The lock.</returns>
        public static object Of(Query query) =>
            typeof(CompiledQuery).GetField("sync", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(query.Compiled)!;

    }

}
