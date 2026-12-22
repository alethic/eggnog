namespace Eggnog
{

    /// <summary>
    /// The token of one push level of the writable root. Each handle defined while the level is the root's innermost
    /// open one records it (<see cref="Scope.CurrentLevel"/>); a handle defined while the root holds no level records
    /// none. The token holds nothing of the level's state.
    /// </summary>
    /// <remarks>
    /// Levels pop last in, first out, so a handle defined at an open level outlives its level only once the level is
    /// popped, and two reads tell it: <c>Level is { IsPopped: true }</c>. The flag only ever goes from false to true.
    /// </remarks>
    internal sealed class PushLevel
    {

        volatile bool popped;

        /// <summary>
        /// Initializes the token of a level.
        /// </summary>
        /// <param name="depth">The number of levels open while this one is the innermost, from 1.</param>
        public PushLevel(int depth)
        {
            Depth = depth;
        }

        /// <summary>
        /// Gets the number of levels the root holds open while this one is the innermost, from 1.
        /// </summary>
        public int Depth { get; }

        /// <summary>
        /// Gets whether the level was popped.
        /// </summary>
        public bool IsPopped => popped;

        /// <summary>
        /// Marks the level popped.
        /// </summary>
        public void MarkPopped() => popped = true;

    }

}
