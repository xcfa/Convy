using Convy.Data.Context;
using Convy.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Convy.Tests.Integration;

public sealed class MigrationIntegrationTests
{
    [Fact]
    public async Task BothDbContexts_MigrateCleanlyIdempotentlyAndHaveNoPendingModelChanges()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"convy-mig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "migrations.db");
        var connectionString = $"Data Source={dbPath}";

        try
        {
            var convyOptions = new DbContextOptionsBuilder<ConvyDbContext>()
                .UseSqlite(connectionString)
                .Options;

            var settingsOptions = new DbContextOptionsBuilder<SettingsDbContext>()
                .UseSqlite(connectionString, sqlite => sqlite.MigrationsHistoryTable("__EFMigrationsHistorySettings"))
                .Options;

            await using (var convyDb = new ConvyDbContext(convyOptions))
            await using (var settingsDb = new SettingsDbContext(settingsOptions))
            {
                var convyPendingBefore = (await convyDb.Database.GetPendingMigrationsAsync()).ToList();
                var settingsPendingBefore = (await settingsDb.Database.GetPendingMigrationsAsync()).ToList();

                Assert.NotEmpty(convyPendingBefore);
                Assert.NotEmpty(settingsPendingBefore);

                await convyDb.Database.MigrateAsync();
                await settingsDb.Database.MigrateAsync();

                // Re-running migrations must be idempotent.
                await convyDb.Database.MigrateAsync();
                await settingsDb.Database.MigrateAsync();

                Assert.Empty(await convyDb.Database.GetPendingMigrationsAsync());
                Assert.Empty(await settingsDb.Database.GetPendingMigrationsAsync());

                Assert.Equal(convyPendingBefore, (await convyDb.Database.GetAppliedMigrationsAsync()).ToList());
                Assert.Equal(settingsPendingBefore, (await settingsDb.Database.GetAppliedMigrationsAsync()).ToList());

                Assert.False(convyDb.Database.HasPendingModelChanges());
                Assert.False(settingsDb.Database.HasPendingModelChanges());
            }

            // Verify both separate migration history tables and core entity tables exist in SQLite.
            await using (var conn = new SqliteConnection(connectionString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";

                var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    tables.Add(reader.GetString(0));
                }

                Assert.Contains("__EFMigrationsHistory", tables);
                Assert.Contains("__EFMigrationsHistorySettings", tables);
                Assert.Contains("FileEntries", tables);
                Assert.Contains("Jobs", tables);
                Assert.Contains("WebhookOutbox", tables);
                Assert.Contains("OpdsDownloads", tables);
                Assert.Contains("GalleryDownloads", tables);
                Assert.Contains("UserSettings", tables);
            }

            // Smoke-test read/write on both contexts sharing the SQLite file.
            await using (var convyDb = new ConvyDbContext(convyOptions))
            await using (var settingsDb = new SettingsDbContext(settingsOptions))
            {
                convyDb.FileEntries.Add(new FileEntry
                {
                    Provider = "qbittorrent",
                    InfoHash = "mig-hash-1",
                    FilePath = "/downloads/movie.mkv",
                    TargetPath = "/media/movies/movie.mkv",
                    LinkedDate = DateTimeOffset.UtcNow,
                });
                settingsDb.UserSettings.Add(new UserSettingEntry
                {
                    Key = "AutoSyncEnabled",
                    Value = "false",
                });

                await convyDb.SaveChangesAsync();
                await settingsDb.SaveChangesAsync();

                Assert.Single(await convyDb.FileEntries.ToListAsync());
                Assert.Single(await settingsDb.UserSettings.ToListAsync());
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
}
