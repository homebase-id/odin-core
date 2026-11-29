using System.Threading.Tasks;
using Autofac;
using Npgsql;
using NUnit.Framework;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Database.System.Connection;
using Odin.Core.Storage.Factory;

namespace Odin.Core.Storage.Tests.Database.Identity.Connection;

/// <summary>
/// #2220: on Postgres the identity database's commits don't wait for the WAL flush (synchronous_commit=off); the system
/// database's still do. The connection's own option wins over the database's default, which is set to flush here.
/// </summary>
public class PgsqlIdentityCommitTests : IocTestBase
{
#if RUN_POSTGRES_TESTS
    [Test]
    [TestCase(DatabaseType.Postgres)]
#endif
    public async Task OnlyTheIdentityDatabaseCommitsWithoutWaitingForTheFlush(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);

        // The test container's Postgres doesn't flush at commit to begin with: make its default the production one
        await using (var setup = Services.BeginLifetimeScope())
        {
            await using var cn = await setup.Resolve<ScopedSystemConnectionFactory>().CreateScopedConnectionAsync();
            await using var cmd = cn.CreateCommand();
            cmd.CommandText = "DO $$ BEGIN EXECUTE format('ALTER DATABASE %I SET synchronous_commit = on', current_database()); END $$;";
            await cmd.ExecuteNonQueryAsync();
        }
        NpgsqlConnection.ClearAllPools();

        await using var scope = Services.BeginLifetimeScope();

        var identity = await SettingAsync(scope.Resolve<ScopedIdentityConnectionFactory>());
        var system = await SettingAsync(scope.Resolve<ScopedSystemConnectionFactory>());
        Assert.That((identity, system), Is.EqualTo(("off", "on")), "synchronous_commit of the identity database, then the system database");
    }

    private static async Task<string> SettingAsync(IScopedConnectionFactory factory)
    {
        await using var cn = await factory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "SHOW synchronous_commit;";
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
