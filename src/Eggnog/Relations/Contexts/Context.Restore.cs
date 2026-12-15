using System.Diagnostics;
using System.Threading;

namespace Eggnog.Relations
{

    internal sealed partial class Context
    {

        /// <summary>
        /// Gets the root's rebuild marks for <see cref="Store.SaveRoot"/>: the journal mark, the semi-naive floor and
        /// the latest epoch, which go back with the clock at the save's restore (<see cref="RestoreRoot"/>). Called
        /// inside the root's domain.
        /// </summary>
        /// <returns>The marks.</returns>
        internal (int JournalMark, uint SemiNaiveFloor, uint LastEpoch) SaveRootMarks()
        {
            Debug.Assert(parent is null, "only the root is saved");
            return (journalMark, semiNaiveFloor, lastEpoch);
        }

        /// <summary>
        /// Puts the root back to a save, once its database took the copy's tables (<see cref="Store.RestoreRoot"/>):
        /// its find, and the find it gives the children it creates, become <paramref name="finder"/>, built over the
        /// copy's union-find, and its journal mark, semi-naive floor and latest epoch become <paramref name="marks"/>.
        /// The journal mark equals the restored displaced count, so the root is clean. No rebuild has run since, so
        /// <see cref="LastRebuildPasses"/> is 0. Only stores references and values; called inside the root's domain,
        /// whose release publishes them to its next holder.
        /// </summary>
        /// <param name="finder">A new find over the copy's union-find.</param>
        /// <param name="marks">The marks <see cref="SaveRootMarks"/> returned at the save.</param>
        internal void RestoreRoot(LayeredUnionFind finder, (int JournalMark, uint SemiNaiveFloor, uint LastEpoch) marks)
        {
            Debug.Assert(parent is null && frozen == false, "only a writable root is restored");
            this.finder = finder;
            Volatile.Write(ref finderForChildren, finder);
            journalMark = marks.JournalMark;
            semiNaiveFloor = marks.SemiNaiveFloor;
            lastEpoch = marks.LastEpoch;
            lastRebuildPasses = 0;
        }

    }

}
