using System;

namespace Eggnog.Relations
{

    /// <summary>
    /// What <see cref="Store.SaveRoot"/> keeps of a writable root for <see cref="Store.RestoreRoot"/>, as egglog's push
    /// keeps a clone of its e-graph (src/lib.rs:704-709): a copy of the root database, the root's journal mark,
    /// semi-naive floor and latest epoch, the schema's arrays, the container environments and the change stamp, with
    /// the store's open levels and restores at the save, which its commit checks. Opaque: only its store reads it.
    /// </summary>
    /// <remarks>
    /// The snapshot opens a level once it is committed (<see cref="Store.CommitSave"/>), and its restore consumes it:
    /// the root database takes the copy's contents, so the copy is never read again. Immutable apart from
    /// <see cref="Level"/> and <see cref="Consumed"/>, which the store writes under its definition lock.
    /// </remarks>
    internal sealed class StoreSnapshot
    {

        /// <summary>
        /// Initializes an uncommitted snapshot of <paramref name="owner"/>'s root.
        /// </summary>
        /// <param name="owner">The store whose root the snapshot saves.</param>
        /// <param name="copy">The root database's copy (<see cref="Database.Clone"/>).</param>
        /// <param name="marks">The root's journal mark, semi-naive floor and latest epoch
        /// (<see cref="Context.SaveRootMarks"/>).</param>
        /// <param name="schemaById">The schema's entries by table id (<see cref="LayeredSchema.SaveRoot"/>).</param>
        /// <param name="schemaFunctionTables">The schema's function tables, with the entries.</param>
        /// <param name="environments">The container environments read with the copy
        /// (<see cref="ContainerValues.Environments"/>).</param>
        /// <param name="stamp">The root database's change stamp read with the copy.</param>
        /// <param name="openLevels">The store's open levels at the save (<see cref="Store.OpenLevels"/>).</param>
        /// <param name="restores">The store's restores run before the save (<see cref="Store.RestoreCount"/>).</param>
        internal StoreSnapshot(Store owner, Database copy, (int JournalMark, uint SemiNaiveFloor, uint LastEpoch) marks, LayeredTableSchema?[] schemaById, TableId[] schemaFunctionTables, DenseIdMap<ContainerTypeId, ContainerEnvBase> environments, long stamp, int openLevels, long restores)
        {
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(copy);
            ArgumentNullException.ThrowIfNull(schemaById);
            ArgumentNullException.ThrowIfNull(schemaFunctionTables);
            ArgumentNullException.ThrowIfNull(environments);

            Owner = owner;
            Copy = copy;
            Marks = marks;
            SchemaById = schemaById;
            SchemaFunctionTables = schemaFunctionTables;
            Environments = environments;
            Stamp = stamp;
            OpenLevelsAtSave = openLevels;
            RestoresAtSave = restores;
        }

        /// <summary>
        /// Gets the store whose root the snapshot saves.
        /// </summary>
        internal Store Owner { get; }

        /// <summary>
        /// Gets the copy of the root database, which belongs to no context.
        /// </summary>
        internal Database Copy { get; }

        /// <summary>
        /// Gets the root's journal mark, semi-naive floor and latest epoch at the save.
        /// </summary>
        internal (int JournalMark, uint SemiNaiveFloor, uint LastEpoch) Marks { get; }

        /// <summary>
        /// Gets the schema's entries by table id at the save: over the tables the root then had, so a restore builds
        /// them again over the copy's (<see cref="LayeredSchema.RebuildRoot"/>).
        /// </summary>
        internal LayeredTableSchema?[] SchemaById { get; }

        /// <summary>
        /// Gets the schema's function tables at the save.
        /// </summary>
        internal TableId[] SchemaFunctionTables { get; }

        /// <summary>
        /// Gets the container environments at the save: the live objects of the types the copy has.
        /// </summary>
        internal DenseIdMap<ContainerTypeId, ContainerEnvBase> Environments { get; }

        /// <summary>
        /// Gets the root database's change stamp at the save.
        /// </summary>
        internal long Stamp { get; }

        /// <summary>
        /// Gets the number of levels open at the save. With <see cref="RestoresAtSave"/>, what
        /// <see cref="Store.CommitSave"/> compares to refuse a commit after another level opened or closed.
        /// </summary>
        internal int OpenLevelsAtSave { get; }

        /// <summary>
        /// Gets the number of restores the store had run before the save.
        /// </summary>
        internal long RestoresAtSave { get; }

        /// <summary>
        /// Gets or sets the level the snapshot opened: its place among the store's open levels, counted from 1; 0 until
        /// it is committed.
        /// </summary>
        internal int Level { get; set; }

        /// <summary>
        /// Gets or sets whether the snapshot is consumed: restored, which closes its level.
        /// </summary>
        internal bool Consumed { get; set; }

    }

}
