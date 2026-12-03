using System;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Abstractions;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Storage.Factory;
using Odin.Core.Time;

namespace Odin.Core.Storage.Tests.Database.Identity.Abstractions;

/// <summary>A header write counts its file's whole size once it commits, for the storage quota (#2253)</summary>
public class MainIndexMetaAddedBytesTests : IocTestBase
{
    [Test]
    [TestCase(DatabaseType.Sqlite, false)]
    #if RUN_REDIS_TESTS
    [TestCase(DatabaseType.Sqlite, true)]
    #endif
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres, false)]
    #endif
    public async Task AHeaderWriteAddsItsSizeOnceCommitted(DatabaseType databaseType, bool redisEnabled)
    {
        await RegisterServicesAsync(databaseType, redisEnabled: redisEnabled);
        await using var scope = Services.BeginLifetimeScope();
        var db = scope.Resolve<IdentityDatabase>();
        var metaIndex = scope.Resolve<MainIndexMeta>();
        var tblDriveMainIndex = scope.Resolve<TableDriveMainIndex>();
        var counter = scope.Resolve<IAddedBytesCounter>();

        var start = await counter.GetAsync(IdentityId);
        Assert.That(start, Is.Not.Null);
        async Task<long?> AddedAsync() => await counter.GetAsync(IdentityId) - start;

        var (driveId, fileId) = (Guid.NewGuid(), Guid.NewGuid());
        await metaIndex.TestAddEntryPassalongToUpsertAsync(driveId, fileId, null, 1, 1, "s", null, null, 1,
            UnixTimeUtc.Now(), 1, null, null, 1000);
        Assert.That(await AddedAsync(), Is.EqualTo(1000), "a new file: its size");

        var record = await tblDriveMainIndex.GetAsync(driveId, fileId);
        record.byteCount = 400;
        await metaIndex.BaseUpsertEntryZapZapAsync(record, newFile: false);
        Assert.That(await AddedAsync(), Is.EqualTo(1400), "an overwrite: its whole size, 400, on top");

        await using (await db.BeginStackedTransactionAsync())
        {
            record = await tblDriveMainIndex.GetAsync(driveId, fileId);
            record.byteCount = 5000;
            await metaIndex.BaseUpsertEntryZapZapAsync(record, newFile: false);
            Assert.That(await AddedAsync(), Is.EqualTo(1400), "not before the commit");
        } // disposed without Commit(): rolled back

        Assert.That(await AddedAsync(), Is.EqualTo(1400), "a rolled-back write: nothing");
    }
}
