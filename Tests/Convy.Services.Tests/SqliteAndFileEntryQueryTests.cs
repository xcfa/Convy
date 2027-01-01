using Convy.Data.Context;
using Convy.Data.Entities;
using Convy.Services.Files;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Convy.Services.Tests;

public sealed class SqliteAndFileEntryQueryTests
{
    private sealed class Factory<TContext>(DbContextOptions<TContext> options, Func<DbContextOptions<TContext>, TContext> create)
        : IDbContextFactory<TContext> where TContext : DbContext
    {
        public TContext CreateDbContext() => create(options);
    }

    [Fact]
    public async Task FileBackedSqliteEnablesWalAndBusyTimeoutAndCreatesFileEntryIndexes()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "convy-sqlite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "convy.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        try
        {
            var interceptor = new SqlitePragmaConnectionInterceptor();
            var convyOptions = new DbContextOptionsBuilder<ConvyDbContext>()
                .UseSqlite(connectionString)
                .AddInterceptors(interceptor)
                .Options;
            var settingsOptions = new DbContextOptionsBuilder<SettingsDbContext>()
                .UseSqlite(connectionString, sqlite => sqlite.MigrationsHistoryTable("__EFMigrationsHistorySettings"))
                .AddInterceptors(interceptor)
                .Options;

            await using (var db = new ConvyDbContext(convyOptions))
            {
                await db.Database.MigrateAsync();
                await db.Database.OpenConnectionAsync();

                var connection = db.Database.GetDbConnection();
                await using var modeCmd = connection.CreateCommand();
                modeCmd.CommandText = "PRAGMA journal_mode;";
                Assert.Equal("wal", (await modeCmd.ExecuteScalarAsync() as string)?.ToLowerInvariant());

                await using var timeoutCmd = connection.CreateCommand();
                timeoutCmd.CommandText = "PRAGMA busy_timeout;";
                Assert.Equal(5000L, Convert.ToInt64(await timeoutCmd.ExecuteScalarAsync()));

                await using var indexCmd = connection.CreateCommand();
                indexCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'FileEntries';";
                var indexes = new List<string>();
                await using var reader = await indexCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    indexes.Add(reader.GetString(0));
                }

                Assert.Contains("IX_FileEntries_InfoHash_LinkedDate", indexes);
                Assert.Contains("IX_FileEntries_LinkedDate", indexes);
            }

            await using (var settingsDb = new SettingsDbContext(settingsOptions))
            {
                await settingsDb.Database.MigrateAsync();
                await settingsDb.Database.OpenConnectionAsync();

                var connection = settingsDb.Database.GetDbConnection();
                await using var timeoutCmd = connection.CreateCommand();
                timeoutCmd.CommandText = "PRAGMA busy_timeout;";
                Assert.Equal(5000L, Convert.ToInt64(await timeoutCmd.ExecuteScalarAsync()));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task InMemorySqliteSetsBusyTimeoutWithoutFailingWal()
    {
        var interceptor = new SqlitePragmaConnectionInterceptor();
        await using var connection = new SqliteConnection("DataSource=:memory:");
        var options = new DbContextOptionsBuilder<ConvyDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options;

        await using var db = new ConvyDbContext(options);
        await db.Database.OpenConnectionAsync();

        await using var timeoutCmd = connection.CreateCommand();
        timeoutCmd.CommandText = "PRAGMA busy_timeout;";
        Assert.Equal(5000L, Convert.ToInt64(await timeoutCmd.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task FileEntryQueryServiceFiltersByInfoHashAndDateRangeNewestFirst()
    {
        using var db = new TestDb();
        var t1 = new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 3, 3, 14, 0, 0, TimeSpan.Zero);

        await using (var ctx = db.CreateDbContext())
        {
            ctx.FileEntries.AddRange(
                new FileEntry { Provider = "qbittorrent", InfoHash = "h1", FilePath = "a.mkv", TargetPath = "/m/a.mkv", TorrentName = "Alpha", LinkedDate = t1 },
                new FileEntry { Provider = "qbittorrent", InfoHash = "h1", FilePath = "b.mkv", TargetPath = "/m/b.mkv", TorrentName = "Alpha", LinkedDate = t3 },
                new FileEntry { Provider = "qbittorrent", InfoHash = "h2", FilePath = "c.mkv", TargetPath = "/m/c.mkv", TorrentName = "Beta", LinkedDate = t2 });
            await ctx.SaveChangesAsync();
        }

        var service = new FileEntryQueryService(db);

        var all = await service.QueryAsync(new FileEntryFilter { Limit = 10 }, CancellationToken.None);
        Assert.Equal(["b.mkv", "c.mkv", "a.mkv"], all.Select(e => e.FilePath));

        var byHash = await service.QueryAsync(new FileEntryFilter { InfoHash = "h1", Limit = 10 }, CancellationToken.None);
        Assert.Equal(["b.mkv", "a.mkv"], byHash.Select(e => e.FilePath));

        var byRange = await service.QueryAsync(new FileEntryFilter { From = t2, To = t3, Limit = 10 }, CancellationToken.None);
        Assert.Equal(["c.mkv"], byRange.Select(e => e.FilePath));

        var byDate = await service.QueryAsync(new FileEntryFilter { Date = t2, Limit = 10 }, CancellationToken.None);
        Assert.Equal(["c.mkv"], byDate.Select(e => e.FilePath));
    }
}
