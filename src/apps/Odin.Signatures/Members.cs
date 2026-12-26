using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core.Identity;
using Odin.Core.Time;

namespace Odin.Signatures
{
    /// <summary>
    /// Reads the members of an object that <see cref="CanonicalJson.Parse"/> returned, and refuses what the
    /// format does not hold: a missing member, a member of the wrong kind, a member the version does not know.
    /// </summary>
    internal sealed class Members
    {
        private readonly SortedDictionary<string, object> _members;
        private readonly string _where;

        public Members(object value, string where, params string[] known)
        {
            _where = where;
            _members = value as SortedDictionary<string, object> ??
                       throw new SignedEnvelopeException($"{where} has to be an object");

            var unknown = _members.Keys.FirstOrDefault(name => !known.Contains(name, StringComparer.Ordinal));
            if (unknown != null)
                throw new SignedEnvelopeException($"{where} has the member {unknown}, which this version of the format does not know");
        }

        public bool Has(string name) => _members.ContainsKey(name);

        public object Value(string name)
        {
            if (!_members.TryGetValue(name, out var value))
                throw new SignedEnvelopeException($"{_where} has no {name}");
            return value;
        }

        public string Text(string name)
        {
            return Value(name) as string ?? throw new SignedEnvelopeException($"{_where}.{name} has to be text");
        }

        public string OptionalText(string name) => Has(name) ? Text(name) : null;

        public long Number(string name)
        {
            return Value(name) as long? ?? throw new SignedEnvelopeException($"{_where}.{name} has to be a whole number");
        }

        /// <summary>The Version member, which is required and has to be the one version the reader knows.</summary>
        public int Version(int known)
        {
            var version = Number("Version");
            if (version != known)
                throw new SignedEnvelopeException($"{_where} has the version {version}; the one known is {known}");
            return known;
        }

        /// <summary>
        /// A time written as text in the one spelling (see <see cref="IsoTime"/>). A number, another spelling of
        /// the same time and a time that does not exist are refused.
        /// </summary>
        public UnixTimeUtc Time(string name)
        {
            if (Value(name) is string text && IsoTime.TryRead(text, out var time))
                return time;

            throw new SignedEnvelopeException(
                $"{_where}.{name} has to be a time in UTC to the second, written as text like {IsoTime.Example}");
        }

        public List<object> List(string name)
        {
            return Value(name) as List<object> ?? throw new SignedEnvelopeException($"{_where}.{name} has to be a list");
        }

        public List<object> OptionalList(string name) => Has(name) ? List(name) : null;

        public SortedDictionary<string, object> OptionalObject(string name)
        {
            if (!Has(name))
                return null;
            return Value(name) as SortedDictionary<string, object> ??
                   throw new SignedEnvelopeException($"{_where}.{name} has to be an object");
        }

        /// <summary>
        /// Bytes written as standard base64 with padding. The text is part of what is signed, so only the one
        /// way of writing the bytes is read: another implementation hashes the text as it stands.
        /// </summary>
        public byte[] Base64(string name)
        {
            var text = Text(name);
            try
            {
                var bytes = Convert.FromBase64String(text);
                if (Convert.ToBase64String(bytes) == text)
                    return bytes;
            }
            catch (FormatException)
            {
            }

            throw new SignedEnvelopeException($"{_where}.{name} has to be standard base64 with padding");
        }

        public OdinId Identity(string name) => ReadIdentity(Text(name), $"{_where}.{name}");

        /// <summary>
        /// An identity is its domain name in lower case. For the same reason as base64, no other way of writing
        /// it is read.
        /// </summary>
        public static OdinId ReadIdentity(object value, string where)
        {
            if (value is string text && OdinId.IsValid(text))
            {
                var identity = new OdinId(text);
                if (identity.DomainName == text)
                    return identity;
            }

            throw new SignedEnvelopeException($"{where} has to be an identity: a domain name in lower case");
        }
    }
}
