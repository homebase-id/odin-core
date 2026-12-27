#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Hosting.Controllers.ClientToken.Guest;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.UnifiedV2;
using Odin.Hosting.UnifiedV2.PublicKeys;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.EncryptionKeyService;
using Odin.Services.Fingering;
using Odin.Services.Peer.Keys;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Util;
using Refit;

using static Odin.Hosting.Tests.V2.ZeroKnowledge.ZkSigningSteps;
using static Odin.Hosting.Tests.V2.ZeroKnowledge.ZkTestFiles;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// The identity's signing key (docs/owner-keys.md, "The signing key"): a P-384 pair the owner's browser makes.  The
/// server stores the private half locked and never opens it, publishes the public half, and keeps a copy of the
/// private half, locked with an app's own key, for each app that may sign documents.  <see cref="ZkSigningSteps"/>
/// plays the browser; every call under test is a V2 route.
/// </summary>
[TestFixture]
public class SigningKeyTests : V2Fixture
{
    private const string Password = OwnerLogin.DefaultPassword;
    private const string NewPassword = "672c~!!9402044";
    private const string GuestSigningKeyRoute = GuestApiPathConstantsV1.PublicKeysV1 + "/signing";

    /// <summary>Where an identity from before the browser's key keeps the signing key the server made (<c>PublicPrivateKeyService</c>).</summary>
    private static readonly Odin.Core.Storage.Database.Identity.Wrappers.SingleKeyValueStorage ServerMadeKeys =
        TenantSystemStorage.CreateSingleKeyValueStorage(Guid.Parse(PublicPrivateKeyService.KeyStorageContextKey));

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    //
    // The permission
    //

    [Test]
    public void OnlyAnAppCanHoldThePermission()
    {
        Assert.That(PermissionKeys.SignDocuments, Is.EqualTo(1010));
        Assert.That(PermissionKeyAllowance.IsValidAppPermission(PermissionKeys.SignDocuments), Is.True, "an app may ask for it");
        Assert.That(PermissionKeyAllowance.IsValidCirclePermission(PermissionKeys.SignDocuments), Is.False, "a circle may not grant it");
        Assert.That(PermissionKeys.All, Does.Not.Contain(PermissionKeys.SignDocuments), "the owner console signs nothing");
        // The platform registers its apps at setup, when an identity has no signing key: the permission would be refused
        Assert.That(PlatformApps.All.Where(a => a.Permissions.HasKey(PermissionKeys.SignDocuments)).Select(a => a.Name), Is.Empty,
            "no app the platform registers asks for it");
    }

    [Test]
    public async Task ACircleCannotGrantThePermission()
    {
        var owner = await LoginAsOwner();

        var response = await owner.Admin.TryCreateCircle(Guid.NewGuid(), "signers",
            new PermissionSetGrantRequest { PermissionSet = new PermissionSet(PermissionKeys.SignDocuments) });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), response.Error?.Content);
        Assert.That(response.Error?.Content, Does.Contain("Invalid Permission key"));
    }

    //
    // Storing the key
    //

    [Test]
    public async Task TheBrowserStoresASigningKeyOnAnIdentityThatHasNone()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var before = await GetStatusAsync(owner);
        Assert.That((before.SigningPublicKeyJwk, before.ZkMasterKeyEncryptedSigningPrivateKey), Is.EqualTo(((string?)null, (string?)null)),
            "no signing key until the browser stores one");

        var key = MakeSigningKey(zkMasterKey);
        var response = await Client(owner).SaveSigningKey(key.Request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);

        var status = await GetStatusAsync(owner);
        Assert.That(status.SigningPublicKeyJwk, Is.EqualTo(key.PublicKeyJwk));
        Assert.That(status.ZkMasterKeyEncryptedSigningPrivateKey, Is.EqualTo(key.Request.ZkMasterKeyEncryptedSigningPrivateKey),
            "the locked private half comes back as it was given");
        Assert.That(ZkBrowser.Open(status.ZkMasterKeyEncryptedSigningPrivateKey, zkMasterKey), Is.EqualTo(key.PrivateKeyPkcs8),
            "the browser opens it with the zero-knowledge master key");
    }

    /// <summary>
    /// The server has nothing to open the private half with, and doesn't try: a value of the right shape that no key
    /// opens is stored and given back byte for byte.
    /// </summary>
    [Test]
    public async Task TheServerStoresThePrivateHalfAsGivenAndNeverOpensIt()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var opensWithNothing = ByteArrayUtil.GetRndByteArray(12 + 185 + 16).ToBase64();

        var response = await Client(owner).SaveSigningKey(new ZkSigningKeyRequest
        {
            SigningPublicKeyJwk = MakeSigningKey(zkMasterKey).PublicKeyJwk,
            ZkMasterKeyEncryptedSigningPrivateKey = opensWithNothing
        });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        Assert.That((await GetStatusAsync(owner)).ZkMasterKeyEncryptedSigningPrivateKey, Is.EqualTo(opensWithNothing));
    }

    [Test]
    public async Task StoringNeedsTheBrowsersKeysFirst()
    {
        var owner = await LoginAsOwner();

        var response = await Client(owner).SaveSigningKey(MakeSigningKey(ByteArrayUtil.GetRndByteArray(16)).Request);

        DriveAsserts.AssertRejected(response, OdinClientErrorCode.ZeroKnowledgeKeysNotSet);
    }

    [TestCase("public key missing")]
    [TestCase("public key on another curve")]
    [TestCase("public key not a key")]
    [TestCase("public key not JSON")]
    [TestCase("public key of another key type")]
    [TestCase("public key with a member that is not text")]
    [TestCase("public key with its private part")]
    [TestCase("private half missing")]
    [TestCase("private half too short")]
    [TestCase("private half not base64")]
    [TestCase("private half too long")]
    [TestCase("private half longer than an app's copy may be")]
    [TestCase("public key too long")]
    public async Task AKeyOfTheWrongShapeIsRefused(string what)
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var request = MakeSigningKey(zkMasterKey).Request;
        switch (what)
        {
            case "public key missing": request.SigningPublicKeyJwk = null; break;
            case "public key on another curve": request.SigningPublicKeyJwk = P256PublicKeyJwk(); break;
            case "public key not a key": request.SigningPublicKeyJwk = "{\"kty\":\"EC\",\"crv\":\"P-384\"}"; break;
            case "public key not JSON": request.SigningPublicKeyJwk = "not a JWK"; break;
            case "public key of another key type": request.SigningPublicKeyJwk = WithMember(request.SigningPublicKeyJwk, "kty", "RSA"); break;
            case "public key with a member that is not text": request.SigningPublicKeyJwk = WithMember(request.SigningPublicKeyJwk, "x", 5); break;
            case "public key with its private part": request.SigningPublicKeyJwk = PrivateKeyJwk(); break;
            case "private half missing": request.ZkMasterKeyEncryptedSigningPrivateKey = null; break;
            case "private half too short": request.ZkMasterKeyEncryptedSigningPrivateKey = new byte[28].ToBase64(); break;
            case "private half not base64": request.ZkMasterKeyEncryptedSigningPrivateKey = "not base64 at all!"; break;
            case "private half too long": request.ZkMasterKeyEncryptedSigningPrivateKey = new byte[4096].ToBase64(); break;
            // 1028 characters: over the one limit the stored value and an app's copy share
            case "private half longer than an app's copy may be": request.ZkMasterKeyEncryptedSigningPrivateKey = new byte[771].ToBase64(); break;
            case "public key too long": request.SigningPublicKeyJwk = WithMember(request.SigningPublicKeyJwk, "note", new string('a', 1024)); break;
        }

        var response = await Client(owner).SaveSigningKey(request);

        DriveAsserts.AssertRejected(response, OdinClientErrorCode.ArgumentError);
        Assert.That((await GetStatusAsync(owner)).SigningPublicKeyJwk, Is.Null, "nothing was stored");
    }

    [Test]
    public async Task OnlyTheOwnerConsoleStoresASigningKey()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "a drive", allowAnonymousReads: false);
        var app = await AppSession.SetupAsync(owner, drive, DrivePermission.All, TestAppPermissions.AllButSigning);
        var guest = await GuestSession.SetupAsync(owner, drive, DrivePermission.Read);
        var request = MakeSigningKey(zkMasterKey).Request;

        var asApp = await app.RefitFor<IZkSigningOwnerClient>().SaveSigningKey(request);
        var asGuest = await guest.RefitFor<IZkSigningOwnerClient>().SaveSigningKey(request);
        using var anonymous = Host.CreateAnonymousClient(owner.Identity);
        var asNobody = await anonymous.PostAsync(UnifiedApiRouteConstants.SecurityZk + "/signing-key",
            new StringContent(OdinSystemSerializer.Serialize(request), System.Text.Encoding.UTF8, "application/json"));

        Assert.That(new[] { asApp.StatusCode, asGuest.StatusCode, asNobody.StatusCode },
            Is.All.AnyOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden), "an app, a guest, no one");
        Assert.That((await GetStatusAsync(owner)).SigningPublicKeyJwk, Is.Null, "nothing was stored");
    }

    /// <summary>The server keeps only the public half's four members, whatever else the browser posted with them.</summary>
    [Test]
    public async Task ThePublicKeyIsStoredInItsPlainFourMemberForm()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var key = MakeSigningKey(zkMasterKey);
        var members = JsonSerializer.Deserialize<Dictionary<string, string>>(key.PublicKeyJwk)!;
        key.Request.SigningPublicKeyJwk = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["y"] = members["y"], ["use"] = "sig", ["x"] = members["x"], ["kid"] = "mine", ["crv"] = members["crv"], ["kty"] = members["kty"]
        });

        var response = await Client(owner).SaveSigningKey(key.Request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        Assert.That((await GetStatusAsync(owner)).SigningPublicKeyJwk, Is.EqualTo(key.PublicKeyJwk), "kty, crv, x and y, and nothing else");
    }

    /// <summary>
    /// A browser's <c>exportKey("jwk")</c> of a public key carries <c>ext</c> (a boolean) and <c>key_ops</c> (a list)
    /// beside the four members: they are ignored, whatever their type, and not stored.
    /// </summary>
    [Test]
    public async Task APublicKeyAsABrowserExportsItIsStoredInItsPlainForm()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var key = MakeSigningKey(zkMasterKey);
        var members = JsonSerializer.Deserialize<Dictionary<string, string>>(key.PublicKeyJwk)!;
        key.Request.SigningPublicKeyJwk = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["crv"] = members["crv"], ["ext"] = true, ["key_ops"] = new[] { "verify" }, ["kty"] = members["kty"],
            ["x"] = members["x"], ["y"] = members["y"]
        });

        var response = await Client(owner).SaveSigningKey(key.Request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        Assert.That((await GetStatusAsync(owner)).SigningPublicKeyJwk, Is.EqualTo(key.PublicKeyJwk), "kty, crv, x and y, and nothing else");
        Assert.That((await PublishedAsync(owner.Identity, PublicSigningKeyRoute)).PublicKeyJwk, Is.EqualTo(key.PublicKeyJwk), "and so it is published");
    }

    [Test]
    public async Task ASecondStoreIsRefusedWhileTheIdentityHasAKey()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var first = await StoreSigningKeyAsync(owner, zkMasterKey);
        var (app, appKey) = await NewSigningAppWithCopyAsync(owner, zkMasterKey);

        var second = await Client(owner).SaveSigningKey(MakeSigningKey(zkMasterKey).Request);

        DriveAsserts.AssertRejected(second, OdinClientErrorCode.ZeroKnowledgeKeysAlreadySet);
        var status = await GetStatusAsync(owner);
        Assert.That(status.SigningPublicKeyJwk, Is.EqualTo(first.PublicKeyJwk), "the key it has stays");
        Assert.That(ZkBrowser.Open(status.ZkMasterKeyEncryptedSigningPrivateKey, zkMasterKey), Is.EqualTo(first.PrivateKeyPkcs8));
        Assert.That((await PublishedAsync(owner.Identity, PublicSigningKeyRoute)).PublicKey, Is.EqualTo(DerOf(first.PublicKeyJwk)),
            "and stays the one published");
        Assert.That(ZkBrowser.Open((await ReadCopyAsync(app))!, appKey), Is.EqualTo(first.PrivateKeyPkcs8), "an app keeps its copy of it");
    }

    /// <summary>Two first logins at once, each with a pair of its own: one is stored, whole, and the others are told there is a key.</summary>
    [Test]
    public async Task OfSeveralFirstStoresAtOnceOneWins()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var keys = Enumerable.Range(0, 4).Select(_ => MakeSigningKey(zkMasterKey)).ToList();

        var responses = await Task.WhenAll(keys.Select(key => Client(owner).SaveSigningKey(key.Request)));

        var answers = responses.Select(r => r.IsSuccessStatusCode ? "stored" : $"{(int)r.StatusCode} {r.ErrorCode()}").ToList();
        Assert.That(answers.OrderBy(a => a), Is.EqualTo(
            Enumerable.Repeat($"400 {OdinClientErrorCode.ZeroKnowledgeKeysAlreadySet}", keys.Count - 1).Append("stored")), "one store wins");
        var winner = keys[answers.IndexOf("stored")];
        var status = await GetStatusAsync(owner);
        Assert.That((status.SigningPublicKeyJwk, status.ZkMasterKeyEncryptedSigningPrivateKey),
            Is.EqualTo((winner.PublicKeyJwk, winner.Request.ZkMasterKeyEncryptedSigningPrivateKey)), "both halves are the winner's");
    }

    /// <summary>
    /// The signing key is a record of its own, so the writers of the browser's other keys, which write their whole
    /// record back, can't take it with them: here the phrase's takeover (the write a re-entry of the phrase makes) and
    /// a password login's password copy, one after the other.  It was only ever at risk when such a write crossed the
    /// store of the key, which a test can't arrange: this passes with the key inside that record too.
    /// </summary>
    [Test]
    public async Task TheOtherWritersOfTheBrowsersKeysLeaveTheSigningKeyInPlace()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var key = await StoreSigningKeyAsync(owner, zkMasterKey);

        await ZkOwnerSteps.TakeOverPhraseAsync(owner, Password, zkMasterKey);
        var taken = await GetStatusAsync(owner);
        Assert.That(taken.RecoveryPhrase, Is.EqualTo(RecoveryPhraseState.TakenOver), "precondition: the phrase's copies were written");
        var saved = await ZkOwnerSteps.SavePasswordAsync(owner, Password, ZkBrowser.SealPassword(Password, taken.PhrasePublicKeyJwk));
        Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK), saved.Error?.Content);

        var status = await GetStatusAsync(owner);
        Assert.That((status.SigningPublicKeyJwk, status.ZkMasterKeyEncryptedSigningPrivateKey),
            Is.EqualTo((key.PublicKeyJwk, key.Request.ZkMasterKeyEncryptedSigningPrivateKey)), "both halves, as stored");
        Assert.That((await PublishedAsync(owner.Identity, PublicSigningKeyRoute)).PublicKeyJwk, Is.EqualTo(key.PublicKeyJwk), "and still published");
    }

    [Test]
    public async Task APasswordChangeKeepsTheSigningKey()
    {
        var owner = await LoginAsOwner();
        var keys = ZkBrowser.MakeKeys(Password);
        Assert.That((await Client(owner).CreateKeys(keys.Request)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var key = await StoreSigningKeyAsync(owner, keys.MasterKey);

        var request = await OwnerPasswordFlow.BuildResetPasswordRequestAsync(Host, PrimaryIdentity, Password, NewPassword);
        request.ZkKeys = ZkBrowser.MakeKeys(NewPassword, keys.MasterKey).Request;
        var change = await owner.RefitFor<Odin.Hosting.Tests.OwnerApi.ApiClient.Security.ITestSecurityContextOwnerClient>().ResetPassword(request);
        Assert.That(change.StatusCode, Is.EqualTo(HttpStatusCode.OK), change.Error?.Content);

        var status = await GetStatusAsync(await OwnerSession.LoginAsync(Host, PrimaryIdentity, NewPassword));
        Assert.That(status.SigningPublicKeyJwk, Is.EqualTo(key.PublicKeyJwk));
        Assert.That(ZkBrowser.Open(status.ZkMasterKeyEncryptedSigningPrivateKey, ZkBrowser.OpenMasterKey(NewPassword, status)),
            Is.EqualTo(key.PrivateKeyPkcs8), "the same private half, opened with the master key the new password opens");
    }

    /// <summary>
    /// A reset with the master key forgets the browser's keys, as before the signing key.  What it should do with the
    /// signing key and the apps' copies is not decided; here only: it goes through, and nothing that reads them fails.
    /// </summary>
    [Test]
    public async Task AResetWithTheMasterKeyGoesThroughWithASigningKeyStored()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        await StoreSigningKeyAsync(owner, zkMasterKey);
        var (app, _) = await NewSigningAppWithCopyAsync(owner, zkMasterKey);

        var phrase = (await ZkOwnerSteps.HandOverPhraseAsync(owner, Password)).Content!.Phrase;
        var reset = await OwnerPasswordFlow.ResetPasswordUsingRecoveryKeyAsync(Host, owner.Identity.DomainName, phrase, NewPassword);
        Assert.That(reset.StatusCode, Is.EqualTo(HttpStatusCode.OK), reset.Error?.Content);

        var again = await OwnerSession.LoginAsync(Host, owner.Identity.DomainName, NewPassword);
        Assert.That((await Client(again).GetStatus()).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await Client(again).GetAppKeys()).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await app.Auth.GetSecurityContext()).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var anonymous = Host.CreateAnonymousClient(owner.Identity);
        foreach (var route in new[] { PublicSigningKeyRoute, GuestSigningKeyRoute, "/.well-known/did.json" })
        {
            Assert.That((await anonymous.GetAsync(route)).StatusCode, Is.AnyOf(HttpStatusCode.OK, HttpStatusCode.NotFound), route);
        }
    }

    //
    // The published key
    //

    [Test]
    public async Task ANewIdentityHasNoServerMadeSigningKey()
    {
        var owner = await LoginAsOwner();
        using var anonymous = Host.CreateAnonymousClient(owner.Identity);

        Assert.That(await ServerMadeSigningKeyAsync(owner.Identity), Is.Null, "setup made no signing key");
        Assert.That((await anonymous.GetAsync(PublicSigningKeyRoute)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await anonymous.GetAsync(GuestSigningKeyRoute)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await anonymous.GetAsync(GuestApiPathConstantsV1.PublicKeysV1 + "/online_ecc")).StatusCode, Is.EqualTo(HttpStatusCode.OK),
            "setup still made the identity's other keys");
    }

    [Test]
    public async Task TheSameKeyIsServedOnV2TheGuestRouteTheDidDocumentAndToContacts()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var zkMasterKey = await CreateKeysAsync(frodo, Password);

        var key = await StoreSigningKeyAsync(frodo, zkMasterKey);

        var v2 = await PublishedAsync(frodo.Identity, PublicSigningKeyRoute);
        var guest = await PublishedAsync(frodo.Identity, GuestSigningKeyRoute);
        Assert.That(v2.PublicKey, Is.EqualTo(DerOf(key.PublicKeyJwk)), "V2");
        Assert.That((guest.PublicKey, guest.Crc32), Is.EqualTo((v2.PublicKey, v2.Crc32)), "the guest route answers as V2 does");
        Assert.That(v2.Crc32, Is.EqualTo(EccPublicKeyData.KeyCRC(v2.PublicKey)), "V2's crc is the crc of the key it answers");
        Assert.That(guest.Crc32, Is.EqualTo(EccPublicKeyData.KeyCRC(guest.PublicKey)), "and so is the guest route's");

        Assert.That(v2.PublicKeyJwk, Is.EqualTo(key.PublicKeyJwk), "V2 also answers the key as the JWK the browser stored");
        AssertIsTheKeyOf(v2.PublicKeyJwk, v2.PublicKey);
        Assert.That(guest.PublicKeyJwk, Is.Null, "the V1 answer is as it was: no JWK");

        Assert.That(await DidKeyAsync(frodo.Identity), Is.EqualTo(ZkSeal.RawPublicKey(key.PublicKeyJwk).ToBase64()), "the DID document");

        await SyncContactAsync(sam, frodo.Identity);
        var contacts = (await KeysFileAsync(sam, frodo.Identity)).Keys.Where(k => k.Kind == PeerKeyKinds.IdentitySigning).ToList();
        Assert.That(contacts.Select(k => (k.Key, k.Retired)), Is.EqualTo(new[] { (ZkSeal.RawPublicKey(key.PublicKeyJwk).ToBase64(), (Odin.Core.Time.UnixTimeUtc?)null) }),
            "the key Sam's server keeps of Frodo");
    }

    /// <summary>
    /// A contact learns of a new signing key as of any other changed key: at its next refresh, the old one kept retired.
    /// A new key is only stored once the identity has none, here after a reset with the master key.
    /// </summary>
    [Test]
    public async Task AContactLearnsOfANewSigningKeyAtItsNextRefresh()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var zkMasterKey = await CreateKeysAsync(frodo, Password);
        var first = await StoreSigningKeyAsync(frodo, zkMasterKey);
        await SyncContactAsync(sam, frodo.Identity);

        (frodo, zkMasterKey) = await ResetWithTheMasterKeyAsync(frodo);
        var second = await StoreSigningKeyAsync(frodo, zkMasterKey);
        await SyncContactAsync(sam, frodo.Identity);

        var keys = (await KeysFileAsync(sam, frodo.Identity)).Keys.Where(k => k.Kind == PeerKeyKinds.IdentitySigning)
            .ToDictionary(k => k.Key, k => k.Retired != null);
        Assert.That(keys, Is.EquivalentTo(new Dictionary<string, bool>
        {
            [ZkSeal.RawPublicKey(second.PublicKeyJwk).ToBase64()] = false,
            [ZkSeal.RawPublicKey(first.PublicKeyJwk).ToBase64()] = true
        }), "the new key current, the one it replaced retired");
    }

    /// <summary>An identity from before the browser's key: the key its server made stays published until the browser stores one, then is deleted.</summary>
    [Test]
    public async Task TheServerMadeKeyIsPublishedUntilTheBrowserStoresOneAndIsThenDeleted()
    {
        var owner = await LoginAsOwner();
        var serverMade = await PlantServerMadeSigningKeyAsync(owner.Identity);
        var zkMasterKey = await CreateKeysAsync(owner, Password);

        var published = await PublishedAsync(owner.Identity, PublicSigningKeyRoute);
        Assert.That(published.PublicKey, Is.EqualTo(serverMade.publicKey), "the server-made key, until the browser stores one");
        Assert.That(published.Crc32, Is.EqualTo(EccPublicKeyData.KeyCRC(published.PublicKey)));
        Assert.That(published.PublicKeyJwk, Is.EqualTo(serverMade.PublicKeyJwk()), "and that key as a JWK");
        AssertIsTheKeyOf(published.PublicKeyJwk, published.PublicKey);
        Assert.That(await DidKeyAsync(owner.Identity), Is.EqualTo(ZkSeal.RawPublicKey(serverMade.PublicKeyJwk()).ToBase64()));

        var key = await StoreSigningKeyAsync(owner, zkMasterKey);

        Assert.That((await PublishedAsync(owner.Identity, PublicSigningKeyRoute)).PublicKey, Is.EqualTo(DerOf(key.PublicKeyJwk)), "the browser's key");
        Assert.That(await DidKeyAsync(owner.Identity), Is.EqualTo(ZkSeal.RawPublicKey(key.PublicKeyJwk).ToBase64()));
        Assert.That(await ServerMadeSigningKeyAsync(owner.Identity), Is.Null, "the server-made key, both halves, is deleted");
    }

    //
    // An app's copy
    //

    [Test]
    public async Task AnAppThatMaySignIsGivenItsCopyAndReadsIt()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var key = await StoreSigningKeyAsync(owner, zkMasterKey);
        var app = await NewSigningAppAsync(owner);
        var appKey = await GiveAppItsKeyAsync(owner, app.AppId, zkMasterKey);
        var before = await GetAppKeysAsync(owner, app.AppId);
        Assert.That((before.MaySignDocuments, before.HasSigningKeyCopy), Is.EqualTo((true, false)), "it may sign and has no copy yet");
        Assert.That(await ReadCopyAsync(app), Is.Null, "nothing to read before the browser stores its copy");

        await GiveCopyAsync(owner, app.AppId, appKey, zkMasterKey);

        var after = await GetAppKeysAsync(owner, app.AppId);
        Assert.That((after.MaySignDocuments, after.HasSigningKeyCopy), Is.EqualTo((true, true)));
        var copy = await ReadCopyAsync(app);
        Assert.That(copy, Is.Not.Null, "the app reads its copy with its permissions");
        var opened = ZkBrowser.Open(copy!, appKey);
        Assert.That(opened, Is.EqualTo(key.PrivateKeyPkcs8), "the app's key opens it");

        // What it is for: the app signs on its device, and anyone checks the signature with the published key
        var document = "a document".ToUtf8ByteArray();
        using var signer = ECDsa.Create();
        signer.ImportPkcs8PrivateKey(opened, out _);
        var signature = signer.SignData(document, HashAlgorithmName.SHA384);
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo((await PublishedAsync(owner.Identity, PublicSigningKeyRoute)).PublicKey, out _);
        Assert.That(verifier.VerifyData(document, signature, HashAlgorithmName.SHA384), Is.True);
    }

    /// <summary>An app with no key of its own yet gets it and its copy in one request, as the consent page sends them.</summary>
    [Test]
    public async Task TheAppsOwnKeyAndItsCopyMayComeInOneRequest()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var key = await StoreSigningKeyAsync(owner, zkMasterKey);
        var app = await NewSigningAppAsync(owner);
        var appKey = ByteArrayUtil.GetRndByteArray(16);

        var response = await Client(owner).SaveAppKeys(new ZkAppKeysRequest
        {
            AppId = app.AppId,
            ZkMasterKeyEncryptedAppKey = ZkBrowser.Lock(appKey, zkMasterKey),
            ZkAppKeyEncryptedSigningPrivateKey = ZkBrowser.Lock(key.PrivateKeyPkcs8, appKey)
        });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        Assert.That(ZkBrowser.Open((await ReadCopyAsync(app))!, appKey), Is.EqualTo(key.PrivateKeyPkcs8));
    }

    /// <summary>As the private half itself: the server has no key to the app's copy, and stores what it is given.</summary>
    [Test]
    public async Task TheServerStoresAnAppsCopyAsGiven()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        await StoreSigningKeyAsync(owner, zkMasterKey);
        var app = await NewSigningAppAsync(owner);
        await GiveAppItsKeyAsync(owner, app.AppId, zkMasterKey);
        var opensWithNothing = ByteArrayUtil.GetRndByteArray(12 + 185 + 16).ToBase64();

        var response = await Client(owner).SaveAppKeys(new ZkAppKeysRequest { AppId = app.AppId, ZkAppKeyEncryptedSigningPrivateKey = opensWithNothing });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        Assert.That(await ReadCopyAsync(app), Is.EqualTo(opensWithNothing));
    }

    [Test]
    public async Task AnAppWithoutThePermissionGetsNoCopy()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        await StoreSigningKeyAsync(owner, zkMasterKey);
        var app = await NewAppAsync(owner, PermissionKeys.ReadConnections);
        var appKey = await GiveAppItsKeyAsync(owner, app.AppId, zkMasterKey);

        var response = await TryGiveCopyAsync(owner, app.AppId, appKey, zkMasterKey);

        DriveAsserts.AssertRejected(response, OdinClientErrorCode.ArgumentError);
        var keys = await GetAppKeysAsync(owner, app.AppId);
        Assert.That((keys.MaySignDocuments, keys.HasSigningKeyCopy), Is.EqualTo((false, false)));
        Assert.That(await ReadCopyAsync(app), Is.Null);
    }

    [Test]
    public async Task ACopyNeedsTheAppsOwnKey()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        await StoreSigningKeyAsync(owner, zkMasterKey);
        var app = await NewSigningAppAsync(owner);

        var response = await TryGiveCopyAsync(owner, app.AppId, ByteArrayUtil.GetRndByteArray(16), zkMasterKey);

        DriveAsserts.AssertRejected(response, OdinClientErrorCode.ZkAppKeyMissing);
        Assert.That((await GetAppKeysAsync(owner, app.AppId)).HasSigningKeyCopy, Is.False);
    }

    [Test]
    public async Task ThePermissionIsGivenOnlyOnAnIdentityWithASigningKey()
    {
        var owner = await LoginAsOwner();
        // A server-made key is not one: the server could sign with it
        await PlantServerMadeSigningKeyAsync(owner.Identity);
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var signing = new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet(PermissionKeys.SignDocuments) };
        var reader = await NewAppAsync(owner, PermissionKeys.ReadConnections);
        var newAppId = Guid.NewGuid();
        var registered = await owner.Admin.TryRegisterApp(newAppId, signing);
        DriveAsserts.AssertRejected(registered, OdinClientErrorCode.ArgumentError);
        Assert.That(registered.Error?.Content, Does.Contain("no signing key"), "it says what is missing");
        Assert.That(await owner.Admin.IsAppRegistered(newAppId), Is.False, "the refused registration left no app");

        var updated = await Client(owner).UpdateAppPermissions(new UpdateAppPermissionsRequest
        {
            AppId = reader.AppId,
            PermissionSet = new PermissionSet(PermissionKeys.ReadConnections, PermissionKeys.SignDocuments),
            Drives = new List<DriveGrantRequest>()
        });
        DriveAsserts.AssertRejected(updated, OdinClientErrorCode.ArgumentError);
        Assert.That(updated.Error?.Content, Does.Contain("no signing key"), "it says what is missing");
        Assert.That((await GetAppKeysAsync(owner, reader.AppId)).MaySignDocuments, Is.False, "the refused update changed nothing");

        // With a signing key both go through, the refused registration tried again too
        await StoreSigningKeyAsync(owner, zkMasterKey);
        registered = await owner.Admin.TryRegisterApp(newAppId, signing);
        Assert.That(registered.StatusCode, Is.EqualTo(HttpStatusCode.OK), registered.Error?.Content);
        await SetPermissionsAsync(owner, reader.AppId, PermissionKeys.ReadConnections, PermissionKeys.SignDocuments);
        Assert.That((await GetAppKeysAsync(owner, reader.AppId)).MaySignDocuments, Is.True);
    }

    /// <summary>
    /// Only a reset with the master key leaves an app the permission on an identity with no signing key: it forgets the
    /// key and keeps the apps' permissions.  Such an app keeps its permission through other changes, and gets no copy.
    /// </summary>
    [Test]
    public async Task ACopyNeedsASigningKeyToCopy()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        await StoreSigningKeyAsync(owner, zkMasterKey);
        var app = await NewSigningAppAsync(owner);
        var appKey = await GiveAppItsKeyAsync(owner, app.AppId, zkMasterKey);
        (owner, zkMasterKey) = await ResetWithTheMasterKeyAsync(owner);
        await SetPermissionsAsync(owner, app.AppId, PermissionKeys.SignDocuments, PermissionKeys.ReadConnections);

        var response = await Client(owner).SaveAppKeys(new ZkAppKeysRequest
        {
            AppId = app.AppId,
            ZkAppKeyEncryptedSigningPrivateKey = ZkBrowser.Lock(MakeSigningKey(zkMasterKey).PrivateKeyPkcs8, appKey)
        });

        DriveAsserts.AssertRejected(response, OdinClientErrorCode.ArgumentError);
        Assert.That(response.Error?.Content, Does.Contain("no signing key"), "it says what is missing");
        Assert.That((await GetAppKeysAsync(owner, app.AppId)).HasSigningKeyCopy, Is.False);

        // Once it has given the permission up, asking for it again is refused like any app's
        await SetPermissionsAsync(owner, app.AppId, PermissionKeys.ReadConnections);
        var again = await Client(owner).UpdateAppPermissions(new UpdateAppPermissionsRequest
        {
            AppId = app.AppId,
            PermissionSet = new PermissionSet(PermissionKeys.ReadConnections, PermissionKeys.SignDocuments),
            Drives = new List<DriveGrantRequest>()
        });
        DriveAsserts.AssertRejected(again, OdinClientErrorCode.ArgumentError);
    }

    [TestCase("too short")]
    [TestCase("too long")]
    public async Task ACopyOfTheWrongShapeIsRefused(string what)
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        await StoreSigningKeyAsync(owner, zkMasterKey);
        var app = await NewSigningAppAsync(owner);
        await GiveAppItsKeyAsync(owner, app.AppId, zkMasterKey);

        var response = await Client(owner).SaveAppKeys(new ZkAppKeysRequest
        {
            AppId = app.AppId,
            ZkAppKeyEncryptedSigningPrivateKey = new byte[what == "too short" ? 28 : 1024].ToBase64()
        });

        DriveAsserts.AssertRejected(response, OdinClientErrorCode.ArgumentError);
        Assert.That((await GetAppKeysAsync(owner, app.AppId)).HasSigningKeyCopy, Is.False);
    }

    /// <summary>A copy is written by the one call that checks the app may sign, not slipped in with a drive's conversion.</summary>
    [Test]
    public async Task ADrivesConversionCarriesNoCopyOfTheSigningKey()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        var key = await StoreSigningKeyAsync(owner, zkMasterKey);
        await GiveTheDrivesAnOlderIdentityHasAsync(owner);
        var (request, converted) = await ZkAppSteps.MakeConversionAsync(owner, zkMasterKey);
        Assert.That(request.Apps, Is.Not.Empty, "precondition: an app reads Vault, so the conversion carries its copy of the drive's key");
        var app = request.Apps[0];
        app.ZkAppKeyEncryptedSigningPrivateKey = ZkBrowser.Lock(key.PrivateKeyPkcs8, converted.AppKeys[app.AppId]);

        var response = await Client(owner).ConvertDrive(request);

        DriveAsserts.AssertRejected(response, OdinClientErrorCode.ArgumentError);
        Assert.That((await GetAppKeysAsync(owner, app.AppId)).HasSigningKeyCopy, Is.False);
        Assert.That((await owner.Admin.GetDrive(ZkAppSteps.Vault)).SharingModel, Is.EqualTo(DriveSharingModel.Collaborative), "nothing was converted");
    }

    [Test]
    public async Task TakingThePermissionAwayRemovesTheCopyInTheSameStep()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        await StoreSigningKeyAsync(owner, zkMasterKey);
        var (app, _) = await NewSigningAppWithCopyAsync(owner, zkMasterKey);
        Assert.That(await ReadCopyAsync(app), Is.Not.Null, "precondition");

        await SetPermissionsAsync(owner, app.AppId, PermissionKeys.ReadConnections);

        var keys = await GetAppKeysAsync(owner, app.AppId);
        Assert.That((keys.MaySignDocuments, keys.HasSigningKeyCopy), Is.EqualTo((false, false)), "the permission and the copy went together");
        Assert.That(await ReadCopyAsync(app), Is.Null, "the app no longer reads it");

        // Given again, the permission brings no copy back by itself: the browser makes a fresh one
        await SetPermissionsAsync(owner, app.AppId, PermissionKeys.SignDocuments);
        keys = await GetAppKeysAsync(owner, app.AppId);
        Assert.That((keys.MaySignDocuments, keys.HasSigningKeyCopy), Is.EqualTo((true, false)));
        Assert.That(await ReadCopyAsync(app), Is.Null);
    }

    [Test]
    public async Task OtherChangesToTheAppKeepItsCopy()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        await StoreSigningKeyAsync(owner, zkMasterKey);
        var (app, _) = await NewSigningAppWithCopyAsync(owner, zkMasterKey);
        var copy = await ReadCopyAsync(app);

        await SetPermissionsAsync(owner, app.AppId, PermissionKeys.SignDocuments, PermissionKeys.ReadConnections);
        var circles = await Client(owner).UpdateAuthorizedCircles(new UpdateAuthorizedCirclesRequest
        {
            AppId = app.AppId,
            AuthorizedCircles = [],
            CircleMemberPermissionGrant = new PermissionSetGrantRequest()
        });
        Assert.That(circles.StatusCode, Is.EqualTo(HttpStatusCode.OK), circles.Error?.Content);

        Assert.That(await ReadCopyAsync(app), Is.EqualTo(copy), "a permission update that keeps the permission, and a circle update, keep the copy");
    }

    /// <summary>
    /// A key is only stored on an identity that has none, so an app's copy can only be left from an earlier key after
    /// a reset with the master key, which forgets the signing key and keeps the apps' copies of it.  Storing the new
    /// key removes them, and gives the apps nothing in their place: after a reset the browser can't open an app's
    /// zero-knowledge key, which the forgotten zero-knowledge master key locks, so it has nothing to lock a new copy with.
    /// </summary>
    [Test]
    public async Task StoringASigningKeyRemovesEveryAppsCopyLeftFromAnEarlierKey()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await CreateKeysAsync(owner, Password);
        await StoreSigningKeyAsync(owner, zkMasterKey);
        var (first, _) = await NewSigningAppWithCopyAsync(owner, zkMasterKey);
        var (second, _) = await NewSigningAppWithCopyAsync(owner, zkMasterKey);
        (owner, zkMasterKey) = await ResetWithTheMasterKeyAsync(owner);
        Assert.That((await GetStatusAsync(owner)).SigningPublicKeyJwk, Is.Null, "precondition: the reset forgot the signing key");
        Assert.That(new[] { await ReadCopyAsync(first), await ReadCopyAsync(second) }, Has.None.Null, "precondition: and left the apps' copies of it");

        await StoreSigningKeyAsync(owner, zkMasterKey);

        foreach (var app in new[] { first, second })
        {
            var keys = await GetAppKeysAsync(owner, app.AppId);
            Assert.That((keys.MaySignDocuments, keys.HasSigningKeyCopy), Is.EqualTo((true, false)), "it may still sign, with no copy of the old key");
            Assert.That(await ReadCopyAsync(app), Is.Null);
        }
    }

    [Test]
    public async Task AGuestAndAPeerGetNothing()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var zkMasterKey = await CreateKeysAsync(frodo, Password);
        await StoreSigningKeyAsync(frodo, zkMasterKey);
        var (app, _) = await NewSigningAppWithCopyAsync(frodo, zkMasterKey);
        Assert.That(await ReadCopyAsync(app), Is.Not.Null, "precondition: there is a copy to get");
        var drive = TargetDrive.NewTargetDrive();
        await frodo.Admin.CreateDrive(drive, "a drive", allowAnonymousReads: false);
        var guest = await GuestSession.SetupAsync(frodo, drive, DrivePermission.Read);

        var asGuest = await guest.Auth.GetSecurityContext();
        var asPeer = await sam.RefitFor<IContexts>().GetPeerSecurityContext(frodo.Identity);
        var asOwner = await frodo.Auth.GetSecurityContext();
        using var anonymous = Host.CreateAnonymousClient(frodo.Identity);
        var asNobody = await anonymous.GetAsync(UnifiedApiRouteConstants.Auth + "/context");

        foreach (var (who, context) in new[] { ("a guest", asGuest), ("a peer", asPeer), ("the owner console", asOwner) })
        {
            Assert.That(context.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{who}: {context.Error?.Content}");
            Assert.That(context.Content!.PermissionContext.ZkAppKeyEncryptedSigningPrivateKey, Is.Null, who);
        }

        Assert.That(asNobody.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await asNobody.Content.ReadAsStringAsync(), Does.Not.Contain("SigningPrivateKey").IgnoreCase, "no one");
        Assert.That((await guest.RefitFor<IZkSigningOwnerClient>().GetStatus()).StatusCode,
            Is.AnyOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden), "nor the locked private half the owner console reads");
        Assert.That((await app.RefitFor<IZkSigningOwnerClient>().SaveSigningKey(MakeSigningKey(zkMasterKey).Request)).StatusCode,
            Is.AnyOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden), "and an app that may sign stores no signing key");
        Assert.That((await app.RefitFor<IZkSigningOwnerClient>().GetStatus()).StatusCode,
            Is.AnyOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden), "which an app doesn't read either");
    }

    // ---------------------------------------------------------------------------------------------

    public interface IContexts
    {
        [Get(UnifiedApiRouteConstants.PeerAuth + "/context")]
        Task<ApiResponse<RedactedOdinContext>> GetPeerSecurityContext(string odinId);
    }

    /// <summary>The public key's DER (SubjectPublicKeyInfo), as the signing key routes give it.</summary>
    private static byte[] DerOf(string publicKeyJwk) => EccPublicKeyData.FromJwkPublicKey(publicKeyJwk).publicKey;

    private static string P256PublicKeyJwk()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = ecdsa.ExportParameters(false).Q;
        return JsonSerializer.Serialize(new { kty = "EC", crv = "P-256", x = Base64UrlEncoder.Encode(q.X!), y = Base64UrlEncoder.Encode(q.Y!) });
    }

    /// <summary><paramref name="jwk"/> with its member <paramref name="name"/> set to <paramref name="value"/>.</summary>
    private static string WithMember(string jwk, string name, object value)
    {
        var members = JsonSerializer.Deserialize<Dictionary<string, object>>(jwk)!;
        members[name] = value;
        return JsonSerializer.Serialize(members);
    }

    /// <summary>A P-384 key pair as a JWK with its private part, <c>d</c>: what the browser must never post.</summary>
    private static string PrivateKeyJwk()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var key = ecdsa.ExportParameters(true);
        return JsonSerializer.Serialize(new
        {
            kty = "EC", crv = "P-384", x = Base64UrlEncoder.Encode(key.Q.X!), y = Base64UrlEncoder.Encode(key.Q.Y!), d = Base64UrlEncoder.Encode(key.D!)
        });
    }

    /// <summary>
    /// What a signing key route answers, asked by no one in particular.  Read as V2 answers; the V1 guest route's
    /// answer has no JWK.
    /// </summary>
    private async Task<V2SigningPublicKeyResponse> PublishedAsync(string identity, string route)
    {
        using var anonymous = Host.CreateAnonymousClient(identity);
        var response = await anonymous.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{route}: {body}");
        return OdinSystemSerializer.Deserialize<V2SigningPublicKeyResponse>(body)!;
    }

    /// <summary>
    /// <paramref name="jwk"/> has the four members of a public JWK and no other, and its point is the one .NET reads
    /// from <paramref name="der"/>: the two are the same key.
    /// </summary>
    private static void AssertIsTheKeyOf(string jwk, byte[] der)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(der, out _);
        var q = ecdsa.ExportParameters(false).Q;
        using var parsed = JsonDocument.Parse(jwk);
        var members = parsed.RootElement.EnumerateObject().ToDictionary(m => m.Name, m => m.Value.GetString());
        Assert.That(members, Is.EquivalentTo(new Dictionary<string, string?>
        {
            ["kty"] = "EC", ["crv"] = "P-384", ["x"] = Base64UrlEncoder.Encode(q.X!), ["y"] = Base64UrlEncoder.Encode(q.Y!)
        }), "the JWK and the DER are one key");
    }

    /// <summary>
    /// A reset with the master key, which forgets the browser's keys and the signing key with them, and the login after
    /// it, whose browser makes its keys anew.  Returns that session and its zero-knowledge master key.
    /// </summary>
    private async Task<(OwnerSession Owner, byte[] ZkMasterKey)> ResetWithTheMasterKeyAsync(OwnerSession owner)
    {
        var phrase = (await ZkOwnerSteps.HandOverPhraseAsync(owner, Password)).Content!.Phrase;
        var reset = await OwnerPasswordFlow.ResetPasswordUsingRecoveryKeyAsync(Host, owner.Identity.DomainName, phrase, NewPassword);
        Assert.That(reset.StatusCode, Is.EqualTo(HttpStatusCode.OK), reset.Error?.Content);
        var again = await OwnerSession.LoginAsync(Host, owner.Identity.DomainName, NewPassword);
        return (again, await CreateKeysAsync(again, NewPassword));
    }

    /// <summary>The DID document's <c>#key-authentication</c> key as base64 of its raw point; null when it lists none.</summary>
    private async Task<string?> DidKeyAsync(string identity)
    {
        using var anonymous = Host.CreateAnonymousClient(identity);
        var response = await anonymous.GetAsync("/.well-known/did.json");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var did = OdinSystemSerializer.Deserialize<DidWebResponse>(await response.Content.ReadAsStringAsync())!;
        var jwk = did.VerificationMethod!.Single(m => m.Id == $"did:web:{identity}#key-authentication").PublicKeyJwk;
        return jwk == null
            ? null
            : ZkSeal.RawPublicKey(JsonSerializer.Serialize(new { kty = jwk.Kty, crv = jwk.Crv, x = jwk.X, y = jwk.Y })).ToBase64();
    }

    /// <summary>The signing key the server made for an identity from before the browser's, as it is stored; null for none.</summary>
    private async Task<EccFullKeyListData?> ServerMadeSigningKeyAsync(string identity)
    {
        await using var scope = Host.GetTenantScope(identity).BeginLifetimeScope();
        return await ServerMadeKeys.GetAsync<EccFullKeyListData>(scope.Resolve<TableKeyValueCached>(), PublicPrivateKeyService.SigningKeyStorageId);
    }

    /// <summary>
    /// Stores a signing key as the server made one at an identity's setup until the browser made it, so the identity
    /// is one from before; returns its public half.
    /// </summary>
    private async Task<EccPublicKeyData> PlantServerMadeSigningKeyAsync(string identity)
    {
        var keys = EccKeyListManagement.CreateEccKeyList(ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray(),
            EccKeyListManagement.DefaultMaxOnlineKeys, EccKeyListManagement.DefaultHoursOnlineKey);
        await using var scope = Host.GetTenantScope(identity).BeginLifetimeScope();
        await ServerMadeKeys.UpsertAsync(scope.Resolve<TableKeyValueCached>(), PublicPrivateKeyService.SigningKeyStorageId, keys);
        return EccKeyListManagement.GetCurrentKey(keys);
    }
}
