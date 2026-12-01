using System;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Storage.Database;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Storage.Factory;
using Odin.Core.Storage.Tests.Database.Identity.Abstractions;

namespace Odin.Core.Storage.Tests.Database.Identity.Table;

#nullable enable

/// <summary>
/// #2226: once a write has committed, another connection reads the new row from the database, so a cached read must
/// not answer the old one. A write's cache removes ran only after its COMMIT returned; on SQLite a COMMIT that runs a
/// WAL checkpoint returns well after other connections see it, and in that time header reads answered the old version.
/// Writes outside a transaction get the same: a statement clears the cache before and after it, and a write that opens
/// its own transaction is joined to one the cached table opens.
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
        // A post-commit action registered before the write holds the transaction between its COMMIT and its removes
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

    [Test]
    [TestCase(DatabaseType.Sqlite, false)]
#if RUN_REDIS_TESTS
    [TestCase(DatabaseType.Sqlite, true)]
#endif
#if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres, false)]
#endif
    public async Task ACachedReadOnceAStatementOutsideATransactionHasCommittedGetsTheNewRow(DatabaseType databaseType,
        bool redisEnabled)
    {
        // The statement commits by itself; the write reads through the cache before it returns
        await RegisterServicesAsync(databaseType, redisEnabled: redisEnabled);
        await using var scope = Services.BeginLifetimeScope();
        var table = scope.Resolve<TableKeyValue>();
        var cached = new KeyValueWrites(table, scope.Resolve<IIdentityTransactionalCacheFactory>());
        var key = Guid.NewGuid().ToByteArray();

        await table.UpsertAsync(new KeyValueRecord { key = key, data = [1] });
        Assert.That((await cached.GetAsync(key))!.data, Is.EqualTo(new byte[] { 1 }), "the row before the write, now cached");

        var seen = await cached.WriteStatementAsync(async () =>
        {
            await table.UpsertAsync(new KeyValueRecord { key = key, data = [2] });
            if (redisEnabled)
            {
                WipeL1(); // the entry then comes from Redis, which another node would read
            }
            return await cached.GetAsync(key);
        }, key);

        Assert.That(seen!.data, Is.EqualTo(new byte[] { 2 }), "a cached read once the statement has committed, before it returns");
    }

    [Test]
    [TestCase(DatabaseType.Sqlite, false)]
#if RUN_REDIS_TESTS
    [TestCase(DatabaseType.Sqlite, true)]
#endif
#if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres, false)]
#endif
    public async Task ACachedReadOnceAWriteWithItsOwnTransactionHasCommittedGetsTheNewRow(DatabaseType databaseType,
        bool redisEnabled)
    {
        // The write opens its own transaction, joined to one the cached table opens; a post-commit action registered
        // before the removes holds it between its COMMIT and them
        await RegisterServicesAsync(databaseType, redisEnabled: redisEnabled);
        var key = Guid.NewGuid().ToByteArray();

        await using var reader = Services.BeginLifetimeScope();
        var readerTable = reader.Resolve<TableKeyValue>();
        await readerTable.UpsertAsync(new KeyValueRecord { key = key, data = [1] });
        var cached = new KeyValueWrites(readerTable, reader.Resolve<IIdentityTransactionalCacheFactory>());
        Assert.That((await cached.GetAsync(key))!.data, Is.EqualTo(new byte[] { 1 }), "the row before the write, now cached");

        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var writerScope = Services.BeginLifetimeScope();
        var writerTable = writerScope.Resolve<TableKeyValue>();
        var writes = new KeyValueWrites(writerTable, writerScope.Resolve<IIdentityTransactionalCacheFactory>());
        var writer = Task.Run(() => writes.WriteWithTransactionAsync(async () =>
        {
            writerScope.Resolve<ScopedIdentityConnectionFactory>().AddPostCommitAction(async () =>
            {
                committed.SetResult();
                await release.Task;
            });
            return await writerTable.UpsertAsync(new KeyValueRecord { key = key, data = [2] });
        }, key));

        try
        {
            await Task.WhenAny(committed.Task, writer).Unwrap().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(committed.Task.IsCompleted, Is.True, "the writer reached its post-commit actions");

            await using var other = Services.BeginLifetimeScope();
            var otherTable = other.Resolve<TableKeyValue>();
            Assert.That((await otherTable.GetAsync(key)).data, Is.EqualTo(new byte[] { 2 }), "the committed row, from the database");

            if (redisEnabled)
            {
                WipeL1(); // the entry then comes from Redis, which another node would read
            }
            var seen = await new KeyValueWrites(otherTable, other.Resolve<IIdentityTransactionalCacheFactory>()).GetAsync(key);
            Assert.That(seen!.data, Is.EqualTo(new byte[] { 2 }), "a cached read once the write has committed");
        }
        finally
        {
            release.TrySetResult();
            await writer;
        }
    }

    /// <summary>A cached table whose write the test makes</summary>
    private sealed class KeyValueWrites(TableKeyValue table, IIdentityTransactionalCacheFactory cacheFactory)
        : AbstractTableCaching(cacheFactory, nameof(KeyValueWrites), nameof(KeyValueWrites))
    {
        public Task<KeyValueRecord?> GetAsync(byte[] key) =>
            Cache.GetOrSetAsync<KeyValueRecord?>(key.ToHexString(), async _ => await table.GetAsync(key), DefaultTtl);

        public Task<T> WriteStatementAsync<T>(Func<Task<T>> write, byte[] key) => WriteAsync(write, () => Invalidate(key));

        public Task<T> WriteWithTransactionAsync<T>(Func<Task<T>> write, byte[] key) =>
            WriteInTransactionAsync(write, () => Invalidate(key));

        private Task Invalidate(byte[] key) => Cache.InvalidateAsync([Cache.CreateRemoveByKeyAction(key.ToHexString())]);
    }
}
