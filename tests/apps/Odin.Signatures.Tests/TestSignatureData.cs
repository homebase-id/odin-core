using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Signatures;
using Odin.Core.Identity;
using Odin.Core.Time;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NUnit.Framework.Legacy;
using static Odin.Signatures.Tests.TestHelpers;

[TestFixture]
public class SignatureDataTest
{
    /// <summary>
    /// Here's an example Todd of how to sign a request. In the example the string testData is a JSON string
    /// (probably incorrectly formatted) that contains the two parties to be introduced. Frodo is the signatory.
    /// You end up with a singature data-structure that contains who signed it, what their public key was
    /// (you should still validate it), when it was signed.
    /// Then it calls "verify" with the exact same JSON string, and if it is the same string, the it passes.
    ///
    /// You would of course need to use Frodo's ECC-384 signature key (the one that requires he is online is the safest)
    /// rather than the key I generated below.
    ///
    /// What you should be careful of, is making sure that you don't leave room in your code for someone
    /// signing anything other than an introduction. That's why I made the helper function below. It ensures
    /// that you can't end up signing a random document.
    ///
    /// As part of transmitting the introduction request you would need to send the exact JSON string as well
    /// as the signature to both parties.
    /// </summary>
    ///
    private byte[] ToddsHelper(string partyA, string partyB)
    {
        return System.Text.Encoding.UTF8.GetBytes($"introducing: {{ partyA : {partyA}, partyB: {partyB}}}");
    }

    private static readonly OdinId Odin = new OdinId("odin.valhalla.com");
    private static readonly byte[] TestData = Encoding.UTF8.GetBytes("Test data");


    [Test]
    public void Example_Introduction_Signature()
    {
        // Arrange
        byte[] testData = ToddsHelper("sam.gamgee.me", "merry.something.me");
        OdinId testIdentity = new OdinId("frodo.baggins.me");
        SensitiveByteArray testKeyPwd = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
        EccFullKeyData testEccKey = new EccFullKeyData(testKeyPwd, EccKeySize.P384, 1);

        // Act
        SignatureData signature = SignatureData.NewSignature(testData, testIdentity, testKeyPwd, testEccKey);
        ClassicAssert.GreaterOrEqual(signature.Signature.Length, 16);
        bool isValid = SignatureData.Verify(signature, testData);

        // Assert
        ClassicAssert.IsTrue(isValid);
    }


    [Test]
    public void Sign_And_Verify_Valid_Data_Should_Return_True()
    {
        // Arrange
        byte[] testData = System.Text.Encoding.UTF8.GetBytes("Test data");
        OdinId testIdentity = new OdinId("odin.valhalla.com");
        SensitiveByteArray testKeyPwd = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
        EccFullKeyData testEccKey = new EccFullKeyData(testKeyPwd, EccKeySize.P384, 1);

        // Act
        SignatureData signature = SignatureData.NewSignature(testData, testIdentity, testKeyPwd, testEccKey);
        ClassicAssert.GreaterOrEqual(signature.Signature.Length, 16);
        bool isValid = SignatureData.Verify(signature, testData);

        // Assert
        ClassicAssert.IsTrue(isValid);
    }

    [Test]
    public void Sign_And_Verify_Invalid_Data_Should_Return_False()
    {
        // Arrange
        byte[] testData = System.Text.Encoding.UTF8.GetBytes("Test data");
        OdinId testIdentity = new OdinId("odin.valhalla.com");
        SensitiveByteArray testKeyPwd = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
        EccFullKeyData testEccKey = new EccFullKeyData(testKeyPwd, EccKeySize.P384, 1);

        // Sign data
        SignatureData signature = SignatureData.NewSignature(testData, testIdentity, testKeyPwd, testEccKey);

        // Modify signed data
        byte[] modifiedData = System.Text.Encoding.UTF8.GetBytes("Modified data");
        signature.DataHash = ByteArrayUtil.CalculateSHA256Hash(modifiedData);

        // Act
        bool isValid = SignatureData.Verify(signature, testData);

        // Assert
        ClassicAssert.IsFalse(isValid);
    }

    //
    // Rule 3: a signature covers what it signs and its own fields: identity, public key, time, algorithm
    // and an optional role
    //

    [Test]
    public void TheSignatureCarriesTheVersionTheStandardNamesAndARawSignature()
    {
        var (pwd, key) = NewKey();
        var signature = SignatureData.NewSignature(TestData, Odin, pwd, key, "seller");

        Assert.That(signature.Version, Is.EqualTo(2));
        Assert.That(signature.DataHash, Is.EqualTo(SHA256.HashData(TestData)));
        Assert.That(signature.DataHashAlgorithm, Is.EqualTo("SHA-256"));
        Assert.That(signature.SignatureAlgorithm, Is.EqualTo("ES384"));
        Assert.That(signature.Identity.DomainName, Is.EqualTo("odin.valhalla.com"));
        Assert.That(signature.PublicKeyJwkBase64Url, Is.EqualTo(key.PublicKeyJwkBase64Url()));
        Assert.That(signature.Role, Is.EqualTo("seller"));
        Assert.That(signature.Signature.Length, Is.EqualTo(96), "the two numbers one after the other, not DER");
    }

    [Test]
    public void TheSignedBytesAreTheCanonicalJsonOfTheSignatureWithoutItsSignature()
    {
        var (pwd, key) = NewKey();
        var signature = SignatureData.NewSignature(TestData, Odin, pwd, key, "seller");

        var expected =
            "{\"DataHash\":\"" + Convert.ToBase64String(SHA256.HashData(TestData)) + "\"," +
            "\"DataHashAlgorithm\":\"SHA-256\"," +
            "\"Identity\":\"odin.valhalla.com\"," +
            "\"PublicKeyJwkBase64Url\":\"" + key.PublicKeyJwkBase64Url() + "\"," +
            "\"Role\":\"seller\"," +
            "\"SignatureAlgorithm\":\"ES384\"," +
            "\"TimeStamp\":" + signature.TimeStamp.milliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," +
            "\"Version\":2}";
        Assert.That(Encoding.UTF8.GetString(signature.GetBytesToSign()), Is.EqualTo(expected));

        // And the signature is plain ES384 over those bytes: another implementation (here .NET's own, where
        // the library signs with BouncyCastle) verifies it from the JWK alone
        using var jwk = JsonDocument.Parse(Base64UrlEncoder.DecodeString(signature.PublicKeyJwkBase64Url));
        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP384,
            Q = new ECPoint
            {
                X = Base64UrlEncoder.Decode(jwk.RootElement.GetProperty("x").GetString()),
                Y = Base64UrlEncoder.Decode(jwk.RootElement.GetProperty("y").GetString())
            }
        });
        Assert.That(ecdsa.VerifyData(Encoding.UTF8.GetBytes(expected), signature.Signature, HashAlgorithmName.SHA384,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.True);
    }

    [Test]
    public void ASignatureWithoutARoleLeavesTheMemberOut()
    {
        var (pwd, key) = NewKey();
        var signature = SignatureData.NewSignature(TestData, Odin, pwd, key);

        Assert.That(signature.Role, Is.Null);
        Assert.That(Encoding.UTF8.GetString(signature.GetBytesToSign()), Does.Not.Contain("Role").And.Not.Contain("null"));
        Assert.That(SignatureData.Verify(signature, TestData), Is.True);
    }

    private static readonly Dictionary<string, Action<SignatureData>> Changes = new()
    {
        { "identity", s => s.Identity = new OdinId("loki.valhalla.com") },
        { "public key", s => s.PublicKeyJwkBase64Url = NewKey().key.PublicKeyJwkBase64Url() },
        { "time", s => s.TimeStamp = s.TimeStamp.AddSeconds(1) },
        { "role", s => s.Role = "buyer" },
        { "role removed", s => s.Role = null },
        { "data hash", s => s.DataHash[0] ^= 1 },
        { "signature", s => s.Signature[10] ^= 1 },
        { "signature algorithm", s => s.SignatureAlgorithm = "ES256" },
        { "hash algorithm", s => s.DataHashAlgorithm = "SHA-512" },
        { "version", s => s.Version = 3 }
    };

    [TestCaseSource(nameof(ChangeNames))]
    public void AChangeToAnyFieldOfTheSignatureBreaksIt(string what)
    {
        var (pwd, key) = NewKey();
        var signature = SignatureData.NewSignature(TestData, Odin, pwd, key, "seller");
        Assert.That(SignatureData.Verify(signature, TestData), Is.True);

        Changes[what](signature);

        Assert.That(SignatureData.Verify(signature, TestData), Is.False, $"verified after a change to the {what}");
    }

    public static IEnumerable<string> ChangeNames() => Changes.Keys;

    //
    // Rule 8: a reader refuses a version or an algorithm it doesn't know.
    // Defect: the algorithm names in a signature are not checked.
    //

    [TestCase("SHA-256", "SHA-384withECDSA")] // the prototype's name
    [TestCase("SHA-256", "ES256")]
    [TestCase("SHA-256", "nonsense")]
    [TestCase("SHA-512", "ES384")]
    [TestCase("nonsense", "ES384")]
    public void ASignatureThatNamesAnUnknownAlgorithmDoesNotVerify(string hashAlgorithm, string signatureAlgorithm)
    {
        // Properly signed with the names in place, so the names are all that is wrong with it
        var (pwd, key) = NewKey();
        var signature = SignatureData.Prepare(TestData, Odin, key.PublicKeyJwkBase64Url());
        signature.DataHashAlgorithm = hashAlgorithm;
        signature.SignatureAlgorithm = signatureAlgorithm;
        signature.Signature = Es384.Sign(pwd, key, CanonicalBytesWithoutSignature(signature));

        Assert.That(SignatureData.Verify(signature, TestData), Is.False);
        Assert.That(signature.FindProblem(), Does.Contain("the one known is"));
    }

    [Test]
    public void ASignatureOfAnUnknownVersionDoesNotVerify()
    {
        var (pwd, key) = NewKey();
        var signature = SignatureData.Prepare(TestData, Odin, key.PublicKeyJwkBase64Url());
        signature.Version = 3;
        signature.Signature = Es384.Sign(pwd, key, CanonicalBytesWithoutSignature(signature));

        Assert.That(SignatureData.Verify(signature, TestData), Is.False);
        Assert.That(signature.FindProblem(), Does.Contain("version 3"));
    }

    // What another implementation would sign: the members written out by hand
    private static byte[] CanonicalBytesWithoutSignature(SignatureData s)
    {
        return CanonicalJson.Serialize(new SortedDictionary<string, object>
        {
            { "Version", s.Version },
            { "DataHash", Convert.ToBase64String(s.DataHash) },
            { "DataHashAlgorithm", s.DataHashAlgorithm },
            { "Identity", s.Identity.DomainName },
            { "PublicKeyJwkBase64Url", s.PublicKeyJwkBase64Url },
            { "TimeStamp", s.TimeStamp.milliseconds },
            { "SignatureAlgorithm", s.SignatureAlgorithm }
        });
    }

    //
    // Rule 10: encodings follow the browser: raw signatures, standard algorithm names, keys as JWK.
    // Defect: a P-256 key is labelled P-384.
    //

    [Test]
    public void AP256KeyDoesNotSignAsEs384()
    {
        var (pwd, key) = NewKey(EccKeySize.P256);

        Assert.That(() => SignatureData.NewSignature(TestData, Odin, pwd, key),
            Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("P-384"));
        Assert.That(() => SignatureData.Prepare(TestData, Odin, key.PublicKeyJwkBase64Url()),
            Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("P-384"));
        Assert.That(() => Es384.Sign(pwd, key, TestData), Throws.TypeOf<SignedEnvelopeException>());
    }

    [Test]
    public void ASignatureWhoseKeyIsNotOnTheCurveOfItsAlgorithmDoesNotVerify()
    {
        // A P-256 key signs (SHA-256 with ECDSA, in DER) and labels the signature ES384, as the prototype did
        var (pwd256, key256) = NewKey(EccKeySize.P256);
        var (_, key384) = NewKey();
        var signature = SignatureData.Prepare(TestData, Odin, key384.PublicKeyJwkBase64Url());
        signature.PublicKeyJwkBase64Url = key256.PublicKeyJwkBase64Url();
        signature.Signature = key256.Sign(pwd256, CanonicalBytesWithoutSignature(signature));

        Assert.That(SignatureData.Verify(signature, TestData), Is.False);
        Assert.That(signature.FindProblem(), Does.Contain("P-384"));
    }

    [Test]
    public void ADerSignatureIsNotASignatureButConvertsToOne()
    {
        var (pwd, key) = NewKey();
        var signature = SignatureData.Prepare(TestData, Odin, key.PublicKeyJwkBase64Url());
        var der = key.Sign(pwd, signature.GetBytesToSign()); // what the identity server's key class makes today

        Assert.That(der[0], Is.EqualTo(0x30), "DER: a sequence");
        Assert.That(() => signature.SetSignature(der), Throws.TypeOf<SignedEnvelopeException>());

        signature.SetSignature(Es384.DerToRaw(der));
        Assert.That(signature.Signature.Length, Is.EqualTo(96));
        Assert.That(SignatureData.Verify(signature, TestData), Is.True);
    }

    [Test]
    public void DerToRawPadsShortNumbersAndDropsTheSignByte()
    {
        // r = 1 (one byte), s = 2^383 (48 bytes with the top bit set, so DER puts a zero byte in front)
        var s = new byte[49];
        s[1] = 0x80;
        var der = new List<byte> { 0x30, 3 + 2 + 49, 0x02, 0x01, 0x01, 0x02, 49 };
        der.AddRange(s);

        var raw = Es384.DerToRaw(der.ToArray());

        Assert.That(raw.Length, Is.EqualTo(96));
        Assert.That(raw[47], Is.EqualTo(1));
        Assert.That(raw[48], Is.EqualTo(0x80));
        Assert.That(raw.AsSpan(0, 47).ToArray(), Is.All.EqualTo(0));
        Assert.That(raw.AsSpan(49).ToArray(), Is.All.EqualTo(0));

        Assert.That(() => Es384.DerToRaw(new byte[] { 1, 2, 3 }), Throws.TypeOf<SignedEnvelopeException>());
        Assert.That(() => Es384.DerToRaw(new byte[96]), Throws.TypeOf<SignedEnvelopeException>());
    }

    [Test]
    public void DerToRawGivesASignatureThatVerifiesManyTimesOver()
    {
        // About one signature in 128 has a number shorter than 48 bytes, and half have the sign byte
        var (pwd, key) = NewKey();
        for (var i = 0; i < 300; i++)
        {
            var data = Encoding.UTF8.GetBytes($"data {i}");
            Assert.That(Es384.Verify(key.PublicKeyJwkBase64Url(), data, Es384.Sign(pwd, key, data)), Is.True, $"signature {i}");
        }
    }

    [Test]
    public void TheKeyIsAJwkAsABrowserExportsIt()
    {
        var (pwd, key) = NewKey();
        var signature = SignatureData.NewSignature(TestData, Odin, pwd, key);

        // A browser's exportKey("jwk") adds members and orders them its own way; it is the same key
        using var jwk = JsonDocument.Parse(Base64UrlEncoder.DecodeString(key.PublicKeyJwkBase64Url()));
        var x = jwk.RootElement.GetProperty("x").GetString();
        var y = jwk.RootElement.GetProperty("y").GetString();
        var browserJwk = Base64UrlEncoder.Encode("{\"crv\":\"P-384\",\"ext\":true,\"key_ops\":[\"verify\"],\"kty\":\"EC\",\"x\":\"" + x + "\", \"y\":\"" + y + "\"}");

        Assert.That(Es384.IsPublicKey(browserJwk), Is.True);
        Assert.That(Es384.IsSameKey(browserJwk, key.PublicKeyJwkBase64Url()), Is.True);
        Assert.That(Es384.Verify(browserJwk, signature.GetBytesToSign(), signature.Signature), Is.True);

        // And a signature that carries the key written that way verifies
        var withBrowserKey = SignatureData.Prepare(TestData, Odin, browserJwk);
        withBrowserKey.SetSignature(Es384.Sign(pwd, key, withBrowserKey.GetBytesToSign()));
        Assert.That(SignatureData.Verify(withBrowserKey, TestData), Is.True);

        Assert.That(Es384.IsSameKey(browserJwk, NewKey().key.PublicKeyJwkBase64Url()), Is.False);
    }

    [Test]
    public void AKeyIsHandedOutWithItsFourMembersOnly()
    {
        var (_, key) = NewKey();
        var plain = key.PublicKeyJwkBase64Url();

        using var jwk = JsonDocument.Parse(Base64UrlEncoder.DecodeString(plain));
        var x = jwk.RootElement.GetProperty("x").GetString();
        var y = jwk.RootElement.GetProperty("y").GetString();
        var browserJwk = Base64UrlEncoder.Encode("{\"crv\":\"P-384\",\"ext\":true,\"key_ops\":[\"verify\"],\"kty\":\"EC\",\"x\":\"" + x + "\", \"y\":\"" + y + "\"}");

        // Exactly what the identity server's key type writes, so that type and what it has stored read it back
        Assert.That(Es384.PlainPublicKeyJwkBase64Url(browserJwk), Is.EqualTo(plain));
        Assert.That(Es384.PlainPublicKeyJwkBase64Url(plain), Is.EqualTo(plain));
        Assert.That(Base64UrlEncoder.DecodeString(plain), Is.EqualTo("{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"" + x + "\",\"y\":\"" + y + "\"}"));
        Assert.That(EccPublicKeyData.FromJwkBase64UrlPublicKey(Es384.PlainPublicKeyJwkBase64Url(browserJwk)).PublicKeyJwkBase64Url(), Is.EqualTo(plain));

        // That type does not read the key as the browser wrote it, which is why the plain form is handed out
        Assert.That(() => EccPublicKeyData.FromJwkBase64UrlPublicKey(browserJwk), Throws.Exception);

        Assert.That(() => Es384.PlainPublicKeyJwkBase64Url(NewKey(EccKeySize.P256).key.PublicKeyJwkBase64Url()), Throws.TypeOf<SignedEnvelopeException>());
        Assert.That(() => Es384.PlainPublicKeyJwkBase64Url("not a key"), Throws.TypeOf<SignedEnvelopeException>());
        Assert.That(() => Es384.PlainPublicKeyJwkBase64Url(null), Throws.TypeOf<SignedEnvelopeException>());
    }

    [TestCase("")]
    [TestCase("not base64url!")]
    [TestCase("bm90IGpzb24")] // "not json"
    [TestCase("eyJrdHkiOiJFQyJ9")] // {"kty":"EC"}
    public void WhatIsNotAP384JwkIsNotAKey(string publicKeyJwkBase64Url)
    {
        Assert.That(Es384.IsPublicKey(publicKeyJwkBase64Url), Is.False);
        Assert.That(Es384.Verify(publicKeyJwkBase64Url, TestData, new byte[96]), Is.False);
        Assert.That(Es384.IsSameKey(publicKeyJwkBase64Url, publicKeyJwkBase64Url), Is.False);
        Assert.That(() => SignatureData.Prepare(TestData, Odin, publicKeyJwkBase64Url), Throws.TypeOf<SignedEnvelopeException>());
    }

    [Test]
    public void APointThatIsNotOnTheCurveIsNotAKey()
    {
        var (_, key) = NewKey();
        using var jwk = JsonDocument.Parse(Base64UrlEncoder.DecodeString(key.PublicKeyJwkBase64Url()));
        var x = Base64UrlEncoder.Decode(jwk.RootElement.GetProperty("x").GetString());
        x[47] ^= 1;
        var offCurve = Base64UrlEncoder.Encode("{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"" + Base64UrlEncoder.Encode(x) + "\",\"y\":\"" +
                                               jwk.RootElement.GetProperty("y").GetString() + "\"}");

        Assert.That(Es384.IsPublicKey(offCurve), Is.False);
        Assert.That(Es384.Verify(offCurve, TestData, new byte[96]), Is.False);
    }

    //
    // Two steps to sign: the library hands out the bytes to sign and takes back a signature made elsewhere
    //

    [Test]
    public void ASignatureMadeElsewhereIsTakenBack()
    {
        // "Elsewhere" has the private key and knows nothing of this format: here it is .NET's ECDSA
        using var elsewhere = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var p = elsewhere.ExportParameters(false);
        var jwk = Base64UrlEncoder.Encode("{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"" + Base64UrlEncoder.Encode(p.Q.X) + "\",\"y\":\"" + Base64UrlEncoder.Encode(p.Q.Y) + "\"}");

        var signature = SignatureData.Prepare(TestData, Odin, jwk, "witness");
        Assert.That(signature.Signature, Is.Null);

        var bytesToSign = signature.GetBytesToSign();
        var raw = elsewhere.SignData(bytesToSign, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        signature.SetSignature(raw);

        Assert.That(SignatureData.Verify(signature, TestData), Is.True);
    }

    [Test]
    public void ASignatureMadeElsewhereOverOtherBytesIsRefused()
    {
        var (pwd, key) = NewKey();
        var (otherPwd, otherKey) = NewKey();
        var signature = SignatureData.Prepare(TestData, Odin, key.PublicKeyJwkBase64Url());

        Assert.That(() => signature.SetSignature(Es384.Sign(pwd, key, Encoding.UTF8.GetBytes("other bytes"))), Throws.TypeOf<SignedEnvelopeException>());
        Assert.That(() => signature.SetSignature(Es384.Sign(otherPwd, otherKey, signature.GetBytesToSign())), Throws.TypeOf<SignedEnvelopeException>());
        Assert.That(() => signature.SetSignature(new byte[96]), Throws.TypeOf<SignedEnvelopeException>());
        Assert.That(signature.Signature, Is.Null);
    }
}
