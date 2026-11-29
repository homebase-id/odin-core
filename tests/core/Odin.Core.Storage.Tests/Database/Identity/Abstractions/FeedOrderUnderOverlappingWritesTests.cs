using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Abstractions;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Storage.Factory;
using Odin.Core.Time;

namespace Odin.Core.Storage.Tests.Database.Identity.Abstractions;

/// <summary>
/// #2220: a reader that pages the change feed by its cursor sees every committed write, however the writers' transactions
/// overlapped. Postgres only: SQLite's writers already wait for each other (BEGIN IMMEDIATE).
/// </summary>
public class FeedOrderUnderOverlappingWritesTests : IocTestBase
{
    private readonly IntRange _allIntRange = new(start: 0, end: 1000);

#if RUN_POSTGRES_TESTS
    [Test]
    [TestCase(DatabaseType.Postgres)]
#endif
    public async Task AWriteThatCommitsAfterTheCursorPassedALaterOneIsStillSeen(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        var driveId = Guid.NewGuid();

        // Writer X starts first and stays open
        await using var scopeX = Services.BeginLifetimeScope();
        var x = SequentialGuid.CreateGuid();
        var y = SequentialGuid.CreateGuid();
        List<DriveMainIndexRecord> first, next;
        await using var reader = Services.BeginLifetimeScope();
        var queryBatch = reader.Resolve<QueryBatch>();
        var txX = await scopeX.Resolve<IdentityDatabase>().BeginStackedTransactionAsync();
        var xOpen = true;
        var writerY = Task.CompletedTask;
        try
        {
            await QueryBatchClockCacheTests.AddAsync(scopeX, driveId, x);
            await Task.Delay(50);

            // Writer Y starts later. Without the writer lock it commits first; with it, it waits for X
            writerY = Task.Run(async () =>
            {
                await using var scopeY = Services.BeginLifetimeScope();
                await QueryBatchClockCacheTests.AddAsync(scopeY, driveId, y);
            });

            // A reader pages the feed, past the hold-back window of anything written so far
            await Task.Delay((int)QueryBatch.HoldBackWindowMs + 500);
            QueryBatchCursor cursor;
            (first, _, cursor) = await queryBatch.QueryBatchAsync(driveId, 10, null, QueryBatchSortOrder.OldestFirst,
                QueryBatchSortField.AnyChangeDate, requiredSecurityGroup: _allIntRange);

            // X commits, Y gets through; the reader goes on from its cursor
            txX.Commit();
            xOpen = false;
            await txX.DisposeAsync();
            await writerY;
            await Task.Delay((int)QueryBatch.HoldBackWindowMs + 100);
            (next, _, _) = await queryBatch.QueryBatchAsync(driveId, 10, cursor, QueryBatchSortOrder.OldestFirst,
                QueryBatchSortField.AnyChangeDate, requiredSecurityGroup: _allIntRange);
        }
        finally
        {
            // A failure part way: X rolls back and lets Y through, so neither outlives the test
            if (xOpen)
            {
                await txX.DisposeAsync();
            }

            await writerY;
        }

        var (all, _, _) = await queryBatch.QueryBatchAsync(driveId, 10, null, QueryBatchSortOrder.OldestFirst,
            QueryBatchSortField.AnyChangeDate, requiredSecurityGroup: _allIntRange);
        var rows = string.Join(", ", all.Select(r => $"{(r.fileId == x ? "X" : "Y")} modified {r.modified.milliseconds} rowId {r.rowId}"));
        Assert.That(Ids(first).Concat(Ids(next)), Is.EquivalentTo(new[] { x, y }),
            $"paging by the cursor sees every committed row once: first page [{Name(first, x)}], next [{Name(next, x)}]; rows: {rows}");
    }

    private static string Name(List<DriveMainIndexRecord> page, Guid x) => string.Join(",", page.Select(r => r.fileId == x ? "X" : "Y"));

    private static List<Guid> Ids(List<DriveMainIndexRecord> records) => records.Select(r => r.fileId).ToList();
}
