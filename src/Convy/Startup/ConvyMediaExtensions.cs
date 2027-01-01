using System;
using Convy.Captcha;
using Convy.Mcp;
using Convy.Services;
using Convy.Services.Captcha;
using Convy.Services.Extensions;
using Convy.Services.Media;
using Convy.Services.Security;
using Convy.Services.Settings;
using Convy.Sources;
using Convy.Sources.Torrents;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shizuka.Sources.Hosting;

namespace Convy.Startup;

public static class ConvyMediaExtensions
{
    private const string TorrentMetadataOptionsSection = "TorrentMetadata";

    public static IServiceCollection AddConvyMediaAndExtensions(
        this IServiceCollection services, IConfiguration configuration)
    {
        // Search and download options for the agent (MCP).
        services.AddOptions<CategoriesOptions>().Bind(configuration);
        services.AddOptions<SearchOptions>().Bind(configuration.GetSection(SearchOptions.SectionName));
        services.AddOptions<FilesOptions>().Bind(configuration.GetSection(FilesOptions.SectionName));
        services.AddOptions<McpOptions>().Bind(configuration.GetSection(McpOptions.SectionName));

        services.AddSingleton(configuration.GetSection(TorrentMetadataOptionsSection).Get<TorrentMetadataOptions>()
                              ?? new TorrentMetadataOptions());
        services.AddSingleton<ITorrentMetadataService, TorrentMetadataService>();

        // The service of checks (captcha-solver): the extensions' requests hand it the bot checks they run into, and
        // /api/captcha relays its API to Convy's clients (Shizuka) with Convy's key.
        services.AddOptions<CaptchaOptions>().Bind(configuration.GetSection(CaptchaOptions.SectionName));
        services.AddSingleton<CaptchaRelay>();
        // The UI's tab passes the checks of the extensions' domains and reconnects if loaded extensions change them.
        services.AddSingleton(sp => new CaptchaWindowRelay(
            sp.GetRequiredService<CaptchaRelay>(),
            sp.GetRequiredService<IOptionsMonitor<CaptchaOptions>>(),
            sp.GetRequiredService<ExtensionHost>(),
            sp.GetRequiredService<ILogger<CaptchaWindowRelay>>()));

        // Source extensions (/data/extensions): Shizuka's packages, each in its own load context; their sources that
        // download join the others.
        services.AddOptions<ExtensionsOptions>().Bind(configuration.GetSection(ExtensionsOptions.SectionName));
        services.AddSingleton<ExtensionHost>();
        // The Sources page: packages from indexes into the extensions folder, settings into the settings database.
        services.AddSingleton(sp => new ExtensionIndexClient(
            new SourceTransport(ExtensionHost.CreateHandler(null)), new ExtensionIndexLimits(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ExtensionAdminService>();
        services.AddSingleton<ISourceProvider>(sp => sp.GetRequiredService<ExtensionHost>());

        // Sources are listed in the background, so pages and searches never wait for the providers.
        services.AddSingleton<SourceRegistry>();
        services.AddSingleton<ISourceRegistry>(sp => sp.GetRequiredService<SourceRegistry>());
        services.AddHostedService<SourceRefreshWorker>();
        services.AddSingleton<CategoryCatalog>();
        services.AddSingleton<ISearchCache, EfSearchCache>();
        services.AddSingleton<SearchService>();
        services.AddSingleton<FileListingService>();
        services.AddSingleton<MediaDownloadService>();
        services.AddSingleton<MediaCatalogService>();
        services.AddSingleton<McpApiKeyValidator>();

        return services;
    }
}
