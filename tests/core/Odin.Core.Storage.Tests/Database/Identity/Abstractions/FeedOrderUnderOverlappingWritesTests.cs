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
/// starts first and commits last could land behind a cursor that already moved past a later row.
/// SQLite serializes writers, so the overlap below can't happen there: Postgres only.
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

        // Writer Y starts later and commits first
        var y = SequentialGuid.CreateGuid();
        await using (var scopeY = Services.BeginLifetimeScope())
        {
            await AddAsync(scopeY, driveId, y);
        }

        // Past the hold-back window for Y's modified
        await Task.Delay((int)QueryBatch.HoldBackWindowMs + 100);

        // A reader pages the feed: it sees Y, its cursor passes Y
        await using var reader = Services.BeginLifetimeScope();
        var queryBatch = reader.Resolve<QueryBatch>();
        var (first, _, cursor) = await queryBatch.QueryBatchAsync(driveId, 10, null, QueryBatchSortOrder.OldestFirst,
            QueryBatchSortField.AnyChangeDate, requiredSecurityGroup: _allIntRange);
        Assert.That(Ids(first), Is.EqualTo(new[] { y }), "before X commits, the reader sees only Y");

        // X commits; the reader goes on from its cursor
        txX.Commit();
        await txX.DisposeAsync();
        await Task.Delay((int)QueryBatch.HoldBackWindowMs + 100);

        var (next, _, _) = await queryBatch.QueryBatchAsync(driveId, 10, cursor, QueryBatchSortOrder.OldestFirst,
            QueryBatchSortField.AnyChangeDate, requiredSecurityGroup: _allIntRange);
        var (all, _, _) = await queryBatch.QueryBatchAsync(driveId, 10, null, QueryBatchSortOrder.OldestFirst,
            QueryBatchSortField.AnyChangeDate, requiredSecurityGroup: _allIntRange);
        var times = string.Join(", ", all.Select(r => $"{(r.fileId == x ? "X" : "Y")} modified {r.modified.milliseconds} rowId {r.rowId}"));
        Assert.That(Ids(next), Is.EqualTo(new[] { x }), $"after X commits, the reader's next page must hold X; rows: {times}");
    }

    private static async Task AddAsync(ILifetimeScope scope, Guid driveId, Guid fileId)
    {
        await scope.Resolve<MainIndexMeta>().TestAddEntryPassalongToUpsertAsync(driveId, fileId, Guid.NewGuid(), 1, 1,
            "sender", null, null, 0, userDate: new UnixTimeUtc(0), requiredSecurityGroup: 1, accessControlList: null,
            tagIdList: null, byteCount: 1, fileState: 1);
    }

    private static List<Guid> Ids(List<DriveMainIndexRecord> records) => records.Select(r => r.fileId).ToList();
}
