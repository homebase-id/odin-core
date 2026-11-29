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

namespace Odin.Core.Storage.Tests.Database.Identity.Abstractions;

/// <summary>
/// #2236: writer A inserts a newer file (a high rowId) and updates it in the same millisecond, so MAX(modified + 1, now)
/// stamps it one ahead of the clock, and commits; writer B then stamps an older file (a low rowId) from the clock and stays
/// open, a reader paging in between, so its cursor passes A's row. If B's stamp isn't past A's bumped one, B's row sorts
/// behind that cursor. Counted over many rounds, since the bump and the handoff lining up is likely, not certain.
/// </summary>
public class FeedClockBumpTests : IocTestBase
{
    private const int Rounds = 40;
    private readonly IntRange _allIntRange = new(start: 0, end: 1000);

    [Test]
    [TestCase(DatabaseType.Sqlite, true)]
    [TestCase(DatabaseType.Sqlite, false)]
#if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres, true)]
    [TestCase(DatabaseType.Postgres, false)]
#endif
    public async Task AWriteAfterARowBumpedAheadOfTheClockIsStillSeen(DatabaseType databaseType, bool queued)
    {
        await RegisterServicesAsync(databaseType);
        var missed = new List<string>();

        for (var round = 0; round < Rounds; round++)
        {
            var driveId = Guid.NewGuid();
            await using var reader = Services.BeginLifetimeScope();
            var queryBatch = reader.Resolve<QueryBatch>();

            // The old file, then a page that puts the reader's cursor on it
            var old = await QueryBatchClockCacheTests.AddAsync(reader, driveId);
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

                // A inserts its file and updates it in the same millisecond, the second stamp one ahead of the clock
                var a = await QueryBatchClockCacheTests.AddAsync(scopeA, driveId);
                var (_, aStamp) = await scopeA.Resolve<TableDriveMainIndex>().TestTouchAsync(driveId, a);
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
                await Task.Delay(5);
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

        Assert.That(missed, Is.Empty, $"{databaseType}, B {(queued ? "queued for the lock" : "began after A's commit")}: " +
                                      "B's update to the old file never reached the feed after A's row was bumped ahead of the clock");
    }

    private Task<(List<DriveMainIndexRecord>, bool, QueryBatchCursor)> PageAsync(QueryBatch queryBatch, Guid driveId,
        QueryBatchCursor cursor) =>
        queryBatch.QueryBatchAsync(driveId, 10, cursor, QueryBatchSortOrder.OldestFirst, QueryBatchSortField.AnyChangeDate,
            requiredSecurityGroup: _allIntRange);
}
