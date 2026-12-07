using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MediatR;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Util;

namespace Odin.Services.DataSubscription.Follower
{
    /// <summary/>
    public class FollowerPerimeterService(IMediator mediator, IdentityDatabase db, IDriveManager driveManager)
    {
        /// <summary>
        /// Accepts the new or exiting follower by upserting a record to ensure
        /// the follower is notified of content changes.
        /// </summary>
        public async Task AcceptFollowerAsync(PerimeterFollowRequest request, IOdinContext odinContext)
        {
            //
            //TODO: where to store the request.ClientAuthToken ??
            // 

            if (request.NotificationType == FollowerNotificationType.AllNotifications)
            {
                // Created sample DeleteAndAddFollower() - take a look
                await using var trx = await db.BeginStackedTransactionAsync();
                await db.FollowsMeCached.DeleteByIdentityAsync(new OdinId(request.OdinId));
                await db.FollowsMeCached.InsertAsync(new FollowsMeRecord() { identity = request.OdinId, driveId = Guid.Empty });
                trx.Commit();
            }

            if (request.NotificationType == FollowerNotificationType.SelectedChannels)
            {
                OdinValidationUtils.AssertNotNull(request.Channels, nameof(request.Channels));

                //Valid the caller has access to the requested channels
                try
                {
                    //use try/catch since GetDriveId will throw an exception
                    //TODO: update PermissionContext with a better method
                    var drives = request.Channels.Select(chan => chan.Alias);
                    var allHaveReadAccess = drives.All(driveId =>
                        odinContext.PermissionsContext.HasDrivePermission(driveId, DrivePermission.Read));
                    if (!allHaveReadAccess)
                    {
                        throw new OdinSecurityException("Caller does not have read access to one or more channels");
                    }
                }
                catch
                {
                    throw new OdinSecurityException("Caller does not have read access to one or more channels");
                }

                // After the read check, so a caller learns nothing of a drive it can't read. By the drive here, not the
                // type the request carries: what is a channel is this identity's to say
                foreach (var channel in request.Channels)
                {
                    var drive = await driveManager.GetDriveAsync(channel.Alias);
                    OdinValidationUtils.AssertIsTrue(drive != null && FollowerService.IsFeedChannel(drive),
                        $"Drive {channel.Alias} is not a feed channel");
                }

                var followsMeRecords = new List<FollowsMeRecord>();

                foreach (var channel in request.Channels)
                {
                    followsMeRecords.Add(new FollowsMeRecord() { identity = request.OdinId, driveId = channel.Alias });
                }

                await db.FollowsMeCached.DeleteAndInsertManyAsync(new OdinId(request.OdinId), followsMeRecords);
            }

            await mediator.Publish(new NewFollowerNotification
            {
                Sender = (OdinId)request.OdinId,
                OdinContext = odinContext,
            });
        }

        /// <summary>
        /// Removes the caller from the list of followers so they no longer recieve updates
        /// </summary>
        /// <returns></returns>
        public async Task AcceptUnfollowRequestAsync(IOdinContext odinContext)
        {
            var follower = odinContext.Caller.OdinId;

            await db.FollowsMeCached.DeleteByIdentityAsync(new OdinId(follower));
        }
    }
}