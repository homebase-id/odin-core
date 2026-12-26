using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core.Time;
using static Odin.Signatures.Tests.TestHelpers;

namespace Odin.Signatures.Tests
{
    /// <summary>
    /// Times: every TimeStamp is ISO 8601 text in UTC, to the second, in the one spelling 2026-12-26T14:16:54Z,
    /// and a reader refuses any other. And the clock tolerance: a signature dated up to five minutes after the
    /// first closure is accepted, by closing and by the intact check alike.
    /// </summary>
    public class TimeAndToleranceTests
    {
        private Party _odin, _thor, _notarius;

        // A good signed and closed envelope as its JSON, for the tests that change one thing about it
        private string _signedAndClosed;

        // Once for the class: no test changes a party, its key or the text
        [OneTimeSetUp]
        public void Setup()
        {
            _odin = new Party("odin.valhalla.com");
            _thor = new Party("thor.valhalla.com");
            _notarius = new Party("notarius.odin.earth");

            const string at = "2026-12-26T14:16:54Z";
            _signedAndClosed = CanonicalJson.SerializeToString(SignedAndClosedByHand(at, at, at, at));
        }

        private SigningKeyCheck Keys => KeysOf(_odin, _thor, _notarius);

        private static SignedEnvelope NewEnvelope()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeContract, "sale");
            envelope.AddContent("contract.txt", new byte[] { 1, 2, 3 });
            return new SignedEnvelope { Envelope = envelope };
        }

        /// <summary>
        /// An envelope put together by hand, as another implementation would: made, signed by odin and by thor,
        /// and closed, each at the time given. No rule of the library is applied.
        /// </summary>
        private SortedDictionary<string, object> SignedAndClosedByHand(string madeAt, string odinSignsAt, string thorSignsAt, string closedAt)
        {
            var tree = Tree(NewEnvelope());
            Envelope(tree)["TimeStamp"] = madeAt;
            var covered = CanonicalJson.Serialize(Envelope(tree));
            SignaturesOf(tree).Add(SignedByHand(_odin, covered, odinSignsAt));
            SignaturesOf(tree).Add(SignedByHand(_thor, covered, thorSignsAt));
            ClosuresOf(tree).Add(SignedByHand(_notarius, CanonicalJson.Serialize(tree), closedAt));
            return tree;
        }

        //
        // Writing: text in the one spelling, to the second, so what is signed is what is written
        //

        [Test]
        public async Task EveryTimeStampIsWrittenAsIsoTextToTheSecond()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            await Close(envelope, _notarius, Keys);

            var written = envelope.GetCompactSortedJson();
            using var json = JsonDocument.Parse(written);
            var parts = new (JsonElement json, UnixTimeUtc held)[]
            {
                (json.RootElement.GetProperty("Envelope"), envelope.Envelope.TimeStamp),
                (json.RootElement.GetProperty("Signatures")[0], envelope.Signatures[0].TimeStamp),
                (json.RootElement.GetProperty("NotariusPublicus")[0], envelope.NotariusPublicus[0].TimeStamp)
            };

            foreach (var part in parts)
            {
                var timeStamp = part.json.GetProperty("TimeStamp");
                Assert.That(timeStamp.ValueKind, Is.EqualTo(JsonValueKind.String));
                Assert.That(timeStamp.GetString(), Does.Match(TheOneSpelling));
                Assert.That(timeStamp.GetString(), Is.EqualTo(Iso(part.held)), "the text says the time the object holds");
                Assert.That(At(timeStamp.GetString()), Is.EqualTo(part.held), "and nothing of the time is lost in the text");
            }

            // The text is in what a signer and a notarius sign
            Assert.That(System.Text.Encoding.UTF8.GetString(envelope.Signatures[0].GetBytesToSign()),
                Does.Contain("\"TimeStamp\":\"" + Iso(envelope.Signatures[0].TimeStamp) + "\""));
            Assert.That(System.Text.Encoding.UTF8.GetString(envelope.Envelope.GetCanonicalJson()),
                Does.Contain("\"TimeStamp\":\"" + Iso(envelope.Envelope.TimeStamp) + "\""));

            // Read back, every time is the time that was signed
            var loaded = SignedEnvelope.Deserialize(written);
            Assert.That(loaded.Envelope.TimeStamp, Is.EqualTo(envelope.Envelope.TimeStamp));
            Assert.That(loaded.Signatures[0].TimeStamp, Is.EqualTo(envelope.Signatures[0].TimeStamp));
            Assert.That(loaded.NotariusPublicus[0].TimeStamp, Is.EqualTo(envelope.NotariusPublicus[0].TimeStamp));
            Assert.That(loaded.CheckIntact().Problem, Is.Null);
            Assert.That(loaded.GetCompactSortedJson(), Is.EqualTo(written));
        }

        [Test]
        public void ATimeMadeInCodeIsCutToTheWholeSecond()
        {
            var before = UnixTimeUtc.Now();
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");
            var prepared = SignatureData.Prepare(new byte[] { 1, 2, 3 }, _odin.Identity, _odin.Jwk);
            var after = UnixTimeUtc.Now();

            foreach (var made in new[] { envelope.TimeStamp, prepared.TimeStamp })
            {
                Assert.That(made.milliseconds % 1000, Is.EqualTo(0));
                Assert.That(made.milliseconds, Is.GreaterThan(before.milliseconds - 1000).And.LessThanOrEqualTo(after.milliseconds), "the second it was made in");
            }

            // A time put on an envelope or a signature is cut the same way: 14:16:54.554 is 14:16:54
            envelope.TimeStamp = new UnixTimeUtc(1798294614554);
            Assert.That(envelope.TimeStamp.milliseconds, Is.EqualTo(1798294614000));
            prepared.TimeStamp = new UnixTimeUtc(1798294614999);
            Assert.That(prepared.TimeStamp.milliseconds, Is.EqualTo(1798294614000));

            // Before 1970 as well: the second it is in, not the one after
            envelope.TimeStamp = new UnixTimeUtc(-1);
            Assert.That(envelope.TimeStamp.milliseconds, Is.EqualTo(-1000));

            // A whole second stays as it is
            prepared.TimeStamp = new UnixTimeUtc(1798294614000);
            Assert.That(prepared.TimeStamp.milliseconds, Is.EqualTo(1798294614000));
        }

        // The first and the last second a year of four digits can say; the first millisecond that it cannot
        private const long YearOne = -62135596800000;
        private const long LastSecondOf9999 = 253402300799000;

        [TestCase(YearOne, "0001-01-01T00:00:00Z")]
        [TestCase(LastSecondOf9999, "9999-12-31T23:59:59Z")]
        [TestCase(LastSecondOf9999 + 999, "9999-12-31T23:59:59Z")]
        [TestCase(0, "1970-01-01T00:00:00Z")]
        public void ATimeFromTheYear1ToTheYear9999IsWritten(long milliseconds, string text)
        {
            var envelope = NewEnvelope();
            envelope.Envelope.TimeStamp = new UnixTimeUtc(milliseconds);
            Sign(envelope, _odin);
            envelope.Signatures[0].TimeStamp = new UnixTimeUtc(milliseconds);

            Assert.That(envelope.Envelope.FindProblem(), Is.Null);
            Assert.That(envelope.Signatures[0].FindProblem(), Is.Null);
            using var json = JsonDocument.Parse(envelope.GetCompactSortedJson());
            Assert.That(json.RootElement.GetProperty("Envelope").GetProperty("TimeStamp").GetString(), Is.EqualTo(text));
            Assert.That(json.RootElement.GetProperty("Signatures")[0].GetProperty("TimeStamp").GetString(), Is.EqualTo(text));
        }

        [TestCase(YearOne - 1)]
        [TestCase(LastSecondOf9999 + 1000)]
        [TestCase(long.MinValue)]
        [TestCase(long.MaxValue)]
        public void ATimeTheFourDigitsOfTheYearCannotSayIsNotSignedOrWritten(long milliseconds)
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            Assert.That(envelope.CheckIntact().Problem, Is.Null);

            // On a signature
            var signature = envelope.Signatures[0];
            var signedAt = signature.TimeStamp;
            signature.TimeStamp = new UnixTimeUtc(milliseconds);
            Assert.That(signature.FindProblem(), Does.Contain("TimeStamp").And.Contain("0001 to 9999"));
            Assert.That(() => signature.GetBytesToSign(), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(signature.VerifySignature(), Is.False);
            Assert.That(envelope.CheckIntact().Problem, Does.Contain("TimeStamp"));
            Assert.That(() => envelope.GetCompactSortedJson(), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("TimeStamp"));
            signature.TimeStamp = signedAt;
            Assert.That(envelope.CheckIntact().Problem, Is.Null);

            // On the envelope
            envelope.Envelope.TimeStamp = new UnixTimeUtc(milliseconds);
            Assert.That(envelope.Envelope.FindProblem(), Does.Contain("TimeStamp").And.Contain("0001 to 9999"));
            Assert.That(() => envelope.Envelope.GetCanonicalJson(), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(envelope.CheckIntact().Problem, Does.Contain("TimeStamp"));
            Assert.That(() => envelope.GetCompactSortedJson(), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("TimeStamp"));
            Assert.That(() => Sign(envelope, _thor), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("TimeStamp"));
        }

        //
        // Reading: the one spelling, and no other
        //

        [Test]
        public void AReaderTakesTheOneSpelling()
        {
            var tree = SignedAndClosedByHand("2026-12-26T14:16:54Z", "2026-12-26T14:17:02Z", "2026-12-26T14:18:40Z", "2026-12-26T14:20:00Z");

            var loaded = FromTree(tree);

            Assert.That(loaded.CheckIntact().Problem, Is.Null);
            Assert.That(loaded.Envelope.TimeStamp.milliseconds, Is.EqualTo(new DateTimeOffset(2026, 12, 26, 14, 16, 54, TimeSpan.Zero).ToUnixTimeMilliseconds()));
            Assert.That(loaded.Signatures[0].TimeStamp.milliseconds, Is.EqualTo(new DateTimeOffset(2026, 12, 26, 14, 17, 2, TimeSpan.Zero).ToUnixTimeMilliseconds()));
            Assert.That(loaded.Signatures[1].TimeStamp.milliseconds, Is.EqualTo(new DateTimeOffset(2026, 12, 26, 14, 18, 40, TimeSpan.Zero).ToUnixTimeMilliseconds()));
            Assert.That(loaded.NotariusPublicus[0].TimeStamp.milliseconds, Is.EqualTo(new DateTimeOffset(2026, 12, 26, 14, 20, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()));
            Assert.That(loaded.GetCompactSortedJson(), Is.EqualTo(CanonicalJson.SerializeToString(tree)), "written again it is the same text");
        }

        [TestCase("0001-01-01T00:00:00Z")]
        [TestCase("1969-12-31T23:59:59Z")]
        [TestCase("1970-01-01T00:00:00Z")]
        [TestCase("2000-02-29T12:00:00Z")] // a leap year, though the year ends in 00
        [TestCase("2028-02-29T23:59:59Z")]
        [TestCase("2026-12-31T00:00:00Z")]
        [TestCase("9999-12-31T23:59:59Z")]
        public void AReaderTakesEveryRealTimeOfAYearOfFourDigits(string timeStamp)
        {
            // The same time on the envelope, both signatures and the closure
            var tree = SignedAndClosedByHand(timeStamp, timeStamp, timeStamp, timeStamp);

            var loaded = FromTree(tree);

            Assert.That(loaded.CheckIntact().Problem, Is.Null);
            Assert.That(loaded.Envelope.TimeStamp, Is.EqualTo(At(timeStamp)));
            Assert.That(loaded.GetCompactSortedJson(), Is.EqualTo(CanonicalJson.SerializeToString(tree)));
        }

        private static readonly Dictionary<string, object> WrongTimes = new()
        {
            // Not text
            { "a number of milliseconds", 1798294614554L },
            { "a number of seconds", 1798294614L },
            { "zero", 0L },
            { "true", true },
            { "a list", new List<object> { "2026-12-26T14:16:54Z" } },
            { "an object", new SortedDictionary<string, object> { { "time", "2026-12-26T14:16:54Z" } } },

            // Text in another spelling of a real time
            { "a number as text", "1798294614" },
            { "a fraction", "2026-12-26T14:16:54.000Z" },
            { "a fraction of one digit", "2026-12-26T14:16:54.5Z" },
            { "a fraction with a comma", "2026-12-26T14:16:54,5Z" },
            { "an offset of zero", "2026-12-26T14:16:54+00:00" },
            { "an offset of zero with a minus", "2026-12-26T14:16:54-00:00" },
            { "an offset of zero without a colon", "2026-12-26T14:16:54+0000" },
            { "another offset", "2026-12-26T15:16:54+01:00" },
            { "no Z", "2026-12-26T14:16:54" },
            { "a small z", "2026-12-26T14:16:54z" },
            { "a small t", "2026-12-26t14:16:54Z" },
            { "a space for the T", "2026-12-26 14:16:54Z" },
            { "no seconds", "2026-12-26T14:16Z" },
            { "a date alone", "2026-12-26" },
            { "the basic format", "20261226T141654Z" },
            { "a week date", "2026-W52-6T14:16:54Z" },
            { "a day of the year", "2026-360T14:16:54Z" },
            { "a month of one digit", "2026-1-26T14:16:54Z" },
            { "an hour of one digit", "2026-12-26T4:16:54Z" },
            { "a year of two digits", "26-12-26T14:16:54Z" },
            { "a year of five digits", "12026-12-26T14:16:54Z" },
            { "a year with a sign", "+2026-12-26T14:16:54Z" },
            { "a year of six digits with a sign", "+002026-12-26T14:16:54Z" },
            { "a space in front", " 2026-12-26T14:16:54Z" },
            { "a space behind", "2026-12-26T14:16:54Z " },
            { "a line break behind", "2026-12-26T14:16:54Z\n" },
            { "digits of another script", "٢٠٢٦-12-26T14:16:54Z" },
            { "full-width digits", "２０２６-12-26T14:16:54Z" },
            { "another kind of dash", "2026–12–26T14:16:54Z" },
            { "day before month", "26-12-2026T14:16:54Z" },
            { "words", "Saturday, 26 December 2026 14:16:54" },
            { "empty text", "" },

            // The one spelling of a time that does not exist
            { "the 30th of February", "2026-02-30T12:00:00Z" },
            { "the 29th of February in a year that is no leap year", "2027-02-29T12:00:00Z" },
            { "the 29th of February 1900", "1900-02-29T12:00:00Z" },
            { "the 31st of April", "2026-04-31T12:00:00Z" },
            { "month 13", "2026-13-01T12:00:00Z" },
            { "month 0", "2026-00-10T12:00:00Z" },
            { "day 0", "2026-12-00T12:00:00Z" },
            { "hour 24", "2026-12-26T24:00:00Z" },
            { "minute 60", "2026-12-26T14:60:00Z" },
            { "second 60", "2026-12-31T23:59:60Z" },
            { "the year 0000", "0000-01-01T00:00:00Z" }
        };

        public static IEnumerable<string> WrongTimeNames() => WrongTimes.Keys;

        [Test]
        public void AReaderRefusesATimeStampThatIsNotTheOneSpellingOfARealTime(
            [ValueSource(nameof(WrongTimeNames))] string what,
            [Values("Envelope", "Signatures[0]", "NotariusPublicus[0]")] string where)
        {
            // The time is all that is changed. A reader refuses it as it reads, before any signature is checked
            var tree = (SortedDictionary<string, object>)CanonicalJson.Parse(_signedAndClosed);
            var part = where == "Envelope" ? Envelope(tree) : where == "Signatures[0]" ? Signature(tree) : Closure(tree);
            part["TimeStamp"] = WrongTimes[what];
            var json = CanonicalJson.SerializeToString(tree);

            var refused = Assert.Throws<SignedEnvelopeException>(() => SignedEnvelope.Deserialize(json));
            Assert.That(refused.Message, Does.StartWith($"{where}.TimeStamp has to be a time"));

            var throughTheSerializer = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SignedEnvelope>(json));
            Assert.That(throughTheSerializer.InnerException, Is.TypeOf<SignedEnvelopeException>());
            Assert.That(throughTheSerializer.Message, Is.EqualTo(refused.Message));
        }

        [TestCase("th-TH")] // Buddhist calendar: the year 2026 is 2569
        [TestCase("ar-SA")] // Um Al Qura calendar
        [TestCase("fa-IR")] // Persian calendar
        [TestCase("da-DK")]
        [TestCase("fi-FI")] // writes the time of day with full stops
        public void ATimeIsWrittenAndReadTheSameUnderEveryCulture(string culture)
        {
            var saved = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo(culture);

                var tree = SignedAndClosedByHand("2026-12-26T14:16:54Z", "2026-12-26T14:17:02Z", "2026-12-26T14:18:40Z", "2026-12-26T14:20:00Z");
                var loaded = FromTree(tree);

                Assert.That(loaded.CheckIntact().Problem, Is.Null);
                Assert.That(loaded.Envelope.TimeStamp.milliseconds, Is.EqualTo(1798294614000));
                Assert.That(loaded.GetCompactSortedJson(), Is.EqualTo(CanonicalJson.SerializeToString(tree)));

                // And one made under that culture
                var made = NewEnvelope();
                made.Envelope.TimeStamp = new UnixTimeUtc(1798294614000);
                Assert.That(System.Text.Encoding.UTF8.GetString(made.Envelope.GetCanonicalJson()), Does.Contain("\"TimeStamp\":\"2026-12-26T14:16:54Z\""));
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        }

        //
        // The clock tolerance: a signature dated up to five minutes after the first closure is accepted, by the
        // intact check and by closing alike; more than five minutes after, it is not
        //

        [TestCase(-1, true)]
        [TestCase(0, true)]
        [TestCase(1, true)]
        [TestCase(299, true)]
        [TestCase(300, true)] // exactly five minutes
        [TestCase(301, false)] // one second more
        [TestCase(3600, false)]
        public void TheIntactCheckAcceptsASignatureDatedUpToFiveMinutesAfterTheFirstClosure(int secondsAfterTheClosure, bool accepted)
        {
            // Everything verifies: the closure covers both signatures. Only the time of thor's signature differs.
            var closedAt = new DateTimeOffset(2026, 12, 26, 14, 20, 0, TimeSpan.Zero);
            var tree = SignedAndClosedByHand("2026-12-26T14:16:54Z", "2026-12-26T14:17:02Z",
                Iso(closedAt.AddSeconds(secondsAfterTheClosure)), Iso(closedAt));

            var result = FromTree(tree).CheckIntact();

            if (accepted)
            {
                Assert.That(result.Problem, Is.Null);
                Assert.That(result.Intact, Is.True);
            }
            else
            {
                Assert.That(result.Problem, Is.EqualTo("The signature of thor.valhalla.com is dated more than 5 minutes after the first closure"));
                Assert.That(result.Intact, Is.False);
            }

            Assert.That(result.Complete, Is.False, "there is no Signers list");
        }

        [Test]
        public void TheToleranceIsMeasuredFromTheFirstClosureNotALaterOne()
        {
            // Closed at 14:20 and again at 15:00. Thor's signature is dated 14:30: within five minutes of no closure
            // that counts, whatever the second closure's time.
            var tree = SignedAndClosedByHand("2026-12-26T14:16:54Z", "2026-12-26T14:17:02Z", "2026-12-26T14:30:00Z", "2026-12-26T14:20:00Z");
            ClosuresOf(tree).Add(SignedByHand(_notarius, CanonicalJson.Serialize(tree), "2026-12-26T15:00:00Z"));

            Assert.That(FromTree(tree).CheckIntact().Problem, Is.EqualTo("The signature of thor.valhalla.com is dated more than 5 minutes after the first closure"));
        }

        [TestCase(0, true)]
        [TestCase(300, true)] // exactly five minutes
        [TestCase(301, false)] // one second more
        public async Task ClosingAcceptsASignatureDatedUpToFiveMinutesAfterTheClosure(int secondsAfterTheClosure, bool closes)
        {
            // Odin signed an hour ago. The notarius closes in two steps, and its clock is set by the test: the
            // signature is dated that many seconds after the closure's time.
            var signedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600);
            var tree = Tree(NewEnvelope());
            SignaturesOf(tree).Add(SignedByHand(_odin, CanonicalJson.Serialize(Envelope(tree)), Iso(signedAt)));
            var envelope = FromTree(tree);

            var closure = await envelope.PrepareNotariusPublicusAsync(_notarius.Identity, _notarius.Jwk, Keys);
            closure.TimeStamp = new UnixTimeUtc(signedAt.AddSeconds(-secondsAfterTheClosure));
            var signature = Es384.Sign(_notarius.Pwd, _notarius.Key, closure.GetBytesToSign());

            if (closes)
            {
                envelope.AddNotariusPublicus(closure, signature);

                Assert.That(envelope.NotariusPublicus.Count, Is.EqualTo(1));
                Assert.That(envelope.CheckIntact().Problem, Is.Null, "what closing accepts, the intact check accepts");
                Assert.That(SignedEnvelope.Deserialize(envelope.GetCompactSortedJson()).CheckIntact().Problem, Is.Null);
            }
            else
            {
                Assert.That(() => envelope.AddNotariusPublicus(closure, signature), Throws.TypeOf<SignedEnvelopeException>()
                    .With.Message.EqualTo("Not closed: the signature of odin.valhalla.com is dated more than 5 minutes after the closure"));
                Assert.That(envelope.NotariusPublicus, Is.Empty);
            }
        }

        [Test]
        public async Task ANotariusDoesNotRefuseBecauseASignersClockRunsALittleAhead()
        {
            // By the clock of this machine, the notarius' clock: odin's signature is dated four minutes from now
            var tree = Tree(NewEnvelope());
            SignaturesOf(tree).Add(SignedByHand(_odin, CanonicalJson.Serialize(Envelope(tree)), Iso(DateTimeOffset.UtcNow.AddMinutes(4))));
            var alittleAhead = FromTree(tree);

            await Close(alittleAhead, _notarius, Keys);

            Assert.That(alittleAhead.NotariusPublicus.Count, Is.EqualTo(1));
            Assert.That(alittleAhead.CheckIntact().Problem, Is.Null);

            // Six minutes from now is more than a little
            tree = Tree(NewEnvelope());
            SignaturesOf(tree).Add(SignedByHand(_odin, CanonicalJson.Serialize(Envelope(tree)), Iso(DateTimeOffset.UtcNow.AddMinutes(6))));
            var farAhead = FromTree(tree);

            // Not closed it is intact, and closing must not turn an intact envelope into one that is not
            var notClosed = farAhead.CheckIntact();
            Assert.That(notClosed.Problem, Is.Null);
            Assert.That(notClosed.Intact, Is.True);
            Assert.That(notClosed.Complete, Is.False);

            Assert.That(async () => await Close(farAhead, _notarius, Keys), Throws.TypeOf<SignedEnvelopeException>()
                .With.Message.EqualTo("Not closed: the signature of odin.valhalla.com is dated more than 5 minutes after the closure"));
            Assert.That(farAhead.NotariusPublicus, Is.Empty);
        }
    }
}
