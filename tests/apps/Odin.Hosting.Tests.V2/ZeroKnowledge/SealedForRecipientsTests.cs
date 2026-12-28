#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Exceptions;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.UnifiedV2.Drive.Read;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;
using Odin.Services.Util;

using static Odin.Hosting.Tests.V2.ZeroKnowledge.ZkTestFiles;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// A file sent with its key sealed for its recipients by the sender's client (<see cref="TransitOptions.RecipientKeyHeaders"/>):
/// each of them gets their own key header as it came, a deposit on their drive, whatever kind the sender's drive and
/// theirs are.  A zero-knowledge drive's file reaches a recipient only so; one with no key header sealed for them is told
/// on the file (<see cref="ZkDriveFiles.AssertMayBeSent"/>; SealedForRecipientsTests.SomeRecipients.cs).
/// </summary>
/// <remarks>
/// Frodo sends from his drive of the model under test; Sam's drive is Server Share and Pippin's is Private.  All three
/// drives are the same target drive, as each identity's Chat drive is.  A test with a third recipient has Merry join
/// (<see cref="JoinAsync"/>).
/// </remarks>
[TestFixture]
public partial class SealedForRecipientsTests : V2Fixture
{
    private const string Content = "Frodo's, sealed for each of them";

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam, Identities.Pippin, Identities.Merry];

    [TestCase(DriveSharingModel.Private)]
    [TestCase(DriveSharingModel.SelectiveShare)]
    [TestCase(DriveSharingModel.Collaborative)]
    public async Task AFileReachesEachRecipientUnderTheKeySealedForThem(DriveSharingModel sendersModel)
    {
        var a = await ArrangeAsync(sendersModel);
        var uniqueId = Guid.NewGuid();
        var payload = SamplePayloadDefinitions.GetPayloadDefinition1();
        var fileKey = KeyHeader.NewRandom16();
        var sealedFor = SealFor(fileKey, a.Sam, a.Pippin);
        var sent = await UploadAsync(a, uniqueId, fileKey, sealedFor, payload, a.Sam, a.Pippin);

        // Each outbox item holds its own recipient's key header, and none the others'
        foreach (var recipient in new[] { a.Sam, a.Pippin })
        {
            var (state, _) = await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId, recipient.Owner.Identity);
            Assert.That(state.OriginalTransitOptions.RecipientKeyHeaders, Is.Null, "an item keeps no copy of them all");
            var theirs = state.TransferInstructionSet.SharedSecretEncryptedKeyHeader;
            Assert.That((theirs.Type, theirs.EncryptedAesKey), Is.EqualTo((EncryptionType.Sealed, sealedFor[recipient.Name].EncryptedAesKey)),
                $"{recipient.Name} is sent the one sealed for them, as it came");
        }

        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        // Sam's Server Share drive: written at once, and his server makes it its own file on his read
        Assert.That(await InboxCountAsync(a.Sam.Owner, a.Drive), Is.EqualTo(0), "written at once, not queued");
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));

        // Pippin's Private drive: stored sealed, and his browser opens it with the drive's write-only private key
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo(Content));
        var pippins = await HeaderByUniqueIdAsync(a.Pippin.Owner, uniqueId, a.Drive);

        // Its payload came along, still under the file key and the payload's own IV
        await AssertPayloadOpensAsync(a, a.Pippin, pippins.FileId, payload, fileKey);

        var history = await HistoryAsync(a, sent.FileId);
        Assert.That(new[] { a.Sam, a.Pippin }.Select(r => StatusOf(history, r)),
            Is.All.EqualTo((LatestTransferStatus.Delivered, false)), "the sender's file says how each send went");
    }

    [Test]
    public async Task ARecipientsReadReceiptReachesThePrivateDrivesFile()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var (sent, _) = await SendAsync(a, uniqueId, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var samsCopy = await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive);

        var receipt = await a.Sam.Owner.Drives.Writer.SendReadReceipt(a.Drive.Alias, [samsCopy.FileId]);
        Assert.That(receipt.StatusCode, Is.EqualTo(HttpStatusCode.OK), receipt.Error?.Content);
        await a.Sam.Owner.Sync.DrainOutboxAsync();

        var history = await HistoryAsync(a, sent.FileId);
        Assert.That(history.GetHistoryItem(a.Sam.Owner.Identity)?.ReadByRecipientTimestamp, Is.Not.Null,
            "a receipt needs no key: it lands on the sender's file as it arrives, as on any drive");
    }

    [Test]
    public async Task TheSendersUpdateReachesEachRecipientUnderANewKeyHeaderSealedForThem()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Sam, a.Pippin);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        // Sam's copy is his server's own once he reads it; Pippin's stays sealed
        await SamsContentAsync(a, uniqueId);

        var newKey = WithNewIv(fileKey);
        var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, newKey, a.Frodo.Lock(newKey)!, sent.NewVersionTag,
            drive: a.Drive, sealedFor: SealFor(newKey, a.Sam, a.Pippin));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo("updated"), "over the copy Sam's server made its own");
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo("updated"), "over the copy still sealed");

        // An update with a key header for someone it isn't sent to is refused before the stored file changes
        var before = (await HeaderByUniqueIdAsync(a.Frodo.Owner, uniqueId, a.Drive)).FileMetadata.VersionTag;
        var again = WithNewIv(newKey);
        var refused = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, again, a.Frodo.Lock(again)!, before,
            recipients: [a.Sam.Owner.Identity], drive: a.Drive, sealedFor: SealFor(again, a.Sam, a.Pippin));
        Assert.That(refused.ErrorCode(), Is.EqualTo(OdinClientErrorCode.InvalidKeyHeader), refused.Error?.Content);
        Assert.That((await HeaderByUniqueIdAsync(a.Frodo.Owner, uniqueId, a.Drive)).FileMetadata.VersionTag, Is.EqualTo(before));
    }

    /// <summary>
    /// A send still waiting in the outbox when the file gets a new key header would go out with the file as it is then,
    /// under the key header it was queued with, which doesn't open it (#2420).  On Frodo's Private drive his client seals
    /// the file's key for each recipient; on his Server Share drive his server does.
    /// </summary>
    [TestCase(DriveSharingModel.Private)]
    [TestCase(DriveSharingModel.Collaborative)]
    public async Task ASendStillWaitingWhenTheFileGetsANewKeyHeaderIsGivenUpAndNotSentUnderTheOldOne(DriveSharingModel sendersModel)
    {
        var a = await ArrangeAsync(sendersModel);
        var merry = await JoinAsync(a, Identities.Merry);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        Party[] all = [a.Sam, a.Pippin, merry];

        // Merry's server answers none of the tries, so her send waits in Frodo's outbox with the key header sealed for her,
        // under the first version's IV
        Host.PeerFaults.FailUntilCleared(from: a.Frodo.Name, to: merry.Name, "/upload");
        var sent = await UploadAsync(a, uniqueId, fileKey, SealedByFrodosClient(a, fileKey, all), null, all);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var (waiting, _) = await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId, merry.Owner.Identity);
        var hers = waiting.TransferInstructionSet.SharedSecretEncryptedKeyHeader;
        Assert.That((hers.Type, hers.Iv), Is.EqualTo((EncryptionType.Sealed, fileKey.Iv)), "precondition: Merry's send waits, sealed for her");
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content), "precondition: Sam has the first version");

        // The update, under a new IV, names Sam and Pippin alone
        var newKey = WithNewIv(fileKey);
        await SendUpdateAsync(a, sent.FileId, uniqueId, newKey, sent.NewVersionTag, "updated", a.Sam, a.Pippin);

        // Merry's server answers again
        Host.PeerFaults.Clear();
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo("updated"));
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo("updated"));
        var merrys = await merry.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        await AssertGivenUpForWantOfAKeyAsync(a, sent.FileId, merry, () => Assert.That(merrys.StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "the updated file never goes to Merry under the key header sealed for the version before it, which doesn't open it"));

        // Frodo's client sends the stored file to her again, as after any failed send
        var again = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2
        {
            Recipients = [merry.Name],
            RecipientKeyHeaders = SealedByFrodosClient(a, newKey, merry)
        });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), again.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), merry), Is.EqualTo(Delivered));
        Assert.That(await ContentOfServerSharesCopyAsync(a, merry, uniqueId), Is.EqualTo("updated"));
    }

    /// <summary>
    /// The same when the update names the waiting recipient with no key header sealed for them: the update isn't queued
    /// for them and the file says so at once, and the older send still waiting for them is given up too.
    /// </summary>
    [Test]
    public async Task ARecipientLeftOutOfAnUpdateIsNotSentItByAnOlderSendStillWaitingForThem()
    {
        // The first version is sealed for all three, and Merry's server answers none of the tries, so her send waits in
        // Frodo's outbox with the key header sealed for her, under that version's IV
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var merry = await JoinAsync(a, Identities.Merry);
        var uniqueId = Guid.NewGuid();
        Host.PeerFaults.FailUntilCleared(from: a.Frodo.Name, to: merry.Name, "/upload");
        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Sam, a.Pippin, merry);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await QueuedForAsync(a, sent.FileId), Is.EqualTo(new[] { merry.Name }), "precondition: only Merry's send still waits");
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content), "precondition: Sam has the first version");

        // The update, under a new IV, names all three and is sealed for Sam and Pippin alone
        var newKey = WithNewIv(fileKey);
        var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, newKey, a.Frodo.Lock(newKey)!, sent.NewVersionTag,
            recipients: [a.Sam.Owner.Identity, a.Pippin.Owner.Identity, merry.Owner.Identity], drive: a.Drive,
            sealedFor: SealFor(newKey, a.Sam, a.Pippin));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        Assert.That(update.Content!.RecipientStatus[merry.Name], Is.EqualTo(TransferStatus.EnqueuedFailed));
        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), merry), Is.EqualTo(NotQueuedForWantOfAKey), "said on the file at once, for Merry");

        // Merry's server answers again
        Host.PeerFaults.Clear();
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo("updated"));
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo("updated"));
        var merrys = await merry.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        await AssertGivenUpForWantOfAKeyAsync(a, sent.FileId, merry, () => Assert.That(merrys.StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "the updated file never goes to Merry under the key header sealed for the version before it, which doesn't open it"));
    }

    [Test]
    public async Task ASendStillWaitingIsGivenUpAtOnceThoughTheNewVersionAlsoAllowsNoDistribution()
    {
        // A file that doesn't allow distribution is tried again, in case it allows it later.  A key header from the version
        // before never opens the file again, so that is found first
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var merry = await JoinAsync(a, Identities.Merry);
        var uniqueId = Guid.NewGuid();
        Host.PeerFaults.FailUntilCleared(from: a.Frodo.Name, to: merry.Name, "/upload");
        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Sam, merry);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await QueuedForAsync(a, sent.FileId), Is.EqualTo(new[] { merry.Name }), "precondition: only Merry's send still waits");

        // The update, under a new IV, is sent to no one, and turns distribution off
        var newKey = WithNewIv(fileKey);
        var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, newKey, a.Frodo.Lock(newKey)!, sent.NewVersionTag, drive: a.Drive);
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        var stored = await a.Frodo.Owner.Drives.Reader.GetFileHeaderAsync(a.Drive.Alias, sent.FileId);
        Assert.That(stored.Content?.ServerMetadata.AllowDistribution, Is.False, "precondition: the file allows no distribution now");

        // Merry's server answers again
        Host.PeerFaults.Clear();
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        // Given up at once, not tried again and again
        var merrys = await merry.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        await AssertGivenUpForWantOfAKeyAsync(a, sent.FileId, merry, () => Assert.That(merrys.StatusCode, Is.EqualTo(HttpStatusCode.NotFound)));
    }

    /// <summary>
    /// Giving up is final, so it is never decided from a cached header: a node can still hold the header from before the
    /// update whose send it is about to make.  It reads the header again past its cache, and sends that one.
    /// </summary>
    [Test]
    public async Task ASendIsNotGivenUpForAKeyHeaderTheNodesCacheStillHoldsFromBeforeItsUpdate([Values] bool sentAgain)
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content), "precondition: Sam has the first version");
        var beforeTheUpdate = await HeaderRowAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId);

        // The update waits in the outbox under its own IV; with sentAgain it goes to no one, and the stored file is then
        // sent to Sam, which waits under that IV too
        var newKey = WithNewIv(fileKey);
        if (!sentAgain)
        {
            await SendUpdateAsync(a, sent.FileId, uniqueId, newKey, sent.NewVersionTag, "updated", a.Sam);
        }
        else
        {
            var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, newKey, a.Frodo.Lock(newKey), sent.NewVersionTag,
                recipients: [], drive: a.Drive);
            Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
            var again = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2
            {
                Recipients = [a.Sam.Name],
                RecipientKeyHeaders = SealFor(newKey, a.Sam)
            });
            Assert.That((again.StatusCode, again.Content?.RecipientStatus[a.Sam.Name]),
                Is.EqualTo((HttpStatusCode.OK, (TransferStatus?)TransferStatus.Enqueued)), again.Error?.Content);
        }

        // Frodo's node still reads the header as it was before the update
        await ServeStaleHeaderRowAsync(a.Frodo.Owner, beforeTheUpdate);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var sams = await ContentOrWhyItDoesNotOpenAsync(a.Sam, uniqueId, a.Drive);
        var history = await HistoryAsync(a, sent.FileId);
        Assert.Multiple(() =>
        {
            Assert.That(StatusOf(history, a.Sam), Is.EqualTo(Delivered), "sent, not given up for the header the cache held");
            Assert.That(sams, Is.EqualTo("updated"), "the file as it is stored, not as the cache held it");
        });
    }

    /// <summary>The whole file goes out as it is stored: a payload the update added too, which the cached header doesn't name.</summary>
    [Test]
    public async Task AnUpdatesNewPayloadIsSentThoughTheNodesCacheStillHoldsTheHeaderFromBeforeIt()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var beforeTheUpdate = await HeaderRowAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId);

        var newKey = WithNewIv(fileKey);
        var payload = SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1();
        payload.Iv = ByteArrayUtil.GetRndByteArray(16);
        var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, newKey, a.Frodo.Lock(newKey), sent.NewVersionTag,
            [a.Sam.Owner.Identity], a.Drive, SealFor(newKey, a.Sam), addPayload: payload);
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);

        await ServeStaleHeaderRowAsync(a.Frodo.Owner, beforeTheUpdate);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), a.Sam), Is.EqualTo(Delivered));
        var sams = await a.Sam.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        var read = await a.Sam.Owner.Drives.Reader.GetPayloadAsync(a.Drive.Alias, sams.Content!.FileId, payload.Key);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await read.Content!.ReadAsByteArrayAsync(), Is.EqualTo(payload.Content));
    }

    /// <summary>
    /// The other way round: the cache holds the very header a stale send was queued under, so by it nothing would look wrong.
    /// </summary>
    [Test]
    public async Task AStaleSendIsGivenUpThoughTheNodesCacheStillHoldsTheHeaderItWasQueuedUnder()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var merry = await JoinAsync(a, Identities.Merry);
        var uniqueId = Guid.NewGuid();
        Host.PeerFaults.FailUntilCleared(from: a.Frodo.Name, to: merry.Name, "/upload");
        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Sam, merry);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await QueuedForAsync(a, sent.FileId), Is.EqualTo(new[] { merry.Name }), "precondition: only Merry's send still waits");
        var beforeTheUpdate = await HeaderRowAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId);
        // To no one: recording another send would drop the drive's cached rows
        var newKey = WithNewIv(fileKey);
        var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, newKey, a.Frodo.Lock(newKey), sent.NewVersionTag,
            recipients: [], drive: a.Drive);
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);

        Host.PeerFaults.Clear();
        await ServeStaleHeaderRowAsync(a.Frodo.Owner, beforeTheUpdate);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var merrys = await merry.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        await AssertGivenUpForWantOfAKeyAsync(a, sent.FileId, merry, () => Assert.That(merrys.StatusCode, Is.EqualTo(HttpStatusCode.NotFound)));
    }

    /// <summary>
    /// The same for an update still waiting in the outbox when the file is updated again: it would go out with the file as
    /// it is then, under the key header of the update it was queued for.
    /// </summary>
    [TestCase(DriveSharingModel.Private)]
    [TestCase(DriveSharingModel.Collaborative)]
    public async Task AnUpdateStillWaitingWhenTheFileGetsANewerKeyHeaderIsGivenUpAndNotSentUnderItsOwn(DriveSharingModel sendersModel)
    {
        var a = await ArrangeAsync(sendersModel);
        var merry = await JoinAsync(a, Identities.Merry);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        Party[] all = [a.Sam, a.Pippin, merry];
        var sent = await UploadAsync(a, uniqueId, fileKey, SealedByFrodosClient(a, fileKey, all), null, all);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await ContentOfServerSharesCopyAsync(a, merry, uniqueId), Is.EqualTo(Content),
            "precondition: Merry has the first version");

        // Merry's server answers none of the tries of the second version, so her update waits in Frodo's outbox with the
        // key header sealed for her, under that version's IV
        Host.PeerFaults.FailUntilCleared(from: a.Frodo.Name, to: merry.Name, "/update");
        var secondKey = WithNewIv(fileKey);
        var second = await SendUpdateAsync(a, sent.FileId, uniqueId, secondKey, sent.NewVersionTag, "second", all);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await QueuedForAsync(a, sent.FileId), Is.EqualTo(new[] { merry.Name }), "precondition: only Merry's update still waits");
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo("second"), "precondition: Sam has the second version");

        // The third version, under another new IV, names Sam and Pippin alone
        await SendUpdateAsync(a, sent.FileId, uniqueId, WithNewIv(secondKey), second.NewVersionTag, "third", a.Sam, a.Pippin);

        // Merry's server answers again
        Host.PeerFaults.Clear();
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo("third"));
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo("third"));
        var merrys = await ContentOrWhyItDoesNotOpenAsync(merry, uniqueId, a.Drive);
        await AssertGivenUpForWantOfAKeyAsync(a, sent.FileId, merry, () => Assert.That(merrys, Is.EqualTo(Content),
            "the third version never goes to Merry under the key header sealed for the second, which doesn't open it: her copy is " +
            "left as it was"));
    }

    [Test]
    public async Task AnUnencryptedFileThatWaitedThroughAnUpdateIsSentAsItIsThen()
    {
        // It has no key to go stale
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var merry = await JoinAsync(a, Identities.Merry);
        var uniqueId = Guid.NewGuid();
        var writer = a.Frodo.Owner.Drives.Writer;
        var noPayloads = new UploadManifest { PayloadDescriptors = [] };

        Host.PeerFaults.FailUntilCleared(from: a.Frodo.Name, to: merry.Name, "/upload");
        var upload = await writer.CreateNewUnencryptedFile(a.Drive.Alias, SendableMetadata(uniqueId), noPayloads, [],
            new TransitOptions { Recipients = [a.Sam.Name, merry.Name] });
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await QueuedForAsync(a, upload.Content!.FileId), Is.EqualTo(new[] { merry.Name }), "precondition: only Merry's send still waits");

        // The update names Sam alone
        var metadata = Metadata(uniqueId, "updated", upload.Content.NewVersionTag);
        metadata.IsEncrypted = false;
        metadata.AllowDistribution = true;
        var update = await writer.UpdateFileByFileId(a.Drive.Alias, upload.Content.FileId, new FileUpdateInstructionSetV2
        {
            Locale = UpdateLocale.Local,
            TransferIv = ByteArrayUtil.GetRndByteArray(16),
            Manifest = noPayloads,
            Recipients = [a.Sam.Owner.Identity]
        }, metadata, []);
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);

        // Merry's server answers again
        Host.PeerFaults.Clear();
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var merrys = await merry.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That((merrys.StatusCode, merrys.Content?.FileMetadata.IsEncrypted, merrys.Content?.FileMetadata.AppData.Content),
            Is.EqualTo((HttpStatusCode.OK, (bool?)false, "updated")), merrys.Error?.Content);
        Assert.That(StatusOf(await HistoryAsync(a, upload.Content.FileId), merry), Is.EqualTo(Delivered));
    }

    /// <summary>
    /// Each letter of <paramref name="versions"/> is a version of one file, sent while Sam is offline: S with its key sealed
    /// for him, U with its key locked by the server, which waits in his inbox.
    /// </summary>
    [TestCase("US")]
    [TestCase("SUS")]
    [TestCase("SUUS")]
    [TestCase("USUSS")]
    [TestCase("SU")]
    public async Task AnOfflineRecipientEndsOnTheNewestVersionHoweverEachWasSent(string versions)
    {
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var sent = await UploadAsync(a, uniqueId, fileKey, versions[0] == 'S' ? SealFor(fileKey, a.Sam) : null, null, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var versionTag = sent.NewVersionTag;
        for (var i = 1; i < versions.Length; i++)
        {
            fileKey = WithNewIv(fileKey);
            var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, fileKey, null, versionTag, [a.Sam.Owner.Identity], a.Drive,
                versions[i] == 'S' ? SealFor(fileKey, a.Sam) : null, $"version {i}");
            Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
            versionTag = update.Content!.NewVersionTag;
            await a.Frodo.Owner.Sync.DrainOutboxAsync();
        }

        await a.Sam.Owner.Sync.ProcessInboxAsync(a.Drive);

        Assert.That(await InboxCountAsync(a.Sam.Owner, a.Drive), Is.EqualTo(0));
        var samsCopy = await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive);
        Assert.That((ContentAsOwner(a.Sam.Owner, samsCopy), samsCopy.FileMetadata.VersionTag),
            Is.EqualTo(($"version {versions.Length - 1}", versionTag)));
    }

    [Test]
    public async Task ASealedFileWaitsBehindWhatIsInTheInboxAndLandsWithItsPayload()
    {
        var a = await ArrangeAsync(DriveSharingModel.Collaborative, serverSendsUnsealed: true);
        // Another file, not sealed, so it waits
        await UploadAsync(a, Guid.NewGuid(), KeyHeader.NewRandom16(), null, null, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var uniqueId = Guid.NewGuid();
        var payload = SamplePayloadDefinitions.GetPayloadDefinition1();
        var fileKey = KeyHeader.NewRandom16();
        await UploadAsync(a, uniqueId, fileKey, SealFor(fileKey, a.Sam), payload, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await InboxCountAsync(a.Sam.Owner, a.Drive), Is.EqualTo(2), "queued behind the other file");
        await a.Sam.Owner.Sync.ProcessInboxAsync(a.Drive);

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));
        var samsCopy = await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive);
        await AssertPayloadOpensAsync(a, a.Sam, samsCopy.FileId, payload, fileKey);
    }

    [Test]
    public async Task ASealToAnotherKeyIsRefusedOnArrivalWhateverWaitsInTheInbox()
    {
        var a = await ArrangeAsync(DriveSharingModel.Collaborative, serverSendsUnsealed: true);
        await UploadAsync(a, Guid.NewGuid(), KeyHeader.NewRandom16(), null, null, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var fileKey = KeyHeader.NewRandom16();
        var sent = await UploadAsync(a, Guid.NewGuid(), fileKey,
            new Dictionary<string, EncryptedKeyHeader> { [a.Sam.Name] = EncryptedKeyHeader.SealedTo(fileKey, ZkBrowser.MakeKeyPair().PublicKeyJwk) },
            null, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), a.Sam).Status,
            Is.EqualTo(LatestTransferStatus.RecipientIdentityReturnedSealedToUnknownKey), "the sender is told");
        Assert.That(await InboxCountAsync(a.Sam.Owner, a.Drive), Is.EqualTo(1), "only the other file waits");
    }

    [Test]
    public async Task ASealedFileThatWaitedLandsThoughTheConnectionHasEnded()
    {
        var a = await ArrangeAsync(DriveSharingModel.Collaborative, serverSendsUnsealed: true);
        var notSealed = Guid.NewGuid();
        await UploadAsync(a, notSealed, KeyHeader.NewRandom16(), null, null, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var uniqueId = Guid.NewGuid();
        await SendAsync(a, uniqueId, a.Sam);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(a.Sam.Owner, a.Drive), Is.EqualTo(2));

        var disconnect = await a.Sam.Owner.Connections.DisconnectFrom(a.Frodo.Owner.Identity);
        Assert.That(disconnect.IsSuccessStatusCode, Is.True, disconnect.Error?.Content);
        // The one not sealed can't be opened without the connection's key, and is dropped
        ExpectErrorLogEvent("Processing Inbox -> Inbox InstructionType");
        await a.Sam.Owner.Sync.ProcessInboxAsync(a.Drive);

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));
    }

    [Test]
    public async Task TheSendersUpdateOfOneRecipientsCopyAloneGoesUnderTheKeyHeaderSealedForThem()
    {
        // The route that updates a file on a peer's drive, staged on the sender's transient drive.  Its own key header is
        // sealed too, so the server never sees the file key; to no one's key here, so only the one sealed for the
        // recipient can land
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Pippin);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var newKey = WithNewIv(fileKey);
        var metadata = SendableMetadata(uniqueId);
        metadata.AppData.Content = newKey.EncryptDataAes("updated".ToUtf8ByteArray()).ToBase64();
        metadata.IsEncrypted = true;
        var update = await a.Frodo.Owner.Drives.Writer.UpdatePeerFileByGlobalTransitId(a.Pippin.Owner.Identity, a.Drive.Alias,
            sent.GlobalTransitId!.Value, new FileUpdateInstructionSetV2
            {
                TransferIv = ByteArrayUtil.GetRndByteArray(16),
                Manifest = new UploadManifest { PayloadDescriptors = [] },
                RecipientKeyHeaders = SealFor(newKey, a.Pippin)
            }, metadata, [], EncryptedKeyHeader.SealedTo(newKey, ZkBrowser.MakeKeyPair().PublicKeyJwk));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo("updated"));
    }

    [Test]
    public async Task TheSendersDeleteReachesEachRecipient()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var (sent, _) = await SendAsync(a, uniqueId, a.Sam, a.Pippin);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var samsCopy = await HeaderByUniqueIdAsync(a.Sam.Owner, uniqueId, a.Drive);
        var pippinsCopy = await HeaderByUniqueIdAsync(a.Pippin.Owner, uniqueId, a.Drive);

        var delete = await a.Frodo.Owner.Drives.Writer.SoftDeleteFile(a.Drive.Alias, sent.FileId, [a.Sam.Name, a.Pippin.Name]);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That((await a.Sam.Owner.Drives.Reader.GetFileHeaderAsync(a.Drive.Alias, samsCopy.FileId)).Content?.FileState,
            Is.EqualTo(FileState.Deleted), "Sam's copy, as it arrives");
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

        var sent = await UploadAsync(a, uniqueId, fileKey, sealedFor, null, a.Sam, a.Pippin);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content), "the recipient whose key header fits gets the file");
        var pippins = await a.Pippin.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(pippins.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "refused, not stored where nobody can open it");

        var history = await HistoryAsync(a, sent.FileId);
        Assert.That(StatusOf(history, a.Sam), Is.EqualTo((LatestTransferStatus.Delivered, false)));
        Assert.That(StatusOf(history, a.Pippin), Is.EqualTo((LatestTransferStatus.RecipientIdentityReturnedSealedToUnknownKey, false)),
            "given up on, with why");

        // Frodo's client fetches Pippin's key again, seals the same file key to it and sends the stored file to him alone
        var again = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2
        {
            Recipients = [a.Pippin.Name],
            RecipientKeyHeaders = SealFor(fileKey, a.Pippin)
        });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), again.Error?.Content);
        Assert.That(again.Content!.RecipientStatus, Is.EqualTo(new Dictionary<string, TransferStatus> { [a.Pippin.Name] = TransferStatus.Enqueued }));

        history = await HistoryAsync(a, sent.FileId);
        Assert.That(StatusOf(history, a.Pippin).InOutbox, Is.True, "pending again, on the same row");
        Assert.That(StatusOf(history, a.Sam), Is.EqualTo((LatestTransferStatus.Delivered, false)), "the recipient who has it is left alone");

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), a.Pippin), Is.EqualTo((LatestTransferStatus.Delivered, false)));
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo(Content));
    }

    [Test]
    public async Task AStoredFileOnAServerShareDriveIsSentWithItsKeyLockedByTheServer()
    {
        // With no key headers sealed for the recipients, as its upload sends it; here to someone it was not sent to before
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var uniqueId = Guid.NewGuid();
        var stored = await UploadAsync(a, uniqueId, KeyHeader.NewRandom16(), null, null);

        // Not by an app that may read and write the drive but may not send to peers
        var app = await AppSession.SetupAsync(a.Frodo.Owner, a.Drive, DrivePermission.ReadWrite);
        var withoutTransit = await app.Drives.Writer.SendFile(a.Drive.Alias, stored.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });
        Assert.That(withoutTransit.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), withoutTransit.Error?.Content);

        var send = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, stored.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });
        Assert.That(send.StatusCode, Is.EqualTo(HttpStatusCode.OK), send.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        await a.Sam.Owner.Sync.ProcessInboxAsync(a.Drive);

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));
    }

    [Test]
    public async Task SendingAStoredFileAsksWhatItsUploadIsAsked()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var fileKey = KeyHeader.NewRandom16();
        var uniqueId = Guid.NewGuid();
        var stored = await UploadAsync(a, uniqueId, fileKey, null, null);
        var writer = a.Frodo.Owner.Drives.Writer;

        // With no key header sealed for him it is not refused, and not sent: the file says so (SomeRecipients.cs)
        var notSealed = await writer.SendFile(a.Drive.Alias, stored.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });
        Assert.That((notSealed.StatusCode, notSealed.Content?.RecipientStatus[a.Sam.Name]),
            Is.EqualTo((HttpStatusCode.OK, (TransferStatus?)TransferStatus.EnqueuedFailed)), notSealed.Error?.Content);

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

        // A file stored before every upload got a global transit id, by which a recipient knows what it is sent
        var old = await UploadAsync(a, Guid.NewGuid(), fileKey, null, null);
        await DropGlobalTransitIdAsync(a.Frodo.Owner, a.Drive, old.FileId);
        var noGlobalTransitId = await writer.SendFile(a.Drive.Alias, old.FileId, new SendFileRequestV2
        {
            Recipients = [a.Sam.Name],
            RecipientKeyHeaders = SealFor(fileKey, a.Sam)
        });
        Assert.That(noGlobalTransitId.ErrorCode(), Is.EqualTo(OdinClientErrorCode.InvalidFile), noGlobalTransitId.Error?.Content);

        var toSam = new SendFileRequestV2 { Recipients = [a.Sam.Name], RecipientKeyHeaders = SealFor(fileKey, a.Sam) };

        // A file that doesn't allow distribution
        var keptId = Guid.NewGuid();
        var (kept, _, _, _) = await writer.CreateEncryptedFile(a.Drive.Alias, Metadata(keptId, Content), new TransitOptions(),
            keyHeader: fileKey, lockedKeyHeader: a.Frodo.Lock(fileKey));
        Assert.That(kept.StatusCode, Is.EqualTo(HttpStatusCode.OK), kept.Error?.Content);
        var notToBeSent = await writer.SendFile(a.Drive.Alias, kept.Content!.FileId, toSam);
        Assert.That(notToBeSent.ErrorCode(), Is.EqualTo(OdinClientErrorCode.InvalidFile), notToBeSent.Error?.Content);

        // A deleted file, and one on the transient drive, which the write that stages it sends
        var delete = await writer.SoftDeleteFile(a.Drive.Alias, kept.Content.FileId);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        var deleted = await writer.SendFile(a.Drive.Alias, kept.Content.FileId, toSam);
        Assert.That(deleted.ErrorCode(), Is.EqualTo(OdinClientErrorCode.FileNotFound), deleted.Error?.Content);
        var staged = await writer.SendFile(SystemDriveConstants.TransientTempDrive.Alias, Guid.NewGuid(), toSam);
        Assert.That(staged.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), staged.Error?.Content);

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        var sams = await a.Sam.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(sams.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was sent");
    }

    public enum Wrong
    {
        SomeoneWhoIsNotARecipient,
        SomeoneElseBesideARecipientNamedTwice,
        ARecipientNamedTwice,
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
        Party[] recipients = [a.Sam, a.Pippin];
        switch (wrong)
        {
            case Wrong.SomeoneWhoIsNotARecipient:
                sealedFor[Identities.Merry] = sealedFor[a.Pippin.Name];
                break;
            case Wrong.SomeoneElseBesideARecipientNamedTwice:
                // As many key headers as recipients, and one for each of them
                recipients = [a.Sam, a.Sam];
                sealedFor = SealFor(fileKey, a.Sam);
                sealedFor[Identities.Merry] = sealedFor[a.Sam.Name];
                break;
            case Wrong.ARecipientNamedTwice:
                recipients = [a.Sam, a.Sam];
                sealedFor = SealFor(fileKey, a.Sam);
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

        // The upload client throws on any 400 rather than returning it
        var e = Assert.ThrowsAsync<Exception>(() => UploadAsync(a, uniqueId, fileKey, sealedFor, null, recipients));

        // A recipient named twice is refused by the send's own recipient check (PeerOutgoingTransferService.AssertValidRecipients)
        var namedTwice = wrong is Wrong.ARecipientNamedTwice or Wrong.SomeoneElseBesideARecipientNamedTwice;
        Assert.That(e?.Message, Does.EndWith((namedTwice ? OdinClientErrorCode.ArgumentError : OdinClientErrorCode.InvalidKeyHeader).ToString()));
        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");
    }

    [Test]
    public async Task AFilesOwnKeyHeaderWithNoIvIsRefusedWithItsSealedKeyHeaders()
    {
        // Staged on the transient drive, where a sealed key header's shape isn't checked: the rule compares IVs
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var fileKey = KeyHeader.NewRandom16();
        var own = EncryptedKeyHeader.SealedTo(fileKey, a.Sam.PublicKeyJwk);
        own.Iv = null;

        var e = Assert.ThrowsAsync<Exception>(() => StageAndSendAsync(a, Guid.NewGuid(), fileKey, SealFor(fileKey, a.Sam), own, a.Sam));

        Assert.That(e?.Message, Does.EndWith(nameof(OdinClientErrorCode.InvalidKeyHeader)));
    }

    [Test]
    public async Task AnUnencryptedFileHasNoKeyToSealForItsRecipients()
    {
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var metadata = SendableMetadata(Guid.NewGuid());

        var upload = await a.Frodo.Owner.Drives.Writer.CreateNewUnencryptedFile(a.Drive.Alias, metadata, null, [],
            new TransitOptions { Recipients = [a.Sam.Name], RecipientKeyHeaders = SealFor(KeyHeader.NewRandom16(), a.Sam) });

        Assert.That(upload.ErrorCode(), Is.EqualTo(OdinClientErrorCode.InvalidKeyHeader), upload.Error?.Content);
        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(metadata.AppData.UniqueId!.Value, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");
    }

    [Test]
    public async Task ACallerWithoutTheServerShareDrivesKeyCannotSendFromItEither()
    {
        // It may write there but not read, so it deposits; sending takes the drive's key, on every kind of drive, and is
        // refused before the deposit is stored
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var app = await AppSession.SetupAsync(a.Frodo.Owner, a.Drive, DrivePermission.Write,
            permissionKeys: [Odin.Services.Authorization.Permissions.PermissionKeys.UseTransitWrite]);
        var fileKey = KeyHeader.NewRandom16();
        var uniqueId = Guid.NewGuid();

        var upload = await UploadAsAsync(app, a, uniqueId, fileKey,
            new TransitOptions { Recipients = [a.Sam.Name], RecipientKeyHeaders = SealFor(fileKey, a.Sam) });

        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), upload.Error?.Content);
        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");

        // The control: the same deposit, sent to no one, lands
        var deposit = await UploadAsAsync(app, a, uniqueId, fileKey, new TransitOptions());
        Assert.That(deposit.StatusCode, Is.EqualTo(HttpStatusCode.OK), deposit.Error?.Content);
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

        var upload = await UploadAsAsync(app, a, uniqueId, fileKey,
            new TransitOptions { Recipients = [a.Sam.Name], RecipientKeyHeaders = SealFor(fileKey, a.Sam) });

        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), upload.Error?.Content);
        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");

        // The control: the same deposit, sent to no one, lands, so the refusal was the send's
        var deposit = await UploadAsAsync(app, a, uniqueId, fileKey, new TransitOptions());
        Assert.That(deposit.StatusCode, Is.EqualTo(HttpStatusCode.OK), deposit.Error?.Content);

        // A device handed the app's zero-knowledge key at sign-in, as chat-kmp's is, locks the file with the drive's key and sends
        var (device, _) = await ZkAppSteps.SignInAsync(a.Frodo.Owner, app.AppId, a.Frodo.ZkMasterKey!);
        var sentId = Guid.NewGuid();
        var (sent, _, _, _) = await device.Drives.Writer.CreateEncryptedFile(a.Drive.Alias, SendableMetadata(sentId),
            new TransitOptions { Recipients = [a.Sam.Name], RecipientKeyHeaders = SealFor(fileKey, a.Sam) },
            keyHeader: fileKey, lockedKeyHeader: a.Frodo.Lock(fileKey));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.OK), sent.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await SamsContentAsync(a, sentId), Is.EqualTo(Content));
    }

    [Test]
    public async Task VersionOneOfTheApiTakesNoKeyHeadersSealedForRecipients()
    {
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var upload = await a.Frodo.Owner.V1.Drive.UploadNewMetadata(a.Drive, SendableMetadata(Guid.NewGuid()),
            new TransitOptions { Recipients = [a.Sam.Name], RecipientKeyHeaders = SealFor(KeyHeader.NewRandom16(), a.Sam) });

        Assert.That(upload.ErrorCode(), Is.EqualTo(OdinClientErrorCode.InvalidKeyHeader), upload.Error?.Content);

        // Nor does its update
        var stored = await UploadAsync(a, Guid.NewGuid(), KeyHeader.NewRandom16(), null, null);
        var update = await a.Frodo.Owner.V1.Drive.UpdateFile(new FileUpdateInstructionSet
        {
            TransferIv = ByteArrayUtil.GetRndByteArray(16),
            File = new FileIdentifier { FileId = stored.FileId, TargetDrive = a.Drive },
            Locale = UpdateLocale.Local,
            Recipients = [a.Sam.Owner.Identity],
            Manifest = new UploadManifest { PayloadDescriptors = [] },
            RecipientKeyHeaders = SealFor(KeyHeader.NewRandom16(), a.Sam)
        }, SendableMetadata(Guid.NewGuid()), []);
        Assert.That(update.ErrorCode(), Is.EqualTo(OdinClientErrorCode.InvalidKeyHeader), update.Error?.Content);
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
    /// <param name="serverSendsUnsealed">
    /// A file Frodo's client didn't seal isn't sealed by his server either (<see cref="PeerFlow.SendUnsealedTo"/>), and
    /// waits in Sam's inbox
    /// </param>
    private async Task<Arranged> ArrangeAsync(DriveSharingModel sendersModel, bool serverSendsUnsealed = false)
    {
        var drive = TargetDrive.NewTargetDrive();
        var frodo = await PartyAsync(Identities.Frodo, drive, sendersModel);
        var sam = await PartyAsync(Identities.Sam, drive, DriveSharingModel.Collaborative);
        var pippin = await PartyAsync(Identities.Pippin, drive, DriveSharingModel.Private);
        await PeerFlow.ConnectAsync(frodo.Owner, sam.Owner, drive, DrivePermission.Write, DrivePermission.Write);
        await PeerFlow.ConnectAsync(frodo.Owner, pippin.Owner, drive, DrivePermission.Write, DrivePermission.Write);
        if (serverSendsUnsealed)
        {
            PeerFlow.SendUnsealedTo(drive);
        }

        return new Arranged(drive, frodo, sam, pippin);
    }

    /// <summary>
    /// <paramref name="identity"/> with the same target drive, a Server Share one, connected with Frodo as Sam is: a
    /// recipient more.
    /// </summary>
    private async Task<Party> JoinAsync(Arranged a, string identity)
    {
        var party = await PartyAsync(identity, a.Drive, DriveSharingModel.Collaborative);
        await PeerFlow.ConnectAsync(a.Frodo.Owner, party.Owner, a.Drive, DrivePermission.Write, DrivePermission.Write);
        return party;
    }

    /// <summary>
    /// Frodo's outbox gave up what it held of <paramref name="fileId"/> for <paramref name="recipient"/> for want of a key:
    /// the file says so, a failed send to make again, and nothing of the file is left in his outbox.  With
    /// <paramref name="theirCopyIsUntouched"/>, the test's own check of what the recipient holds, so that a failure prints all three.
    /// </summary>
    private async Task AssertGivenUpForWantOfAKeyAsync(Arranged a, Guid fileId, Party recipient, Action theirCopyIsUntouched)
    {
        var history = await HistoryAsync(a, fileId);
        var stillQueuedFor = await QueuedForAsync(a, fileId);
        Assert.Multiple(() =>
        {
            Assert.That(StatusOf(history, recipient), Is.EqualTo(NotQueuedForWantOfAKey),
                $"a failed send: the file's key, as it is now, is not sealed for {recipient.Name}, and the stored file is to be sent to them again");
            theirCopyIsUntouched();
            Assert.That(stillQueuedFor, Is.Empty, "it has left the outbox");
        });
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
        var (_, keys) = await ZkOwnerSteps.CreateZeroKnowledgeDriveAsync(owner, zkMasterKey, model, name: $"{identity}'s", drive: drive);
        return new Party(owner, keys, keys.WriteOnlyPublicKeyJwk, zkMasterKey);
    }

    /// <summary><paramref name="fileKey"/> sealed to the drive of each of <paramref name="recipients"/>, by their domain name.</summary>
    private static Dictionary<string, EncryptedKeyHeader> SealFor(KeyHeader fileKey, params Party[] recipients) =>
        recipients.ToDictionary(r => r.Name, r => EncryptedKeyHeader.SealedTo(fileKey, r.PublicKeyJwk));

    /// <summary>
    /// <paramref name="fileKey"/> sealed for each of <paramref name="recipients"/> by Frodo's client, when his drive is zero
    /// knowledge: its file is sent only so.  Null on his Server Share drive, where his server seals it for them.
    /// </summary>
    private static Dictionary<string, EncryptedKeyHeader>? SealedByFrodosClient(Arranged a, KeyHeader fileKey, params Party[] recipients) =>
        a.Frodo.Keys == null ? null : SealFor(fileKey, recipients);

    /// <summary>
    /// Frodo's update of his file, with <paramref name="content"/> under <paramref name="fileKey"/>, sent to
    /// <paramref name="recipients"/> with its key sealed for each (<see cref="SealedByFrodosClient"/>); the outbox isn't drained.
    /// </summary>
    private static async Task<UpdateFileResult> SendUpdateAsync(Arranged a, Guid fileId, Guid uniqueId, KeyHeader fileKey, Guid versionTag,
        string content, params Party[] recipients)
    {
        var update = await UpdateAsync(a.Frodo.Owner, fileId, uniqueId, fileKey, a.Frodo.Lock(fileKey), versionTag,
            recipients.Select(r => r.Owner.Identity).ToList(), a.Drive, SealedByFrodosClient(a, fileKey, recipients), content);
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        Assert.That(update.Content!.RecipientStatus, Is.EquivalentTo(recipients.ToDictionary(r => r.Name, _ => TransferStatus.Enqueued)));
        return update.Content;
    }

    /// <summary>A file's metadata, with <see cref="Content"/>, that may be sent.</summary>
    private static UploadFileMetadata SendableMetadata(Guid uniqueId)
    {
        var metadata = Metadata(uniqueId, Content);
        metadata.AllowDistribution = true;
        return metadata;
    }

    /// <summary>
    /// Frodo's new file on his drive, sent to <paramref name="recipients"/> with its key sealed for each; the outbox isn't
    /// drained.
    /// </summary>
    private static async Task<(CreateFileResult File, KeyHeader FileKey)> SendAsync(Arranged a, Guid uniqueId, params Party[] recipients)
    {
        var fileKey = KeyHeader.NewRandom16();
        return (await UploadAsync(a, uniqueId, fileKey, SealFor(fileKey, recipients), null, recipients), fileKey);
    }

    private static async Task<CreateFileResult> UploadAsync(Arranged a, Guid uniqueId, KeyHeader fileKey,
        Dictionary<string, EncryptedKeyHeader>? sealedFor, TestPayloadDefinition? payload, params Party[] recipients)
    {
        UploadManifest? manifest = null;
        if (payload != null)
        {
            payload.Iv = ByteArrayUtil.GetRndByteArray(16);
            manifest = new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] };
        }

        var (upload, _, _, _) = await a.Frodo.Owner.Drives.Writer.CreateEncryptedFile(a.Drive.Alias, SendableMetadata(uniqueId),
            new TransitOptions { Recipients = recipients.Select(r => r.Name).ToList(), RecipientKeyHeaders = sealedFor },
            manifest, payload == null ? null : [payload], keyHeader: fileKey, lockedKeyHeader: a.Frodo.Lock(fileKey));
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        return upload.Content!;
    }

    /// <summary>The payload of <paramref name="reader"/>'s copy is the one sent, under the file key and its own IV.</summary>
    private static async Task AssertPayloadOpensAsync(Arranged a, Party reader, Guid fileId, TestPayloadDefinition payload, KeyHeader fileKey)
    {
        var bytes = await reader.Owner.Drives.Reader.GetPayloadAsync(a.Drive.Alias, fileId, payload.Key);
        Assert.That(bytes.StatusCode, Is.EqualTo(HttpStatusCode.OK), bytes.Error?.Content);
        Assert.That(AesCbc.Decrypt(await bytes.Content!.ReadAsByteArrayAsync(), fileKey.AesKey, payload.Iv), Is.EqualTo(payload.Content));
    }

    /// <summary>The content of Sam's copy, which his server makes its own file on this read.</summary>
    private static Task<string> SamsContentAsync(Arranged a, Guid uniqueId) => ContentOfServerSharesCopyAsync(a, a.Sam, uniqueId);

    /// <summary>The content of <paramref name="reader"/>'s copy on their Server Share drive, which their server makes its own file on this read.</summary>
    private static async Task<string> ContentOfServerSharesCopyAsync(Arranged a, Party reader, Guid uniqueId) =>
        ContentAsOwner(reader.Owner, await HeaderByUniqueIdAsync(reader.Owner, uniqueId, a.Drive));

    /// <summary>
    /// The content of <paramref name="reader"/>'s copy on their Server Share drive as their client opens it, or that it
    /// doesn't open, for an assertion to print.
    /// </summary>
    private static async Task<string> ContentOrWhyItDoesNotOpenAsync(Party reader, Guid uniqueId, TargetDrive drive)
    {
        var header = await HeaderByUniqueIdAsync(reader.Owner, uniqueId, drive);
        try
        {
            return ContentAsOwner(reader.Owner, header);
        }
        catch (CryptographicException e)
        {
            return $"(doesn't open: {e.Message})";
        }
    }

    /// <summary>The content of Pippin's copy, still sealed, as his browser opens it with the drive's write-only private key.</summary>
    private static async Task<string> PippinsContentAsync(Arranged a, Guid uniqueId) =>
        ZkBrowser.OpenDeposit(await HeaderByUniqueIdAsync(a.Pippin.Owner, uniqueId, a.Drive), a.Pippin.Keys!.WriteOnlyPrivateKey)
            .ToStringFromUtf8Bytes();

    private static async Task<FileTransferHistoryResponseV2> HistoryAsync(Arranged a, Guid fileId)
    {
        var history = await a.Frodo.Owner.Drives.Reader.GetTransferHistoryAsync(a.Drive.Alias, fileId);
        Assert.That(history.StatusCode, Is.EqualTo(HttpStatusCode.OK), history.Error?.Content);
        return history.Content!;
    }

    /// <summary>How Frodo's send to <paramref name="recipient"/> stands in <paramref name="history"/>.</summary>
    private static (LatestTransferStatus? Status, bool? InOutbox) StatusOf(FileTransferHistoryResponseV2 history, Party recipient)
    {
        var item = history.GetHistoryItem(recipient.Owner.Identity);
        return (item?.LatestTransferStatus, item?.IsInOutbox);
    }
}
