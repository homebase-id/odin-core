using System;
using NUnit.Framework;
using Odin.Core.Serialization;
using Odin.Services.DataSubscription.SendingHost;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;

namespace Odin.Services.Tests.Peer;

/// <summary>
/// FileMetadata.ForPeer clears what is the identity's own from metadata sent to a peer or sent by one (#2187)
/// </summary>
public class FileMetadataForPeerTests
{
    [Test]
    public void FeedPush_SendsNeitherTheSendersLocalAppDataNorItsFileIds()
    {
        var metadata = new FileMetadata(new InternalDriveFileId(Guid.NewGuid(), Guid.NewGuid()))
        {
            GlobalTransitId = Guid.NewGuid(),
            AppData = new AppFileMetaData { Content = "the post" },
            LocalAppData = new LocalAppMetadata { Content = "the sender's own note", Tags = [Guid.NewGuid()] }
        };
        var senderFile = metadata.File;

        // What SendUnencryptedFeedFileOutboxWorkerAsync.SendFile puts on the wire
        var json = OdinSystemSerializer.Serialize(new UpdateFeedFileMetadataRequest { FileMetadata = metadata.ForPeer() });

        Assert.That(json, Does.Contain("the post"));
        Assert.That(json, Does.Not.Contain("the sender's own note"));
        Assert.That(json, Does.Not.Contain(senderFile.FileId.ToString()));
        Assert.That(json, Does.Not.Contain(senderFile.DriveId.ToString()));
    }

    [Test]
    public void FeedPushFromAnOlderSender_IsTakenWithoutItsLocalAppData()
    {
        const string json = """
                            {
                              "fileMetadata": {
                                "appData": { "content": "the post" },
                                "localAppData": { "content": "the sender's own note" }
                              }
                            }
                            """;

        // What FeedDistributionPerimeterService.AcceptUpdatedFileMetadataAsync does first with a push
        var request = OdinSystemSerializer.Deserialize<UpdateFeedFileMetadataRequest>(json)!;
        request.FileMetadata.ForPeer();

        Assert.That(request.FileMetadata.AppData.Content, Is.EqualTo("the post"));
        Assert.That(request.FileMetadata.LocalAppData, Is.Null);
    }
}
