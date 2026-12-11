using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.Logging;
using Odin.Core.Storage.Database;
using Odin.Core.Storage.Exceptions;
using Odin.Core.Util;

namespace Odin.Core.Storage.Factory;

#nullable enable

/// <summary>
/// Provides a factory for creating and managing DI scoped database connections, transactions, and commands
/// for use within a specific dependency injection scope.
/// This class is not thread-safe and should be used within a scoped service. If you need to run parallel tasks (or threads)
/// within a single scope, you must create a new child scope for each task.
/// </summary>
/// <typeparam name="T">The type of the connection factory, which must implement <see cref="IDbConnectionFactory"/>.</typeparam>
/// <remarks>
/// <para>
/// <b>Usage:</b> This class is designed to be used within a scoped service. When creating parallel tasks
/// or threads, ensure each runs within its own scope by creating a new instance of <see cref="ScopedConnectionFactory{T}"/>
/// within that scope. This approach avoids sharing a single instance across threads, which could lead to
/// concurrency issues.
/// </para>
/// <para>
/// <b>Thread Safety:</b> ALWAYS create a new DI scope for each parallel task or thread. This ensures that each
/// task or thread will work on its own connection and transaction, preventing concurrency issues.
/// Be careful when using this class in singleton-registrations: make sure scopes are created and disposed correctly.
/// To simulate nested transactions (which are not natively supported in SQLite), the factory employs a reference
/// count on transactions, committing or rolling back only at the outermost transaction level.
/// </para>
/// <para>
/// <b>Disposal:</b> Proper disposal is crucial for managing database resources effectively. Consumers should
/// dispose of <see cref="ConnectionWrapper"/>, <see cref="TransactionWrapper"/>, and <see cref="CommandWrapper"/>
/// instances once they are no longer needed. Failure to call <see cref="Dispose"/> or <see cref="DisposeAsync"/>
/// will result in a warning in debug mode and may lead to resource leaks in production.
/// </para>
/// <example>
/// The following examples demonstrates how to use <see cref="ScopedConnectionFactory{T}"/> within a scoped
/// service to create and manage a database connection and transaction:
/// <code>
/// // Autofac
/// await using var scope = _container.BeginLifetimeScope();
/// var scopedConnectionFactory = scope.Resolve&lt;ScopedSystemConnectionFactory&gt;();
/// await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
/// await using (var tx = await cn.BeginStackedTransactionAsync())
/// {
///    await using var cmd = cn.CreateCommand();
///    cmd.CommandText = "INSERT INTO test (name) VALUES ('test');";
///    await cmd.ExecuteNonQueryAsync();
///    tx.Commit();
/// }
/// </code>
/// <code>
/// // Microsoft DI
/// await using var scope = _services.CreateScope();
/// var scopedConnectionFactory = scope.GetRequiredService&lt;ScopedSystemConnectionFactory&gt;();
/// await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
/// await using (var tx = await cn.BeginStackedTransactionAsync())
/// {
///    await using var cmd = cn.CreateCommand();
///    cmd.CommandText = "INSERT INTO test (name) VALUES ('test');";
///    await cmd.ExecuteNonQueryAsync();
///    tx.Commit();
/// }
/// </code>
/// <code>
/// // Parallel tasks MUST use isolated scopes:
/// var tasks = new List&lt;Task&gt;();
/// var barrier = new Barrier(2);
///
/// tasks.Add(Task.Run(async () =&gt;
/// {
///    using var scope = _services.CreateScope();
///    var scopedConnectionFactory = scope.ServiceProvider.GetRequiredService&lt;ScopedSystemConnectionFactory&gt;();
///
///    barrier.SignalAndWait();
///
///    await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
///    await using var cmd = cn.CreateCommand();
///    cmd.CommandText = "INSERT INTO test (name) VALUES ('test 1');";
///    await cmd.ExecuteNonQueryAsync();
/// }));
/// tasks.Add(Task.Run(async () =&gt;
/// {
///    using var scope = _services.CreateScope();
///    var scopedConnectionFactory = scope.ServiceProvider.GetRequiredService&lt;ScopedSystemConnectionFactory&gt;();
///
///    barrier.SignalAndWait();
///
///    await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
///    await using var cmd = cn.CreateCommand();
///    cmd.CommandText = "INSERT INTO test (name) VALUES ('test 2');";
///    await cmd.ExecuteNonQueryAsync();
/// }));
/// await Task.WhenAll(tasks);
/// </code>
/// </example>
/// </remarks>

//
// Interfaces
//

public interface IScopedConnectionFactory
{
    Task<IConnectionWrapper> CreateScopedConnectionAsync(
        [CallerFilePath] string? filePath = null,
        [CallerLineNumber] int lineNumber = 0);

    DatabaseType DatabaseType { get; }
    bool HasTransaction { get; }
    void AddPreCommitAction(Func<Task> action);
    void AddPostCommitAction(Func<Task> action);
    void AddPostRollbackAction(Func<Task> action);

    /// <summary>
    /// Runs <paramref name="action"/> once the scope's transaction commits, where a failure is logged, or now when there
    /// is none, where a failure is thrown unless <paramref name="logFailure"/>
    /// </summary>
    Task AfterCommitAsync(Func<Task> action, bool logFailure = false);
}

//

public interface IConnectionWrapper : IDisposable, IAsyncDisposable
{
    DbConnection DangerousInstance { get; }
    DatabaseType DatabaseType { get; }
    int RefCount { get; }
    bool HasTransaction { get; }
    Task<ITransactionWrapper> BeginStackedTransactionAsync(
        IsolationLevel isolationLevel = IsolationLevel.Unspecified,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string? filePath = null,
        [CallerLineNumber] int lineNumber = 0);
    void AddPostCommitAction(Func<Task> action);
    void AddPostRollbackAction(Func<Task> action);
    ICommandWrapper CreateCommand([CallerFilePath] string? filePath = null, [CallerLineNumber] int lineNumber = 0);
}

//

public interface ITransactionWrapper : IDisposable, IAsyncDisposable
{
    DbTransaction DangerousInstance { get; }
    DatabaseType DatabaseType { get; }
    int RefCount { get; }
    void AddPostCommitAction(Func<Task> action);
    void AddPostRollbackAction(Func<Task> action);
    void Commit();
}

//

public interface ICommandWrapper : IDisposable, IAsyncDisposable
{
    DbCommand DangerousInstance { get; }
    DatabaseType DatabaseType { get; }
    string CommandText { get; set; }
    int CommandTimeout { get; set; }
    CommandType CommandType { get; set; }
    DbParameterCollection Parameters { get; }
    void Cancel();
    DbParameter CreateParameter();
    Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default);
    Task<DbDataReader> ExecuteReaderAsync(
        CommandBehavior behavior = CommandBehavior.Default,
        CancellationToken cancellationToken = default);
    Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken = default);
    Task PrepareAsync(CancellationToken cancellationToken = default);
}

//
// Implementation
//

public class ScopedConnectionFactory<T>(
    ILifetimeScope lifetimeScope,
    ILogger<ScopedConnectionFactory<T>> logger,
    T connectionFactory,
    DatabaseCounters counters) : IScopedConnectionFactory where T : IDbConnectionFactory
{
    // ReSharper disable StaticMemberInGenericType
    private static readonly ConcurrentDictionary<Guid, string> ConnectionDiagnostics = new();
    private static readonly ConcurrentDictionary<Guid, string> TransactionDiagnostics = new();
    // ReSharper restore StaticMemberInGenericType

    private readonly ILogger<ScopedConnectionFactory<T>> _logger = logger;
    private readonly T _connectionFactory = connectionFactory;
    private readonly DatabaseCounters _counters = counters;
    // Low: the write lock is held while they run, and the post-commit actions run as well
    private static readonly TimeSpan PreCommitActionsLimit = TimeSpan.FromMilliseconds(100);
    private bool _runningPreCommitActions;
    private readonly List<Func<Task>> _preCommitActions = [];
    private readonly List<Func<Task>> _postCommitActions = [];
    private readonly List<Func<Task>> _postRollbackActions = [];
    private int _parallelDetectionRefCount;
    private DbConnection? _connection;
    private Guid _connectionId;
    private int _connectionRefCount;
    private DbTransaction? _transaction;
    private Guid _transactionId;
    private int _transactionRefCount;
    private ITransactionWrapper? _transactionWrapper;
    private bool _commit;

    public DatabaseType DatabaseType => _connectionFactory.DatabaseType;
    public bool HasTransaction => _transaction != null;

    /// <summary>Runs first in every outermost transaction, before any statement of the caller's</summary>
    protected virtual Task OnTransactionBegunAsync(DbConnection connection, DbTransaction transaction,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Runs last in every outermost transaction that commits, before its COMMIT</summary>
    protected virtual Task OnTransactionCommittingAsync(DbConnection connection, DbTransaction transaction) => Task.CompletedTask;

    //

    public async Task<IConnectionWrapper> CreateScopedConnectionAsync(
        [CallerFilePath] string? filePath = null,
        [CallerLineNumber] int lineNumber = 0)
    {
        using var _ = NoParallelism(nameof(CreateScopedConnectionAsync));

        if (_connectionRefCount == 0)
        {
            _counters.IncrementNoDbOpened();
            _connection = await _connectionFactory.OpenAsync();
            _connectionId = Guid.NewGuid();
            ConnectionDiagnostics[_connectionId] = $"scope:{lifetimeScope.Tag} {DateTimeOffset.UtcNow:O} {filePath}:{lineNumber}";
            LogTrace("Created connection");
        }

        _connectionRefCount++;

        // Sanity
        if (_connectionRefCount != 0 && _connection == null)
        {
            var message =
                $"Connection ref count is {_connectionRefCount} but connection is null. This should never happen";
            LogError(message);
            throw new OdinDatabaseException(DatabaseType, message);
        }

        return new ConnectionWrapper(this);
    }

    //

    /// <summary>
    /// Runs just before the outermost transaction's COMMIT, and only if it commits. For work that must be done before
    /// other connections can see the commit, which on SQLite can be well before <c>CommitAsync</c> returns (a WAL
    /// checkpoint runs inside it). It must not touch the database. The actions run together, as the write lock is
    /// held while they do, and the commit waits for them at most 100 ms. A failure is logged and the commit goes on.
    /// They run while the transaction is being disposed, so one that adds an action or begins a transaction throws.
    /// </summary>
    public void AddPreCommitAction(Func<Task> action)
    {
        using var _ = NoParallelism(nameof(AddPreCommitAction));
        AssertCanAddAction("pre-commit");
        _preCommitActions.Add(action);
    }

    //

    public void AddPostCommitAction(Func<Task> action)
    {
        using var _ = NoParallelism(nameof(AddPostCommitAction));
        AssertCanAddAction("post-commit");
        _postCommitActions.Add(action);
    }

    //

    public Task AfterCommitAsync(Func<Task> action, bool logFailure = false)
    {
        if (HasTransaction)
        {
            AddPostCommitAction(action);
            return Task.CompletedTask;
        }

        return logFailure ? RunLoggingFailureAsync(action) : action();
    }

    private async Task RunLoggingFailureAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "after-commit action failed: {message}", e.Message);
        }
    }

    //

    public void AddPostRollbackAction(Func<Task> action)
    {
        using var _ = NoParallelism(nameof(AddPostRollbackAction));
        AssertCanAddAction("post-rollback");
        _postRollbackActions.Add(action);
    }

    //

    // The state the pre-commit actions run in is half torn down (see the transaction wrapper's DisposeAsync)
    private void AssertNotInPreCommitActions(string what)
    {
        if (_runningPreCommitActions)
        {
            var message = $"{what} in a pre-commit action: they must not touch the database or add actions";
            LogError(message);
            throw new OdinDatabaseException(DatabaseType, message);
        }
    }

    //

    private void AssertCanAddAction(string kind)
    {
        AssertNotInPreCommitActions($"Adding a {kind} action");

        // Sanity #1
        if (_transaction == null)
        {
            var message = $"Must be in a transaction to add a {kind} action";
            LogError(message);
            throw new OdinDatabaseException(DatabaseType, message);
        }

        // Sanity #2
        if (_transactionRefCount == 0)
        {
            var message =
                "Transaction ref count is zero. " +
                $"Probably you tried to add a {kind} action while the transaction is being disposed.";
            LogError(message);
            throw new OdinDatabaseException(DatabaseType, message);
        }
    }

    //

    #region ConnectionWrapper

    //
    // ConnectionWrapper
    // A wrapper around a DbConnection that ensures that the connection is disposed correctly.
    //
    private sealed class ConnectionWrapper(ScopedConnectionFactory<T> instance) : IConnectionWrapper
    {
        private bool _disposed;
        public DbConnection DangerousInstance => instance._connection!;
        public DatabaseType DatabaseType => instance.DatabaseType;
        public int RefCount => instance._connectionRefCount;
        public bool HasTransaction => instance.HasTransaction;

        //

        public async Task<ITransactionWrapper> BeginStackedTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.Unspecified,
            CancellationToken cancellationToken = default,
            [CallerFilePath] string? filePath = null,
            [CallerLineNumber] int lineNumber = 0)
        {
            using var _ = instance.NoParallelism(nameof(BeginStackedTransactionAsync));
            instance.AssertNotInPreCommitActions("Beginning a transaction");

            if (instance._connection == null)
            {
                instance.LogError("No connection available to begin transaction");
                throw new OdinDatabaseException(instance.DatabaseType, "No connection available to begin transaction");
            }

            if (instance._transactionRefCount == 0)
            {
                try
                {
                    instance.LogTrace("Beginning transaction");
                    instance._transaction = await instance._connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                    instance._transactionId = Guid.NewGuid();
                    TransactionDiagnostics[instance._transactionId] =
                        $"cn:{instance._connectionId} {DateTimeOffset.UtcNow:O} {filePath}:{lineNumber}";

                    // After the diagnostics entry, so a transaction waiting in it (an identity's writer lock) shows there
                    await instance.OnTransactionBegunAsync(instance._connection, instance._transaction, cancellationToken);
                }
                catch (Exception e)
                {
                    if (instance._transaction != null)
                    {
                        try
                        {
                            await instance._transaction.DisposeAsync();
                        }
                        catch (Exception disposeException)
                        {
                            instance.LogException("Disposing the transaction BeginTransactionAsync began failed", disposeException);
                        }
                        finally
                        {
                            instance._transaction = null;
                            TransactionDiagnostics.TryRemove(instance._transactionId, out var _);
                        }
                    }

                    instance.LogException("BeginTransactionAsync failed", e);
                    throw new OdinDatabaseException(instance.DatabaseType, "BeginTransactionAsync failed", e);
                }
            }

            instance._transactionRefCount++;

            // Sanity
            if (instance._transactionRefCount != 0 && instance._transaction == null)
            {
                var message =
                    $"Transaction ref count is {instance._transactionRefCount} but transaction is null. This should never happen";
                instance.LogError(message);
                throw new OdinDatabaseException(instance.DatabaseType, message);
            }

            instance._transactionWrapper = new TransactionWrapper(instance);
            return instance._transactionWrapper;
        }

        //

        public void AddPostCommitAction(Func<Task> action)
        {
            instance.AddPostCommitAction(action);
        }

        //

        public void AddPostRollbackAction(Func<Task> action)
        {
            instance.AddPostRollbackAction(action);
        }

        //

        public ICommandWrapper CreateCommand(
            [CallerFilePath] string? filePath = null,
            [CallerLineNumber] int lineNumber = 0)
        {
            using var _ = instance.NoParallelism(nameof(CreateCommand));

            if (instance._connection == null)
            {
                instance.LogError("No connection available to create command");
                throw new OdinDatabaseException(instance.DatabaseType, "No connection available to create command");
            }

            if (instance._logger.IsEnabled(LogLevel.Trace))
            {
                instance.LogTrace(
                    $" Creating command on tid:{Environment.CurrentManagedThreadId} at {filePath}:{lineNumber}");
            }

            var command = instance._connection.CreateCommand();
            return new CommandWrapper(instance, command);
        }

        //

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        //

        public async ValueTask DisposeAsync()
        {
            // Don't check for parallelism here. Dispose must always be allowed to run.

            GC.SuppressFinalize(this);
            if (_disposed)
            {
                instance.LogError("Connection already disposed");
                return;
            }

            if (--instance._connectionRefCount == 0)
            {
                if (instance._transaction != null)
                {
                    const string message = "Cannot dispose connection while a transaction is active";
                    instance.LogError(message);
                    throw new OdinDatabaseException(instance.DatabaseType, message);
                }

                instance.LogTrace("Disposing connection");
                instance._counters.IncrementNoDbClosed();

                await instance._connectionFactory.CloseAsync(instance._connection!);
                instance._connection = null;
                _disposed = true;

                ConnectionDiagnostics.TryRemove(instance._connectionId, out _);

                instance.LogTrace("Disposed connection");
            }

            // Sanity
            if (instance._connectionRefCount < 0)
            {
                var message =
                    $"Connection ref count is negative ({instance._connectionRefCount}). This should never happen";
                instance.LogError(message);
                throw new OdinDatabaseException(instance.DatabaseType, message);
            }
        }

        //

        ~ConnectionWrapper()
        {
            FinalizerError.ReportMissingDispose(GetType(), instance._logger);
        }
    }

    //

    #endregion

    //

    #region TransactionWrapper

    //
    // TransactionWrapper
    // A wrapper around a DbTransaction that supports stacked transactions
    // and ensures that the transaction is disposed correctly.
    //
    private sealed class TransactionWrapper(ScopedConnectionFactory<T> instance) : ITransactionWrapper
    {
        private bool _disposed;
        public DbTransaction DangerousInstance => instance._transaction!;
        public DatabaseType DatabaseType => instance.DatabaseType;
        public int RefCount => instance._transactionRefCount;

        //

        public void AddPostCommitAction(Func<Task> action)
        {
            instance.AddPostCommitAction(action);
        }

        //

        public void AddPostRollbackAction(Func<Task> action)
        {
            instance.AddPostRollbackAction(action);
        }

        //

        // Note that only outermost transaction is marked as commit.
        // The disposer takes care of the actual commit (or rollback).
        // The reason we don't do an explicit commit here is because it leaves the internal
        // transaction in an odd state, and it's unclear how a cmd following the commit (or rollback)
        // behaves.
        public void Commit()
        {
            using var _ = instance.NoParallelism(nameof(Commit));

            if (instance._transaction == null)
            {
                const string message = "No transaction available";
                instance.LogError(message);
                throw new OdinDatabaseException(instance.DatabaseType, message);
            }

            if (instance._transactionRefCount == 1)
            {
                instance._commit = true;
            }
        }

        //

        // There is no explicit rollback support. This is by design to make reference counting easier.
        // If you want to rollback, simply do not commit.
        // ReSharper disable once UnusedMember.Local
        private void Rollback()
        {
            // Do nothing
        }

        //

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        //

        public async ValueTask DisposeAsync()
        {
            // Don't check for parallelism here. Dispose must always be allowed to run.

            if (_disposed)
            {
                return;
            }

            GC.SuppressFinalize(this);

            // Sanity
            if (instance._connection == null)
            {
                const string message = "No connection available to dispose transaction. This should never happen.";
                instance.LogError(message);
                throw new OdinDatabaseException(instance.DatabaseType, message);
            }

            if (instance._transaction == null)
            {
                return;
            }

            if (--instance._transactionRefCount == 0)
            {
                instance.LogTrace("Disposing transaction");

                // Snapshot before the teardown clears them, and run them after it, never during.
                //
                // Running them inside the teardown put the scope in a state that contradicts itself:
                // the ref count is already zero above, but _transaction is not nulled until the finally
                // below.  An action that touched the database in that window found HasTransaction true
                // and the ref count zero, so AddPostCommitAction refused it, and -- worse --
                // BeginStackedTransactionAsync did not stack.  Seeing a zero ref count it began a brand
                // new transaction and overwrote the very field this finally was about to dispose, and
                // when that transaction disposed it re-ran this same list, which had not been cleared
                // yet, republishing the notification that started it.
                //
                // That cost a version upgrade: creating an anonymous-read drive publishes a deferred
                // DriveDefinitionAddedNotification, whose handler granted the system circles read on the
                // drive, which writes a connection registration, which opens a transaction here -- and
                // round again.  The tenant lock in SaveIcrAsync is what it collided with: the second
                // pass waited on a lock the first still held, and the upgrade stopped dead with no
                // exception, no thread and no CPU, holding a connection nobody would return for.
                //
                // Afterwards the state is honest: the list is empty, _transaction is null, the ref count
                // is zero.  An action that opens its own transaction now gets a real one, and anything
                // it registers belongs to that transaction and runs when it disposes.
                var commit = instance._commit;
                var actions = new List<Func<Task>>(
                    commit ? instance._postCommitActions : instance._postRollbackActions);

                try
                {
                    if (commit)
                    {
                        instance.LogTrace("Committing transaction");
                        await instance.OnTransactionCommittingAsync(instance._connection!, instance._transaction!);
                        await RunPreCommitActionsAsync();
                        await instance._transaction!.CommitAsync();
                    }
                    else
                    {
                        instance._logger.LogDebug("Rolling back transaction");
                        await instance._transaction!.RollbackAsync();
                    }
                }
                finally
                {
                    await instance._transaction!.DisposeAsync();

                    instance._preCommitActions.Clear();
                    instance._postCommitActions.Clear();
                    instance._postRollbackActions.Clear();
                    instance._transaction = null!;
                    instance._transactionWrapper = null;
                    instance._commit = false;
                    _disposed = true;

                    TransactionDiagnostics.TryRemove(instance._transactionId, out var _);
                }

                // A throwing commit or rollback skips these, as it did when they ran inside the try.
                foreach (var action in actions)
                {
                    await RunActionAsync(action, commit ? "post-commit" : "post-rollback");
                }

                instance.LogTrace("Disposed transaction");
            }

            // Sanity
            if (instance._transactionRefCount < 0)
            {
                const string message = "Transaction stacking is negative. This should never happen.";
                instance.LogError(message);
                throw new OdinDatabaseException(instance.DatabaseType, message);
            }
        }

        // Together, and for at most PreCommitActionsLimit, as the write lock is held while they run: ones still running
        // then finish after the commit
        private async Task RunPreCommitActionsAsync()
        {
            if (instance._preCommitActions.Count == 0)
            {
                return;
            }

            instance._runningPreCommitActions = true;
            try
            {
                await Task.WhenAll(instance._preCommitActions.Select(a => RunActionAsync(a, "pre-commit")))
                    .WaitAsync(PreCommitActionsLimit);
            }
            catch (TimeoutException)
            {
                instance._logger.LogWarning(
                    "Pre-commit actions took more than {limit} ms; committing while they finish", PreCommitActionsLimit.TotalMilliseconds);
            }
            finally
            {
                instance._runningPreCommitActions = false;
            }
        }

        // A failing action is logged as a Warning (a cache remove that failed leaves a stale entry), and doesn't stop the
        // others
        private async Task RunActionAsync(Func<Task> action, string kind)
        {
            try
            {
                instance.LogTrace($"Running {kind} action");
                await action();
            }
            catch (Exception e)
            {
                instance._logger.LogWarning(e, "{kind} action failed: {message}", kind, e.Message);
            }
        }

        //

        ~TransactionWrapper()
        {
            FinalizerError.ReportMissingDispose(GetType(), instance._logger);
        }
    }

    //

    #endregion

    //

    #region CommandWrapper

    //
    // CommandWrapper
    // A wrapper around a DbCommand that ensures that the command is disposed correctly.
    //
    private sealed class CommandWrapper(ScopedConnectionFactory<T> instance, DbCommand command) : ICommandWrapper
    {
        private readonly TimeSpan _queryRunTimeWarningThreshold = TimeSpan.FromSeconds(10);
        private bool _disposed;
        public DbCommand DangerousInstance => command;
        public DatabaseType DatabaseType => instance.DatabaseType;

        //

        public string CommandText
        {
            get => command.CommandText;
            set => command.CommandText = value;
        }

        //

        public int CommandTimeout
        {
            get => command.CommandTimeout;
            set => command.CommandTimeout = value;
        }

        //

        public CommandType CommandType
        {
            get => command.CommandType;
            set => command.CommandType = value;
        }

        //

        public DbParameterCollection Parameters => command.Parameters;

        //

        public void Cancel()
        {
            using var _ = instance.NoParallelism(nameof(Cancel));
            command.Cancel();
        }

        //
        public DbParameter CreateParameter()
        {
            using var _ = instance.NoParallelism(nameof(CreateParameter));
            return command.CreateParameter();
        }

        //

        public async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default)
        {
            using var _ = instance.NoParallelism(nameof(ExecuteNonQueryAsync));

            instance._counters.IncrementNoDbExecuteNonQueryAsync();

            try
            {
                instance.LogTrace("  ExecuteNonQueryAsync start");
                command.Transaction = instance._transaction;

                var start = Stopwatch.StartNew();
                var result = await command.ExecuteNonQueryAsync(cancellationToken);
                if (start.Elapsed > _queryRunTimeWarningThreshold)
                {
                    instance._logger.LogWarning("ExecuteNonQueryAsync - slow query: {query} took {time}",
                        command.CommandText, start.Elapsed);
                }

                instance.LogTrace("  ExecuteNonQueryAsync done");
                return result;
            }
            catch (Exception e)
            {
                instance.LogException("ExecuteNonQueryAsync failed", e);
                await AbortTransactionAsync();
                throw new OdinDatabaseException(instance.DatabaseType, "ExecuteNonQueryAsync failed", e);
            }
        }

        //

        public async Task<DbDataReader> ExecuteReaderAsync(
            CommandBehavior behavior = CommandBehavior.Default, CancellationToken cancellationToken = default)
        {
            using var _ = instance.NoParallelism(nameof(ExecuteReaderAsync));

            instance._counters.IncrementNoDbExecuteReaderAsync();

            try
            {
                instance.LogTrace("  ExecuteReaderAsync start");
                command.Transaction = instance._transaction;

                var start = Stopwatch.StartNew();
                var result = await command.ExecuteReaderAsync(behavior, cancellationToken);
                if (start.Elapsed > _queryRunTimeWarningThreshold)
                {
                    instance._logger.LogWarning("ExecuteReaderAsync - slow query: {query} took {time}",
                        command.CommandText, start.Elapsed);
                }

                instance.LogTrace("  ExecuteReaderAsync done");
                return result;
            }
            catch (Exception e)
            {
                instance.LogException("ExecuteReaderAsync failed", e);
                await AbortTransactionAsync();
                throw new OdinDatabaseException(instance.DatabaseType, "ExecuteReaderAsync failed", e);
            }
        }

        //

        public async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken = default)
        {
            using var _ = instance.NoParallelism(nameof(ExecuteScalarAsync));

            instance._counters.IncrementNoDbExecuteScalarAsync();

            try
            {
                instance.LogTrace("  ExecuteScalarAsync start");
                command.Transaction = instance._transaction;

                var start = Stopwatch.StartNew();
                var result = await command.ExecuteScalarAsync(cancellationToken);
                if (start.Elapsed > _queryRunTimeWarningThreshold)
                {
                    instance._logger.LogWarning("ExecuteScalarAsync - slow query: {query} took {time}",
                        command.CommandText, start.Elapsed);
                }

                instance.LogTrace("  ExecuteScalarAsync done");
                return result;
            }
            catch (Exception e)
            {
                instance.LogException("ExecuteScalarAsync failed", e);
                await AbortTransactionAsync();
                throw new OdinDatabaseException(instance.DatabaseType, "ExecuteScalarAsync failed", e);
            }
        }

        //

        public async Task PrepareAsync(CancellationToken cancellationToken = default)
        {
            using var _ = instance.NoParallelism(nameof(PrepareAsync));

            try
            {
                instance.LogTrace("  PrepareAsync start");
                command.Transaction = instance._transaction;
                await command.PrepareAsync(cancellationToken);
                instance.LogTrace("  PrepareAsync done");
            }
            catch (Exception e)
            {
                instance.LogException("PrepareAsync failed", e);
                await AbortTransactionAsync();
                throw new OdinDatabaseException(instance.DatabaseType, "PrepareAsync failed", e);
            }
        }

        //

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        //

        public async ValueTask DisposeAsync()
        {
            // Don't check for parallelism here. Dispose must always be allowed to run.

            GC.SuppressFinalize(this);
            if (_disposed)
            {
                instance.LogError("Command already disposed");
                return;
            }

            _disposed = true;

            instance.LogTrace(" Disposing command");
            await command.DisposeAsync();
            instance.LogTrace(" Disposed command");
        }

        //

        ~CommandWrapper()
        {
            FinalizerError.ReportMissingDispose(GetType(), instance._logger);
        }

        //

        private async Task AbortTransactionAsync()
        {
            if (instance._transactionWrapper == null)
            {
                return;
            }

            try
            {
                instance._logger.LogDebug("Aborting transaction due to command failure");
                // Force the wrapper's DisposeAsync to take the refcount-hits-zero path and run
                // its full rollback+cleanup logic, regardless of how deep the stacked transaction is.
                instance._transactionRefCount = 1;
                instance._commit = false;
                await instance._transactionWrapper.DisposeAsync();
            }
            catch (Exception ex)
            {
                instance._logger.LogError(ex, "Transaction abort failed: {message}", ex.Message);
            }
        }
    }

    #endregion

    //

    #region Diagnostics

    //

    private void LogDiagnostics()
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            foreach (var (guid, info) in ConnectionDiagnostics)
            {
                _logger.LogDebug("DB-CN diag: connection {id} was created at {info}", guid, info);
            }
            foreach (var (guid, info) in TransactionDiagnostics)
            {
                _logger.LogDebug("DB-TX diag: transaction {id} was created at {info}", guid, info);
            }
        }
    }

    //

    private void LogError(string message)
    {
        LogDiagnostics();
        _logger.LogError("{message} (ScopedConnectionFactory:{id} scope:{tag}\n{stackTrace}",
            message, _connectionId, lifetimeScope.Tag, Environment.StackTrace);
    }

    //

    private void LogException(string message, Exception exception)
    {
        LogDiagnostics();

        // SEB:NOTE we log the exception as a non-error, because it should be possible for the caller
        // to catch and handle the exception silently (e.g. in case of an expected sql constraint error),
        // but we prefix it with "DBEX" to make it easier to spot in the logs.
        _logger.LogDebug(exception, "DBEX {message}: {error} (ScopedConnectionFactory:{id} scope:{tag})",
            message, exception.Message, _connectionId, lifetimeScope.Tag);
    }

    //

    private void LogTrace(string message)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("{message} (ScopedConnectionFactory:{id} scope:{tag})",
                message, _connectionId, lifetimeScope.Tag);
        }
    }

    //

    #endregion

    //

    #region NoParallelism

    // SEB:NOTE
    // This method is used to detect parallelism, i.e. if the same instance of this class is used in multiple threads.
    // We used to have locking all around this class, but while that might save you when (mis)using the class across
    // different threads or parallel tasks, it would not alert you to the fact that you are doing something wrong.
    // Since we already know we're not thread-safe, we might as well make it explicit and throw an exception instead
    // of wasting cycles doing locking.
    private NoParallelismDisposer NoParallelism(string context, int expectedRefCount = 1)
    {
        if (Interlocked.Increment(ref _parallelDetectionRefCount) != expectedRefCount)
        {
            var message =
                $"Parallelism detected ({context}). " +
                "Use a new IOC scope for each parallel task or thread, or make sure to serialize calls with a lock.";
            LogError(message);
            throw new OdinDatabaseException(DatabaseType, message);
        }

        return new NoParallelismDisposer(this);
    }

    //

    private sealed class NoParallelismDisposer(ScopedConnectionFactory<T> instance) : IDisposable
    {
        public void Dispose()
        {
            Interlocked.Decrement(ref instance._parallelDetectionRefCount);
        }
    }

    #endregion

    //
}

