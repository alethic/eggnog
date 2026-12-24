using System;

namespace Eggnog
{

    public sealed partial class EGraph
    {

        /// <summary>
        /// Opens <paramref name="count"/> push levels on the writable root, each a copy of the whole graph: egglog's
        /// <c>(push n)</c> (src/lib.rs:704-709, 1652-1655). A level holds the root's rows, unions, ids and clock, and
        /// the graph's definitions as the push found them: its tables, its rulesets and their rules, the root's local
        /// rules, its queries, its schedulers with the root's states of them, its sorts and value and container types,
        /// and its containers. <see cref="Pop"/> closes the innermost level and puts back what it holds. A count of 0
        /// does nothing.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The push first brings the root up to date, as a write's flush does: writes left staged at the root are
        /// merged and the root is rebuilt, so a level never holds a write that is not merged; with nothing pending this
        /// takes no epoch. A merge that fails there does not fail the push, as egglog's push takes no panic
        /// (src/lib.rs:704-709): what the merges wrote stands, the level opens, and the failure stays recorded, as a
        /// merge failure recorded earlier and not yet reported does. The root's next write, run or query that merges or
        /// runs rules reports it, inside the level or after its pop, as egglog's next run reports the panic
        /// (egglog-bridge/src/lib.rs:597-599): with <see cref="RuleEvaluationException"/>, as a merge failure of its
        /// own, and the root stays usable. A freeze of the root, once its levels are popped, reports it too, and faults
        /// the root.
        /// </para>
        /// <para>
        /// Each level then costs a copy of the graph, in time and memory in proportion to the root's rows and the
        /// graph's definitions. While the push copies the graph, a ruleset, global rule, query, sort or value type
        /// defined on another thread, a scheduler added or removed there, and a container type of a kind whose
        /// environment is registered wait for the copies. A rule local to the root throws
        /// <see cref="InvalidOperationException"/> for as long as the push runs, as any call of the root does while
        /// another thread uses it. A table definition, the first container type of a kind and the first of a kind that
        /// holds classes throw so when they come before the copies, while the push brings the root up to date; one that
        /// comes during the copies waits for them, then throws if the push still holds the root, and otherwise belongs
        /// to the new level. What is defined, registered or made while a level is open belongs to the level and goes at
        /// its pop.
        /// </para>
        /// <para>
        /// The push is all or none: a failure at any level closes the levels the call opened, and the root holds the
        /// levels it held before; only a failure while it closes them, which faults the root, leaves some open. A push
        /// that fails once it has saved a level leaves every extractor made before it stale, as a pop does. Only the
        /// writable root pushes: a frozen root never does, and a root that holds a level cannot be frozen
        /// (<see cref="Scope.Freeze"/>).
        /// </para>
        /// </remarks>
        /// <param name="count">The number of levels to open; at least 0.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
        /// <exception cref="InvalidOperationException">The root is frozen, faulted or in use on another thread; or the
        /// call comes from a run observer ("Not allowed inside a run observer"), from inside another call of the root's
        /// thread domain (a query callback, a write, the define callback of a rule local to the root:
        /// <see cref="Scope.DefineRule"/>, <see cref="Scope.DefineBiRewrite{TSort}"/>), from a user delegate the engine
        /// invokes (a primitive, lattice, merge function, rule callback, filter, cost function or scheduler), or from a
        /// user delegate that a definition runs under the graph's or the value store's lock, such as a constant's
        /// <c>Equals</c> or <c>GetHashCode</c> as the constant is interned, though not from the define callback of a
        /// ruleset's rule or of a query (<see cref="Ruleset.DefineRule"/>,
        /// <see cref="Ruleset.DefineBiRewrite{TSort}"/>, <see cref="DefineQuery"/>), which runs before the definition
        /// takes the lock; or a merge function staged a write at the root while the push brought it up to date; or a
        /// failed push could not close the levels it opened, which faults the root. With a count of 0, only a call from
        /// one of the user delegates the engine invokes throws.</exception>
        /// <exception cref="OverflowException">The graph ran out of ids or epochs while the push brought the root up to
        /// date (<see cref="Usage"/>): no level opens, and the root is not faulted.</exception>
        public void Push(int count = 1) => Root.PushLevels(count);

        /// <summary>
        /// Closes <paramref name="count"/> push levels, the innermost first, and puts the graph back as the push of
        /// each saved it: egglog's <c>(pop n)</c> (src/lib.rs:715-728, 1656-1667). The root's rows, unions, ids and
        /// clock go back, so the ids and epochs used inside a level are given out again. The tables, rulesets, rules,
        /// queries, schedulers, sorts and value and container types defined inside a level go, with the containers made
        /// there, and their names may be used again; a query disposed or a scheduler removed inside it comes back; and
        /// the root's scheduler states and the numbers that name schedulers are as its push left them. A count of 0
        /// does nothing.
        /// </summary>
        /// <remarks>
        /// <para>
        /// What a level does not hold stays: a value other than a container interned inside it in a type registered
        /// before its push (<see cref="ValueStore.InternedCount"/>); a function value's target resolved inside it whose
        /// table or primitive, and the types it takes and returns, come from before the push, so the value applies
        /// after the pop as it did, as egglog's resolved functions are base values whose intern tables an e-graph and
        /// its push's copy share (src/lib.rs:1363): the target keeps its id, which decides no order, since function
        /// values order by the cells the graph minted for them, as egglog's do, cells which the pop gives back; and a
        /// merge failure recorded and not yet reported.
        /// <see cref="Scope.Version"/> never goes back: it moves once when the level changed the root. A pop runs no
        /// merge and takes no epoch, so a root whose ids or epochs ran out inside a level still pops, which gives them
        /// back; writes left staged at the root are dropped, as egglog's pop drops the e-graph it replaces.
        /// </para>
        /// <para>
        /// A table, ruleset, query, scheduler or column type defined inside a popped level is refused wherever it is
        /// used after the pop, as egglog's pop unbinds its name: such a query reports <see cref="Query.IsDisposed"/>
        /// and such a scheduler <see cref="RuleScheduler.IsRemoved"/>. So is a function value whose target is such a
        /// table, with the table's refusal, wherever the graph takes the value: in a write, a read or a check, a
        /// container value, and its column type's <see cref="ColumnType{T}.Format(T)"/> and
        /// <see cref="ColumnType{T}.Compare(T, T)"/>; a rule's run that makes it with <c>unstable-fn</c> throws
        /// <see cref="RuleEvaluationException"/> with that refusal in its message. A function value whose target takes
        /// or returns a column type registered inside a popped level is refused in those places as that type is
        /// ("Type … is not registered"), until the type is registered again, when the value works again. A class value
        /// the root returned inside a level stays usable after its pop only as <see cref="ClassId"/> says. Every
        /// extractor made before a pop is stale after it. The sorts of the partially applied arguments of a function
        /// sort's values, which can decide which of the terms of equal cost an extraction picks, are after a pop those
        /// its push found, so an extraction after the pop picks as one over the same rows with no push, where egglog's
        /// copies of the e-graph share them and its pop keeps those the level added (src/sort/fn.rs:79). A run after a
        /// pop may meet its matches in another order than the same run with no push, and so number new classes and
        /// containers differently, which orders the function values it makes differently, as egglog's may.
        /// </para>
        /// <para>
        /// Other threads see a pop as they see a push, with the pop's restore in place of the push's copies: what waits
        /// for the copies waits for the restore, a rule local to the root throws for as long as the pop runs, and a
        /// table definition, the first container type of a kind or the first of a kind that holds classes that comes
        /// during the restore waits for it, then throws if the pop still holds the root, and otherwise lands in the
        /// restored graph. A container type or function sort registration that comes during the restore returns its
        /// type at once if it finds it registered, and otherwise looks up its types once the restore is done, so it
        /// registers over the types the pop leaves: one over a type registered inside the level is refused, as that
        /// type is. A pop gives back the container environments registered inside its level, and an environment that
        /// came to hold classes there holds none after it, so the next container type of such a kind is again the first
        /// of its kind, and the next of such a kind that holds classes again the first of its kind that holds classes.
        /// If putting the graph back fails midway, which only running out of memory, or an interrupt of the popping
        /// thread while it waits for a lock that a call on another thread holds, can cause, the root is faulted.
        /// </para>
        /// </remarks>
        /// <param name="count">The number of levels to close; at least 0.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
        /// <exception cref="InvalidOperationException">The root holds fewer than <paramref name="count"/> levels
        /// ("Tried to pop too much", egglog's message; a frozen root holds none): the levels it held are closed, as
        /// egglog's pop closes them; or the root is faulted or in use on another thread; or the call comes from a run
        /// observer, from inside another call of the root's thread domain, from a user delegate the engine invokes (a
        /// primitive, lattice, merge function, rule callback, filter, cost function or scheduler), or from a user
        /// delegate that a definition runs under the graph's or the value store's lock, as for <see cref="Push"/>. With
        /// a count of 0, only a call from one of the user delegates the engine invokes throws.</exception>
        public void Pop(int count = 1) => Root.PopLevels(count);

    }

}
