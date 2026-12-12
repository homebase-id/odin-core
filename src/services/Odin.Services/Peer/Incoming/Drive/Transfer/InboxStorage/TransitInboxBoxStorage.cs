using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Core.Util;
using Odin.Services.Drives;

namespace Odin.Services.Peer.Incoming.Drive.Transfer.InboxStorage
{
    /// <summary>
    /// Manages items incoming to a DI that have not yet been processed (pre-inbox)
    /// </summary>
    public class TransitInboxBoxStorage(
        TableInboxCached tableInboxCached,
        TableInbox tableInboxUncached,
        ILogger<TransitInboxBoxStorage> logger)
    {
        public async Task AddAsync(TransferInboxItem item)
        {
            item.AddedTimestamp = UnixTimeUtc.Now();

            var state = OdinSystemSerializer.Serialize(item).ToUtf8ByteArray();
            await tableInboxCached.InsertAsync(new InboxRecord() { boxId = item.DriveId, fileId = item.FileId, priority = 1, value = state });

            PerformanceCounter.IncrementCounter("Inbox Item Added");
        }

        /// <summary>
        /// Returns the cached count of items ready to be processed (not yet popped) for the given drive.
        /// This is a cheap cache-guarded check: on the hot path (empty inbox), it returns 0 from the
        /// in-memory FusionCache with zero DB calls. Use this before deciding whether to call
        /// ProcessInboxAsync — if it returns 0, skip processing entirely and avoid all the overhead
        /// of the full inbox pop/decrypt/write pipeline.
        /// </summary>
        public async Task<int> GetReadyCountAsync(Guid driveId)
        {
            return await tableInboxCached.GetReadyCountAsync(driveId);
        }

        public async Task<InboxStatus> GetStatusAsync(Guid driveId)
        {
            var p = await tableInboxCached.PopStatusSpecificBoxAsync(driveId);

            return new InboxStatus
            {
                TotalItems = p.totalCount,
                PoppedCount = p.poppedCount,
                OldestItemTimestamp = p.oldestItemTime,
            };
        }


        public async Task<InboxStatus> GetPendingCountAsync(Guid driveId)
        {
            var p = await tableInboxCached.PopStatusSpecificBoxAsync(driveId);
            return new InboxStatus()
            {
                TotalItems = p.totalCount,
                PoppedCount = p.poppedCount,
                OldestItemTimestamp = p.oldestItemTime,
            };
        }

        /// <summary>
        /// Pops the drive's next items.  A row that can't be read is logged and deleted, and the next one popped instead:
        /// left in place it would fail every call that pops it, for every item behind it.  Reading does no I/O, so what it
        /// throws is about the row (e.g. an instruction type this server doesn't have), and reading it again would fail the
        /// same way.
        /// </summary>
        public async Task<List<TransferInboxItem>> GetPendingItemsAsync(Guid driveId, int batchSize)
        {
            while (true)
            {
                var records = await tableInboxCached.PopSpecificBoxAsync(driveId, batchSize == 0 ? 1 : batchSize);
                if (records.Count == 0)
                {
                    return [];
                }

                var items = new List<TransferInboxItem>(records.Count);
                var unreadable = new List<Guid>();
                foreach (var record in records)
                {
                    try
                    {
                        items.Add(FromRecord(record));
                    }
                    catch (Exception e)
                    {
                        logger.LogError(e,
                            "Inbox: deleting an item that can't be read; files it staged or streamed stay behind. Drive: " +
                            "{driveId}, file: {fileId}, added: {added}, correlation id: {correlationId}",
                            record.boxId, record.fileId, record.timeStamp, record.correlationId);
                        unreadable.Add(record.fileId);
                    }
                }

                if (unreadable.Count > 0)
                {
                    // Not MarkCompleteAsync, which throws unless exactly one row goes
                    var deleted = await tableInboxCached.PopCommitListAsync(records[0].popStamp.GetValueOrDefault(), driveId, unreadable);
                    if (deleted != unreadable.Count)
                    {
                        logger.LogWarning("Inbox: deleted {deleted} of {unreadable} items that can't be read on drive {driveId}",
                            deleted, unreadable.Count, driveId);
                    }

                    PerformanceCounter.IncrementCounter("Inbox Item Unreadable");
                }

                if (items.Count > 0)
                {
                    PerformanceCounter.IncrementCounter("Inbox Item Checkout");
                    return items;
                }
            }
        }

        /// <summary>The item an inbox row holds; the row's columns are authoritative for its place in the inbox.</summary>
        public static TransferInboxItem FromRecord(InboxRecord r)
        {
            var item = OdinSystemSerializer.Deserialize<TransferInboxItem>(r.value.ToStringFromUtf8Bytes());

            item.Priority = r.priority;
            item.AddedTimestamp = r.timeStamp;
            item.DriveId = r.boxId;
            item.FileId = r.fileId;
            item.Marker = r.popStamp.GetValueOrDefault();
            item.CorrelationId = r.correlationId;

            return item;
        }

        public async Task<int> MarkCompleteAsync(InternalDriveFileId file, Guid marker)
        {
            int n = await tableInboxCached.PopCommitListAsync(marker, file.DriveId, [file.FileId]);

            if (n != 1)
            {
                logger.LogError("Failed to mark inbox record complete. File:{file}.  Marker:{marker}", file, marker);
                throw new OdinSystemException("Hum, unable to mark the inbox record as completed, aborting");
            }

            logger.LogDebug("Mark inbox record complete. File:{file}.  Marker:{marker}", file, marker);

            PerformanceCounter.IncrementCounter("Inbox Mark Complete");

            return n;
        }

        public async Task<int> MarkFailureAsync(InternalDriveFileId file, Guid marker)
        {
            int n = await tableInboxCached.PopCancelListAsync(marker, file.DriveId, [file.FileId]);
            PerformanceCounter.IncrementCounter("Inbox Mark Failure");
            return n;
        }

        public async Task<int> RecoverDeadAsync(UnixTimeUtc time)
        {
            var recovered = await tableInboxCached.PopRecoverDeadAsync(time);
            PerformanceCounter.IncrementCounter("Inbox Recover Dead");
            return recovered;
        }

        // Returns every fileId the inbox table currently holds for this drive (any pop state).
        // The orphan scanner uses this as the "pending" set: every staging file on disk whose
        // fileId is NOT in this set, and whose age is past the orphan threshold, is a leak from
        // a buggy cleanup path.
        //
        // Goes through the uncached TableInbox on purpose: the cached wrapper only memoizes
        // per-drive ready-counts, not individual fileIds. A stale snapshot of "which fileIds
        // are pending" could classify a freshly-committed (and not-yet-cleaned-up) row as still
        // pending, hiding the very leak we're trying to catch.
        public async Task<HashSet<Guid>> GetPendingFileIdsAsync(Guid driveId)
        {
            var ids = await tableInboxUncached.GetPendingFileIdsForBoxAsync(driveId);
            return ids.ToHashSet();
        }
    }
}