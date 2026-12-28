#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.UnifiedV2.Drive.Write;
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
    private static readonly (LatestTransferStatus?, bool?) NotQueuedForWantOfAKey = (LatestTransferStatus.RecipientKeysUnavailable, false);

    [Test]
    public async Task FromAPrivateDriveAFileReachesThoseItIsSealedForAndIsSentLaterToTheOneItWasNot()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private, withMerry: true);
        var merry = a.Merry!;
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
        Assert.That(new[] { a.Sam, a.Pippin }.Select(r => StatusOf(history, r)), Is.All.EqualTo((LatestTransferStatus.Delivered, false)));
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
        history = await HistoryAsync(a, sent.FileId);
        Assert.That(new[] { a.Sam, a.Pippin, merry }.Select(r => StatusOf(history, r)), Is.All.EqualTo((LatestTransferStatus.Delivered, false)),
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
        var history = await HistoryAsync(a, sent.FileId);
        Assert.That(new[] { a.Sam, a.Pippin }.Select(r => StatusOf(history, r)), Is.All.EqualTo(NotQueuedForWantOfAKey));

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
        var sams = (await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId, a.Sam.Owner.Identity)).State.TransferInstructionSet
            .SharedSecretEncryptedKeyHeader;
        Assert.That((sams.Type, sams.EncryptedAesKey), Is.EqualTo((EncryptionType.Sealed, sealedFor[a.Sam.Name].EncryptedAesKey)),
            "Sam is sent the one the client sealed for him, as it came");
        var pippins = (await OutboxItemAsync(a.Frodo.Owner, a.Drive.Alias, sent.FileId, a.Pippin.Owner.Identity)).State.TransferInstructionSet
            .SharedSecretEncryptedKeyHeader;
        Assert.That((pippins.Type, ZkSeal.IsSealedTo(pippins.EncryptedAesKey, ZkSeal.KeyId(a.Pippin.PublicKeyJwk)), pippins.Iv),
            Is.EqualTo((EncryptionType.Sealed, true, fileKey.Iv)), "Pippin's is sealed by Frodo's server, to his drive's key");

        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));
        Assert.That(await PippinsContentAsync(a, uniqueId), Is.EqualTo(Content));
        var history = await HistoryAsync(a, sent.FileId);
        Assert.That(new[] { a.Sam, a.Pippin }.Select(r => StatusOf(history, r)), Is.All.EqualTo((LatestTransferStatus.Delivered, false)));
    }

    [Test]
    public async Task AnUpdateFromAPrivateDriveReachesThoseItIsSealedForAndIsSentLaterToTheOneItWasNot()
    {
        var a = await ArrangeAsync(DriveSharingModel.Private, withMerry: true);
        var merry = a.Merry!;
        var uniqueId = Guid.NewGuid();
        var (sent, fileKey) = await SendAsync(a, uniqueId, a.Sam, a.Pippin, merry);
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), merry), Is.EqualTo((LatestTransferStatus.Delivered, false)),
            "precondition: all three have the file");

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
        Assert.That(new[] { a.Sam, a.Pippin }.Select(r => StatusOf(history, r)), Is.All.EqualTo((LatestTransferStatus.Delivered, false)));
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

        Assert.That(StatusOf(await HistoryAsync(a, sent.FileId), merry), Is.EqualTo((LatestTransferStatus.Delivered, false)));
        Assert.That(await ContentOfServerSharesCopyAsync(a, merry, uniqueId), Is.EqualTo("updated"));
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
        var history = await HistoryAsync(a, sent.FileId);
        Assert.That(new[] { a.Sam, a.Pippin }.Select(r => StatusOf(history, r)), Is.All.EqualTo(NotQueuedForWantOfAKey));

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
        var sams = await UpdatesKeyHeaderForAsync(a, sent.FileId, a.Sam);
        Assert.That((sams.Type, sams.EncryptedAesKey), Is.EqualTo((EncryptionType.Sealed, sealedFor[a.Sam.Name].EncryptedAesKey)),
            "Sam is sent the one the client sealed for him, as it came");
        var pippins = await UpdatesKeyHeaderForAsync(a, sent.FileId, a.Pippin);
        Assert.That((pippins.Type, ZkSeal.IsSealedTo(pippins.EncryptedAesKey, ZkSeal.KeyId(a.Pippin.PublicKeyJwk)), pippins.Iv),
            Is.EqualTo((EncryptionType.Sealed, true, newKey.Iv)), "Pippin's is sealed by Frodo's server, to his drive's key");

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

        var e = Assert.ThrowsAsync<Exception>(() => StageAndSendAsync(a, uniqueId, fileKey, SealFor(fileKey, a.Sam), a.Sam, a.Pippin));

        Assert.That(e?.Message, Does.EndWith(nameof(OdinClientErrorCode.InvalidKeyHeader)));
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That((await a.Sam.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias)).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound), "nothing was sent, not to the one it was sealed for either");

        // The control: the same file and key header, to the one it is sealed for alone, is sent as before
        var upload = await StageAndSendAsync(a, uniqueId, fileKey, SealFor(fileKey, a.Sam), a.Sam);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        Assert.That(upload.Content!.RecipientStatus.Values, Is.All.EqualTo(TransferStatus.Enqueued));
        await a.Frodo.Owner.Sync.DrainOutboxAsync();
        Assert.That(await SamsContentAsync(a, uniqueId), Is.EqualTo(Content));
    }

    [Test]
    public async Task ACallerWithoutThePrivateDrivesKeyIsRefusedWithSealsAndWithoutAndNothingIsStored([Values] bool withSeals)
    {
        // An app device that was not handed the app's zero-knowledge key: it may deposit, and could never seal the file's
        // key for anyone later, so its send is refused before the deposit is stored, each way with the answer it always got
        var a = await ArrangeAsync(DriveSharingModel.Private);
        var app = await AppSession.SetupAsync(a.Frodo.Owner, a.Drive, DrivePermission.ReadWrite,
            permissionKeys: [Odin.Services.Authorization.Permissions.PermissionKeys.UseTransitWrite]);
        var fileKey = KeyHeader.NewRandom16();
        var uniqueId = Guid.NewGuid();

        Task<Refit.ApiResponse<CreateFileResult>> Deposit(TransitOptions options) => UploadAsAsync(app, a, uniqueId, fileKey, options);

        if (withSeals)
        {
            var upload = await Deposit(new TransitOptions { Recipients = [a.Sam.Name], RecipientKeyHeaders = SealFor(fileKey, a.Sam) });
            Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), upload.Error?.Content);
        }
        else
        {
            // The upload client throws on any 400 rather than returning it
            var e = Assert.ThrowsAsync<Exception>(() => Deposit(new TransitOptions { Recipients = [a.Sam.Name] }));
            Assert.That(e?.Message, Does.EndWith(nameof(OdinClientErrorCode.ZkDriveFileCannotBeSent)));
        }

        var read = await a.Frodo.Owner.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, a.Drive.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was stored");

        // The control: the same deposit, sent to no one, lands, so the refusal was the send's
        var deposit = await Deposit(new TransitOptions());
        Assert.That(deposit.StatusCode, Is.EqualTo(HttpStatusCode.OK), deposit.Error?.Content);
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
        return OdinSystemSerializer.Deserialize<EncryptedRecipientFileUpdateInstructionSet>(state.Data.ToStringFromUtf8Bytes())!
            .EncryptedKeyHeader;
    }

    /// <summary>The content of <paramref name="reader"/>'s copy on their Server Share drive, as Sam's is read.</summary>
    private static async Task<string> ContentOfServerSharesCopyAsync(Arranged a, Party reader, Guid uniqueId) =>
        ContentAsOwner(reader.Owner, await HeaderByUniqueIdAsync(reader.Owner, uniqueId, a.Drive));

    /// <summary>
    /// Frodo's file staged on his transient drive and sent to the drives of <paramref name="recipients"/>, with
    /// <paramref name="sealedFor"/>; its own key header is the client's default, locked with its shared secret.
    /// </summary>
    private static async Task<Refit.ApiResponse<CreateFileResult>> StageAndSendAsync(Arranged a, Guid uniqueId, KeyHeader fileKey,
        Dictionary<string, EncryptedKeyHeader> sealedFor, params Party[] recipients)
    {
        var (upload, _, _, _) = await a.Frodo.Owner.Drives.Writer.CreateEncryptedFile(SystemDriveConstants.TransientTempDrive.Alias,
            SendableMetadata(uniqueId), new TransitOptions
            {
                IsTransient = true,
                Recipients = recipients.Select(r => r.Name).ToList(),
                RemoteTargetDrive = a.Drive,
                RecipientKeyHeaders = sealedFor
            }, keyHeader: fileKey);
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
