using Convy.Configuration;
using Convy.Data.Context;
using Convy.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Convy.Tests;

public sealed class DbConfigurationProviderTests
{
    [Fact]
    public async Task ReloadAsyncEnablesWalAndReadsSettings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "convy-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "settings.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        try
        {
            var options = new DbContextOptionsBuilder<SettingsDbContext>()
                .UseSqlite(connectionString, sqlite => sqlite.MigrationsHistoryTable("__EFMigrationsHistorySettings"))
                .Options;

            await using (var db = new SettingsDbContext(options))
            {
                await db.Database.MigrateAsync();
                db.UserSettings.Add(new UserSettingEntry { Key = "Theme", Value = "dark" });
                await db.SaveChangesAsync();
            }

            var provider = new DbConfigurationProvider(connectionString);
            await provider.ReloadAsync();

            Assert.True(provider.TryGet("UserSettings:Theme", out var value));
            Assert.Equal("dark", value);

            await using var conn = new SqliteConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", (await cmd.ExecuteScalarAsync() as string)?.ToLowerInvariant());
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
