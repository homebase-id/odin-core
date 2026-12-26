using Odin.Core;
using Odin.Core.Time;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using Odin.Core.Identity;

namespace Odin.Signatures
{
    /// <summary>
    /// The envelope describes what is being signed. People sign the envelope, not the document itself, so a
    /// large document never has to be sent around to be signed, and one structure serves any kind of content.
    /// See SPEC.md for the format and for what each member is for.
    /// </summary>
    [JsonConverter(typeof(SignedEnvelopePartJsonConverter<EnvelopeData>))]
    public class EnvelopeData
    {
        public const int CurrentVersion = 1;

        // The levels of nesting are counted from the document, the signed envelope: it is the one object around
        // the envelope, and AdditionalInfo has the envelope around it as well
        private const int LevelsAboveEnvelope = 1;
        private const int LevelsAboveAdditionalInfo = LevelsAboveEnvelope + 1;

        public const string EnvelopeTypeDocument = "document";       // A document
        public const string EnvelopeTypeContract = "contract";       // A contract between seveal parties
        public const string EnvelopeTypeAttestation = "attestation"; // An attestation, e.g. attesting legal name.
        public const string EnvelopeTypeInstruction = "instruction"; // Instruction to have something carried out
        public const string EnvelopeTypeSmartContract = "smart contract"; // A smart contract

        /// <summary>Which edition of the format this is. A reader refuses one it does not know.</summary>
        public int Version { get; set; } = CurrentVersion;

        /// <summary>
        /// EnvelopeType should be one of the constants EnvelopeType... above. More to come.
        /// </summary>
        public string EnvelopeType { get; set; }

        /// <summary>A finer kind the app chooses. Optional.</summary>
        public string EnvelopeSubType { get; set; }

        /// <summary>
        /// When the envelope was made, as its maker states it. Held to the whole second, which is how it is
        /// written and signed: a time set here is cut to the second it is in.
        /// </summary>
        public UnixTimeUtc TimeStamp
        {
            get => _timeStamp;
            set => _timeStamp = IsoTime.ToTheSecond(value);
        }

        private UnixTimeUtc _timeStamp;

        /// <summary>One entry for each stream of bytes the signatures stand for. At least one.</summary>
        public List<EnvelopeContent> Contents { get; set; } = new List<EnvelopeContent>();

        /// <summary>
        /// Who is meant to sign. Optional: null when the envelope has no list. With a list only the identities
        /// on it may sign, and the envelope is complete when each has.
        /// </summary>
        public List<OdinId> Signers { get; set; }

        /// <summary>
        /// Whatever the app wants signed along with the content. Optional. Values are text, whole numbers,
        /// true/false, objects (a dictionary of string to object) and lists; an amount goes in as text.
        /// </summary>
        public SortedDictionary<string, object> AdditionalInfo { get; set; }


        public EnvelopeData()
        {
            // For reading, and for an envelope whose members are set one by one
        }

        /// <summary>
        /// Constructor to use.
        /// After construction, possibly SetAdditionalInfo() and SetSigners(), and then AddContent() for each
        /// stream of bytes the envelope stands for, even if you have an empty document
        /// </summary>
        /// <param name="envelopeType"></param>
        /// <param name="envelopeSubType"></param>
        public EnvelopeData(string envelopeType, string envelopeSubType)
        {
            EnvelopeType = envelopeType;
            EnvelopeSubType = envelopeSubType;
            TimeStamp = UnixTimeUtc.Now(); // cut to the whole second
        }


        /// <summary>
        /// The canonical JSON (RFC 8785) of the envelope: the bytes whose SHA-256 a signer's DataHash is.
        /// </summary>
        /// <exception cref="SignedEnvelopeException">The envelope is not one the format allows</exception>
        public byte[] GetCanonicalJson()
        {
            ThrowIfProblem();
            return CanonicalJson.Serialize(ToCanonicalObject());
        }


        /// <summary>
        /// What the services (Notarius, KeyChain, Attestation) use to tell one envelope from another: the nonce
        /// of the first content. It is not a member of the format.
        /// </summary>
        /// <exception cref="SignedEnvelopeException">The envelope has no first content</exception>
        public byte[] GetEnvelopeId()
        {
            if (Contents == null || Contents.Count < 1 || Contents[0] == null)
                throw new SignedEnvelopeException("The envelope has no first content, so it has no ID: the ID is the nonce of the first content");

            return Contents[0].ContentNonce;
        }


        public void SetAdditionalInfo(SortedDictionary<string, object> additionalInfo)
        {
            if (AdditionalInfo != null)
                throw new ArgumentException($"Trying to overwrite {nameof(AdditionalInfo)}");

            if (additionalInfo != null)
            {
                var problem = CanonicalJson.FindProblem(additionalInfo, LevelsAboveAdditionalInfo);
                if (problem != null)
                    throw new ArgumentException($"Invalid type in {nameof(AdditionalInfo)}: {problem}");
            }

            AdditionalInfo = additionalInfo;
        }


        /// <summary>
        /// States who is meant to sign. The list is part of what every signer signs.
        /// </summary>
        public void SetSigners(IEnumerable<OdinId> signers)
        {
            if (signers == null)
                throw new ArgumentNullException(nameof(signers));
            if (Signers != null)
                throw new ArgumentException($"Trying to overwrite {nameof(Signers)}");

            var list = signers.ToList();
            var problem = FindSignersProblem(list);
            if (problem != null)
                throw new ArgumentException(problem);

            Signers = list;
        }


        /// <summary>
        /// Adds a stream of bytes to the envelope by its SHA256 hash and a randomly generated nonce value.
        /// The hash serves as a unique representation (digest) of the content, and is embedded in the envelope
        /// rather than having to insert or save the whole file.
        /// </summary>
        /// <param name="name">What the content is, for people and apps: a file name or a payload's name</param>
        /// <param name="content">The content stream to be hashed.</param>
        /// <exception cref="ArgumentNullException">Thrown when the name or the content stream is null.</exception>
        public EnvelopeContent AddContent(string name, Stream content)
        {
            var entry = new EnvelopeContent(name, content);
            Contents.Add(entry);
            return entry;
        }

        /// <summary>
        /// Adds a file to the envelope, under its file name.
        /// </summary>
        /// <param name="contentFileName"></param>
        /// <exception cref="ArgumentNullException"></exception>
        public EnvelopeContent AddContentFromFile(string contentFileName)
        {
            if (string.IsNullOrEmpty(contentFileName))
                throw new ArgumentNullException(nameof(contentFileName));

            using (var fileStream = File.OpenRead(contentFileName))
            {
                return AddContent(Path.GetFileName(contentFileName), fileStream);
            }
        }

        /// <summary>
        /// Adds a small memory byte[] to the envelope
        /// </summary>
        /// <param name="name"></param>
        /// <param name="content"></param>
        /// <exception cref="ArgumentNullException"></exception>
        public EnvelopeContent AddContent(string name, byte[] content)
        {
            if (content == null)
                throw new ArgumentNullException(nameof(content));

            using (var memoryStream = new MemoryStream(content))
            {
                return AddContent(name, memoryStream);
            }
        }


        /// <summary>
        /// What keeps the envelope from being one the format allows, or null when it is fine: the version, the
        /// members that have to be there, the algorithms, the time, the list of signers and the values of the
        /// free-form info.
        /// </summary>
        public string FindProblem()
        {
            if (Version != CurrentVersion)
                return $"The envelope has the version {Version}; the one known is {CurrentVersion}";
            if (EnvelopeType == null)
                return "The envelope has no EnvelopeType";
            var timeProblem = IsoTime.FindProblem(TimeStamp, "The envelope");
            if (timeProblem != null)
                return timeProblem;
            if (Contents == null || Contents.Count < 1)
                return "The envelope has no Contents; it needs at least one";

            for (var i = 0; i < Contents.Count; i++)
            {
                var problem = Contents[i] == null ? $"Contents[{i}] is missing" : Contents[i].FindProblem($"Contents[{i}]");
                if (problem != null)
                    return problem;
            }

            if (Signers != null)
            {
                var problem = FindSignersProblem(Signers);
                if (problem != null)
                    return problem;
            }

            // What is left are the values: the text of the type, the subtype and the names, and all of the
            // free-form info
            return CanonicalJson.FindProblem(ToCanonicalObject(), LevelsAboveEnvelope);
        }

        internal void ThrowIfProblem()
        {
            var problem = FindProblem();
            if (problem != null)
                throw new SignedEnvelopeException(problem);
        }

        /// <summary>
        /// The rule for the content of an instruction and of an attestation (SPEC.md, "Instructions and
        /// attestations"): the envelope has one content, it has this name, and it is the canonical JSON of the
        /// value it stands for. What breaks the rule, or null when it holds. For an envelope that is one the
        /// format allows: ask <see cref="FindProblem"/> first.
        /// </summary>
        /// <param name="name">The name of the content, which is also where in the envelope the value stands</param>
        /// <param name="standsFor">The value the content stands for; null when the envelope does not have it</param>
        internal string FindOneContentProblem(string name, object standsFor)
        {
            if (Contents.Count != 1)
                return $"it has {Contents.Count} contents; it has one, named {name}";
            if (Contents[0].Name != name)
                return $"its content is named {Contents[0].Name}; it is named {name}";
            if (standsFor == null)
                return $"there is no {name} for its content to stand for";
            if (!Contents[0].Matches(CanonicalJson.Serialize(standsFor)))
                return $"its content is not the canonical JSON of {name}";
            return null;
        }

        private static string FindSignersProblem(List<OdinId> signers)
        {
            if (signers.Count < 1)
                return "The Signers list is empty; an envelope anyone may sign has no list";
            if (signers.Any(s => !s.HasValue()))
                return "The Signers list holds an entry that is not an identity";
            if (signers.Select(s => s.DomainName).Distinct(StringComparer.Ordinal).Count() != signers.Count)
                return "The Signers list names an identity twice";
            return null;
        }

        internal SortedDictionary<string, object> ToCanonicalObject()
        {
            var o = new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                { nameof(Version), (long)Version },
                { nameof(EnvelopeType), EnvelopeType },
                { nameof(TimeStamp), IsoTime.Write(TimeStamp) },
                { nameof(Contents), Contents.Select(c => (object)c.ToCanonicalObject()).ToList() }
            };

            // A member that has no value is left out
            if (EnvelopeSubType != null)
                o[nameof(EnvelopeSubType)] = EnvelopeSubType;
            if (Signers != null)
                o[nameof(Signers)] = Signers.Select(s => (object)s.DomainName).ToList();
            if (AdditionalInfo != null)
                o[nameof(AdditionalInfo)] = AdditionalInfo;

            return o;
        }

        internal static EnvelopeData FromCanonicalObject(object value)
        {
            const string where = "Envelope";
            var members = new Members(value, where,
                nameof(Version), nameof(EnvelopeType), nameof(EnvelopeSubType), nameof(TimeStamp),
                nameof(Contents), nameof(Signers), nameof(AdditionalInfo));

            var envelope = new EnvelopeData
            {
                Version = members.Version(CurrentVersion),
                EnvelopeType = members.Text(nameof(EnvelopeType)),
                EnvelopeSubType = members.OptionalText(nameof(EnvelopeSubType)),
                TimeStamp = members.Time(nameof(TimeStamp)),
                Contents = members.List(nameof(Contents))
                    .Select((c, i) => EnvelopeContent.FromCanonicalObject(c, $"{where}.Contents[{i}]")).ToList(),
                Signers = members.OptionalList(nameof(Signers))
                    ?.Select((s, i) => Members.ReadIdentity(s, $"{where}.Signers[{i}]")).ToList(),
                AdditionalInfo = members.OptionalObject(nameof(AdditionalInfo))
            };

            envelope.ThrowIfProblem();
            return envelope;
        }
    }
}
