using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Logging.Statistics.Serilog;
using Odin.Core.Storage.Database.System.Connection;
using Odin.Core.Storage.Exceptions;
using Odin.Core.Storage.Factory;
using Serilog.Events;

namespace Odin.Core.Storage.Tests.Factory;

public class ScopedConnectionFactoryTest : IocTestBase
{
    [TearDown]
    public override void TearDown()
    {
        DropTestDatabaseAsync().Wait();
        base.TearDown();
    }

    private async Task CreateTestDatabaseAsync()
    {
        var scopedConnectionFactory = Services.Resolve<ScopedSystemConnectionFactory>();
        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();

        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "CREATE TABLE test (name TEXT, unique_name TEXT NULL UNIQUE);";
        await cmd.ExecuteNonQueryAsync();
    }
    
    private async Task DropTestDatabaseAsync()
    {
        var scopedConnectionFactory = Services.Resolve<ScopedSystemConnectionFactory>();
        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();

        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "DROP TABLE IF EXISTS test;";
        await cmd.ExecuteNonQueryAsync();
    }
  
    //    

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task ItShouldCreateScopedConnections(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        IConnectionWrapper cn;
        await using (cn = await scopedConnectionFactory.CreateScopedConnectionAsync())
        {
            Assert.That(cn.RefCount, Is.EqualTo(1));
            Assert.That(cn.DangerousInstance, Is.Not.Null);
            await using (var cn1 = await scopedConnectionFactory.CreateScopedConnectionAsync())
            {
                Assert.That(cn.RefCount, Is.EqualTo(2));
                Assert.That(cn.DangerousInstance, Is.Not.Null);
                Assert.That(cn1.RefCount, Is.EqualTo(2));
                Assert.That(cn1.DangerousInstance, Is.SameAs(cn.DangerousInstance));
            }
            await using (var cn2 = await scopedConnectionFactory.CreateScopedConnectionAsync())
            {
                Assert.That(cn.RefCount, Is.EqualTo(2));
                Assert.That(cn.DangerousInstance, Is.Not.Null);
                Assert.That(cn2.RefCount, Is.EqualTo(2));
                Assert.That(cn2.DangerousInstance, Is.Not.Null);
                await using (var cn3 = await scopedConnectionFactory.CreateScopedConnectionAsync())
                {
                    Assert.That(cn.RefCount, Is.EqualTo(3));
                    Assert.That(cn.DangerousInstance, Is.Not.Null);
                    Assert.That(cn3.RefCount, Is.EqualTo(3));
                    Assert.That(cn3.DangerousInstance, Is.Not.Null);
                }
                Assert.That(cn.RefCount, Is.EqualTo(2));
                Assert.That(cn.DangerousInstance, Is.Not.Null);
                Assert.That(cn2.RefCount, Is.EqualTo(2));
                Assert.That(cn2.DangerousInstance, Is.Not.Null);
            }
            Assert.That(cn.RefCount, Is.EqualTo(1));
            Assert.That(cn.DangerousInstance, Is.Not.Null);
        }
        Assert.That(cn.RefCount, Is.EqualTo(0));
        Assert.That(cn.DangerousInstance, Is.Null);
    }

    //

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task ItShouldCreateScopedTransactions(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        Assert.That(cn.RefCount, Is.EqualTo(1));
        Assert.That(cn.DangerousInstance, Is.Not.Null);

        ITransactionWrapper tx;
        await using (tx = await cn.BeginStackedTransactionAsync())
        {
            Assert.That(tx.RefCount, Is.EqualTo(1));
            Assert.That(tx.DangerousInstance, Is.Not.Null);
            await using (var tx1 = await cn.BeginStackedTransactionAsync())
            {
                Assert.That(tx.RefCount, Is.EqualTo(2));
                Assert.That(tx.DangerousInstance, Is.Not.Null);
                Assert.That(tx1.RefCount, Is.EqualTo(2));
                Assert.That(tx1.DangerousInstance, Is.SameAs(tx.DangerousInstance));
            }
            await using (var tx2 = await cn.BeginStackedTransactionAsync())
            {
                Assert.That(tx.RefCount, Is.EqualTo(2));
                Assert.That(tx.DangerousInstance, Is.Not.Null);
                Assert.That(tx2.RefCount, Is.EqualTo(2));
                Assert.That(tx2.DangerousInstance, Is.Not.Null);
                await using (var tx3 = await cn.BeginStackedTransactionAsync())
                {
                    Assert.That(tx.RefCount, Is.EqualTo(3));
                    Assert.That(tx.DangerousInstance, Is.Not.Null);
                    Assert.That(tx3.RefCount, Is.EqualTo(3));
                    Assert.That(tx3.DangerousInstance, Is.Not.Null);
                }
                Assert.That(tx.RefCount, Is.EqualTo(2));
                Assert.That(tx.DangerousInstance, Is.Not.Null);
                Assert.That(tx2.RefCount, Is.EqualTo(2));
                Assert.That(tx2.DangerousInstance, Is.Not.Null);
            }
            Assert.That(tx.RefCount, Is.EqualTo(1));
            Assert.That(tx.DangerousInstance, Is.Not.Null);
        }
        Assert.That(tx.RefCount, Is.EqualTo(0));
        Assert.That(tx.DangerousInstance, Is.Null);
    }

    //

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task ItShouldQueryDatabase(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        {
            using var scope = Services.BeginLifetimeScope();
            var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

            await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
            await using var cmd = cn.CreateCommand();

            cmd.CommandText = "INSERT INTO test (name) VALUES ('test');";
            await cmd.ExecuteNonQueryAsync();
            
            cmd.CommandText = "SELECT COUNT(*) FROM test;";
            var result = await cmd.ExecuteScalarAsync();
            Assert.That(result, Is.EqualTo(1));
        }
        
        {
            using var scope = Services.BeginLifetimeScope();
            var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

            await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
            await using var cmd = cn.CreateCommand();

            cmd.CommandText = "INSERT INTO test (name) VALUES ('test');";
            await cmd.ExecuteNonQueryAsync();
            
            cmd.CommandText = "SELECT COUNT(*) FROM test;";
            var result = await cmd.ExecuteScalarAsync();
            Assert.That(result, Is.EqualTo(2));
        }
        
    }
    
    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task ItShouldUpdateAndCommitTransaction(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            await using var cmd = cn.CreateCommand();
            cmd.CommandText = "INSERT INTO test (name) VALUES ('test');";
            await cmd.ExecuteNonQueryAsync();
            tx.Commit();
        }

        await using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM test;";
            var result = await cmd.ExecuteScalarAsync();
            Assert.That(result, Is.EqualTo(1));
        }
    }
    
    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task OnlyOuterMostCommitMatters(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (var tx1 = await cn.BeginStackedTransactionAsync())
        {
            await using (var tx2 = await cn.BeginStackedTransactionAsync())
            {
                tx2.Commit();
            }
            await using var cmd = cn.CreateCommand();
            cmd.CommandText = "INSERT INTO test (name) VALUES ('test');";
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM test;";
            var result = await cmd.ExecuteScalarAsync();
            Assert.That(result, Is.EqualTo(0));
        }
    }

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task ItShouldUpdateAndImplicitlyRollbackTransaction(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (await cn.BeginStackedTransactionAsync())
        {
            await using var cmd = cn.CreateCommand();
            cmd.CommandText = "INSERT INTO test (name) VALUES ('test');";
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM test;";
            var result = await cmd.ExecuteScalarAsync();
            Assert.That(result, Is.EqualTo(0));
        }
    }

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task ItShouldUpdateAndCommitStackedTransactions(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (var tx1 = await cn.BeginStackedTransactionAsync())
        {
            await using (await cn.BeginStackedTransactionAsync())
            {
                await using var cmd2 = cn.CreateCommand();
                cmd2.CommandText = "INSERT INTO test (name) VALUES ('test');";
                await cmd2.ExecuteNonQueryAsync();
            }
            await using var cmd1 = cn.CreateCommand();
            cmd1.CommandText = "INSERT INTO test (name) VALUES ('test');";
            await cmd1.ExecuteNonQueryAsync();
            tx1.Commit();
        }

        await using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM test;";
            var result = await cmd.ExecuteScalarAsync();
            Assert.That(result, Is.EqualTo(2));
        }
    }
    
    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task ItShouldUpdateAndImplicitlyRollbackStackedTransactions(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (await cn.BeginStackedTransactionAsync())
        {
            await using (await cn.BeginStackedTransactionAsync())
            {
                await using var cmd2 = cn.CreateCommand();
                cmd2.CommandText = "INSERT INTO test (name) VALUES ('test');";
                await cmd2.ExecuteNonQueryAsync();
            }
            await using var cmd1 = cn.CreateCommand();
            cmd1.CommandText = "INSERT INTO test (name) VALUES ('test');";
            await cmd1.ExecuteNonQueryAsync();
        }

        await using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM test;";
            var result = await cmd.ExecuteScalarAsync();
            Assert.That(result, Is.EqualTo(0));
        }
    }

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task ItShouldAbortTransactionOnError(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        await using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();

        await using var cmd1 = cn.CreateCommand();
        cmd1.CommandText = "SELECT COUNT(*) FROM test;";
        var result1 = await cmd1.ExecuteScalarAsync();
        Assert.That(result1, Is.EqualTo(0));

        cmd1.CommandText = "INSERT INTO test (unique_name) VALUES ('test');";
        await cmd1.ExecuteNonQueryAsync();

        Assert.That(cn.HasTransaction, Is.False);

        Exception exception = null;
        await using (await cn.BeginStackedTransactionAsync())
        {
            await using (await cn.BeginStackedTransactionAsync())
            {
                Assert.That(cn.HasTransaction, Is.True);
                try
                {
                    await using var cmd2 = cn.CreateCommand();
                    cmd2.CommandText = "INSERT INTO test (unique_name) VALUES ('test');";
                    await cmd2.ExecuteNonQueryAsync();
                }
                catch (OdinDatabaseException e) when (e.IsUniqueConstraintViolation)
                {
                    exception = e;
                    Assert.That(cn.HasTransaction, Is.False);
                }
                await using (var cmd = cn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM test;";
                    var result = await cmd.ExecuteScalarAsync();
                    Assert.That(result, Is.EqualTo(1));
                }
            }
        }

        await using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM test;";
            var result = await cmd.ExecuteScalarAsync();
            Assert.That(result, Is.EqualTo(1));
        }

        Assert.That(cn.HasTransaction, Is.False);
        Assert.That(exception, Is.Not.Null);
        Assert.That(exception.GetType(), Is.EqualTo(typeof(OdinDatabaseException)));
    }


    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task ItShouldCreateCmdWithParamsBeforeTransaction(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        await using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();

        {
            await using var cmd1 = cn.CreateCommand();
            var nameParam = cmd1.CreateParameter();
            nameParam.ParameterName = "@name";
            nameParam.Value = "test";
            cmd1.Parameters.Add(nameParam);
            cmd1.CommandText = "INSERT INTO test (name) VALUES (@name);";

            await using var tx = await cn.BeginStackedTransactionAsync();
            await cmd1.ExecuteNonQueryAsync();
            tx.Commit();
        }

        await using var cmd2 = cn.CreateCommand();
        cmd2.CommandText = "SELECT COUNT(*) FROM test;";
        var result2 = await cmd2.ExecuteScalarAsync();
        Assert.That(result2, Is.EqualTo(1));
    }


    [Test]
    [TestCase(DatabaseType.Sqlite)]
    #if RUN_POSTGRES_TESTS
    [TestCase(DatabaseType.Postgres)]
    #endif
    public async Task ItShouldUpdateOnIsolatedScopes(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();
        
        using var outerScope = Services.BeginLifetimeScope();
        var outerScopedConnectionFactory = outerScope.Resolve<ScopedSystemConnectionFactory>();
        await using var outerCn = await outerScopedConnectionFactory.CreateScopedConnectionAsync();

        async Task Test(bool commit)
        {
            await Task.Delay(10);
            
            // ReSharper disable once AccessToDisposedClosure
            using var scope = outerScope.BeginLifetimeScope();
            var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

            await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
            await using var tx = await cn.BeginStackedTransactionAsync();
            
            Assert.That(cn.RefCount, Is.EqualTo(1));
            Assert.That(tx.RefCount, Is.EqualTo(1));
                
            await using var cmd = cn.CreateCommand();
            cmd.CommandText = "INSERT INTO test (name) VALUES ('test');";
            await cmd.ExecuteNonQueryAsync();

            if (commit)
            {
                tx.Commit();
            }
        }

        var tasks = new List<Task>();
        for (var i = 0; i < 10; i++)
        {
            var i1 = i;
            tasks.Add(Task.Run(() => Test((i1 & 1) == 0)));
        }

        await Task.WhenAll(tasks);
        
        await using (var cmd = outerCn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM test;";
            var result = await cmd.ExecuteScalarAsync();
            Assert.That(result, Is.EqualTo(5));
        }
    }
    
    //

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    public async Task ItShouldDetectParallelism(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        {
            using var scope = Services.BeginLifetimeScope();
            var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

            const string busySql =
                """
                WITH RECURSIVE busy_wait(counter) AS (
                    VALUES(1)
                    UNION ALL
                    SELECT counter + 1 
                    FROM busy_wait 
                    WHERE counter < 20000000
                )
                SELECT COUNT(*) FROM busy_wait;
                """;

            await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
            await using var cmd1 = cn.CreateCommand();
            cmd1.CommandText = busySql;
            await using var cmd2 = cn.CreateCommand();
            cmd2.CommandText = busySql;

            var task1 = Task.Run(async () =>
            {
                await Task.Delay(10);
                await cmd1.ExecuteScalarAsync();
            });

            var task2 = Task.Run(async () =>
            {
                await Task.Delay(200);
                await cmd2.ExecuteScalarAsync();
            });

            // Good!
            Assert.DoesNotThrowAsync(async () => await task1);

            // Bad!
            var ex = Assert.ThrowsAsync<OdinDatabaseException>(async () => await task2);
            Assert.That(ex!.Message, Does.StartWith("Parallelism detected (ExecuteScalarAsync)"));

            var logEventMemoryStore = Services!.Resolve<ILogEventMemoryStore>();
            var errorLogs = logEventMemoryStore.GetLogEvents()[LogEventLevel.Error];
            logEventMemoryStore.Clear(LogEventLevel.Error);

            Assert.That(errorLogs.Count, Is.EqualTo(1));
            var found = errorLogs.Any(e => e.RenderMessage().Contains("Parallelism detected (ExecuteScalarAsync)"));
            Assert.That(found, Is.True);
        }
    }

    //

    private static readonly object[] ActionKinds =
    [
        new object[] { "pre-commit", (Action<ScopedSystemConnectionFactory, Func<Task>>)((f, a) => f.AddPreCommitAction(a)) },
        new object[] { "post-commit", (Action<ScopedSystemConnectionFactory, Func<Task>>)((f, a) => f.AddPostCommitAction(a)) },
        new object[] { "post-rollback", (Action<ScopedSystemConnectionFactory, Func<Task>>)((f, a) => f.AddPostRollbackAction(a)) },
    ];

    [Test]
    [TestCaseSource(nameof(ActionKinds))]
    public async Task ItShouldFailToAddAnActionOutsideTransaction(string kind, Action<ScopedSystemConnectionFactory, Func<Task>> add)
    {
        await RegisterServicesAsync(DatabaseType.Sqlite);
        await CreateTestDatabaseAsync();

        await using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();

        var exception = Assert.Throws<OdinDatabaseException>(() => add(scopedConnectionFactory, () => Task.CompletedTask));
        Assert.That(exception!.Message, Does.StartWith($"Must be in a transaction to add a {kind} action"));

        Services?.Resolve<ILogEventMemoryStore>().Clear(LogEventLevel.Error);
    }

    //

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    public async Task ItShouldRunPostCommitActions(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        await using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        var postCommitText = "";

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            scopedConnectionFactory.AddPostCommitAction(() =>
            {
                postCommitText += "Hello";
                return Task.CompletedTask;
            });
            tx.Commit();
        }

        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            scopedConnectionFactory.AddPostCommitAction(() =>
            {
                postCommitText += "I'm never run because of implicit rollback";
                return Task.CompletedTask;
            });
        }

        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            tx.Commit();
        }

        Assert.That(postCommitText, Is.EqualTo("Hello"));
    }

    //

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    public async Task ItShouldRunPreCommitActionsBeforeTheCommitOnly(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        await using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        var ran = new List<string>();
        Task Note(string what)
        {
            ran.Add(what);
            return Task.CompletedTask;
        }

        // Another connection doesn't see the transaction's row while the pre-commit actions run, and does after. Opened
        // here, so the action only queries, well within the pre-commit limit
        await using var other = Services.BeginLifetimeScope();
        await using var otherCn = await other.Resolve<ScopedSystemConnectionFactory>().CreateScopedConnectionAsync();
        async Task<string> RowsSeenElsewhere()
        {
            await using var count = otherCn.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM test;";
            return $"{await count.ExecuteScalarAsync()} rows";
        }

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            await using var insert = cn.CreateCommand();
            insert.CommandText = "INSERT INTO test (name) VALUES ('test');";
            await insert.ExecuteNonQueryAsync();
            scopedConnectionFactory.AddPostCommitAction(async () => await Note($"post: {await RowsSeenElsewhere()}"));
            scopedConnectionFactory.AddPreCommitAction(async () => await Note($"pre: {await RowsSeenElsewhere()}"));
            tx.Commit();
        }

        await using (var _ = await cn.BeginStackedTransactionAsync())
        {
            scopedConnectionFactory.AddPreCommitAction(() => Note("never run: the transaction rolls back"));
        }

        Exception misuse = null;
        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            scopedConnectionFactory.AddPreCommitAction(async () =>
            {
                misuse = await TryAsync(() => cn.BeginStackedTransactionAsync());
                misuse ??= await TryAsync(() =>
                {
                    scopedConnectionFactory.AddPostCommitAction(() => Task.CompletedTask);
                    return Task.CompletedTask;
                });
            });
            tx.Commit();
        }
        Assert.That(misuse, Is.TypeOf<OdinDatabaseException>().And.Message.Contains("in a pre-commit action"),
            "a pre-commit action that begins a transaction");
        Services.Resolve<ILogEventMemoryStore>().Clear(LogEventLevel.Error);

        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            scopedConnectionFactory.AddPreCommitAction(() => throw new InvalidOperationException("a failing pre-commit action"));
            scopedConnectionFactory.AddPreCommitAction(() => Note("pre after a failure"));
            scopedConnectionFactory.AddPostCommitAction(() => Note("committed anyway"));
            tx.Commit();
        }

        Assert.That(ran, Is.EqualTo(new[] { "pre: 0 rows", "post: 1 rows", "pre after a failure", "committed anyway" }));

        var logged = Services.Resolve<ILogEventMemoryStore>().GetLogEvents().GetValueOrDefault(LogEventLevel.Warning) ?? [];
        Assert.That(logged.Select(e => e.RenderMessage()), Has.Some.Contains("action failed").And.Some.Contains("a failing pre-commit action"),
            "the failure is logged");
    }

    private static async Task<Exception> TryAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    public async Task ItShouldCommitWithoutWaitingLongForPreCommitActions(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        await using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = false;

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        var commit = Task.Run(async () =>
        {
            await using (var tx = await cn.BeginStackedTransactionAsync())
            {
                scopedConnectionFactory.AddPreCommitAction(async () =>
                {
                    await release.Task;
                    finished.SetResult();
                });
                scopedConnectionFactory.AddPostCommitAction(() =>
                {
                    committed = true;
                    return Task.CompletedTask;
                });
                tx.Commit();
            }
        });

        await commit.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.That((committed, finished.Task.IsCompleted), Is.EqualTo((true, false)),
            "(committed, the slow pre-commit action finished)");

        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the slow pre-commit action still finishes, after the commit
    }



    [Test]
    [TestCase(DatabaseType.Sqlite)]
    public async Task ItShouldRunPostRollbackActions(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        await using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        var postCommitText = "";

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            scopedConnectionFactory.AddPostRollbackAction(() =>
            {
                postCommitText += "Hello";
                return Task.CompletedTask;
            });
        }

        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            scopedConnectionFactory.AddPostRollbackAction(() =>
            {
                postCommitText += "I'm never run because of explicit commit";
                return Task.CompletedTask;
            });
            tx.Commit();
        }

        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
        }

        Assert.That(postCommitText, Is.EqualTo("Hello"));
    }


    //

    // A post-commit action that opens its own transaction used to be re-run: at that point the
    // ref count is already zero, so the nested BeginStackedTransactionAsync did not stack, it
    // started a fresh outermost transaction, and disposing that one iterated the action list
    // again because it had not been cleared yet.
    [Test]
    [TestCase(DatabaseType.Sqlite)]
    public async Task ItShouldNotRerunPostCommitActionsWhenAnActionStartsItsOwnTransaction(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        await using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        var runCount = 0;

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            scopedConnectionFactory.AddPostCommitAction(async () =>
            {
                // Only the first run opens a transaction, so a re-run stops here instead of
                // recursing until the stack gives out.
                if (++runCount > 1)
                {
                    return;
                }

                await using var innerTx = await cn.BeginStackedTransactionAsync();
                innerTx.Commit();
            });
            tx.Commit();
        }

        Assert.That(runCount, Is.EqualTo(1));
    }

    //

    [Test]
    [TestCase(DatabaseType.Sqlite)]
    public async Task ItShouldNotRerunPostRollbackActionsWhenAnActionStartsItsOwnTransaction(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        await using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        var runCount = 0;

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            scopedConnectionFactory.AddPostRollbackAction(async () =>
            {
                if (++runCount > 1)
                {
                    return;
                }

                await using var innerTx = await cn.BeginStackedTransactionAsync();
            });
            // no commit: implicit rollback
        }

        Assert.That(runCount, Is.EqualTo(1));
    }

    //

    // The transaction is fully torn down before the actions run, so an action sees a clean slate.
    [Test]
    [TestCase(DatabaseType.Sqlite)]
    public async Task ItShouldHaveNoTransactionWhilePostCommitActionsRun(DatabaseType databaseType)
    {
        await RegisterServicesAsync(databaseType);
        await CreateTestDatabaseAsync();

        await using var scope = Services.BeginLifetimeScope();
        var scopedConnectionFactory = scope.Resolve<ScopedSystemConnectionFactory>();

        bool? hasTransaction = null;

        await using var cn = await scopedConnectionFactory.CreateScopedConnectionAsync();
        await using (var tx = await cn.BeginStackedTransactionAsync())
        {
            scopedConnectionFactory.AddPostCommitAction(() =>
            {
                hasTransaction = scopedConnectionFactory.HasTransaction;
                return Task.CompletedTask;
            });
            tx.Commit();
        }

        Assert.That(hasTransaction, Is.False);
    }

}
