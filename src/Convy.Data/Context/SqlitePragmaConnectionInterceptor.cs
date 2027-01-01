using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Convy.Data.Context;

/// <summary>
/// Configures SQLite connections on open: sets <c>PRAGMA busy_timeout</c> on every connection
/// so concurrent writers wait instead of failing immediately with <c>SQLITE_BUSY</c>, and enables
/// <c>PRAGMA journal_mode = WAL</c> once per file-backed database.
/// </summary>
public sealed class SqlitePragmaConnectionInterceptor : DbConnectionInterceptor
{
    public const int DefaultBusyTimeoutMs = 5000;

    private readonly int _busyTimeoutMs;
    private readonly ConcurrentDictionary<string, byte> _walEnabled = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public SqlitePragmaConnectionInterceptor(int busyTimeoutMs = DefaultBusyTimeoutMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(busyTimeoutMs);
        _busyTimeoutMs = busyTimeoutMs;
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        base.ConnectionOpened(connection, eventData);

        if (connection is not SqliteConnection sqliteConnection)
        {
            return;
        }

        // Set busy_timeout first so journal_mode = WAL waits rather than throwing SQLITE_BUSY on startup.
        using (var timeoutCmd = sqliteConnection.CreateCommand())
        {
            timeoutCmd.CommandText = $"PRAGMA busy_timeout = {_busyTimeoutMs};";
            timeoutCmd.ExecuteNonQuery();
        }

        if (TryGetFileDataSourceKey(sqliteConnection, out var key) && !_walEnabled.ContainsKey(key))
        {
            using var walCmd = sqliteConnection.CreateCommand();
            walCmd.CommandText = "PRAGMA journal_mode = WAL;";
            var mode = walCmd.ExecuteScalar() as string;
            if (string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                _walEnabled.TryAdd(key, 0);
            }
        }
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken).ConfigureAwait(false);

        if (connection is not SqliteConnection sqliteConnection)
        {
            return;
        }

        // Set busy_timeout first so journal_mode = WAL waits rather than throwing SQLITE_BUSY on startup.
        await using (var timeoutCmd = sqliteConnection.CreateCommand())
        {
            timeoutCmd.CommandText = $"PRAGMA busy_timeout = {_busyTimeoutMs};";
            await timeoutCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (TryGetFileDataSourceKey(sqliteConnection, out var key) && !_walEnabled.ContainsKey(key))
        {
            await using var walCmd = sqliteConnection.CreateCommand();
            walCmd.CommandText = "PRAGMA journal_mode = WAL;";
            var mode = await walCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                _walEnabled.TryAdd(key, 0);
            }
        }
    }

    private static bool TryGetFileDataSourceKey(SqliteConnection connection, out string key)
    {
        key = string.Empty;
        if (string.IsNullOrWhiteSpace(connection.ConnectionString))
        {
            return false;
        }

        var builder = new SqliteConnectionStringBuilder(connection.ConnectionString);
        var dataSource = builder.DataSource;
        if (builder.Mode == SqliteOpenMode.Memory
            || string.IsNullOrWhiteSpace(dataSource)
            || string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
            || dataSource.StartsWith("file::memory:", StringComparison.OrdinalIgnoreCase)
            || dataSource.Contains("mode=memory", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        key = dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            ? dataSource
            : Path.GetFullPath(dataSource);
        return true;
    }
}
