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
/// #2220: a reader that pages the change feed by its cursor must see every committed write, however the writers'
/// transactions overlapped. On Postgres a row's modified is its transaction's start time (NOW()), so a transaction that
/// starts first and commits last could land behind a cursor that already moved past a later row; the identity's writer
/// lock makes the later writer wait. SQLite's writers already wait for each other (BEGIN IMMEDIATE): Postgres only.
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
        var txX = await scopeX.Resolve<IdentityDatabase>().BeginStackedTransactionAsync();
        await AddAsync(scopeX, driveId, x);
        await Task.Delay(50);

        // Writer Y starts later. Without the writer lock it commits first; with it, it waits for X
        var y = SequentialGuid.CreateGuid();
        var writerY = Task.Run(async () =>
        {
            await using var scopeY = Services.BeginLifetimeScope();
            await AddAsync(scopeY, driveId, y);
        });
        await Task.WhenAny(writerY, Task.Delay(500));

        // A reader pages the feed, past the hold-back window of anything written so far
        await Task.Delay((int)QueryBatch.HoldBackWindowMs + 100);
        await using var reader = Services.BeginLifetimeScope();
        var queryBatch = reader.Resolve<QueryBatch>();
        var (first, _, cursor) = await queryBatch.QueryBatchAsync(driveId, 10, null, QueryBatchSortOrder.OldestFirst,
            QueryBatchSortField.AnyChangeDate, requiredSecurityGroup: _allIntRange);

        // X commits, Y gets through; the reader goes on from its cursor
        txX.Commit();
        await txX.DisposeAsync();
        await writerY;
        await Task.Delay((int)QueryBatch.HoldBackWindowMs + 100);
        var (next, _, _) = await queryBatch.QueryBatchAsync(driveId, 10, cursor, QueryBatchSortOrder.OldestFirst,
            QueryBatchSortField.AnyChangeDate, requiredSecurityGroup: _allIntRange);

        var (all, _, _) = await queryBatch.QueryBatchAsync(driveId, 10, null, QueryBatchSortOrder.OldestFirst,
            QueryBatchSortField.AnyChangeDate, requiredSecurityGroup: _allIntRange);
        var rows = string.Join(", ", all.Select(r => $"{(r.fileId == x ? "X" : "Y")} modified {r.modified.milliseconds} rowId {r.rowId}"));
        Assert.That(Ids(first).Concat(Ids(next)), Is.EquivalentTo(new[] { x, y }),
            $"paging by the cursor sees every committed row once: first page [{Name(first, x)}], next [{Name(next, x)}]; rows: {rows}");
    }

    private static string Name(List<DriveMainIndexRecord> page, Guid x) => string.Join(",", page.Select(r => r.fileId == x ? "X" : "Y"));

    private static async Task AddAsync(ILifetimeScope scope, Guid driveId, Guid fileId)
    {
        await scope.Resolve<MainIndexMeta>().TestAddEntryPassalongToUpsertAsync(driveId, fileId, Guid.NewGuid(), 1, 1,
            "sender", null, null, 0, userDate: new UnixTimeUtc(0), requiredSecurityGroup: 1, accessControlList: null,
            tagIdList: null, byteCount: 1, fileState: 1);
    }

    private static List<Guid> Ids(List<DriveMainIndexRecord> records) => records.Select(r => r.fileId).ToList();
}
