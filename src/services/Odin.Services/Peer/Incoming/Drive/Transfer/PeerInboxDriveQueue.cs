using System;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;

namespace Odin.Services.Peer.Incoming.Drive.Transfer;

// Tenant-scoped singleton queue of inbox-drain requests.
// Producers (e.g. query-batch endpoints) call Enqueue with the driveId and their
// request-scoped IOdinContext; we gate on caller authorization and clone the
// context internally so the background job survives the request scope.
// PeerInboxProcessorBackgroundService drains via TryDequeue.
public sealed class PeerInboxDriveQueue(ILogger<PeerInboxDriveQueue> logger)
{
    public readonly record struct Request(Guid DriveId, IOdinContext OdinContext);

    private readonly Channel<Request> _channel = Channel.CreateUnbounded<Request>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });

    // The drives with a request waiting.  One is enough: the background drains the drive whoever asked, so a drive
    // that keeps asking (a burst past the inline limit, a drain that keeps failing) doesn't fill the channel.  Taken off
    // when its request is, so asking while the drive is being drained queues it again.
    private readonly ConcurrentDictionary<Guid, byte> _waiting = new();

    // Returns true if the request was enqueued, false if the caller is not authorized
    // to drive inbox processing on this drive. Inbox processing applies pending writes
    // (soft-delete, read-receipt, reactions) on behalf of the identity owner. Apps
    // authenticated to the owner's identity run as owner and pass IsOwner; guests
    // (YouAuth domain callers) do not. If a guest context were used, ProcessInboxAsync
    // would throw OdinSecurityException on the underlying storage call and
    // PeerInboxProcessor would mark the inbox item DeleteFromInbox — silently
    // dropping it. So we only accept owner-acting contexts with ReadWrite on the
    // target drive.
    public bool Enqueue(Guid driveId, IOdinContext odinContext)
    {
        if (!IsAuthorizedToDrain(driveId, odinContext))
        {
            logger.LogDebug(
                "PeerInboxDriveQueue.Enqueue skipped: caller {caller} not authorized for ReadWrite on drive {driveId} (isOwner={isOwner})",
                odinContext.Caller?.OdinId, driveId, odinContext.Caller?.IsOwner);
            return false;
        }

        if (_waiting.TryAdd(driveId, 0))
        {
            _channel.Writer.TryWrite(new Request(driveId, odinContext.Clone()));
        }

        return true;
    }

    public bool TryDequeue(out Request request)
    {
        if (!_channel.Reader.TryRead(out request))
        {
            return false;
        }

        _waiting.TryRemove(request.DriveId, out _);
        return true;
    }

    // Same gate that Enqueue uses. Exposed so the inline-drain helper
    // (InboxDrainOnQuery) can apply the identical check before calling
    // PeerInboxProcessor.ProcessInboxAsync directly. Inbox processing applies
    // pending writes (soft-delete, read-receipt, reactions) on behalf of the
    // identity owner. Apps authenticated to the owner's identity run as owner
    // and pass IsOwner; guests do not. Running this under a guest context would
    // throw OdinSecurityException on the underlying storage call and the
    // processor would mark the inbox item DeleteFromInbox — silently dropping it.
    public static bool IsAuthorizedToDrain(Guid driveId, IOdinContext odinContext)
    {
        if (odinContext?.Caller == null || odinContext.PermissionsContext == null)
        {
            return false;
        }

        return odinContext.Caller.IsOwner
               && odinContext.PermissionsContext.HasDrivePermission(driveId, DrivePermission.ReadWrite);
    }
}
