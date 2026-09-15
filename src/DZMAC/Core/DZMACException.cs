using System;
using System.Runtime.Serialization;

namespace Dzmac.Core
{
    /// <summary>
    ///     Library-specific exceptions
    /// </summary>
    internal sealed class DzmacException : Exception
    {
        /// <inheritdoc />
        public DzmacException() : base()
        {
        }

        /// <inheritdoc />
        public DzmacException(string message) : base(message)
        {
        }

        /// <inheritdoc />
        public DzmacException(string message, Exception innerException) : base(message, innerException)
        {
        }

        /// <inheritdoc />
        /// <exception cref="SerializationException"></exception>
        public DzmacException(SerializationInfo info, StreamingContext context) : base(info, context)
        {
        }
    }
}