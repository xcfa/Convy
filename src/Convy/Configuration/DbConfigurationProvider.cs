using Convy.Data.Context;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Convy.Configuration;

/// <summary>
/// Reads the <c>UserSettings</c> table and exposes each row as
/// <c>UserSettings:{Key}</c> in the configuration tree; a key that is a path
/// (<c>Extensions:settings:prowlarr:values:url</c>, what the Sources page saves) as itself.
/// <see cref="Load"/> synchronously reads existing rows from SQLite during configuration
/// startup so eager <c>.Get&lt;T&gt;()</c> reads and <c>ValidateOnStart()</c> observe
/// DB-backed settings; <see cref="ReloadAsync"/> refreshes after migrations and on every
/// settings write.
/// </summary>
public sealed class DbConfigurationProvider : ConfigurationProvider
{
    private readonly string _connectionString;
    private readonly SqlitePragmaConnectionInterceptor _pragmaInterceptor;

    public DbConfigurationProvider(string connectionString, SqlitePragmaConnectionInterceptor? pragmaInterceptor = null)
    {
        _connectionString = connectionString;
        _pragmaInterceptor = pragmaInterceptor ?? new SqlitePragmaConnectionInterceptor();
    }

    /// <summary>
    /// Synchronously reads existing <c>UserSettings</c> rows from SQLite if the database file
    /// and table already exist. Tolerates missing files and unmigrated schemas on first run
    /// without prematurely creating an empty SQLite file.
    /// </summary>
    public override void Load()
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var builder = new SqliteConnectionStringBuilder(_connectionString);
            var dataSource = builder.DataSource;
            if (string.IsNullOrWhiteSpace(dataSource))
            {
                Data = data;
                return;
            }

            var isMemory = builder.Mode == SqliteOpenMode.Memory
                           || dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase);
            if (isMemory)
            {
                Data = data;
                return;
            }

            var isUri = dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
            if (!isUri && !File.Exists(dataSource))
            {
                Data = data;
                return;
            }

            // Open ReadWrite (not ReadOnly, which fails on WAL-mode DBs after clean shutdown
            // when -shm/-wal files have been removed; and not ReadWriteCreate, so a missing
            // file is never created prematurely).
            builder.Mode = SqliteOpenMode.ReadWrite;

            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();

            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout = 5000;";
                pragma.ExecuteNonQuery();
            }

            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Key, Value FROM UserSettings;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                var value = reader.IsDBNull(1) ? null : reader.GetString(1);
                data[MapKey(key)] = value;
            }
        }
        catch (SqliteException)
        {
            // Database or UserSettings table may not exist yet (first run before migrations).
        }

        Data = data;
    }

    /// <summary>Reads the table asynchronously, replaces the data and fires change tokens.</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var options = new DbContextOptionsBuilder<SettingsDbContext>()
                .UseSqlite(_connectionString)
                .AddInterceptors(_pragmaInterceptor)
                .Options;

            await using var db = new SettingsDbContext(options);

            var entries = await db.UserSettings
                .AsNoTracking()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var entry in entries)
            {
                data[MapKey(entry.Key)] = entry.Value;
            }
        }
        catch (SqliteException)
        {
            // Table may not exist yet (pre-migration). Start with empty data.
        }

        Data = data;
        OnReload();
    }

    private static string MapKey(string key) =>
        key.Contains(':', StringComparison.Ordinal) ? key : $"UserSettings:{key}";
}
