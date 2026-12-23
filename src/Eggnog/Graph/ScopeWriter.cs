using System;

namespace Eggnog
{

    /// <summary>
    /// The writes of one <see cref="Scope.Write"/> batch, egglog's commands one after the other: each call is checked
    /// as it is made, and the batch is staged, flushed and rebuilt after the callback returns, and before a call that
    /// needs an earlier call's merge of classes rebuilt. Reads are not available; the scope's own members refuse calls
    /// while the batch is open. Valid only during the batch (<see cref="ObjectDisposedException"/> afterwards).
    /// </summary>
    /// <remarks>
    /// Every call enters the scope's thread domain for its duration: from the thread that called
    /// <see cref="Scope.Write"/> it is re-entrant, and from any other thread it throws
    /// <see cref="InvalidOperationException"/> instead of interleaving with the batch, which it rejects:
    /// <see cref="Scope.Write"/> then writes nothing more. In any other call that throws, the fact that failed keeps
    /// what it staged before it failed, as egglog's failed command does: the terms its calls made and what its primitives
    /// wrote, but not its own write, unless what failed is a write its primitives made, which alone is dropped, or the
    /// rebuild after the fact, whose merges made two rows of a function without a lattice meet with different values,
    /// which keeps one of the rows and everything the fact staged; and the batch's other facts stand, the call's own
    /// earlier ones included. The batch
    /// flushes before a call that needs what an earlier call's merge of classes makes, as egglog's next command runs after
    /// the last one's rebuild (see <see cref="Scope.Write"/>).
    /// </remarks>
    public sealed class ScopeWriter
    {

        readonly HostBatch batch;
        volatile bool closed;

        /// <summary>
        /// Initializes a writer for <paramref name="batch"/>.
        /// </summary>
        /// <param name="scope">The scope written.</param>
        /// <param name="batch">The batch.</param>
        internal ScopeWriter(Scope scope, HostBatch batch)
        {
            Scope = scope;
            this.batch = batch;
        }

        /// <summary>
        /// Gets the scope written.
        /// </summary>
        public Scope Scope { get; }

        /// <summary>
        /// Adds ground facts to the batch (see <see cref="Scope.Assume"/>).
        /// </summary>
        /// <param name="facts">The facts.</param>
        /// <exception cref="ArgumentException">A fact is not a write; or a table or column type it uses, a function
        /// value's target and the types that target takes or returns included, belongs to another graph or was defined
        /// inside a push level that has been popped.</exception>
        /// <exception cref="FactConflictException">A function without a lattice would get a second value from the facts,
        /// and the fact that fails keeps the terms it made, but not its write; or a merge of the fact made two of its rows
        /// meet with different values or classes, and the fact stands, the rebuild keeping one of the rows.</exception>
        /// <exception cref="InvalidOperationException">The call came from another thread, or from a user delegate the
        /// engine invoked.</exception>
        /// <exception cref="ObjectDisposedException">The batch has ended.</exception>
        public void Assume(params ReadOnlySpan<Fact> facts)
        {
            Enter();
            try
            {
                foreach (var fact in facts)
                    batch.PlanFact(fact ?? throw new ArgumentNullException(nameof(facts), "A fact is null."));
            }
            finally
            {
                Scope.Guard.Exit();
            }
        }

        /// <summary>
        /// Gets the class of a term: an existing class, or a fresh id that names the new class once the batch commits.
        /// Usable in later calls of the same batch; use <see cref="Scope.Find{TSort}(TSort)"/> for the canonical member
        /// afterwards.
        /// </summary>
        /// <typeparam name="TSort">The sort.</typeparam>
        /// <param name="term">The term.</param>
        /// <returns>The class, valid in this batch and, once it commits, in the scope.</returns>
        /// <exception cref="ArgumentException">A subterm reads a function, computes, is a variable, or holds a class
        /// value this scope cannot use; or a table or column type the term uses, a function value's target and the
        /// types that target takes or returns included, belongs to another graph or was defined inside a push level
        /// that has been popped.</exception>
        /// <exception cref="InvalidOperationException">The call came from another thread, or from a user delegate the
        /// engine invoked.</exception>
        /// <exception cref="ObjectDisposedException">The batch has ended.</exception>
        public TSort Make<TSort>(ConstructorTerm<TSort> term) where TSort : struct, ISort<TSort>
        {
            Enter();
            try
            {
                ArgumentNullException.ThrowIfNull(term);
                return TSort.FromId(new ClassId(batch.PlanTerm(term), batch.Origin));
            }
            finally
            {
                Scope.Guard.Exit();
            }
        }

        /// <summary>
        /// Adds a union to the batch.
        /// </summary>
        /// <typeparam name="TSort">The sort.</typeparam>
        /// <param name="a">One class.</param>
        /// <param name="b">The other class.</param>
        /// <exception cref="ArgumentException">A class value is not usable in this scope.</exception>
        /// <exception cref="FactConflictException">The union merged two keys of a function without a lattice that hold
        /// different values, or two different classes: the union stands, flushed and rebuilt, and the rebuild keeps one of
        /// the rows, as egglog's.</exception>
        /// <exception cref="InvalidOperationException">The call came from another thread, or from a user delegate the
        /// engine invoked.</exception>
        /// <exception cref="ObjectDisposedException">The batch has ended.</exception>
        public void Union<TSort>(TSort a, TSort b) where TSort : struct, ISort<TSort>
        {
            Enter();
            try
            {
                var x = ClassChecks.Require(Scope, a.Id, nameof(a), batch.Origin);
                var y = ClassChecks.Require(Scope, b.Id, nameof(b), batch.Origin);
                batch.PlanUnion(x, y);
            }
            finally
            {
                Scope.Guard.Exit();
            }
        }

        /// <summary>
        /// Adds the subsumption of a ground constructor term to the batch (see <see
        /// cref="Scope.Subsume{TSort}(ConstructorTerm{TSort})"/>). A term the batch makes, before or after this call,
        /// is made subsumed.
        /// </summary>
        /// <typeparam name="TSort">The sort.</typeparam>
        /// <param name="term">The term: an application of a subsumable constructor (<see
        /// cref="ConstructorOptions.Subsumable"/>).</param>
        /// <exception cref="ArgumentException">The constructor is not subsumable; a subterm reads a function, computes,
        /// is a variable, or holds a class value this scope cannot use; or a table or column type the term uses, a
        /// function value's target and the types that target takes or returns included, belongs to another graph or was
        /// defined inside a push level that has been popped.</exception>
        /// <exception cref="InvalidOperationException">The call came from another thread, or from a user delegate the
        /// engine invoked.</exception>
        /// <exception cref="ObjectDisposedException">The batch has ended.</exception>
        public void Subsume<TSort>(ConstructorTerm<TSort> term) where TSort : struct, ISort<TSort>
        {
            Enter();
            try
            {
                ArgumentNullException.ThrowIfNull(term);
                batch.PlanSubsume(term);
            }
            finally
            {
                Scope.Guard.Exit();
            }
        }

        /// <summary>
        /// Adds the subsumption of ground relation rows to the batch (see <see cref="Scope.Subsume(ReadOnlySpan{Fact})"/>). A row
        /// the batch inserts, before or after this call, is inserted subsumed.
        /// </summary>
        /// <param name="rows">The rows, of subsumable relations (<see cref="RelationOptions.Subsumable"/>).</param>
        /// <exception cref="ArgumentException">A fact is not a relation row of the scope written, a relation is not
        /// subsumable, or a term in a row is not ground or holds a class value this scope cannot use; or a table or
        /// column type a row uses, a function value's target and the types that target takes or returns included,
        /// belongs to another graph or was defined inside a push level that has been popped.</exception>
        /// <exception cref="InvalidOperationException">The call came from another thread, or from a user delegate the
        /// engine invoked.</exception>
        /// <exception cref="ObjectDisposedException">The batch has ended.</exception>
        public void Subsume(params ReadOnlySpan<Fact> rows)
        {
            Enter();
            try
            {
                foreach (var row in rows)
                    batch.PlanSubsume(row ?? throw new ArgumentNullException(nameof(rows), "A fact is null."));
            }
            finally
            {
                Scope.Guard.Exit();
            }
        }

        /// <summary>
        /// Ends the batch's calls.
        /// </summary>
        internal void Close() => closed = true;

        /// <summary>
        /// Enters the scope's thread domain for one call and brings the scope up to date (<see cref="Scope.CatchUp"/>).
        /// A refusal while the batch is open rejects the batch; a call after the batch ended changes nothing. The
        /// batch's end is checked again once the domain is entered: the batch's thread closes the writer before it
        /// leaves the domain, so a call from another thread that waited out the batch sees it ended instead of planning
        /// into a committed batch. Cost: beyond the guard and the engine's own catch-up, one volatile read of the
        /// recorded failure in a child.
        /// </summary>
        /// <exception cref="InvalidOperationException">The call came from another thread, or from a user delegate the
        /// engine invoked.</exception>
        /// <exception cref="ObjectDisposedException">The batch has ended.</exception>
        void Enter()
        {
            if (closed)
            {
                EngineCallMarker.ThrowIfActive();
                throw new ObjectDisposedException(nameof(ScopeWriter), "The Write batch has ended.");
            }

            try
            {
                EngineCallMarker.ThrowIfActive();
                Scope.EnterGuard();
            }
            catch
            {
                batch.Reject();
                throw;
            }

            if (closed)
            {
                Scope.Guard.Exit();
                throw new ObjectDisposedException(nameof(ScopeWriter), "The Write batch has ended.");
            }

            // The catch-up flushes and rebuilds what the callback's calls since the batch's last call left pending in
            // this scope, and takes a failure, so that the call is planned against the scope as it stands.
            try
            {
                Scope.CatchUp();
            }
            catch
            {
                Scope.Guard.Exit();
                batch.Reject();
                throw;
            }
        }

    }

}
