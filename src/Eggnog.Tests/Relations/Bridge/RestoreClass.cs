namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// What the root's restore (<see cref="EGraph.RestoreRoot"/>, or the library's pop,
    /// <see cref="Eggnog.EGraph.Pop"/>, which runs it) does with a field of the state its save
    /// (<see cref="EGraph.SaveRoot"/>, or the library's push, <see cref="Eggnog.EGraph.Push"/>) copies or keeps: the
    /// classes of the restore list (<see cref="RestoreListTests"/>).
    /// </summary>
    enum RestoreClass
    {

        /// <summary>
        /// After the restore the field holds what the save kept: the copy's object or value, or a reference the save
        /// kept to an object that is never written after publication.
        /// </summary>
        Copied,

        /// <summary>
        /// The live object stays, and the restore moves what the save kept into it through this field. Another field
        /// naming the same object, through which the restore moves nothing, is outside the copy.
        /// </summary>
        MovedInPlace,

        /// <summary>
        /// The holder names the copy's object that replaced the live one, or a new object built over it.
        /// </summary>
        RePointed,

        /// <summary>
        /// Emptied or set to its initial state, and built again on demand.
        /// </summary>
        Reset,

        /// <summary>
        /// Not taken from the save: the restore leaves it as it is, or updates it by a rule of its own: the change
        /// stamp moves once if it moved since the save, the restore count rises, the open levels fall, a pop marks its
        /// level's token popped and has each function sort it keeps forget the types it drops, and a rule slot the save
        /// found reserved and unbuilt, reserved again since, has its generation raised once more. A child-only field of
        /// an object the restore keeps, <c>null</c> or unused at a writable root, is outside the copy; a field of a
        /// table the restore takes from the copy has the class the table's copy constructor gives it.
        /// </summary>
        OutsideTheCopy,

    }

}
