using System;

namespace Odin.Signatures
{
    /// <summary>
    /// The library refuses: a JSON it will not read as a signed envelope, a value the format does not
    /// allow, or a signature or closure the rules do not permit. The message says which.
    /// </summary>
    public class SignedEnvelopeException : Exception
    {
        public SignedEnvelopeException(string message) : base(message)
        {
        }
    }
}
