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
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps.Platform;
using Odin.Services.Base;
using Odin.Test.Helpers;
using Odin.Services.Contacts;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Keys;
using Odin.Services.Peer.Outgoing.Drive;
using Odin.Services.Security.ZeroKnowledge;

using static Odin.Hosting.Tests.V2.ZeroKnowledge.ZkTestFiles;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// A file sent with no key header sealed for its recipients by the sender's client: the sender's server seals the file's
/// key for each recipient whose keys file lists the drive it goes to, so their server writes it at once and nothing
/// waits in their inbox (docs/terminology.md, "Files from others").
/// </summary>
/// <remarks>
/// One app's drive on all three, named by the same slugs, as each identity's Chat drive is: Frodo's and Sam's are Server
/// Share and Pippin's is Private.  Each may write to the others' and read none of them.
/// <para><c>NonParallelizable</c>: one test makes Sam's keys unreachable for every server in the process
/// (<see cref="ContactKeysService.UnreachableForTests"/>).</para>
/// </remarks>
[TestFixture]
[NonParallelizable]
public class ServerSealedSendsTests : V2Fixture
{
    private const string Content = "Frodo's, sealed by his server";

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam, Identities.Pippin];

    [Test]
    public async Task AFileIsSealedForEachRecipientByTheSendersServerAndWrittenAtOnce()
    {
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var payload = SamplePayloadDefinitions.GetPayloadDefinition1();
        var fileKey = KeyHeader.NewRandom16();
        var sent = await UploadAsync(a, uniqueId, fileKey, payload, a.Sam, a.Pippin);
        Assert.That(sent.RecipientStatus.Values, Is.All.EqualTo(TransferStatus.Enqueued));

        foreach (var recipient in new[] { a.Sam, a.Pippin })
        {
            var (state, _) = await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId, recipient.Owner.Identity);
            var theirs = state.TransferInstructionSet.SharedSecretEncryptedKeyHeader;
            Assert.That(theirs.Type, Is.EqualTo(EncryptionType.Sealed), $"{recipient.Name}'s is sealed, not locked with a shared secret");
            Assert.That(ZkSeal.IsSealedTo(theirs.EncryptedAesKey, ZkSeal.KeyId(recipient.PublicKeyJwk)), Is.True,
                $"to {recipient.Name}'s drive's write-only key");
            Assert.That(theirs.Iv, Is.EqualTo(fileKey.Iv), "under the IV the content was encrypted with");
        }

        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        // Sam's Server Share drive: written at once, stored sealed, and his server makes it its own file on his read
        Assert.That(await InboxCountAsync(a.Sam.Owner, a.Drive), Is.EqualTo(0), "written at once, not queued");
        Assert.That(await StoredKeyHeaderTypeAsync(a.Sam.Owner, a.Drive), Is.EqualTo(EncryptionType.Sealed), "stored as sent until read");
        var samsCopy = await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive);
        Assert.That(ContentAsOwner(a.Sam.Owner, samsCopy), Is.EqualTo(Content));
        Assert.That(await StoredKeyHeaderTypeAsync(a.Sam.Owner, a.Drive), Is.EqualTo(EncryptionType.Aes), "his server's own once read");
        var bytes = await a.Sam.Owner.Drives.Reader.GetPayloadAsync(a.Drive.Alias, samsCopy.FileId, payload.Key);
        Assert.That(bytes.StatusCode, Is.EqualTo(HttpStatusCode.OK), bytes.Error?.Content);
        Assert.That(AesCbc.Decrypt(await bytes.Content!.ReadAsByteArrayAsync(), fileKey.AesKey, payload.Iv), Is.EqualTo(payload.Content));

        // Pippin's Private drive: a file from a Server Share drive reaches it too, and his browser opens it
        var pippins = await HeaderByUniqueIdAsync(a.Pippin.Owner, uniqueId, a.Drive);
        Assert.That(ZkBrowser.OpenDeposit(pippins, a.Pippin.Keys!.WriteOnlyPrivateKey).ToStringFromUtf8Bytes(), Is.EqualTo(Content));

        var history = await a.Frodo.Owner.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, sent.FileId);
        Assert.That(history.StatusCode, Is.EqualTo(HttpStatusCode.OK), history.Error?.Content);
        Assert.That(new[] { a.Sam, a.Pippin }.Select(r => history.Content!.GetHistoryItem(r.Owner.Identity)?.LatestTransferStatus),
            Is.All.EqualTo(LatestTransferStatus.Delivered));
    }

    [Test]
    public async Task TheSendersUpdateIsSealedByTheServerTooAndNothingWaits()
    {
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var sent = await UploadAsync(a, uniqueId, fileKey, null, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        // Twice: over Sam's copy while it is still sealed, and over the one his server made its own on his read
        var versionTag = sent.NewVersionTag;
        for (var version = 1; version <= 2; version++)
        {
            fileKey = WithNewIv(fileKey);
            var sharedSecret = a.Frodo.Owner.SharedSecret;
            var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, fileKey,
                EncryptedKeyHeader.EncryptKeyHeaderAes(fileKey, fileKey.Iv, ref sharedSecret), versionTag, [a.Sam.Owner.Identity], a.Drive,
                content: $"version {version}");
            Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
            Assert.That(update.Content!.RecipientStatus, Is.EqualTo(new Dictionary<string, TransferStatus> { [a.Sam.Name] = TransferStatus.Enqueued }));
            versionTag = update.Content.NewVersionTag;
            await a.Frodo.Owner.Sync.DrainOutboxAsync();

            Assert.That(await InboxCountAsync(a.Sam.Owner, a.Drive), Is.EqualTo(0), $"version {version} is written at once");
            Assert.That(await StoredKeyHeaderTypeAsync(a.Sam.Owner, a.Drive), Is.EqualTo(EncryptionType.Sealed),
                $"version {version} arrives sealed");
            var samsCopy = await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive);
            Assert.That((ContentAsOwner(a.Sam.Owner, samsCopy), samsCopy.FileMetadata.VersionTag), Is.EqualTo(($"version {version}", versionTag)));
        }
    }

    [Test]
    public async Task AStoredFileSentAgainIsSealedByTheServer()
    {
        // As a client does after a recipient's server refused the first send: it names no key headers
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var stored = await UploadAsync(a, uniqueId, KeyHeader.NewRandom16(), null);

        var send = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, stored.FileId,
            new SendFileRequestV2 { Recipients = [a.Sam.Name] });
        Assert.That(send.StatusCode, Is.EqualTo(HttpStatusCode.OK), send.Error?.Content);
        var (state, _) = await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, stored.FileId, a.Sam.Owner.Identity);
        Assert.That(state.TransferInstructionSet.SharedSecretEncryptedKeyHeader.Type, Is.EqualTo(EncryptionType.Sealed));

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(a.Sam.Owner, a.Drive), Is.EqualTo(0), "written at once, not queued");
        Assert.That(ContentAsOwner(a.Sam.Owner, await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive)), Is.EqualTo(Content));
    }

    [Test]
    public async Task AnEditOrAnotherSendOfACopyItsRecipientDeletedIsToldSoAndTheCopyStaysDeleted([Values] bool sentAgain)
    {
        // Sam deleted the message for himself.  Frodo's later edit of it, or the stored file sent to Sam again, isn't
        // written, and Frodo's server is told why
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var sent = await UploadAsync(a, uniqueId, fileKey, null, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var samsCopy = (await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive)).FileId;
        var receipt = await a.Sam.Owner.Drives.Writer.SendReadReceipt(a.Drive.Alias, [samsCopy]);
        Assert.That(receipt.StatusCode, Is.EqualTo(HttpStatusCode.OK), receipt.Error?.Content);
        await a.Sam.Owner.Sync.DrainOutboxAsync();
        var deleteForMe = await a.Sam.Owner.Drives.Writer.SoftDeleteFile(a.Drive.Alias, samsCopy, []);
        Assert.That(deleteForMe.StatusCode, Is.EqualTo(HttpStatusCode.OK), deleteForMe.Error?.Content);

        if (sentAgain)
        {
            var again = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });
            Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), again.Error?.Content);
        }
        else
        {
            fileKey = WithNewIv(fileKey);
            var sharedSecret = a.Frodo.Owner.SharedSecret;
            var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, fileKey,
                EncryptedKeyHeader.EncryptKeyHeaderAes(fileKey, fileKey.Iv, ref sharedSecret), sent.NewVersionTag, [a.Sam.Owner.Identity],
                a.Drive, content: "edited");
            Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        }

        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var history = await a.Frodo.Owner.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, sent.FileId);
        Assert.That(history.Content!.GetHistoryItem(a.Sam.Owner.Identity)?.LatestTransferStatus,
            Is.EqualTo(LatestTransferStatus.RecipientIdentityReturnedFileDeleted));
        Assert.That(await InboxCountAsync(a.Sam.Owner, a.Drive), Is.EqualTo(0));
        Assert.That((await a.Sam.Owner.Drives.Reader.GetFileHeaderAsync(a.Drive.Alias, samsCopy)).Content?.FileState,
            Is.EqualTo(FileState.Deleted), "Sam's copy stays deleted");

        // The totals an app shows the message's state from don't tell Sam's delete: delivered and read, as before it
        var summary = (await a.Frodo.Owner.Drives.Reader.GetFileHeaderAsync(a.Drive.Alias, sent.FileId)).Content!.ServerMetadata
            .TransferHistory.Summary;
        Assert.That((summary.TotalFailed, summary.TotalDelivered, summary.TotalReadByRecipient), Is.EqualTo((0, 1, 1)));
    }

    [Test]
    public async Task AStoredFileSentAgainAfterAChangeThatKeepsItsKeyHeaderIsWrittenAgain()
    {
        // Frodo archives his copy: a new version tag, the same key header and IV.  Sent to Sam again, it is the file Sam
        // has, sealed under the IV it was sealed under before: nothing was encrypted anew, so nothing to rotate
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var sent = await UploadAsync(a, uniqueId, KeyHeader.NewRandom16(), null, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(ContentAsOwner(a.Sam.Owner, await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive)), Is.EqualTo(Content));

        var archive = await a.Frodo.Owner.Drives.Writer.UpdateArchivalStatusBatch(a.Drive.Alias, new UpdateArchivalStatusBatchRequestV2
        {
            ArchivalStatus = 2,
            Files = [new FileVersionTagV2 { FileId = sent.FileId, VersionTag = sent.NewVersionTag }]
        });
        Assert.That(archive.StatusCode, Is.EqualTo(HttpStatusCode.OK), archive.Error?.Content);

        var again = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), again.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var history = await a.Frodo.Owner.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, sent.FileId);
        Assert.That(history.Content!.GetHistoryItem(a.Sam.Owner.Identity)?.LatestTransferStatus, Is.EqualTo(LatestTransferStatus.Delivered));
        Assert.That(ContentAsOwner(a.Sam.Owner, await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive)), Is.EqualTo(Content));
    }

    [Test]
    public async Task AnotherFileNamingAUniqueIdTheRecipientsTombstoneKeptIsRefused()
    {
        // Not the same file sent again, which is told the copy is deleted: a file with a global transit id of its own
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var first = await UploadAsync(a, uniqueId, KeyHeader.NewRandom16(), null, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var samsCopy = (await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive)).FileId;
        var deleteForMe = await a.Sam.Owner.Drives.Writer.SoftDeleteFile(a.Drive.Alias, samsCopy,
            tombstone: new TombstoneOptions { KeepUniqueId = true });
        Assert.That(deleteForMe.StatusCode, Is.EqualTo(HttpStatusCode.OK), deleteForMe.Error?.Content);

        // Frodo's own goes for good, so its unique id is free on his drive for another file
        var mine = await a.Frodo.Owner.Drives.Reader.GetFileHeaderAsync(a.Drive.Alias, first.FileId);
        var hardDelete = await a.Frodo.Owner.Drives.Writer.HardDeleteBatch(a.Drive.Alias, new HardDeleteBatchRequestV2
        {
            Files = [new FileVersionTagV2 { FileId = first.FileId, VersionTag = mine.Content!.FileMetadata.VersionTag }]
        });
        Assert.That(hardDelete.StatusCode, Is.EqualTo(HttpStatusCode.OK), hardDelete.Error?.Content);

        var second = await UploadAsync(a, uniqueId, KeyHeader.NewRandom16(), null, a.Sam);
        Assert.That(second.GlobalTransitId, Is.Not.EqualTo(first.GlobalTransitId));
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var history = await a.Frodo.Owner.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, second.FileId);
        Assert.That(history.Content!.GetHistoryItem(a.Sam.Owner.Identity)?.LatestTransferStatus,
            Is.EqualTo(LatestTransferStatus.RecipientIdentityReturnedAccessDenied));
        Assert.That((await a.Sam.Owner.Drives.Reader.GetFileHeaderAsync(a.Drive.Alias, samsCopy)).Content?.FileState,
            Is.EqualTo(FileState.Deleted), "Sam's copy stays deleted");
    }

    [Test]
    public async Task AnUnencryptedFileGoesAsItIs()
    {
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var metadata = Metadata(uniqueId, Content);
        metadata.AllowDistribution = true;
        var upload = await a.Frodo.Owner.Drives.Writer.CreateNewUnencryptedFile(a.Drive.Alias, metadata,
            new UploadManifest { PayloadDescriptors = [] }, [], new TransitOptions { Recipients = [a.Sam.Name] });
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var samsCopy = await a.Sam.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(samsCopy.StatusCode, Is.EqualTo(HttpStatusCode.OK), samsCopy.Error?.Content);
        Assert.That((samsCopy.Content!.FileMetadata.IsEncrypted, samsCopy.Content.FileMetadata.AppData.Content), Is.EqualTo((false, Content)));
    }

    [Test]
    public async Task AFileToADriveItsSenderMayAlsoReadIsSealedAsToAnyOtherAndWrittenAtOnce()
    {
        // Sam lets Frodo read his drive too, so Frodo's requests carry its key.  His file is sealed all the same: one rule
        // for every drive but a community channel
        var a = await ArrangeAsync(frodoOnSams: DrivePermission.ReadWrite);
        Assert.That((await ListedKeyAsync(a.Frodo.Owner, a.Sam.Owner.Identity, a))?.IsCommunityChannel, Is.False);

        var uniqueId = Guid.NewGuid();
        var sent = await UploadAsync(a, uniqueId, KeyHeader.NewRandom16(), null, a.Sam);
        var (state, _) = await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId, a.Sam.Owner.Identity);
        Assert.That(state.TransferInstructionSet.SharedSecretEncryptedKeyHeader.Type, Is.EqualTo(EncryptionType.Sealed));

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(a.Sam.Owner, a.Drive), Is.EqualTo(0), "written at once, not queued");
        Assert.That(await StoredKeyHeaderTypeAsync(a.Sam.Owner, a.Drive), Is.EqualTo(EncryptionType.Sealed), "stored as sent until read");
        Assert.That(ContentAsOwner(a.Sam.Owner, await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive)), Is.EqualTo(Content));
        Assert.That(await StoredKeyHeaderTypeAsync(a.Sam.Owner, a.Drive), Is.EqualTo(EncryptionType.Aes), "his server's own once read");
    }

    [Test]
    public async Task ADriveIsListedByItsIdWithItsAppAndSlugs()
    {
        var a = await ArrangeAsync();
        var samsApp = (await a.Sam.Owner.Admin.GetDrive(a.Drive)).AppId;

        var listed = await ListedKeyAsync(a.Frodo.Owner, a.Sam.Owner.Identity, a);

        Assert.That((listed?.DriveId, listed?.AppId, listed?.AppSlug, listed?.DriveSlug),
            Is.EqualTo(((Guid?)a.Drive.Alias, (Guid?)samsApp, a.AppSlug.ToString(), a.DriveSlug.ToString())));
    }

    [Test]
    public async Task ADriveNamedDifferentlyOnEachSideIsSealedToByItsId()
    {
        // Made by hand on each side, as most tests' drives are: only its id is the same on both
        var drive = TargetDrive.NewTargetDrive();
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await frodo.Admin.CreateDrive(drive, "Frodo's", allowAnonymousReads: false);
        await sam.Admin.CreateDrive(drive, "Sam's", allowAnonymousReads: false);
        await PeerFlow.ConnectAsync(frodo, sam, drive, DrivePermission.Write, DrivePermission.Write);

        Assert.That((await frodo.Admin.GetDrive(drive)).DriveSlug, Is.Not.EqualTo((await sam.Admin.GetDrive(drive)).DriveSlug),
            "precondition: no slug names it on both sides");
        Assert.That(StoredKey.DriveKey(await KeysFileAsync(frodo, sam.Identity), drive.Alias)?.DriveId, Is.EqualTo((Guid?)drive.Alias),
            "listed by its id");

        var uniqueId = Guid.NewGuid();
        var upload = await UploadEncryptedForAsync(frodo, sam, drive, uniqueId, Content);
        var (state, _) = await OutboxItemAsync(frodo, drive.Alias, upload.FileId, sam.Identity);
        Assert.That(state.TransferInstructionSet.SharedSecretEncryptedKeyHeader.Type, Is.EqualTo(EncryptionType.Sealed));

        await frodo.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0), "written at once, not queued");
        Assert.That(ContentAsOwner(sam, await HeaderByUniqueIdAsync(sam, uniqueId, drive)), Is.EqualTo(Content));
    }

    [Test]
    public async Task ADriveGrantedAfterTheKeysWereFetchedIsSealedToOnceTheyAreFetchedAgain([Values] bool samsServerAnswers)
    {
        // Sam lets Frodo write to the drive only after they connected: Frodo's keys file of Sam, written then, lacks it
        var drive = TargetDrive.NewTargetDrive();
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await frodo.Admin.CreateDrive(drive, "Frodo's", allowAnonymousReads: false);
        await sam.Admin.CreateDrive(drive, "Sam's", allowAnonymousReads: false);
        await PeerFlow.ConnectThenGrantAsync(frodo, sam, drive, DrivePermission.Write);
        Assert.That(StoredKey.DriveKey(await KeysFileAsync(frodo, sam.Identity), drive.Alias), Is.Null,
            "precondition: Frodo's keys file of Sam is from before the grant");

        var uniqueId = Guid.NewGuid();
        Task<CreateFileResult> Upload() => UploadEncryptedForAsync(frodo, sam, drive, uniqueId, Content);
        var upload = samsServerAnswers ? await Upload() : await WithNoKeysGivenByAsync(sam, Upload);

        await frodo.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0), "never sent unsealed, to wait in Sam's inbox");
        var toSam = (await frodo.Drives.Reader.GetTransferHistoryAsync(drive.Alias, upload.FileId)).Content!.GetHistoryItem(sam.Identity);
        if (samsServerAnswers)
        {
            Assert.That(StoredKey.DriveKey(await KeysFileAsync(frodo, sam.Identity), drive.Alias)?.DriveId, Is.EqualTo((Guid?)drive.Alias),
                "fetched again, and now listed");
            Assert.That(toSam?.LatestTransferStatus, Is.EqualTo(LatestTransferStatus.Delivered));
            Assert.That(ContentAsOwner(sam, await HeaderByUniqueIdAsync(sam, uniqueId, drive)), Is.EqualTo(Content), "sealed, and written at once");
        }
        else
        {
            Assert.That(upload.RecipientStatus[sam.Identity.DomainName], Is.EqualTo(TransferStatus.EnqueuedFailed));
            Assert.That(toSam?.LatestTransferStatus, Is.EqualTo(LatestTransferStatus.RecipientKeysUnavailable),
                "as with no keys at all: to send again later");
        }
    }

    [Test]
    public async Task ARecipientWhoseAnswerDoesNotListTheDriveIsNotAskedAgainOnTheNextSend()
    {
        // Sam grants Frodo nothing on the drive, so Sam's keys answer never lists it.  Frodo's first send asks, in case his
        // keys file is old; his next doesn't ask again, which shows as Sam's server not answering making no difference
        var drive = TargetDrive.NewTargetDrive();
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await frodo.Admin.CreateDrive(drive, "Frodo's", allowAnonymousReads: false);
        await sam.Admin.CreateDrive(drive, "Sam's", allowAnonymousReads: false);
        await PeerFlow.ConnectAsync(frodo, sam);

        var first = await UploadEncryptedForAsync(frodo, sam, drive, Guid.NewGuid(), Content);
        Assert.That(first.RecipientStatus[sam.Identity.DomainName], Is.EqualTo(TransferStatus.Enqueued),
            "asked, not listed: sent as it is, for Sam's server to refuse");

        var second = await WithNoKeysGivenByAsync(sam, () => UploadEncryptedForAsync(frodo, sam, drive, Guid.NewGuid(), Content));
        Assert.That(second.RecipientStatus[sam.Identity.DomainName], Is.EqualTo(TransferStatus.Enqueued),
            "not asked again: had it asked, Sam's silence would have left the file not queued");
    }

    [Test]
    public async Task WithNoKeysToBeHadTheFileIsNotQueuedItsHistorySaysSoAndALaterSendDeliversIt()
    {
        // Frodo's server holds no keys of Sam's (the contact was deleted, and its keys file with it), and Sam's server
        // doesn't answer for now
        var a = await ArrangeAsync();
        var frodo = a.Frodo.Owner;
        var sam = a.Sam.Owner;
        var uniqueId = Guid.NewGuid();
        var sent = await WithNoKeysGivenByAsync(sam, () => UploadAsync(a, uniqueId, KeyHeader.NewRandom16(), null, a.Sam, a.Pippin),
            norHeldBy: frodo);

        Assert.That(sent.RecipientStatus, Is.EquivalentTo(new Dictionary<string, TransferStatus>
        {
            [a.Sam.Name] = TransferStatus.EnqueuedFailed, [a.Pippin.Name] = TransferStatus.Enqueued
        }), "not sent to Sam unsealed; Pippin's is not held up");
        await frodo.Sync.DrainOutboxAsync();
        var history = (await frodo.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, sent.FileId)).Content!;
        var toSam = history.GetHistoryItem(sam.Identity);
        Assert.That((toSam?.LatestTransferStatus, toSam?.IsInOutbox),
            Is.EqualTo(((LatestTransferStatus?)LatestTransferStatus.RecipientKeysUnavailable, (bool?)false)), "said on the file, for Sam");
        Assert.That(history.GetHistoryItem(a.Pippin.Owner.Identity)?.LatestTransferStatus, Is.EqualTo(LatestTransferStatus.Delivered));
        var summary = (await frodo.Drives.Reader.GetFileHeaderAsync(a.Drive.Alias, sent.FileId)).Content!.ServerMetadata.TransferHistory.Summary;
        Assert.That((summary.TotalFailed, summary.TotalDelivered), Is.EqualTo((1, 1)), "a failed send in the file's totals");

        // Sent again at once, Sam isn't asked again: that he gave no keys is remembered for a while, so sends to someone
        // whose server is down don't each wait for it
        var again = await frodo.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), again.Error?.Content);
        Assert.That(again.Content!.RecipientStatus[a.Sam.Name], Is.EqualTo(TransferStatus.EnqueuedFailed), "not asked again yet");

        // Later, Sam's server answers a refresh of his keys (here a contact sync), and the client sends the stored file again
        await SyncContactAsync(frodo, sam.Identity);
        again = await frodo.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), again.Error?.Content);
        Assert.That(again.Content!.RecipientStatus[a.Sam.Name], Is.EqualTo(TransferStatus.Enqueued));
        await frodo.Sync.DrainOutboxAsync();

        Assert.That(await InboxCountAsync(sam, a.Drive), Is.EqualTo(0), "sealed, so written at once");
        Assert.That(ContentAsOwner(sam, await HeaderByUniqueIdAsync(sam, uniqueId, a.Drive)), Is.EqualTo(Content));
        summary = (await frodo.Drives.Reader.GetFileHeaderAsync(a.Drive.Alias, sent.FileId)).Content!.ServerMetadata.TransferHistory.Summary;
        Assert.That((summary.TotalFailed, summary.TotalDelivered), Is.EqualTo((0, 2)));
    }

    [Test]
    public async Task ARecipientWithNoSealAndNoKeysToBeHadIsNotQueuedBesideOneTheClientSealedFor()
    {
        // The client sealed the file's key for Pippin alone (#2417).  Frodo's server seals it for Sam itself where it can;
        // here it holds no keys of his and his server doesn't answer, as in the test above
        var a = await ArrangeAsync();
        var frodo = a.Frodo.Owner;
        var sam = a.Sam.Owner;
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var pippinsSeal = EncryptedKeyHeader.SealedTo(fileKey, a.Pippin.PublicKeyJwk);
        var sent = await WithNoKeysGivenByAsync(sam, () => UploadAsync(a, uniqueId, fileKey, null,
            new Dictionary<string, EncryptedKeyHeader> { [a.Pippin.Name] = pippinsSeal }, a.Sam, a.Pippin), norHeldBy: frodo);

        Assert.That(sent.RecipientStatus, Is.EquivalentTo(new Dictionary<string, TransferStatus>
        {
            [a.Sam.Name] = TransferStatus.EnqueuedFailed, [a.Pippin.Name] = TransferStatus.Enqueued
        }));
        var (state, _) = await OutboxItemAsync(frodo, a.Drive.Alias, sent.FileId, a.Pippin.Owner.Identity);
        Assert.That(state.TransferInstructionSet.SharedSecretEncryptedKeyHeader.EncryptedAesKey, Is.EqualTo(pippinsSeal.EncryptedAesKey),
            "Pippin is sent the one the client sealed for him, as it came");

        await frodo.Sync.DrainOutboxAsync();
        var history = (await frodo.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, sent.FileId)).Content!;
        var toSam = history.GetHistoryItem(sam.Identity);
        Assert.That((toSam?.LatestTransferStatus, toSam?.IsInOutbox),
            Is.EqualTo(((LatestTransferStatus?)LatestTransferStatus.RecipientKeysUnavailable, (bool?)false)), "said on the file, for Sam");
        Assert.That(history.GetHistoryItem(a.Pippin.Owner.Identity)?.LatestTransferStatus, Is.EqualTo(LatestTransferStatus.Delivered));
        Assert.That(ZkBrowser.OpenDeposit(await HeaderByUniqueIdAsync(a.Pippin.Owner, uniqueId, a.Drive), a.Pippin.Keys!.WriteOnlyPrivateKey)
            .ToStringFromUtf8Bytes(), Is.EqualTo(Content));
    }

    [Test]
    public async Task ACommunityChannelIsListedAsOneAndAFileToItIsNotSealedAsItTakesNoSealedFile()
    {
        var a = await ArrangeAsync(samsIsACommunityChannel: true);
        Assert.That((await ListedKeyAsync(a.Frodo.Owner, a.Sam.Owner.Identity, a))?.IsCommunityChannel, Is.True);

        var sent = await UploadAsync(a, Guid.NewGuid(), KeyHeader.NewRandom16(), null, a.Sam);
        var (state, _) = await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId, a.Sam.Owner.Identity);
        Assert.That(state.TransferInstructionSet.SharedSecretEncryptedKeyHeader.Type, Is.EqualTo(EncryptionType.Aes),
            "locked with the shared secret, as before");
    }

    // ---------------------------------------------------------------------------------------------

    private sealed record Party(OwnerSession Owner, ZkBrowser.DriveKeys? Keys, string PublicKeyJwk)
    {
        public string Name => Owner.Identity.DomainName;
    }

    private sealed record Arranged(TargetDrive Drive, OdinSlug AppSlug, OdinSlug DriveSlug, Party Frodo, Party Sam, Party Pippin);

    private async Task<Arranged> ArrangeAsync(DrivePermission frodoOnSams = DrivePermission.Write, bool samsIsACommunityChannel = false)
    {
        var drive = TargetDrive.NewTargetDrive();
        var appSlug = TestSlug.New();
        var driveSlug = TestSlug.New();
        var frodo = await PartyAsync(Identities.Frodo, drive, appSlug, driveSlug, DriveSharingModel.Collaborative);
        var sam = await PartyAsync(Identities.Sam, drive, appSlug, driveSlug, DriveSharingModel.Collaborative, samsIsACommunityChannel);
        var pippin = await PartyAsync(Identities.Pippin, drive, appSlug, driveSlug, DriveSharingModel.Private);
        await PeerFlow.ConnectAsync(frodo.Owner, sam.Owner, drive, frodoOnSams, DrivePermission.Write);
        await PeerFlow.ConnectAsync(frodo.Owner, pippin.Owner, drive, DrivePermission.Write, DrivePermission.Write);
        return new Arranged(drive, appSlug, driveSlug, frodo, sam, pippin);
    }

    private async Task<Party> PartyAsync(string identity, TargetDrive drive, OdinSlug appSlug, OdinSlug driveSlug, DriveSharingModel model,
        bool communityChannel = false)
    {
        var owner = await LoginAsOwner(identity);
        var appId = Guid.NewGuid();
        await owner.Admin.RegisterApp(appId, new PermissionSetGrantRequest(), appSlug: appSlug);

        ZkBrowser.DriveKeys? keys = null;
        if (model.IsZeroKnowledgeDrive())
        {
            var (zkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(owner, OwnerLogin.DefaultPassword);
            keys = ZkBrowser.MakeDriveKeys(drive.Alias, zkMasterKey);
        }

        await owner.Admin.CreateDrive(drive, $"{identity}'s", allowAnonymousReads: false, allowSubscriptions: communityChannel,
            attributes: communityChannel ? DriveSpec.CollabAttributes : null, appId: appId, driveSlug: driveSlug,
            driveTypeSlug: new OdinSlug("letters"), sharingModel: model, zkKeys: keys?.Request);
        return new Party(owner, keys, keys?.WriteOnlyPublicKeyJwk ?? (await owner.Admin.GetDrive(drive)).WriteOnlyPublicKeyJwk!);
    }

    /// <summary>Frodo's new encrypted file on his drive, sent to <paramref name="recipients"/> with no key header sealed for them.</summary>
    private static Task<CreateFileResult> UploadAsync(Arranged a, Guid uniqueId, KeyHeader fileKey, TestPayloadDefinition? payload,
        params Party[] recipients) => UploadAsync(a, uniqueId, fileKey, payload, null, recipients);

    /// <summary>
    /// Frodo's new encrypted file on his drive, sent to <paramref name="recipients"/>: those in <paramref name="sealedFor"/>
    /// with the key header his client sealed for them.
    /// </summary>
    private static async Task<CreateFileResult> UploadAsync(Arranged a, Guid uniqueId, KeyHeader fileKey, TestPayloadDefinition? payload,
        Dictionary<string, EncryptedKeyHeader>? sealedFor, params Party[] recipients)
    {
        UploadManifest? manifest = null;
        if (payload != null)
        {
            payload.Iv = ByteArrayUtil.GetRndByteArray(16);
            manifest = new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] };
        }

        var metadata = Metadata(uniqueId, Content);
        metadata.AllowDistribution = true;
        var (upload, _, _, _) = await a.Frodo.Owner.Drives.Writer.CreateEncryptedFile(a.Drive.Alias, metadata,
            new TransitOptions { Recipients = recipients.Select(r => r.Name).ToList(), RecipientKeyHeaders = sealedFor },
            manifest, payload == null ? null : [payload], keyHeader: fileKey);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        return upload.Content!;
    }

    /// <summary>
    /// Runs <paramref name="send"/> while <paramref name="silent"/>'s server gives none of its keys
    /// (<see cref="ContactKeysService.UnreachableForTests"/>).  With <paramref name="norHeldBy"/>, that sender's server
    /// holds none from before either: its contact of them is deleted first, and their keys file with it.
    /// </summary>
    private static async Task<T> WithNoKeysGivenByAsync<T>(OwnerSession silent, Func<Task<T>> send, OwnerSession? norHeldBy = null)
    {
        if (norHeldBy != null)
        {
            var deleted = await new V2ContactsClient(norHeldBy.Identity, norHeldBy.Factory)
                .DeleteAsync(ContactService.ToContactUniqueId(silent.Identity));
            Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent),
                $"precondition: {norHeldBy.Identity} has no keys file of {silent.Identity}'s");
        }

        ContactKeysService.UnreachableForTests = silent.Identity;
        try
        {
            return await send();
        }
        finally
        {
            ContactKeysService.UnreachableForTests = null;
        }
    }

    /// <summary>
    /// The key header of the one file on <paramref name="owner"/>'s drive, as it is stored: read from the table, as a read
    /// of the file would make a sealed one the server's own.
    /// </summary>
    private async Task<EncryptionType> StoredKeyHeaderTypeAsync(OwnerSession owner, TargetDrive drive)
    {
        var stored = (await Host.GetTenantScope(owner.Identity.DomainName).Resolve<TableDriveMainIndexCached>()
            .GetKeyHeadersByDriveIdAsync(drive.Alias)).Single();
        return OdinSystemSerializer.Deserialize<EncryptedKeyHeader>(stored.EncryptedKeyHeader)!.Type;
    }

    /// <summary>The live key <paramref name="owner"/>'s keys file of <paramref name="of"/> lists for the drive, asked afresh.</summary>
    private static async Task<StoredKey?> ListedKeyAsync(OwnerSession owner, OdinId of, Arranged a)
    {
        await SyncContactAsync(owner, of);
        return StoredKey.DriveKey(await KeysFileAsync(owner, of), a.Drive.Alias);
    }
}
