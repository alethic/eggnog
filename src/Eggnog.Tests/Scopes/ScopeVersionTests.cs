using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Scopes
{

    /// <summary>
    /// <see cref="Scope.Version"/> of a child of frozen scopes: a union of the child's that rewrites rows its ancestors
    /// hold is the child's own change.
    /// </summary>
    public sealed class ScopeVersionTests
    {

        /// <summary>
        /// The scope's own union over rows an ancestor already holds: the copies it makes are its own change.
        /// </summary>
        [Fact]
        public void AUnionOverAnAncestorsRowsMovesVersion()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var b = t.Root.Make(t.B.Of());
            t.Root.Freeze();
            var outer = t.Root.CreateChild();
            outer.Assume(t.Tag.Of(a), t.Tag.Of(b));
            outer.Freeze();
            var inner = outer.CreateChild();
            var version = inner.Version;

            inner.Union(a, b);
            Assert.NotEqual(version, inner.Version);
            Assert.Equal(1, inner.CountRows(t.Tag));
        }

    }

}
