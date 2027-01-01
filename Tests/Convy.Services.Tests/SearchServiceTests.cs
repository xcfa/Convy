using Convy.Services.Media;
using Convy.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public sealed class SearchServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeTime _time = new();
    private readonly SearchOptions _options = new() { BatchSize = 2, MaxQueryVariants = 3, SourceTimeoutSeconds = 1, MaxResults = 30 };
    private readonly FakeSource _a = new("prowlarr:1", "Alpha");
    private readonly FakeSource _b = new("prowlarr:2", "Bravo");
    private readonly FakeSource _c = new("prowlarr:3", "Charlie");
    private readonly EfSearchCache _cache;

    public SearchServiceTests() => _cache = new EfSearchCache(_db, _time);

    public void Dispose() => _db.Dispose();

    private SearchService Create(params string[] musicSources) => CreateWithCache(_cache, musicSources);

    private SearchService CreateWithCache(ISearchCache cache, params string[] musicSources) => new(
        Media.Catalog(Media.Categories(musicSources)),
        new SourceRegistry([new StaticProvider(_a, _b, _c)], Media.Health(), _time, NullLogger<SourceRegistry>.Instance),
        cache,
        Media.Health(),
        new StaticOptions<SearchOptions>(_options),
        _time,
        NullLogger<SearchService>.Instance);

    [Fact]
    public async Task SearchesTheFirstBatchInCategoryOrderWithEveryVariant()
    {
        _c.Results["fallen"] = [FakeSource.Content("Fallen (C)")];
        var service = Create("prowlarr:3", "prowlarr:1", "prowlarr:2");

        var response = await service.StartAsync("music", ["fallen", "Fallen ", "evanescence fallen"], null, cancellationToken: CancellationToken.None);

        Assert.StartsWith("s_", response.SearchId);
        Assert.Equal(["prowlarr:3", "prowlarr:1"], response.Sources.Select(s => s.Id));
        Assert.Equal(["evanescence fallen", "fallen"], _c.Queries.Order(StringComparer.Ordinal)); // trimmed, de-duplicated
        Assert.Empty(_b.Queries);
        Assert.True(response.HasMore);
        Assert.True(response.HasMoreSources);
        Assert.Equal(0, response.Offset);
        Assert.Null(response.NextOffset);
        Assert.Equal("Fallen (C)", Assert.Single(response.Results).Title);
    }

    [Fact]
    public async Task ReportsAStatusPerSource()
    {
        _a.Results["q"] = [FakeSource.Content("x")];
        _b.Failure = new SourceException(SourceErrorKind.AuthFailed, "cookies expired");
        _c.Hang = true;
        _options.BatchSize = 3;
        var empty = new FakeSource("prowlarr:4", "Delta");
        var service = new SearchService(
            Media.Catalog(Media.Categories("prowlarr:1", "prowlarr:2", "prowlarr:3", "prowlarr:4")),
            new SourceRegistry([new StaticProvider(_a, _b, _c, empty)], Media.Health(), _time, NullLogger<SourceRegistry>.Instance),
            _cache, Media.Health(), new StaticOptions<SearchOptions>(_options), _time, NullLogger<SearchService>.Instance);

        var first = await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);
        var next = await service.NextAsync(first.SearchId, cancellationToken: CancellationToken.None);

        Assert.Equal(["ok", "auth_failed", "timeout"], first.Sources.Select(s => s.Status));
        Assert.Equal("cookies expired", first.Sources[1].Message);
        Assert.Equal("empty", Assert.Single(next.Sources).Status);
        Assert.False(next.HasMore);
        Assert.False(next.HasMoreSources);
    }

    [Fact]
    public async Task MergesTheSameTorrentAcrossSourcesAndVariants()
    {
        _a.Results["fallen"] = [FakeSource.Content("Fallen [FLAC]", hash: "aa", seeders: 5, contentId: "a1")];
        _a.Results["evanescence fallen"] = [FakeSource.Content("Fallen [FLAC]", hash: "aa", seeders: 5, contentId: "a1")];
        _b.Results["fallen"] = [FakeSource.Content("Evanescence - Fallen", hash: "aa", seeders: 9, contentId: "b1")];

        var response = await Create("prowlarr:1", "prowlarr:2").StartAsync("music", ["fallen", "evanescence fallen"], null, cancellationToken: CancellationToken.None);

        var result = Assert.Single(response.Results);
        Assert.Equal("Fallen [FLAC]", result.Title);                          // highest-priority source wins
        Assert.Equal(["prowlarr:1", "prowlarr:2"], result.Sources);
        Assert.Equal(["fallen", "evanescence fallen"], result.MatchedQueries);
        Assert.Equal(9, result.Availability!.Seeders);                        // best availability
    }

    [Fact]
    public async Task AvailabilityIsNullWhenAllFieldsAreEmpty()
    {
        _a.Results["q"] =
        [
            new ContentInfo
            {
                ContentId = "book1",
                Title = "Plain Book",
                DedupKey = "book:1",
                Availability = new Availability(),
            },
        ];

        var response = await Create("prowlarr:1").StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        var result = Assert.Single(response.Results);
        Assert.Null(result.Availability);
    }

    [Fact]
    public async Task SortsBySourcePriorityThenAvailability()
    {
        _a.Results["q"] = [FakeSource.Content("A few", "1", seeders: 1), FakeSource.Content("A many", "2", seeders: 50)];
        _b.Results["q"] = [FakeSource.Content("B most", "3", seeders: 500)];

        var response = await Create("prowlarr:1", "prowlarr:2").StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        Assert.Equal(["A many", "A few", "B most"], response.Results.Select(r => r.Title));
    }

    [Fact]
    public async Task NextStepDoesNotRepeatShownResults()
    {
        _a.Results["q"] = [FakeSource.Content("Shared", "aa")];
        _c.Results["q"] = [FakeSource.Content("Shared elsewhere", "aa"), FakeSource.Content("Only C", "cc")];
        var service = Create("prowlarr:1", "prowlarr:2", "prowlarr:3");

        var first = await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);
        var next = await service.NextAsync(first.SearchId, cancellationToken: CancellationToken.None);

        Assert.Equal("Only C", Assert.Single(next.Results).Title);
        var shared = await _cache.GetResultAsync(first.Results[0].Id, CancellationToken.None);
        Assert.Equal(["prowlarr:1", "prowlarr:3"], shared!.Sources);
    }

    [Fact]
    public async Task PaginatesCachedResultsWithOffsetAndLimitWithoutQueryingNewSources()
    {
        _options.BatchSize = 1;
        _options.MaxResults = 3;
        _a.Results["q"] = Enumerable.Range(1, 5).Select(i => FakeSource.Content($"r{i}", $"h{i}", seeders: i * 10)).ToList();
        _b.Results["q"] = [FakeSource.Content("b1", "hb1", seeders: 5)];

        var service = Create("prowlarr:1", "prowlarr:2");

        var page1 = await service.StartAsync("music", ["q"], null, limit: 2, cancellationToken: CancellationToken.None);
        Assert.Equal(["r5", "r4"], page1.Results.Select(r => r.Title));
        Assert.Equal(2, page1.Shown);
        Assert.Equal(5, page1.Total);
        Assert.Equal(0, page1.Offset);
        Assert.Equal(2, page1.NextOffset);
        Assert.True(page1.HasMore);
        Assert.True(page1.HasMoreSources);
        Assert.Contains("2 of 5", page1.Note);
        Assert.Empty(_b.Queries);

        var page2 = await service.NextAsync(page1.SearchId, offset: 2, limit: 2, cancellationToken: CancellationToken.None);
        Assert.Equal(["r3", "r2"], page2.Results.Select(r => r.Title));
        Assert.Empty(page2.Sources);
        Assert.Equal(2, page2.Offset);
        Assert.Equal(4, page2.NextOffset);
        Assert.True(page2.HasMore);
        Assert.True(page2.HasMoreSources);
        Assert.Empty(_b.Queries);

        var page3 = await service.NextAsync(page1.SearchId, offset: 4, limit: 2, cancellationToken: CancellationToken.None);
        Assert.Equal(["r1"], page3.Results.Select(r => r.Title));
        Assert.Equal(4, page3.Offset);
        Assert.Null(page3.NextOffset);
        Assert.True(page3.HasMore);
        Assert.True(page3.HasMoreSources);
        Assert.Empty(_b.Queries);

        var batch2 = await service.NextAsync(page1.SearchId, offset: 5, limit: 2, cancellationToken: CancellationToken.None);
        Assert.Equal(["b1"], batch2.Results.Select(r => r.Title));
        Assert.Equal(5, batch2.Offset);
        Assert.Equal(6, batch2.Total);
        Assert.Null(batch2.NextOffset);
        Assert.False(batch2.HasMore);
        Assert.False(batch2.HasMoreSources);
        Assert.Single(_b.Queries);

        var pastEnd = await service.NextAsync(page1.SearchId, offset: 10, limit: 2, cancellationToken: CancellationToken.None);
        Assert.Empty(pastEnd.Results);
        Assert.False(pastEnd.HasMore);
        Assert.False(pastEnd.HasMoreSources);
        Assert.Null(pastEnd.NextOffset);
    }

    [Fact]
    public async Task PaginatesTiedAndNullAvailabilityResultsWithoutDuplicatesOrGaps()
    {
        _options.BatchSize = 1;
        _options.MaxResults = 10;
        _a.Results["q"] =
        [
            new ContentInfo { ContentId = "1", Title = "Zeta", DedupKey = "k:z", Availability = new Availability() },
            new ContentInfo { ContentId = "2", Title = "Alpha", DedupKey = "k:a", Availability = new Availability() },
            new ContentInfo { ContentId = "3", Title = "Middle", DedupKey = "k:m", Availability = new Availability() },
            new ContentInfo { ContentId = "4", Title = "Beta", DedupKey = "k:b", Availability = new Availability() },
        ];

        var service = Create("prowlarr:1");
        var seen = new List<string>();

        var page = await service.StartAsync("music", ["q"], null, limit: 1, cancellationToken: CancellationToken.None);
        seen.AddRange(page.Results.Select(r => r.Title));

        while (page.NextOffset is { } nextOffset)
        {
            page = await service.NextAsync(page.SearchId, offset: nextOffset, limit: 1, cancellationToken: CancellationToken.None);
            seen.AddRange(page.Results.Select(r => r.Title));
        }

        Assert.Equal(["Alpha", "Beta", "Middle", "Zeta"], seen);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task ConcurrentSearchNextCallsAreSerializedWithoutDuplicateBatches()
    {
        _options.BatchSize = 1;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedB = new GatedSource("prowlarr:2", "Bravo", bStarted, gate, FakeSource.Content("From B", "hb"));
        _a.Results["q"] = [FakeSource.Content("From A", "ha")];
        _c.Results["q"] = [FakeSource.Content("From C", "hc")];

        var service = new SearchService(
            Media.Catalog(Media.Categories("prowlarr:1", "prowlarr:2", "prowlarr:3")),
            new SourceRegistry([new StaticProvider(_a, gatedB, _c)], Media.Health(), _time, NullLogger<SourceRegistry>.Instance),
            _cache, Media.Health(), new StaticOptions<SearchOptions>(_options), _time, NullLogger<SearchService>.Instance);

        var first = await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        var next1 = service.NextAsync(first.SearchId, cancellationToken: CancellationToken.None);
        await bStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var next2 = service.NextAsync(first.SearchId, cancellationToken: CancellationToken.None);
        gate.SetResult();

        var responses = await Task.WhenAll(next1, next2);

        Assert.Equal(1, gatedB.Calls);
        Assert.Single(_c.Queries);
        var allTitles = responses.SelectMany(r => r.Results).Select(r => r.Title).Order().ToList();
        Assert.Equal(["From B", "From C"], allTitles);
    }

    [Fact]
    public async Task SearchNextThrowsSearchBusyWhenCasFails()
    {
        _options.BatchSize = 1;
        _a.Results["q"] = [FakeSource.Content("A", "ha")];
        _b.Results["q"] = [FakeSource.Content("B", "hb")];

        var failingCasCache = new FailingCasSearchCache(_cache);
        var service = CreateWithCache(failingCasCache, "prowlarr:1", "prowlarr:2");

        var first = await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);
        failingCasCache.FailNextAdvance = true;

        var ex = await Assert.ThrowsAsync<ConvyRequestException>(() => service.NextAsync(first.SearchId, cancellationToken: CancellationToken.None));
        Assert.Equal(ConvyErrorCode.SearchBusy, ex.Code);
    }

    [Fact]
    public async Task ReportsProgressPerCompletedSource()
    {
        _a.Results["q"] = [FakeSource.Content("A", "ha")];
        _b.Results["q"] = [];
        var reported = new List<OperationProgress>();
        var progress = new SyncProgress<OperationProgress>(reported.Add);

        await Create("prowlarr:1", "prowlarr:2").StartAsync("music", ["q"], null, progress: progress, cancellationToken: CancellationToken.None);

        Assert.True(reported.Count >= 3);
        Assert.Equal(0, reported[0].Progress);
        Assert.Equal(2, reported[0].Total);
        Assert.Equal(2, reported[^1].Progress);
        Assert.Equal(2, reported[^1].Total);
    }

    [Fact]
    public async Task ExplicitSourcesReplaceTheCategoryListAndUnknownOnesAreReported()
    {
        _b.Results["q"] = [FakeSource.Content("from b")];

        var response = await Create("prowlarr:1").StartAsync("music", ["q"], ["prowlarr:2", "prowlarr:99"], cancellationToken: CancellationToken.None);

        Assert.Equal(["prowlarr:2", "prowlarr:99"], response.Sources.Select(s => s.Id));
        Assert.Equal("error", response.Sources[1].Status);
        Assert.Empty(_a.Queries);
    }

    [Fact]
    public async Task WithoutCategorySourcesAllActiveSourcesAreSearchedByName()
    {
        _options.BatchSize = 10;

        var response = await Create().StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        Assert.Equal(["prowlarr:1", "prowlarr:2", "prowlarr:3"], response.Sources.Select(s => s.Id));
    }

    [Fact]
    public async Task UnknownCategoryListsTheAvailableOnes()
    {
        var ex = await Assert.ThrowsAsync<ConvyRequestException>(() => Create().StartAsync("films", ["q"], null, cancellationToken: CancellationToken.None));
        Assert.Equal(ConvyErrorCode.UnknownCategory, ex.Code);
        Assert.Contains("music, other", ex.Message);
    }

    [Fact]
    public async Task EmptyQueriesAndNegativeOffsetAreRejected()
    {
        var empty = await Assert.ThrowsAsync<ConvyRequestException>(() => Create().StartAsync("music", [" ", ""], null, cancellationToken: CancellationToken.None));
        Assert.Equal(ConvyErrorCode.InvalidArgument, empty.Code);

        var negOffset = await Assert.ThrowsAsync<ConvyRequestException>(() => Create().NextAsync("s_1", offset: -1, cancellationToken: CancellationToken.None));
        Assert.Equal(ConvyErrorCode.InvalidArgument, negOffset.Code);
    }

    [Fact]
    public async Task ExtraQueryVariantsAreDropped()
    {
        _options.MaxQueryVariants = 2;

        await Create("prowlarr:1").StartAsync("music", ["a", "b", "c"], null, cancellationToken: CancellationToken.None);

        Assert.Equal(["a", "b"], _a.Queries.Order());
    }

    [Fact]
    public async Task DuplicateCachedRowsDoNotBreakTheNextStep()
    {
        _a.Results["q"] = [FakeSource.Content("Shared", "aa")];
        _b.Results["q"] = [FakeSource.Content("Shared", "aa")];
        var service = Create("prowlarr:1", "prowlarr:2", "prowlarr:3");
        var first = await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        // What two concurrent search_next calls could leave behind.
        var shown = await _cache.GetResultAsync(first.Results[0].Id, CancellationToken.None);
        await _cache.SaveResultsAsync([shown! with { Id = "r_duplicate" }], CancellationToken.None);

        var next = await service.NextAsync(first.SearchId, cancellationToken: CancellationToken.None);

        Assert.Empty(next.Results);
    }

    [Fact]
    public async Task ExpiredSearchCannotContinue()
    {
        var service = Create("prowlarr:1", "prowlarr:2", "prowlarr:3");
        var first = await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        _time.Now += TimeSpan.FromHours(7);

        var ex = await Assert.ThrowsAsync<ConvyRequestException>(() => service.NextAsync(first.SearchId, cancellationToken: CancellationToken.None));
        Assert.Equal(ConvyErrorCode.Expired, ex.Code);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class GatedSource(
        string id,
        string name,
        TaskCompletionSource started,
        TaskCompletionSource release,
        params ContentInfo[] results) : IContentSource
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string Id => id;
        public string Name => name;
        public Protocol Protocol => Protocol.Torrent;
        public SourceStatus Status => SourceStatus.Ok;
        public string? StatusMessage => null;

        public async IAsyncEnumerable<ContentInfo> SearchAsync(
            SearchRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            foreach (var r in results)
            {
                yield return r;
            }
        }

        public Task<FileListing> ListFilesAsync(string contentId, CancellationToken cancellationToken) =>
            Task.FromResult(new FileListing([], null));

        public Task<DownloadPayload> ResolveAsync(string contentId, CancellationToken cancellationToken) =>
            Task.FromResult<DownloadPayload>(new TorrentPayload(contentId, "magnet:?xt=urn:btih:" + contentId, null));
    }

    private sealed class FailingCasSearchCache(ISearchCache inner) : ISearchCache
    {
        public bool FailNextAdvance { get; set; }

        public Task CreateSessionAsync(SearchSession session, CancellationToken ct) => inner.CreateSessionAsync(session, ct);
        public Task<SearchSession?> GetSessionAsync(string id, CancellationToken ct) => inner.GetSessionAsync(id, ct);
        public Task UpdateSessionAsync(string id, int nextSourceIndex, CancellationToken ct) => inner.UpdateSessionAsync(id, nextSourceIndex, ct);
        public Task<bool> TryAdvanceSessionAsync(string id, int expected, int next, CancellationToken ct) =>
            FailNextAdvance ? Task.FromResult(false) : inner.TryAdvanceSessionAsync(id, expected, next, ct);
        public Task<IReadOnlyList<CachedResult>> GetSessionResultsAsync(string searchId, CancellationToken ct) => inner.GetSessionResultsAsync(searchId, ct);
        public Task SaveResultsAsync(IReadOnlyCollection<CachedResult> results, CancellationToken ct) => inner.SaveResultsAsync(results, ct);
        public Task<CachedResult?> GetResultAsync(string id, CancellationToken ct) => inner.GetResultAsync(id, ct);
        public Task<FileListing?> GetListingAsync(string resultId, CancellationToken ct) => inner.GetListingAsync(resultId, ct);
        public Task SaveListingAsync(string resultId, FileListing listing, DateTimeOffset expiresAt, CancellationToken ct) => inner.SaveListingAsync(resultId, listing, expiresAt, ct);
        public Task PurgeExpiredAsync(CancellationToken ct) => inner.PurgeExpiredAsync(ct);
    }

    [Fact]
    public async Task SearchPersistsContentPropertiesInCache()
    {
        _a.Results["q"] =
        [
            new ContentInfo
            {
                ContentId = "c_meta",
                Title = "Gallery With Metadata",
                DedupKey = "meta-key",
                Properties = new Dictionary<string, string>
                {
                    ["language"] = "en",
                    ["tags"] = "full color, english",
                    ["custom"] = "value",
                },
            },
        ];

        var service = Create("prowlarr:1");
        var response = await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        var shown = Assert.Single(response.Results);
        Assert.NotNull(shown.Properties);
        Assert.Equal("en", shown.Properties!["language"]);
        Assert.Equal("full color, english", shown.Properties["tags"]);
        Assert.Equal("value", shown.Properties["custom"]);

        var cached = await _cache.GetResultAsync(shown.Id, CancellationToken.None);
        Assert.NotNull(cached);
        Assert.NotNull(cached!.Properties);
        Assert.Equal("en", cached.Properties!["language"]);
        Assert.Equal("full color, english", cached.Properties["tags"]);
        Assert.Equal("value", cached.Properties["custom"]);

        // Paged read from cache preserves properties too.
        var paged = await service.NextAsync(response.SearchId, offset: 0, cancellationToken: CancellationToken.None);
        var pagedItem = Assert.Single(paged.Results);
        Assert.NotNull(pagedItem.Properties);
        Assert.Equal("en", pagedItem.Properties!["language"]);
    }

    [Fact]
    public async Task SearchOmitsPropertiesInDtoAndJsonWhenEmpty()
    {
        _a.Results["q"] = [FakeSource.Content("Plain Release")];

        var service = Create("prowlarr:1");
        var response = await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        var shown = Assert.Single(response.Results);
        Assert.Null(shown.Properties);
        var json = System.Text.Json.JsonSerializer.Serialize(shown);
        Assert.DoesNotContain("\"properties\"", json);
    }

    [Fact]
    public async Task ChallengeErrorMapsToChallengeStatusWithChallengeUrlAndId()
    {
        _a.Failure = new SourceException(SourceErrorKind.Challenge, "Cloudflare check required.")
        {
            ChallengeUrl = new Uri("https://example.test/challenge/abc?next=/search a"),
            ChallengeId = "chk_abc",
        };
        _b.Results["q"] = [FakeSource.Content("Found")];

        var service = Create("prowlarr:1", "prowlarr:2");
        var response = await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        var challenged = Assert.Single(response.Sources, s => s.Id == "prowlarr:1");
        Assert.Equal("challenge", challenged.Status);
        Assert.Equal("Cloudflare check required.", challenged.Message);
        Assert.Equal("https://example.test/challenge/abc?next=/search%20a", challenged.ChallengeUrl);
        Assert.Equal("chk_abc", challenged.ChallengeId);

        var challengedJson = System.Text.Json.JsonSerializer.Serialize(challenged);
        Assert.Contains("\"challenge_url\":\"https://example.test/challenge/abc?next=/search%20a\"", challengedJson);
        Assert.Contains("\"challenge_id\":\"chk_abc\"", challengedJson);

        var ok = Assert.Single(response.Sources, s => s.Id == "prowlarr:2");
        Assert.Equal("ok", ok.Status);
        Assert.Null(ok.ChallengeUrl);
        Assert.Null(ok.ChallengeId);
        var okJson = System.Text.Json.JsonSerializer.Serialize(ok);
        Assert.DoesNotContain("challenge_url", okJson);
        Assert.DoesNotContain("challenge_id", okJson);
    }
}
