using System.Net;
using Convy.Services.Captcha;
using Convy.Services.Downloads;
using Convy.Services.Extensions;
using Convy.Services.Jobs;
using Convy.Services.Media;
using Convy.Services.Security;
using Convy.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public sealed class MediaDownloadServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeTime _time = new();
    private readonly FakeSource _source = new("prowlarr:1");
    private readonly FakeDownloader _downloader = new();
    private readonly FakeDownloader _books = new(DownloadProviders.Opds, Protocol.Opds);
    private readonly EfSearchCache _cache;
    private readonly MediaDownloadService _service;
    private readonly JobService _jobs;

    public MediaDownloadServiceTests()
    {
        _cache = new EfSearchCache(_db, _time);
        var registry = new SourceRegistry([new StaticProvider(_source)], Media.Health(), _time, NullLogger<SourceRegistry>.Instance);
        var catalog = Media.Catalog(Media.Categories());
        var store = new EfJobStore(_db);
        var rules = new FakeRules
        {
            Yaml =
                """
                rules:
                  - name: music
                    condition: "Category == Music"
                    path: /data/media/music
                """,
        };
        var fakeFs = new FakeFileSystem();
        _jobs = new JobService(
            new DownloaderResolver([_downloader, _books]), rules, store, new JobTransitions(store, new RecordingJobEvents()),
            fakeFs, fakeFs, new StaticOptions<JobOptions>(new JobOptions()), _time, NullLogger<JobService>.Instance);

        _downloader.OnAdd = p => FakeDownloader.Item(((TorrentPayload)p).InfoHash, DownloadState.Queued);

        _service = new MediaDownloadService(
            catalog,
            registry,
            _cache,
            new FileListingService(_cache, registry,
                new StaticOptions<FilesOptions>(new FilesOptions { MetadataTimeoutSeconds = 1 }), NullLogger<FileListingService>.Instance),
            _jobs,
            new StaticOptions<SearchOptions>(new SearchOptions()));
    }

    public void Dispose() => _db.Dispose();

    private async Task CacheResult()
    {
        await _cache.SaveResultsAsync([new CachedResult
        {
            Id = "r_1",
            SearchId = "s_1",
            Protocol = Protocol.Torrent,
            Title = "Evanescence - Fallen",
            SizeBytes = 999,
            FileCount = 3,
            Availability = new Availability { Seeders = 4 },
            Sources = ["prowlarr:1"],
            MatchedQueries = ["fallen"],
            DedupKey = "btih:abc",
            SourceId = "prowlarr:1",
            InfoUrl = "https://tracker.example/topic/42",
            ContentId = "c",
            ExpiresAt = _time.Now + TimeSpan.FromHours(6),
        }], CancellationToken.None);
    }

    [Fact]
    public async Task ABookCountsOnlyThePreferredFormat()
    {
        await CacheAlbums(("r_1", "Пушкин — Капитанская дочка"));
        _source.PayloadFor = _ => new OpdsPayload("flibusta", "b1", "Пушкин - Капитанская дочка",
        [
            new OpdsFile("Пушкин - Капитанская дочка.epub", "https://x/b/1/epub", null, false, 0),
            new OpdsFile("Пушкин - Капитанская дочка.fb2", "https://x/b/1/fb2", 2048, true, 1),
        ]);
        _books.OnAdd = p => FakeDownloader.Item(((OpdsPayload)p).BookKey, DownloadState.Queued);

        var response = await _service.DownloadAsync("music", [new DownloadRelease("r_1")], null, CancellationToken.None);

        Assert.Equal(1, response.FileCount);
        Assert.Null(response.SizeBytes);
        Assert.True(Assert.Single(_books.Added).Selection.IsAll);
    }

    private async Task CacheAlbums(params (string Id, string Title)[] albums)
    {
        await _cache.SaveResultsAsync(albums.Select(a => new CachedResult
        {
            Id = a.Id,
            SearchId = "s_1",
            Protocol = Protocol.Torrent,
            Title = a.Title,
            SizeBytes = 100,
            FileCount = 10,
            Availability = new Availability { Seeders = 4 },
            Sources = ["prowlarr:1"],
            MatchedQueries = ["evanescence"],
            DedupKey = "btih:" + a.Id,
            SourceId = "prowlarr:1",
            ContentId = a.Id,
            ExpiresAt = _time.Now + TimeSpan.FromHours(6),
        }).ToList(), CancellationToken.None);
        _source.PayloadFor = id => new TorrentPayload(id, $"magnet:?xt=urn:btih:{id}", null);
    }

    [Fact]
    public async Task SeveralReleasesBecomeOneJob()
    {
        await CacheAlbums(("r_1", "Evanescence - Fallen"), ("r_2", "Evanescence - The Open Door"));

        var response = await _service.DownloadAsync(
            "music",
            [new DownloadRelease("r_1", "Evanescence/2003 - Fallen"), new DownloadRelease("r_2", "Evanescence/2006 - The Open Door")],
            null,
            CancellationToken.None);

        Assert.Equal("j_1", response.JobId);
        Assert.Equal(2, _downloader.Added.Count);
        Assert.Equal("/data/media/music/Evanescence", FakeFileSystem.Norm(response.ExpectedPath!));
        Assert.Equal(200, response.SizeBytes);
        Assert.Equal(20, response.FileCount);
        Assert.Equal(["r_1", "r_2"], response.Releases!.Select(r => r.ResultId));
        Assert.Equal("/data/media/music/Evanescence/2006 - The Open Door", FakeFileSystem.Norm(response.Releases![1].ExpectedPath!));
        Assert.Null(response.Failed);

        var job = Assert.Single(await _jobs.ListAsync(null, null, CancellationToken.None));
        Assert.Equal(2, job.Releases.Count);
    }

    [Fact]
    public async Task EmptyReleasesAreRejectedAndMultiReleaseRethrowPreservesErrorCodeAndDetails()
    {
        await CacheAlbums(("r_1", "Evanescence - Fallen"));

        var nullReleases = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.DownloadAsync("music", null, null, CancellationToken.None));
        Assert.Equal(ConvyErrorCode.InvalidArgument, nullReleases.Code);

        var emptyReleases = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.DownloadAsync("music", [], null, CancellationToken.None));
        Assert.Equal(ConvyErrorCode.InvalidArgument, emptyReleases.Code);

        var blankResultId = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.DownloadAsync("music", [new DownloadRelease(" ")], null, CancellationToken.None));
        Assert.Equal(ConvyErrorCode.InvalidArgument, blankResultId.Code);

        var unknown = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.DownloadAsync("music", [new DownloadRelease("r_1"), new DownloadRelease("r_9")], null, CancellationToken.None));
        Assert.StartsWith("r_9: ", unknown.Message);
        Assert.Equal(ConvyErrorCode.Expired, unknown.Code);
        Assert.Equal("r_9", unknown.Details!["result_id"]);
        Assert.Empty(_downloader.Added);
    }

    private static readonly FileListing Album = new(
        [new("01 - Going Under.flac", 30), new("02 - Bring Me to Life.flac", 40), new("cover.jpg", 1)],
        [7, 7, 7]);

    [Fact]
    public async Task DownloadsEverythingWithoutPatterns()
    {
        await CacheResult();

        var response = await _service.DownloadAsync("music", [new DownloadRelease("r_1", "Evanescence/2003 - Fallen")], null, CancellationToken.None);

        var (payload, selection, options) = Assert.Single(_downloader.Added);
        Assert.True(selection.IsAll);
        Assert.Equal("Music", options.Category);
        Assert.Null(((TorrentPayload)payload).TorrentFile);
        Assert.Equal("j_1", response.JobId);
        Assert.Equal("queued", response.Status);
        Assert.Equal("music", response.Rule);
        Assert.Equal("/data/media/music/Evanescence/2003 - Fallen", FakeFileSystem.Norm(response.ExpectedPath!));
        Assert.Equal(999, response.SizeBytes);
        Assert.Equal(0, _source.ListingCalls);
        Assert.Null(response.Instruction);
    }

    [Fact]
    public async Task TheJobRemembersWhereTheReleaseCameFrom()
    {
        await CacheResult();

        await _service.DownloadAsync("music", [new DownloadRelease("r_1", "Evanescence/2003 - Fallen")], null, CancellationToken.None);

        var job = Assert.Single(await _jobs.ListAsync(null, null, CancellationToken.None));
        Assert.Equal(new JobOrigin("prowlarr:1", "https://tracker.example/topic/42", "fallen"), job.Job.Origin);
    }

    [Fact]
    public async Task AnInstructionIsKeptWithTheJobAndAnnounced()
    {
        await CacheResult();

        var response = await _service.DownloadAsync(
            "music", [new DownloadRelease("r_1", "Evanescence/2003 - Fallen")], "  Tag the album with beets.  ", CancellationToken.None);

        Assert.Equal("Tag the album with beets.", response.Instruction);
        Assert.Contains("handed off for processing", response.Note);
        Assert.Equal("/data/media/music/Evanescence/2003 - Fallen", FakeFileSystem.Norm(response.ExpectedPath!));
        var job = Assert.Single(await _jobs.ListAsync(null, null, CancellationToken.None));
        Assert.Equal("Tag the album with beets.", Assert.Single(job.Job.Releases).Instruction);
        Assert.Equal("Tag the album with beets.", job.Job.Instruction);

        // The rule's folder is the forecast destination from the start.
        Assert.Equal("/data/media/music/Evanescence/2003 - Fallen", FakeFileSystem.Norm(job.Job.Destination!));
    }

    [Fact]
    public async Task ATooLongInstructionIsRejectedBeforeDownloading()
    {
        await CacheResult();

        var error = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.DownloadAsync(
            "music", [new DownloadRelease("r_1")], new string('x', JobInstructions.MaxLength + 1), CancellationToken.None));

        Assert.Equal(ConvyErrorCode.InvalidArgument, error.Code);
        Assert.Contains("too long", error.Message);
        Assert.Empty(_downloader.Added);
    }

    [Fact]
    public async Task PatternsSelectFilesAndHandOverTheMetadata()
    {
        await CacheResult();
        _source.Listing = Album;

        var response = await _service.DownloadAsync("music", [new DownloadRelease("r_1", null, ["*.flac"], ["02*"])], null, CancellationToken.None);

        var (payload, selection, _) = Assert.Single(_downloader.Added);
        Assert.Equal(["01 - Going Under.flac"], selection.Paths);
        Assert.Equal([7, 7, 7], ((TorrentPayload)payload).TorrentFile);
        Assert.Equal(1, response.FileCount);
        Assert.Equal(30, response.SizeBytes);
    }

    [Fact]
    public async Task PatternsSelectingEverythingDownloadEverything()
    {
        await CacheResult();
        _source.Listing = Album;

        await _service.DownloadAsync("music", [new DownloadRelease("r_1", null, ["**/*"], null)], null, CancellationToken.None);

        Assert.True(Assert.Single(_downloader.Added).Selection.IsAll);
    }

    [Fact]
    public async Task PatternsWithoutAFileListAreRejected()
    {
        await CacheResult();
        _source.HangOnListing = true;

        var ex = await Assert.ThrowsAsync<ConvyRequestException>(
            () => _service.DownloadAsync("music", [new DownloadRelease("r_1", null, ["*.flac"], null)], null, CancellationToken.None));

        Assert.Equal(ConvyErrorCode.FileListTimeout, ex.Code);
        Assert.Contains("without include/exclude", ex.Message);
        Assert.Empty(_downloader.Added);
    }

    [Theory]
    [InlineData("r_1", "films", null, "Unknown category", ConvyErrorCode.UnknownCategory)]
    [InlineData("r_1", "music", "../x", "'..'", ConvyErrorCode.InvalidSubpath)]
    [InlineData("r_2", "music", null, "unknown or expired", ConvyErrorCode.Expired)]
    public async Task InvalidRequestsAreRejectedBeforeDownloading(string resultId, string category, string? subpath, string message, ConvyErrorCode expectedCode)
    {
        await CacheResult();

        var ex = await Assert.ThrowsAsync<ConvyRequestException>(
            () => _service.DownloadAsync(category, [new DownloadRelease(resultId, subpath)], null, CancellationToken.None));

        Assert.Equal(expectedCode, ex.Code);
        Assert.Contains(message, ex.Message);
        Assert.Empty(_downloader.Added);
    }

    [Fact]
    public async Task DownloadForwardsCachedPropertiesToJobMetadata()
    {
        var cached = new CachedResult
        {
            Id = "r_meta",
            SearchId = "s_1",
            Protocol = Protocol.Torrent,
            Title = "Annotated Album",
            SizeBytes = 1234,
            FileCount = 1,
            Availability = new Availability { Seeders = 5 },
            Sources = ["prowlarr:1"],
            MatchedQueries = ["annotated"],
            DedupKey = "meta-hash",
            SourceId = "prowlarr:1",
            ContentId = "c_meta",
            Properties = new Dictionary<string, string>
            {
                ["language"] = "en",
                ["tags"] = "full color, lossless",
                ["rating"] = "4.6",
            },
            ExpiresAt = _time.Now + TimeSpan.FromHours(1),
        };
        await _cache.SaveResultsAsync([cached], CancellationToken.None);
        _source.PayloadFor = _ => new TorrentPayload("meta-hash", "magnet:?xt=urn:btih:meta-hash", null);

        var restored = await _cache.GetResultAsync("r_meta", CancellationToken.None);
        Assert.NotNull(restored?.Properties);
        Assert.Equal("en", restored!.Properties!["language"]);

        var response = await _service.DownloadAsync("music", [new DownloadRelease("r_meta")], null, CancellationToken.None);
        Assert.Equal("j_1", response.JobId);

        var stored = Assert.Single(await new EfJobStore(_db).GetGroupAsync(1, CancellationToken.None));
        Assert.NotNull(stored.Metadata);
        Assert.Equal("en", stored.Metadata!["language"]);
        Assert.Equal("full color, lossless", stored.Metadata["tags"]);
        Assert.Equal("4.6", stored.Metadata["rating"]);
    }
}

public class CategoryCatalogTests
{
    [Fact]
    public void RejectsConfigurationWithoutOtherAndKeepsThePreviousOne()
    {
        var monitor = new MutableOptions<CategoriesOptions>(new CategoriesOptions { Categories = Media.Categories() });
        var catalog = new CategoryCatalog(monitor, NullLogger<CategoryCatalog>.Instance);

        monitor.Set(new CategoriesOptions { Categories = new() { ["movies"] = new CategoryOptions() } });

        Assert.Equal(["music", "other"], catalog.All.Select(c => c.Id));
    }

    [Fact]
    public void ExposesTheSourcesOptionsAndClientCategory()
    {
        var categories = Media.Categories("slskd");
        categories["music"].Options = new(StringComparer.OrdinalIgnoreCase)
        {
            ["prowlarr"] = new(StringComparer.OrdinalIgnoreCase) { ["categories"] = ["3000"], ["limit"] = ["50"] },
            ["prowlarr-15"] = new(StringComparer.OrdinalIgnoreCase) { ["categories"] = [" 3010 ", ""] },
            ["slskd"] = new(StringComparer.OrdinalIgnoreCase) { ["extensions"] = ["flac", "mp3"] },
        };

        var music = Media.Catalog(categories).Get("MUSIC");

        Assert.Equal("Music", music.ClientCategory);
        Assert.Equal(["slskd"], music.Sources);
        Assert.Equal(["flac", "mp3"], music.SearchSettings.For("slskd")["extensions"]);
        // A source's own options over its provider's, key by key; values trimmed, blanks dropped.
        var indexer = music.SearchSettings.For("prowlarr-15", "prowlarr");
        Assert.Equal(["3010"], indexer["categories"]);
        Assert.Equal(["50"], indexer["limit"]);
        Assert.Equal(["3000"], music.SearchSettings.For("prowlarr-7", "prowlarr")["categories"]);
        Assert.Empty(music.SearchSettings.For("other-source"));
    }

    private sealed class MutableOptions<T> : Microsoft.Extensions.Options.IOptionsMonitor<T>
    {
        private Action<T, string?>? _listener;

        public MutableOptions(T value) => CurrentValue = value;

        public T CurrentValue { get; private set; }

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener)
        {
            _listener = listener;
            return null;
        }

        public void Set(T value)
        {
            CurrentValue = value;
            _listener?.Invoke(value, null);
        }
    }
}

public class McpApiKeyValidatorTests
{
    private static McpApiKeyValidator Create(string? key) => new(new StaticOptions<McpOptions>(new McpOptions { ApiKey = key }));

    [Theory]
    [InlineData("k3y", null, McpAccess.Granted)]
    [InlineData(null, "Bearer k3y", McpAccess.Granted)]
    [InlineData("wrong", null, McpAccess.Denied)]
    [InlineData(null, "Basic k3y", McpAccess.Denied)]
    [InlineData(null, null, McpAccess.Denied)]
    public void ChecksTheKeyFromEitherHeader(string? apiKey, string? authorization, McpAccess expected) =>
        Assert.Equal(expected, Create("k3y").Check(apiKey, authorization));

    [Fact]
    public void EndpointIsClosedWithoutAConfiguredKey() =>
        Assert.Equal(McpAccess.NotConfigured, Create(null).Check("anything", null));
}

public class SourceRegistryTests
{
    private readonly FakeTime _time = new();

    private SourceRegistry Registry(params ISourceProvider[] providers) =>
        new(providers, Media.Health(), _time, NullLogger<SourceRegistry>.Instance);

    [Fact]
    public async Task ServesAnOldListingAtOnceAndListsAgainOnlyWhenRefreshed()
    {
        var provider = new StaticProvider(new FakeSource("prowlarr:1"));
        using var registry = Registry(provider);

        await registry.GetSourcesAsync(CancellationToken.None);
        await registry.GetSourcesAsync(CancellationToken.None);
        Assert.Equal(1, provider.Calls);

        // Older than five minutes: still served, without asking the provider.
        _time.Now += TimeSpan.FromMinutes(6);
        provider.Sources.Add(new FakeSource("prowlarr:2"));
        Assert.Equal(["prowlarr:1"], (await registry.GetSourcesAsync(CancellationToken.None)).Select(s => s.Id));
        Assert.Equal(1, provider.Calls);

        await registry.RefreshAsync(CancellationToken.None);
        Assert.Equal(["prowlarr:1", "prowlarr:2"], (await registry.GetSourcesAsync(CancellationToken.None)).Select(s => s.Id));

        // A fresh listing is not made again.
        await registry.RefreshAsync(CancellationToken.None);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task TryGetSourcesNeverWaitsForAListing()
    {
        var provider = new StaticProvider(new FakeSource("prowlarr:1"));
        using var registry = Registry(provider);

        Assert.False(registry.TryGetSources(out _));
        Assert.Equal(0, provider.Calls);

        await registry.RefreshAsync(CancellationToken.None);
        Assert.True(registry.TryGetSources(out var sources));
        Assert.Equal("prowlarr:1", Assert.Single(sources).Id);
    }

    [Fact]
    public async Task KeepsLastKnownSourcesWhileAProviderFails()
    {
        var provider = new StaticProvider(new FakeSource("prowlarr:1"));
        using var registry = Registry(provider);

        await registry.GetSourcesAsync(CancellationToken.None);
        Assert.Empty(registry.ProviderErrors);

        _time.Now += TimeSpan.FromMinutes(6);
        provider.Failure = new HttpRequestException("down");
        await registry.RefreshAsync(CancellationToken.None);

        Assert.Equal("prowlarr:1", Assert.Single(await registry.GetSourcesAsync(CancellationToken.None)).Id);
        Assert.NotNull(await registry.FindAsync("PROWLARR:1", CancellationToken.None));
        Assert.Equal(new SourceProviderError("static", "down", 1), Assert.Single(registry.ProviderErrors));

        _time.Now += TimeSpan.FromMinutes(6);
        provider.Failure = null;
        await registry.RefreshAsync(CancellationToken.None);

        Assert.Empty(registry.ProviderErrors);
    }

    [Fact]
    public async Task AsksAllProvidersAtOnce()
    {
        var first = new GatedProvider("first");
        var second = new GatedProvider("second");
        using var registry = Registry(first, second);

        var listing = registry.GetSourcesAsync(CancellationToken.None);

        // The second is asked while the first has not answered yet.
        Assert.True(first.Asked && second.Asked);
        second.Answer();
        first.Answer();

        Assert.Equal(["first:1", "second:1"], (await listing).Select(s => s.Id));
    }

    [Fact]
    public async Task RunListsAtStartAndWhenSomeoneFindsTheListingOld()
    {
        var provider = new StaticProvider(new FakeSource("prowlarr:1"));
        using var registry = Registry(provider);
        using var stop = new CancellationTokenSource();

        var run = registry.RunAsync(stop.Token);
        await WaitUntil(() => provider.Calls == 1);

        await registry.GetSourcesAsync(CancellationToken.None);
        Assert.Equal(1, provider.Calls);

        _time.Now += TimeSpan.FromMinutes(6);
        await registry.GetSourcesAsync(CancellationToken.None);
        await WaitUntil(() => provider.Calls == 2);

        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task UnloadingAnExtensionImmediatelyClearsItsSourcesProvidersAndErrors()
    {
        var folder = Directory.CreateTempSubdirectory("convy-registry-").FullName;
        File.Copy(Extensions.TestExtensionPath, Path.Combine(folder, "Convy.Tests.TestExtension.dll"));
        File.Copy(Extensions.ContentExtensionPath, Path.Combine(folder, "Convy.Tests.ContentExtension.dll"));

        var web = new FakeSiteHandler();
        web.Json("http://indexers.test/api/indexers", """[ { "id": 1, "name": "Tracker one" }, { "id": 2, "name": "Tracker two" } ]""");

        var options = new ExtensionsOptions { Path = folder };
        options.Settings["test-gallery"] = new ExtensionEntryOptions { Values = { ["token"] = "secret" } };
        options.Settings["test-books"] = new ExtensionEntryOptions { Values = { ["token"] = "secret" } };
        options.Settings["test-indexers"] = new ExtensionEntryOptions { Values = { ["url"] = "http://indexers.test", ["key"] = "indexer-key" } };
        options.Settings["test-peers"] = new ExtensionEntryOptions { Values = { ["url"] = "http://peers.test" } };

        using var host = new ExtensionHost(
            new StaticOptions<ExtensionsOptions>(options), new StaticOptions<CaptchaOptions>(new CaptchaOptions()),
            _time, NullLoggerFactory.Instance, _ => web, new FakeCaptchaService());
        host.LoadAll();

        var staticProvider = new StaticProvider(new FakeSource("static:1"));
        using var registry = Registry(host, staticProvider);

        await registry.RefreshAsync(CancellationToken.None);
        Assert.True(registry.TryGetSources(out var initial));
        Assert.Equal(
            ["static:1", "test-books", "test-gallery", "test-indexers-1", "test-indexers-2", "test-peers"],
            initial.Select(s => s.Id).Order(StringComparer.Ordinal));

        // Make the extension provider fail so it records a ProviderError while keeping _lastKnown["test-indexers"].
        _time.Now += TimeSpan.FromMinutes(6);
        web.Status("http://indexers.test/api/indexers", HttpStatusCode.Unauthorized);
        await registry.RefreshAsync(CancellationToken.None);
        Assert.Contains(registry.ProviderErrors, e => e.Provider == "test-indexers" && e.KnownSources == 2);

        // Unloading ContentExtension immediately removes its standalone sources, provider-listed sources, and provider error.
        Assert.True(host.Unload("Convy.Tests.ContentExtension"));
        Assert.True(registry.TryGetSources(out var afterContentUnload));
        Assert.Equal(["static:1", "test-gallery"], afterContentUnload.Select(s => s.Id).Order(StringComparer.Ordinal));
        Assert.Empty(registry.ProviderErrors);

        // Unloading TestExtension immediately removes its gallery source as well.
        Assert.True(host.Unload("Convy.Tests.TestExtension"));
        Assert.True(registry.TryGetSources(out var afterGalleryUnload));
        Assert.Equal(["static:1"], afterGalleryUnload.Select(s => s.Id));

        // A subsequent refresh (even with static provider failing) does not resurrect any unloaded extension source.
        _time.Now += TimeSpan.FromMinutes(6);
        staticProvider.Failure = new HttpRequestException("static down");
        await registry.RefreshAsync(CancellationToken.None);
        Assert.True(registry.TryGetSources(out var afterFailingRefresh));
        Assert.Equal(["static:1"], afterFailingRefresh.Select(s => s.Id));
    }

    [Fact]
    public async Task UnloadingDuringAnInFlightRefreshDoesNotBlockOrReintroduceUnloadedSources()
    {
        var web = new FakeSiteHandler();
        var indexersListed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        web.Answer("http://indexers.test/api/indexers", _ =>
        {
            indexersListed.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""[ { "id": 1, "name": "Tracker one" } ]""", System.Text.Encoding.UTF8, "application/json"),
            };
        });

        using var host = Extensions.ContentHost(web);
        var slow = new GatedProvider("slow");
        using var registry = Registry(host, slow);

        var refresh = registry.RefreshAsync(CancellationToken.None);
        await indexersListed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntil(() => slow.Asked);

        // Unload completes immediately without stalling behind slow's in-flight listing.
        Assert.True(host.Unload("Convy.Tests.ContentExtension"));

        slow.Answer();
        await refresh;

        Assert.True(registry.TryGetSources(out var sources));
        Assert.Equal(["slow:1"], sources.Select(s => s.Id));
    }

    [Fact]
    public async Task DisposeUnsubscribesFromExtensionHostUnloaded()
    {
        using var host = Extensions.Host(new FakeSiteHandler());
        var registry = Registry(host);

        await registry.RefreshAsync(CancellationToken.None);
        registry.Dispose();

        // Unloading after SourceRegistry.Dispose() must not throw or touch the disposed registry.
        Assert.True(host.Unload("Convy.Tests.TestExtension"));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(10);
        }
    }

    /// <summary>A provider that answers only when told to.</summary>
    private sealed class GatedProvider(string name) : ISourceProvider
    {
        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Asked { get; private set; }

        public string Name => name;

        public void Answer() => _answer.SetResult();

        public async Task<IReadOnlyList<IContentSource>> GetSourcesAsync(CancellationToken cancellationToken)
        {
            Asked = true;
            await _answer.Task.WaitAsync(cancellationToken);
            return [new FakeSource($"{name}:1")];
        }
    }
}
