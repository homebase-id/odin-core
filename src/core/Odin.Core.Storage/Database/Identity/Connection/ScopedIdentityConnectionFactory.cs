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
        $"SELECT pg_advisory_xact_lock({WriterLockKey(identityId)}); SET LOCAL synchronous_commit TO OFF;";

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
    /// millisecond it got the lock in (<see cref="WaitForTheClockAsync"/>, about 1 ms). The writer before
    /// it has committed by then, so every stamp from here on is in a later millisecond than any committed row's, and a
    /// reader's cursor, built from committed rows, can't pass a write still open. Without it, a writer stamping an older
    /// row (a lower rowId) in the millisecond the previous one committed sorted behind a cursor already past that one
    /// (#2234). A row the +1 of rapid updates pushed ahead of the clock is waited for before COMMIT
    /// (<see cref="OnTransactionCommittingAsync"/>, #2236).</para>
    /// <para>The lock is the transaction's first statement, so a REPEATABLE READ one takes its snapshot before it waits;
    /// the ones there are only read (inbox status, export), which may then read what was there before the wait.</para>
    /// </remarks>
    protected override async Task OnTransactionBegunAsync(DbConnection connection, DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        _highestStamp = null;

        // SQLite's BEGIN IMMEDIATE has taken the write lock by now; Postgres takes the identity's here
        if (DatabaseType == DatabaseType.Postgres)
        {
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

        await WaitForTheClockAsync(connection, transaction, atLeast: null, cancellationToken);
    }

    /// <summary>The highest stamp this transaction put ahead of the clock, within reach (<see cref="NoteStamp"/>)</summary>
    private long? _highestStamp;

    /// <summary>
    /// A write stamped a row's modified with <paramref name="modified"/> when the database's clock read
    /// <paramref name="now"/> (the statement's own SqlNow); only a stamp ahead of it, by no more than
    /// <see cref="MaxClockWaitMs"/>, is kept. A row already far ahead (imported from a host whose clock ran ahead, a clock
    /// stepped back, #1923's) stays ahead with every write, and waiting for it would hold the lock for nothing; leaving it
    /// out keeps it from hiding a nearer stamp the commit can wait for. A transaction that ran a row more than that far
    /// ahead itself (some 50 updates of it within milliseconds; no write does today) isn't waited for either.
    /// </summary>
    internal void NoteStamp(long modified, long now)
    {
        if (modified > now && modified - now <= MaxClockWaitMs)
        {
            _highestStamp = _highestStamp is { } highest ? Math.Max(highest, modified) : modified;
        }
    }

    /// <summary>
    /// A transaction that stamped a row ahead of the clock commits only once the database's clock has reached that stamp,
    /// so the next writer, who gets the lock after this commit and waits for the next millisecond, stamps after it.
    /// Otherwise the next writer's stamp could fall at or below a row a reader's cursor had passed (#2236). A stamp is
    /// ahead when MAX(modified + 1, now) took the +1: a row stamped twice within a millisecond in one transaction (a soft
    /// delete's tombstone, then its cleared reaction summary). Other transactions don't read the clock here.
    /// </summary>
    protected override async Task OnTransactionCommittingAsync(DbConnection connection, DbTransaction transaction)
    {
        if (_highestStamp is not { } highest)
        {
            return;
        }

        try
        {
            await WaitForTheClockAsync(connection, transaction, atLeast: highest, CancellationToken.None);
        }
        catch (DbException e) when (e.SqlState == InFailedSqlTransaction)
        {
            // A Postgres transaction a failed statement aborted refuses the clock read; its COMMIT, next, rolls it back
            // as it did before this wait. Any other error (a timeout, a cancel) goes on: it may have aborted a healthy
            // transaction, whose COMMIT would then roll it back without a word
            logger.LogDebug(e, "Couldn't read identity {identityId}'s database clock before COMMIT", identityId);
        }
    }

    private const long SlowWriterLockMs = 1000;

    /// <summary>Postgres's SqlState for a statement in a transaction a failed statement aborted</summary>
    private const string InFailedSqlTransaction = "25P02";

    /// <summary>
    /// Reads the database's now (what stamps the rows: the database server's clock on Postgres, SQLite's own on SQLite)
    /// until it reaches <paramref name="atLeast"/> (by default the millisecond after its first read: after the lock,
    /// about 1 ms, a few short round trips on Postgres). Timed on a
    /// monotonic stopwatch and given up <see cref="MaxClockWaitMs"/> after the time it waits for should have come, so a
    /// clock stepping back or stalling can't hold the lock;
    /// nothing sleeps against the wall clock (pg_sleep does, and slept as long as a step back). Where the database's
    /// clock ticks coarsely (SQLite on Windows, inferred) the wait is up to one tick. On SQLite the poll keeps its thread
    /// busy for the wait (the provider's async calls run synchronously), as the write lock is held anyway.
    /// </summary>
    /// <param name="atLeast">The time to wait for; null for the millisecond after the first read (after the lock)</param>
    private async Task WaitForTheClockAsync(DbConnection connection, DbTransaction transaction, long? atLeast,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {CommandWrapperExtensions.SqlNow(DatabaseType)};";
        var now = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        var until = atLeast ?? now + 1;
        var giveUpAfter = Math.Max(0, until - now) + MaxClockWaitMs;
        var waiting = Stopwatch.StartNew();
        var spin = new SpinWait();
        while (now < until)
        {
            if (waiting.ElapsedMilliseconds >= giveUpAfter)
            {
                // The clock stepped back or stalled: the feed's order may not hold for this transaction's writes
                logger.LogWarning("The clock of identity {identityId}'s database didn't reach {until} within {ms} ms; going on",
                    identityId, until, waiting.ElapsedMilliseconds);
                return;
            }

            spin.SpinOnce(sleep1Threshold: -1); // never Sleep(1): that overshoots to 1-15 ms with the lock held
            now = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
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
