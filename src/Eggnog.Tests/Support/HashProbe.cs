using System;
using System.Globalization;

namespace Eggnog.Tests.Support
{

    /// <summary>
    /// A host value whose <see cref="GetHashCode"/> calls back into the test, so that a test runs code where the graph
    /// hashes a value: a rule's constant, interned while the rule is defined, under the graph's definition lock and
    /// with no marker set. Equal by <see cref="Key"/>; register it with <c>Values.Register&lt;HashProbe&gt;</c>.
    /// </summary>
    internal sealed class HashProbe : IEquatable<HashProbe>
    {

        readonly Action? onHash;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="key">The key, which equality and the hash use.</param>
        /// <param name="onHash">Called each time the value is hashed; <c>null</c> for nothing.</param>
        public HashProbe(int key, Action? onHash = null)
        {
            Key = key;
            this.onHash = onHash;
        }

        /// <summary>
        /// Gets the key.
        /// </summary>
        public int Key { get; }

        /// <inheritdoc />
        public bool Equals(HashProbe? other) => other is not null && other.Key == Key;

        /// <inheritdoc />
        public override bool Equals(object? obj) => Equals(obj as HashProbe);

        /// <summary>
        /// Calls the callback, then returns the key.
        /// </summary>
        /// <returns>The key.</returns>
        public override int GetHashCode()
        {
            onHash?.Invoke();
            return Key;
        }

        /// <inheritdoc />
        public override string ToString() => Key.ToString(CultureInfo.InvariantCulture);

    }

}
