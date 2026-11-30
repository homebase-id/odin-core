using System;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Storage.Factory;
using Odin.Core.Storage.Tests.Database.Identity.Abstractions;

namespace Odin.Core.Storage.Tests.Database.Identity.Table;

/// <summary>
/// #2226: once a write has committed, another connection reads the new row from the database, so a cached read must
/// not answer the old one. A write's cache removes ran only after its COMMIT returned; on SQLite a COMMIT that runs a
/// WAL checkpoint returns well after other connections see it, and in that time header reads answered the old version.
/// Here a post-commit action registered before the write holds the transaction in that window.
/// </summary>
public class CachedRowAfterCommitTests : IocTestBase
{
    [Test]
    [TestCase(DatabaseType.Sqlite, false)]
#if RUN_REDIS_TESTS
    [TestCase(DatabaseType.Sqlite, true)]
#endif
#if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres, false)]
#endif
    public async Task ACachedReadAfterTheCommitGetsTheNewRow(DatabaseType databaseType, bool redisEnabled)
    {
        await RegisterServicesAsync(databaseType, redisEnabled: redisEnabled);
        var driveId = Guid.NewGuid();

        await using var reader = Services.BeginLifetimeScope();
        var fileId = await QueryBatchClockCacheTests.AddAsync(reader, driveId);
        var before = await reader.Resolve<TableDriveMainIndexCached>().GetAsync(driveId, fileId);
        Assert.That(before!.hdrReactionSummary, Is.Not.EqualTo("new"), "the row before the write, now cached");

        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var writerScope = Services.BeginLifetimeScope();
        var writer = Task.Run(async () =>
        {
            await using var tx = await writerScope.Resolve<IdentityDatabase>().BeginStackedTransactionAsync();
            // Registered before the write's own, so it runs first after COMMIT and holds the rest back
            tx.AddPostCommitAction(async () =>
            {
                committed.SetResult();
                await release.Task;
            });
            await writerScope.Resolve<TableDriveMainIndexCached>().UpdateReactionSummaryAsync(driveId, fileId, "new");
            tx.Commit();
        });

        try
        {
            await Task.WhenAny(committed.Task, writer).Unwrap().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(committed.Task.IsCompleted, Is.True, "the writer reached its post-commit actions");

            await using var other = Services.BeginLifetimeScope();
            var inDatabase = await other.Resolve<TableDriveMainIndex>().GetAsync(driveId, fileId);
            Assert.That(inDatabase.hdrReactionSummary, Is.EqualTo("new"), "the committed row, read from the database");

            if (redisEnabled)
            {
                WipeL1(); // the entry then comes from Redis, which another node would read
            }
            var cached = await other.Resolve<TableDriveMainIndexCached>().GetAsync(driveId, fileId);
            Assert.That(cached!.hdrReactionSummary, Is.EqualTo("new"), "a cached read once the write has committed");
        }
        finally
        {
            release.TrySetResult();
            await writer;
        }
    }
}
