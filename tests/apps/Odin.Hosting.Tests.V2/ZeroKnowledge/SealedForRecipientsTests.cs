#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox;
using Odin.Services.Util;

using static Odin.Hosting.Tests.V2.ZeroKnowledge.ZkTestFiles;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// A file sent with its key sealed for each recipient by the sender's client (<see cref="TransitOptions.RecipientKeyHeaders"/>):
/// each recipient gets their own key header as it came, a deposit on their drive, whatever kind the sender's drive and
/// theirs are.  A zero-knowledge drive's file is sent only so (<see cref="ZkDriveFiles.AssertMayBeSent"/>).
/// </summary>
/// <remarks>
/// Frodo sends from his drive of the model under test; Sam's drive is Server Share and Pippin's is Private.  All three
/// drives are the same target drive, as each identity's Chat drive is.
/// </remarks>
[TestFixture]
public class SealedForRecipientsTests : V2Fixture
{
    private const string Content = "Frodo's, sealed for each of them";

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam, Identities.Pippin];

    [TestCase(DriveSharingModel.Private)]
    [TestCase(DriveSharingModel.SelectiveShare)]
    [TestCase(DriveSharingModel.Collaborative)]
    public async Task AFileReachesEachRecipientUnderTheKeySealedForThem(DriveSharingModel sendersModel)
    {
        var a = await ArrangeAsync(sendersModel);
        var uniqueId = Guid.NewGuid();
        var payload = SamplePayloadDefinitions.GetPayloadDefinition1();
        var (sent, fileKey, sealedFor) = await SendAsync(a, uniqueId, Content, payload, a.Sam, a.Pippin);

        // Each outbox item holds its own recipient's key header, and none the others'
        foreach (var recipient in new[] { a.Sam, a.Pippin })
        {
            var state = await OutboxStateAsync(a, sent.FileId, recipient);
            Assert.That(state.OriginalTransitOptions.RecipientKeyHeaders, Is.Null, "an item keeps no copy of them all");
            var theirs = state.TransferInstructionSet.SharedSecretEncryptedKeyHeader;
            Assert.That((theirs.Type, theirs.EncryptedAesKey), Is.EqualTo((EncryptionType.Sealed, sealedFor[recipient.Name].EncryptedAesKey)),
                $"{recipient.Name} is sent the one sealed for them, as it came");
        }

        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        // Sam's Server Share drive: written at once, and his server makes it its own file on his read
        Assert.That(await InboxCountAsync(a.Sam, a.Drive), Is.EqualTo(0), "written at once, not queued");
        Assert.That(ContentAsOwner(a.Sam.Owner, await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive)), Is.EqualTo(Content));

        // Pippin's Private drive: stored sealed, and his browser opens it with the drive's write-only private key
        var pippins = await HeaderByUniqueIdAsync(a.Pippin.Owner, uniqueId, a.Drive);
        Assert.That(ZkBrowser.OpenDeposit(pippins, a.Pippin.Keys!.WriteOnlyPrivateKey).ToStringFromUtf8Bytes(), Is.EqualTo(Content));

        // Its payload came along, still under the file key and the payload's own IV
        var bytes = await a.Pippin.Owner.Drives.Reader.GetPayloadAsync(a.Drive.Alias, pippins.FileId, payload.Key);
        Assert.That(bytes.StatusCode, Is.EqualTo(HttpStatusCode.OK), bytes.Error?.Content);
        Assert.That(AesCbc.Decrypt(await bytes.Content!.ReadAsByteArrayAsync(), fileKey.AesKey, payload.Iv), Is.EqualTo(payload.Content));

        var history = await a.Frodo.Owner.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, sent.FileId);
        Assert.That(history.StatusCode, Is.EqualTo(HttpStatusCode.OK), history.Error?.Content);
        Assert.That(new[] { a.Sam, a.Pippin }.Select(r => history.Content!.GetHistoryItem(r.Owner.Identity)?.LatestTransferStatus),
            Is.All.EqualTo(LatestTransferStatus.Delivered), "the sender's file says how each send went");
    }

    [Test]
    public async Task ARecipientsReadReceiptReachesThePrivateDrivesFile()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var (sent, _, _) = await SendAsync(a, uniqueId, Content, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var samsCopy = await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive);

        var receipt = await a.Sam.Owner.Drives.Writer.SendReadReceipt(a.Drive.Alias, [samsCopy.FileId]);
        Assert.That(receipt.StatusCode, Is.EqualTo(HttpStatusCode.OK), receipt.Error?.Content);
        await a.Sam.Owner.Sync.DrainOutboxAsync();
        await a.Frodo.Owner.Sync.ProcessInboxAsync(a.Drive);

        var history = await a.Frodo.Owner.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, sent.FileId);
        Assert.That(history.Content!.GetHistoryItem(a.Sam.Owner.Identity)?.ReadByRecipientTimestamp, Is.Not.Null,
            "a receipt needs no key: it lands on the sender's file through the inbox, as on any drive");
    }

    [Test]
    public async Task TheSendersUpdateReachesEachRecipientUnderANewKeyHeaderSealedForThem()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var (sent, fileKey, _) = await SendAsync(a, uniqueId, Content, a.Sam, a.Pippin);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        // Sam's copy is his server's own by now; Pippin's is still sealed
        await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive);

        var newKey = WithNewIv(fileKey);
        var update = await UpdateAsync(a, sent.FileId, uniqueId, newKey, sent.NewVersionTag, SealFor(newKey, a.Sam, a.Pippin));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(ContentAsOwner(a.Sam.Owner, await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive)), Is.EqualTo("updated"),
            "over the copy Sam's server made its own");
        var pippins = await HeaderByUniqueIdAsync(a.Pippin.Owner, uniqueId, a.Drive);
        Assert.That(ZkBrowser.OpenDeposit(pippins, a.Pippin.Keys!.WriteOnlyPrivateKey).ToStringFromUtf8Bytes(), Is.EqualTo("updated"),
            "over the copy still sealed");
    }

    [Test]
    public async Task TheSendersDeleteReachesEachRecipient()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var (sent, _, _) = await SendAsync(a, uniqueId, Content, a.Sam, a.Pippin);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var samsCopy = await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive);
        var pippinsCopy = await HeaderByUniqueIdAsync(a.Pippin.Owner, uniqueId, a.Drive);

        var delete = await a.Frodo.Owner.Drives.Writer.SoftDeleteFile(a.Drive.Alias, sent.FileId, [a.Sam.Name, a.Pippin.Name]);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        await a.Sam.Owner.Sync.ProcessInboxAsync(a.Drive);

        Assert.That((await a.Sam.Owner.Drives.Reader.GetFileHeaderAsync(a.Drive.Alias, samsCopy.FileId)).Content?.FileState,
            Is.EqualTo(FileState.Deleted), "Sam's copy, through his inbox");
        Assert.That((await a.Pippin.Owner.Drives.Reader.GetFileHeaderAsync(a.Drive.Alias, pippinsCopy.FileId)).Content?.FileState,
            Is.EqualTo(FileState.Deleted), "Pippin's copy, at once");
    }

    [Test]
    public async Task AKeyHeaderSealedToAKeyTheRecipientsDriveNoLongerHoldsFailsForThatRecipientAlone()
    {
        // Nobody on the sender's side can tell: the recipient's server refuses it when it arrives (SealedToUnknownKey), and
        // the sender's file says so for that recipient, for its client to seal again
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var sealedFor = SealFor(fileKey, a.Sam, a.Pippin);
        sealedFor[a.Pippin.Name] = EncryptedKeyHeader.SealedTo(fileKey, ZkBrowser.MakeKeyPair().PublicKeyJwk);

        var sent = await UploadAsync(a, uniqueId, Content, fileKey, sealedFor, null, a.Sam, a.Pippin);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(ContentAsOwner(a.Sam.Owner, await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive)), Is.EqualTo(Content),
            "the recipient whose key header fits gets the file");
        var pippins = await a.Pippin.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(pippins.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "refused, not stored where nobody can open it");

        var history = (await a.Frodo.Owner.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, sent.FileId)).Content!;
        var (sams, pippinsItem) = (history.GetHistoryItem(a.Sam.Owner.Identity), history.GetHistoryItem(a.Pippin.Owner.Identity));
        Assert.That((sams?.LatestTransferStatus, sams?.IsInOutbox), Is.EqualTo((LatestTransferStatus.Delivered, false)));
        Assert.That((pippinsItem?.LatestTransferStatus, pippinsItem?.IsInOutbox),
            Is.EqualTo((LatestTransferStatus.RecipientIdentityReturnedInvalidKeyHeader, false)), "given up on, with why");

        // Frodo's client fetches Pippin's key again, seals the same file key to it and sends the stored file to him alone
        var again = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2
        {
            Recipients = [a.Pippin.Name],
            RecipientKeyHeaders = SealFor(fileKey, a.Pippin)
        });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), again.Error?.Content);
        Assert.That(again.Content!.RecipientStatus, Is.EqualTo(new Dictionary<string, TransferStatus> { [a.Pippin.Name] = TransferStatus.Enqueued }));

        history = (await a.Frodo.Owner.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, sent.FileId)).Content!;
        Assert.That(history.GetHistoryItem(a.Pippin.Owner.Identity)?.IsInOutbox, Is.True, "pending again, on the same row");
        Assert.That(history.GetHistoryItem(a.Sam.Owner.Identity)?.LatestTransferStatus, Is.EqualTo(LatestTransferStatus.Delivered),
            "the recipient who has it is left alone");

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        history = (await a.Frodo.Owner.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, sent.FileId)).Content!;
        pippinsItem = history.GetHistoryItem(a.Pippin.Owner.Identity);
        Assert.That((pippinsItem?.LatestTransferStatus, pippinsItem?.IsInOutbox), Is.EqualTo((LatestTransferStatus.Delivered, false)));
        var received = await HeaderByUniqueIdAsync(a.Pippin.Owner, uniqueId, a.Drive);
        Assert.That(ZkBrowser.OpenDeposit(received, a.Pippin.Keys!.WriteOnlyPrivateKey).ToStringFromUtf8Bytes(), Is.EqualTo(Content));
    }

    [Test]
    public async Task AStoredFileOnAServerShareDriveIsSentWithItsKeyLockedByTheServer()
    {
        // With no key headers sealed for the recipients, as its upload sends it; here to someone it was not sent to before
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var uniqueId = Guid.NewGuid();
        var stored = await UploadAsync(a, uniqueId, Content, KeyHeader.NewRandom16(), null, null);

        var send = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, stored.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });
        Assert.That(send.StatusCode, Is.EqualTo(HttpStatusCode.OK), send.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        await a.Sam.Owner.Sync.ProcessInboxAsync(a.Drive);

        Assert.That(ContentAsOwner(a.Sam.Owner, await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive)), Is.EqualTo(Content));
    }

    [Test]
    public async Task SendingAStoredFileAsksWhatItsUploadIsAsked()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var fileKey = KeyHeader.NewRandom16();
        var uniqueId = Guid.NewGuid();
        var stored = await UploadAsync(a, uniqueId, Content, fileKey, null, null);
        var writer = a.Frodo.Owner.Drives.Writer;

        var notSealed = await writer.SendFile(a.Drive.Alias, stored.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });
        Assert.That(notSealed.ErrorCode(), Is.EqualTo(OdinClientErrorCode.ZkDriveFileCannotBeSent), notSealed.Error?.Content);

        var anotherIv = await writer.SendFile(a.Drive.Alias, stored.FileId, new SendFileRequestV2
        {
            Recipients = [a.Sam.Name],
            RecipientKeyHeaders = SealFor(WithNewIv(fileKey), a.Sam)
        });
        Assert.That(anotherIv.ErrorCode(), Is.EqualTo(OdinClientErrorCode.InvalidKeyHeader), anotherIv.Error?.Content);

        var toNoOne = await writer.SendFile(a.Drive.Alias, stored.FileId, new SendFileRequestV2 { Recipients = [] });
        Assert.That(toNoOne.ErrorCode(), Is.EqualTo(OdinClientErrorCode.InvalidRecipient), toNoOne.Error?.Content);

        var noSuchFile = await writer.SendFile(a.Drive.Alias, Guid.NewGuid(), new SendFileRequestV2
        {
            Recipients = [a.Sam.Name],
            RecipientKeyHeaders = SealFor(fileKey, a.Sam)
        });
        Assert.That(noSuchFile.ErrorCode(), Is.EqualTo(OdinClientErrorCode.FileNotFound), noSuchFile.Error?.Content);

        // An app that may only read the drive, though it may send to peers
        var reader = await AppSession.SetupAsync(a.Frodo.Owner, a.Drive, DrivePermission.Read,
            permissionKeys: [Odin.Services.Authorization.Permissions.PermissionKeys.UseTransitWrite]);
        var withoutWrite = await reader.Drives.Writer.SendFile(a.Drive.Alias, stored.FileId, new SendFileRequestV2
        {
            Recipients = [a.Sam.Name],
            RecipientKeyHeaders = SealFor(fileKey, a.Sam)
        });
        Assert.That(withoutWrite.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), withoutWrite.Error?.Content);

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var sams = await a.Sam.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(sams.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was sent");
    }

    public enum Wrong
    {
        NoneSealed,
        OneRecipientLeftOut,
        SomeoneWhoIsNotARecipient,
        NamedInUpperCase,
        LockedNotSealed,
        AnotherIv
    }

    [Test]
    public async Task KeyHeadersThatDoNotFitTheRecipientsAreRefusedBeforeAnythingIsStored([Values] Wrong wrong,
        [Values(DriveSharingModel.Private, DriveSharingModel.Collaborative)] DriveSharingModel sendersModel)
    {
        var a = await ArrangeAsync(sendersModel);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var sealedFor = SealFor(fileKey, a.Sam, a.Pippin);
        switch (wrong)
        {
            case Wrong.NoneSealed:
                sealedFor = null;
                break;
            case Wrong.OneRecipientLeftOut:
                sealedFor.Remove(a.Pippin.Name);
                break;
            case Wrong.SomeoneWhoIsNotARecipient:
                sealedFor[Identities.Merry] = sealedFor[a.Pippin.Name];
                break;
            case Wrong.NamedInUpperCase:
                sealedFor.Remove(a.Pippin.Name, out var pippins);
                sealedFor[a.Pippin.Name.ToUpperInvariant()] = pippins!;
                break;
            case Wrong.LockedNotSealed:
                var secret = a.Frodo.Owner.SharedSecret;
                sealedFor[a.Pippin.Name] = EncryptedKeyHeader.EncryptKeyHeaderAes(fileKey, fileKey.Iv, ref secret);
                break;
            case Wrong.AnotherIv:
                sealedFor[a.Pippin.Name] = EncryptedKeyHeader.SealedTo(WithNewIv(fileKey), a.Pippin.PublicKeyJwk);
                break;
        }

        if (wrong == Wrong.NoneSealed && sendersModel == DriveSharingModel.Collaborative)
        {
            // Its server locks the key for each recipient itself, as before
            await UploadAsync(a, uniqueId, Content, fileKey, sealedFor, null, a.Sam, a.Pippin);
            return;
        }

        // The upload client throws on any 400 rather than returning it
        var e = Assert.ThrowsAsync<Exception>(() => UploadAsync(a, uniqueId, Content, fileKey, sealedFor, null, a.Sam, a.Pippin));

        var expected = wrong == Wrong.NoneSealed ? OdinClientErrorCode.ZkDriveFileCannotBeSent : OdinClientErrorCode.InvalidKeyHeader;
        Assert.That(e?.Message, Does.EndWith(expected.ToString()));
        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");
    }

    [Test]
    public async Task OnlyAnAppDeviceHoldingThePrivateDrivesKeySendsFromIt()
    {
        // Any device of the app may deposit there, sealed to the drive's key, as anyone with Write; sending takes the drive's
        // key, as on any drive
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var app = await AppSession.SetupAsync(a.Frodo.Owner, a.Drive, DrivePermission.ReadWrite,
            permissionKeys: [Odin.Services.Authorization.Permissions.PermissionKeys.UseTransitWrite]);
        var fileKey = KeyHeader.NewRandom16();
        var uniqueId = Guid.NewGuid();
        var metadata = Metadata(uniqueId, Content);
        metadata.AllowDistribution = true;

        var (upload, _, _, _) = await app.Drives.Writer.CreateEncryptedFile(a.Drive.Alias, metadata,
            new TransitOptions { Recipients = [a.Sam.Name], RecipientKeyHeaders = SealFor(fileKey, a.Sam) },
            keyHeader: fileKey, lockedKeyHeader: EncryptedKeyHeader.SealedTo(fileKey, a.Frodo.PublicKeyJwk));

        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), upload.Error?.Content);
        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");

        // The control: the same deposit, sent to no one, lands, so the refusal was the send's
        var (deposit, _, _, _) = await app.Drives.Writer.CreateEncryptedFile(a.Drive.Alias, metadata, new TransitOptions(),
            keyHeader: fileKey, lockedKeyHeader: EncryptedKeyHeader.SealedTo(fileKey, a.Frodo.PublicKeyJwk));
        Assert.That(deposit.StatusCode, Is.EqualTo(HttpStatusCode.OK), deposit.Error?.Content);

        // A device handed the app's zero-knowledge key at sign-in, as chat-kmp's is, locks the file with the drive's key and sends
        var (device, _) = await ZkAppSteps.SignInAsync(a.Frodo.Owner, app.AppId, a.Frodo.ZkMasterKey!);
        var sentId = Guid.NewGuid();
        var sentMetadata = Metadata(sentId, Content);
        sentMetadata.AllowDistribution = true;
        var (sent, _, _, _) = await device.Drives.Writer.CreateEncryptedFile(a.Drive.Alias, sentMetadata,
            new TransitOptions { Recipients = [a.Sam.Name], RecipientKeyHeaders = SealFor(fileKey, a.Sam) },
            keyHeader: fileKey, lockedKeyHeader: a.Frodo.Lock(fileKey));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.OK), sent.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(ContentAsOwner(a.Sam.Owner, await HeaderByUniqueIdAsync(a.Sam.Owner, sentId, a.Drive)), Is.EqualTo(Content));
    }

    [Test]
    public async Task VersionOneOfTheApiTakesNoKeyHeadersSealedForRecipients()
    {
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var fileKey = KeyHeader.NewRandom16();
        var metadata = Metadata(Guid.NewGuid(), Content);
        metadata.AllowDistribution = true;

        var upload = await a.Frodo.Owner.V1.Drive.UploadNewMetadata(a.Drive, metadata,
            new TransitOptions { Recipients = [a.Sam.Name], RecipientKeyHeaders = SealFor(fileKey, a.Sam) });

        Assert.That(upload.ErrorCode(), Is.EqualTo(OdinClientErrorCode.InvalidKeyHeader), upload.Error?.Content);
    }

    // ---------------------------------------------------------------------------------------------

    /// <summary>An identity, its drive's keys when the drive is zero knowledge, and the drive's write-only public key.</summary>
    private sealed record Party(OwnerSession Owner, ZkBrowser.DriveKeys? Keys, string PublicKeyJwk, byte[]? ZkMasterKey = null)
    {
        public string Name => Owner.Identity.DomainName;

        /// <summary>The file's own key header, as this identity's client locks it for its drive: null for the client's default,
        /// its shared secret, on a Server Share drive.</summary>
        public EncryptedKeyHeader? Lock(KeyHeader fileKey) => Keys == null ? null : ZkBrowser.LockFileKey(fileKey, Keys.DriveKey);
    }

    private sealed record Arranged(TargetDrive Drive, Party Frodo, Party Sam, Party Pippin);

    /// <summary>
    /// One target drive on all three: Frodo's of <paramref name="sendersModel"/>, Sam's Server Share and Pippin's Private.
    /// Frodo may write to theirs, and they to his, which a read receipt needs.
    /// </summary>
    private async Task<Arranged> ArrangeAsync(DriveSharingModel sendersModel)
    {
        var drive = TargetDrive.NewTargetDrive();
        var frodo = await PartyAsync(Identities.Frodo, drive, sendersModel);
        var sam = await PartyAsync(Identities.Sam, drive, DriveSharingModel.Collaborative);
        var pippin = await PartyAsync(Identities.Pippin, drive, DriveSharingModel.Private);
        await PeerFlow.ConnectAsync(frodo.Owner, sam.Owner, drive, DrivePermission.Write, DrivePermission.Write);
        await PeerFlow.ConnectAsync(frodo.Owner, pippin.Owner, drive, DrivePermission.Write, DrivePermission.Write);
        return new Arranged(drive, frodo, sam, pippin);
    }

    private async Task<Party> PartyAsync(string identity, TargetDrive drive, DriveSharingModel model)
    {
        var owner = await LoginAsOwner(identity);
        if (!model.IsZeroKnowledgeDrive())
        {
            await owner.Admin.CreateDrive(drive, $"{identity}'s", allowAnonymousReads: false);
            return new Party(owner, null, (await owner.Admin.GetDrive(drive)).WriteOnlyPublicKeyJwk!);
        }

        var (zkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(owner, OwnerLogin.DefaultPassword);
        var keys = ZkBrowser.MakeDriveKeys(drive.Alias, zkMasterKey);
        await owner.Admin.CreateDrive(drive, $"{identity}'s", allowAnonymousReads: false, sharingModel: model, zkKeys: keys.Request);
        return new Party(owner, keys, keys.WriteOnlyPublicKeyJwk, zkMasterKey);
    }

    /// <summary><paramref name="fileKey"/> sealed to the drive of each of <paramref name="recipients"/>, by their domain name.</summary>
    private static Dictionary<string, EncryptedKeyHeader> SealFor(KeyHeader fileKey, params Party[] recipients) =>
        recipients.ToDictionary(r => r.Name, r => EncryptedKeyHeader.SealedTo(fileKey, r.PublicKeyJwk));

    /// <summary>
    /// Frodo's new file on his drive, sent to <paramref name="recipients"/> with its key sealed for each; the outbox isn't
    /// drained.
    /// </summary>
    private static async Task<(CreateFileResult File, KeyHeader FileKey, Dictionary<string, EncryptedKeyHeader> SealedFor)> SendAsync(
        Arranged a, Guid uniqueId, string content, params Party[] recipients) =>
        await SendAsync(a, uniqueId, content, null, recipients);

    private static async Task<(CreateFileResult File, KeyHeader FileKey, Dictionary<string, EncryptedKeyHeader> SealedFor)> SendAsync(
        Arranged a, Guid uniqueId, string content, TestPayloadDefinition? payload, params Party[] recipients)
    {
        var fileKey = KeyHeader.NewRandom16();
        var sealedFor = SealFor(fileKey, recipients);
        return (await UploadAsync(a, uniqueId, content, fileKey, sealedFor, payload, recipients), fileKey, sealedFor);
    }

    private static async Task<CreateFileResult> UploadAsync(Arranged a, Guid uniqueId, string content, KeyHeader fileKey,
        Dictionary<string, EncryptedKeyHeader>? sealedFor, TestPayloadDefinition? payload, params Party[] recipients)
    {
        var metadata = Metadata(uniqueId, content);
        metadata.AllowDistribution = true;
        UploadManifest? manifest = null;
        if (payload != null)
        {
            payload.Iv = ByteArrayUtil.GetRndByteArray(16);
            manifest = new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] };
        }

        var (upload, _, _, _) = await a.Frodo.Owner.Drives.Writer.CreateEncryptedFile(a.Drive.Alias, metadata,
            new TransitOptions { Recipients = recipients.Select(r => r.Name).ToList(), RecipientKeyHeaders = sealedFor },
            manifest, payload == null ? null : [payload], keyHeader: fileKey, lockedKeyHeader: a.Frodo.Lock(fileKey));
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        return upload.Content!;
    }

    /// <summary>Frodo's update of his file, content "updated" under <paramref name="newKey"/>, sent on with <paramref name="sealedFor"/>.</summary>
    private static Task<Refit.ApiResponse<UpdateFileResult>> UpdateAsync(Arranged a, Guid fileId, Guid uniqueId, KeyHeader newKey,
        Guid versionTag, Dictionary<string, EncryptedKeyHeader> sealedFor)
    {
        var metadata = Metadata(uniqueId, "updated", versionTag);
        metadata.AppData.Content = newKey.EncryptDataAes(metadata.AppData.Content.ToUtf8ByteArray()).ToBase64();
        metadata.IsEncrypted = true;
        metadata.AllowDistribution = true;

        return a.Frodo.Owner.Drives.Writer.UpdateFileByFileId(a.Drive.Alias, fileId, new FileUpdateInstructionSetV2
        {
            Locale = UpdateLocale.Local,
            TransferIv = ByteArrayUtil.GetRndByteArray(16),
            Manifest = new UploadManifest { PayloadDescriptors = [] },
            Recipients = sealedFor.Keys.Select(name => (OdinId)name).ToList(),
            RecipientKeyHeaders = sealedFor
        }, metadata, [], a.Frodo.Lock(newKey)!);
    }

    private async Task<OutboxItemState> OutboxStateAsync(Arranged a, Guid fileId, Party recipient)
    {
        var row = await Host.GetTenantScope(a.Frodo.Name).Resolve<TableOutbox>().GetAsync(a.Drive.Alias, fileId, recipient.Name);
        Assert.That(row, Is.Not.Null, $"no outbox item for {recipient.Name}");
        return OdinSystemSerializer.Deserialize<OutboxItemState>(row.value.ToStringFromUtf8Bytes())!;
    }

    private Task<int> InboxCountAsync(Party owner, TargetDrive drive) =>
        Host.GetTenantScope(owner.Name).Resolve<TableInbox>().GetReadyCountAsync(drive.Alias);
}
