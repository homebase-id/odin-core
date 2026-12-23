#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Time;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Contacts;
using Odin.Services.Drives;
using Odin.Services.Peer.Keys;
using Odin.Services.Security.ZeroKnowledge;

using static Odin.Hosting.Tests.V2.ZeroKnowledge.ZkTestFiles;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// A connected identity's public keys, kept in a keys file beside its contact (docs/contact-keys.md): written when a
/// connection completes, on a contact sync and after a deposit sealed to a key the drive doesn't hold is refused.  The
/// drive keys are those of Sam's Shard Recovery drive, which his connections may write to.
/// </summary>
[TestFixture]
public class ContactKeysTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    private static readonly Guid ContactDriveId = ContactsApp.ContactDrive.Alias;

    [Test]
    public async Task AConnectionLeavesEachSideAKeysFileOfTheOther()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);

        // Frodo's when the connection completed, Sam's when he accepted it
        StoredKeys? frodosFile = null;
        foreach (var (owner, other) in new[] { (frodo, sam), (sam, frodo) })
        {
            var (header, keys) = await KeysFileAsync(owner, other);
            frodosFile ??= keys;
            Assert.That(header, Is.Not.Null, $"{owner.Identity} has no keys file of {other.Identity}");
            Assert.That(header!.FileMetadata.IsEncrypted, Is.False);
            Assert.That(header.FileMetadata.AppData.FileType, Is.EqualTo(ContactKeysService.KeysFileType));
            Assert.That(header.FileMetadata.AppData.GroupId, Is.EqualTo(ContactService.ToContactUniqueId(other.Identity)));
            Assert.That(OdinSystemSerializer.Deserialize<KeysFileContent>(header.FileMetadata.AppData.Content)!.OdinId,
                Is.EqualTo(other.Identity.DomainName));

            Assert.That(keys!.Format, Is.EqualTo(1));
            Assert.That(keys.Keys.Select(k => k.Kind), Is.SupersetOf(new[] { PeerKeyKinds.IdentityOnline, PeerKeyKinds.IdentityOffline }),
                $"{owner.Identity}'s file of {other.Identity}: {Kinds(keys)}");
            foreach (var key in keys.Keys)
            {
                Assert.That((key.Alg, Convert.FromBase64String(key.Key).Length), Is.EqualTo((PeerPublicKey.P384, ZkSeal.PublicKeyLength)), key.KeyId);
                Assert.That(key.Retired, Is.Null, key.KeyId);
            }
        }

        var shardDrivesKey = (await ZkOwnerSteps.GetShardRecoveryDriveAsync(sam)).WriteOnlyPublicKeyJwk;
        var driveKey = frodosFile!.Keys.SingleOrDefault(k => k.KeyId == SealKeyId(shardDrivesKey));
        Assert.That(driveKey, Is.Not.Null, $"Sam's Shard Recovery drive's key, Frodo's file has: {Kinds(frodosFile)}");
        Assert.That((driveKey!.Kind, driveKey.AppSlug, driveKey.DriveSlug, driveKey.CallerMayWrite, driveKey.SharingModel),
            Is.EqualTo((PeerKeyKinds.DriveWriteOnly, "recovery", "shard-recovery", (bool?)true, (DriveSharingModel?)DriveSharingModel.Collaborative)));
    }

    [Test]
    public async Task ASyncRenewsTheKeysFileAndRetiresTheReplacedKey()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var oldKey = SealKeyId((await ZkOwnerSteps.GetShardRecoveryDriveAsync(sam)).WriteOnlyPublicKeyJwk);
        Assert.That((await KeysFileAsync(frodo, sam)).Keys!.Keys.Select(k => k.KeyId), Does.Contain(oldKey), "precondition");

        var (samsZkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(sam, OwnerLogin.DefaultPassword);
        var newKey = SealKeyId((await ZkOwnerSteps.ConvertShardRecoveryDriveAsync(sam, samsZkMasterKey)).WriteOnlyPublicKeyJwk);
        Assert.That(newKey, Is.Not.EqualTo(oldKey), "precondition");

        var sync = await new V2ContactsClient(frodo.Identity, frodo.Factory).SyncAsync(sam.Identity.DomainName);
        Assert.That(sync.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));

        var keys = (await KeysFileAsync(frodo, sam)).Keys!.Keys;
        Assert.That(keys.Single(k => k.KeyId == newKey).Retired, Is.Null, "the drive's key now");
        Assert.That(keys.Single(k => k.KeyId == oldKey).Retired, Is.Not.Null, "the one it replaced, kept a while");
    }

    [Test]
    public async Task ARefusedDepositRenewsTheKeysFile()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var (samsZkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(sam, OwnerLogin.DefaultPassword);
        var oldKey = (await ZkFriends.GetShardRecoveryPublicKeyAsync(frodo, sam)).PublicKeyJwk;
        var newKey = SealKeyId((await ZkOwnerSteps.ConvertShardRecoveryDriveAsync(sam, samsZkMasterKey)).WriteOnlyPublicKeyJwk);
        Assert.That((await KeysFileAsync(frodo, sam)).Keys!.Keys.Select(k => k.KeyId), Does.Not.Contain(newKey), "precondition");

        // Sealed to the key Frodo's server kept; Sam's drive refuses it, and Frodo's server asks Sam for his keys again
        var uniqueId = Guid.NewGuid();
        await SendDepositAsync(frodo, frodo, sam, oldKey, uniqueId, "sealed to the old key");
        Assert.That((await sam.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, Drive.Alias)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "precondition: refused");

        var keys = (await KeysFileAsync(frodo, sam)).Keys!.Keys;
        Assert.That(keys.Select(k => k.KeyId), Does.Contain(newKey), "the drive's key now");
        Assert.That(keys.Single(k => k.KeyId == newKey).Retired, Is.Null);
    }

    [Test]
    public async Task ADepositRefusedForAccessRenewsTheKeysFile()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        await ZkOwnerSteps.MakeZeroKnowledgeAsync(sam, OwnerLogin.DefaultPassword);
        var drivesKey = (await ZkOwnerSteps.GetShardRecoveryDriveAsync(sam)).WriteOnlyPublicKeyJwk;
        await new V2ContactsClient(frodo.Identity, frodo.Factory).SyncAsync(sam.Identity.DomainName);
        Assert.That((await KeysFileAsync(frodo, sam)).Keys!.Keys.Single(k => k.KeyId == SealKeyId(drivesKey)).Retired, Is.Null,
            "precondition: Frodo's file says he may write there");

        // Sam stops trusting Frodo, so Frodo may no longer deposit on his Shard Recovery drive
        await ClearReviewOnAsync(sam, frodo.Identity);
        var uniqueId = Guid.NewGuid();
        await SendDepositAsync(frodo, frodo, sam, drivesKey, uniqueId, "sealed to the drive's key");
        Assert.That((await sam.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, Drive.Alias)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "precondition: refused");

        var keys = (await KeysFileAsync(frodo, sam)).Keys!;
        Assert.That(keys.Keys.Single(k => k.KeyId == SealKeyId(drivesKey)).Retired, Is.Not.Null,
            $"no longer given, so retired; the file has {Kinds(keys)}");
    }

    [Test]
    public async Task TheKeysRouteGivesAConnectedIdentitysKeysFile()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var owners = new V2ContactsClient(frodo.Identity, frodo.Factory);

        var answer = await owners.GetKeysAsync(sam.Identity.DomainName);
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var (header, file) = await KeysFileAsync(frodo, sam);
        Assert.That(answer.Content!.Keys.Select(k => k.KeyId), Is.EqualTo(file!.Keys.Select(k => k.KeyId)), "the keys file's keys");
        Assert.That(answer.Content.VersionTag, Is.EqualTo(header!.FileMetadata.VersionTag), "the keys file's version tag");

        // With no file, the route asks Sam and writes one, and gives the new file's version tag
        var delete = await owners.DeleteAsync(ContactService.ToContactUniqueId(sam.Identity));
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "precondition");
        Assert.That((await KeysFileAsync(frodo, sam)).Header, Is.Null, "precondition");
        var written = await owners.GetKeysAsync(sam.Identity.DomainName);
        Assert.That(written.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var (newHeader, _) = await KeysFileAsync(frodo, sam);
        Assert.That(newHeader, Is.Not.Null, "written by the route");
        Assert.That(written.Content!.VersionTag, Is.EqualTo(newHeader!.FileMetadata.VersionTag), "the new file's version tag");

        DriveAsserts.AssertNotFound(await owners.GetKeysAsync(Identities.Merry), Odin.Core.Exceptions.OdinClientErrorCode.NotAConnectedIdentity,
            "not connected, and the 404 says so");

        var withTransit = await AppSession.SetupAsync(frodo, ContactsApp.ContactDrive, DrivePermission.Read,
            [PermissionKeys.UseTransitWrite]);
        Assert.That((await new V2ContactsClient(withTransit.Identity, withTransit.Factory).GetKeysAsync(sam.Identity.DomainName)).StatusCode,
            Is.EqualTo(HttpStatusCode.OK), "an app that may send");

        var withoutTransit = await AppSession.SetupAsync(frodo, ContactsApp.ContactDrive, DrivePermission.Read);
        Assert.That((await new V2ContactsClient(withoutTransit.Identity, withoutTransit.Factory).GetKeysAsync(sam.Identity.DomainName)).StatusCode,
            Is.EqualTo(HttpStatusCode.Forbidden), "an app that may not send");
    }

    [Test]
    public async Task DeletingTheContactDeletesItsKeysFile()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        Assert.That((await KeysFileAsync(frodo, sam)).Header, Is.Not.Null, "precondition");

        var delete = await new V2ContactsClient(frodo.Identity, frodo.Factory).DeleteAsync(ContactService.ToContactUniqueId(sam.Identity));
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        Assert.That((await KeysFileAsync(frodo, sam)).Header, Is.Null);
    }

    [Test]
    public void ARetiredKeyIsDroppedOnceItHasBeenRetiredForThirtyDays()
    {
        var now = UnixTimeUtc.Now();
        static StoredKey Key(string id) => new() { Kind = PeerKeyKinds.DriveWriteOnly, KeyId = id };

        var stored = new StoredKeys
        {
            Keys =
            [
                Key("kept"),
                Key("just-replaced"),
                Key("retired-a-day-ago") with { Retired = now.AddDays(-1) },
                Key("retired-long-ago") with { Retired = now.AddDays(-31) }
            ]
        };
        var answer = new PeerKeysAnswer { Keys = [new PeerPublicKey { Kind = PeerKeyKinds.DriveWriteOnly, KeyId = "kept" }] };

        var merged = ContactKeysService.Merge(stored, answer, now).Keys.ToDictionary(k => k.KeyId, k => k.Retired);

        Assert.That(merged, Is.EquivalentTo(new Dictionary<string, UnixTimeUtc?>
        {
            ["kept"] = null,
            ["just-replaced"] = now,
            ["retired-a-day-ago"] = now.AddDays(-1)
        }));
    }

    [Test]
    public void OnlyAWellFormedKeyIsKept()
    {
        var raw = ZkSeal.RawPublicKey(ZkBrowser.MakeKeyPair().PublicKeyJwk);
        PeerPublicKey Key(string alg, string key, string keyId = "zkseal1:1") =>
            new() { Kind = PeerKeyKinds.DriveWriteOnly, Alg = alg, Key = key, KeyId = keyId };

        Assert.That(Key(PeerPublicKey.P384, raw.ToBase64()).IsWellFormed(), Is.True, "a P-384 point");
        Assert.That(Key("P-521", raw.ToBase64()).IsWellFormed(), Is.False, "another curve");
        Assert.That(Key(PeerPublicKey.P384, raw[..65].ToBase64()).IsWellFormed(), Is.False, "too short");
        Assert.That(Key(PeerPublicKey.P384, "not base64!").IsWellFormed(), Is.False, "not base64");
        Assert.That(Key(PeerPublicKey.P384, "").IsWellFormed(), Is.False, "empty");
        Assert.That(Key(PeerPublicKey.P384, raw.ToBase64(), keyId: "").IsWellFormed(), Is.False, "no id");
    }

    private static async Task<(SharedSecretEncryptedFileHeader? Header, StoredKeys? Keys)> KeysFileAsync(OwnerSession owner,
        OwnerSession of)
    {
        var uniqueId = ContactKeysService.ToKeysUniqueId(of.Identity);
        var header = await owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, ContactDriveId);
        if (header.StatusCode == HttpStatusCode.NotFound)
        {
            return (null, null);
        }

        Assert.That(header.IsSuccessStatusCode, Is.True, $"reading the keys file: {header.StatusCode}");
        var payload = await owner.Drives.Reader.GetPayloadByUniqueIdAsync(uniqueId, ContactDriveId, ContactKeysService.KeysPayloadKey);
        Assert.That(payload.IsSuccessStatusCode, Is.True, $"reading its payload: {payload.StatusCode}");
        var json = await payload.Content!.ReadAsStringAsync();
        Assert.That(json, Does.Not.Contain("versionTag"), "the version tag is the file's, not in its payload");
        return (header.Content, OdinSystemSerializer.Deserialize<StoredKeys>(json));
    }

    private static string SealKeyId(string publicKeyJwk) => PeerKeysService.DriveKeyId(ZkSeal.RawPublicKey(publicKeyJwk));

    private static string Kinds(StoredKeys keys) =>
        string.Join(", ", keys.Keys.Select(k => $"{k.Kind} {k.KeyId}{(k.Retired == null ? "" : " retired")}"));
}
