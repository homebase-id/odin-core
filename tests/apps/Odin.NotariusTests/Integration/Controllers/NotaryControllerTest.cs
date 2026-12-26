using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Signatures;
using Odin.Notarius;
using Odin.Notarius.Database;
using Odin.Notarius.Database.Table;
using static Odin.Notarius.Controllers.NotarizeController;

namespace Odin.NotariusTests.Integration.Controllers;

public class NotaryControllerTest
{
    private NotaryWebApplicationFactory _factory = null!;
    private HttpClient _client = null!;
    private static SemaphoreSlim _uglyKludge = new SemaphoreSlim(1, 1);

    [SetUp]
    public void Setup()
    {
        if (_uglyKludge.Wait(TimeSpan.FromSeconds(100)) == false)
            throw new Exception("kaboom");
        _factory = new NotaryWebApplicationFactory();
        _client = _factory.CreateClient();
    }

    [TearDown]
    public void TearDown()
    {
        _factory.Dispose(); // we need this to correctly dispose of the key chain database
        _uglyKludge.Release();
        _client.Dispose();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _uglyKludge.Dispose();
    }

    [Test]
    // Test that we can successfully begin a key registration
    // And added an extra little test that we cannot send the same registration twice.
    public async Task VerifyNonExistingTest()
    {
        var hobbit = HobbitSimulator.GetSimulatedHobbit("frodobaggins.me");
        var signedDocument = SimulatedHobbit.DocumentSignedEnvelope(new List<SimulatedHobbit> { hobbit });

        // Convert the object to a StringContent with the appropriate content type
        var base64Content = new StringContent(signedDocument.Signatures[0].Signature.ToBase64(), Encoding.UTF8, "application/json");
        var response = await _client.PostAsync("/Notarize/VerifyNotarizedDocument", base64Content);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }


    [Test]
    // Test that we can successfully begin a key registration
    // And added an extra little test that we cannot send the same registration twice.
    public async Task BeginNotarizeOnlyTest()
    {
        var hobbit = HobbitSimulator.GetSimulatedHobbit("frodobaggins.me");
        var (signedDocument, hashToSignBase64) = await BeginNotarizeHelper(hobbit);
        Assert.That(signedDocument.CheckIntact().Problem, Is.Null);
    }

    [Test]
    // Test that we can successfully begin a key registration
    // And added an extra little test that we cannot send the same registration twice.
    public async Task FullNotarizeTest()
    {
        var hobbit = HobbitSimulator.GetSimulatedHobbit("frodobaggins.me");
        var (signedDocument, hashToSignBase64) = await BeginNotarizeHelper(hobbit);
        
        // We have a normally signed document and no notary public signature
        Assert.That(signedDocument.NotariusPublicus.Count, Is.EqualTo(0));

        var notarySignedDocument = await CompleteNotarizeHelper(hobbit, signedDocument, hashToSignBase64);
    }

    [Test]
    // Test that we can successfully begin a key registration
    // And added an extra little test that we cannot send the same registration twice.
    public async Task CannotDoubleNotarizeTest()
    {
        var hobbit = HobbitSimulator.GetSimulatedHobbit("frodobaggins.me");
        var (signedDocument, hashToSignBase64) = await BeginNotarizeHelper(hobbit, HttpStatusCode.OK);

        // We have a normally signed document and no notary public signature
        Assert.That(signedDocument.NotariusPublicus.Count, Is.EqualTo(0));

        var notarySignedDocument = await CompleteNotarizeHelper(hobbit, signedDocument, hashToSignBase64);

        // Now try again and fail
        var (notarizedDocument, hash2ToSignBase64) = await BeginNotarizeHelper(hobbit, notarySignedDocument, HttpStatusCode.BadRequest);
    }



    [Test]
    // The notary asks each signatory for its current public signing key before it closes. Pippin signed
    // with a key that is no longer his: the key is not confirmed and the notary refuses to close.
    public async Task RefusesToNotarizeWhenAKeyIsNotConfirmedTest()
    {
        var frodo = HobbitSimulator.GetSimulatedHobbit("frodobaggins.me");
        var pippin = HobbitSimulator.GetSimulatedHobbit("pippintook.me"); // no other test uses pippin
        var signedDocument = SimulatedHobbit.DocumentSignedEnvelope(new List<SimulatedHobbit> { frodo, pippin });
        Assert.That(signedDocument.CheckIntact().Problem, Is.Null);

        // Pippin replaces his signing key
        var newPwd = ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray();
        pippin.OverwriteKey(newPwd, new EccFullKeyData(newPwd, EccKeySize.P384, 1));

        var postBody = new NotarizeBeginModel()
        {
            RequestorIdentity = frodo.DomainName,
            SignedEnvelopeJson = signedDocument.GetCompactSortedJson()
        };
        var postContent = new StringContent(JsonSerializer.Serialize(postBody), Encoding.UTF8, "application/json");
        var response = await _client.PostAsync("/Notarize/NotaryRegistrationBegin", postContent);
        var answer = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), answer);
        Assert.That(answer, Does.Contain("the key is not confirmed for pippintook.me"));

        // Nothing was notarized: there is nothing to complete
        var completeBody = new NotarizeCompleteModel()
        {
            EnvelopeIdBase64 = signedDocument.Envelope.GetEnvelopeId().ToBase64(),
            SignedPreviousHashBase64 = Convert.ToBase64String(new byte[32])
        };
        postContent = new StringContent(JsonSerializer.Serialize(completeBody), Encoding.UTF8, "application/json");
        response = await _client.PostAsync("/Notarize/NotaryRegistrationComplete", postContent);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    // Only a document or a contract is notarized, and the answer names those two
    public async Task RefusesToNotarizeAnotherTypeAndNamesTheTypesItTakesTest()
    {
        var frodo = HobbitSimulator.GetSimulatedHobbit("frodobaggins.me");
        var signedDocument = SimulatedHobbit.DocumentSignedEnvelope(new List<SimulatedHobbit> { frodo });
        signedDocument.Envelope.EnvelopeType = EnvelopeData.EnvelopeTypeInstruction;

        var postBody = new NotarizeBeginModel()
        {
            RequestorIdentity = frodo.DomainName,
            SignedEnvelopeJson = signedDocument.GetCompactSortedJson()
        };
        var postContent = new StringContent(JsonSerializer.Serialize(postBody), Encoding.UTF8, "application/json");
        var response = await _client.PostAsync("/Notarize/NotaryRegistrationBegin", postContent);
        var answer = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), answer);
        Assert.That(answer, Is.EqualTo("Envelope type must be document or contract"));
    }

    [Test]
    // An envelope whose signature does not verify is not notarized
    public async Task RefusesToNotarizeWhenNotIntactTest()
    {
        var frodo = HobbitSimulator.GetSimulatedHobbit("frodobaggins.me");
        var signedDocument = SimulatedHobbit.DocumentSignedEnvelope(new List<SimulatedHobbit> { frodo });
        signedDocument.Envelope.Contents[0].ContentHash[0] ^= 1; // the document was changed after it was signed

        var postBody = new NotarizeBeginModel()
        {
            RequestorIdentity = frodo.DomainName,
            SignedEnvelopeJson = signedDocument.GetCompactSortedJson()
        };
        var postContent = new StringContent(JsonSerializer.Serialize(postBody), Encoding.UTF8, "application/json");
        var response = await _client.PostAsync("/Notarize/NotaryRegistrationBegin", postContent);
        var answer = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), answer);
        Assert.That(answer, Does.Contain("does not cover this envelope"));
    }


    // Test that we can successfully begin a key registration
    // And added an extra little test that we cannot send the same registration twice.
    private async Task<(SignedEnvelope, string)> BeginNotarizeHelper(SimulatedHobbit hobbit, SignedEnvelope signedDocument, HttpStatusCode expectedResponse = HttpStatusCode.OK)
    {
        // Wrap the string inside a JSON object
        var postBody = new NotarizeBeginModel()
        {
            RequestorIdentity = hobbit.DomainName,
            SignedEnvelopeJson = signedDocument.GetCompactSortedJson()
        };

        // Convert the object to a StringContent with the appropriate content type
        var postContent = new StringContent(JsonSerializer.Serialize(postBody), Encoding.UTF8, "application/json");
        var response = await _client.PostAsync("/Notarize/NotaryRegistrationBegin", postContent);
        Assert.That(response.StatusCode, Is.EqualTo(expectedResponse));

        string hashToSignBase64 = "";

        if (response.StatusCode == HttpStatusCode.OK)
        {
            hashToSignBase64 = await response.Content.ReadAsStringAsync();
            ClassicAssert.IsTrue(hashToSignBase64.Length > 1);

            byte[] previousHashToSign = Convert.FromBase64String(hashToSignBase64);

            // Assert
            ClassicAssert.IsTrue(previousHashToSign.Length >= 16);
            ClassicAssert.IsTrue(previousHashToSign.Length <= 32);
        }
        return (signedDocument, hashToSignBase64);
    }


    // Test that we can successfully begin a key registration
    // And added an extra little test that we cannot send the same registration twice.
    private async Task<(SignedEnvelope, string)> BeginNotarizeHelper(SimulatedHobbit hobbit, HttpStatusCode expectedResponse = HttpStatusCode.OK)
    {
        var signedDocument = SimulatedHobbit.DocumentSignedEnvelope(new List<SimulatedHobbit> { hobbit });
        return await BeginNotarizeHelper(hobbit, signedDocument, expectedResponse);
    }


    // Test that we can successfully begin a key registration
    // And added an extra little test that we cannot send the same registration twice.
    private async Task<SignedEnvelope> CompleteNotarizeHelper(SimulatedHobbit hobbit, SignedEnvelope signedDocument, string hashToSignbase64)
    {
        //  Now let's sign the envelope.
        var signatureBase64 = hobbit.SignPreviousHashForPublicKeyChainBase64(hashToSignbase64);

        // Wrap the string inside a JSON object
        var postBody = new NotarizeCompleteModel()
        {
            EnvelopeIdBase64 = signedDocument.Envelope.GetEnvelopeId().ToBase64(),
            SignedPreviousHashBase64 = signatureBase64
        };

        // Convert the object to a StringContent with the appropriate content type
        var postContent = new StringContent(JsonSerializer.Serialize(postBody), Encoding.UTF8, "application/json");
        var response = await _client.PostAsync("/Notarize/NotaryRegistrationComplete", postContent);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var resultString = await response.Content.ReadAsStringAsync();
        var notarizedDocument = SignedEnvelope.Deserialize(resultString);

        // One closure, by the notary, and the envelope with it is intact: the closure verifies over the
        // envelope and its signatures
        Assert.That(notarizedDocument.NotariusPublicus.Select(c => c.Identity.DomainName), Is.EqualTo(new[] { "notarius.odin.earth" }));
        Assert.That(notarizedDocument.CheckIntact().Problem, Is.Null);
        Assert.That(notarizedDocument.NotariusPublicus[0].Signature.Length, Is.EqualTo(Es384.SignatureLength));

        // And every key in it is the signing key of the identity it names
        var keys = await notarizedDocument.CheckKeysConfirmedAsync((identity, publicKeyJwkBase64Url) =>
            Task.FromResult(identity.DomainName == "notarius.odin.earth" ||
                            Es384.IsSameKey(HobbitSimulator.GetSimulatedHobbit(identity.DomainName).GetPublicKey(), publicKeyJwkBase64Url)));
        Assert.That(keys.NotConfirmed.Select(i => i.DomainName), Is.Empty);

        return notarizedDocument;
    }



    private void SeedDatabase(string identity)
    {
        var db = _factory.Services.GetRequiredService<NotaryDatabase>();

        var pwd = ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray();
        var ecc = new EccFullKeyData(pwd, EccKeySize.P384, 1);

        var hash = ByteArrayUtil.CalculateSHA256Hash("odin".ToUtf8ByteArray());
        var key = ByteArrayUtil.CalculateSHA256Hash("someRsaPublicKeyDEREncoded".ToUtf8ByteArray());
        var r = new NotaryChainRecord()
        {
            previousHash = hash,
            identity = identity,
            signedPreviousHash = key,
            algorithm = "ublah",
            publicKeyJwkBase64Url = ecc.PublicKeyJwkBase64Url(),
            recordHash = hash
        };

        db.NotaryChain.InsertAsync(r).Wait();
    }
}

