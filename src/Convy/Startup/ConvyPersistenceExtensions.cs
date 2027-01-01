using System.Threading.Tasks;
using Convy.Configuration;
using Convy.Data.Context;
using Convy.Health;
using Convy.Services;
using Convy.Services.Retention;
using Convy.Services.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Startup;

public static class ConvyPersistenceExtensions
{
    public static WebApplicationBuilder AddConvyPersistence(
        this WebApplicationBuilder builder,
        string? connectionString,
        DbConfigurationSource dbConfigSource)
    {
        var sqlitePragmaInterceptor = new SqlitePragmaConnectionInterceptor();

        builder.Services.AddDbContextFactory<ConvyDbContext>(dbBuilder =>
        {
            dbBuilder.UseSqlite(connectionString);
            dbBuilder.AddInterceptors(sqlitePragmaInterceptor);

            // SQL command logging is noisy at Information (every query + migration DDL).
            // Emit it at Debug so it only shows when the log level is lowered on purpose.
            dbBuilder.ConfigureWarnings(w => w.Log((RelationalEventId.CommandExecuted, LogLevel.Debug)));

            if (builder.Environment.IsDevelopment())
            {
                dbBuilder.EnableSensitiveDataLogging();
            }
        });

        // User settings live in the same SQLite file but a dedicated context, so
        // they keep their own migrations history table (otherwise the two contexts
        // would clash over __EFMigrationsHistory).
        builder.Services.AddDbContextFactory<SettingsDbContext>(dbBuilder =>
        {
            dbBuilder.UseSqlite(connectionString,
                sqlite => sqlite.MigrationsHistoryTable("__EFMigrationsHistorySettings"));
            dbBuilder.AddInterceptors(sqlitePragmaInterceptor);

            dbBuilder.ConfigureWarnings(w => w.Log((RelationalEventId.CommandExecuted, LogLevel.Debug)));

            if (builder.Environment.IsDevelopment())
            {
                dbBuilder.EnableSensitiveDataLogging();
            }
        });

        // Liveness/readiness: report unhealthy only when our own SQLite database is
        // unreachable. qBittorrent is a separate service; its availability is not part
        // of Convy's health.
        builder.Services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>("database")
            .AddCheck<StorageLayoutHealthCheck>("storage");

        // User settings persistence: writes to DB and triggers config provider reload.
        builder.Services.AddSingleton<IUserSettingsService>(sp =>
        {
            var dbFactory = sp.GetRequiredService<IDbContextFactory<SettingsDbContext>>();
            return new UserSettingsService(dbFactory,
                ct => dbConfigSource.Provider?.ReloadAsync(ct) ?? Task.CompletedTask);
        });

        // Background SQLite retention cleanup.
        builder.Services
            .AddOptions<RetentionOptions>()
            .Bind(builder.Configuration.GetSection(RetentionOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<RetentionOptions>, ValidateRetentionOptions>();
        builder.Services.AddSingleton<IRetentionService, RetentionService>();
        builder.Services.AddHostedService<RetentionWorker>();

        return builder;
    }
}
