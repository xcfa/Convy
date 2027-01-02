using Convy.Configuration;
using Convy.Data.Context;
using Convy.Data.Entities;
using Convy.Services;
using Convy.Services.Retention;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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

    [Fact]
    public async Task LoadSynchronouslyReadsWalDatabaseAfterCleanShutdownBeforeValidateOnStart()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "convy-cfg-wal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "settings.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        try
        {
            // Simulate an existing WAL-mode database populated in a previous run.
            var dbOptions = new DbContextOptionsBuilder<SettingsDbContext>()
                .UseSqlite(connectionString, sqlite => sqlite.MigrationsHistoryTable("__EFMigrationsHistorySettings"))
                .AddInterceptors(new SqlitePragmaConnectionInterceptor())
                .Options;

            await using (var db = new SettingsDbContext(dbOptions))
            {
                await db.Database.MigrateAsync();
                db.UserSettings.AddRange(
                    new UserSettingEntry { Key = "Theme", Value = "dark" },
                    new UserSettingEntry { Key = "QBitTorrent:Url", Value = "http://qb:8080" },
                    new UserSettingEntry { Key = "QBitTorrent:Username", Value = "admin" },
                    new UserSettingEntry { Key = "QBitTorrent:Password", Value = "secret" },
                    new UserSettingEntry { Key = "Retention:JobsRetentionDays", Value = "14" });
                await db.SaveChangesAsync();
            }

            // Clean shutdown: closes all pooled connections and checkpoints/removes -wal and -shm.
            SqliteConnection.ClearAllPools();

            var config = new ConfigurationManager();
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:SQLite"] = connectionString,
            });

            // Synchronous Load() runs inside AddDbConfiguration(), before ReloadAsync().
            config.AddDbConfiguration();

            Assert.Equal("dark", config["UserSettings:Theme"]);

            var qbit = config.GetSection("QBitTorrent").Get<QBitTorrentConnectionSettings>();
            Assert.NotNull(qbit);
            Assert.True(qbit!.IsConfigured);
            Assert.Equal("http://qb:8080", qbit.Url);

            var retention = config.GetSection(RetentionOptions.SectionName).Get<RetentionOptions>();
            Assert.NotNull(retention);
            Assert.Equal(14, retention!.JobsRetentionDays);

            // ValidateOnStart observes DB-backed settings without needing ReloadAsync().
            var services = new ServiceCollection();
            services
                .AddOptions<QBitTorrentConnectionSettings>()
                .Bind(config.GetSection("QBitTorrent"))
                .ValidateOnStart();
            services.AddSingleton<IValidateOptions<QBitTorrentConnectionSettings>, ValidateQBitTorrentConnectionSettings>();
            services
                .AddOptions<RetentionOptions>()
                .Bind(config.GetSection(RetentionOptions.SectionName))
                .ValidateOnStart();
            services.AddSingleton<IValidateOptions<RetentionOptions>, ValidateRetentionOptions>();

            await using var provider = services.BuildServiceProvider();
            var startupValidator = provider.GetRequiredService<IStartupValidator>();
            startupValidator.Validate();

            Assert.Equal("http://qb:8080", provider.GetRequiredService<IOptionsMonitor<QBitTorrentConnectionSettings>>().CurrentValue.Url);
            Assert.Equal(14, provider.GetRequiredService<IOptionsMonitor<RetentionOptions>>().CurrentValue.JobsRetentionDays);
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
    public async Task ValidateOnStartRejectsInvalidDbBackedOptionsLoadedSynchronously()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "convy-cfg-invalid-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "settings.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        try
        {
            var dbOptions = new DbContextOptionsBuilder<SettingsDbContext>()
                .UseSqlite(connectionString, sqlite => sqlite.MigrationsHistoryTable("__EFMigrationsHistorySettings"))
                .Options;

            await using (var db = new SettingsDbContext(dbOptions))
            {
                await db.Database.MigrateAsync();
                db.UserSettings.Add(new UserSettingEntry { Key = "Retention:JobsRetentionDays", Value = "-5" });
                await db.SaveChangesAsync();
            }

            SqliteConnection.ClearAllPools();

            var config = new ConfigurationManager();
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:SQLite"] = connectionString,
            });
            config.AddDbConfiguration();

            var services = new ServiceCollection();
            services
                .AddOptions<RetentionOptions>()
                .Bind(config.GetSection(RetentionOptions.SectionName))
                .ValidateOnStart();
            services.AddSingleton<IValidateOptions<RetentionOptions>, ValidateRetentionOptions>();

            await using var provider = services.BuildServiceProvider();
            var startupValidator = provider.GetRequiredService<IStartupValidator>();
            Assert.Throws<OptionsValidationException>(() => startupValidator.Validate());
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
    public void LoadToleratesMissingDatabaseFileWithoutCreatingIt()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "convy-cfg-missing-" + Guid.NewGuid().ToString("N"));
        var dbPath = Path.Combine(tempDir, "nested", "settings.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:SQLite"] = connectionString,
        });

        config.AddDbConfiguration();

        Assert.Null(config["UserSettings:Theme"]);
        Assert.False(File.Exists(dbPath));
        Assert.False(Directory.Exists(tempDir));
    }

    [Fact]
    public async Task LoadToleratesMissingUserSettingsTableAndReloadAsyncReadsAfterMigration()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "convy-cfg-unmigrated-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "settings.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        try
        {
            // Create a SQLite file without the UserSettings table.
            await using (var conn = new SqliteConnection(connectionString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE OtherTable (Id INTEGER PRIMARY KEY);";
                await cmd.ExecuteNonQueryAsync();
            }

            SqliteConnection.ClearAllPools();

            var config = new ConfigurationManager();
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:SQLite"] = connectionString,
            });

            var source = config.AddDbConfiguration();
            Assert.Null(config["UserSettings:Theme"]);

            // Migrate SettingsDbContext and populate UserSettings, then call ReloadAsync().
            var dbOptions = new DbContextOptionsBuilder<SettingsDbContext>()
                .UseSqlite(connectionString, sqlite => sqlite.MigrationsHistoryTable("__EFMigrationsHistorySettings"))
                .Options;

            await using (var db = new SettingsDbContext(dbOptions))
            {
                await db.Database.MigrateAsync();
                db.UserSettings.Add(new UserSettingEntry { Key = "Theme", Value = "light" });
                await db.SaveChangesAsync();
            }

            await source.Provider!.ReloadAsync();

            Assert.Equal("light", config["UserSettings:Theme"]);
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
