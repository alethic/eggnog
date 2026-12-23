using System;

using Eggnog.Tests.Support;

using Xunit;

namespace Eggnog.Tests.Extraction
{

    /// <summary>
    /// The extractor on terms of any depth, which it wraps without recursing once per level, and its staleness when a
    /// constructor defined after it gets rows, which it would otherwise miss. Across a pop of the root: every extractor
    /// made before it is stale, a constructor defined again after it extracts, and a term extracted inside the level
    /// answers from what its extraction kept, its classes judged as classes of the popped level.
    /// </summary>
    public sealed class ExtractorRobustnessTests
    {

        const int Depth = 100_000;

        const string Stale = "The e-graph changed since the extractor was created; create a new one.";

        /// <summary>
        /// A chain of 100,000 <c>Wrap</c>s over <c>A</c> extracts, as its cheapest term, its variants and its cost, on a
        /// test thread's ordinary stack: the library wraps the engine's term on a stack of its own.
        /// </summary>
        [Fact]
        public void ATermOfAnyDepthExtracts()
        {
            var t = new NodeTheory();
            var top = default(Node);
            t.Root.Write(w =>
            {
                top = w.Make(t.A.Of());
                for (var i = 0; i < Depth; i++)
                    top = w.Make(t.Wrap.Of(top));
            });

            var term = t.Root.Extract(top);
            var variants = t.Root.ExtractVariants(top, 2);

            var depth = 0;
            for (var node = term; node.Is(t.Wrap); node = node.Child(0))
                depth++;

            Assert.Equal(Depth, depth);
            Assert.Equal<ulong>(Depth + 1, term.Cost);
            Assert.True(term.Mentions(t.A));
            Assert.Equal(term.Cost, Assert.Single(variants).Cost);
            Assert.StartsWith("(Wrap (Wrap ", term.ToString());
        }

        /// <summary>
        /// A constructor defined after the extractor leaves it usable while it has no rows; once it has one, the extractor,
        /// which reads only the constructors it saw, throws as stale instead of answering the dearer term, and a new one
        /// answers the cheaper.
        /// </summary>
        [Fact]
        public void AConstructorDefinedLaterMakesTheExtractorStaleOnceItHasRows()
        {
            var graph = new EGraph();
            graph.DefineSort<Node>("Node");
            var dear = graph.DefineConstructor<Node>("Dear", cost: 10);
            var x = graph.Root.Make(dear.Of());
            var extractor = graph.Root.CreateExtractor();
            var cheap = graph.DefineConstructor<Node>("Cheap", cost: 1);

            Assert.Equal("(Dear)", extractor.Extract(x).ToString());

            graph.Root.Assume(cheap.Of().Is(x));

            var e = Assert.Throws<InvalidOperationException>(() => extractor.Extract(x));
            Assert.Contains("'Cheap' was defined after the extractor was created", e.Message);
            Assert.Throws<InvalidOperationException>(() => extractor.TryGetCost(x, out _));
            Assert.Throws<InvalidOperationException>(() => extractor.ExtractVariants(x, 2));
            Assert.Equal("(Cheap)", graph.Root.Extract(x).ToString());
        }

        /// <summary>
        /// The same in a child: a constructor defined once the root is frozen, with a row in the child, makes the child's
        /// extractor stale.
        /// </summary>
        [Fact]
        public void AConstructorDefinedLaterMakesAChildsExtractorStale()
        {
            var graph = new EGraph();
            graph.DefineSort<Node>("Node");
            var dear = graph.DefineConstructor<Node>("Dear", cost: 10);
            var x = graph.Root.Make(dear.Of());
            graph.Root.Freeze();
            var child = graph.Root.CreateChild();
            var extractor = child.CreateExtractor();
            var cheap = graph.DefineConstructor<Node>("Cheap", cost: 1);

            Assert.Equal("(Dear)", extractor.Extract(x).ToString());

            child.Assume(cheap.Of().Is(x));

            Assert.Throws<InvalidOperationException>(() => extractor.Extract(x));
            Assert.Equal("(Cheap)", child.Extract(x).ToString());
            Assert.Equal("(Dear)", graph.Root.CreateExtractor().Extract(x).ToString());
        }

        /// <summary>
        /// A later constructor that extraction may not use leaves the extractor usable, rows and all.
        /// </summary>
        [Fact]
        public void ALaterUnextractableConstructorLeavesTheExtractorUsable()
        {
            var graph = new EGraph();
            graph.DefineSort<Node>("Node");
            var dear = graph.DefineConstructor<Node>("Dear", cost: 10);
            var x = graph.Root.Make(dear.Of());
            var extractor = graph.Root.CreateExtractor();
            var hidden = graph.DefineConstructor<Node>("Hidden", cost: 1, options: new ConstructorOptions { Unextractable = true });

            graph.Root.Assume(hidden.Of().Is(x));

            Assert.Equal("(Dear)", extractor.Extract(x).ToString());
        }

        /// <summary>
        /// A constructor defined inside a push level goes at its pop, and defined again after it under its name it
        /// extracts, through an extractor made after the definition: the pop puts back the catalog of constructors that
        /// extraction reads, which would otherwise hold the name.
        /// </summary>
        [Fact]
        public void AConstructorRedefinedAfterAPopExtracts()
        {
            var graph = new EGraph();
            graph.DefineSort<Node>("Node");
            graph.Push();
            var inside = graph.DefineConstructor<Node>("C");
            graph.Root.Make(inside.Of());
            graph.Pop();

            var again = graph.DefineConstructor<Node>("C");
            var x = graph.Root.Make(again.Of());
            var term = graph.Root.CreateExtractor().Extract(x);

            Assert.Equal("(C)", term.ToString());
            Assert.True(term.Is(again));
            Assert.Equal(1UL, term.Cost);
            var refused = Assert.Throws<ArgumentException>(() => graph.Root.Make(inside.Of()));
            Assert.Equal("Table 'C' was defined inside a push level that has been popped.", refused.Message);
        }

        /// <summary>
        /// An extractor made before a push level, or inside it before or after a write, is stale once the level is
        /// popped, whatever it is passed: a class made before the push, a class the level made, and a class of a
        /// constructor defined after the pop, which would otherwise meet the refusal of the class or of the
        /// constructor, are each refused as the restore, with the engine extractor's text for one. An extractor made
        /// after the pop extracts, the constructor defined after the pop included.
        /// </summary>
        [Fact]
        public void ExtractorsMadeBeforeOrInsideALevelAreStaleAfterItsPop()
        {
            var t = new NodeTheory();
            var a = t.Root.Make(t.A.Of());
            var before = t.Root.CreateExtractor();
            t.Graph.Push();
            var insideFirst = t.Root.CreateExtractor();
            var made = t.Root.Make(t.Wrap.Of(a));
            var insideAfter = t.Root.CreateExtractor();
            Assert.Equal("(Wrap (A))", insideAfter.Extract(made).ToString());
            t.Graph.Pop();

            var c = t.Graph.DefineConstructor<Node>("C");
            var x = t.Root.Make(c.Of());
            Assert.Equal(made, x);
            foreach (var extractor in new[] { before, insideFirst, insideAfter })
            {
                foreach (var root in new[] { a, made, x })
                {
                    Assert.Equal(Stale, Assert.Throws<InvalidOperationException>(() => extractor.Extract(root)).Message);
                    Assert.Equal(Stale, Assert.Throws<InvalidOperationException>(() => extractor.TryGetCost(root, out _)).Message);
                    Assert.Equal(Stale, Assert.Throws<InvalidOperationException>(() => extractor.ExtractVariants(root, 2)).Message);
                }
            }

            var after = t.Root.CreateExtractor();
            Assert.Equal("(C)", after.Extract(x).ToString());
            Assert.Equal("(A)", after.Extract(a).ToString());
            Assert.Throws<ArgumentException>(() => after.Extract(made));
        }

        /// <summary>
        /// A term extracted inside a push level answers after its pop from what the extraction kept, though the pop
        /// gave out again the ids the level took and dropped the type registered there: a subterm's class carries the
        /// origin of the extraction, so a class the level made is refused, as an argument's value and as a match's
        /// binding, with the popped text, though a class made after the pop holds its cell; a vector the level interned
        /// and a value of the type registered there are the values extraction decoded; and the term renders as it did.
        /// </summary>
        [Fact]
        public void ATermExtractedInsideALevelAnswersAfterItsPopFromWhatItsExtractionKept()
        {
            var t = new NodeTheory();
            t.Graph.Values.RegisterVec<Node>();
            var bag = t.Graph.DefineRelation<Vec<Node>>("bag");
            var a = t.Root.Make(t.A.Of());

            t.Graph.Push();
            t.Graph.Values.Register<Opaque>("Opaque");
            var boxed = t.Graph.DefineConstructor<Node, Vec<Node>, Opaque, Node>("Boxed");
            var made = t.Root.Make(t.B.Of());
            var vec = Vec.Of([a, made]);
            var top = t.Root.Make(boxed.Of(made, vec, new Opaque(5)));
            var term = t.Root.Extract(top);
            var text = term.ToString();
            Assert.Equal(vec, term.Value<Vec<Node>>(1));
            t.Graph.Pop();

            // A class and vectors made after the pop take the cells the level gave out.
            var next = t.Root.Make(t.Lit.Of(1L));
            Assert.Equal(made, next);
            t.Root.Assume(bag.Of(Vec.Of([a])), bag.Of(Vec.Of([a, a])), bag.Of(Vec.Of([next, a])));

            var popped = Refused($"class {made.Id} was made inside a push level that has been popped, which gives its id out again", "a");
            Assert.Equal(popped, Assert.Throws<ArgumentException>(() => t.Root.Union(term.Value<Node>(0), a)).Message);
            Assert.True(term.TryMatch(boxed, out ExtractedArgument<Node> first, out ExtractedArgument<Vec<Node>> second, out ExtractedArgument<Opaque> third));
            Assert.Equal(popped, Assert.Throws<ArgumentException>(() => t.Root.Union(first.Value, a)).Message);
            Assert.Equal(popped, Assert.Throws<ArgumentException>(() => t.Root.Union(Node.FromId(term.Child(0).Class), a)).Message);
            Assert.Equal(vec, term.Value<Vec<Node>>(1));
            Assert.Equal(vec, second.Value);
            Assert.Equal(new Opaque(5), term.Value<Opaque>(2));
            Assert.Equal(new Opaque(5), third.Value);
            Assert.Equal(text, term.ToString());
        }

        /// <summary>
        /// The message of an <see cref="ArgumentException"/> of <paramref name="message"/> for a parameter.
        /// </summary>
        /// <param name="message">The exception's own message.</param>
        /// <param name="parameter">The parameter's name.</param>
        /// <returns>The message with the parameter's name.</returns>
        static string Refused(string message, string parameter) => new ArgumentException(message, parameter).Message;

    }

}
