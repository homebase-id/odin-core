#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Storage;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Services.Peer.Outgoing.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.FileSystem.Base.Upload;

namespace Odin.Hosting.Tests.V2.Peer;

/// <summary>
/// A comment a peer sent to another identity's channel, as its sender's client follows it there: the version tags its
/// sends give the author's copy, and the tombstone its sender reads back over peer once either side deleted it
/// (chat-kmp #3214).
/// </summary>
[TestFixture]
public class PeerCommentTombstoneTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [Test]
    public async Task ItsSenderReadsTheTombstoneOverPeer_AfterTheAuthorDeletesTheirComment()
    {
        var c = await ArrangeAsync();

        var delete = await new DriveWriterV2Client(c.Frodo.Identity, c.Frodo.Factory, FileSystemType.Comment)
            .SoftDeleteFile(c.Drive.Alias, (await FrodosCopyAsync(c)).FileId);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);

        await AssertSamReadsTheTombstoneAsync(c);
    }

    [Test]
    public async Task ItsSenderReadsTheTombstoneOverPeer_AfterDeletingTheirCommentNamingTheirLastWritesTag()
    {
        var c = await ArrangeAsync();

        // An edit by global transit id: the tag it answers is the one the author's copy takes
        var metadata = SampleMetadataData.CreateWithContent(fileType: 101, "Sam's edit", AccessControlList.Connected);
        metadata.AllowDistribution = true;
        metadata.ReferencedFile = c.Post;
        metadata.VersionTag = c.LandedTag;
        var edit = await new DriveWriterV2Client(c.Sam.Identity, c.Sam.Factory, FileSystemType.Comment)
            .UpdatePeerFileByGlobalTransitId(c.Frodo.Identity, c.Drive.Alias, c.CommentGtid,
                new FileUpdateInstructionSetV2
                {
                    TransferIv = ByteArrayUtil.GetRndByteArray(16),
                    Manifest = new UploadManifest { PayloadDescriptors = [] }
                }, metadata, []);
        Assert.That(edit.StatusCode, Is.EqualTo(HttpStatusCode.OK), edit.Error?.Content);
        await DeliverAsync(c);
        var edited = await FrodosCopyAsync(c);
        Assert.That(edited.FileMetadata.AppData.Content, Is.EqualTo("Sam's edit"), "the edit landed");
        Assert.That(edited.FileMetadata.VersionTag, Is.EqualTo(edit.Content!.NewVersionTag),
            "the edit's newVersionTag is the author's copy's tag");

        // The delete names it
        var delete = await new DrivePeerWriterV2Client(c.Sam.Identity, c.Sam.Factory, FileSystemType.Comment)
            .SendDeleteRequestOverPeer(c.Frodo.Identity, c.Drive, c.CommentGtid, edit.Content.NewVersionTag);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        await DeliverAsync(c);

        await AssertSamReadsTheTombstoneAsync(c);
    }

    private async Task<Arranged> ArrangeAsync()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var drive = await PeerFlow.CreatePeerDriveAsync(sam, frodo, DrivePermission.Read | DrivePermission.Comment, "channel",
            allowAnonymousReads: false);
        var post = await AppFileUploads.SeedTextFileAsync(frodo, drive, "Frodo's post", AccessControlList.Connected);
        var postFile = new GlobalTransitIdFileIdentifier { GlobalTransitId = post.GlobalTransitId!.Value, TargetDrive = drive };

        // Sam's comment, sent through his transient drive
        var metadata = SampleMetadataData.CreateWithContent(fileType: 101, "Sam's comment", AccessControlList.Connected);
        metadata.AllowDistribution = true;
        metadata.ReferencedFile = postFile;
        var create = await new DriveWriterV2Client(sam.Identity, sam.Factory, FileSystemType.Comment).CreateNewUnencryptedFile(
            SystemDriveConstants.TransientTempDrive.Alias, metadata, new UploadManifest { PayloadDescriptors = [] }, [],
            transitOptions: new TransitOptions { IsTransient = true, Recipients = [frodo.Identity.DomainName], RemoteTargetDrive = drive });
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.OK), create.Error?.Content);

        var c = new Arranged(frodo, sam, drive, postFile, create.Content!.GlobalTransitId!.Value, Guid.Empty);
        await DeliverAsync(c);
        var landed = await FrodosCopyAsync(c);

        // The create's newVersionTag is Sam's transient copy's; the author's copy takes a tag of its own, which only the
        // create's send result (peerSendResult's versionTag) reports
        Assert.That(landed.FileMetadata.VersionTag, Is.Not.EqualTo(create.Content.NewVersionTag),
            "the create's newVersionTag is not the author's copy's");
        return c with { LandedTag = landed.FileMetadata.VersionTag };
    }

    private static async Task DeliverAsync(Arranged c)
    {
        await c.Sam.Sync.DrainOutboxAsync();
        await c.Frodo.Sync.ProcessInboxAsync(c.Drive);
    }

    private static async Task<SharedSecretEncryptedFileHeader> FrodosCopyAsync(Arranged c)
    {
        var query = await c.Frodo.Drives.Reader.GetBatchAsync(c.Drive.Alias, ByGtid(c), FileSystemType.Comment);
        Assert.That(query.StatusCode, Is.EqualTo(HttpStatusCode.OK), query.Error?.Content);
        return query.Content!.SearchResults.Single();
    }

    // As the sender's client asks: over peer, in the comment file system, active and deleted
    private static async Task AssertSamReadsTheTombstoneAsync(Arranged c)
    {
        Assert.That((await FrodosCopyAsync(c)).FileState, Is.EqualTo(FileState.Deleted), "the author's copy is deleted");

        var query = await c.Sam.Drives.Peer.QueryBatchAsync(c.Frodo.Identity, c.Drive.Alias, ByGtid(c), FileSystemType.Comment);
        Assert.That(query.StatusCode, Is.EqualTo(HttpStatusCode.OK), query.Error?.Content);
        Assert.That(query.Content!.SearchResults.Select(r => r.FileState), Is.EqualTo(new[] { FileState.Deleted }),
            "the comment's sender reads its tombstone over peer");
    }

    private static QueryBatchRequest ByGtid(Arranged c) => new()
    {
        QueryParams = new FileQueryParamsV1
        {
            TargetDrive = c.Drive, GlobalTransitId = [c.CommentGtid], FileState = [FileState.Active, FileState.Deleted]
        },
        ResultOptionsRequest = new QueryBatchResultOptionsRequest { MaxRecords = 10, IncludeMetadataHeader = true }
    };

    private record Arranged(OwnerSession Frodo, OwnerSession Sam, TargetDrive Drive, GlobalTransitIdFileIdentifier Post,
        Guid CommentGtid, Guid LandedTag);
}
