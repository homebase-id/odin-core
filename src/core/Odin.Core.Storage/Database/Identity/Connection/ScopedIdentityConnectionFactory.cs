using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.Logging;
using Odin.Core.Storage.Factory;

namespace Odin.Core.Storage.Database.Identity.Connection;

#nullable enable

public class ScopedIdentityConnectionFactory(
    ILifetimeScope lifetimeScope,
    ILogger<ScopedIdentityConnectionFactory> logger,
    IIdentityDbConnectionFactory connectionFactory,
    DatabaseCounters counters,
    Guid identityId)
    : ScopedConnectionFactory<IIdentityDbConnectionFactory>(lifetimeScope, logger, connectionFactory, counters)
{
    private readonly string _writerLockSql = $"SELECT pg_advisory_xact_lock({WriterLockKey(identityId)});";

    /// <summary>
    /// On Postgres, one transaction per identity at a time, as SQLite's BEGIN IMMEDIATE gives: the lock is held to the
    /// commit, and SqlNow is the statement's time, after it, so a row's modified follows the order in which rows become
    /// visible and the change feed's cursor can't pass one that commits later (#2220).
    /// </summary>
    protected override async Task OnTransactionBegunAsync(DbConnection connection, DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (DatabaseType != DatabaseType.Postgres)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = _writerLockSql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The identity's advisory lock key; two identities sharing one only wait for each other</summary>
    private static long WriterLockKey(Guid identityId)
    {
        var bytes = identityId.ToByteArray();
        return BitConverter.ToInt64(bytes, 0) ^ BitConverter.ToInt64(bytes, 8);
    }
}
