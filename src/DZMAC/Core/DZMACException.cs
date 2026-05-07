using System;
using System.Runtime.Serialization;

namespace Dzmac.Core
{
    /// <summary>
    ///     Library-specific exceptions
    /// </summary>
    internal sealed class dzmacException : Exception
    {
        /// <inheritdoc />
        public dzmacException() : base()
        {
        }

        /// <inheritdoc />
        public dzmacException(string message) : base(message)
        {
        }

        /// <inheritdoc />
        public dzmacException(string message, Exception innerException) : base(message, innerException)
        {
        }

        /// <inheritdoc />
        /// <exception cref="SerializationException"></exception>
        public dzmacException(SerializationInfo info, StreamingContext context) : base(info, context)
        {
        }
    }
}