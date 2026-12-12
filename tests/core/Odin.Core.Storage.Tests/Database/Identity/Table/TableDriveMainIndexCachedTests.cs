using System;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Storage.Factory;

namespace Odin.Core.Storage.Tests.Database.Identity.Table;

public class TableDriveMainIndexCachedTests : IocTestBase
{
    [Test]
    [TestCase(false)]
#if RUN_REDIS_TESTS
    [TestCase(true)]
#endif
    public async Task ItShouldTestCachingFromAtoZ(bool redisEnabled)
    {
        await RegisterServicesAsync(DatabaseType.Sqlite, redisEnabled: redisEnabled);
        await using var scope = Services.BeginLifetimeScope();
        var tableDriveMainIndexCached = scope.Resolve<TableDriveMainIndexCached>();

        //
        // Get only
        //

        var driveId = Guid.NewGuid();
        var uniqueId = Guid.NewGuid();
        var uniqueId2 = Guid.NewGuid();

        {
            var records = await tableDriveMainIndexCached.GetAllByDriveIdAsync(driveId, TimeSpan.FromMilliseconds(2000));
            Assert.That(records.Count, Is.EqualTo(0));
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(0));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(1));
        }

        if (redisEnabled) WipeL1();

        {
            var records = await tableDriveMainIndexCached.GetAllByDriveIdAsync(driveId, TimeSpan.FromMilliseconds(2000));
            Assert.That(records.Count, Is.EqualTo(0));
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(1));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetByUniqueIdAsync(driveId, uniqueId2, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(2));
        }

        if (redisEnabled) WipeL1();

        // A miss is not stored (#2323): the same lookups of a missing file below read the database again
        {
            var record = await tableDriveMainIndexCached.GetByUniqueIdAsync(driveId, uniqueId2, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(3));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetByUniqueIdAsync(driveId, uniqueId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(4));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetByUniqueIdAsync(driveId, uniqueId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(5));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetByGlobalTransitIdAsync(driveId, uniqueId2, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(6));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetByGlobalTransitIdAsync(driveId, uniqueId2, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(7));
        }

        if (redisEnabled) WipeL1();

        var globalTransitId = Guid.NewGuid();

        {
            var record = await tableDriveMainIndexCached.GetByGlobalTransitIdAsync(driveId, globalTransitId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(8));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetByGlobalTransitIdAsync(driveId, globalTransitId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(9));
        }

        if (redisEnabled) WipeL1();

        var fileId = Guid.NewGuid();

        {
            var record = await tableDriveMainIndexCached.GetAsync(driveId, fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(10));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetAsync(driveId, fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(11));
        }

        if (redisEnabled) WipeL1();

        //
        // Insert and Get
        //

        var item1 = new DriveMainIndexRecord()
        {
            driveId = driveId,
            fileId = fileId,
            uniqueId = uniqueId,
            globalTransitId = globalTransitId,
            fileType = 7,
            dataType = 42,
            archivalStatus = 0,
            historyStatus = 1,
            requiredSecurityGroup = 44,
            hdrEncryptedKeyHeader = """{"guid1": "123e4567-e89b-12d3-a456-426614174000", "guid2": "987f6543-e21c-45d6-b789-123456789abc"}""",
            hdrVersionTag = SequentialGuid.CreateGuid(),
            hdrAppData = """{"myAppData": "123e4567-e89b-12d3-a456-426614174000"}""",
            hdrReactionSummary = """{"reactionSummary": "123e4567-e89b-12d3-a456-426614174000"}""",
            hdrServerData = """ {"serverData": "123e4567-e89b-12d3-a456-426614174000"}""",
            hdrTransferHistory = """{"TransferStatus": "123e4567-e89b-12d3-a456-426614174000"}""",
            hdrFileMetaData = """{"fileMetaData": "123e4567-e89b-12d3-a456-426614174000"}""",
            hdrTmpDriveAlias = SequentialGuid.CreateGuid(),
            hdrTmpDriveType = SequentialGuid.CreateGuid()
        };

        var item2 = new DriveMainIndexRecord()
        {
            driveId = Guid.NewGuid(),
            fileId = Guid.NewGuid(),
            uniqueId = Guid.NewGuid(),
            globalTransitId = Guid.NewGuid(),
            fileType = 7,
            dataType = 42,
            archivalStatus = 0,
            historyStatus = 1,
            requiredSecurityGroup = 44,
            hdrEncryptedKeyHeader = """{"guid1": "123e4567-e89b-12d3-a456-426614174000", "guid2": "987f6543-e21c-45d6-b789-123456789abc"}""",
            hdrVersionTag = SequentialGuid.CreateGuid(),
            hdrAppData = """{"myAppData": "123e4567-e89b-12d3-a456-426614174000"}""",
            hdrReactionSummary = """{"reactionSummary": "123e4567-e89b-12d3-a456-426614174000"}""",
            hdrServerData = """ {"serverData": "123e4567-e89b-12d3-a456-426614174000"}""",
            hdrTransferHistory = """{"TransferStatus": "123e4567-e89b-12d3-a456-426614174000"}""",
            hdrFileMetaData = """{"fileMetaData": "123e4567-e89b-12d3-a456-426614174000"}""",
            hdrTmpDriveAlias = SequentialGuid.CreateGuid(),
            hdrTmpDriveType = SequentialGuid.CreateGuid()
        };

        await tableDriveMainIndexCached.InsertAsync(item1);
        await tableDriveMainIndexCached.InsertAsync(item2);

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetAsync(driveId, fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(12));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetAsync(driveId, fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(2));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(12));
        }

        if (redisEnabled) WipeL1();

        {
            var records = await tableDriveMainIndexCached.GetAllByDriveIdAsync(driveId, TimeSpan.FromMilliseconds(2000));
            Assert.That(records.Count, Is.EqualTo(1));
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(2));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(13));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetByUniqueIdAsync(driveId, uniqueId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(2));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(14));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetByGlobalTransitIdAsync(driveId, globalTransitId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(2));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(15));
        }

        if (redisEnabled) WipeL1();

        //
        // Delete and Get
        //

        {
            var record = await tableDriveMainIndexCached.GetAsync(item2.driveId, item2.fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(2));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(16));
        }

        if (redisEnabled) WipeL1();

        await tableDriveMainIndexCached.DeleteAsync(item1.driveId, item1.fileId);

        {
            var record = await tableDriveMainIndexCached.GetAsync(driveId, fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(2));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(17));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetAsync(item2.driveId, item2.fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(3));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(17));
        }

        if (redisEnabled) WipeL1();

        {
            var records = await tableDriveMainIndexCached.GetAllByDriveIdAsync(driveId, TimeSpan.FromMilliseconds(2000));
            Assert.That(records.Count, Is.EqualTo(0));
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(3));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(18));
        }

        //
        // Updates and Get
        //
        await tableDriveMainIndexCached.InsertAsync(item1);

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetAsync(driveId, fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(3));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(19));
        }

        await tableDriveMainIndexCached.UpsertAllButReactionsAndTransferAsync(item1, Guid.NewGuid());

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetAsync(driveId, fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(3));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(20));
        }

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetAsync(driveId, fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(4));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(20));
        }

        await tableDriveMainIndexCached.UpdateReactionSummaryAsync(item1.driveId, item1.fileId, "foobar");

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetAsync(driveId, fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(4));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(21));
        }

        await tableDriveMainIndexCached.UpdateTransferSummaryAsync(item1.driveId, item1.fileId, "abnc");

        if (redisEnabled) WipeL1();

        {
            var record = await tableDriveMainIndexCached.GetAsync(driveId, fileId, TimeSpan.FromMilliseconds(2000));
            Assert.That(record, Is.Not.Null);
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(4));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(22));
        }

        //
        // GetDriveSize
        //

        if (redisEnabled) WipeL1();

        {
            var (count, size) = await tableDriveMainIndexCached.GetDriveSizeAsync(driveId, TimeSpan.FromMilliseconds(2000));
            Assert.That(count, Is.EqualTo(1));
            Assert.That(size, Is.EqualTo(0));
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(4));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(23));
        }

        if (redisEnabled) WipeL1();

        {
            var (count, size) = await tableDriveMainIndexCached.GetDriveSizeAsync(driveId, TimeSpan.FromMilliseconds(2000));
            Assert.That(count, Is.EqualTo(1));
            Assert.That(size, Is.EqualTo(0));
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(5));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(23));
        }

        if (redisEnabled) WipeL1();

        {
            var size = await tableDriveMainIndexCached.GetTotalSizeAllDrivesAsync(TimeSpan.FromMilliseconds(2000));
            Assert.That(size, Is.EqualTo(0));
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(5));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(24));
        }

        if (redisEnabled) WipeL1();

        {
            var size = await tableDriveMainIndexCached.GetTotalSizeAllDrivesAsync(TimeSpan.FromMilliseconds(2000));
            Assert.That(size, Is.EqualTo(0));
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(6));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(24));
        }

        await tableDriveMainIndexCached.DeleteAsync(item1.driveId, item1.fileId);
        await tableDriveMainIndexCached.InsertAsync(item1);

        if (redisEnabled) WipeL1();

        {
            var size = await tableDriveMainIndexCached.GetTotalSizeAllDrivesAsync(TimeSpan.FromMilliseconds(2000));
            Assert.That(size, Is.EqualTo(0));
            Assert.That(tableDriveMainIndexCached.Hits, Is.EqualTo(6));
            Assert.That(tableDriveMainIndexCached.Misses, Is.EqualTo(25));
        }
    }

    /// <summary>
    /// #2323: a file looked up before its row exists is found once it does, by file id, unique id and global transit id,
    /// though the insert's cache removes never ran, as when they are lost or have not yet reached this node. A
    /// remembered "no such file" refused writes to the file (500, 4101) and answered 404 for it.
    /// </summary>
    [Test]
    [TestCase(false)]
#if RUN_REDIS_TESTS
    [TestCase(true)]
#endif
    public async Task AFileLookedUpBeforeItsRowExistedIsFoundOnceItDoes(bool redisEnabled)
    {
        await RegisterServicesAsync(DatabaseType.Sqlite, redisEnabled: redisEnabled);
        await using var scope = Services.BeginLifetimeScope();
        var cached = scope.Resolve<TableDriveMainIndexCached>();
        var row = NewRecord(Guid.NewGuid(), SequentialGuid.CreateGuid());

        Assert.That(await cached.GetAsync(row.driveId, row.fileId), Is.Null, "by file id, before the row exists");
        Assert.That(await cached.GetByUniqueIdAsync(row.driveId, row.uniqueId!.Value), Is.Null, "by unique id, before");
        Assert.That(await cached.GetByGlobalTransitIdAsync(row.driveId, row.globalTransitId!.Value), Is.Null,
            "by global transit id, before");

        // Straight to the table: no cache removes
        Assert.That(await scope.Resolve<TableDriveMainIndex>().InsertAsync(row), Is.EqualTo(1), "rows inserted");
        if (redisEnabled) WipeL1();

        Assert.That((await cached.GetAsync(row.driveId, row.fileId))?.fileId, Is.EqualTo(row.fileId), "by file id, after");
        Assert.That((await cached.GetByUniqueIdAsync(row.driveId, row.uniqueId.Value))?.fileId, Is.EqualTo(row.fileId),
            "by unique id, after");
        Assert.That((await cached.GetByGlobalTransitIdAsync(row.driveId, row.globalTransitId.Value))?.fileId,
            Is.EqualTo(row.fileId), "by global transit id, after");
    }

    private static DriveMainIndexRecord NewRecord(Guid driveId, Guid fileId) => new()
    {
        driveId = driveId,
        fileId = fileId,
        uniqueId = Guid.NewGuid(),
        globalTransitId = Guid.NewGuid(),
        fileType = 7,
        dataType = 42,
        archivalStatus = 0,
        historyStatus = 1,
        requiredSecurityGroup = 44,
        hdrEncryptedKeyHeader = """{"guid1": "123e4567-e89b-12d3-a456-426614174000"}""",
        hdrVersionTag = SequentialGuid.CreateGuid(),
        hdrAppData = "{}",
        hdrReactionSummary = "{}",
        hdrServerData = "{}",
        hdrTransferHistory = "{}",
        hdrFileMetaData = "{}",
        hdrTmpDriveAlias = SequentialGuid.CreateGuid(),
        hdrTmpDriveType = SequentialGuid.CreateGuid()
    };
}
