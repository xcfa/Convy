using Convy.Data.Context;
using Convy.Services;
using Convy.Services.Downloaders.BuiltIn;
using Convy.Services.Downloaders.Gallery;
using Convy.Services.Downloaders.Opds;
using Convy.Services.Downloaders.Slskd;
using Convy.Services.Downloads;
using Convy.Services.Media;
using Convy.Sources;
using Convy.Startup;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Convy.Tests;

public sealed class DownloaderRegistrationTests
{
    [Fact]
    public async Task RegistersGalleryDownloadLookupWithoutGalleryDownloaderWhenDownloadsPathIsUnset()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        var services = CreateBaseServices();
        services.AddConvyDownloaders(config);

        await using var provider = services.BuildServiceProvider();

        var lookup = provider.GetRequiredService<IGalleryDownloadLookup>();
        Assert.Null(await lookup.FindAsync("source:content", CancellationToken.None));
        Assert.Null(provider.GetService<IGalleryDownloadStore>());
        Assert.Null(provider.GetService<IBuiltInDownloadStore<GalleryDownload>>());

        var resolver = provider.GetRequiredService<IDownloaderResolver>();
        Assert.Null(resolver.FindByProvider(DownloadProviders.Gallery));
        Assert.DoesNotContain(provider.GetServices<IHostedService>(), s => s is BuiltInDownloadWorker<GalleryDownload>);
    }

    [Fact]
    public void RegistersSharedBuiltInStoresRunnersWorkersAndSlskdWhenConfigured()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Opds:downloads_path"] = "/tmp/opds",
                ["Gallery:downloads_path"] = "/tmp/gallery",
                ["Slskd:Url"] = "http://slskd:5030",
                ["Slskd:ApiKey"] = "secret",
            })
            .Build();

        var services = CreateBaseServices();
        services.AddConvyDownloaders(config);

        using var provider = services.BuildServiceProvider();

        Assert.Same(
            provider.GetRequiredService<IOpdsDownloadStore>(),
            provider.GetRequiredService<IBuiltInDownloadStore<OpdsDownload>>());
        Assert.Same(
            provider.GetRequiredService<IGalleryDownloadStore>(),
            provider.GetRequiredService<IBuiltInDownloadStore<GalleryDownload>>());
        Assert.IsType<OpdsDownloadRunner>(provider.GetRequiredService<BuiltInDownloadRunnerBase<OpdsDownload>>());
        Assert.IsType<GalleryDownloadRunner>(provider.GetRequiredService<BuiltInDownloadRunnerBase<GalleryDownload>>());
        Assert.NotNull(provider.GetRequiredService<IGalleryDownloadLookup>());

        var resolver = provider.GetRequiredService<IDownloaderResolver>();
        Assert.IsType<OpdsDownloader>(resolver.FindByProvider(DownloadProviders.Opds));
        Assert.IsType<GalleryDownloader>(resolver.FindByProvider(DownloadProviders.Gallery));
        Assert.IsType<SlskdDownloader>(resolver.FindByProvider(DownloadProviders.Slskd));

        var hosted = provider.GetServices<IHostedService>().ToList();
        Assert.Contains(hosted, s => s is BuiltInDownloadWorker<OpdsDownload>);
        Assert.Contains(hosted, s => s is BuiltInDownloadWorker<GalleryDownload>);
    }

    private static ServiceCollection CreateBaseServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        var dbOptions = new DbContextOptionsBuilder<ConvyDbContext>().UseSqlite("DataSource=:memory:").Options;
        services.AddSingleton<IDbContextFactory<ConvyDbContext>>(new StubDbFactory(dbOptions));
        services.AddSingleton<ISourceRegistry>(new StubSourceRegistry());
        return services;
    }

    private sealed class StubDbFactory(DbContextOptions<ConvyDbContext> options) : IDbContextFactory<ConvyDbContext>
    {
        public ConvyDbContext CreateDbContext() => new(options);
    }

    private sealed class StubSourceRegistry : ISourceRegistry
    {
        public Task<IReadOnlyList<IContentSource>> GetSourcesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IContentSource>>([]);

        public bool TryGetSources(out IReadOnlyList<IContentSource> sources)
        {
            sources = [];
            return true;
        }

        public Task<IContentSource?> FindAsync(string id, CancellationToken ct) => Task.FromResult<IContentSource?>(null);
        public IReadOnlyList<SourceProviderError> ProviderErrors => [];
        public Task RefreshNowAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
