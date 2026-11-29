using System;
using System.Data.Common;
using System.Diagnostics;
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
    private readonly string _beginSql =
        $"SELECT pg_advisory_xact_lock({WriterLockKey(identityId)}); " +
        "SELECT pg_sleep((1000 - EXTRACT(MICROSECONDS FROM clock_timestamp())::int % 1000) / 1e6); " +
        "SET LOCAL synchronous_commit TO OFF;";

    /// <summary>
    /// On Postgres, one transaction per identity at a time, as SQLite's BEGIN IMMEDIATE gives: the lock is held to the
    /// commit, and SqlNow is the statement's time, after it, so a row's modified follows the order in which rows become
    /// visible and the change feed's cursor doesn't pass one that commits later (#2220).
    /// </summary>
    /// <remarks>
    /// <para>The transaction then commits without waiting for the WAL flush, as SQLite's synchronous=NORMAL doesn't: with
    /// the lock, an identity's commits run in turn, and a flush each made its writes several times slower on an HDD. A
    /// crash of the database server, the OS or the power can lose the last commits (about 0.6 s of them), never the
    /// database's consistency, so a write already answered (a peer's inbox item included) may be gone after one.</para>
    /// <para>With the lock, the transaction waits until the database's clock, which stamps the rows, leaves the
    /// millisecond it got the lock in: on Postgres the pg_sleep after the lock (it sleeps whole milliseconds, so about
    /// 1.25 ms, now and then more), on SQLite a poll of SQLite's now (at most 1 ms). The writer before
    /// it has committed by then, so every stamp from here on is in a later millisecond than any committed row's, and a
    /// reader's cursor, built from committed rows, can't pass a write still open. Without it, a writer stamping an older
    /// row (a lower rowId) in the millisecond the previous one committed sorted behind a cursor already past that one
    /// (#2234). A row the +1 of rapid updates pushed ahead of the clock isn't waited for (#2236).</para>
    /// <para>The lock is the transaction's first statement, so a REPEATABLE READ one takes its snapshot before it waits;
    /// the ones there are only read (inbox status, export), which may then read what was there before the wait.</para>
    /// </remarks>
    protected override async Task OnTransactionBegunAsync(DbConnection connection, DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (DatabaseType != DatabaseType.Postgres)
        {
            // SQLite: BEGIN IMMEDIATE holds the write lock by now
            await WaitUntilSqliteNowMovesOnAsync(connection, transaction, cancellationToken);
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = _beginSql;
        var waiting = Stopwatch.StartNew();
        await command.ExecuteNonQueryAsync(cancellationToken);

        // Each writer waiting here holds a pooled connection, shared by every tenant on this node
        if (waiting.ElapsedMilliseconds > SlowWriterLockMs)
        {
            logger.LogWarning("Waited {ms} ms for the writer lock of identity {identityId}", waiting.ElapsedMilliseconds, identityId);
        }
    }

    private const long SlowWriterLockMs = 1000;

    /// <summary>
    /// SQLite: reads SQLite's own now (what stamps the rows; its clock can tick more coarsely than .NET's, as on Windows)
    /// until it is later than when the lock was taken: at most a millisecond here, given up after
    /// <see cref="MaxClockWaitMs"/> if the clock stepped back
    /// </summary>
    private static async Task WaitUntilSqliteNowMovesOnAsync(DbConnection connection, DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {CommandWrapperExtensions.SqlNow(DatabaseType.Sqlite)};";
        var gotTheLock = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        var waiting = Stopwatch.StartNew();
        var spin = new SpinWait();
        while ((long)(await command.ExecuteScalarAsync(cancellationToken))! <= gotTheLock && waiting.ElapsedMilliseconds < MaxClockWaitMs)
        {
            spin.SpinOnce(sleep1Threshold: -1); // never Sleep(1): that overshoots to 1-15 ms with the lock held
        }
    }

    private const long MaxClockWaitMs = 50;

    /// <summary>The identity's advisory lock key; two identities sharing one only wait for each other</summary>
    private static long WriterLockKey(Guid identityId)
    {
        var bytes = identityId.ToByteArray();
        return BitConverter.ToInt64(bytes, 0) ^ BitConverter.ToInt64(bytes, 8);
    }
}
