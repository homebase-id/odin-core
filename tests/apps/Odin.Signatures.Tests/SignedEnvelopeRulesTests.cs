using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Identity;
using Odin.Core.Time;
using static Odin.Signatures.Tests.TestHelpers;

namespace Odin.Signatures.Tests
{
    /// <summary>
    /// The rules of issue #2400 for signing, closing and checking a signed envelope, one group of tests a rule.
    /// </summary>
    public class SignedEnvelopeRulesTests
    {
        private Party _odin, _thor, _loki, _notarius, _secondNotarius;

        // Once for the class: no test changes a party or its key
        [OneTimeSetUp]
        public void Setup()
        {
            _odin = new Party("odin.valhalla.com");
            _thor = new Party("thor.valhalla.com");
            _loki = new Party("loki.valhalla.com");
            _notarius = new Party("notarius.odin.earth");
            _secondNotarius = new Party("notarius.asgard.earth");
        }

        private SigningKeyCheck AllKeys => KeysOf(_odin, _thor, _loki, _notarius, _secondNotarius);

        private static readonly byte[] Contract = Encoding.UTF8.GetBytes("We agree.");

        private static SignedEnvelope NewEnvelope(params Party[] signers)
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeContract, "sale");
            envelope.AddContent("contract.txt", Contract);
            envelope.SetAdditionalInfo(new SortedDictionary<string, object> { { "title", "Sale of a boat" }, { "price", "1500.00 EUR" } });
            if (signers.Length > 0)
                envelope.SetSigners(signers.Select(s => s.Identity));
            return new SignedEnvelope { Envelope = envelope };
        }

        // By the notarius of these tests unless another is named, with every party's key known
        private Task Close(SignedEnvelope envelope, Party notarius = null)
        {
            return TestHelpers.Close(envelope, notarius ?? _notarius, AllKeys);
        }

        private static void AssertIntact(SignedEnvelope envelope, bool complete)
        {
            var result = envelope.CheckIntact();
            Assert.That(result.Problem, Is.Null);
            Assert.That(result.Intact, Is.True);
            Assert.That(result.Complete, Is.EqualTo(complete));
        }

        private static void AssertNotIntact(SignedEnvelope envelope, string problem)
        {
            var result = envelope.CheckIntact();
            Assert.That(result.Problem, Does.Contain(problem));
            Assert.That(result.Intact, Is.False);
            Assert.That(result.Complete, Is.False);
        }

        private static SignedEnvelope RoundTrip(SignedEnvelope envelope) => SignedEnvelope.Deserialize(envelope.GetCompactSortedJson());

        //
        // Rule 2, signers: one or more Homebase identities sign, each once. The envelope may list who is meant
        // to sign; the list is part of what every signer signs, and the envelope is complete when all of them have.
        //

        [Test]
        public void OneOrMoreIdentitiesSign()
        {
            var envelope = NewEnvelope();
            AssertNotIntact(envelope, "Nobody has signed");

            Sign(envelope, _odin);
            AssertIntact(envelope, complete: false);

            Sign(envelope, _thor);
            Sign(envelope, _loki);
            AssertIntact(envelope, complete: false); // no Signers list: never "complete"
            Assert.That(envelope.Signatures.Count, Is.EqualTo(3));
        }

        [Test]
        public void AnIdentitySignsOnce()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin, "seller");

            Assert.That(() => Sign(envelope, _odin, "witness"), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("already signed"));
            Assert.That(envelope.Signatures.Count, Is.EqualTo(1));
        }

        [Test]
        public void AnEnvelopeAnIdentitySignedTwiceIsNotIntact()
        {
            // Both signatures are good ones; put together by hand they break the rule
            var envelope = NewEnvelope();
            Sign(envelope, _odin, "seller");
            var tree = Tree(envelope);
            var second = SignedByHand(_odin, envelope.Envelope.GetCanonicalJson(), Iso(envelope.Signatures[0].TimeStamp.AddSeconds(1)), "witness");
            SignaturesOf(tree).Add(second);

            AssertNotIntact(FromTree(tree), "odin.valhalla.com has signed twice");
        }

        [Test]
        public void TheEnvelopeIsCompleteWhenAllOnTheListHaveSigned()
        {
            var envelope = NewEnvelope(_odin, _thor);

            Sign(envelope, _thor);
            AssertIntact(envelope, complete: false);
            AssertIntact(RoundTrip(envelope), complete: false);

            Sign(envelope, _odin);
            AssertIntact(envelope, complete: true);
            AssertIntact(RoundTrip(envelope), complete: true);
        }

        [Test]
        public void TheListIsPartOfWhatEverySignerSigns()
        {
            var envelope = NewEnvelope(_odin, _thor);
            Sign(envelope, _odin);
            Sign(envelope, _thor);
            AssertIntact(envelope, complete: true);

            // Thor is taken off the list: nothing either of them signed
            var shorter = RoundTrip(envelope);
            shorter.Envelope.Signers.Remove(_thor.Identity);
            AssertNotIntact(shorter, "does not cover this envelope");

            // Loki is put on the list
            var longer = RoundTrip(envelope);
            longer.Envelope.Signers.Add(_loki.Identity);
            AssertNotIntact(longer, "does not cover this envelope");

            // The list is taken away
            var none = RoundTrip(envelope);
            none.Envelope.Signers = null;
            AssertNotIntact(none, "does not cover this envelope");

            // The order of the list is part of it too
            var reordered = RoundTrip(envelope);
            reordered.Envelope.Signers.Reverse();
            AssertNotIntact(reordered, "does not cover this envelope");
        }

        [Test]
        public void WithAListNobodyElseSigns()
        {
            var envelope = NewEnvelope(_odin, _thor);
            Sign(envelope, _odin);

            Assert.That(() => Sign(envelope, _loki), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("not on the Signers list"));
            Assert.That(envelope.Signatures.Count, Is.EqualTo(1));
        }

        [Test]
        public void AnEnvelopeSignedByOneOutsideTheListIsNotIntact()
        {
            // Loki's signature is a good signature of this very envelope
            var envelope = NewEnvelope(_odin, _thor);
            Sign(envelope, _odin);
            Sign(envelope, _thor);
            var tree = Tree(envelope);
            SignaturesOf(tree).Add(SignedByHand(_loki, envelope.Envelope.GetCanonicalJson(), Iso(UnixTimeUtc.Now())));

            AssertNotIntact(FromTree(tree), "loki.valhalla.com has signed and is not on the Signers list");
        }

        [Test]
        public void TheListNamesIdentitiesEachOnce()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeContract, "sale");
            Assert.That(() => envelope.SetSigners(new[] { _odin.Identity, _odin.Identity }), Throws.ArgumentException);
            Assert.That(() => envelope.SetSigners(Array.Empty<OdinId>()), Throws.ArgumentException);
            Assert.That(envelope.Signers, Is.Null);
        }

        //
        // Rule 3: a signature covers the envelope and its own fields
        //

        [Test]
        public void ASignatureCoversTheEnvelope()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin, "seller");

            var signature = envelope.Signatures[0];
            Assert.That(signature.DataHash, Is.EqualTo(SHA256.HashData(envelope.Envelope.GetCanonicalJson())));
            Assert.That(signature.Role, Is.EqualTo("seller"));
            Assert.That(signature.Identity, Is.EqualTo(_odin.Identity));
            Assert.That(signature.PublicKeyJwkBase64Url, Is.EqualTo(_odin.Jwk));
            Assert.That(signature.Version, Is.EqualTo(1));
        }

        private static readonly Dictionary<string, Action<SignedEnvelope>> EnvelopeChanges = new()
        {
            { "content hash", e => e.Envelope.Contents[0].ContentHash[5] ^= 1 },
            { "content length", e => e.Envelope.Contents[0].ContentLength++ },
            { "content name", e => e.Envelope.Contents[0].Name = "other.txt" },
            { "content nonce", e => e.Envelope.Contents[0].ContentNonce[0] ^= 1 },
            { "a content added", e => e.Envelope.AddContent("annex.txt", new byte[] { 1 }) },
            { "type", e => e.Envelope.EnvelopeType = EnvelopeData.EnvelopeTypeDocument },
            { "subtype", e => e.Envelope.EnvelopeSubType = "lease" },
            { "subtype removed", e => e.Envelope.EnvelopeSubType = null },
            { "time", e => e.Envelope.TimeStamp = e.Envelope.TimeStamp.AddSeconds(1) },
            { "info", e => e.Envelope.AdditionalInfo["price"] = "15.00 EUR" },
            { "info removed", e => e.Envelope.AdditionalInfo = null },
            { "signature role", e => e.Signatures[0].Role = "buyer" },
            { "signature time", e => e.Signatures[0].TimeStamp = e.Signatures[0].TimeStamp.AddSeconds(-1) },
            { "signature identity", e => e.Signatures[0].Identity = new OdinId("loki.valhalla.com") },
            { "signature bytes", e => e.Signatures[0].Signature[95] ^= 1 }
        };

        public static IEnumerable<string> EnvelopeChangeNames() => EnvelopeChanges.Keys;

        [TestCaseSource(nameof(EnvelopeChangeNames))]
        public void AChangeAfterSigningShows(string what)
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin, "seller");
            AssertIntact(envelope, complete: false);

            EnvelopeChanges[what](envelope);

            Assert.That(envelope.CheckIntact().Intact, Is.False, $"intact after a change to the {what}");
            Assert.That(envelope.CheckIntact().Problem, Is.Not.Null);
        }

        [Test]
        public void SignaturesAreOrderedByTimeThenByIdentity()
        {
            var envelope = NewEnvelope();
            var covered = envelope.Envelope.GetCanonicalJson();
            var tree = Tree(envelope);
            var signatures = SignaturesOf(tree);
            signatures.Add(SignedByHand(_thor, covered, "2026-12-26T14:17:03Z"));
            signatures.Add(SignedByHand(_odin, covered, "2026-12-26T14:17:03Z")); // the same second as thor, as signatures made one after the other often are: by identity
            signatures.Add(SignedByHand(_loki, covered, "2026-12-26T14:17:01Z"));

            var loaded = FromTree(tree);

            Assert.That(loaded.Signatures.Select(s => s.Identity.DomainName),
                Is.EqualTo(new[] { "loki.valhalla.com", "odin.valhalla.com", "thor.valhalla.com" }));
            AssertIntact(loaded, complete: false);
        }

        [Test]
        public async Task ALoadedEnvelopesSignaturesAreInOrderHoweverTheyWereWritten()
        {
            // A reader puts the signatures in order, whatever order the document has them in
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            Sign(envelope, _thor); // in the same second or a later one: after odin either way
            await Close(envelope);

            var tree = Tree(envelope);
            SignaturesOf(tree).Reverse(); // written newest first
            var json = CanonicalJson.SerializeToString(tree);

            foreach (var loaded in new[] { SignedEnvelope.Deserialize(json), JsonSerializer.Deserialize<SignedEnvelope>(json) })
            {
                Assert.That(loaded.Signatures.Select(s => s.Identity.DomainName), Is.EqualTo(new[] { "odin.valhalla.com", "thor.valhalla.com" }));
                AssertIntact(loaded, complete: false); // the closure covers the signatures in their order
            }
        }

        //
        // Rule 4, closing: a notarius signs the envelope and every signature. After the first closure nobody
        // else signs. More closures may follow, each covering everything before it.
        //

        [Test]
        public async Task AClosureCoversTheEnvelopeAndEverySignature()
        {
            var envelope = NewEnvelope(_odin, _thor);
            Sign(envelope, _odin, "seller");
            Sign(envelope, _thor, "buyer");
            await Close(envelope);

            Assert.That(envelope.NotariusPublicus.Count, Is.EqualTo(1));
            AssertIntact(envelope, complete: true);

            // What it covers, put together by hand: Envelope, Signatures, and NotariusPublicus as an empty list
            var tree = Tree(envelope);
            tree["NotariusPublicus"] = new List<object>();
            var closure = envelope.NotariusPublicus[0];
            Assert.That(closure.DataHash, Is.EqualTo(SHA256.HashData(CanonicalJson.Serialize(tree))));
            Assert.That(Es384.Verify(closure.PublicKeyJwkBase64Url, closure.GetBytesToSign(), closure.Signature), Is.True);
            Assert.That(closure.Identity, Is.EqualTo(_notarius.Identity));
        }

        [Test]
        public async Task ASignatureTakenAwayOrChangedAfterTheClosureShows()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin, "seller");
            Sign(envelope, _thor, "buyer");
            await Close(envelope);
            AssertIntact(envelope, complete: false);

            var removed = RoundTrip(envelope);
            removed.Signatures.RemoveAt(1);
            AssertNotIntact(removed, "The closure of notarius.odin.earth does not cover");

            // A signature swapped for another good signature by the same identity
            var swapped = Tree(envelope);
            var signatures = SignaturesOf(swapped);
            signatures.RemoveAt(signatures.FindIndex(s => (string)((SortedDictionary<string, object>)s)["Identity"] == "thor.valhalla.com"));
            signatures.Add(SignedByHand(_thor, envelope.Envelope.GetCanonicalJson(), Iso(envelope.Signatures[0].TimeStamp), "witness"));
            AssertNotIntact(FromTree(swapped), "The closure of notarius.odin.earth does not cover");
        }

        [Test]
        public async Task AfterTheFirstClosureNobodyElseSigns()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            await Close(envelope);

            Assert.That(() => Sign(envelope, _thor), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("closed"));
            Assert.That(() => envelope.PrepareEnvelopeSignature(_thor.Identity, _thor.Jwk), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(envelope.Signatures.Count, Is.EqualTo(1));
            AssertIntact(envelope, complete: false);
        }

        [Test]
        public async Task TheClosuresAreTakenOffSomebodyElseSignsAndTheEnvelopeIsClosedAgain()
        {
            var envelope = NewEnvelope(_odin, _thor);
            Sign(envelope, _odin);
            await Close(envelope);
            AssertIntact(envelope, complete: false); // closed before everyone on the list had signed
            var closedEarly = RoundTrip(envelope);

            envelope.RemoveClosures();
            Sign(envelope, _thor);
            await Close(envelope);

            Assert.That(envelope.NotariusPublicus.Count, Is.EqualTo(1));
            AssertIntact(envelope, complete: true);
            AssertIntact(RoundTrip(envelope), complete: true);
            AssertIntact(closedEarly, complete: false); // the copy from before still verifies as it was
        }

        [Test]
        public async Task ASignatureAddedAfterTheClosureShows()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            await Close(envelope);

            var tree = Tree(envelope);
            SignaturesOf(tree).Add(SignedByHand(_thor, envelope.Envelope.GetCanonicalJson(), Iso(UnixTimeUtc.Now().AddSeconds(5))));

            AssertNotIntact(FromTree(tree), "The closure of notarius.odin.earth does not cover");
        }

        // No signature is dated more than the clock tolerance after the first closure, and a notarius does not
        // close over one that is: both rules, and the boundary to the second, are in TimeAndToleranceTests

        [Test]
        public async Task MoreClosuresMayFollowEachCoveringEverythingBeforeIt()
        {
            var envelope = NewEnvelope(_odin);
            Sign(envelope, _odin);
            await Close(envelope);
            await Close(envelope, _secondNotarius);
            await Close(envelope); // the first notarius again, years later with a newer kind of key, say

            Assert.That(envelope.NotariusPublicus.Select(c => c.Identity.DomainName),
                Is.EqualTo(new[] { "notarius.odin.earth", "notarius.asgard.earth", "notarius.odin.earth" }));
            AssertIntact(envelope, complete: true);
            var loaded = RoundTrip(envelope);
            AssertIntact(loaded, complete: true);

            // The second covers the envelope, the signatures and the first closure; the third the first two as well
            for (var i = 0; i < 3; i++)
            {
                var tree = Tree(envelope);
                tree["NotariusPublicus"] = ClosuresOf(tree).Take(i).ToList();
                Assert.That(envelope.NotariusPublicus[i].DataHash, Is.EqualTo(SHA256.HashData(CanonicalJson.Serialize(tree))), $"closure {i}");
            }

            // So an earlier closure cannot be taken away, changed or moved without it showing
            var firstRemoved = RoundTrip(envelope);
            firstRemoved.NotariusPublicus.RemoveAt(0);
            AssertNotIntact(firstRemoved, "does not cover");

            var swapped = RoundTrip(envelope);
            swapped.NotariusPublicus.Reverse();
            AssertNotIntact(swapped, "does not cover");

            var firstChanged = RoundTrip(envelope);
            firstChanged.NotariusPublicus[0].TimeStamp = firstChanged.NotariusPublicus[0].TimeStamp.AddSeconds(1);
            AssertNotIntact(firstChanged, "does not");

            // The last one can be dropped: what is left is the envelope as it was before that closure
            var lastRemoved = RoundTrip(envelope);
            lastRemoved.NotariusPublicus.RemoveAt(2);
            AssertIntact(lastRemoved, complete: true);
        }

        // An envelope carries at most 100 closures: a hundred are taken, and the one after is refused by
        // closing, by the intact check and by a reader
        [Test]
        public async Task AnEnvelopeCarriesAtMostAHundredClosures()
        {
            const string atMost = "at most 100 closures";
            Assert.That(SignedEnvelope.MaxClosures, Is.EqualTo(100));

            // Ninety-nine closures made by hand, as another implementation makes them, by two notarii in turn
            var signed = NewEnvelope(_odin);
            Sign(signed, _odin);
            var ninetyNine = Tree(signed);
            for (var i = 0; i < 99; i++)
                ClosuresOf(ninetyNine).Add(SignedByHand(i % 2 == 0 ? _notarius : _secondNotarius, CanonicalJson.Serialize(ninetyNine), Iso(DateTimeOffset.UtcNow)));
            var envelope = FromTree(ninetyNine);
            Assert.That(envelope.NotariusPublicus.Count, Is.EqualTo(99));

            // Closing adds the hundredth. A hundred: closed, intact, written and read
            await Close(envelope);
            Assert.That(envelope.NotariusPublicus.Count, Is.EqualTo(100));
            AssertIntact(envelope, complete: true);
            var hundred = RoundTrip(envelope);
            Assert.That(hundred.NotariusPublicus.Count, Is.EqualTo(100));
            AssertIntact(hundred, complete: true);

            // Closing refuses to add the one after, in one step and in each of the two. The closure handed to
            // step two is a good one: it covers the envelope, the signature and the hundred closures
            Assert.That(async () => await Close(envelope), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(atMost));
            Assert.That(async () => await envelope.PrepareNotariusPublicusAsync(_notarius.Identity, _notarius.Jwk, AllKeys),
                Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(atMost));
            var oneMore = SignatureData.Prepare(CanonicalJson.Serialize(Tree(envelope)), _notarius.Identity, _notarius.Jwk);
            Assert.That(() => envelope.AddNotariusPublicus(oneMore, Es384.Sign(_notarius.Pwd, _notarius.Key, oneMore.GetBytesToSign())),
                Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(atMost));
            Assert.That(envelope.NotariusPublicus.Count, Is.EqualTo(100));
            AssertIntact(envelope, complete: true);

            // A reader refuses a document with the one after, a good closure like the first ninety-nine
            var tree = Tree(envelope);
            ClosuresOf(tree).Add(SignedByHand(_secondNotarius, CanonicalJson.Serialize(tree), Iso(DateTimeOffset.UtcNow)));
            Assert.That(ClosuresOf(tree).Count, Is.EqualTo(101));
            Assert.That(() => FromTree(tree), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(atMost));
            Assert.That(() => JsonSerializer.Deserialize<SignedEnvelope>(CanonicalJson.SerializeToString(tree)),
                Throws.TypeOf<JsonException>().With.Message.Contains(atMost));

            // An envelope built in code with the one after is not intact, and is not written
            var builtInCode = RoundTrip(envelope);
            builtInCode.NotariusPublicus.Add(SignatureData.NewSignature(CanonicalJson.Serialize(Tree(envelope)),
                _notarius.Identity, _notarius.Pwd, _notarius.Key));
            Assert.That(builtInCode.NotariusPublicus.Count, Is.EqualTo(101));
            AssertNotIntact(builtInCode, atMost);
            Assert.That(() => builtInCode.GetCompactSortedJson(), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(atMost));

            // With the one after taken off again it is the hundred it was
            builtInCode.NotariusPublicus.RemoveAt(100);
            AssertIntact(builtInCode, complete: true);
        }

        //
        // Rule 5: before closing, the notarius checks every signature and that each key is that identity's
        // signing key. An envelope nobody signed is not closed.
        //

        [Test]
        public void AnEnvelopeNobodySignedIsNotClosed()
        {
            var envelope = NewEnvelope();

            Assert.That(async () => await Close(envelope), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("Nobody has signed"));
            Assert.That(envelope.NotariusPublicus, Is.Empty);
        }

        [Test]
        public void AnEnvelopeWithASignatureThatDoesNotVerifyIsNotClosed()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            Sign(envelope, _thor);
            envelope.Signatures[1].Signature[3] ^= 1;

            Assert.That(async () => await Close(envelope), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("does not verify"));
            Assert.That(envelope.NotariusPublicus, Is.Empty);
        }

        [Test]
        public void AnEnvelopeWithAKeyThatIsNotConfirmedIsNotClosed()
        {
            // Loki signs as thor, with a key of his own. The signature verifies with the key it carries.
            var envelope = NewEnvelope(_odin, _thor);
            Sign(envelope, _odin);
            envelope.CreateEnvelopeSignature(_thor.Identity, _loki.Pwd, _loki.Key);
            AssertIntact(envelope, complete: true);

            Assert.That(async () => await Close(envelope),
                Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("the key is not confirmed for thor.valhalla.com"));
            Assert.That(envelope.NotariusPublicus, Is.Empty);
        }

        [Test]
        public void ClosingAsksAboutEveryKey()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            Sign(envelope, _thor);

            var asked = new List<string>();
            SigningKeyCheck check = (identity, key) =>
            {
                asked.Add(identity.DomainName);
                return Task.FromResult(true);
            };

            Assert.DoesNotThrowAsync(() => envelope.SignNotariusPublicusAsync(_notarius.Identity, _notarius.Pwd, _notarius.Key, check));
            Assert.That(asked, Is.EquivalentTo(new[] { "odin.valhalla.com", "thor.valhalla.com" }));

            // A second closure asks about the first closure's key as well
            asked.Clear();
            Assert.DoesNotThrowAsync(() => envelope.SignNotariusPublicusAsync(_secondNotarius.Identity, _secondNotarius.Pwd, _secondNotarius.Key, check));
            Assert.That(asked, Is.EquivalentTo(new[] { "odin.valhalla.com", "thor.valhalla.com", "notarius.odin.earth" }));

            Assert.That(async () => await envelope.SignNotariusPublicusAsync(_notarius.Identity, _notarius.Pwd, _notarius.Key, null),
                Throws.ArgumentNullException, "there is no closing without the check");
        }

        [Test]
        public async Task AClosureIsNotMadeWithAP256Key()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            var pwd = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
            var p256 = new EccFullKeyData(pwd, EccKeySize.P256, 1);

            Assert.That(async () => await envelope.SignNotariusPublicusAsync(_notarius.Identity, pwd, p256, AllKeys), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(() => envelope.CreateEnvelopeSignature(_thor.Identity, pwd, p256), Throws.TypeOf<SignedEnvelopeException>());

            await Close(envelope);
            AssertIntact(envelope, complete: false);
        }

        //
        // Rule 7: checking gives two results, "intact" and "keys confirmed"
        //

        [Test]
        public async Task IntactAndKeysConfirmedAreTwoResults()
        {
            // Intact, keys confirmed
            var good = NewEnvelope(_odin, _thor);
            Sign(good, _odin);
            Sign(good, _thor);
            await Close(good);
            AssertIntact(good, complete: true);
            var keys = await good.CheckKeysConfirmedAsync(AllKeys);
            Assert.That(keys.KeysConfirmed, Is.True);
            Assert.That(keys.NotConfirmed, Is.Empty);

            // Intact, keys not confirmed: loki signed as thor with his own key
            var forged = NewEnvelope(_odin, _thor);
            Sign(forged, _odin);
            forged.CreateEnvelopeSignature(_thor.Identity, _loki.Pwd, _loki.Key);
            AssertIntact(forged, complete: true);
            keys = await forged.CheckKeysConfirmedAsync(AllKeys);
            Assert.That(keys.KeysConfirmed, Is.False);
            Assert.That(keys.NotConfirmed, Is.EqualTo(new[] { _thor.Identity }));

            // Not intact, keys confirmed: the content hash was changed after signing
            var changed = RoundTrip(good);
            changed.Envelope.Contents[0].ContentHash[0] ^= 1;
            AssertNotIntact(changed, "does not cover this envelope");
            keys = await changed.CheckKeysConfirmedAsync(AllKeys);
            Assert.That(keys.KeysConfirmed, Is.True);
        }

        [Test]
        public async Task TheKeysOfAnEnvelopeNobodySignedAreNotConfirmed()
        {
            SigningKeyCheck yesToAll = (_, _) => Task.FromResult(true);

            // Nobody was asked about, so nothing was confirmed: whatever the key check would answer
            var unsigned = NewEnvelope(_odin, _thor);
            foreach (var check in new[] { AllKeys, yesToAll, (_, _) => Task.FromResult(false) })
            {
                var keys = await unsigned.CheckKeysConfirmedAsync(check);
                Assert.That(keys.KeysConfirmed, Is.False);
                Assert.That(keys.NotConfirmed, Is.Empty);
            }

            // The same read from a document
            Assert.That((await RoundTrip(unsigned).CheckKeysConfirmedAsync(yesToAll)).KeysConfirmed, Is.False);

            // And with a closure whose key is the notarius' own: there is still no signature
            var closedOnly = NewEnvelope(_odin, _thor);
            closedOnly.NotariusPublicus.Add(SignatureData.NewSignature(CanonicalJson.Serialize(Tree(closedOnly)),
                _notarius.Identity, _notarius.Pwd, _notarius.Key));
            var closedOnlyKeys = await closedOnly.CheckKeysConfirmedAsync(AllKeys);
            Assert.That(closedOnlyKeys.KeysConfirmed, Is.False);
            Assert.That(closedOnlyKeys.NotConfirmed, Is.Empty);

            // With one signature whose key is the signer's, the keys are confirmed
            Sign(unsigned, _odin);
            var signedKeys = await unsigned.CheckKeysConfirmedAsync(AllKeys);
            Assert.That(signedKeys.KeysConfirmed, Is.True);
            Assert.That(signedKeys.NotConfirmed, Is.Empty);
        }

        [Test]
        public async Task KeysConfirmedAsksForEverySignatureAndClosure()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            Sign(envelope, _thor);
            await Close(envelope);
            await Close(envelope, _secondNotarius);

            // The first notarius has replaced its key since: its closure's key is no longer confirmed
            var keys = await envelope.CheckKeysConfirmedAsync(KeysOf(_odin, _thor, new Party("notarius.odin.earth"), _secondNotarius));
            Assert.That(keys.KeysConfirmed, Is.False);
            Assert.That(keys.NotConfirmed.Select(i => i.DomainName), Is.EqualTo(new[] { "notarius.odin.earth" }));

            keys = await envelope.CheckKeysConfirmedAsync(KeysOf(_odin));
            Assert.That(keys.NotConfirmed.Select(i => i.DomainName),
                Is.EqualTo(new[] { "thor.valhalla.com", "notarius.odin.earth", "notarius.asgard.earth" }));

            Assert.That(async () => await envelope.CheckKeysConfirmedAsync(null), Throws.ArgumentNullException);
        }

        [Test]
        public async Task TheLibraryAsksThroughTheCallersFunctionWithTheKeyTheSignatureCarries()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);

            var asked = new List<(string identity, string key)>();
            await envelope.CheckKeysConfirmedAsync((identity, key) =>
            {
                asked.Add((identity.DomainName, key));
                return Task.FromResult(true);
            });

            Assert.That(asked, Is.EqualTo(new[] { ("odin.valhalla.com", _odin.Jwk) }));
        }

        //
        // Rule 8, versions: every part carries one. A reader refuses a version or an algorithm it doesn't know.
        //

        [Test]
        public async Task EveryPartCarriesItsVersion()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            await Close(envelope);

            using var json = JsonDocument.Parse(envelope.GetCompactSortedJson());
            Assert.That(json.RootElement.GetProperty("Envelope").GetProperty("Version").GetInt32(), Is.EqualTo(1));
            Assert.That(json.RootElement.GetProperty("Signatures")[0].GetProperty("Version").GetInt32(), Is.EqualTo(1));
            Assert.That(json.RootElement.GetProperty("NotariusPublicus")[0].GetProperty("Version").GetInt32(), Is.EqualTo(1));
        }

        // System.Text.Json reports a refused envelope as its own exception, the one ASP.NET answers with a 400
        private static NUnit.Framework.Constraints.IResolveConstraint RefusedThroughTheSerializer =>
            Throws.TypeOf<JsonException>().With.InnerException.TypeOf<SignedEnvelopeException>();

        [Test]
        public void TheSerializerRefusesWithItsOwnExceptionAndTheSameMessage()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            var tree = Tree(envelope);
            Envelope(tree)["Version"] = 3;
            var json = CanonicalJson.SerializeToString(tree);

            var refused = Assert.Throws<SignedEnvelopeException>(() => SignedEnvelope.Deserialize(json));
            Assert.That(refused.Message, Does.Contain("version 3"));

            var throughTheSerializer = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SignedEnvelope>(json));
            Assert.That(throughTheSerializer.Message, Is.EqualTo(refused.Message));
            Assert.That(throughTheSerializer.InnerException, Is.TypeOf<SignedEnvelopeException>());
            Assert.That(throughTheSerializer.InnerException.Message, Is.EqualTo(refused.Message));

            // The same when the envelope is a member of what is read, as in a request's body
            var inABody = Assert.Throws<JsonException>(() =>
                JsonSerializer.Deserialize<Dictionary<string, SignedEnvelope>>("{\"signedEnvelope\":" + json + "}"));
            Assert.That(inABody.Message, Is.EqualTo(refused.Message));
            Assert.That(inABody.InnerException, Is.TypeOf<SignedEnvelopeException>());
        }

        private static readonly Dictionary<string, Action<SortedDictionary<string, object>>> Refusals = new()
        {
            { "no envelope version", t => Envelope(t).Remove("Version") },
            { "envelope version 0", t => Envelope(t)["Version"] = 0 },
            { "envelope version 3", t => Envelope(t)["Version"] = 3 },
            { "envelope version as text", t => Envelope(t)["Version"] = "1" },
            { "no signature version", t => Signature(t).Remove("Version") },
            { "signature version 3", t => Signature(t)["Version"] = 3 },
            { "no closure version", t => Closure(t).Remove("Version") },
            { "closure version 3", t => Closure(t)["Version"] = 3 },
            { "unknown signature algorithm", t => Signature(t)["SignatureAlgorithm"] = "ES512" },
            { "unknown closure algorithm", t => Closure(t)["SignatureAlgorithm"] = "ML-DSA-65" },
            { "unknown data hash algorithm", t => Signature(t)["DataHashAlgorithm"] = "SHA-512" },
            { "unknown content hash algorithm", t => Content(t)["ContentHashAlgorithm"] = "SHA-1" },
            { "unknown member in the envelope", t => Envelope(t)["Comment"] = "hello" },
            { "unknown member in a signature", t => Signature(t)["Comment"] = "hello" },
            { "unknown member in a content", t => Content(t)["Comment"] = "hello" },
            { "unknown member beside the envelope", t => t["Comment"] = "hello" },
            { "no envelope", t => t.Remove("Envelope") },
            { "no contents", t => Envelope(t).Remove("Contents") },
            { "empty contents", t => Envelope(t)["Contents"] = new List<object>() },
            { "no content name", t => Content(t).Remove("Name") },
            { "no envelope type", t => Envelope(t).Remove("EnvelopeType") },
            { "no time", t => Envelope(t).Remove("TimeStamp") },
            { "no signature time", t => Signature(t).Remove("TimeStamp") },
            { "time as a number", t => Envelope(t)["TimeStamp"] = 1798294614000L },
            { "signature time with a fraction", t => Signature(t)["TimeStamp"] = "2026-12-26T14:16:54.000Z" },
            { "closure time with an offset", t => Closure(t)["TimeStamp"] = "2026-12-26T14:16:54+00:00" },
            { "no signature", t => Signature(t).Remove("Signature") },
            { "no identity", t => Signature(t).Remove("Identity") },
            { "no public key", t => Signature(t).Remove("PublicKeyJwkBase64Url") },
            { "identity not in lower case", t => Signature(t)["Identity"] = "Odin.Valhalla.com" },
            { "identity that is no domain name", t => Signature(t)["Identity"] = "odin" },
            { "signer not in lower case", t => Envelope(t)["Signers"] = new List<object> { "ODIN.valhalla.com" } },
            { "signers not a list", t => Envelope(t)["Signers"] = "odin.valhalla.com" },
            { "empty signers", t => Envelope(t)["Signers"] = new List<object>() },
            { "a signer twice", t => Envelope(t)["Signers"] = new List<object> { "odin.valhalla.com", "odin.valhalla.com" } },
            { "base64 without padding", t => Signature(t)["DataHash"] = ((string)Signature(t)["DataHash"]).TrimEnd('=') },
            { "base64url", t => Content(t)["ContentNonce"] = Base64UrlEncoder.Encode(new byte[] { 0xfb, 0xff, 0xfe, 0xfb, 0xff, 0xfe, 0xfb, 0xff, 0xfe, 0xfb, 0xff, 0xfe, 0xfb, 0xff, 0xfe, 0xfb, 0xff, 0xfe, 0xfb, 0xff, 0xfe, 0xfb, 0xff, 0xfe, 0xfb, 0xff, 0xfe, 0xfb, 0xff, 0xfe, 0xfb, 0xff }) },
            { "base64 with a space in it", t => Signature(t)["DataHash"] = ((string)Signature(t)["DataHash"]).Insert(8, " ") },
            { "base64 with bits set beyond the last byte", t => Signature(t)["DataHash"] = WithStrayBits((string)Signature(t)["DataHash"]) },
            { "short nonce", t => Content(t)["ContentNonce"] = Convert.ToBase64String(new byte[16]) },
            { "signature in DER", t => Signature(t)["Signature"] = Convert.ToBase64String(new byte[] { 0x30, 0x06, 0x02, 0x01, 0x01, 0x02, 0x01, 0x01 }) },
            { "role not text", t => Signature(t)["Role"] = 7 },
            { "info not an object", t => Envelope(t)["AdditionalInfo"] = "title" },
            { "signatures not a list", t => t["Signatures"] = Signature(t) }
        };

        // The same 32 bytes written another way: the last character before the padding carries two bits no byte uses
        private static string WithStrayBits(string base64)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
            var last = base64.Length - 2;
            var changed = base64.Substring(0, last) + alphabet[alphabet.IndexOf(base64[last]) | 1] + "=";
            Assert.That(changed, Is.Not.EqualTo(base64));
            Assert.That(Convert.FromBase64String(changed), Is.EqualTo(Convert.FromBase64String(base64)), "the same bytes");
            return changed;
        }

        public static IEnumerable<string> RefusalNames() => Refusals.Keys;

        // A missing Version is refused because Version is required, and the message says just that
        private static readonly Dictionary<string, string> RefusalMessages = new()
        {
            { "no envelope version", "Envelope has no Version" },
            { "no signature version", "Signatures[0] has no Version" },
            { "no closure version", "NotariusPublicus[0] has no Version" }
        };

        [TestCaseSource(nameof(RefusalNames))]
        public async Task AReaderRefuses(string what)
        {
            var envelope = NewEnvelope(_odin);
            Sign(envelope, _odin, "seller");
            await Close(envelope);
            var tree = Tree(envelope);
            Assert.That(() => FromTree(tree), Throws.Nothing);

            Refusals[what](tree);
            var json = CanonicalJson.SerializeToString(tree);

            var refused = Assert.Throws<SignedEnvelopeException>(() => SignedEnvelope.Deserialize(json));
            if (RefusalMessages.TryGetValue(what, out var message))
                Assert.That(refused.Message, Is.EqualTo(message));
            Assert.That(() => JsonSerializer.Deserialize<SignedEnvelope>(json), RefusedThroughTheSerializer,
                "the serializer must not be a way around the reader");
        }

        [TestCase("{\"Envelope\":{\"Version\":1,\"EnvelopeType\":\"document\",\"TimeStamp\":\"2026-12-26T14:16:54Z\",\"Contents\":[]}}")]
        [TestCase("{\"Envelope\":null}")]
        [TestCase("[]")]
        [TestCase("\"envelope\"")]
        [TestCase("")]
        [TestCase("{")]
        public void AReaderRefusesWhatIsNoSignedEnvelope(string json)
        {
            Assert.That(() => SignedEnvelope.Deserialize(json), Throws.TypeOf<SignedEnvelopeException>());
        }

        //
        // SPEC.md, "An identity": the rules of its name. A reader refuses a name that breaks one of them,
        // wherever an identity stands: in a signature, in a closure and on the Signers list
        //

        private static readonly string LabelOf63 = new string('a', 63);

        private static string Labels(int count) => string.Join(".", Enumerable.Repeat("a", count));

        private static TestCaseData Name(string what, string name) => new TestCaseData(what, name).SetArgDisplayNames(what);

        public static IEnumerable<TestCaseData> NamesNoIdentityHas()
        {
            // 3 to 255 characters. A name of fewer than 3 has one label or an empty one as well
            yield return Name("no characters", "");
            yield return Name("two characters, one label", "ab");
            yield return Name("two characters, an empty label", "a.");
            yield return Name("256 characters", $"{LabelOf63}.{LabelOf63}.{LabelOf63}.{new string('a', 62)}.b");

            // 2 to 126 labels
            yield return Name("one label", "localhost");
            yield return Name("127 labels", Labels(127));

            // A label is 1 to 63 characters
            yield return Name("starts with a dot", ".odin.valhalla.com");
            yield return Name("ends with a dot", "odin.valhalla.com.");
            yield return Name("two dots together", "odin..valhalla.com");
            yield return Name("a first label of 64 characters", $"{LabelOf63}a.valhalla.com");
            yield return Name("a last label of 64 characters", $"odin.valhalla.{LabelOf63}a");

            // A label does not start or end with a hyphen
            yield return Name("the first label starts with a hyphen", "-odin.valhalla.com");
            yield return Name("the first label ends with a hyphen", "odin-.valhalla.com");
            yield return Name("a middle label starts with a hyphen", "odin.-valhalla.com");
            yield return Name("a middle label ends with a hyphen", "odin.valhalla-.com");
            yield return Name("the last label starts with a hyphen", "odin.valhalla.-com");
            yield return Name("the last label ends with a hyphen", "odin.valhalla.com-");

            // a to z, 0 to 9, - and . only
            yield return Name("an underscore", "odin_allfather.valhalla.com");
            yield return Name("a space inside", "odin allfather.valhalla.com");
            yield return Name("a space before", " odin.valhalla.com");
            yield return Name("a space after", "odin.valhalla.com ");
            yield return Name("a line break after", "odin.valhalla.com\n");
            yield return Name("a slash", "odin.valhalla.com/");
            yield return Name("a port", "odin.valhalla.com:443");
            yield return Name("an at sign", "odin@valhalla.com");
            yield return Name("a star", "*.valhalla.com");
            yield return Name("a letter outside ASCII, in Latin-1", "\u00f8din.valhalla.com"); // ødin
            yield return Name("a letter outside ASCII, beyond Latin-1", "\u03bfdin.valhalla.com"); // a Greek omicron for the o

            // Lower case
            yield return Name("a capital first", "Odin.valhalla.com");
            yield return Name("a last label in capitals", "odin.valhalla.COM");
            yield return Name("all capitals", "ODIN.VALHALLA.COM");
        }

        [TestCaseSource(nameof(NamesNoIdentityHas))]
        public async Task AReaderRefusesANameNoIdentityHas(string what, string name)
        {
            var envelope = NewEnvelope(_odin);
            Sign(envelope, _odin, "seller");
            await Close(envelope);
            Assert.That(() => FromTree(Tree(envelope)), Throws.Nothing);

            var places = new (string where, Action<SortedDictionary<string, object>> put)[]
            {
                ("Signatures[0].Identity", t => Signature(t)["Identity"] = name),
                ("NotariusPublicus[0].Identity", t => Closure(t)["Identity"] = name),
                ("Envelope.Signers[0]", t => Envelope(t)["Signers"] = new List<object> { name }),
                ("Envelope.Signers[1]", t => ((List<object>)Envelope(t)["Signers"]).Add(name))
            };

            foreach (var (where, put) in places)
            {
                var tree = Tree(envelope);
                put(tree);
                var json = CanonicalJson.SerializeToString(tree);

                var refused = Assert.Throws<SignedEnvelopeException>(() => SignedEnvelope.Deserialize(json), where);
                Assert.That(refused.Message, Is.EqualTo($"{where} has to be an identity: a domain name in lower case"));
                Assert.That(() => JsonSerializer.Deserialize<SignedEnvelope>(json), RefusedThroughTheSerializer, where);
            }
        }

        // The other side of each rule: the longest, the shortest and the characters a name may have
        public static IEnumerable<TestCaseData> NamesAnIdentityMayHave()
        {
            yield return Name("three characters", "a.b");
            yield return Name("255 characters", $"{LabelOf63}.{LabelOf63}.{LabelOf63}.{new string('a', 61)}.b");
            yield return Name("two labels", "valhalla.com");
            yield return Name("126 labels", Labels(126));
            yield return Name("labels of 63 characters", $"{LabelOf63}.valhalla.{LabelOf63}");
            yield return Name("hyphens inside a label", "o-d--in.val-halla.com");
            yield return Name("a label that starts xn--", "xn--din-0na.valhalla.com");
            yield return Name("digits only", "1.2");
            yield return Name("digits first and last in a label", "0odin9.valhalla.com");
        }

        [TestCaseSource(nameof(NamesAnIdentityMayHave))]
        public async Task AReaderTakesANameAnIdentityMayHave(string what, string name)
        {
            var party = new Party(name);
            Assert.That(party.Identity.DomainName, Is.EqualTo(name));

            // On the Signers list and as the one who signs
            var signedByIt = NewEnvelope(party);
            Sign(signedByIt, party, "seller");
            await TestHelpers.Close(signedByIt, _notarius, KeysOf(party, _notarius));

            var loaded = RoundTrip(signedByIt);
            AssertIntact(loaded, complete: true);
            Assert.That(loaded.Envelope.Signers.Select(s => s.DomainName), Is.EqualTo(new[] { name }));
            Assert.That(loaded.Signatures.Select(s => s.Identity.DomainName), Is.EqualTo(new[] { name }));

            // As the one who closes
            var closedByIt = NewEnvelope(_odin);
            Sign(closedByIt, _odin, "seller");
            await TestHelpers.Close(closedByIt, party, KeysOf(_odin, party));

            loaded = RoundTrip(closedByIt);
            AssertIntact(loaded, complete: true);
            Assert.That(loaded.NotariusPublicus.Select(s => s.Identity.DomainName), Is.EqualTo(new[] { name }));
        }

        //
        // System.Text.Json writes and reads a whole signed envelope, by the format's own reader and writer. A
        // part of one on its own it refuses: its own shape of the part is not the format and not what was signed
        //

        private static NUnit.Framework.Constraints.IResolveConstraint RefusedAsAPart(string part) =>
            Throws.TypeOf<NotSupportedException>()
                .With.Message.Contains($"{part} is a part of a signed envelope and is not written or read on its own")
                .And.Message.Contains("write and read a whole SignedEnvelope, with GetCompactSortedJson and SignedEnvelope.Deserialize");

        [Test]
        public async Task TheSerializerDoesNotWriteAPartOfASignedEnvelopeOnItsOwn()
        {
            var signed = NewEnvelope(_odin);
            Sign(signed, _odin, "seller");
            await Close(signed);

            Assert.That(() => JsonSerializer.Serialize(signed.Envelope), RefusedAsAPart("EnvelopeData"));
            Assert.That(() => JsonSerializer.Serialize(signed.Signatures[0]), RefusedAsAPart("SignatureData"), "a signature");
            Assert.That(() => JsonSerializer.Serialize(signed.NotariusPublicus[0]), RefusedAsAPart("SignatureData"), "a closure");
            Assert.That(() => JsonSerializer.Serialize(signed.Envelope.Contents[0]), RefusedAsAPart("EnvelopeContent"));

            // The same as a member of what is written, and in a list
            Assert.That(() => JsonSerializer.Serialize(new { envelope = signed.Envelope }), RefusedAsAPart("EnvelopeData"));
            Assert.That(() => JsonSerializer.Serialize(signed.Signatures), RefusedAsAPart("SignatureData"));
            Assert.That(() => JsonSerializer.Serialize(signed.Envelope.Contents), RefusedAsAPart("EnvelopeContent"));
            Assert.That(() => JsonSerializer.Serialize<object>(signed.Envelope), RefusedAsAPart("EnvelopeData"));
        }

        [Test]
        public async Task TheSerializerDoesNotReadAPartOfASignedEnvelopeOnItsOwn()
        {
            var signed = NewEnvelope(_odin);
            Sign(signed, _odin, "seller");
            await Close(signed);

            // Each part as the format writes it, and as the serializer would look for it
            var tree = Tree(signed);
            var envelope = CanonicalJson.SerializeToString(Envelope(tree));
            var signature = CanonicalJson.SerializeToString(Signature(tree));
            var closure = CanonicalJson.SerializeToString(Closure(tree));
            var content = CanonicalJson.SerializeToString(Content(tree));

            Assert.That(() => JsonSerializer.Deserialize<EnvelopeData>(envelope), RefusedAsAPart("EnvelopeData"));
            Assert.That(() => JsonSerializer.Deserialize<SignatureData>(signature), RefusedAsAPart("SignatureData"), "a signature");
            Assert.That(() => JsonSerializer.Deserialize<SignatureData>(closure), RefusedAsAPart("SignatureData"), "a closure");
            Assert.That(() => JsonSerializer.Deserialize<EnvelopeContent>(content), RefusedAsAPart("EnvelopeContent"));

            Assert.That(() => JsonSerializer.Deserialize<EnvelopeData>("{}"), RefusedAsAPart("EnvelopeData"));
            Assert.That(() => JsonSerializer.Deserialize<SignatureData>("{\"TimeStamp\":1798294614000}"), RefusedAsAPart("SignatureData"));
            Assert.That(() => JsonSerializer.Deserialize<EnvelopeContent>("{}"), RefusedAsAPart("EnvelopeContent"));

            // The same as a member of what is read, and in a list
            Assert.That(() => JsonSerializer.Deserialize<Dictionary<string, EnvelopeData>>("{\"envelope\":" + envelope + "}"), RefusedAsAPart("EnvelopeData"));
            Assert.That(() => JsonSerializer.Deserialize<List<SignatureData>>("[" + signature + "]"), RefusedAsAPart("SignatureData"));
            Assert.That(() => JsonSerializer.Deserialize<List<EnvelopeContent>>("[" + content + "]"), RefusedAsAPart("EnvelopeContent"));
        }

        [Test]
        public async Task TheSerializerWritesAndReadsAWholeSignedEnvelope()
        {
            var signed = NewEnvelope(_odin, _thor);
            Sign(signed, _odin, "seller");
            Sign(signed, _thor, "buyer");
            await Close(signed);
            var compact = signed.GetCompactSortedJson();

            var written = JsonSerializer.Serialize(signed);
            Assert.That(written, Is.EqualTo(compact));

            var read = JsonSerializer.Deserialize<SignedEnvelope>(written);
            AssertIntact(read, complete: true);
            Assert.That((await read.CheckKeysConfirmedAsync(AllKeys)).KeysConfirmed, Is.True);
            Assert.That(read.GetCompactSortedJson(), Is.EqualTo(compact));
            Assert.That(JsonSerializer.Serialize(read), Is.EqualTo(compact));

            // The same as a member of what is written and read, as in a request's body
            var body = JsonSerializer.Serialize(new Dictionary<string, SignedEnvelope> { { "signedEnvelope", signed } });
            Assert.That(body, Is.EqualTo("{\"signedEnvelope\":" + compact + "}"));
            var fromABody = JsonSerializer.Deserialize<Dictionary<string, SignedEnvelope>>(body)["signedEnvelope"];
            AssertIntact(fromABody, complete: true);
            Assert.That(fromABody.GetCompactSortedJson(), Is.EqualTo(compact));
        }

        [Test]
        public void AnUnknownVersionOrAlgorithmSetInCodeIsNotIntact()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);

            envelope.Signatures[0].SignatureAlgorithm = "ES512";
            AssertNotIntact(envelope, "the one known is ES384");
            envelope.Signatures[0].SignatureAlgorithm = "ES384";
            AssertIntact(envelope, complete: false);

            envelope.Signatures[0].Version = 3;
            AssertNotIntact(envelope, "version 3");
            envelope.Signatures[0].Version = 1;

            envelope.Envelope.Version = 0;
            AssertNotIntact(envelope, "version 0");
        }

        //
        // The type check of AdditionalInfo runs on reading as it does on creating
        //

        [TestCase("null")]
        [TestCase("1500.5")]
        [TestCase("{\"amount\":1500.5}")]
        [TestCase("[1,2.5]")]
        [TestCase("{\"currency\":null}")]
        [TestCase("9007199254740994")]
        public void TheTypeCheckOfTheFreeFormInfoRunsOnReading(string value)
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            var json = envelope.GetCompactSortedJson();
            Assert.That(json, Does.Contain("\"price\":\"1500.00 EUR\""));
            Assert.That(() => SignedEnvelope.Deserialize(json), Throws.Nothing);

            var changed = json.Replace("\"price\":\"1500.00 EUR\"", "\"price\":" + value);

            Assert.That(() => SignedEnvelope.Deserialize(changed), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(() => JsonSerializer.Deserialize<SignedEnvelope>(changed), RefusedThroughTheSerializer);
        }

        [Test]
        public void TheFreeFormInfoReadFromJsonHoldsTheValuesAsTheyAre()
        {
            var envelope = NewEnvelope();
            var json = envelope.GetCompactSortedJson().Replace("\"price\":\"1500.00 EUR\"",
                "\"price\":\"1500.00 EUR\",\"pages\":12,\"final\":true,\"parties\":[\"odin\",\"thor\"],\"boat\":{\"berths\":4,\"hull\":{\"planks\":\"oak\"}}");

            var info = SignedEnvelope.Deserialize(json).Envelope.AdditionalInfo;

            Assert.That(info["price"], Is.EqualTo("1500.00 EUR"));
            Assert.That(info["pages"], Is.EqualTo(12L));
            Assert.That(info["final"], Is.EqualTo(true));
            Assert.That(info["parties"], Is.EqualTo(new List<object> { "odin", "thor" }));
            var boat = (SortedDictionary<string, object>)info["boat"];
            Assert.That(boat["berths"], Is.EqualTo(4L));
            Assert.That(((SortedDictionary<string, object>)boat["hull"])["planks"], Is.EqualTo("oak"));
        }

        //
        // Rule 6 and the acceptance criterion: an envelope written with one formatting (whitespace, member
        // order, escapes) verifies when read back from another
        //

        [Test]
        public async Task AnEnvelopeWrittenWithAnotherFormattingVerifies()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeContract, "salg");
            envelope.AddContent("kontrakt på båd.pdf", Contract);
            envelope.SetSigners(new[] { _odin.Identity, _thor.Identity });
            envelope.SetAdditionalInfo(new SortedDictionary<string, object>
            {
                { "titel", "Salg af båd: \"Skíðblaðnir\"" },
                { "pris", "1500,00 kr." },
                { "sider", 12 },
                { "note", "line one\nline two\ttabbed \\ slashed / and €" },
                { "parter", new List<object> { "odin.valhalla.com", "thor.valhalla.com" } },
                { "båd", new SortedDictionary<string, object> { { "køjer", 4 }, { "sødygtig", true } } }
            });
            var signed = new SignedEnvelope { Envelope = envelope };
            Sign(signed, _odin, "sælger");
            Sign(signed, _thor, "køber");
            await Close(signed);

            var compact = signed.GetCompactSortedJson();

            // 1. Indented, by .NET's writer, which also escapes everything outside ASCII and the characters " < > & ' +
            var indented = JsonSerializer.Serialize(JsonNode.Parse(compact), new JsonSerializerOptions { WriteIndented = true });
            Assert.That(indented, Does.Contain("\n").And.Contain("\\u00E5").And.Not.Contain("å"));

            // 2. Members in the opposite order at every level, every character of every text as an escape,
            //    and whitespace everywhere it may go, of every kind there is
            var reversed = (" " + WrittenAnotherWay(JsonNode.Parse(compact)) + "\t").Replace("\n", "\r\n");
            Assert.That(reversed, Does.Contain("\r\n").And.Contain(" :\t").And.Contain("\\u00e5").And.Not.Contain("å"));
            Assert.That(reversed.IndexOf(Escaped("Signatures"), StringComparison.Ordinal), Is.GreaterThan(0)
                .And.LessThan(reversed.IndexOf(Escaped("Envelope"), StringComparison.Ordinal)));
            Assert.That(reversed, Does.Not.Contain("salg").And.Not.Contain("Envelope"));

            foreach (var json in new[] { compact, indented, reversed })
            {
                var loaded = SignedEnvelope.Deserialize(json);
                AssertIntact(loaded, complete: true);
                Assert.That((await loaded.CheckKeysConfirmedAsync(AllKeys)).KeysConfirmed, Is.True);
                Assert.That(loaded.Envelope.AdditionalInfo["titel"], Is.EqualTo("Salg af båd: \"Skíðblaðnir\""));
                Assert.That(loaded.Envelope.Contents[0].Matches(Contract), Is.True);

                // Whatever it was read from, it is written the one way
                Assert.That(loaded.GetCompactSortedJson(), Is.EqualTo(compact));

                // The same through the serializer
                AssertIntact(JsonSerializer.Deserialize<SignedEnvelope>(json), complete: true);
            }

            Assert.That(JsonSerializer.Serialize(signed), Is.EqualTo(compact));
        }

        [Test]
        public void ListsWithNothingInThemMayBeLeftOut()
        {
            var envelope = NewEnvelope();
            var tree = Tree(envelope);
            Assert.That(tree["Signatures"], Is.Empty);
            Assert.That(tree["NotariusPublicus"], Is.Empty);

            tree.Remove("Signatures");
            tree.Remove("NotariusPublicus");
            var loaded = FromTree(tree);

            Assert.That(loaded.Signatures, Is.Empty);
            Assert.That(loaded.NotariusPublicus, Is.Empty);
            Sign(loaded, _odin);
            AssertIntact(loaded, complete: false);
        }

        //
        // Two steps to sign: the library hands out the bytes to sign and takes back a signature made elsewhere
        //

        [Test]
        public async Task TheEnvelopeIsSignedAndClosedInTwoStepsWithSignaturesMadeElsewhere()
        {
            // "Elsewhere" holds the private keys and knows nothing of the format
            using var odinsKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            using var notariusKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            static string Jwk(ECDsa key)
            {
                var p = key.ExportParameters(false);
                return Base64UrlEncoder.Encode("{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"" + Base64UrlEncoder.Encode(p.Q.X) + "\",\"y\":\"" + Base64UrlEncoder.Encode(p.Q.Y) + "\"}");
            }

            static byte[] SignElsewhere(ECDsa key, byte[] bytes) =>
                key.SignData(bytes, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

            var envelope = NewEnvelope(_odin);

            var prepared = envelope.PrepareEnvelopeSignature(_odin.Identity, Jwk(odinsKey), "seller");
            Assert.That(envelope.Signatures, Is.Empty, "nothing is added until the signature is back");
            envelope.AddEnvelopeSignature(prepared, SignElsewhere(odinsKey, prepared.GetBytesToSign()));
            AssertIntact(envelope, complete: true);

            SigningKeyCheck keys = (identity, key) => Task.FromResult(Es384.IsSameKey(key, identity == _odin.Identity ? Jwk(odinsKey) : Jwk(notariusKey)));
            var closure = await envelope.PrepareNotariusPublicusAsync(_notarius.Identity, Jwk(notariusKey), keys);
            Assert.That(envelope.NotariusPublicus, Is.Empty);
            envelope.AddNotariusPublicus(closure, SignElsewhere(notariusKey, closure.GetBytesToSign()));

            AssertIntact(envelope, complete: true);
            AssertIntact(RoundTrip(envelope), complete: true);
            Assert.That((await envelope.CheckKeysConfirmedAsync(keys)).KeysConfirmed, Is.True);
        }

        [Test]
        public async Task AStepTwoThatDoesNotFitStepOneIsRefused()
        {
            var envelope = NewEnvelope(_odin, _thor);
            var prepared = envelope.PrepareEnvelopeSignature(_odin.Identity, _odin.Jwk);

            // A signature by another key, or over other bytes
            Assert.That(() => envelope.AddEnvelopeSignature(prepared, Es384.Sign(_thor.Pwd, _thor.Key, prepared.GetBytesToSign())), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(() => envelope.AddEnvelopeSignature(prepared, Es384.Sign(_odin.Pwd, _odin.Key, Contract)), Throws.TypeOf<SignedEnvelopeException>());
            Assert.That(envelope.Signatures, Is.Empty);

            // The envelope changed between the steps
            envelope.Envelope.AdditionalInfo["price"] = "1.00 EUR";
            Assert.That(() => envelope.AddEnvelopeSignature(prepared, Es384.Sign(_odin.Pwd, _odin.Key, prepared.GetBytesToSign())),
                Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("does not cover this envelope"));
            envelope.Envelope.AdditionalInfo["price"] = "1500.00 EUR";

            // The same prepared signature handed in twice
            envelope.AddEnvelopeSignature(prepared, Es384.Sign(_odin.Pwd, _odin.Key, prepared.GetBytesToSign()));
            Assert.That(() => envelope.AddEnvelopeSignature(prepared, Es384.Sign(_odin.Pwd, _odin.Key, prepared.GetBytesToSign())),
                Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("already signed"));

            // A closure prepared before another signature came in
            var closure = await envelope.PrepareNotariusPublicusAsync(_notarius.Identity, _notarius.Jwk, AllKeys);
            Sign(envelope, _thor);
            Assert.That(() => envelope.AddNotariusPublicus(closure, Es384.Sign(_notarius.Pwd, _notarius.Key, closure.GetBytesToSign())),
                Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("does not cover"));
            Assert.That(envelope.NotariusPublicus, Is.Empty);
            AssertIntact(envelope, complete: true);
        }

        //
        // Nesting: objects and lists go 64 levels deep, counted from the signed envelope. The signed envelope
        // is level 1, Envelope level 2 and AdditionalInfo level 3, so 61 more fit inside AdditionalInfo. What
        // SetAdditionalInfo takes can be signed, written, read back and closed.
        //

        private static readonly object[] Innermost = { "x", new SortedDictionary<string, object>(), new List<object>() };

        // AdditionalInfo holding "levels" objects or lists, one inside the other
        private static SortedDictionary<string, object> InfoNested(int levels, bool lists, int innermost)
        {
            var value = Innermost[innermost];
            for (var i = innermost > 0 ? 1 : 0; i < levels; i++)
                value = lists ? new List<object> { value } : new SortedDictionary<string, object> { { "a", value } };
            return new SortedDictionary<string, object> { { "nested", value } };
        }

        private static EnvelopeData EnvelopeWithoutInfo()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeContract, "sale");
            envelope.AddContent("contract.txt", Contract);
            return envelope;
        }

        [Test]
        public async Task TheDeepestAdditionalInfoIsSignedWrittenReadAndClosed([Values] bool lists, [Values(0, 1, 2)] int innermost)
        {
            var envelope = EnvelopeWithoutInfo();
            envelope.SetAdditionalInfo(InfoNested(61, lists, innermost));

            var signed = new SignedEnvelope { Envelope = envelope };
            Sign(signed, _odin);
            AssertIntact(signed, complete: false);

            var read = RoundTrip(signed);
            AssertIntact(read, complete: false);

            await Close(read);
            AssertIntact(read, complete: false);

            var closed = RoundTrip(read);
            AssertIntact(closed, complete: false);
            Assert.That(closed.NotariusPublicus.Count, Is.EqualTo(1));
            Assert.That(closed.GetCompactSortedJson(), Is.EqualTo(read.GetCompactSortedJson()));
            Assert.That(JsonSerializer.Deserialize<SignedEnvelope>(JsonSerializer.Serialize(closed)).GetCompactSortedJson(),
                Is.EqualTo(read.GetCompactSortedJson()));
        }

        [Test]
        public void AnAdditionalInfoOneLevelDeeperIsRefused([Values] bool lists, [Values(0, 1, 2)] int innermost)
        {
            var info = InfoNested(62, lists, innermost);
            var envelope = EnvelopeWithoutInfo();

            Assert.That(() => envelope.SetAdditionalInfo(info), Throws.ArgumentException.With.Message.Contains("64 levels"));
            Assert.That(envelope.AdditionalInfo, Is.Null);

            // Set past that check, it is not signed either: the envelope is not one the format allows
            envelope.AdditionalInfo = info;
            Assert.That(envelope.FindProblem(), Does.Contain("64 levels"));
            var signed = new SignedEnvelope { Envelope = envelope };
            Assert.That(() => Sign(signed, _odin), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("64 levels"));
            Assert.That(signed.Signatures, Is.Empty);
            AssertNotIntact(signed, "64 levels");
        }

        //
        // A signed envelope put together in code that is not one the format allows: every method says what is
        // wrong, with the library's own exception
        //

        // What each public method does with such an envelope. "prepared" and "closure" were made while it was still fine
        private void AssertEveryMethodRefuses(SignedEnvelope envelope, string problem, SignatureData prepared, SignatureData closure)
        {
            AssertNotIntact(envelope, problem);

            // A constraint is made anew for each assertion: one that has been used is not used again
            NUnit.Framework.Constraints.IResolveConstraint Refused() => Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(problem);

            Assert.That(() => envelope.GetCompactSortedJson(), Refused(), "GetCompactSortedJson");
            Assert.That(() => JsonSerializer.Serialize(envelope), Refused(), "the serializer");
            Assert.That(async () => await envelope.CheckKeysConfirmedAsync(AllKeys), Refused(), "CheckKeysConfirmedAsync");
            Assert.That(() => Sign(envelope, _loki), Refused(), "CreateEnvelopeSignature");
            Assert.That(() => envelope.PrepareEnvelopeSignature(_loki.Identity, _loki.Jwk), Refused(), "PrepareEnvelopeSignature");
            Assert.That(() => envelope.AddEnvelopeSignature(prepared, Es384.Sign(_loki.Pwd, _loki.Key, prepared.GetBytesToSign())), Refused(), "AddEnvelopeSignature");
            Assert.That(async () => await Close(envelope), Refused(), "SignNotariusPublicusAsync");
            Assert.That(async () => await envelope.PrepareNotariusPublicusAsync(_notarius.Identity, _notarius.Jwk, AllKeys), Refused(), "PrepareNotariusPublicusAsync");
            Assert.That(() => envelope.AddNotariusPublicus(closure, Es384.Sign(_notarius.Pwd, _notarius.Key, closure.GetBytesToSign())), Refused(), "AddNotariusPublicus");
        }

        [TestCase("Signatures", false, "A signature is missing from its list")]
        [TestCase("Signatures", true, "needs a raw Signature")]
        [TestCase("NotariusPublicus", false, "A signature is missing from its list")]
        [TestCase("NotariusPublicus", true, "needs a raw Signature")]
        public async Task ABadEntryOnAListIsToldByEveryMethod(string listName, bool preparedButUnsigned, string problem)
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            var prepared = envelope.PrepareEnvelopeSignature(_loki.Identity, _loki.Jwk);
            var closure = await envelope.PrepareNotariusPublicusAsync(_notarius.Identity, _notarius.Jwk, AllKeys);

            var list = listName == "Signatures" ? envelope.Signatures : envelope.NotariusPublicus;
            list.Add(preparedButUnsigned ? SignatureData.Prepare(Contract, _thor.Identity, _thor.Jwk) : null);

            AssertEveryMethodRefuses(envelope, problem, prepared, closure);

            // With the entry gone the envelope is as good as it was
            list.RemoveAt(list.Count - 1);
            AssertIntact(RoundTrip(envelope), complete: false);
        }

        [TestCase(true, "There is no envelope")]
        [TestCase(false, "no Contents")]
        public async Task WithoutAnEnvelopeOrItsContentsEveryMethodSaysSo(bool noEnvelope, string problem)
        {
            var good = NewEnvelope();
            Sign(good, _odin);
            var prepared = good.PrepareEnvelopeSignature(_loki.Identity, _loki.Jwk);
            var closure = await good.PrepareNotariusPublicusAsync(_notarius.Identity, _notarius.Jwk, AllKeys);

            var envelope = new SignedEnvelope
            {
                Envelope = noEnvelope ? null : new EnvelopeData(EnvelopeData.EnvelopeTypeContract, "sale") { Contents = null }
            };
            envelope.Signatures.AddRange(good.Signatures);

            AssertEveryMethodRefuses(envelope, problem, prepared, closure);
        }

        [Test]
        public async Task WritingRefusesWhatReadingRefuses()
        {
            var envelope = NewEnvelope();
            Sign(envelope, _odin);
            await Close(envelope);

            // Each sets a version or an algorithm in code to one the format does not know, and puts it back
            var changes = new (string problem, Action change, Action undo)[]
            {
                ("version 3", () => envelope.Signatures[0].Version = 3, () => envelope.Signatures[0].Version = 1),
                ("the SignatureAlgorithm ES512", () => envelope.Signatures[0].SignatureAlgorithm = "ES512", () => envelope.Signatures[0].SignatureAlgorithm = "ES384"),
                ("the DataHashAlgorithm SHA-512", () => envelope.Signatures[0].DataHashAlgorithm = "SHA-512", () => envelope.Signatures[0].DataHashAlgorithm = "SHA-256"),
                ("version 0", () => envelope.NotariusPublicus[0].Version = 0, () => envelope.NotariusPublicus[0].Version = 1),
                ("the SignatureAlgorithm ML-DSA-65", () => envelope.NotariusPublicus[0].SignatureAlgorithm = "ML-DSA-65", () => envelope.NotariusPublicus[0].SignatureAlgorithm = "ES384")
            };

            foreach (var (problem, change, undo) in changes)
            {
                change();
                Assert.That(() => envelope.GetCompactSortedJson(), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(problem), problem);
                Assert.That(() => JsonSerializer.Serialize(envelope), Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(problem), problem);

                undo();
                Assert.That(() => RoundTrip(envelope), Throws.Nothing, problem);
            }

            AssertIntact(RoundTrip(envelope), complete: false);
        }
    }
}
