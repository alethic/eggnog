using System;
using System.Collections.Generic;
using System.Linq;

namespace Eggnog.Tests.Support
{

    /// <summary>
    /// A list or an atom of a rule body written as egglog's program text.
    /// </summary>
    /// <param name="Atom">An atom's text; <c>null</c> for a list.</param>
    /// <param name="Items">A list's items; none for an atom.</param>
    internal sealed record BodyNode(string? Atom, IReadOnlyList<BodyNode> Items)
    {

        /// <summary>
        /// Reads the facts of a body.
        /// </summary>
        /// <param name="text">The body, such as <c>(R x) (= z (f y))</c>.</param>
        /// <returns>The facts.</returns>
        public static IReadOnlyList<BodyNode> Read(string text)
        {
            var lists = new Stack<List<BodyNode>>();
            lists.Push(new List<BodyNode>());
            foreach (var token in text.Replace("(", " ( ").Replace(")", " ) ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token == "(")
                {
                    lists.Push(new List<BodyNode>());
                }
                else if (token == ")")
                {
                    var items = lists.Pop();
                    lists.Peek().Add(new BodyNode(null, items));
                }
                else
                {
                    lists.Peek().Add(new BodyNode(token, Array.Empty<BodyNode>()));
                }
            }

            return lists.Pop();
        }

        /// <summary>
        /// Gets the atoms under this node, in order, repeats included.
        /// </summary>
        /// <returns>The atoms' texts.</returns>
        public IEnumerable<string> Atoms() => Atom is not null ? [Atom] : Items.SelectMany(item => item.Atoms());

    }

}
