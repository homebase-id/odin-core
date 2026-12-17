#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Peer.Outgoing.Drive;

namespace Odin.Hosting.Tests.V2.Peer;

/// <summary>
/// An inbox row the server can't read (here, an instruction type it doesn't have, as four rows on a bleeding-edge
/// identity had) is logged and deleted; processing doesn't fail, and the item behind it lands
/// </summary>
[TestFixture]
public class InboxUnreadableItemTests : V2Fixture
{
    private const string UnreadableItemDeleted = "Inbox: deleting an item that can't be read";

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    // The behaviour under test: the server logs the item it deletes
    protected override IReadOnlyCollection<string> ToleratedErrorLogSubstrings => [UnreadableItemDeleted];

    [Test]
    public async Task AnUnreadableInboxItemIsDroppedAndTheItemBehindItLands()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var drive = await PeerFlow.CreatePeerDriveAsync(frodo, sam, DrivePermission.Write, "unreadable-inbox-item");
        var unreadable = Guid.NewGuid();
        await using (var scope = Host.GetTenantScope(sam.Identity.DomainName).BeginLifetimeScope())
        {
            // Through the cached table, as the server writes it; added an hour ago, so it is popped first
            await scope.Resolve<TableInboxCached>().InsertAsync(new InboxRecord
            {
                boxId = drive.Alias,
                fileId = unreadable,
                priority = 1,
                timeStamp = UnixTimeUtc.Now().AddMinutes(-60),
                value = $$"""{"id":"{{Guid.NewGuid()}}","instructionType":"handleIntroductions"}""".ToUtf8ByteArray()
            });
        }

        var metadata = SampleMetadataData.Create(fileType: 310, acl: AccessControlList.Connected);
        metadata.AllowDistribution = true;
        var send = await frodo.Drives.Writer.UploadNewMetadata(drive.Alias, metadata,
            transitOptions: new TransitOptions { Recipients = [sam.Identity] });
        Assert.That(send.StatusCode, Is.EqualTo(HttpStatusCode.OK), send.Error?.Content);
        await frodo.Sync.DrainOutboxAsync();
        await sam.Sync.ProcessInboxAsync(drive);

        var found = await sam.Drives.Reader.GetBatchAsync(drive.Alias, new QueryBatchRequest
        {
            QueryParams = new FileQueryParamsV1 { GlobalTransitId = [send.Content!.GlobalTransitId!.Value] },
            ResultOptionsRequest = new QueryBatchResultOptionsRequest { MaxRecords = 10 }
        });
        Assert.That(found.Content?.SearchResults.Count(), Is.EqualTo(1), "the item behind the unreadable one lands");
        await using (var scope = Host.GetTenantScope(sam.Identity.DomainName).BeginLifetimeScope())
        {
            Assert.That(await scope.Resolve<TableInbox>().GetAsync(unreadable), Is.Null, "the unreadable row is deleted");
        }
    }
}
