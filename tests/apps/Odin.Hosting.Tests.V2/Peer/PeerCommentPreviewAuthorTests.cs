#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core.Storage;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer.Outgoing.Drive;

namespace Odin.Hosting.Tests.V2.Peer;

/// <summary>
/// The comment entries in a post's reaction preview name the comment's author, not whoever last touched the comment.
/// </summary>
[TestFixture]
public class PeerCommentPreviewAuthorTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [Test]
    public async Task PreviewNamesTheCommenter_AfterThePostOwnerReactsToTheComment()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var drive = await PeerFlow.CreatePeerDriveAsync(sam, frodo, DrivePermission.Read | DrivePermission.Comment, "channel",
            allowAnonymousReads: false);
        var post = await AppFileUploads.SeedTextFileAsync(frodo, drive, "Frodo's post", AccessControlList.Connected);

        var commentFileId = await SendCommentAsync(sam, frodo, drive, post, AccessControlList.Connected);
        await AssertPreviewEntryAsync(frodo, drive, post.FileId, commentFileId, sam.Identity.DomainName, "after the comment landed");

        var react = await new DriveGroupReactionV2Client(frodo.Identity, frodo.Factory, FileSystemType.Comment)
            .AddReactionAsync(drive.Alias, commentFileId, ":heart:");
        Assert.That(react.StatusCode, Is.EqualTo(HttpStatusCode.OK), react.Error?.Content);

        await AssertPreviewEntryAsync(frodo, drive, post.FileId, commentFileId, sam.Identity.DomainName, "after the post owner reacted");
    }

    private static async Task<Guid> SendCommentAsync(OwnerSession sender, OwnerSession postOwner, TargetDrive drive,
        CreateFileResult post, AccessControlList acl)
    {
        var metadata = SampleMetadataData.CreateWithContent(fileType: 101, $"{sender.Identity}'s comment", acl);
        metadata.AllowDistribution = true;
        metadata.ReferencedFile = new GlobalTransitIdFileIdentifier { GlobalTransitId = post.GlobalTransitId!.Value, TargetDrive = drive };
        var create = await new DriveWriterV2Client(sender.Identity, sender.Factory, FileSystemType.Comment).CreateNewUnencryptedFile(
            SystemDriveConstants.TransientTempDrive.Alias, metadata, new UploadManifest { PayloadDescriptors = [] }, [],
            transitOptions: new TransitOptions
                { IsTransient = true, Recipients = [postOwner.Identity.DomainName], RemoteTargetDrive = drive });
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.OK), create.Error?.Content);
        await sender.Sync.DrainOutboxAsync();
        await postOwner.Sync.ProcessInboxAsync(drive);

        var query = await postOwner.Drives.Reader.GetBatchAsync(drive.Alias, new QueryBatchRequest
        {
            QueryParams = new FileQueryParamsV1 { TargetDrive = drive, GlobalTransitId = [create.Content!.GlobalTransitId!.Value] },
            ResultOptionsRequest = new QueryBatchResultOptionsRequest { MaxRecords = 10, IncludeMetadataHeader = true }
        }, FileSystemType.Comment);
        Assert.That(query.StatusCode, Is.EqualTo(HttpStatusCode.OK), query.Error?.Content);
        return query.Content!.SearchResults.Single().FileId;
    }

    private static async Task AssertPreviewEntryAsync(OwnerSession owner, TargetDrive drive, Guid postFileId,
        Guid commentFileId, string expectedAuthor, string when)
    {
        var header = await owner.Drives.Reader.GetFileHeaderAsync(drive.Alias, postFileId);
        Assert.That(header.StatusCode, Is.EqualTo(HttpStatusCode.OK), header.Error?.Content);
        var entry = header.Content!.FileMetadata.ReactionPreview.Comments.Single();
        Assert.That(entry.OdinId, Is.EqualTo(expectedAuthor), $"preview author {when}");
        Assert.That(entry.FileId, Is.EqualTo(commentFileId), $"preview file id {when}");
    }
}
