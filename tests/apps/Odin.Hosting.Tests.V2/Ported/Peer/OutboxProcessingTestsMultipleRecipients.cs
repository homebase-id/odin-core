using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer;
using Odin.Services.Peer.Outgoing.Drive;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox;

namespace Odin.Hosting.Tests.V2.Ported.Peer;

/// <summary>
/// Port of tests/apps/Odin.Hosting.Tests/_Universal/Outbox/OutboxProcessingTestsMultipleRecipients.cs
///
/// One send fanned out to two connected recipients: the sender's transfer history records each leg,
/// and <c>QueryModified</c> surfaces the file afterwards while still being able to leave the
/// per-recipient history out of its results.
/// </summary>
/// <remarks>
/// Checked port.
/// <list type="bullet">
/// <item>No caller matrix in the original and none here.</item>
/// <item><c>RecipientTransferHistoryOnSenderIsUpdatedWhenTransferringFile</c> keeps its
/// <c>[Ignore]("Timing issue when running tests; need to fix the test; system is fine")</c> verbatim.
/// Worth knowing when someone comes back to it: the timing it complains about was the background
/// outbox processor, which this framework does not use — the drain here is synchronous.</item>
/// <item><c>WaitForEmptyOutbox</c> becomes <c>Sync.DrainOutboxAsync()</c> — the V1 call is a passive
/// poll on the outbox background service, which the fast host registers but never starts.</item>
/// <item>The original's <c>PrepareScenario</c> sent the connection request before the recipient had
/// created its drive and circle; <see cref="OutboxScenario.PrepareAsync"/> creates both first. Same
/// end state, and nothing asserts on the intermediate one.</item>
/// <item>Both originals re-asserted the single <c>uploadResponse</c> — status code, recipient count,
/// per-recipient status — once per recipient inside the <c>foreach</c>, though only the
/// <c>RecipientStatus[recipient]</c> lookup varies with it. The two invariant assertions are hoisted
/// out of the loop here; the per-recipient one stays inside it.</item>
/// <item>Trailing <c>DeleteScenario</c> calls were cleanup only and are dropped — per-test reset
/// covers them.</item>
/// <item><see cref="EachOutboxItemKeepsTheSendsOptionsWithoutTheRecipientList"/> is an addition with no
/// counterpart in the original.</item>
/// </list>
/// </remarks>
[TestFixture]
public class OutboxProcessingTestsMultipleRecipients : V2Fixture
{
    /// <summary>
    /// The identities stand for ones made before the Chat drive was created Private (#2418): each keeps the Server Share
    /// Chat drive setup made, with the Chat circle and the Chat app's registration.
    /// </summary>
    protected override bool IdentitiesHaveAnOlderIdentitysChatDrive => true;

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Pippin, Identities.Sam];

    [Test]
    [Ignore("Timing issue when running tests; need to fix the test; system is fine")]
    public async Task RecipientTransferHistoryOnSenderIsUpdatedWhenTransferringFile()
    {
        var senderOwnerClient = await LoginAsOwner(Identities.Frodo);

        var sam = await LoginAsOwner(Identities.Sam);
        var pippin = await LoginAsOwner(Identities.Pippin);

        List<OwnerSession> recipients = [sam, pippin];

        const DrivePermission drivePermissions = DrivePermission.Write;

        var targetDrive = TargetDrive.NewTargetDrive();
        await PrepareScenarioAsync(senderOwnerClient, recipients, targetDrive, drivePermissions);

        const string uploadedContent = "pie";

        var fileMetadata = new UploadFileMetadata
        {
            AllowDistribution = true,
            IsEncrypted = true,
            AppData = new()
            {
                Content = uploadedContent,
                FileType = default,
                GroupId = default,
                Tags = default
            },
            AccessControlList = AccessControlList.Connected
        };

        var storageOptions = new StorageOptions
        {
            Drive = targetDrive
        };

        var transitOptions = new TransitOptions
        {
            Recipients = recipients.Select(r => r.Identity.DomainName).ToList()
        };

        var (uploadResponse, _) = await senderOwnerClient.V1.Drive.UploadNewEncryptedMetadata(
            fileMetadata,
            storageOptions,
            transitOptions
        );

        await senderOwnerClient.Sync.DrainOutboxAsync();

        Assert.That(uploadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var uploadResult = uploadResponse.Content;
        Assert.That(uploadResult.RecipientStatus.Count, Is.EqualTo(recipients.Count));

        foreach (var recipient in recipients)
        {
            Assert.That(uploadResult.RecipientStatus[recipient.Identity], Is.EqualTo(TransferStatus.Enqueued));

            // Assert: file that was sent has peer transfer status updated
            var getHistoryResponse = await senderOwnerClient.V1.Drive.GetTransferHistory(uploadResult.File);
            Assert.That(getHistoryResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var theHistory = getHistoryResponse.Content;
            Assert.That(theHistory, Is.Not.Null);
            var recipientStatus = theHistory.GetHistoryItem(recipient.Identity);
            Assert.That(recipientStatus, Is.Not.Null, "There should be a status update for the recipient");
            Assert.That(recipientStatus.IsInOutbox, Is.False);
            Assert.That(recipientStatus.IsReadByRecipient, Is.False);
            Assert.That(recipientStatus.LatestSuccessfullyDeliveredVersionTag, Is.EqualTo(uploadResult.NewVersionTag));
        }
    }

    [Test]
    public async Task GetModifiedOfSenderFilesIncludesFilesWithUpdatedPeerTransferStatusAndCanExcludeRecipientTransferHistory()
    {
        var senderOwnerClient = await LoginAsOwner(Identities.Frodo);

        var sam = await LoginAsOwner(Identities.Sam);
        var pippin = await LoginAsOwner(Identities.Pippin);

        List<OwnerSession> recipients = [sam, pippin];

        const DrivePermission drivePermissions = DrivePermission.Write;

        var targetDrive = TargetDrive.NewTargetDrive();
        await PrepareScenarioAsync(senderOwnerClient, recipients, targetDrive, drivePermissions);

        const string uploadedContent = "pie";

        var fileMetadata = new UploadFileMetadata
        {
            AllowDistribution = true,
            IsEncrypted = true,
            AppData = new()
            {
                Content = uploadedContent,
                FileType = 1011,
                GroupId = default,
                Tags = default
            },
            AccessControlList = AccessControlList.Connected
        };

        var storageOptions = new StorageOptions
        {
            Drive = targetDrive
        };

        var transitOptions = new TransitOptions
        {
            Recipients = recipients.Select(r => r.Identity.DomainName).ToList()
        };

        var (uploadResponse, _) = await senderOwnerClient.V1.Drive.UploadNewEncryptedMetadata(
            fileMetadata,
            storageOptions,
            transitOptions
        );

        await senderOwnerClient.Sync.DrainOutboxAsync();

        Assert.That(uploadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var uploadResult = uploadResponse.Content;
        Assert.That(uploadResult.RecipientStatus.Count, Is.EqualTo(recipients.Count));

        foreach (var recipient in recipients)
        {
            Assert.That(uploadResult.RecipientStatus[recipient.Identity], Is.EqualTo(TransferStatus.Enqueued));

            //Get modified to results ensure it will show up after a transfer
            var queryModifiedResponse = await senderOwnerClient.V1.Drive.QueryModified(new QueryModifiedRequest
            {
                QueryParams = new()
                {
                    TargetDrive = targetDrive,
                    FileType = [fileMetadata.AppData.FileType]
                },
                ResultOptions = new QueryModifiedResultOptions
                {
                    MaxDate = UnixTimeUtc.Now().AddSeconds(+100).milliseconds,
                    IncludeTransferHistory = false
                }
            });

            Assert.That(queryModifiedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var modifiedResults = queryModifiedResponse.Content;
            var fileInResults = modifiedResults.SearchResults.SingleOrDefault(r => r.FileId == uploadResult.File.FileId);
            Assert.That(fileInResults, Is.Not.Null, $"recipient: {recipient.Identity}");

            Assert.That(fileInResults.ServerMetadata.TransferHistory, Is.Null, $"recipient: {recipient.Identity}");
        }
    }

    /// <summary>
    /// Not a port.  An outbox item keeps the send's options without the recipient list
    /// (<see cref="TransitOptions.ForOutboxItem"/>), and the send still reaches each recipient.
    /// </summary>
    [Test]
    public async Task EachOutboxItemKeepsTheSendsOptionsWithoutTheRecipientList()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        List<OwnerSession> recipients = [await LoginAsOwner(Identities.Sam), await LoginAsOwner(Identities.Pippin)];
        var targetDrive = TargetDrive.NewTargetDrive();
        await PrepareScenarioAsync(frodo, recipients, targetDrive, DrivePermission.Write);

        var fileMetadata = new UploadFileMetadata
        {
            AllowDistribution = true,
            IsEncrypted = true,
            AppData = new() { Content = "pie" },
            AccessControlList = AccessControlList.Connected
        };
        var remoteGlobalTransitId = Guid.NewGuid();
        var notification = new AppNotificationOptions { AppId = ChatApp.AppId, TypeId = Guid.NewGuid(), TagId = Guid.NewGuid() };
        var (uploadResponse, _) = await frodo.V1.Drive.UploadNewEncryptedMetadata(fileMetadata, new StorageOptions { Drive = targetDrive },
            new TransitOptions
            {
                Recipients = recipients.Select(r => r.Identity.DomainName).ToList(),
                OverrideRemoteGlobalTransitId = remoteGlobalTransitId,
                UseAppNotification = true,
                AppNotificationOptions = notification
            });
        Assert.That(uploadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadResponse.Error?.Content);
        var file = uploadResponse.Content.File;

        foreach (var recipient in recipients)
        {
            var (state, stored) = await OutboxItemAsync(frodo, targetDrive.Alias, file.FileId, recipient.Identity);
            Assert.That(state.OriginalTransitOptions.Recipients, Is.Null, "no recipient list");
            // This send has no other list of names (no notification recipients), and the row's own column names its recipient
            Assert.That(recipients.Where(r => stored.Contains(r.Identity.DomainName)), Is.Empty, "no recipient is named in the item's state");
            var kept = state.OriginalTransitOptions;
            Assert.That((kept.OverrideRemoteGlobalTransitId, kept.UseAppNotification, kept.AppNotificationOptions?.TagId),
                Is.EqualTo(((Guid?)remoteGlobalTransitId, true, (Guid?)notification.TagId)), "the options its worker reads are kept");
        }

        // The send still reaches each of them, under the global transit id the kept options name, with its notification
        await frodo.Sync.DrainOutboxAsync();
        foreach (var recipient in recipients)
        {
            await recipient.Sync.ProcessInboxAsync(targetDrive);
            var received = await recipient.V1.Drive.QueryByGlobalTransitId(
                new GlobalTransitIdFileIdentifier { GlobalTransitId = remoteGlobalTransitId, TargetDrive = targetDrive });
            Assert.That(received.Content?.SearchResults.Count(), Is.EqualTo(1), $"{recipient.Identity} got the file");
            var told = await recipient.V1.Notifications.GetList(1000);
            Assert.That(told.Content?.Results.Count(n => n.Options.TagId == notification.TagId), Is.EqualTo(1),
                $"{recipient.Identity} got the notification");
        }
    }

    private static async Task PrepareScenarioAsync(
        OwnerSession senderOwnerClient,
        List<OwnerSession> recipients,
        TargetDrive targetDrive,
        DrivePermission drivePermissions)
    {
        foreach (var recipient in recipients)
        {
            await OutboxScenario.PrepareAsync(senderOwnerClient, recipient, targetDrive, drivePermissions);
        }
    }
}
