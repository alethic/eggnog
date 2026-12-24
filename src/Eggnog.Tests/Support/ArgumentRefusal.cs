using System;

namespace Eggnog.Tests.Support
{

    /// <summary>
    /// The message of an <see cref="ArgumentException"/> as a test compares it: the exception's own message with the
    /// name of the parameter it refuses, which the exception appends in the runtime's words.
    /// </summary>
    internal static class ArgumentRefusal
    {

        /// <summary>
        /// Gets the message of an <see cref="ArgumentException"/> of <paramref name="message"/> for a parameter.
        /// </summary>
        /// <param name="message">The exception's own message.</param>
        /// <param name="parameter">The parameter's name.</param>
        /// <returns>The message with the parameter's name.</returns>
        public static string Message(string message, string parameter) => new ArgumentException(message, parameter).Message;

    }

}
