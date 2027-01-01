using System;
using System.Net.Http;
using Convy.Services;
using Convy.Services.Downloaders.BuiltIn;
using Convy.Services.Downloaders.Gallery;
using Convy.Services.Downloaders.Opds;
using Convy.Services.Downloaders.QBittorrent;
using Convy.Services.Downloaders.Slskd;
using Convy.Services.Downloads;
using Convy.Services.External;
using Convy.Services.Settings;
using Convy.Sources.Slskd;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Startup;

public static class ConvyDownloadersExtensions
{
    public static IServiceCollection AddConvyDownloaders(
        this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<QBitTorrentConnectionSettings>()
            .Bind(configuration.GetSection("QBitTorrent"))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<QBitTorrentConnectionSettings>, ValidateQBitTorrentConnectionSettings>();

        // Downloaders: each client sits behind IDownloader; the resolver picks one by protocol.
        var qbitOptions = configuration.GetSection("QBitTorrent").Get<QBitTorrentConnectionSettings>()
                          ?? new QBitTorrentConnectionSettings();
        if (qbitOptions.IsConfigured)
        {
            services.AddSingleton<IQBittorrentApi, QBittorrentApi>();
            services.AddSingleton<IDownloader, QBittorrentDownloader>();
        }
        services.AddSingleton<IDownloaderResolver, DownloaderResolver>();

        // slskd downloads what the slskd source extension finds; its connection is set here, for the downloader.
        var slskdOptions = configuration.GetSection(SlskdOptions.SectionName).Get<SlskdOptions>()
                           ?? new SlskdOptions();
        services.AddSingleton(_ => new SlskdClient(
            new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                BaseAddress = slskdOptions.IsConfigured ? new Uri(slskdOptions.Url!.TrimEnd('/') + "/api/v0/") : null,
            },
            slskdOptions));
        if (slskdOptions.IsConfigured)
        {
            services.AddSingleton<IDownloader, SlskdDownloader>();
        }

        // Books of the sources that have Convy fetch their files (the OPDS extension's catalogs): Convy's own
        // downloader, which needs downloads_path on the same filesystem as the rule paths.
        var opdsOptions = configuration.GetSection(OpdsOptions.SectionName).Get<OpdsOptions>() ?? new OpdsOptions();
        var opdsDownloadsPath = string.IsNullOrWhiteSpace(opdsOptions.DownloadsPath) ? null : opdsOptions.DownloadsPath.Trim();
        if (opdsDownloadsPath is not null)
        {
            services.AddSingleton<EfOpdsDownloadStore>();
            services.AddSingleton<IOpdsDownloadStore>(sp => sp.GetRequiredService<EfOpdsDownloadStore>());
            services.AddSingleton<IBuiltInDownloadStore<OpdsDownload>>(sp => sp.GetRequiredService<EfOpdsDownloadStore>());
            services.AddSingleton<OpdsDownloadQueue>();
            services.AddSingleton<OpdsDownloadRunner>();
            services.AddSingleton<BuiltInDownloadRunnerBase<OpdsDownload>>(sp => sp.GetRequiredService<OpdsDownloadRunner>());
            services.AddSingleton<IDownloader>(sp => new OpdsDownloader(
                opdsDownloadsPath,
                sp.GetRequiredService<IOpdsDownloadStore>(),
                sp.GetRequiredService<OpdsDownloadQueue>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<OpdsDownloader>>()));
            services.AddHostedService<BuiltInDownloadWorker<OpdsDownload>>();
        }

        // Galleries from source extensions are downloaded by Convy's own downloader into
        // gallery.downloads_path, as CBZ.
        services.AddOptions<GalleryOptions>().Bind(configuration.GetSection(GalleryOptions.SectionName));
        var galleryOptions = configuration.GetSection(GalleryOptions.SectionName).Get<GalleryOptions>() ?? new GalleryOptions();
        var galleryDownloadsPath = string.IsNullOrWhiteSpace(galleryOptions.DownloadsPath) ? null : galleryOptions.DownloadsPath.Trim();
        if (galleryDownloadsPath is not null)
        {
            services.AddSingleton<EfGalleryDownloadStore>();
            services.AddSingleton<IGalleryDownloadStore>(sp => sp.GetRequiredService<EfGalleryDownloadStore>());
            services.AddSingleton<IBuiltInDownloadStore<GalleryDownload>>(sp => sp.GetRequiredService<EfGalleryDownloadStore>());
            services.AddSingleton<GalleryDownloadQueue>();
            services.AddSingleton<GalleryDownloadRunner>();
            services.AddSingleton<BuiltInDownloadRunnerBase<GalleryDownload>>(sp => sp.GetRequiredService<GalleryDownloadRunner>());
            services.AddSingleton<IDownloader>(sp => new GalleryDownloader(
                galleryDownloadsPath,
                sp.GetRequiredService<IGalleryDownloadStore>(),
                sp.GetRequiredService<GalleryDownloadQueue>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<GalleryDownloader>>()));
            services.AddHostedService<BuiltInDownloadWorker<GalleryDownload>>();
        }

        services.AddSingleton<IGalleryDownloadLookup>(sp => new GalleryDownloadLookup(sp.GetService<IGalleryDownloadStore>()));
        services.AddSingleton<GalleryApiService>();

        return services;
    }
}
