using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;

namespace Eggnog
{

    /// <summary>
    /// The order in which egglog interns the literals of a command or of a rule's head. It lowers each to core actions
    /// (src/core.rs, <c>to_core_actions</c>), each application or computation a <c>let</c> before what uses it, and
    /// interns the literals as it compiles them, before it evaluates any. So a call's literal arguments come after
    /// those of the calls among its arguments, and a fact's own literals after every call in it: <c>(F "a" (G "b")
    /// "c")</c> interns <c>"b"</c>, <c>"a"</c>, <c>"c"</c>, and <c>(set (f "k") (g "v"))</c> <c>"v"</c> before
    /// <c>"k"</c>. The literals of a rule's body, which come before its head's, are in the order of the atoms it is
    /// lowered to (<see cref="ProgramBuilder"/>). A constant egglog has no literal for, a container, a <c>BigInt</c> or
    /// a <c>BigRat</c>, is the call it renders as, <c>(set-of "a" "b")</c>, <c>(from-string "123")</c> or <c>(bigrat
    /// (from-string "3") (from-string "4"))</c>: the walks take its parts as that call's literal arguments, and leave
    /// the constant itself to the call's evaluation, as egglog makes the container or the number when it runs the call.
    /// Each walk calls <c>constant</c> on the plain constants in that order, a constant met again included.
    /// </summary>
    internal sealed class LiteralOrder
    {

        readonly Action<TermShape> constant;
        readonly Func<TermShape, TermShape[]?> parts;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="constant">Called on each plain constant, in order.</param>
        /// <param name="parts">Gets the parts of a constant that is a call (<see cref="Parts"/>), or <c>null</c> for a
        /// plain one.</param>
        public LiteralOrder(Action<TermShape> constant, Func<TermShape, TermShape[]?> parts)
        {
            this.constant = constant;
            this.parts = parts;
        }

        /// <summary>
        /// Gets the parts of a constant egglog writes as a call, the call's arguments in order: a set's, a vector's or a
        /// multiset's elements, a pair's two, a map's keys and values in key order, a <c>BigInt</c>'s decimal string, a
        /// <c>BigRat</c>'s numerator and denominator, each a <c>BigInt</c>; <c>null</c> for a plain constant. egglog
        /// writes a map as a chain of <c>map-insert</c>s, and a rule's body takes it as one (<see
        /// cref="ProgramBuilder"/>). The walks here take it as one call of all its parts, which orders the parts that
        /// are calls themselves otherwise.
        /// </summary>
        /// <param name="type">The constant's column type.</param>
        /// <param name="value">The constant.</param>
        /// <param name="values">The graph's value store, for a <c>BigInt</c>'s string.</param>
        /// <returns>The parts, or <c>null</c>.</returns>
        public static TermShape[]? Parts(ColumnType type, object value, ValueStore values)
        {
            if (type is IContainerColumnType container)
            {
                var list = new List<(ColumnType Type, object Value)>();
                container.AppendLiteralParts(value, list);
                var shapes = new TermShape[list.Count];
                for (var i = 0; i < shapes.Length; i++)
                    shapes[i] = Constant(list[i].Type, list[i].Value);

                return shapes;
            }

            if (type.ClrType == typeof(BigInteger))
                return [Constant(values.TypeOf<string>(), ((BigInteger)value).ToString(CultureInfo.InvariantCulture))];

            if (type.ClrType == typeof(BigRational))
            {
                var rational = (BigRational)value;
                var integers = values.TypeOf<BigInteger>();
                return [Constant(integers, rational.Numerator), Constant(integers, rational.Denominator)];
            }

            return null;
        }

        /// <summary>
        /// Walks the literals of an application or a computation, as egglog's <c>let</c> for it interns them: those of
        /// the calls among its arguments first, then its own literal arguments, in order. A constant that is a call
        /// walks as one; nothing for a plain constant or a variable.
        /// </summary>
        /// <param name="shape">The term.</param>
        public void Call(TermShape shape)
        {
            switch (shape.Kind)
            {
                case TermShapeKind.Variable:
                    return;
                case TermShapeKind.Constant:
                    if (parts(shape) is { } called)
                        Node(called);

                    return;
                default:
                    Node(Shapes(shape.Arguments));
                    return;
            }
        }

        /// <summary>
        /// Walks the literals of an action over a row: a relation's row, a function's write, a deletion or a subsumption.
        /// The calls among its keys and its value first, in order, then the keys' literals, then the value's.
        /// </summary>
        /// <param name="keys">The row's keys.</param>
        /// <param name="value">A function's written value; <c>null</c> for any other action.</param>
        public void Action(Term[] keys, TermShape? value)
        {
            foreach (var key in keys)
                Call(key.Shape);

            if (value is { } computed)
                Call(computed);

            foreach (var key in keys)
                Own(key.Shape);

            if (value is { } literal)
                Own(literal);
        }

        /// <summary>
        /// Walks the literals of a written fact, a command's or a rule head's: a relation's row; an equality with a
        /// function's application, the write of its value; any other equality, a union; or a call run for its effect,
        /// the let egglog lowers it to.
        /// </summary>
        /// <param name="fact">The fact.</param>
        public void Write(Fact fact)
        {
            switch (fact)
            {
                case RelationFact relation:
                    Action(relation.Arguments, null);
                    break;
                case EqualityFact equality when IsFunctionApplication(equality.Left.Shape):
                    Action(equality.Left.Shape.Arguments, equality.Right.Shape);
                    break;
                case EqualityFact equality when IsFunctionApplication(equality.Right.Shape):
                    Action(equality.Right.Shape.Arguments, equality.Left.Shape);
                    break;
                case EqualityFact equality:
                    Call(equality.Left.Shape);
                    Call(equality.Right.Shape);
                    Own(equality.Left.Shape);
                    Own(equality.Right.Shape);
                    break;
                case ExistsFact exists:
                    Call(exists.Application.Shape);
                    break;
            }
        }

        /// <summary>
        /// Walks the literals of a call of <paramref name="arguments"/>: the calls among them first, then the plain
        /// constants.
        /// </summary>
        void Node(TermShape[] arguments)
        {
            foreach (var argument in arguments)
                Call(argument);

            foreach (var argument in arguments)
                Own(argument);
        }

        /// <summary>
        /// Calls <see cref="constant"/> on a plain constant; nothing for a constant that is a call, or any other shape.
        /// </summary>
        void Own(TermShape shape)
        {
            if (shape.Kind == TermShapeKind.Constant && parts(shape) is null)
                constant(shape);
        }

        /// <summary>
        /// Gets the shapes of terms.
        /// </summary>
        static TermShape[] Shapes(Term[] terms)
        {
            var shapes = new TermShape[terms.Length];
            for (var i = 0; i < shapes.Length; i++)
                shapes[i] = terms[i].Shape;

            return shapes;
        }

        /// <summary>
        /// Makes the shape of a constant of a column type.
        /// </summary>
        static TermShape Constant(ColumnType type, object value) =>
            new(TermShapeKind.Constant, type.ClrType, null, null, type, value, null, null, Array.Empty<Term>());

        /// <summary>
        /// Gets whether a shape applies a function, whose application an equality writes.
        /// </summary>
        static bool IsFunctionApplication(TermShape shape) =>
            shape.Kind == TermShapeKind.Application && shape.Table!.Kind == TableKind.Function;

    }

}
