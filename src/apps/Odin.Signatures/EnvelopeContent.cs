using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;

namespace Odin.Signatures
{
    /// <summary>
    /// One entry of an envelope's Contents: one stream of bytes (a file, or one payload of a Homebase file)
    /// by its name, hash and length. The hash is SHA-256 over the nonce followed by the bytes.
    /// </summary>
    [JsonConverter(typeof(SignedEnvelopePartJsonConverter<EnvelopeContent>))]
    public class EnvelopeContent
    {
        public const int NonceLength = 32;
        public const int HashLength = 32;

        /// <summary>What the entry is, for people and apps: a file name or a payload's name.</summary>
        public string Name { get; set; }

        public byte[] ContentHash { get; set; }

        public string ContentHashAlgorithm { get; set; }

        public long ContentLength { get; set; }

        public byte[] ContentNonce { get; set; }

        public EnvelopeContent()
        {
            // For reading
        }

        /// <summary>Makes the entry for a stream of bytes, with a new random nonce unless one is given.</summary>
        public EnvelopeContent(string name, Stream content, byte[] nonce = null)
        {
            if (content == null)
                throw new ArgumentNullException(nameof(content));

            Name = name ?? throw new ArgumentNullException(nameof(name));
            ContentNonce = nonce ?? ByteArrayUtil.GetRndByteArray(NonceLength);
            ContentHashAlgorithm = HashUtil.SHA256Algorithm;
            (ContentHash, ContentLength) = HashUtil.StreamSHA256(content, ContentNonce);

            ThrowIfProblem("The content");
        }

        /// <summary>
        /// Checks a stream of bytes against this entry: true when it is exactly the bytes the entry stands for.
        /// </summary>
        public bool Matches(Stream content)
        {
            if (content == null)
                throw new ArgumentNullException(nameof(content));

            if (FindProblem("The content") != null)
                return false;

            var (hash, length) = HashUtil.StreamSHA256(content, ContentNonce);
            return length == ContentLength && ByteArrayUtil.EquiByteArrayCompare(hash, ContentHash);
        }

        public bool Matches(byte[] content)
        {
            if (content == null)
                throw new ArgumentNullException(nameof(content));

            using var stream = new MemoryStream(content);
            return Matches(stream);
        }

        /// <summary>What is wrong with the entry, or null when it is fine.</summary>
        internal string FindProblem(string where)
        {
            if (Name == null)
                return $"{where} has no Name";
            if (ContentHashAlgorithm != HashUtil.SHA256Algorithm)
                return $"{where} has the ContentHashAlgorithm {ContentHashAlgorithm}; the one known is {HashUtil.SHA256Algorithm}";
            if (ContentHash == null || ContentHash.Length != HashLength)
                return $"{where} needs a ContentHash of {HashLength} bytes";
            if (ContentNonce == null || ContentNonce.Length != NonceLength)
                return $"{where} needs a ContentNonce of {NonceLength} bytes";
            if (ContentLength < 0)
                return $"{where} has a ContentLength that is not a length";
            return null; // the upper end of the range is checked with the envelope's other numbers
        }

        private void ThrowIfProblem(string where)
        {
            var problem = FindProblem(where);
            if (problem != null)
                throw new SignedEnvelopeException(problem);
        }

        internal SortedDictionary<string, object> ToCanonicalObject()
        {
            return new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                { nameof(Name), Name },
                { nameof(ContentHash), Convert.ToBase64String(ContentHash) },
                { nameof(ContentHashAlgorithm), ContentHashAlgorithm },
                { nameof(ContentLength), ContentLength },
                { nameof(ContentNonce), Convert.ToBase64String(ContentNonce) }
            };
        }

        internal static EnvelopeContent FromCanonicalObject(object value, string where)
        {
            var members = new Members(value, where,
                nameof(Name), nameof(ContentHash), nameof(ContentHashAlgorithm), nameof(ContentLength), nameof(ContentNonce));

            return new EnvelopeContent
            {
                Name = members.Text(nameof(Name)),
                ContentHash = members.Base64(nameof(ContentHash)),
                ContentHashAlgorithm = members.Text(nameof(ContentHashAlgorithm)),
                ContentLength = members.Number(nameof(ContentLength)),
                ContentNonce = members.Base64(nameof(ContentNonce))
            };
        }
    }
}
