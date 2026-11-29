using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Identity;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Abstractions;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Storage.Factory;

namespace Odin.Core.Storage.Tests.Database.Identity.Abstractions;

/// <summary>
/// Writer A stamps a newer file (a high rowId) as its last statement and commits; writer B then stamps an older file
/// (a low rowId) and stays open, a reader paging in between, so its cursor passes A's row. B's row must still reach the
/// feed. B either queued for the lock behind A or began right after A's commit; counted over many rounds, since the
/// timings lining up is likely, not certain.
/// <list type="bullet">
/// <item>#2234: B's stamp in A's millisecond. On SQLite a queued B sleeps before it retries (its busy handler), so only B
/// begun after A's commit shares it; the queued case stays as a check.</item>
/// <item>#2236 (<c>bumped</c>): A inserts its file and updates it 20 times in one batch, then once more as a write
/// does, so MAX(modified + 1, now) stamps it ahead of the clock, below which B, stamping from the clock, lands.
/// The reader pages once the clock has passed A's stamp, which the hold-back waits for.</item>
/// </list>
/// </summary>
public class FeedSameMillisecondTests : IocTestBase
{
    private const int Rounds = 40;
    private readonly IntRange _allIntRange = new(start: 0, end: 1000);

    [Test]
    [TestCase(DatabaseType.Sqlite, true, false)]
    [TestCase(DatabaseType.Sqlite, false, false)]
    [TestCase(DatabaseType.Sqlite, true, true)]
    [TestCase(DatabaseType.Sqlite, false, true)]
#if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres, true, false)]
    [TestCase(DatabaseType.Postgres, false, false)]
    [TestCase(DatabaseType.Postgres, true, true)]
    [TestCase(DatabaseType.Postgres, false, true)]
#endif
    public async Task AWriteAfterThePreviousWritersIsStillSeen(DatabaseType databaseType, bool queued, bool bumped)
    {
        await RegisterServicesAsync(databaseType);
        var missed = new List<string>();

        for (var round = 0; round < Rounds; round++)
        {
            var driveId = Guid.NewGuid();
            await using var reader = Services.BeginLifetimeScope();
            var queryBatch = reader.Resolve<QueryBatch>();

            // The old file and, unless A adds it, A's (a higher rowId), then a page that puts the reader's cursor past them
            var old = await QueryBatchClockCacheTests.AddAsync(reader, driveId);
            var a = bumped ? Guid.Empty : await QueryBatchClockCacheTests.AddAsync(reader, driveId);
            await Task.Delay(5);
            var (_, _, cursor) = await PageAsync(queryBatch, driveId, null);

            await using var scopeA = Services.BeginLifetimeScope();
            var txA = await scopeA.Resolve<IdentityDatabase>().BeginStackedTransactionAsync();
            var aOpen = true;
            var bStamped = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bMayCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writerB = Task.CompletedTask;
            Task StartWriterB() => Task.Run(async () =>
            {
                await using var scopeB = Services.BeginLifetimeScope();
                await using var txB = await scopeB.Resolve<IdentityDatabase>().BeginStackedTransactionAsync();
                var (_, stamp) = await scopeB.Resolve<TableDriveMainIndex>().TestTouchAsync(driveId, old);
                bStamped.SetResult(stamp);
                await bMayCommit.Task;
                txB.Commit();
            });

            try
            {
                if (queued)
                {
                    writerB = StartWriterB();
                    await Task.Delay(20);
                }

                // A stamps its file as its last statement and commits at once; bumped, it adds the file right before
                long aStamp;
                if (bumped)
                {
                    a = await QueryBatchClockCacheTests.AddAsync(scopeA, driveId);
                    var inserted = (await scopeA.Resolve<TableDriveMainIndex>().GetAsync(driveId, a)).modified.milliseconds;
                    await RunAheadAsync(scopeA, driveId, a);

                    (_, aStamp) = await scopeA.Resolve<TableDriveMainIndex>().TestTouchAsync(driveId, a);
                    var dbNow = await DatabaseNowAsync(scopeA, databaseType);
                    Assert.That(aStamp, Is.GreaterThan(dbNow),
                        $"round {round}: 21 updates ({inserted} to {aStamp}) must run A's row ahead of the database's clock ({dbNow})");
                }
                else
                {
                    (_, aStamp) = await scopeA.Resolve<TableDriveMainIndex>().TestTouchAsync(driveId, a);
                }

                txA.Commit();
                aOpen = false;
                await txA.DisposeAsync();
                if (!queued)
                {
                    writerB = StartWriterB();
                }

                // B stamps the old file and stays open; the reader pages, its cursor passing A's row
                // B failing before it stamps reports its own error, not a timeout
                await Task.WhenAny(bStamped.Task, writerB).WaitAsync(TimeSpan.FromSeconds(10));
                if (writerB.IsCompleted)
                {
                    await writerB;
                }

                var bStamp = await bStamped.Task;

                // Past A's stamp on the database's clock, as the hold-back keeps A's row back till then
                await Task.Delay(5);
                while (await DatabaseNowAsync(reader, databaseType) <= aStamp + 1)
                {
                    await Task.Delay(1);
                }

                var (first, _, afterFirst) = await PageAsync(queryBatch, driveId, cursor);
                Assert.That(first.Select(r => r.fileId), Does.Contain(a),
                    $"round {round}: the first page must hold A's row, or its cursor never passed it and the round proves nothing");

                bMayCommit.SetResult();
                await writerB;
                await Task.Delay(5);
                var (next, _, _) = await PageAsync(queryBatch, driveId, afterFirst);

                if (!first.Concat(next).Any(r => r.fileId == old))
                {
                    missed.Add($"round {round}: A stamped {aStamp}, B {bStamp}");
                }
            }
            finally
            {
                // A failure part way: A rolls back and B gets through, so neither outlives the round
                if (aOpen)
                {
                    await txA.DisposeAsync();
                }

                bMayCommit.TrySetResult();

                // Waits for B without throwing: an error B ran into here would hide the failure already on its way out
                await writerB.ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }

        Assert.That(missed, Is.Empty, $"{databaseType}, B {(queued ? "queued for the lock" : "began after A's commit")}" +
                                      $"{(bumped ? ", A's row bumped ahead of the clock" : "")}: " +
                                      "B's update to the old file never reached the feed");
    }

    /// <summary>
    /// 20 updates of the row's modified in one command, so the clock can't catch up between them: MAX(modified + 1, now)
    /// runs it about 20 ahead of the clock, on a busy test machine too
    /// </summary>
    private static async Task RunAheadAsync(ILifetimeScope scope, Guid driveId, Guid fileId)
    {
        await using var cn = await scope.Resolve<ScopedIdentityConnectionFactory>().CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();
        var update = $"UPDATE driveMainIndex SET modified = {cmd.SqlMax()}(driveMainIndex.modified + 1, {cmd.SqlNow()}) " +
                     "WHERE identityId = @identityId AND driveId = @driveId AND fileId = @fileId;";
        cmd.CommandText = string.Concat(Enumerable.Repeat(update, 20));
        cmd.AddParameter("@identityId", DbType.Binary, scope.Resolve<OdinIdentity>().IdentityId);
        cmd.AddParameter("@driveId", DbType.Binary, driveId);
        cmd.AddParameter("@fileId", DbType.Binary, fileId);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> DatabaseNowAsync(ILifetimeScope scope, DatabaseType databaseType)
    {
        await using var cn = await scope.Resolve<ScopedIdentityConnectionFactory>().CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = $"SELECT {CommandWrapperExtensions.SqlNow(databaseType)};";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private Task<(List<DriveMainIndexRecord>, bool, QueryBatchCursor)> PageAsync(QueryBatch queryBatch, Guid driveId,
        QueryBatchCursor cursor) =>
        queryBatch.QueryBatchAsync(driveId, 10, cursor, QueryBatchSortOrder.OldestFirst, QueryBatchSortField.AnyChangeDate,
            requiredSecurityGroup: _allIntRange);
}
