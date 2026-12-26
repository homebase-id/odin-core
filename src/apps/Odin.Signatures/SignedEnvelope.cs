using System;
using Odin.Core;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Odin.Core.Cryptography.Data;
using Odin.Core.Identity;

// SPEC.md in this folder describes the format, what is signed and how it is checked; the folder vectors holds examples.

namespace Odin.Signatures
{
    /// <summary>
    /// Answers whether a key is an identity's signing key. The library asks through this and makes no network
    /// calls itself: the caller decides whom to ask (the identity, a key chain).
    /// </summary>
    /// <param name="identity">The identity a signature or closure names</param>
    /// <param name="publicKeyJwkBase64Url">The key that signature carries; compare with <see cref="Es384.IsSameKey"/></param>
    public delegate Task<bool> SigningKeyCheck(OdinId identity, string publicKeyJwkBase64Url);

    /// <summary>The first of the two results of checking a signed envelope.</summary>
    public class EnvelopeIntactResult
    {
        /// <summary>
        /// Versions and algorithms are known; there are no more closures than an envelope carries; there is at
        /// least one signature; every signature and closure verifies against what it covers with the key it
        /// carries; no identity signs twice; with a Signers list, nobody outside it has signed; no signature is
        /// dated more than the clock tolerance after the first closure.
        /// Says nothing about whose the keys are: that is the second result.
        /// </summary>
        public bool Intact => Problem == null;

        /// <summary>The envelope is intact, it has a Signers list and all on it have signed.</summary>
        public bool Complete { get; init; }

        /// <summary>Why the envelope is not intact; null when it is.</summary>
        public string Problem { get; init; }
    }

    /// <summary>The second of the two results of checking a signed envelope.</summary>
    public class EnvelopeKeysResult
    {
        /// <summary>
        /// There is at least one signature, and for every signature and closure the key is that identity's
        /// signing key. False for an envelope nobody has signed: nothing was confirmed.
        /// </summary>
        public bool KeysConfirmed { get; init; }

        /// <summary>The identities whose key was not confirmed.</summary>
        public List<OdinId> NotConfirmed { get; init; } = new List<OdinId>();
    }

    /// <summary>
    /// An envelope that describes one or more contents, the signatures of any number of identities on it, and
    /// the closures of a notarius publicus. The envelope is signed, rather than the raw document stream.
    /// </summary>
    [JsonConverter(typeof(SignedEnvelopeJsonConverter))]
    public class SignedEnvelope
    {
        /// <summary>
        /// The clock tolerance, five minutes: a signature dated up to this long after the first closure is
        /// accepted, by closing and by the intact check alike. A notarius does not refuse to close because a
        /// signer's clock runs a little ahead of its own.
        /// </summary>
        public const int ClockToleranceSeconds = 5 * 60;

        /// <summary>
        /// The most closures an envelope carries. A reader refuses a document with more, an envelope built in
        /// code with more is not intact, and closing does not add the one after.
        /// </summary>
        public const int MaxClosures = 100;

        // The original envelope
        public EnvelopeData Envelope { get; set; }

        // List of signatures on this envelope, ordered by TimeStamp, then by Identity
        public List<SignatureData> Signatures { get; } = new List<SignatureData>();

        // The closures by a Notarius Publicus, in the order they were made. Empty until the envelope is closed
        public List<SignatureData> NotariusPublicus { get; } = new List<SignatureData>();


        public SignedEnvelope()
        {
        }


        //
        // Signing
        //

        /// <summary>
        /// Signs the envelope as the identity, with a key on P-384.
        /// </summary>
        /// <param name="role">Optional: in what capacity the identity signs</param>
        /// <exception cref="SignedEnvelopeException">The identity may not sign: see <see cref="PrepareEnvelopeSignature"/></exception>
        public void CreateEnvelopeSignature(OdinId identity, SensitiveByteArray keyPwd, EccFullKeyData eccKey, string role = null)
        {
            if (eccKey == null)
                throw new ArgumentNullException(nameof(eccKey));

            var prepared = PrepareEnvelopeSignature(identity, eccKey.PublicKeyJwkBase64Url(), role);
            AddEnvelopeSignature(prepared, Es384.Sign(keyPwd, eccKey, prepared.GetBytesToSign()));
        }

        /// <summary>
        /// Step one of two, for a signature made elsewhere (by the identity server's signing service, say):
        /// hands out the signature without its Signature. Sign its <see cref="SignatureData.GetBytesToSign"/>
        /// with ES384 and hand both to <see cref="AddEnvelopeSignature"/>.
        /// </summary>
        /// <exception cref="SignedEnvelopeException">
        /// The identity may not sign: the envelope is closed, the identity has signed already, it is not on the
        /// Signers list, the key is not on P-384, or the envelope is not one the format allows.
        /// </exception>
        public SignatureData PrepareEnvelopeSignature(OdinId identity, string publicKeyJwkBase64Url, string role = null)
        {
            ThrowIfMayNotSign(identity);
            return SignatureData.Prepare(Envelope.GetCanonicalJson(), identity, publicKeyJwkBase64Url, role);
        }

        /// <summary>
        /// Step two of two: adds the prepared signature with the raw signature (96 bytes) made over its bytes to
        /// sign. Refused when it does not verify or the envelope has changed since it was prepared.
        /// </summary>
        public void AddEnvelopeSignature(SignatureData prepared, byte[] rawSignature)
        {
            if (prepared == null)
                throw new ArgumentNullException(nameof(prepared));

            ThrowIfMayNotSign(prepared.Identity);
            if (!prepared.Covers(ByteArrayUtil.CalculateSHA256Hash(Envelope.GetCanonicalJson())))
                throw new SignedEnvelopeException("The prepared signature does not cover this envelope");

            prepared.SetSignature(rawSignature);
            AddInOrder(new[] { prepared });
        }

        private void ThrowIfMayNotSign(OdinId identity)
        {
            ThrowIfFormatProblem();

            if (!identity.HasValue())
                throw new SignedEnvelopeException("A signature needs an identity");
            if (NotariusPublicus.Count > 0)
                throw new SignedEnvelopeException("The envelope is closed: after the first closure nobody else signs");
            if (TimesSigned(identity) > 0)
                throw new SignedEnvelopeException($"{identity.DomainName} has already signed: an identity signs once");
            if (IsOutsideSignersList(identity))
                throw new SignedEnvelopeException($"{identity.DomainName} is not on the Signers list");
        }


        //
        // Is this a signed envelope the format allows: there is an envelope and it is one, and every entry on
        // the two lists is a signature with all its members, of a version and with algorithms that are known.
        // It is what a reader refuses, so nothing is written that would not be read back. The members are the
        // caller's to set, so every public method asks before it does anything else: the one that checks
        // reports the problem, the others throw it.
        //

        private string FindFormatProblem()
        {
            if (Envelope == null)
                return "There is no envelope";

            var problem = Envelope.FindProblem();
            if (problem != null)
                return problem;

            if (NotariusPublicus.Count > MaxClosures)
                return $"The envelope has {NotariusPublicus.Count} closures: {AtMostMaxClosures}";

            var all = Signatures.Concat(NotariusPublicus).ToList();
            if (all.Contains(null))
                return "A signature is missing from its list";

            return all.Select(s => s.FindProblem()).FirstOrDefault(p => p != null);
        }

        private void ThrowIfFormatProblem()
        {
            var problem = FindFormatProblem();
            if (problem != null)
                throw new SignedEnvelopeException(problem);
        }


        //
        // The rules about who signs and when. Each is written once and asked twice: before a signature or a
        // closure is added, and when the envelope is checked.
        //

        // An identity signs once
        private int TimesSigned(OdinId identity)
        {
            return Signatures.Count(s => s.Identity == identity);
        }

        // With a Signers list, nobody outside it signs
        private bool IsOutsideSignersList(OdinId identity)
        {
            return Envelope.Signers != null && !Envelope.Signers.Contains(identity);
        }

        // No signature is dated more than the clock tolerance after the first closure: the first that is, or null
        private SignatureData FirstSignedTooLongAfter(SignatureData firstClosure)
        {
            var latest = firstClosure.TimeStamp.AddSeconds(ClockToleranceSeconds);
            return Signatures.FirstOrDefault(s => s.TimeStamp > latest);
        }

        // How the rule above reads in a message: "is dated more than 5 minutes after"
        private static readonly string TooLongAfter = $"is dated more than {ClockToleranceSeconds / 60} minutes after";

        // How the limit on closures reads in a message
        private static readonly string AtMostMaxClosures = $"an envelope carries at most {MaxClosures} closures";


        //
        // Closing
        //

        /// <summary>
        /// Closes the envelope as a notarius publicus: a signature over the envelope, every signature and the
        /// closures before this one. Before closing, every signature is checked and every key is confirmed
        /// through <paramref name="isSigningKeyOf"/>.
        /// </summary>
        /// <exception cref="SignedEnvelopeException">
        /// Not closed: the envelope is not intact, a key is not confirmed, or it carries <see cref="MaxClosures"/> closures already
        /// </exception>
        public async Task SignNotariusPublicusAsync(OdinId identity, SensitiveByteArray keyPwd, EccFullKeyData eccKey,
            SigningKeyCheck isSigningKeyOf, string role = null)
        {
            if (eccKey == null)
                throw new ArgumentNullException(nameof(eccKey));

            var prepared = await PrepareNotariusPublicusAsync(identity, eccKey.PublicKeyJwkBase64Url(), isSigningKeyOf, role);
            AddNotariusPublicus(prepared, Es384.Sign(keyPwd, eccKey, prepared.GetBytesToSign()));
        }

        /// <summary>
        /// Step one of two of closing with a signature made elsewhere: runs both checks and hands out the
        /// closure without its Signature. See <see cref="PrepareEnvelopeSignature"/>.
        /// </summary>
        public async Task<SignatureData> PrepareNotariusPublicusAsync(OdinId identity, string publicKeyJwkBase64Url,
            SigningKeyCheck isSigningKeyOf, string role = null)
        {
            ThrowIfNoRoomForAClosure();

            var intact = CheckIntact();
            if (!intact.Intact)
                throw new SignedEnvelopeException($"Not closed: {intact.Problem}");

            var keys = await CheckKeysConfirmedAsync(isSigningKeyOf);
            if (!keys.KeysConfirmed)
                throw new SignedEnvelopeException(
                    $"Not closed: the key is not confirmed for {string.Join(", ", keys.NotConfirmed.Select(i => i.DomainName))}");

            var prepared = SignatureData.Prepare(GetBytesClosureCovers(NotariusPublicus.Count), identity, publicKeyJwkBase64Url, role);
            ThrowIfSignedTooLongAfter(prepared);
            return prepared;
        }

        /// <summary>
        /// Step two of two: adds the prepared closure with the raw signature made over its bytes to sign.
        /// Refused when it does not verify or anything has changed since it was prepared.
        /// </summary>
        public void AddNotariusPublicus(SignatureData prepared, byte[] rawSignature)
        {
            if (prepared == null)
                throw new ArgumentNullException(nameof(prepared));

            ThrowIfNoRoomForAClosure();
            ThrowIfFormatProblem();
            if (!prepared.Covers(ByteArrayUtil.CalculateSHA256Hash(GetBytesClosureCovers(NotariusPublicus.Count))))
                throw new SignedEnvelopeException("The prepared closure does not cover this envelope and its signatures");
            ThrowIfSignedTooLongAfter(prepared);

            prepared.SetSignature(rawSignature);
            NotariusPublicus.Add(prepared);
        }

        /// <summary>
        /// Takes every closure off again, so that somebody else can sign and a notarius can close anew over all
        /// the signatures. The signatures stay as they are: a closure is not part of what a signer signs. A copy
        /// of the envelope kept from before still verifies with the closures it has.
        /// </summary>
        public void RemoveClosures()
        {
            NotariusPublicus.Clear();
        }

        // An envelope carries at most MaxClosures closures: the one after is not added
        private void ThrowIfNoRoomForAClosure()
        {
            if (NotariusPublicus.Count >= MaxClosures)
                throw new SignedEnvelopeException($"Not closed: {AtMostMaxClosures}");
        }

        // Closing must leave the envelope intact, and no signature may be dated more than the clock tolerance
        // after the first closure
        private void ThrowIfSignedTooLongAfter(SignatureData closure)
        {
            if (NotariusPublicus.Count > 0)
                return;

            var late = FirstSignedTooLongAfter(closure);
            if (late != null)
                throw new SignedEnvelopeException($"Not closed: the signature of {late.Identity.DomainName} {TooLongAfter} the closure");
        }

        /// <summary>
        /// What closure number <paramref name="closuresBefore"/> (0 for the first) covers: the canonical JSON of
        /// an object holding Envelope, Signatures and NotariusPublicus with the closures before it.
        /// </summary>
        private byte[] GetBytesClosureCovers(int closuresBefore)
        {
            return CanonicalJson.Serialize(ToCanonicalObject(closuresBefore));
        }


        //
        // Checking
        //

        /// <summary>
        /// The first check: is the envelope intact, and is it complete. Makes no statement about whose the
        /// keys are; for that see <see cref="CheckKeysConfirmedAsync"/>.
        /// </summary>
        public EnvelopeIntactResult CheckIntact()
        {
            var problem = FindIntactProblem();

            return new EnvelopeIntactResult
            {
                Complete = problem == null && Envelope.Signers != null &&
                           Envelope.Signers.All(signer => TimesSigned(signer) > 0),
                Problem = problem
            };
        }

        /// <summary>
        /// The second check: for every signature and closure, is the key that identity's signing key. The
        /// answer comes from the function the caller supplies. The keys of an envelope nobody has signed are
        /// not confirmed: there is nothing to confirm, whatever the function would answer.
        /// </summary>
        /// <exception cref="SignedEnvelopeException">The signed envelope is not one the format allows</exception>
        public async Task<EnvelopeKeysResult> CheckKeysConfirmedAsync(SigningKeyCheck isSigningKeyOf)
        {
            if (isSigningKeyOf == null)
                throw new ArgumentNullException(nameof(isSigningKeyOf));

            ThrowIfFormatProblem();

            var notConfirmed = new List<OdinId>();
            foreach (var signature in Signatures.Concat(NotariusPublicus).ToList())
            {
                if (!await isSigningKeyOf(signature.Identity, signature.PublicKeyJwkBase64Url))
                    notConfirmed.Add(signature.Identity);
            }

            return new EnvelopeKeysResult
            {
                KeysConfirmed = Signatures.Count > 0 && notConfirmed.Count == 0,
                NotConfirmed = notConfirmed
            };
        }

        private string FindIntactProblem()
        {
            var problem = FindFormatProblem();
            if (problem != null)
                return problem;

            if (Signatures.Count < 1)
                return "Nobody has signed the envelope";

            var closures = NotariusPublicus;
            var envelopeHash = ByteArrayUtil.CalculateSHA256Hash(Envelope.GetCanonicalJson());
            foreach (var signature in Signatures)
            {
                if (!signature.Covers(envelopeHash))
                    return $"The signature of {signature.Identity.DomainName} does not cover this envelope";
                if (!signature.VerifySignature())
                    return $"The signature of {signature.Identity.DomainName} does not verify";
            }

            var twice = Signatures.FirstOrDefault(s => TimesSigned(s.Identity) > 1);
            if (twice != null)
                return $"{twice.Identity.DomainName} has signed twice";

            var outsider = Signatures.FirstOrDefault(s => IsOutsideSignersList(s.Identity));
            if (outsider != null)
                return $"{outsider.Identity.DomainName} has signed and is not on the Signers list";

            for (var i = 0; i < closures.Count; i++)
            {
                if (!closures[i].Covers(ByteArrayUtil.CalculateSHA256Hash(GetBytesClosureCovers(i))))
                    return $"The closure of {closures[i].Identity.DomainName} does not cover this envelope and what was signed before it";
                if (!closures[i].VerifySignature())
                    return $"The closure of {closures[i].Identity.DomainName} does not verify";
            }

            if (closures.Count > 0)
            {
                var late = FirstSignedTooLongAfter(closures[0]);
                if (late != null)
                    return $"The signature of {late.Identity.DomainName} {TooLongAfter} the first closure";
            }

            return null;
        }


        //
        // Writing and reading
        //

        /// <summary>
        /// The signed envelope as JSON, written as canonical JSON (RFC 8785): compact, members sorted. Any other
        /// formatting of the same values reads back the same, because what is signed is always the canonical
        /// form, never the text as it was written.
        /// </summary>
        /// <exception cref="SignedEnvelopeException">
        /// The signed envelope is not one the format allows, so <see cref="Deserialize"/> would refuse what is written
        /// </exception>
        public string GetCompactSortedJson()
        {
            ThrowIfFormatProblem();

            return CanonicalJson.SerializeToString(ToCanonicalObject(NotariusPublicus.Count));
        }

        /// <summary>
        /// Reads a signed envelope from JSON in any formatting. Refuses what is not a version 1 signed envelope:
        /// no version or one it does not know, an algorithm it does not know, a member it does not know, a
        /// missing member, a time that is not written the one way, a value the format does not allow, more
        /// closures than <see cref="MaxClosures"/>. Whether the signatures hold is then
        /// <see cref="CheckIntact"/>.
        /// </summary>
        /// <exception cref="SignedEnvelopeException">The JSON is refused; the message says why</exception>
        public static SignedEnvelope Deserialize(string json)
        {
            var members = new Members(CanonicalJson.Parse(json), "The signed envelope",
                nameof(Envelope), nameof(Signatures), nameof(NotariusPublicus));

            // More closures than an envelope carries are refused before any part of the document is read
            var closures = members.OptionalList(nameof(NotariusPublicus))?.Count ?? 0;
            if (closures > MaxClosures)
                throw new SignedEnvelopeException($"{nameof(NotariusPublicus)} holds {closures} closures: {AtMostMaxClosures}");

            var signedEnvelope = new SignedEnvelope { Envelope = EnvelopeData.FromCanonicalObject(members.Value(nameof(Envelope))) };
            // A loaded envelope's signatures are put in order, whatever order they were written in
            signedEnvelope.AddInOrder(ReadSignatures(members, nameof(Signatures)));
            signedEnvelope.NotariusPublicus.AddRange(ReadSignatures(members, nameof(NotariusPublicus)));
            return signedEnvelope;
        }

        private static List<SignatureData> ReadSignatures(Members members, string name)
        {
            // A list with nothing in it may be left out
            var list = members.OptionalList(name) ?? new List<object>();
            return list.Select((s, i) => SignatureData.FromCanonicalObject(s, $"{name}[{i}]")).ToList();
        }

        // How signatures come onto the list, from signing and from reading: the list is then in order
        private void AddInOrder(IEnumerable<SignatureData> signatures)
        {
            var inOrder = InOrder(Signatures.Concat(signatures));
            Signatures.Clear();
            Signatures.AddRange(inOrder);
        }

        // By TimeStamp, then by Identity
        private static List<SignatureData> InOrder(IEnumerable<SignatureData> signatures)
        {
            return signatures
                .OrderBy(s => s.TimeStamp.milliseconds)
                .ThenBy(s => s.Identity.DomainName, StringComparer.Ordinal)
                .ToList();
        }

        private SortedDictionary<string, object> ToCanonicalObject(int closures)
        {
            return new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                { nameof(Envelope), Envelope.ToCanonicalObject() },
                // The list is the caller's to change, so what is written and covered is put in order here as well
                { nameof(Signatures), InOrder(Signatures).Select(s => (object)s.ToCanonicalObject(withSignature: true)).ToList() },
                { nameof(NotariusPublicus), NotariusPublicus.Take(closures).Select(s => (object)s.ToCanonicalObject(withSignature: true)).ToList() }
            };
        }
    }

    /// <summary>
    /// Makes System.Text.Json read and write a signed envelope the same way <see cref="SignedEnvelope.Deserialize"/>
    /// and <see cref="SignedEnvelope.GetCompactSortedJson"/> do, so no path skips the checks made on reading.
    /// An envelope the reader refuses is reported as a <see cref="JsonException"/> with the reader's message, the
    /// exception System.Text.Json's callers expect for input they cannot read (ASP.NET answers it with a 400).
    /// </summary>
    public class SignedEnvelopeJsonConverter : JsonConverter<SignedEnvelope>
    {
        public override SignedEnvelope Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            try
            {
                return SignedEnvelope.Deserialize(document.RootElement.GetRawText());
            }
            catch (SignedEnvelopeException e)
            {
                throw new JsonException(e.Message, e);
            }
        }

        public override void Write(Utf8JsonWriter writer, SignedEnvelope value, JsonSerializerOptions options)
        {
            writer.WriteRawValue(value.GetCompactSortedJson());
        }
    }

    /// <summary>
    /// Makes System.Text.Json refuse to write or read a part of a signed envelope on its own: an
    /// <see cref="EnvelopeData"/>, a <see cref="SignatureData"/> or an <see cref="EnvelopeContent"/>. Left to
    /// itself it would write the part in its own shape, which is not the format and not what was signed, and
    /// read one with none of the checks made on reading. A whole <see cref="SignedEnvelope"/> is written and
    /// read by <see cref="SignedEnvelopeJsonConverter"/>, which never comes here.
    /// </summary>
    public class SignedEnvelopePartJsonConverter<T> : JsonConverter<T>
    {
        private static NotSupportedException Refusal() => new NotSupportedException(
            $"{typeof(T).Name} is a part of a signed envelope and is not written or read on its own: write and read a whole " +
            $"{nameof(SignedEnvelope)}, with {nameof(SignedEnvelope.GetCompactSortedJson)} and " +
            $"{nameof(SignedEnvelope)}.{nameof(SignedEnvelope.Deserialize)}");

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw Refusal();

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => throw Refusal();
    }
}
