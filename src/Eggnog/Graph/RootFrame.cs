namespace Eggnog
{

    /// <summary>
    /// One push level the writable root holds open, linked from the root (<see cref="Scope.CurrentLevel"/>): the
    /// level's token, which the handles defined while it is the innermost open level record.
    /// </summary>
    internal sealed class RootFrame
    {

        /// <summary>
        /// Initializes the frame of a level.
        /// </summary>
        /// <param name="level">The level's token.</param>
        public RootFrame(PushLevel level)
        {
            Level = level;
        }

        /// <summary>
        /// Gets the level's token.
        /// </summary>
        public PushLevel Level { get; }

    }

}
