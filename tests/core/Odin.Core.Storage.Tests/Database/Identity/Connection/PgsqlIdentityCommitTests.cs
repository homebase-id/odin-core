using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Database.System.Connection;
using Odin.Core.Storage.Factory;

namespace Odin.Core.Storage.Tests.Database.Identity.Connection;

/// <summary>
/// #2220: on Postgres the identity database's connections turn off waiting for the WAL flush (synchronous_commit, set by
/// the client); the system database's leave the server's setting as it is.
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
        await using var scope = Services.BeginLifetimeScope();

        var identity = await SettingAsync(scope.Resolve<ScopedIdentityConnectionFactory>());
        var system = await SettingAsync(scope.Resolve<ScopedSystemConnectionFactory>());
        Assert.That(identity, Is.EqualTo("off client"), "the identity database's synchronous_commit and where it came from");
        Assert.That(system, Does.Not.EndWith(" client"), "the system database's synchronous_commit and where it came from");
    }

    private static async Task<string> SettingAsync(IScopedConnectionFactory factory)
    {
        await using var cn = await factory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT setting || ' ' || source FROM pg_settings WHERE name = 'synchronous_commit';";
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
