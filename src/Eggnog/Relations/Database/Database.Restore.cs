using System;
using System.Diagnostics;
using System.Threading;

namespace Eggnog.Relations
{

    internal sealed partial class Database
    {

        /// <summary>
        /// Puts the database back to <paramref name="copy"/>, a clone of it taken earlier (<see cref="Clone"/>), as
        /// egglog's pop puts back the e-graph its push cloned (src/lib.rs:704-728), but in place: the objects the
        /// store, the library and execution states hold stay, and the copy's contents move into them. The tables are
        /// the copy's, though: an execution state or a buffer (<see cref="NewBuffer"/>) made before the restore keeps
        /// staging into the tables it found then, which no later merge reaches, so none is held across a restore.
        /// Requires exclusive access, as <see cref="Clone"/> does. The copy must not be used afterwards: its tables,
        /// counters, containers and registries move here. O(tables + container types × shards + tables the copy
        /// notified).
        /// </summary>
        /// <remarks>
        /// <para>
        /// Taken from the copy: the table map with its tables and cached indexes, the external functions with their
        /// free list, the strata, the class constants and the size estimate. Moved in place: the catalog, by which
        /// execution states find the read-only view (<see cref="DatabaseView.TryGetForCatalog"/>), whose notification
        /// list is drained and gets the copy's; the counters; the container environments of the types registered
        /// before the clone (<see cref="ContainerValues.RestoreFrom"/>); and the base value registry
        /// (<see cref="BaseValues.RestoreFrom"/>). Reset, since they hold the tables replaced: the view rules read
        /// (<see cref="View"/>), made again on first use, the parked serial join and the merge scratch. Kept: the
        /// owner, the designated id counter and clock, the read-only view, a failure not taken
        /// (<see cref="Failure"/>), and the change stamp, which <see cref="NoteRestore"/> moves.
        /// </para>
        /// <para>
        /// Every refusal and allocation comes before the first write (<see cref="TableCatalog.RestoreFrom"/> drains
        /// its notifications first), and the writes only store references, so a restore that passes its checks
        /// completes.
        /// </para>
        /// </remarks>
        /// <param name="copy">A clone of this database, taken with no table notified, after its container values and
        /// base values existed (<see cref="Containers"/>, <see cref="BaseValues"/>).</param>
        /// <param name="environmentsAtSave">The container environments as <see cref="ContainerValues.Environments"/>
        /// gave them when the clone was taken: this database's environments of the clone's types.</param>
        /// <exception cref="InvalidOperationException">The database is frozen, a child context's, merging or
        /// rebuilding, or reads through a view attached to layers (<see cref="AttachView"/>).</exception>
        /// <exception cref="ArgumentException"><paramref name="copy"/> is this database or belongs to a context, one of
        /// the two lacks its container values or base values, or <paramref name="environmentsAtSave"/> does not hold
        /// this database's environments of the copy's container types.</exception>
        internal void RestoreFrom(Database copy, DenseIdMap<ContainerTypeId, ContainerEnvBase> environmentsAtSave)
        {
            ArgumentNullException.ThrowIfNull(copy);
            ArgumentNullException.ThrowIfNull(environmentsAtSave);
            ThrowIfFrozen();
            if (IsChild)
                throw new InvalidOperationException("Only a root's or bare database can be restored.");

            if (Volatile.Read(ref contextView) is { Source: not null })
                throw new InvalidOperationException("A database whose view was attached to layers cannot be restored.");

            if (containersTakenOut || tables.Count != tables.IdCount)
                throw new InvalidOperationException("The database is merging or rebuilding.");

            if (ReferenceEquals(copy, this) || copy.owner is not null)
                throw new ArgumentException("The copy must be a clone of this database, which belongs to no context.", nameof(copy));

            if (containers is null || baseValues is null || copy.containers is null || copy.baseValues is null)
                throw new ArgumentException("The container values and base values must exist before the clone is taken.", nameof(copy));

            if (HoldsEnvironmentsOf(containers.Environments, environmentsAtSave, copy.containers.Environments) == false)
                throw new ArgumentException("The saved environments are not this database's environments of the copy's container types.", nameof(environmentsAtSave));

            Debug.Assert(copy.catalog.Notifications.IsEmpty, "a copy to restore is taken with no table notified");

            // Nothing below fails once it has written: the checks above hold, the catalog allocates the drain of its
            // notifications before it clears them, and the other writes store references.
            catalog.RestoreFrom(copy.catalog);
            tables = copy.tables;
            externalFunctions = copy.externalFunctions;
            deps = copy.deps;
            counters.RestoreFrom(copy.counters);
            containers.RestoreFrom(copy.containers, environmentsAtSave);
            baseValues.RestoreFrom(copy.baseValues);
            classConstantIds = copy.classConstantIds;
            classConstantValues = copy.classConstantValues;
            totalSizeEstimate = copy.totalSizeEstimate;

            // What was made over the replaced tables goes: the view is made again on first use, the next serial run
            // starts a new join, and merge scratch holds nothing.
            Volatile.Write(ref contextView, null);
            idleSerialJoin = null;
            Array.Clear(stratumInfos);
            notified.Clear();
        }

        /// <summary>
        /// Moves the change stamp once if it moved since <paramref name="stampAtSave"/>, the <see cref="ChangeStamp"/>
        /// read when the copy that <see cref="RestoreFrom"/> put back was taken. A stamp never repeats: rows restored
        /// after a change differ from what the current stamp names, so they get the next stamp rather than the saved
        /// one. A stamp that did not move means the rows it tracks, those of every table but the context-private ones
        /// (<see cref="IsContextPrivate"/>), are the copy's already, and it stays.
        /// </summary>
        /// <param name="stampAtSave">The stamp read when the copy was taken.</param>
        internal void NoteRestore(long stampAtSave)
        {
            if (ChangeStamp != stampAtSave)
                BumpChangeStamp();
        }

        /// <summary>
        /// Gets whether <paramref name="saved"/> holds, at each id of <paramref name="copied"/>, the live environment
        /// of that id, of the copy's environment's type: the map a restore takes back.
        /// </summary>
        /// <param name="live">The live environments.</param>
        /// <param name="saved">The environments saved with the copy.</param>
        /// <param name="copied">The copy's environments.</param>
        static bool HoldsEnvironmentsOf(DenseIdMap<ContainerTypeId, ContainerEnvBase> live, DenseIdMap<ContainerTypeId, ContainerEnvBase> saved, DenseIdMap<ContainerTypeId, ContainerEnvBase> copied)
        {
            // The copy's map is dense, so equal id counts and every copied id held make the same ids.
            if (saved.IdCount != copied.IdCount)
                return false;

            foreach (var (id, env) in copied)
            {
                if (saved.TryGetValue(id, out var held) == false || live.TryGetValue(id, out var current) == false)
                    return false;

                if (ReferenceEquals(held, current) == false || held.GetType() != env.GetType())
                    return false;
            }

            return true;
        }

    }

}
