using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Services.Background;
using Odin.Services.Base;
using Odin.Services.Drives.Management;
using Odin.Services.Peer.Incoming.Drive.Transfer.InboxStorage;

namespace Odin.Services.Peer.Incoming.Drive.Transfer;

// Inline inbox drain triggered by user-facing query endpoints. Lets a query
// response include peer data that arrived just before the query landed, without
// waiting for the background processor. Cheap on the empty-inbox hot path
// because GetReadyCountAsync is cache-backed.
//
// We bound the inline work to InlineBatchLimit so a query response time can't
// blow up on a large backlog. If the inbox holds more than that, we hand the
// overflow to PeerInboxProcessorBackgroundService and return; the next query
// (or any other drain trigger) will keep chipping away.
public sealed class InboxDrainOnQuery(
    TransitInboxBoxStorage transitInboxBoxStorage,
    PeerInboxProcessor peerInboxProcessor,
    PeerInboxDriveQueue peerInboxDriveQueue,
    IBackgroundServiceNotifier<PeerInboxProcessorBackgroundService> peerInboxProcessorNotifier,
    IDriveManager driveManager,
    ILogger<InboxDrainOnQuery> logger
    )
{
    public const int InlineBatchLimit = 50;

    public async Task DrainIfReadyAsync(Guid driveId, IOdinContext odinContext)
    {
        var handedOff = false;
        try
        {
            var drive = await driveManager.GetDriveAsync(driveId);
            if (drive == null)
            {
                return;
            }

            // Same auth gate PeerInboxDriveQueue.Enqueue uses: inbox processing applies
            // owner-level writes. Apps authenticated to the owner's identity run as owner
            // and pass; guests do not. Invoking ProcessInboxAsync under a guest context
            // would silently DeleteFromInbox the items (see comment on IsAuthorizedToDrain),
            // so skip the inline drain for guest callers and let an owner-acting query
            // (or any explicit /process-inbox call) do the work.
            if (!PeerInboxDriveQueue.IsAuthorizedToDrain(driveId, odinContext))
            {
                return;
            }

            var readyCount = await transitInboxBoxStorage.GetReadyCountAsync(driveId);
            if (readyCount <= 0)
            {
                return;
            }

            // Hand the overflow off first so the background can start working on it
            // while we do our inline pass.
            if (readyCount > InlineBatchLimit)
            {
                handedOff = true;
                await HandToBackgroundAsync(driveId, odinContext);
            }

            await peerInboxProcessor.ProcessInboxAsync(drive.TargetDriveInfo, odinContext, InlineBatchLimit);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to drain the inbox of drive {driveId}. {message}", driveId, e.Message);

            // Whatever it didn't get to goes to the background processor, as the overflow does: nothing else would
            // drain it before the next query or arrival.  Not thrown from: the queries calling this rely on that
            if (!handedOff)
            {
                try
                {
                    await HandToBackgroundAsync(driveId, odinContext);
                }
                catch (Exception handOff)
                {
                    logger.LogError(handOff, "Couldn't hand drive {driveId} to the background processor", driveId);
                }
            }
        }
    }

    private async Task HandToBackgroundAsync(Guid driveId, IOdinContext odinContext)
    {
        if (peerInboxDriveQueue.Enqueue(driveId, odinContext))
        {
            await peerInboxProcessorNotifier.NotifyWorkAvailableAsync();
        }
    }
}