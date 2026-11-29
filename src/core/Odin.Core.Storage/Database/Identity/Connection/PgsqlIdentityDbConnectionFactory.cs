using Odin.Core.Storage.Factory.Pgsql;

namespace Odin.Core.Storage.Database.Identity.Connection;

#nullable enable

/// <summary>
/// The identity database's commits don't wait for the WAL flush (synchronous_commit=off), as SQLite's synchronous=NORMAL
/// doesn't: a power loss or OS crash can lose the last commits (about 0.6 s of them), not the database's consistency.
/// With the identity's writer lock (<see cref="ScopedIdentityConnectionFactory"/>) a flush per commit, taken in turn,
/// made its writes several times slower (#2220). The system database keeps flushing.
/// </summary>
public class PgsqlIdentityDbConnectionFactory(string connectionString)
    : AbstractPgsqlDbConnectionFactory(connectionString, "-c synchronous_commit=off"), IIdentityDbConnectionFactory
{
}
