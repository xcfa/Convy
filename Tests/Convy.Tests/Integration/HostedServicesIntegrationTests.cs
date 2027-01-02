using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Convy.Data.Context;
using Convy.Data.Entities;
using Convy.Services;
using Convy.Services.Downloaders.Gallery;
using Convy.Services.Downloaders.Opds;
using Convy.Services.Downloads;
using Convy.Services.Media;
using Convy.Services.Sync;
using Convy.Services.Webhooks;
using Convy.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Convy.Tests.Integration;

public sealed class HostedServicesIntegrationTests
{
    // Valid 1x1 transparent PNG bytes for gallery archive tests.
    private static readonly byte[] MinimalPngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82,
    ];

    [Fact]
    public async Task SyncWorker_StartsProcessesTriggeredCycleAndStopsGracefully()
    {
        var downloader = new CountingDownloader();

        await using var factory = new ConvyWebApplicationFactory(
            configureServices: services =>
            {
                services.RemoveAll<IDownloader>();
                services.AddSingleton<IDownloader>(downloader);
            });

        // Start host
        using var _ = factory.CreateClient();

        var hostedServices = factory.Services.GetServices<IHostedService>();
        Assert.Contains(hostedServices, s => s is SyncWorker);

        var trigger = factory.Services.GetRequiredService<ISyncTrigger>();
        trigger.TriggerSync();

        await WaitUntilAsync(() => downloader.GetItemsCalls > 0, TimeSpan.FromSeconds(10));
        Assert.True(downloader.GetItemsCalls >= 1);

        // Graceful shutdown happens cleanly on factory.DisposeAsync().
    }

    [Fact]
    public async Task WebhookDispatchWorker_StartsDeliversQueuedEventAndStopsGracefully()
    {
        var recordedUrls = new ConcurrentQueue<string>();
        var handler = new RecordingHttpHandler(req =>
        {
            recordedUrls.Enqueue(req.RequestUri?.AbsoluteUri ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await using var factory = new ConvyWebApplicationFactory(
            settings: new Dictionary<string, string?>
            {
                ["Webhooks:0:Name"] = "test-hook",
                ["Webhooks:0:Url"] = "https://webhook.test/notify",
                ["Webhooks:0:Events:0"] = WebhookEvents.Linked,
            },
            configureServices: services =>
            {
                services.RemoveAll<WebhookSender>();
                services.AddSingleton(sp => new WebhookSender(
                    new HttpClient(handler),
                    sp.GetRequiredService<ILogger<WebhookSender>>()));
            });

        using var _ = factory.CreateClient();

        var hostedServices = factory.Services.GetServices<IHostedService>();
        Assert.Contains(hostedServices, s => s is WebhookDispatchWorker);

        var queue = factory.Services.GetRequiredService<IWebhookEventQueue>();
        await queue.EnqueueAsync(
            new WebhookEvent(
                WebhookEvents.Linked,
                RuleNames: null,
                Payload: new Dictionary<string, object?> { ["file"] = "movie.mkv" }),
            CancellationToken.None);

        await WaitUntilAsync(() => !recordedUrls.IsEmpty, TimeSpan.FromSeconds(10));
        Assert.Contains("https://webhook.test/notify", recordedUrls);

        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ConvyDbContext>>();
        await WaitUntilAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            return await db.WebhookOutbox.AnyAsync(x => x.Status == "delivered");
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task OpdsDownloadWorker_StartsDownloadsQueuedBookAndStopsGracefully()
    {
        var downloadsDir = Path.Combine(Path.GetTempPath(), $"convy-opds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(downloadsDir);

        try
        {
            var payloadBytes = Encoding.UTF8.GetBytes("test-epub-payload");
            var fakeOpdsSource = new FakeOpdsFileSource("test-opds", payloadBytes);

            await using var factory = new ConvyWebApplicationFactory(
                settings: new Dictionary<string, string?>
                {
                    ["Opds:downloads_path"] = downloadsDir,
                },
                configureServices: services =>
                {
                    services.AddSingleton<ISourceProvider>(new StaticSourceProvider(fakeOpdsSource));
                });

            using var _ = factory.CreateClient();

            var hostedServices = factory.Services.GetServices<IHostedService>();
            Assert.Contains(hostedServices, s => s is BuiltInDownloadWorker<OpdsDownload>);

            var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ConvyDbContext>>();
            var now = DateTimeOffset.UtcNow;
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                db.OpdsDownloads.Add(new OpdsDownloadEntry
                {
                    ItemRef = "opds-item-1",
                    CatalogId = fakeOpdsSource.Id,
                    Folder = "book-1",
                    SavePath = downloadsDir,
                    FilesJson = "[{\"name\":\"book.epub\",\"url\":\"https://opds.test/book.epub\",\"size\":null,\"unzip\":false,\"preference\":0,\"wanted\":true,\"done\":false,\"bytes\":0,\"failed\":false}]",
                    State = "queued",
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                await db.SaveChangesAsync();
            }

            factory.Services.GetRequiredService<OpdsDownloadQueue>().Enqueue("opds-item-1");

            await WaitUntilAsync(async () =>
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                var entry = await db.OpdsDownloads.FindAsync("opds-item-1");
                return entry?.State == "completed";
            }, TimeSpan.FromSeconds(10));

            var expectedFile = Path.Combine(downloadsDir, "book-1", "book.epub");
            Assert.True(File.Exists(expectedFile));
            Assert.Equal(payloadBytes, await File.ReadAllBytesAsync(expectedFile));
        }
        finally
        {
            if (Directory.Exists(downloadsDir))
            {
                Directory.Delete(downloadsDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GalleryDownloadWorker_StartsDownloadsGalleryCbzAndStopsGracefully()
    {
        var downloadsDir = Path.Combine(Path.GetTempPath(), $"convy-gal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(downloadsDir);

        try
        {
            var fakeGallerySource = new FakeSinglePageGallerySource("test-gal", MinimalPngBytes);

            await using var factory = new ConvyWebApplicationFactory(
                settings: new Dictionary<string, string?>
                {
                    ["Gallery:downloads_path"] = downloadsDir,
                },
                configureServices: services =>
                {
                    services.AddSingleton<ISourceProvider>(new StaticSourceProvider(fakeGallerySource));
                });

            using var _ = factory.CreateClient();

            var hostedServices = factory.Services.GetServices<IHostedService>();
            Assert.Contains(hostedServices, s => s is BuiltInDownloadWorker<GalleryDownload>);

            var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ConvyDbContext>>();
            var now = DateTimeOffset.UtcNow;
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                db.GalleryDownloads.Add(new GalleryDownloadEntry
                {
                    ItemRef = "gal-item-1",
                    SourceId = fakeGallerySource.Id,
                    ContentId = "g-1",
                    Title = "Test Gallery",
                    Folder = "g-1",
                    FileName = "g-1.cbz",
                    SavePath = downloadsDir,
                    State = "queued",
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                await db.SaveChangesAsync();
            }

            factory.Services.GetRequiredService<GalleryDownloadQueue>().Enqueue("gal-item-1");

            await WaitUntilAsync(async () =>
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                var entry = await db.GalleryDownloads.FindAsync("gal-item-1");
                return entry?.State == "completed";
            }, TimeSpan.FromSeconds(10));

            var expectedArchive = Path.Combine(downloadsDir, "g-1", "g-1.cbz");
            Assert.True(File.Exists(expectedArchive));
            Assert.True(new FileInfo(expectedArchive).Length > 0);
        }
        finally
        {
            if (Directory.Exists(downloadsDir))
            {
                Directory.Delete(downloadsDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SourceRefreshWorker_StartsRefreshesSourcesAndStopsGracefully()
    {
        var provider = new CountingSourceProvider(new FakeSinglePageGallerySource("refresh-source", MinimalPngBytes));

        await using var factory = new ConvyWebApplicationFactory(
            configureServices: services =>
            {
                services.AddSingleton<ISourceProvider>(provider);
            });

        using var _ = factory.CreateClient();

        var hostedServices = factory.Services.GetServices<IHostedService>();
        Assert.Contains(hostedServices, s => s is SourceRefreshWorker);

        var registry = factory.Services.GetRequiredService<ISourceRegistry>();
        await WaitUntilAsync(() => provider.CallCount > 0 && registry.TryGetSources(out var s) && s.Any(x => x.Id == "refresh-source"), TimeSpan.FromSeconds(10));

        Assert.True(provider.CallCount >= 1);
        Assert.True(registry.TryGetSources(out var sources));
        Assert.Contains(sources, s => s.Id == "refresh-source");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(condition(), "Timed out waiting for background worker condition.");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(await condition(), "Timed out waiting for background worker condition.");
    }

    private sealed class CountingDownloader : IDownloader
    {
        private int _getItemsCalls;
        public int GetItemsCalls => Volatile.Read(ref _getItemsCalls);

        public string Provider => "counting-downloader";
        public Protocol Protocol => Protocol.Torrent;

        public Task<string> AddAsync(DownloadPayload payload, FileSelection selection, AddOptions options, CancellationToken cancellationToken)
            => Task.FromResult("item-1");

        public string GetItemRef(DownloadPayload payload) => "item-1";
        public Task CancelAsync(string itemRef, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<DownloadItem>> GetItemsAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _getItemsCalls);
            return Task.FromResult<IReadOnlyList<DownloadItem>>([]);
        }

        public Task<DownloadItem?> GetItemAsync(string itemRef, CancellationToken cancellationToken)
            => Task.FromResult<DownloadItem?>(null);

        public Task<IReadOnlyList<string>> GetDownloadDirectoriesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string?> GetDownloadDirectoryAsync(AddOptions options, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);
    }

    private sealed class RecordingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class StaticSourceProvider(IContentSource source) : ISourceProvider
    {
        public string Name => "static-test-provider";
        public Task<IReadOnlyList<IContentSource>> GetSourcesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<IContentSource>>([source]);
    }

    private sealed class CountingSourceProvider(IContentSource source) : ISourceProvider
    {
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);
        public string Name => "counting-source-provider";

        public Task<IReadOnlyList<IContentSource>> GetSourcesAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult<IReadOnlyList<IContentSource>>([source]);
        }
    }

    private sealed class FakeOpdsFileSource(string id, byte[] content) : IFileSource
    {
        public string Id => id;
        public string Name => "Fake OPDS";
        public Protocol Protocol => Protocol.Opds;
        public SourceStatus Status => SourceStatus.Ok;
        public string? StatusMessage => null;

        public async IAsyncEnumerable<ContentInfo> SearchAsync(
            SearchRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<FileListing> ListFilesAsync(string contentId, CancellationToken cancellationToken)
            => Task.FromResult(new FileListing([]));

        public Task<DownloadPayload> ResolveAsync(string contentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public async Task<(bool Fits, long Bytes, string? ContentType)> FetchFileAsync(
            Uri url,
            Stream destination,
            long maxBytes,
            CancellationToken cancellationToken)
        {
            await destination.WriteAsync(content, cancellationToken);
            return (true, content.Length, "application/epub+zip");
        }
    }

    private sealed class FakeSinglePageGallerySource(string id, byte[] imageBytes) : IGallerySource
    {
        public string Id => id;
        public string Name => "Fake Gallery";
        public Protocol Protocol => Protocol.Gallery;
        public SourceStatus Status => SourceStatus.Ok;
        public string? StatusMessage => null;

        public GalleryManifest Manifest { get; } = new()
        {
            Domains = ["fake-gallery.test"],
            CanSearch = true,
        };

        public async IAsyncEnumerable<ContentInfo> SearchAsync(
            SearchRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<FileListing> ListFilesAsync(string contentId, CancellationToken cancellationToken)
            => Task.FromResult(new FileListing([]));

        public Task<DownloadPayload> ResolveAsync(string contentId, CancellationToken cancellationToken)
            => Task.FromResult<DownloadPayload>(new GalleryPayload(Id, contentId, "Fake Gallery"));

        public Task<ContentInfo?> ResolveUrlAsync(Uri url, CancellationToken cancellationToken)
            => Task.FromResult<ContentInfo?>(null);

        public Task<IReadOnlyList<GalleryPage>> GetPagesAsync(string contentId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<GalleryPage>>(
            [
                new GalleryPage(1, new Uri("https://fake-gallery.test/page/1"), new Uri("https://fake-gallery.test/img/1.png")),
            ]);

        public Task<Uri> GetImageUrlAsync(GalleryPage page, CancellationToken cancellationToken)
            => Task.FromResult(page.ImageUrl ?? page.Url);

        public Task<GalleryImage> OpenImageAsync(Uri url, CancellationToken cancellationToken)
            => Task.FromResult(new GalleryImage(new MemoryStream(imageBytes), "image/png", imageBytes.Length));
    }
}
