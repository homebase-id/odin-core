#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Exceptions;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.UnifiedV2.Drive.Read;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Incoming.Drive.Transfer.FileUpdate;
using Odin.Services.Peer.Outgoing.Drive;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Util;

using static Odin.Hosting.Tests.V2.ZeroKnowledge.ZkTestFiles;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// A send with key headers sealed for some of its recipients, or for none (#2417).  A recipient who has one is sent it as
/// it came.  For one who has none the sender's server seals the file's key itself where it can, on a Server Share drive;
/// where it can't, on a zero-knowledge drive, the file isn't queued for them and its transfer history says so
/// (<see cref="LatestTransferStatus.RecipientKeysUnavailable"/>), for the client to send it to them again with one.
/// </summary>
public partial class SealedForRecipientsTests
{
    private static readonly (LatestTransferStatus?, bool?) Delivered = (LatestTransferStatus.Delivered, false);
    private static readonly (LatestTransferStatus?, bool?) NotQueuedForWantOfAKey = (LatestTransferStatus.RecipientKeysUnavailable, false);

    [Test]
    public async Task FromAPrivateDriveAFileReachesThoseItIsSealedForAndIsSentLaterToTheOneItWasNot()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var merry = await JoinAsync(a, Identities.Merry);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();

        var sent = await UploadAsync(a, uniqueId, fileKey, SealFor(fileKey, a.Sam, a.Pippin), null, a.Sam, a.Pippin, merry);

        Assert.That(sent.RecipientStatus, Is.EquivalentTo(new Dictionary<string, TransferStatus>
        {
            [a.Sam.Name] = TransferStatus.Enqueued, [a.Pippin.Name] = TransferStatus.Enqueued, [merry.Name] = TransferStatus.EnqueuedFailed
        }), "the answer says who it was not queued for");
        Assert.That(await QueuedForAsync(a, sent.FileId), Is.EquivalentTo(new[] { a.Sam.Name, a.Pippin.Name }));
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo(Content));
        Assert.That((await merry.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias)).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound), "nothing went to Merry");
        Assert.That((await HeaderByUniqueIdAsync(a.Frodo.Owner, uniqueId, a.Drive)).FileId, Is.EqualTo(sent.FileId), "the file is stored");

        var history = await HistoryAsync(a, sent.FileId);
        Assert.That(StatusesOf(history, a.Sam, a.Pippin), Is.All.EqualTo(Delivered));
        Assert.That(StatusOf(history, merry), Is.EqualTo(NotQueuedForWantOfAKey), "said on the file, for Merry");

        // Later Frodo's client has Merry's key, seals the same file key to it and sends the stored file to her alone
        var again = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2
        {
            Recipients = [merry.Name],
            RecipientKeyHeaders = SealFor(fileKey, merry)
        });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), again.Error?.Content);
        Assert.That(again.Content!.RecipientStatus, Is.EqualTo(new Dictionary<string, TransferStatus> { [merry.Name] = TransferStatus.Enqueued }));
        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), merry).InOutbox, Is.True, "pending again, on the same row");

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(StatusesOf(await HistoryAsync(a, sent.FileId), a.Sam, a.Pippin, merry), Is.All.EqualTo(Delivered),
            "the outcome replaces what the file said for Merry");
        Assert.That(await ContentOfServerSharesCopyAsync(a, merry, uniqueId), Is.EqualTo(Content));
    }

    [Test]
    public async Task FromAPrivateDriveAFileWithNoSealsIsStoredAndSaysSoForEveryRecipient([Values] bool anEmptyMap)
    {
        // No map and an empty one mean the same
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();

        var sent = await UploadAsync(a, uniqueId, fileKey, anEmptyMap ? new Dictionary<string, EncryptedKeyHeader>() : null, null, a.Sam, a.Pippin);

        Assert.That(sent.RecipientStatus, Is.EquivalentTo(new Dictionary<string, TransferStatus>
        {
            [a.Sam.Name] = TransferStatus.EnqueuedFailed, [a.Pippin.Name] = TransferStatus.EnqueuedFailed
        }));
        Assert.That(await QueuedForAsync(a, sent.FileId), Is.Empty, "nothing is queued");
        Assert.That((await HeaderByUniqueIdAsync(a.Frodo.Owner, uniqueId, a.Drive)).FileId, Is.EqualTo(sent.FileId), "the file is stored");
        Assert.That(StatusesOf(await HistoryAsync(a, sent.FileId), a.Sam, a.Pippin), Is.All.EqualTo(NotQueuedForWantOfAKey));

        // Sent again with none, it says the same again
        var again = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });
        Assert.That((again.StatusCode, again.Content?.RecipientStatus[a.Sam.Name]),
            Is.EqualTo((HttpStatusCode.OK, (TransferStatus?)TransferStatus.EnqueuedFailed)), again.Error?.Content);
        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), a.Sam), Is.EqualTo(NotQueuedForWantOfAKey));

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That((await a.Sam.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias)).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound), "nothing was sent");
    }

    [Test]
    public async Task FromAServerShareDriveARecipientWithoutASealIsSentOneSealedByTheSendersServer()
    {
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var sealedFor = SealFor(fileKey, a.Sam);

        var sent = await UploadAsync(a, uniqueId, fileKey, sealedFor, null, a.Sam, a.Pippin);

        Assert.That(sent.RecipientStatus.Values, Is.All.EqualTo(TransferStatus.Enqueued));
        AssertSamsIsTheClientsAndPippinsTheServers(a, sealedFor, fileKey,
            (await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId, a.Sam.Owner.Identity)).State.TransferInstructionSet
            .SharedSecretEncryptedKeyHeader,
            (await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId, a.Pippin.Owner.Identity)).State.TransferInstructionSet
            .SharedSecretEncryptedKeyHeader);

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo(Content));
        Assert.That(StatusesOf(await HistoryAsync(a, sent.FileId), a.Sam, a.Pippin), Is.All.EqualTo(Delivered));
    }

    [Test]
    public async Task AnUpdateFromAPrivateDriveReachesThoseItIsSealedForAndIsSentLaterToTheOneItWasNot()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var merry = await JoinAsync(a, Identities.Merry);
        var uniqueId = Guid.NewGuid();
        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Sam, a.Pippin, merry);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), merry), Is.EqualTo(Delivered), "precondition: all three have the file");

        var newKey = WithNewIv(fileKey);
        var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, newKey, a.Frodo.Lock(newKey)!, sent.NewVersionTag,
            recipients: [a.Sam.Owner.Identity, a.Pippin.Owner.Identity, merry.Owner.Identity], drive: a.Drive,
            sealedFor: SealFor(newKey, a.Sam, a.Pippin));

        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        Assert.That(update.Content!.RecipientStatus, Is.EquivalentTo(new Dictionary<string, TransferStatus>
        {
            [a.Sam.Name] = TransferStatus.Enqueued, [a.Pippin.Name] = TransferStatus.Enqueued, [merry.Name] = TransferStatus.EnqueuedFailed
        }));
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo("updated"));
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo("updated"));
        Assert.That(await ContentOfServerSharesCopyAsync(a, merry, uniqueId), Is.EqualTo(Content), "Merry keeps the version she has");
        var history = await HistoryAsync(a, sent.FileId);
        Assert.That(StatusesOf(history, a.Sam, a.Pippin), Is.All.EqualTo(Delivered));
        Assert.That(StatusOf(history, merry), Is.EqualTo(NotQueuedForWantOfAKey), "said on the file, for Merry");

        // The stored file, as updated, sent to Merry with its key sealed for her
        var again = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, sent.FileId, new SendFileRequestV2
        {
            Recipients = [merry.Name],
            RecipientKeyHeaders = SealFor(newKey, merry)
        });
        Assert.That((again.StatusCode, again.Content?.RecipientStatus[merry.Name]),
            Is.EqualTo((HttpStatusCode.OK, (TransferStatus?)TransferStatus.Enqueued)), again.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), merry), Is.EqualTo(Delivered));
        Assert.That(await ContentOfServerSharesCopyAsync(a, merry, uniqueId), Is.EqualTo("updated"));
    }

    [Test]
    public async Task ARecipientLeftOutOfAnUpdateIsNotSentItByAnOlderSendStillWaitingForThem()
    {
        // The first version is sealed for all three, and Merry's server answers none of the tries, so her send waits in
        // Frodo's outbox with the key header sealed for her, under that version's IV
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var merry = await JoinAsync(a, Identities.Merry);
        var uniqueId = Guid.NewGuid();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Host.PeerFaults.FailNext(from: a.Frodo.Name, to: merry.Name, "/upload");
        }

        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Sam, a.Pippin, merry);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await QueuedForAsync(a, sent.FileId), Is.EqualTo(new[] { merry.Name }), "precondition: only Merry's send still waits");
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content), "precondition: Sam has the first version");

        // The update, under a new IV, is sealed for Sam and Pippin alone
        var newKey = WithNewIv(fileKey);
        var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, newKey, a.Frodo.Lock(newKey)!, sent.NewVersionTag,
            recipients: [a.Sam.Owner.Identity, a.Pippin.Owner.Identity, merry.Owner.Identity], drive: a.Drive,
            sealedFor: SealFor(newKey, a.Sam, a.Pippin));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        Assert.That(update.Content!.RecipientStatus[merry.Name], Is.EqualTo(TransferStatus.EnqueuedFailed));

        // Merry's server answers again
        Host.PeerFaults.Clear();
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo("updated"));
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo("updated"));
        var merrys = await merry.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(merrys.StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "the updated file never goes to Merry under the key header sealed for the version before it, which doesn't open it");
        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), merry), Is.EqualTo(NotQueuedForWantOfAKey), "still said on the file, for Merry");
        Assert.That(await QueuedForAsync(a, sent.FileId), Is.Empty);
    }

    [Test]
    public async Task AnUpdateFromAPrivateDriveWithNoSealsIsStoredAndSaysSoForEveryRecipient()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Sam, a.Pippin);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var newKey = WithNewIv(fileKey);
        var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, newKey, a.Frodo.Lock(newKey)!, sent.NewVersionTag,
            recipients: [a.Sam.Owner.Identity, a.Pippin.Owner.Identity], drive: a.Drive);

        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        Assert.That(update.Content!.RecipientStatus.Values, Is.All.EqualTo(TransferStatus.EnqueuedFailed));
        Assert.That(await QueuedForAsync(a, sent.FileId), Is.Empty, "nothing is queued");
        var mine = await HeaderByUniqueIdAsync(a.Frodo.Owner, uniqueId, a.Drive);
        Assert.That(mine.FileMetadata.VersionTag, Is.EqualTo(update.Content.NewVersionTag), "the update is stored");
        Assert.That(StatusesOf(await HistoryAsync(a, sent.FileId), a.Sam, a.Pippin), Is.All.EqualTo(NotQueuedForWantOfAKey));

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content), "Sam keeps the version he has");
    }

    [Test]
    public async Task AnUpdateFromAServerShareDriveIsSealedByTheSendersServerForARecipientWithoutASeal()
    {
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var sent = await UploadAsync(a, uniqueId, fileKey, SealFor(fileKey, a.Sam, a.Pippin), null, a.Sam, a.Pippin);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        var newKey = WithNewIv(fileKey);
        var sealedFor = SealFor(newKey, a.Sam);
        var sharedSecret = a.Frodo.Owner.SharedSecret;
        var update = await UpdateAsync(a.Frodo.Owner, sent.FileId, uniqueId, newKey,
            EncryptedKeyHeader.EncryptKeyHeaderAes(newKey, newKey.Iv, ref sharedSecret), sent.NewVersionTag,
            recipients: [a.Sam.Owner.Identity, a.Pippin.Owner.Identity], drive: a.Drive, sealedFor: sealedFor);

        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        Assert.That(update.Content!.RecipientStatus.Values, Is.All.EqualTo(TransferStatus.Enqueued));
        AssertSamsIsTheClientsAndPippinsTheServers(a, sealedFor, newKey,
            await UpdatesKeyHeaderForAsync(a, sent.FileId, a.Sam), await UpdatesKeyHeaderForAsync(a, sent.FileId, a.Pippin));

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo("updated"));
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo("updated"));
    }

    [Test]
    public async Task OnTheTransientDriveKeyHeadersAreSealedForEveryRecipientOrForNone()
    {
        // A file only staged to be sent: nothing is stored to say on who was left out, so no one is
        var a = await ArrangeAsync(DriveSharingModel.Collaborative);
        var fileKey = KeyHeader.NewRandom16();
        var uniqueId = Guid.NewGuid();

        var e = Assert.ThrowsAsync<Exception>(() => StageAndSendAsync(a, uniqueId, fileKey, SealFor(fileKey, a.Sam), null, a.Sam, a.Pippin));

        Assert.That(e?.Message, Does.EndWith(nameof(OdinClientErrorCode.InvalidKeyHeader)));
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That((await a.Sam.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias)).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound), "nothing was sent, not to the one it was sealed for either");

        // The control: the same file and key header, to the one it is sealed for alone, is sent as before
        var upload = await StageAndSendAsync(a, uniqueId, fileKey, SealFor(fileKey, a.Sam), null, a.Sam);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        Assert.That(upload.Content!.RecipientStatus.Values, Is.All.EqualTo(TransferStatus.Enqueued));
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));
    }

    [Test]
    public async Task ACallerWithoutThePrivateDrivesKeyIsRefusedWithNoSealsToo()
    {
        // An app device that was not handed the app's zero-knowledge key: it may deposit, and could never seal the file's
        // key for anyone later, so its send is refused before the deposit is stored, with the answer it always got.  With
        // key headers sealed for the recipients it is refused too, as having no access
        // (OnlyAnAppDeviceHoldingThePrivateDrivesKeySendsFromIt)
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var app = await AppSession.SetupAsync(a.Frodo.Owner, a.Drive, DrivePermission.ReadWrite,
            permissionKeys: [Odin.Services.Authorization.Permissions.PermissionKeys.UseTransitWrite]);
        var fileKey = KeyHeader.NewRandom16();
        var uniqueId = Guid.NewGuid();

        // The upload client throws on any 400 rather than returning it
        var e = Assert.ThrowsAsync<Exception>(() => UploadAsAsync(app, a, uniqueId, fileKey, new TransitOptions { Recipients = [a.Sam.Name] }));

        Assert.That(e?.Message, Does.EndWith(nameof(OdinClientErrorCode.ZkDriveFileCannotBeSent)));
        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");

        // The control: the same deposit, sent to no one, lands, so the refusal was the send's
        var deposit = await UploadAsAsync(app, a, uniqueId, fileKey, new TransitOptions());
        Assert.That(deposit.StatusCode, Is.EqualTo(HttpStatusCode.OK), deposit.Error?.Content);
    }

    [Test]
    public async Task AStoredFileIsSentFromAPrivateDriveToThoseItIsSealedForAndSaysSoForTheOthers()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var stored = await UploadAsync(a, uniqueId, fileKey, null, null);

        var send = await a.Frodo.Owner.Drives.Writer.SendFile(a.Drive.Alias, stored.FileId, new SendFileRequestV2
        {
            Recipients = [a.Sam.Name, a.Pippin.Name],
            RecipientKeyHeaders = SealFor(fileKey, a.Sam)
        });

        Assert.That(send.StatusCode, Is.EqualTo(HttpStatusCode.OK), send.Error?.Content);
        Assert.That(send.Content!.RecipientStatus, Is.EquivalentTo(new Dictionary<string, TransferStatus>
        {
            [a.Sam.Name] = TransferStatus.Enqueued, [a.Pippin.Name] = TransferStatus.EnqueuedFailed
        }));
        await a.Frodo.Owner.Sync.DrainOutboxAsync();

        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));
        Assert.That((await a.Pippin.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias)).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound), "nothing went to Pippin");
        var history = await HistoryAsync(a, stored.FileId);
        Assert.That((StatusOf(history, a.Sam), StatusOf(history, a.Pippin)), Is.EqualTo((Delivered, NotQueuedForWantOfAKey)));
    }

    [Test]
    public async Task ACallerWithoutThePrivateDrivesKeyDoesNotSendAStoredFileWithNoSealsEither()
    {
        // An app device that was not handed the app's zero-knowledge key is refused where the stored file is read for the
        // send, as having no access to it, before the send's own rules are asked: not with the upload's answer
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var app = await AppSession.SetupAsync(a.Frodo.Owner, a.Drive, DrivePermission.ReadWrite,
            permissionKeys: [Odin.Services.Authorization.Permissions.PermissionKeys.UseTransitWrite]);
        var uniqueId = Guid.NewGuid();
        var stored = await UploadAsync(a, uniqueId, KeyHeader.NewRandom16(), null, null);

        var send = await app.Drives.Writer.SendFile(a.Drive.Alias, stored.FileId, new SendFileRequestV2 { Recipients = [a.Sam.Name] });

        Assert.That(send.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), send.Error?.Content);
        Assert.That(StatusOf(await HistoryAsync(a, stored.FileId), a.Sam), Is.EqualTo(((LatestTransferStatus?)null, (bool?)null)),
            "nothing is said on the file");
    }

    [Test]
    public async Task ACommentIsNotSentFromAPrivateDriveWithNoSeals()
    {
        // A comment is never sealed (Deposits.AssertCanHold), so no later send with a key header sealed for its recipient
        // could reach them: refused, as it always was, rather than stored to say so for good
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var commentedOn = await UploadAsync(a, Guid.NewGuid(), KeyHeader.NewRandom16(), null, null);
        var uniqueId = Guid.NewGuid();
        var key = KeyHeader.NewRandom16();
        var writer = new DriveWriterV2Client(a.Frodo.Owner.Identity, a.Frodo.Owner.Factory, FileSystemType.Comment);

        UploadFileMetadata Comment()
        {
            var metadata = SendableMetadata(uniqueId);
            metadata.ReferencedFile = new GlobalTransitIdFileIdentifier { GlobalTransitId = commentedOn.GlobalTransitId!.Value, TargetDrive = a.Drive };
            return metadata;
        }

        var e = Assert.ThrowsAsync<Exception>(() => writer.CreateEncryptedFile(a.Drive.Alias, Comment(),
            new TransitOptions { Recipients = [a.Sam.Name] }, keyHeader: key, lockedKeyHeader: a.Frodo.Lock(key)));

        Assert.That(e?.Message, Does.EndWith(nameof(OdinClientErrorCode.ZkDriveFileCannotBeSent)));
        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias, FileSystemType.Comment);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");

        // The control: the same comment, sent to no one, is stored, so the refusal was the send's
        var (kept, _, _, _) = await writer.CreateEncryptedFile(a.Drive.Alias, Comment(), new TransitOptions(), keyHeader: key,
            lockedKeyHeader: a.Frodo.Lock(key));
        Assert.That(kept.StatusCode, Is.EqualTo(HttpStatusCode.OK), kept.Error?.Content);
    }

    [Test]
    public async Task AFileDeletedOnceItIsSentHasKeyHeadersSealedForEveryRecipientOrForNone()
    {
        // An upload marked IsTransient, on any drive: its file is gone once the outbox has sent it, and what it said of a
        // recipient left out with it
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var fileKey = KeyHeader.NewRandom16();
        var uniqueId = Guid.NewGuid();

        async Task<Refit.ApiResponse<CreateFileResult>> Upload(Dictionary<string, EncryptedKeyHeader> sealedFor, params Party[] recipients)
        {
            var (response, _, _, _) = await a.Frodo.Owner.Drives.Writer.CreateEncryptedFile(a.Drive.Alias, SendableMetadata(uniqueId),
                new TransitOptions { IsTransient = true, Recipients = recipients.Select(r => r.Name).ToList(), RecipientKeyHeaders = sealedFor },
                keyHeader: fileKey, lockedKeyHeader: a.Frodo.Lock(fileKey));
            return response;
        }

        var e = Assert.ThrowsAsync<Exception>(() => Upload(SealFor(fileKey, a.Sam), a.Sam, a.Pippin));

        Assert.That(e?.Message, Does.EndWith(nameof(OdinClientErrorCode.InvalidKeyHeader)));
        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");

        // The control: to the one it is sealed for alone it is sent, and then it is gone from Frodo's drive
        var upload = await Upload(SealFor(fileKey, a.Sam), a.Sam);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));
        read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "deleted once it was sent");
    }

    [Test]
    public async Task AnUnencryptedFileIsNotSentFromAPrivateDrive()
    {
        // It has no key a client could seal for anyone, now or later
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var metadata = SendableMetadata(Guid.NewGuid());

        var upload = await a.Frodo.Owner.Drives.Writer.CreateNewUnencryptedFile(a.Drive.Alias, metadata, null, [],
            new TransitOptions { Recipients = [a.Sam.Name] });

        Assert.That(upload.ErrorCode(), Is.EqualTo(OdinClientErrorCode.ZkDriveFileCannotBeSent), upload.Error?.Content);
        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(metadata.AppData.UniqueId!.Value, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");
    }

    [Test]
    public async Task VersionOneOfTheApiFollowsTheSameRuleWithNoSealsFromAPrivateDrive()
    {
        // It takes no key headers sealed for recipients (VersionOneOfTheApiTakesNoKeyHeadersSealedForRecipients), and its
        // writes go through the same service: stored, and said on the file for each recipient
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var stored = await UploadAsync(a, uniqueId, fileKey, null, null);

        var newKey = WithNewIv(fileKey);
        var metadata = Metadata(uniqueId, "updated", stored.NewVersionTag);
        metadata.AllowDistribution = true;
        var (update, _) = await a.Frodo.Owner.V1.Drive.UpdateExistingEncryptedMetadata(
            new ExternalFileIdentifier { TargetDrive = a.Drive, FileId = stored.FileId }, newKey, metadata,
            lockedKeyHeader: a.Frodo.Lock(newKey), transitOptions: new TransitOptions { Recipients = [a.Sam.Name] });

        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        Assert.That(update.Content!.RecipientStatus, Is.EqualTo(new Dictionary<string, TransferStatus> { [a.Sam.Name] = TransferStatus.EnqueuedFailed }));
        var mine = await HeaderByUniqueIdAsync(a.Frodo.Owner, uniqueId, a.Drive);
        Assert.That(mine.FileMetadata.VersionTag, Is.EqualTo(update.Content.NewVersionTag), "the update is stored");
        Assert.That(StatusOf(await HistoryAsync(a, stored.FileId), a.Sam), Is.EqualTo(NotQueuedForWantOfAKey));
    }

    // ---------------------------------------------------------------------------------------------

    /// <summary>How Frodo's send to each of <paramref name="recipients"/> stands in <paramref name="history"/>.</summary>
    private static IEnumerable<(LatestTransferStatus? Status, bool? InOutbox)> StatusesOf(FileTransferHistoryResponseV2 history,
        params Party[] recipients) => recipients.Select(r => StatusOf(history, r));

    /// <summary>
    /// Of the key headers Frodo's outbox holds for a send with <paramref name="sealedFor"/>, which has one for Sam alone:
    /// <paramref name="sams"/> is the client's, as it came, and <paramref name="pippins"/> one his server sealed to
    /// Pippin's drive's key, under the IV of <paramref name="fileKey"/>.
    /// </summary>
    private static void AssertSamsIsTheClientsAndPippinsTheServers(Arranged a, Dictionary<string, EncryptedKeyHeader> sealedFor,
        KeyHeader fileKey, EncryptedKeyHeader sams, EncryptedKeyHeader pippins)
    {
        Assert.That((sams.Type, sams.EncryptedAesKey), Is.EqualTo((EncryptionType.Sealed, sealedFor[a.Sam.Name].EncryptedAesKey)),
            "Sam is sent the one the client sealed for him, as it came");
        Assert.That((pippins.Type, ZkSeal.IsSealedTo(pippins.EncryptedAesKey, ZkSeal.KeyId(a.Pippin.PublicKeyJwk)), pippins.Iv),
            Is.EqualTo((EncryptionType.Sealed, true, fileKey.Iv)), "Pippin's is sealed by Frodo's server, to his drive's key");
    }

    /// <summary>Whom Frodo's outbox holds an item of <paramref name="fileId"/> for.</summary>
    private async Task<List<string>> QueuedForAsync(Arranged a, Guid fileId)
    {
        var rows = await Host.GetTenantScope(a.Frodo.Name).Resolve<TableOutbox>().GetAsync(a.Drive.Alias, fileId);
        return rows.Select(row => row.recipient).ToList();
    }

    /// <summary>The key header Frodo's outbox item of an update of <paramref name="fileId"/> holds for <paramref name="recipient"/>.</summary>
    private async Task<EncryptedKeyHeader> UpdatesKeyHeaderForAsync(Arranged a, Guid fileId, Party recipient)
    {
        var (state, _) = await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, fileId, recipient.Owner.Identity);
        return state.DeserializeData<EncryptedRecipientFileUpdateInstructionSet>().EncryptedKeyHeader;
    }

    /// <summary>
    /// Frodo's file staged on his transient drive and sent to the drives of <paramref name="recipients"/>, with
    /// <paramref name="sealedFor"/>; its own key header is <paramref name="lockedKeyHeader"/>, or the client's default,
    /// locked with its shared secret.
    /// </summary>
    private static async Task<Refit.ApiResponse<CreateFileResult>> StageAndSendAsync(Arranged a, Guid uniqueId, KeyHeader fileKey,
        Dictionary<string, EncryptedKeyHeader> sealedFor, EncryptedKeyHeader? lockedKeyHeader, params Party[] recipients)
    {
        var (upload, _, _, _) = await a.Frodo.Owner.Drives.Writer.CreateEncryptedFile(SystemDriveConstants.TransientTempDrive.Alias,
            SendableMetadata(uniqueId), new TransitOptions
            {
                IsTransient = true,
                Recipients = recipients.Select(r => r.Name).ToList(),
                RemoteTargetDrive = a.Drive,
                RecipientKeyHeaders = sealedFor
            }, keyHeader: fileKey, lockedKeyHeader: lockedKeyHeader);
        return upload;
    }

    /// <summary><paramref name="app"/>'s deposit on Frodo's drive, sealed to its write-only key, with <paramref name="options"/>.</summary>
    private static async Task<Refit.ApiResponse<CreateFileResult>> UploadAsAsync(AppSession app, Arranged a, Guid uniqueId, KeyHeader fileKey,
        TransitOptions options)
    {
        var (upload, _, _, _) = await app.Drives.Writer.CreateEncryptedFile(a.Drive.Alias, SendableMetadata(uniqueId), options,
            keyHeader: fileKey, lockedKeyHeader: EncryptedKeyHeader.SealedTo(fileKey, a.Frodo.PublicKeyJwk));
        return upload;
    }
}
