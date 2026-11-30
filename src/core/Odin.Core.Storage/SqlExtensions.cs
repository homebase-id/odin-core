using Odin.Core.Storage.Factory;
using System;
using System.Collections.Generic;
using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Odin.Core.Storage;

#nullable enable

//

public static class ConnectionWrapperExtensions
{
    public static async Task<bool> TableExistsAsync(
        this IConnectionWrapper connectionWrapper,
        string tableName,
        string schema = "public")
    {
        var sql = connectionWrapper.DatabaseType switch
        {
            DatabaseType.Sqlite => $"""
                                    SELECT EXISTS (
                                      SELECT 1 FROM sqlite_master
                                      WHERE type = 'table' 
                                      AND LOWER(name) = LOWER('{tableName}')
                                    );
                                    """,
            DatabaseType.Postgres => $"""
                                      SELECT EXISTS (
                                        SELECT 1 FROM pg_tables 
                                        WHERE LOWER(schemaname) = LOWER('{schema}') 
                                        AND LOWER(tablename) = LOWER('{tableName}')
                                      );
                                      """,
            _ => throw new NotSupportedException($"Database type {connectionWrapper.DatabaseType} not supported")
        };

        await using var cmd = connectionWrapper.CreateCommand();
        cmd.CommandText = sql;

        var rs = await cmd.ExecuteScalarAsync();

        return connectionWrapper.DatabaseType switch
        {
            DatabaseType.Sqlite => Convert.ToInt32(rs) > 0,
            DatabaseType.Postgres => Convert.ToBoolean(rs),
            _ => false
        };
    }
}

//

public static class CommandWrapperExtensions
{
    public static string SqlNow(this ICommandWrapper commandWrapper) => SqlNow(commandWrapper.DatabaseType);

    /// <summary>The database's now, in whole Unix milliseconds: what a row's created and modified are stamped with</summary>
    public static string SqlNow(DatabaseType databaseType)
    {
        return databaseType
            switch {
                // Rounded: julianday counts whole milliseconds, but as a fraction of a day, and a CAST cut more than half
                // of them one short (#2234)
                DatabaseType.Sqlite => "CAST(ROUND((julianday('now') - 2440587.5) * 86400000) AS INTEGER)",
                // The statement's time, not the transaction's start: after the writer lock (ScopedIdentityConnectionFactory,
                // #2220). Stable within one statement, as SQLite's 'now' is
                // Whole milliseconds, truncated, as UnixTimeUtc's: a fraction compared with a stored (rounded) value
                // let the feed's cursor pass a row written later in the same millisecond
                DatabaseType.Postgres => "FLOOR(EXTRACT(EPOCH FROM statement_timestamp() AT TIME ZONE 'UTC') * 1000)",
                _ => throw new NotSupportedException($"Database type {databaseType} not supported")
            };
    }

    public static string SqlMax(this ICommandWrapper commandWrapper)
    {
        return commandWrapper.DatabaseType
            switch
        {
            DatabaseType.Sqlite => "MAX",
            DatabaseType.Postgres => "GREATEST",
            _ => throw new NotSupportedException($"Database type {commandWrapper.DatabaseType} not supported")
        };
    }

    public static void AddParameter(
        this ICommandWrapper commandWrapper,
        string parameterName,
        DbType dbType,
        object? value)
    {
        var param = commandWrapper.CreateParameter();
        param.ParameterName = parameterName;
        param.DbType = dbType;
        param.Value = value ?? DBNull.Value;
        commandWrapper.Parameters.Add(param);
    }

    public static void AddParameter(
        this ICommandWrapper commandWrapper,
        string parameterName,
        DbType dbType,
        Guid? value)
    {
        if (dbType != DbType.Binary)
        {
            throw new ArgumentException("DbType must be Binary for Guid parameters", nameof(dbType));
        }

        var param = commandWrapper.CreateParameter();
        param.ParameterName = parameterName;
        param.DbType = dbType;
        param.Value = value == null ? DBNull.Value : value.Value.ToByteArray();
        commandWrapper.Parameters.Add(param);
    }

    public static void AddParameter(
        this ICommandWrapper commandWrapper,
        string parameterName,
        DbType dbType,
        Guid value)
    {
        if (dbType != DbType.Binary)
        {
            throw new ArgumentException("DbType must be Binary for Guid parameters", nameof(dbType));
        }

        var param = commandWrapper.CreateParameter();
        param.ParameterName = parameterName;
        param.DbType = dbType;
        param.Value = value.ToByteArray();
        commandWrapper.Parameters.Add(param);
    }

    public static void AddParameter(
        this ICommandWrapper commandWrapper,
        string parameterName,
        Guid value)
    {
        commandWrapper.AddParameter(parameterName, DbType.Binary, value);
    }

    public static void AddParameter(
        this ICommandWrapper commandWrapper,
        string parameterName,
        Guid? value)
    {
        commandWrapper.AddParameter(parameterName, DbType.Binary, value);
    }

}

public static class SqlExtensions
{
    public static string ToSql(this byte[] bytes, DatabaseType databaseType)
    {
        return databaseType switch
        {
            DatabaseType.Sqlite => $"x'{Convert.ToHexString(bytes)}'",
            DatabaseType.Postgres => $"'\\x{Convert.ToHexString(bytes)}'",
            _ => throw new NotSupportedException($"Database type {databaseType} not supported")
        };
    }

    public static string BytesToSql(this Guid guid, DatabaseType databaseType)
    {
        return guid.ToByteArray().ToSql(databaseType);
    }
}

//

public static class SqlHelper
{
    public static async Task DeleteTableAsync(IConnectionWrapper cn, string tableName)
    {
        await using var deleteCommand = cn.CreateCommand();
        deleteCommand.CommandText = $"DROP TABLE IF EXISTS {tableName};";
        await deleteCommand.ExecuteNonQueryAsync();
    }

    public static async Task<string> GetTableCommentAsync(IConnectionWrapper cn, string tableName)
    {
        await using var cmd = cn.CreateCommand();

        if (cn.DatabaseType == DatabaseType.Postgres)
        {
            cmd.CommandText = $"SELECT obj_description('{tableName}'::regclass);";
            var result = await cmd.ExecuteScalarAsync();
            return result as string ?? string.Empty;
        }
        else // SQLite
        {
            cmd.CommandText = $"SELECT sql FROM sqlite_master WHERE type = 'table' AND name = '{tableName}';";
            var sql = await cmd.ExecuteScalarAsync() as string;
            if (string.IsNullOrEmpty(sql))
                return string.Empty;

            var match = Regex.Match(sql, @"--\s*(\{.*?\})");
            return match.Success ? match.Groups[1].Value : string.Empty;
        }
    }


    // -1 means invalid version
    public static async Task<Int64> GetTableVersionAsync(IConnectionWrapper cn, string tableName)
    {
        var comment = await GetTableCommentAsync(cn, tableName);

        if (string.IsNullOrEmpty(comment))
            return -1;
        try
        {
            var json = JsonSerializer.Deserialize<Dictionary<string, Int64>>(comment);
            if (json == null)
                return -1;

            return json.TryGetValue("Version", out Int64 version) ? version : -1; // Default if "Version" key is missing
        }
        catch (JsonException)
        {
            return -1; // Handle invalid JSON
        }
    }

    public static async Task<int> RenameAsync(IConnectionWrapper cn, string oldName, string newName)
    {
        await using var renameCommand = cn.CreateCommand();
        {
            renameCommand.CommandText = $"ALTER TABLE {oldName} RENAME TO {newName};";
            var affected = await renameCommand.ExecuteNonQueryAsync();
            await ResyncRowIdSequenceAsync(cn, newName);
            return affected;
        }
    }

    /// <summary>
    /// Postgres only. Renaming a table does not re-seed the sequence behind its rowId column, and
    /// migrations copy rows across with explicit rowId values, which never advances the new table's
    /// sequence. Without this the first inserts after a migration collide on the rowId primary key,
    /// which TryInsertAsync then silently reports as a plain uniqueness conflict.
    /// Forward-only and idempotent. No-op on Sqlite, where AUTOINCREMENT already tracks the highest
    /// rowid ever inserted (including explicitly supplied ones), and no-op on empty tables and on
    /// tables that have no auto-generated rowId column.
    /// </summary>
    public static async Task ResyncRowIdSequenceAsync(IConnectionWrapper cn, string tableName)
    {
        if (cn.DatabaseType != DatabaseType.Postgres)
            return;

        // Look the sequence up through pg_depend rather than pg_get_serial_sequence(): the latter
        // throws when the table has no rowId column, this yields no rows.
        string? sequenceName;
        await using (var lookupCommand = cn.CreateCommand())
        {
            lookupCommand.CommandText =
                $"""
                 SELECT s.oid::regclass::text
                 FROM pg_class s
                 JOIN pg_depend d ON d.objid = s.oid AND d.deptype = 'a'
                 JOIN pg_class t ON t.oid = d.refobjid
                 JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = d.refobjsubid
                 WHERE s.relkind = 'S' AND t.oid = '{tableName}'::regclass AND lower(a.attname) = 'rowid';
                 """;
            sequenceName = await lookupCommand.ExecuteScalarAsync() as string;
        }

        if (string.IsNullOrEmpty(sequenceName))
            return;

        await using var setvalCommand = cn.CreateCommand();
        {
            setvalCommand.CommandText =
                $"""
                 SELECT setval('{sequenceName}', q.mx)
                 FROM (SELECT max(rowId) AS mx FROM {tableName}) q
                 WHERE q.mx IS NOT NULL
                   AND q.mx > COALESCE(pg_sequence_last_value('{sequenceName}'::regclass), 0);
                 """;
            await setvalCommand.ExecuteNonQueryAsync();
        }
    }

    public static async Task<int> GetCountAsync(IConnectionWrapper cn, string tableName)
    {
        await using var renameCommand = cn.CreateCommand();
        {
            renameCommand.CommandText = $"SELECT COUNT(*) FROM {tableName};";
            var count = await renameCommand.ExecuteScalarAsync();
            if (count == null || count == DBNull.Value || !(count is int || count is long))
                return -1;
            else
                return Convert.ToInt32(count);
        }
    }


    /// <summary>
    /// Create a table and add a version COMMENT (JSON objectg with version info). It's important that this
    /// operation is idempotent so that the comment is only added if the table is created. That's why special
    /// code is required below for PostgressSQL
    /// </summary>
    /// <param name="cn"></param>
    /// <param name="tableName"></param>
    /// <param name="createSql"></param>
    /// <param name="commentSql"></param>
    /// <returns></returns>
    public static async Task CreateTableWithCommentAsync(IConnectionWrapper cn, string tableName, string createSql, string commentSql)
    {
        await using var cmd = cn.CreateCommand();

        if (cn.DatabaseType == DatabaseType.Sqlite)
        {
            // SQLite is idempotent because the comment is embedded in the table SQL
            cmd.CommandText = createSql;
            await cmd.ExecuteNonQueryAsync();
            return;
        }

        // PostgresSQL
        var sql =
          $"""
                DO $$
                BEGIN
                    IF to_regclass('{tableName}') IS NULL THEN
                        {createSql}
                        {commentSql}
                    END IF;
                END $$;
                """;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }


}