using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using NUnit.Framework;

namespace Odin.Signatures.Tests
{
    /// <summary>
    /// Rule 6, signed bytes are the canonical JSON (RFC 8785), and rule 9, the values: text, whole numbers,
    /// true/false, objects and lists.
    /// </summary>
    public class CanonicalJsonTests
    {
        public static IEnumerable<TestCaseData> Canonical()
        {
            using var vectors = JsonDocument.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "vectors", "canonical-json.json")));
            return vectors.RootElement.GetProperty("canonical").EnumerateArray().Select(v => new TestCaseData(
                    v.GetProperty("json").GetString(), v.GetProperty("canonical").GetString(), v.GetProperty("canonicalUtf8Hex").GetString())
                .SetName("Canonical: " + v.GetProperty("name").GetString() + " (" + v.GetProperty("source").GetString() + ")")).ToList();
        }

        public static IEnumerable<TestCaseData> Refused()
        {
            using var vectors = JsonDocument.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "vectors", "canonical-json.json")));
            return vectors.RootElement.GetProperty("refused").EnumerateArray().Select(v => new TestCaseData(
                    v.GetProperty("json").GetString())
                .SetName("Refused: " + v.GetProperty("name").GetString())).ToList();
        }

        [TestCaseSource(nameof(Canonical))]
        public void AJsonTextGivesItsCanonicalBytes(string json, string canonical, string canonicalUtf8Hex)
        {
            var bytes = CanonicalJson.Serialize(CanonicalJson.Parse(json));

            Assert.That(Encoding.UTF8.GetString(bytes), Is.EqualTo(canonical));
            Assert.That(Convert.ToHexString(bytes).ToLowerInvariant(), Is.EqualTo(canonicalUtf8Hex));

            // The canonical text is its own canonical form
            Assert.That(CanonicalJson.SerializeToString(CanonicalJson.Parse(canonical)), Is.EqualTo(canonical));
        }

        [TestCaseSource(nameof(Refused))]
        public void AJsonTextOutsideTheAllowedValuesIsRefused(string json)
        {
            Assert.That(() => CanonicalJson.Parse(json), Throws.TypeOf<SignedEnvelopeException>());
        }

        [Test]
        public void TheVectorFileHoldsTheRfcVectors()
        {
            // A vector file that lost its entries would pass the tests above with nothing tested
            Assert.That(Canonical().Count(), Is.GreaterThanOrEqualTo(10));
            Assert.That(Refused().Count(), Is.GreaterThanOrEqualTo(15));
            Assert.That(Canonical().Count(c => c.TestName.Contains("RFC 8785")), Is.GreaterThanOrEqualTo(5));
        }

        [Test]
        public void ValuesMadeInCodeAreWrittenTheSameWay()
        {
            var value = new SortedDictionary<string, object>
            {
                { "title", "Salg af båd" },
                { "pages", 12 },
                { "bytes", 9007199254740991L },
                { "final", true },
                { "draft", false },
                { "parties", new List<object> { "odin.valhalla.com", "thor.valhalla.com" } },
                { "tags", new[] { "boat", "sale" } },
                { "counts", new List<long> { 3, 1, 2 } },
                { "boat", new Dictionary<string, object> { { "name", "Skíðblaðnir" }, { "lengthMeters", 9 } } }
            };

            Assert.That(CanonicalJson.SerializeToString(value), Is.EqualTo(
                "{\"boat\":{\"lengthMeters\":9,\"name\":\"Skíðblaðnir\"},\"bytes\":9007199254740991,\"counts\":[3,1,2],\"draft\":false,\"final\":true," +
                "\"pages\":12,\"parties\":[\"odin.valhalla.com\",\"thor.valhalla.com\"],\"tags\":[\"boat\",\"sale\"],\"title\":\"Salg af båd\"}"));
        }

        [Test]
        public void MemberOrderDoesNotFollowTheDictionaryOrTheCulture()
        {
            // A SortedDictionary sorts by the culture's rules ("a" before "B"); the canonical order is by code unit ("B" before "a")
            var sorted = new SortedDictionary<string, object> { { "a", 1 }, { "B", 2 }, { "å", 3 }, { "z", 4 } };
            var unsorted = new Dictionary<string, object> { { "z", 4 }, { "å", 3 }, { "B", 2 }, { "a", 1 } };

            const string expected = "{\"B\":2,\"a\":1,\"z\":4,\"å\":3}";
            Assert.That(CanonicalJson.SerializeToString(sorted), Is.EqualTo(expected));
            Assert.That(CanonicalJson.SerializeToString(unsorted), Is.EqualTo(expected));
        }

        // Rule 9: no decimals, and nothing else that is not text, a whole number, true/false, an object or a list
        private static readonly object[] NotAllowed =
        {
            1.5, 1.5f, 1.5m, 2.0, DateTime.UnixEpoch, Guid.Empty, 'c', new byte[] { 1 }, 5u, (short)5, 5UL,
            new Dictionary<string, string> { { "a", "b" } }, new object()
        };

        [TestCaseSource(nameof(NotAllowed))]
        public void AValueOfAnotherTypeIsRefused(object value)
        {
            Assert.That(() => CanonicalJson.Serialize(new SortedDictionary<string, object> { { "value", value } }),
                Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(CanonicalJson.FindProblem(new List<object> { value }), Is.Not.Null);
        }

        [Test]
        public void NullIsNotWritten()
        {
            Assert.That(() => CanonicalJson.Serialize(new SortedDictionary<string, object> { { "role", null } }),
                Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("left out"));
            Assert.That(() => CanonicalJson.Serialize(null), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(() => CanonicalJson.Serialize(new List<object> { null }), Throws.TypeOf<SignedEnvelopeException>());
        }

        [Test]
        public void ANumberBeyondTheRangeIsRefused()
        {
            Assert.That(CanonicalJson.SerializeToString(new List<object> { CanonicalJson.MaxNumber, -CanonicalJson.MaxNumber }),
                Is.EqualTo("[9007199254740991,-9007199254740991]"));
            Assert.That(() => CanonicalJson.Serialize(new List<object> { CanonicalJson.MaxNumber + 1 }), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(() => CanonicalJson.Serialize(new List<object> { -CanonicalJson.MaxNumber - 1 }), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(() => CanonicalJson.Serialize(new List<object> { long.MaxValue }), Throws.TypeOf<SignedEnvelopeException>());
        }

        [Test]
        public void HalfASurrogatePairMadeInCodeIsRefused()
        {
            var high = ((char)0xD83D).ToString();
            var low = ((char)0xDE00).ToString();

            Assert.That(CanonicalJson.Serialize(high + low), Is.EqualTo(new byte[] { 0x22, 0xF0, 0x9F, 0x98, 0x80, 0x22 }));
            Assert.That(() => CanonicalJson.Serialize(high), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(() => CanonicalJson.Serialize(low + high), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(() => CanonicalJson.Serialize(new SortedDictionary<string, object> { { "a" + low, 1 } }), Throws.TypeOf<SignedEnvelopeException>());
        }

        [Test]
        public void HalfASurrogatePairWrittenOutIsRefusedOnReading()
        {
            var high = ((char)0xD83D).ToString();
            var low = ((char)0xDE00).ToString();

            Assert.That(CanonicalJson.Parse("\"" + high + low + "\""), Is.EqualTo(high + low));

            // Not as an escape: the character itself stands in the text
            foreach (var json in new[] { "\"" + high + "\"", "[\"a" + low + "\"]", "{\"" + low + high + "\":1}" })
            {
                Assert.That(() => CanonicalJson.Parse(json), Throws.TypeOf<SignedEnvelopeException>(), json);
            }

            // The same as an escape
            Assert.That(() => CanonicalJson.Parse("\"\\ud83d\""), Throws.TypeOf<SignedEnvelopeException>());
        }

        //
        // Objects and lists are nested at most 64 levels, the value written or read being level 1. A writer
        // refuses exactly what a reader refuses.
        //

        // "levels" objects or lists, one inside the other, around the innermost value
        private static object Nested(int levels, bool lists, object innermost)
        {
            var value = innermost;
            for (var i = 0; i < levels; i++)
                value = lists ? new List<object> { value } : new SortedDictionary<string, object> { { "a", value } };
            return value;
        }

        private static readonly object[] Innermost = { "x", new SortedDictionary<string, object>(), new List<object>() };

        [Test]
        public void TheDeepestNestingIsWrittenAndRead([Values] bool lists, [Values(0, 1, 2)] int innermost)
        {
            // The innermost object or list of them all is on level 64
            var isContainer = innermost > 0;
            var value = Nested(isContainer ? 63 : 64, lists, Innermost[innermost]);

            Assert.That(CanonicalJson.FindProblem(value), Is.Null);
            var json = CanonicalJson.SerializeToString(value);
            Assert.That(CanonicalJson.SerializeToString(CanonicalJson.Parse(json)), Is.EqualTo(json));
        }

        [Test]
        public void OneLevelDeeperIsRefusedByTheWriterAndByTheReader([Values] bool lists, [Values(0, 1, 2)] int innermost)
        {
            var isContainer = innermost > 0;
            var deepest = Nested(isContainer ? 63 : 64, lists, Innermost[innermost]);
            var value = Nested(1, lists, deepest);

            Assert.That(CanonicalJson.FindProblem(value), Is.Not.Null.And.Contains("64 levels"));
            Assert.That(() => CanonicalJson.Serialize(value), Throws.TypeOf<SignedEnvelopeException>());

            // As another implementation would write it
            var json = (lists ? "[" : "{\"a\":") + CanonicalJson.SerializeToString(deepest) + (lists ? "]" : "}");
            Assert.That(() => CanonicalJson.Parse(json), Throws.TypeOf<SignedEnvelopeException>());
        }

        [Test]
        public void ReadingGivesTextWholeNumbersTrueFalseObjectsAndLists()
        {
            var read = (SortedDictionary<string, object>)CanonicalJson.Parse(
                "{\"text\":\"a\",\"number\":7,\"yes\":true,\"no\":false,\"object\":{\"inner\":{\"deep\":\"x\"}},\"list\":[1,\"two\",[3]]}");

            Assert.That(read["text"], Is.EqualTo("a"));
            Assert.That(read["number"], Is.EqualTo(7L).And.TypeOf<long>());
            Assert.That(read["yes"], Is.EqualTo(true));
            Assert.That(read["no"], Is.EqualTo(false));
            var inner = (SortedDictionary<string, object>)((SortedDictionary<string, object>)read["object"])["inner"];
            Assert.That(inner["deep"], Is.EqualTo("x"));
            var list = (List<object>)read["list"];
            Assert.That(list[0], Is.EqualTo(1L));
            Assert.That(list[1], Is.EqualTo("two"));
            Assert.That(((List<object>)list[2])[0], Is.EqualTo(3L));
        }

        [Test]
        [SetCulture("da-DK")]
        public void TheBytesAreTheSameWhereDecimalsAreWrittenWithAComma()
        {
            Assert.That(1.5.ToString(), Is.EqualTo("1,5"), "the test does not run under a comma culture");

            Assert.That(CanonicalJson.SerializeToString(CanonicalJson.Parse("[2.0,-7.0,1e3,-0,1234567]")), Is.EqualTo("[2,-7,1000,0,1234567]"));
            Assert.That(CanonicalJson.SerializeToString(new List<object> { -1234567, 1234567L }), Is.EqualTo("[-1234567,1234567]"));
            Assert.That(() => CanonicalJson.Parse("[1,5]"), Throws.Nothing); // two numbers, not one and a half
            Assert.That(() => CanonicalJson.Parse("[1.5]"), Throws.TypeOf<SignedEnvelopeException>());
        }

        [Test]
        [SetCulture("sv-SE")]
        public void TheBytesAreTheSameWhereTheMinusSignIsAnotherCharacter()
        {
            Assert.That(CanonicalJson.SerializeToString(new List<object> { -5, -5L }), Is.EqualTo("[-5,-5]"));
            Assert.That(CanonicalJson.SerializeToString(CanonicalJson.Parse("[-5]")), Is.EqualTo("[-5]"));
        }
    }
}
