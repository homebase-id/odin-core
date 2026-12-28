using System;
using System.Linq;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Core.Util;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Mediator;

namespace Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox
{
    /// <summary>
    /// Services that manages items in a given Tenant's outbox
    /// </summary>
    public class PeerOutbox(IMediator mediator, TableOutbox tblOutbox, ILogger<PeerOutbox> logger)
    {
        /// <summary>
        /// Adds an item to be encrypted and moved to the outbox
        /// </summary>
        public async Task AddItemAsync(OutboxFileItem fileItem, bool useUpsert = false)
        {
            var record = new OutboxRecord()
            {
                driveId = fileItem.File.DriveId,
                recipient = fileItem.Recipient,
                fileId = fileItem.File.FileId,
                dependencyFileId = fileItem.DependencyFileId,
                type = (int)fileItem.Type,
                priority = fileItem.Priority,
                value = OdinSystemSerializer.Serialize(fileItem.State).ToUtf8ByteArray()
            };

            if (useUpsert)
            {
                await tblOutbox.UpsertAsync(record);
            }
            else
            {
                await tblOutbox.InsertAsync(record);
            }

            await mediator.Publish(new OutboxItemAddedNotification());
            PerformanceCounter.IncrementCounter($"Outbox Item Added {fileItem.Type}");
        }

        /// <summary>
        /// Drops the introductions and introducee connects still queued to <paramref name="recipient"/>: a disconnect or
        /// a withdrawn request ends what they would start.  They shared one outbox key with those notices until #1824,
        /// so the later notice replaced them (both kinds, on a withdrawal too); with a key per type it is done here.
        /// </summary>
        public async Task RemoveIntroductionNoticesAsync(OdinId recipient)
        {
            OutboxItemType[] types = [OutboxItemType.SendIntroduction, OutboxItemType.ConnectIntroducee];
            foreach (var type in types)
            {
                var file = RecipientNoticeKey.For(type, recipient);
                await tblOutbox.DeleteAsync(file.DriveId, file.FileId, recipient);
            }

            // Queued before #1824 under the one key all four notices shared; only an introduction notice goes. Can be
            // removed once no outbox holds a row from before that release.
            var driveId = SystemDriveConstants.TransientTempDrive.Alias;
            var legacy = await tblOutbox.GetAsync(driveId, recipient.ToHashId(), recipient);
            if (legacy != null && types.Contains((OutboxItemType)legacy.type))
            {
                await tblOutbox.DeleteAsync(driveId, legacy.fileId, recipient);
            }
        }

        /// <summary>
        /// Drops the item still queued of <paramref name="file"/> for <paramref name="recipient"/>, a send or an update, when
        /// there is one.  One a worker has already taken is sent all the same.
        /// </summary>
        public async Task RemoveItemAsync(InternalDriveFileId file, OdinId recipient)
        {
            await tblOutbox.DeleteAsync(file.DriveId, file.FileId, recipient);
        }

        public async Task MarkCompleteAsync(Guid marker)
        {
            await tblOutbox.CompleteAndRemoveAsync(marker);

            PerformanceCounter.IncrementCounter("Outbox Mark Complete");
        }

        /// <summary>
        /// Add and item back the queue due to a failure
        /// </summary>
        public async Task MarkFailureAsync(Guid marker, UnixTimeUtc nextRun)
        {
            await tblOutbox.CheckInAsCancelledAsync(marker, nextRun);

            PerformanceCounter.IncrementCounter("Outbox Mark Failure");
        }

        /// <summary>
        /// Put an item back in the queue because the recipient asked us to retry later; this does not
        /// count as an attempt.
        /// </summary>
        public async Task MarkDeferredAsync(Guid marker, UnixTimeUtc nextRun)
        {
            await tblOutbox.CheckInAsDeferredAsync(marker, nextRun);

            PerformanceCounter.IncrementCounter("Outbox Mark Deferred");
        }

        public async Task<int> RecoverDeadAsync(UnixTimeUtc time)
        {
            var recovered = await tblOutbox.RecoverCheckedOutDeadItemsAsync(time);

            PerformanceCounter.IncrementCounter("Outbox Recover Dead");

            return recovered;
        }

        /// <summary>
        /// Brings items whose retry backoff puts them in the future forward to now. See
        /// <see cref="TableOutbox.BringForwardScheduledItemsAsync"/> — this is a "send now" kick,
        /// not part of normal processing.
        /// </summary>
        public async Task<int> BringForwardScheduledItemsAsync()
        {
            return await tblOutbox.BringForwardScheduledItemsAsync();
        }

        public async Task<RedactedOutboxFileItem> GetItemAsync(Guid driveId, Guid fileId, OdinId recipient)
        {
            var record = await tblOutbox.GetAsync(driveId, fileId, recipient);
            return OutboxRecordToFileItem(record)?.Redacted();
        }

        public async Task<OutboxFileItem> GetNextItemAsync()
        {
            var record = await tblOutbox.CheckOutItemAsync();
            var item = OutboxRecordToFileItem(record);
            if (null != item)
            {
                PerformanceCounter.IncrementCounter("Outbox Item Checkout");
            }

            return item;
        }

        /// <summary>Whether the outbox holds any item for <paramref name="file"/>: a send, an update or anything else</summary>
        public async Task<bool> HasAnyItemForFileAsync(InternalDriveFileId file)
        {
            var records = await tblOutbox.GetAsync(file.DriveId, file.FileId);
            return records?.Count > 0;
        }

        /// <summary>
        /// Whether the caller's send from the transient drive is still waiting in the outbox: the one its result event will
        /// name (<see cref="Files.PeerSendResultNotification"/>), to <paramref name="recipient"/>'s drive
        /// <paramref name="driveId"/>.  Not pending once the outbox is done with it, delivered or not.  With no
        /// <paramref name="sentVersionTag"/> (a client that lost its upload's answer), any of the caller's sends of the file.
        /// </summary>
        public async Task<PeerSendStatus> GetTransientSendStatusAsync(OdinId recipient, Guid driveId, Guid globalTransitId,
            Guid? sentVersionTag, IOdinContext odinContext)
        {
            var records = await tblOutbox.GetByDriveAndRecipientAsync(SystemDriveConstants.TransientTempDrive.Alias, recipient);
            var record = records
                .Where(r => SendResultToOf(r)?.Matches(odinContext, driveId, globalTransitId, sentVersionTag) == true)
                .OrderBy(r => r.nextRunTime.milliseconds)
                .FirstOrDefault();
            if (record == null)
            {
                return new PeerSendStatus();
            }

            var sending = record.checkOutStamp != null;
            return new PeerSendStatus
            {
                Pending = true,
                Sending = sending,
                Attempts = record.checkOutCount,
                NextAttempt = sending ? null : record.nextRunTime
            };
        }

        // Only who hears how a row's send went: a row that won't read is no one's send, not a failed lookup
        private Files.PeerSendResultTarget SendResultToOf(OutboxRecord record)
        {
            try
            {
                return OdinSystemSerializer.Deserialize<SendResultOnly>(record.value.ToStringFromUtf8Bytes())?.SendResultTo;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Outbox row {rowId} doesn't read; skipped in a send status lookup", record.rowId);
                return null;
            }
        }

        private class SendResultOnly
        {
            public Files.PeerSendResultTarget SendResultTo { get; init; }
        }

        /// <summary>
        /// Gets the status of the specified Drive
        /// </summary>
        public async Task<OutboxDriveStatus> GetOutboxStatusAsync(Guid driveId)
        {
            var (totalCount, poppedCount, utc) = await tblOutbox.OutboxStatusDriveAsync(driveId);
            return new OutboxDriveStatus
            {
                CheckedOutCount = poppedCount,
                TotalItems = totalCount,
                NextItemRun = utc
            };
        }


        /// <summary>
        /// Get time until the next scheduled item should run (if any).
        /// </summary>
        public async Task<TimeSpan?> NextRunAsync()
        {
            var nextRun = await tblOutbox.NextScheduledItemAsync();
            if (nextRun == null)
            {
                return null;
            }

            UnixTimeUtc dt = nextRun.Value;
            var now = UnixTimeUtc.Now();
            if (dt < now)
            {
                return TimeSpan.Zero;
            }

            return TimeSpan.FromMilliseconds(dt.milliseconds - now.milliseconds);
        }

        private static OutboxFileItem OutboxRecordToFileItem(OutboxRecord record)
        {
            if (null == record)
            {
                return null;
            }

            OutboxItemState state;
            state = OdinSystemSerializer.DeserializeOrThrow<OutboxItemState>(record.value.ToStringFromUtf8Bytes());

            var item = new OutboxFileItem
            {
                File = new InternalDriveFileId()
                {
                    DriveId = record.driveId,
                    FileId = record.fileId
                },

                Recipient = (OdinId)record.recipient,
                Priority = record.priority,
                AddedTimestamp = record.created,
                Type = (OutboxItemType)record.type,

                AttemptCount = record.checkOutCount,
                Marker = record.checkOutStamp.GetValueOrDefault(),
                State = state,
                CorrelationId = record.correlationId,
            };

            return item;
        }
    }
}