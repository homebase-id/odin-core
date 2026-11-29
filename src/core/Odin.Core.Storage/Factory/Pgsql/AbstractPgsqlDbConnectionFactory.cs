using System.Data.Common;
using System.Threading.Tasks;
using Npgsql;

namespace Odin.Core.Storage.Factory.Pgsql;

#nullable enable

/// <param name="options">Server settings for every connection (Npgsql's Options, e.g. "-c name=value"), after the
/// connection string's own</param>
public abstract class AbstractPgsqlDbConnectionFactory(string connectionString, string? options = null)
{
    private readonly string _connectionString = WithOptions(new NpgsqlConnectionStringBuilder(connectionString)
    {
        KeepAlive = 30,
    }, options).ConnectionString;

    private static NpgsqlConnectionStringBuilder WithOptions(NpgsqlConnectionStringBuilder builder, string? options)
    {
        builder.Options = $"{builder.Options} {options}".Trim();
        return builder;
    }

    //

    public DatabaseType DatabaseType => DatabaseType.Postgres;

    //

    public async Task<DbConnection> OpenAsync()
    {
        return await PgsqlConcreteConnectionFactory.CreateAsync(_connectionString);
    }

    //

    public async Task CloseAsync(DbConnection connection)
    {
        await connection.DisposeAsync();
    }
}