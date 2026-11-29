using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Database.System.Connection;
using Odin.Core.Storage.Factory;

namespace Odin.Core.Storage.Tests.Database.Identity.Connection;

/// <summary>
/// #2220: on Postgres an identity database transaction commits without waiting for the WAL flush (SET LOCAL
/// synchronous_commit); a system database transaction, and the identity database outside one, keep the server's setting.
/// </summary>
public class PgsqlIdentityCommitTests : IocTestBase
{
#if RUN_POSTGRES_TESTS
    [Test]
    [TestCase(DatabaseType.Postgres)]
#endif
    public async Task OnlyAnIdentityTransactionCommitsWithoutWaitingForTheFlush(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await using var scope = Services.BeginLifetimeScope();
        var identity = scope.Resolve<ScopedIdentityConnectionFactory>();
        var system = scope.Resolve<ScopedSystemConnectionFactory>();

        var inIdentityTransaction = await SettingAsync(identity, inTransaction: true);
        var outsideOne = await SettingAsync(identity, inTransaction: false);
        var inSystemTransaction = await SettingAsync(system, inTransaction: true);

        Assert.That(inIdentityTransaction, Is.EqualTo("off session"), "an identity transaction: synchronous_commit and its source");
        Assert.That(new[] { outsideOne, inSystemTransaction }, Has.None.EndsWith(" session"),
            "outside an identity transaction, and in a system one, the server's setting");
    }

    private static async Task<string> SettingAsync(IScopedConnectionFactory factory, bool inTransaction)
    {
        await using var cn = await factory.CreateScopedConnectionAsync();
        await using var tx = inTransaction ? await cn.BeginStackedTransactionAsync() : null;
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT setting || ' ' || source FROM pg_settings WHERE name = 'synchronous_commit';";
        var setting = (string)(await cmd.ExecuteScalarAsync())!;
        tx?.Commit();
        return setting;
    }
}
