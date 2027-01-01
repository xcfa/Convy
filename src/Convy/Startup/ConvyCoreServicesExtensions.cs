using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json.Serialization;
using Convy.Infrastructure.Helpers;
using Convy.Middleware;
using Convy.Services;
using Convy.Services.External;
using Convy.Services.Files;
using Convy.Services.Jobs;
using Convy.Services.Linking;
using Convy.Services.Rules;
using Convy.Services.Security;
using Convy.Services.Settings;
using Convy.Services.Storage;
using Convy.Services.Sync;
using Convy.Services.Tracking;
using Convy.Services.Webhooks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Startup;

public static class ConvyCoreServicesExtensions
{
    public static IServiceCollection AddConvyCoreServices(
        this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddControllers()
            .AddJsonOptions(options =>
                options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        services.AddProblemDetails();
        services.AddConvyOpenApi();

        services.Configure<ForwardedHeadersOptions>(options =>
            ForwardedHeadersConfigurator.Configure(options, configuration));

        services
            .AddOptions<UserSettings>()
            .Bind(configuration.GetSection("UserSettings"));

        // IP allow-list for incoming requests. PostConfigure applies the built-in
        // defaults only when nothing is configured (binding a list would otherwise
        // merge config entries with the defaults by index).
        services
            .AddOptions<IpAccessControlOptions>()
            .Bind(configuration.GetSection(IpAccessControlOptions.SectionName))
            .PostConfigure(options =>
            {
                if (options.AllowedNetworks.Count == 0)
                {
                    options.AllowedNetworks = new List<string>(IpAccessControlOptions.DefaultAllowedNetworks);
                }
            });

        services.AddSingleton<IClientIpValidator, ClientIpValidator>();
        services.AddSingleton(TimeProvider.System);

        // Routing rules: loaded from a YAML file and reloaded when the file changes.
        services.AddSingleton(sp =>
        {
            var path = configuration["Convy:RulesPath"] ?? "config/rules.yaml";
            return new RulesProvider(path, sp.GetRequiredService<ILogger<RulesProvider>>());
        });
        services.AddSingleton<IRulesProvider>(sp => sp.GetRequiredService<RulesProvider>());
        services.AddSingleton<IRulesDiagnostics>(sp => sp.GetRequiredService<RulesProvider>());

        // State tracking: persists each download item's completion/size so that after a
        // restart only items that changed while we were down are reprocessed.
        services.AddSingleton<IFileEntryStore, EfFileEntryStore>();
        services.AddSingleton<IDownloadStateStore, EfDownloadStateStore>();
        services.AddSingleton<IDownloadStateTracker, DownloadStateTracker>();

        // Hard-link creation and filesystem checks (mounts, free space, symlink resolution).
        services.AddSingleton<IFileLinker, FileLinker>();
        services.AddSingleton<IFileSystemInspector, FileSystemInspector>();
        services.AddSingleton<FileLinkingService>();
        services.AddSingleton<StorageLayoutStatus>();
        services.AddSingleton<StorageLayoutValidator>();

        // Controller-facing file queries.
        services.AddScoped<IFileEntryQueryService, FileEntryQueryService>();

        return services;
    }

    public static IServiceCollection AddConvyJobs(
        this IServiceCollection services, IConfiguration configuration)
    {
        // Jobs: downloads started by the agent, with a unified status and placement wishes.
        services
            .AddOptions<JobOptions>()
            .Bind(configuration.GetSection(JobOptions.SectionName));
        services.AddSingleton<IJobStore, EfJobStore>();
        services.AddSingleton<IJobEvents, WebhookJobEvents>();
        services.AddSingleton<JobTransitions>();
        services.AddSingleton<JobQueryService>();
        services.AddSingleton<JobPreflightService>();
        services.AddSingleton<JobCommandService>();
        services.AddSingleton<JobService>();
        services.AddSingleton<ProcessingApiService>();

        return services;
    }

    public static IServiceCollection AddConvyWebhooks(
        this IServiceCollection services, IConfiguration configuration)
    {
        // Webhooks: linked batches, job status changes, and source errors are persisted to the
        // SQLite outbox and delivered by isolated per-webhook workers with retries. The configuration
        // is reloaded on file changes without a restart, keeping the previous good config on errors.
        services
            .AddOptions<WebhookDeliveryOptions>()
            .Bind(configuration.GetSection(WebhookDeliveryOptions.SectionName));
        // Webhooks created in the web UI live in the database and are used alongside these.
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            return new WebhookConfigSource(
                () => config.GetSection("Webhooks").Get<List<WebhookConfig>>() ?? [],
                sp.GetRequiredService<ILogger<WebhookConfigSource>>(),
                config);
        });
        services.AddSingleton<IWebhookStore, EfWebhookStore>();
        services.AddSingleton<IWebhookOutboxStore, EfWebhookOutboxStore>();
        services.AddSingleton<WebhookCatalog>();
        services.AddSingleton(sp => new WebhookSender(
            new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                // A dead endpoint must not hold up the other webhooks for long.
                Timeout = TimeSpan.FromSeconds(30),
            },
            sp.GetRequiredService<ILogger<WebhookSender>>()));
        services.AddSingleton<WebhookEventDispatcher>();
        services.AddSingleton<IWebhookEventQueue>(sp => sp.GetRequiredService<WebhookEventDispatcher>());
        services.AddSingleton<IWebhookOutboxSignal>(sp => sp.GetRequiredService<WebhookEventDispatcher>());
        services.AddSingleton<IWebhookNotifier, WebhookNotifier>();
        services.AddHostedService<WebhookDispatchWorker>();
        services.AddSingleton<ISourceHealth, SourceHealthMonitor>();

        return services;
    }

    public static IServiceCollection AddConvySync(this IServiceCollection services)
    {
        services
            .AddOptions<SyncOptions>()
            .ValidateOnStart();
        services.AddSingleton<IConfigureOptions<SyncOptions>, ConfigureSyncOptions>();
        services.AddSingleton<IOptionsChangeTokenSource<SyncOptions>, SyncOptionsChangeTokenSource>();
        services.AddSingleton<IValidateOptions<SyncOptions>, ValidateSyncOptions>();

        // Business logic for a single sync cycle over all downloaders.
        services.AddSingleton<SyncStatusTracker>();
        services.AddSingleton<PlacementTransaction>();
        services.AddSingleton<JobHandoffService>();
        services.AddSingleton<JobPlacementService>();
        services.AddSingleton<ManualPlacementService>();
        services.AddSingleton<SyncCycleService>();
        services.AddSingleton<ISyncControlService, SyncControlService>();

        // Background sync loop — registered as singleton for DI + hosted service.
        services.AddSingleton<SyncWorker>();
        services.AddSingleton<ISyncTrigger>(sp => sp.GetRequiredService<SyncWorker>());
        services.AddHostedService(sp => sp.GetRequiredService<SyncWorker>());

        return services;
    }
}
