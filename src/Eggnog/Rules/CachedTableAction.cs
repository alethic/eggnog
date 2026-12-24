namespace Eggnog
{

    /// <summary>
    /// A table action a call site keeps (<see cref="EngineTables.Action"/>), with the table it was made for. A restore
    /// of the root gives out again the function ids of the tables added since its save, so the id an entry is kept
    /// under may name another table: the entry serves only the handle it records.
    /// </summary>
    /// <param name="Table">The table the action was made for.</param>
    /// <param name="Action">The engine's action over the table's function.</param>
    internal sealed record CachedTableAction(TableHandle Table, Relations.TableAction Action);

}
