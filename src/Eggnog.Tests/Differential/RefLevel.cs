using System.Collections.Generic;

namespace Eggnog.Tests.Differential
{

    /// <summary>
    /// What one push level of the reference interpreter saves and its pop puts back: a deep copy of the database, which
    /// nothing written inside the level reaches, and the numbers of handles, rules and queries the program held at the
    /// push; those added since go at the pop.
    /// </summary>
    /// <param name="Parent">The union-find's parents.</param>
    /// <param name="Relations">Each relation's rows.</param>
    /// <param name="Functions">Each function's and constructor's rows.</param>
    /// <param name="Handles">The number of handles.</param>
    /// <param name="Rules">The number of rules.</param>
    /// <param name="Queries">The number of queries.</param>
    internal sealed record RefLevel(long[] Parent, Dictionary<DiffTable, HashSet<RowKey>> Relations,
        Dictionary<DiffTable, Dictionary<RowKey, object>> Functions, int Handles, int Rules, int Queries);

}
