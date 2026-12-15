namespace Eggnog.Relations
{

    /// <summary>
    /// What a context's union-find did, as reported by <see cref="Context.UnionFindStatistics"/>.
    /// </summary>
    /// <param name="OwnUnions">Effective unions merged in the context itself. At the root, its displaced count.</param>
    internal readonly record struct UnionFindStatistics(long OwnUnions);

}
