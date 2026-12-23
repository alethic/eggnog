using System.Threading;

namespace Eggnog.Tests.Support
{

    /// <summary>
    /// Reads the state of a thread, for the threading tests that wait until a thread they started blocks on a lock
    /// that the test, or another thread of the test, holds.
    /// </summary>
    internal static class ThreadProbe
    {

        /// <summary>
        /// Gets whether a thread waits: blocked on a lock, or in a wait, a sleep or a join.
        /// </summary>
        /// <param name="thread">The thread.</param>
        /// <returns>Whether it waits.</returns>
        public static bool Waits(Thread thread) => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0;

    }

}
