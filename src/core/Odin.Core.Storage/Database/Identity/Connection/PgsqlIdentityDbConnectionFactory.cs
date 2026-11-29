using Npgsql;
using Odin.Core.Storage.Factory.Pgsql;

namespace Odin.Core.Storage.Database.Identity.Connection;

#nullable enable

public class PgsqlIdentityDbConnectionFactory(string connectionString)
    : AbstractPgsqlDbConnectionFactory(WithoutWaitingForTheFlush(connectionString)), IIdentityDbConnectionFactory
{
    /// <summary>
    /// The identity database's commits don't wait for Postgres to flush the WAL to disk (synchronous_commit=off), as
    /// SQLite's synchronous=NORMAL doesn't. With the identity's writer lock (<see cref="ScopedIdentityConnectionFactory"/>,
    /// #2220) an identity's commits run one at a time, so a flush each, about 70 ms on an HDD, made its writes 4-5x slower.
    /// The cost: a power loss or OS crash (not a crash of this process) can lose the last commits, up to about 0.6 s of
    /// them; the database stays consistent. The system database keeps flushing at every commit.
    /// </summary>
    internal static string WithoutWaitingForTheFlush(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        builder.Options = string.IsNullOrWhiteSpace(builder.Options)
            ? "-c synchronous_commit=off"
            : $"{builder.Options} -c synchronous_commit=off";
        return builder.ConnectionString;
    }
}
