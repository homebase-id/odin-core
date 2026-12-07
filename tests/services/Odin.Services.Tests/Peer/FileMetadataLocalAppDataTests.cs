using System;
using System.Text.Json;
using NUnit.Framework;
using Odin.Core.Serialization;
using Odin.Services.DataSubscription.SendingHost;
using Odin.Services.Drives.DriveCore.Storage;

namespace Odin.Services.Tests.Peer;

/// <summary>
/// LocalAppMetadata never leaves the identity (#2187).  A feed push sends the sender's whole FileMetadata, and a
/// transfer's metadata, an inbox row and a deep copy of an incoming file are FileMetadata's JSON too, so it is kept
/// out of that JSON both ways.
/// </summary>
public class FileMetadataLocalAppDataTests
{
    [Test]
    public void FeedPush_DoesNotSendTheSendersLocalAppData()
    {
        var request = new UpdateFeedFileMetadataRequest
        {
            FileMetadata = new FileMetadata
            {
                GlobalTransitId = Guid.NewGuid(),
                AppData = new AppFileMetaData { Content = "the post" },
                LocalAppData = new LocalAppMetadata { Content = "the sender's own note", Tags = [Guid.NewGuid()] }
            }
        };

        // The outbox worker's Refit client and the receiving controller use System.Text.Json; check both option sets
        var odinJson = OdinSystemSerializer.Serialize(request);
        var defaultJson = JsonSerializer.Serialize(request);

        Assert.That(odinJson, Does.Contain("the post"));
        Assert.That(odinJson, Does.Not.Contain("localAppData").IgnoreCase);
        Assert.That(odinJson, Does.Not.Contain("the sender's own note"));
        Assert.That(defaultJson, Does.Not.Contain("localAppData").IgnoreCase);
    }

    [Test]
    public void FeedPushFromAnOlderSender_IsReceivedWithoutItsLocalAppData()
    {
        const string json = """
                            {
                              "fileMetadata": {
                                "appData": { "content": "the post" },
                                "localAppData": { "content": "the sender's own note" }
                              }
                            }
                            """;

        var request = OdinSystemSerializer.Deserialize<UpdateFeedFileMetadataRequest>(json);

        Assert.That(request!.FileMetadata.AppData.Content, Is.EqualTo("the post"));
        Assert.That(request.FileMetadata.LocalAppData, Is.Null);
    }
}
