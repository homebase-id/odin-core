#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Controllers.Base.Drive.GroupReactions;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Drives.Reactions.Redux.Group;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;

using static Odin.Hosting.Tests.V2.ZeroKnowledge.ZkTestFiles;

namespace Odin.Hosting.Tests.V2.Peer;

/// <summary>
/// A peer's change that needs no key (a delete, a read receipt, a reaction) on a Server Share drive: applied as it
/// arrives while the drive's inbox is empty, so an empty inbox stays empty, and queued behind whatever the inbox holds
/// (docs/terminology.md, "Files from others").
/// </summary>
/// <remarks>Frodo and Sam each have the drive, Server Share; each may write and react on the other's, and read neither.</remarks>
[TestFixture]
public class PeerChangesOnArrivalTests : V2Fixture
{
    private const string Thumbsup = ":thumbsup:";

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [Test]
    public async Task AReadReceiptIsMarkedAsItArrives()
    {
        var (frodo, sam, drive) = await ArrangeAsync();
        var (sent, samsCopy) = await SendUnencryptedAsync(frodo, sam, drive);

        var receipt = await sam.Drives.Writer.SendReadReceipt(drive.Alias, [samsCopy]);
        Assert.That(receipt.StatusCode, Is.EqualTo(HttpStatusCode.OK), receipt.Error?.Content);
        await sam.Sync.DrainOutboxAsync();

        Assert.That(await InboxCountAsync(frodo, drive), Is.EqualTo(0), "not queued");
        var history = await frodo.Drives.Reader.GetTransferHistoryAsync(drive.Alias, sent.FileId);
        Assert.That(history.StatusCode, Is.EqualTo(HttpStatusCode.OK), history.Error?.Content);
        Assert.That(history.Content!.GetHistoryItem(sam.Identity)?.ReadByRecipientTimestamp, Is.Not.Null,
            "on Frodo's file, with no inbox to process");
    }

    [Test]
    public async Task ADeleteIsWrittenAsItArrives()
    {
        var (frodo, sam, drive) = await ArrangeAsync();
        var (sent, samsCopy) = await SendUnencryptedAsync(frodo, sam, drive);

        var delete = await frodo.Drives.Writer.SoftDeleteFile(drive.Alias, sent.FileId, [sam.Identity.DomainName]);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        await frodo.Sync.DrainOutboxAsync();

        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0), "not queued");
        Assert.That((await sam.Drives.Reader.GetFileHeaderAsync(drive.Alias, samsCopy)).Content?.FileState,
            Is.EqualTo(FileState.Deleted), "Sam's copy, with no inbox to process");
    }

    [Test]
    public async Task ADeleteOfACopyItsRecipientHasNotReadYetIsWrittenAsItArrives()
    {
        // Sealed by Frodo's server, so Sam's copy stays sealed until Sam reads it: Frodo's delete must not wait for that read
        var (frodo, sam, drive) = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var sent = await UploadEncryptedForAsync(frodo, sam, drive, uniqueId, "deleted before Sam read it");
        await frodo.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0), "precondition: sealed, so written at once");

        var delete = await frodo.Drives.Writer.SoftDeleteFile(drive.Alias, sent.FileId, [sam.Identity.DomainName]);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        await frodo.Sync.DrainOutboxAsync();

        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0), "not queued");
        var samsCopy = await sam.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, drive.Alias);
        Assert.That((samsCopy.StatusCode, samsCopy.Content?.FileState), Is.EqualTo((HttpStatusCode.NotFound, (FileState?)null)),
            "Sam's copy is deleted: nothing by its unique id any more");
    }

    [Test]
    public async Task AReactionIsAppliedAsItArrives()
    {
        var (frodo, sam, drive) = await ArrangeAsync();
        var (sent, samsCopy) = await SendUnencryptedAsync(frodo, sam, drive);

        await ReactAsync(frodo, sam, drive, sent);
        await frodo.Sync.DrainOutboxAsync();

        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0), "not queued");
        var after = await sam.Drives.Reader.GetFileHeaderAsync(drive.Alias, samsCopy);
        Assert.That(after.Content!.FileMetadata.ReactionPreview?.Reactions.Values.Select(r => (r.ReactionContent, r.Count)),
            Is.EqualTo(new[] { (Thumbsup, 1) }), "on Sam's copy, with no inbox to process");
    }

    [Test]
    public async Task AReactionToAFileThatIsNotThereWaitsInTheInboxRatherThanBeRefused()
    {
        // In a group another member's reaction can reach Sam before the file's own send does.  Here Sam's copy is gone for
        // good, which looks the same to the reaction: it waits in the inbox, as every reaction did, and isn't given up on
        var (frodo, sam, drive) = await ArrangeAsync();
        var (sent, samsCopy) = await SendUnencryptedAsync(frodo, sam, drive);
        var samsHeader = await sam.Drives.Reader.GetFileHeaderAsync(drive.Alias, samsCopy);
        var gone = await sam.Drives.Writer.HardDeleteBatch(drive.Alias, new HardDeleteBatchRequestV2
        {
            Files = [new FileVersionTagV2 { FileId = samsCopy, VersionTag = samsHeader.Content!.FileMetadata.VersionTag }]
        });
        Assert.That(gone.StatusCode, Is.EqualTo(HttpStatusCode.OK), gone.Error?.Content);

        await ReactAsync(frodo, sam, drive, sent);
        await frodo.Sync.DrainOutboxAsync();

        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(1), "queued, for the inbox to apply once the file is there");
    }

    [Test]
    public async Task WhileTheInboxHoldsAFileItsReactionWaitsBehindIt()
    {
        var (frodo, sam, drive) = await ArrangeAsync(filesGoUnsealed: true);
        var (sent, uniqueId) = await SendFileThatWaitsAsync(frodo, sam, drive);

        await ReactAsync(frodo, sam, drive, sent);
        await frodo.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(2), "the reaction waits behind its file");

        await sam.Sync.ProcessInboxAsync(drive);
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0));
        var samsCopy = await HeaderByUniqueIdAsync(sam, uniqueId, drive);
        Assert.That(samsCopy.FileMetadata.ReactionPreview?.Reactions.Values.Select(r => (r.ReactionContent, r.Count)),
            Is.EqualTo(new[] { (Thumbsup, 1) }), "the file written, then reacted to, in the order they came");
    }

    [Test]
    public async Task WhileTheInboxHoldsAFileAReadReceiptWaitsBehindItAndIsMarkedWhenTheInboxIsDrained()
    {
        // Sam's receipt for Frodo's file arrives while Frodo's inbox holds a file of Sam's: it waits, and the inbox marks it
        var (frodo, sam, drive) = await ArrangeAsync(filesGoUnsealed: true);
        var (sent, samsCopy) = await SendUnencryptedAsync(frodo, sam, drive);
        await SendFileThatWaitsAsync(sam, frodo, drive);

        var receipt = await sam.Drives.Writer.SendReadReceipt(drive.Alias, [samsCopy]);
        Assert.That(receipt.StatusCode, Is.EqualTo(HttpStatusCode.OK), receipt.Error?.Content);
        await sam.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(frodo, drive), Is.EqualTo(2), "queued behind the file");

        await frodo.Sync.ProcessInboxAsync(drive);
        Assert.That(await InboxCountAsync(frodo, drive), Is.EqualTo(0));
        var history = await frodo.Drives.Reader.GetTransferHistoryAsync(drive.Alias, sent.FileId);
        Assert.That(history.Content!.GetHistoryItem(sam.Identity)?.ReadByRecipientTimestamp, Is.Not.Null, "marked from the inbox");
    }

    [Test]
    public async Task OnceTheInboxIsDrainedNothingMoreOfTheseGoesIn()
    {
        var (frodo, sam, drive) = await ArrangeAsync(filesGoUnsealed: true);
        var (sent, uniqueId) = await SendFileThatWaitsAsync(frodo, sam, drive);
        await ReactAsync(frodo, sam, drive, sent);
        await frodo.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(2), "precondition: the file and its reaction wait");
        await sam.Sync.ProcessInboxAsync(drive);
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0), "precondition: drained");

        // Sam's receipt for it, and Frodo's delete of it: neither is queued now
        var samsCopy = (await HeaderByUniqueIdAsync(sam, uniqueId, drive)).FileId;
        var receipt = await sam.Drives.Writer.SendReadReceipt(drive.Alias, [samsCopy]);
        Assert.That(receipt.StatusCode, Is.EqualTo(HttpStatusCode.OK), receipt.Error?.Content);
        await sam.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(frodo, drive), Is.EqualTo(0), "the receipt is marked as it arrives");

        var delete = await frodo.Drives.Writer.SoftDeleteFile(drive.Alias, sent.FileId, [sam.Identity.DomainName]);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        await frodo.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0), "the delete is written as it arrives");
        Assert.That((await sam.Drives.Reader.GetFileHeaderAsync(drive.Alias, samsCopy)).Content?.FileState, Is.EqualTo(FileState.Deleted));
    }

    [Test]
    public async Task WhileTheInboxHoldsAFileItsDeleteWaitsBehindIt()
    {
        var (frodo, sam, drive) = await ArrangeAsync(filesGoUnsealed: true);
        var (sent, uniqueId) = await SendFileThatWaitsAsync(frodo, sam, drive);

        var delete = await frodo.Drives.Writer.SoftDeleteFile(drive.Alias, sent.FileId, [sam.Identity.DomainName]);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        await frodo.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(2), "the delete waits behind its file");

        await sam.Sync.ProcessInboxAsync(drive);
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0));
        Assert.That((await sam.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, drive.Alias)).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound), "written, then deleted: not written after its delete was dropped");
    }

    // ---------------------------------------------------------------------------------------------

    /// <param name="filesGoUnsealed">An encrypted file is sent as before servers sealed (<see cref="PeerFlow.SendUnsealedTo"/>)</param>
    private async Task<(OwnerSession Frodo, OwnerSession Sam, TargetDrive Drive)> ArrangeAsync(bool filesGoUnsealed = false)
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        const DrivePermission writeAndReact = DrivePermission.Write | DrivePermission.React;
        var drive = await PeerFlow.CreatePeerDriveAsync(frodo, sam, writeAndReact, recipientPermissionOnSenderDrive: writeAndReact,
            allowAnonymousReads: false);
        if (filesGoUnsealed)
        {
            PeerFlow.SendUnsealedTo(drive);
        }

        return (frodo, sam, drive);
    }

    /// <summary>Frodo's unencrypted file, sent to Sam and written to his drive at once: the upload, and Sam's copy's file id.</summary>
    private async Task<(CreateFileResult Sent, Guid SamsCopy)> SendUnencryptedAsync(OwnerSession frodo, OwnerSession sam, TargetDrive drive)
    {
        var uniqueId = Guid.NewGuid();
        var metadata = Metadata(uniqueId, "Frodo's");
        metadata.AllowDistribution = true;
        var upload = await frodo.Drives.Writer.CreateNewUnencryptedFile(drive.Alias, metadata,
            new UploadManifest { PayloadDescriptors = [] }, [], new TransitOptions { Recipients = [sam.Identity.DomainName] });
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        await frodo.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(0), "precondition: an unencrypted file is written at once");
        return (upload.Content!, (await HeaderByUniqueIdAsync(sam, uniqueId, drive)).FileId);
    }

    /// <summary>
    /// Frodo's encrypted file, whose key nobody sealed for Sam (arrange with <c>filesGoUnsealed</c>), so it waits in Sam's
    /// inbox for someone holding the drive's key: what Frodo then does to it must not overtake it.
    /// </summary>
    private async Task<(CreateFileResult Sent, Guid UniqueId)> SendFileThatWaitsAsync(OwnerSession frodo, OwnerSession sam, TargetDrive drive)
    {
        var uniqueId = Guid.NewGuid();
        var sent = await UploadEncryptedForAsync(frodo, sam, drive, uniqueId, "waits for Sam");
        await frodo.Sync.DrainOutboxAsync();
        Assert.That(await InboxCountAsync(sam, drive), Is.EqualTo(1), "precondition: the file waits");
        return (sent, uniqueId);
    }

    /// <summary>Frodo reacts to his own file and sends the reaction on to Sam; the outbox isn't drained.</summary>
    private static async Task ReactAsync(OwnerSession frodo, OwnerSession sam, TargetDrive drive, CreateFileResult file)
    {
        var reaction = await frodo.V1.Reactions.AddReaction(new AddReactionRequestRedux
        {
            File = new GlobalTransitIdFileIdentifier { TargetDrive = drive, GlobalTransitId = file.GlobalTransitId!.Value }.ToFileIdentifier(),
            Reaction = Thumbsup,
            TransitOptions = new ReactionTransitOptions { Recipients = [sam.Identity] }
        });
        Assert.That(reaction.StatusCode, Is.EqualTo(HttpStatusCode.OK), reaction.Error?.Content);
    }
}
