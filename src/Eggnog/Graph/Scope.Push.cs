using System.Threading;

namespace Eggnog
{

    public sealed partial class Scope
    {

        RootFrame? pushed;

        /// <summary>
        /// Gets the token of the innermost push level the root holds open, which a handle defined now records
        /// (<see cref="PushLevel"/>): <c>null</c> while the root holds no level, and on every scope but the root. Read
        /// without locks; a definition reads it under the lock it takes.
        /// </summary>
        internal PushLevel? CurrentLevel => Volatile.Read(ref pushed)?.Level;

        /// <summary>
        /// Sets the frame of the innermost push level the root holds open, or <c>null</c> for none: only the link that
        /// <see cref="CurrentLevel"/> reads. Nothing of the graph is saved or restored and no token is marked popped,
        /// so a test opens and closes a level by hand with it.
        /// </summary>
        /// <param name="frame">The frame, or <c>null</c>.</param>
        internal void SetPushedFrame(RootFrame? frame) => Volatile.Write(ref pushed, frame);

    }

}
