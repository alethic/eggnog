using System.Threading;

namespace Eggnog
{

    public sealed partial class Scope
    {

        RootFrame? pushed = null;

        /// <summary>
        /// Gets the token of the innermost push level the root holds open, which a handle defined now records
        /// (<see cref="PushLevel"/>): <c>null</c> while the root holds no level, and on every scope but the root. Read
        /// without locks; a definition reads it under the lock it takes.
        /// </summary>
        internal PushLevel? CurrentLevel => Volatile.Read(ref pushed)?.Level;

    }

}
