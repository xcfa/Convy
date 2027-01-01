using System.Text.Json;
using System.Text.Json.Nodes;
using Convy.Services;
using Convy.Services.Downloads;
using Convy.Services.Extensions;
using Convy.Services.External;
using Convy.Services.Files;
using Convy.Services.Media;
using Convy.Services.Ui;
using Convy.Sources;

namespace Convy.Services.Tests;

public sealed class SourceCallRunnerTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void ResolveTimeoutUsesSourceOverrideOrDefaultClampedToOneSecond()
    {
        var withOverride = new FakeSource("s1", "One", TimeSpan.FromSeconds(45));
        var withoutOverride = new FakeSource("s2", "Two", null);

        Assert.Equal(TimeSpan.FromSeconds(45), SourceCallRunner.ResolveTimeout(withOverride, 20));
        Assert.Equal(TimeSpan.FromSeconds(20), SourceCallRunner.ResolveTimeout(withoutOverride, 20));
        Assert.Equal(TimeSpan.FromSeconds(1), SourceCallRunner.ResolveTimeout(withoutOverride, 0));
    }

    [Fact]
    public void ResolveLongestTimeoutReturnsGreaterOfConfiguredAndSourceTimeout()
    {
        var shorter = new FakeSource("s1", "Short", TimeSpan.FromSeconds(5));
        var longer = new FakeSource("s2", "Long", TimeSpan.FromSeconds(60));
        var none = new FakeSource("s3", "None", null);

        Assert.Equal(TimeSpan.FromSeconds(15), SourceCallRunner.ResolveLongestTimeout(shorter, TimeSpan.FromSeconds(15)));
        Assert.Equal(TimeSpan.FromSeconds(60), SourceCallRunner.ResolveLongestTimeout(longer, TimeSpan.FromSeconds(15)));
        Assert.Equal(TimeSpan.FromSeconds(15), SourceCallRunner.ResolveLongestTimeout(none, TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public async Task RunWithinBudgetSetsCallBudgetAndConvertsDeadlineToSourceTimeout()
    {
        TimeSpan? observedCut = null;
        var ok = await SourceCallRunner.RunWithinBudgetAsync(
            TimeSpan.FromSeconds(5),
            _ =>
            {
                observedCut = CallBudget.Cut(TimeSpan.FromSeconds(30));
                return Task.FromResult(42);
            },
            CancellationToken.None);

        Assert.Equal(42, ok);
        Assert.NotNull(observedCut);
        Assert.True(observedCut < TimeSpan.FromSeconds(30));

        var timeoutEx = await Assert.ThrowsAsync<SourceTimeoutException>(() =>
            SourceCallRunner.RunWithinBudgetAsync(
                TimeSpan.FromMilliseconds(30),
                async ct =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    return 0;
                },
                CancellationToken.None));

        Assert.Equal(TimeSpan.FromMilliseconds(30), timeoutEx.Timeout);
    }

    [Fact]
    public async Task RunWithinBudgetPropagatesCallerCancellation()
    {
        using var callerCts = new CancellationTokenSource();
        await callerCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SourceCallRunner.RunWithinBudgetAsync(
                TimeSpan.FromSeconds(5),
                async ct =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    return 0;
                },
                callerCts.Token));
    }

    [Fact]
    public async Task ResolvePayloadMapsTimeoutAndSourceExceptionToConvyRequestException()
    {
        var timeoutSource = new FakeSource("s1", "Slow", null)
        {
            ResolveHandler = async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new TorrentPayload("hash", "magnet:?xt=urn:btih:1", null);
            },
        };

        var timeoutEx = await Assert.ThrowsAsync<ConvyRequestException>(() =>
            SourceCallRunner.ResolvePayloadAsync(timeoutSource, "c1", TimeSpan.FromMilliseconds(30), CancellationToken.None));
        Assert.Equal(ConvyErrorCode.SourceTimeout, timeoutEx.Code);
        Assert.Equal("s1", timeoutEx.Details?["source_id"]);

        var errorSource = new FakeSource("s2", "Broken", null)
        {
            ResolveHandler = (_, _) => throw new SourceException(SourceErrorKind.Error, "upstream failed"),
        };

        var sourceEx = await Assert.ThrowsAsync<ConvyRequestException>(() =>
            SourceCallRunner.ResolvePayloadAsync(errorSource, "c1", TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(ConvyErrorCode.SourceError, sourceEx.Code);
        Assert.Contains("upstream failed", sourceEx.Message);
    }

    [Fact]
    public async Task RunForApiMapsTimeoutAuthChallengeAndErrorToApiException()
    {
        var source = new FakeSource("g1", "Gallery", null);

        var timeoutEx = await Assert.ThrowsAsync<ApiException>(() =>
            SourceCallRunner.RunForApiAsync<int>(
                source,
                TimeSpan.FromMilliseconds(30),
                async ct =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    return 1;
                },
                CancellationToken.None));
        Assert.Equal(504, timeoutEx.Status);

        var authEx = await Assert.ThrowsAsync<ApiException>(() =>
            SourceCallRunner.RunForApiAsync<int>(
                source,
                TimeSpan.FromSeconds(5),
                _ => throw new SourceException(SourceErrorKind.AuthFailed, "bad cookie"),
                CancellationToken.None));
        Assert.Equal(401, authEx.Status);

        var challengeId = Guid.NewGuid();
        var challengeUrl = new Uri("https://gallery.test/check");
        var challengeEx = await Assert.ThrowsAsync<ApiException>(() =>
            SourceCallRunner.RunForApiAsync<int>(
                source,
                TimeSpan.FromSeconds(5),
                _ => throw new SourceException(SourceErrorKind.Challenge, "bot check")
                {
                    ChallengeUrl = challengeUrl,
                    ChallengeId = challengeId.ToString(),
                },
                CancellationToken.None));
        Assert.Equal(403, challengeEx.Status);
        Assert.Equal(challengeUrl, challengeEx.ChallengeUrl);
        Assert.Equal(challengeId, challengeEx.ChallengeId);

        var errEx = await Assert.ThrowsAsync<ApiException>(() =>
            SourceCallRunner.RunForApiAsync<int>(
                source,
                TimeSpan.FromSeconds(5),
                _ => throw new SourceException(SourceErrorKind.Error, "down"),
                CancellationToken.None));
        Assert.Equal(502, errEx.Status);
    }

    [Theory]
    [InlineData(ConvyErrorCode.DuplicateJob, 409)]
    [InlineData(ConvyErrorCode.InvalidState, 409)]
    [InlineData(ConvyErrorCode.SearchBusy, 409)]
    [InlineData(ConvyErrorCode.NotFound, 404)]
    [InlineData(ConvyErrorCode.SourceTimeout, 504)]
    [InlineData(ConvyErrorCode.FileListTimeout, 504)]
    [InlineData(ConvyErrorCode.SourceError, 502)]
    [InlineData(ConvyErrorCode.DownloaderError, 502)]
    [InlineData(ConvyErrorCode.SourceUnavailable, 503)]
    [InlineData(ConvyErrorCode.InternalError, 500)]
    [InlineData(ConvyErrorCode.InvalidArgument, 400)]
    [InlineData(ConvyErrorCode.UnknownCategory, 400)]
    public void MapErrorCodeToHttpStatusReturnsExpectedStatusCode(ConvyErrorCode code, int expectedStatus)
    {
        Assert.Equal(expectedStatus, SourceCallRunner.MapErrorCodeToHttpStatus(code));
    }

    [Fact]
    public async Task FindRequiredSourceThrowsSourceUnavailableWhenMissing()
    {
        var registry = new StubRegistry();
        var ex = await Assert.ThrowsAsync<ConvyRequestException>(() =>
            SourceCallRunner.FindRequiredSourceAsync(registry, "missing-src", CancellationToken.None));

        Assert.Equal(ConvyErrorCode.SourceUnavailable, ex.Code);
        Assert.Equal("missing-src", ex.Details?["source_id"]);
    }

    [Fact]
    public void RestV1DtosOmitNullPropertiesWhileUiDtosPreserveExplicitNulls()
    {
        var sourceDto = new ApiSourceDto("g1", "Gallery", "ok", null, ["example.test"], false, ["en"], null, true, []);
        var sourceJson = JsonNode.Parse(JsonSerializer.Serialize(sourceDto, WebJson))!.AsObject();
        Assert.False(sourceJson.ContainsKey("message"));
        Assert.False(sourceJson.ContainsKey("defaultAgeRating"));

        var contentDto = new ApiContentDto("c1", "Title", null, null, null, new Dictionary<string, string>());
        var contentJson = JsonNode.Parse(JsonSerializer.Serialize(contentDto, WebJson))!.AsObject();
        Assert.False(contentJson.ContainsKey("sizeBytes"));
        Assert.False(contentJson.ContainsKey("fileCount"));
        Assert.False(contentJson.ContainsKey("infoUrl"));

        var searchDto = new ApiSearchDto([contentDto], null);
        var searchJson = JsonNode.Parse(JsonSerializer.Serialize(searchDto, WebJson))!.AsObject();
        Assert.False(searchJson.ContainsKey("nextPage"));

        var jobDto = new ApiJobDto("j_1", "queued", "Title", 0, null, null, false, null);
        var jobJson = JsonNode.Parse(JsonSerializer.Serialize(jobDto, WebJson))!.AsObject();
        Assert.False(jobJson.ContainsKey("pagesTotal"));
        Assert.False(jobJson.ContainsKey("sizeBytes"));
        Assert.False(jobJson.ContainsKey("error"));

        var fileDto = new Convy.Services.Files.FileEntryDto
        {
            Provider = "qbittorrent",
            InfoHash = "abc",
            FilePath = "/a",
            TargetPath = "/b",
            TorrentName = null,
            LinkedDate = DateTimeOffset.UnixEpoch,
        };
        var fileJson = JsonNode.Parse(JsonSerializer.Serialize(fileDto, WebJson))!.AsObject();
        Assert.False(fileJson.ContainsKey("torrentName"));

        // UI/MCP DTOs must preserve explicit null properties because Overview.tsx checks `=== null`.
        var uiSource = new SourceDto("s1", "One", "torrent", "ok", null);
        var uiJson = JsonNode.Parse(JsonSerializer.Serialize(uiSource, WebJson))!.AsObject();
        Assert.True(uiJson.ContainsKey("message"));
        Assert.Null(uiJson["message"]);
    }

    private sealed class FakeSource(string id, string name, TimeSpan? timeout) : IContentSource
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public Protocol Protocol => Protocol.Torrent;
        public SourceStatus Status => SourceStatus.Ok;
        public string? StatusMessage => null;
        public TimeSpan? Timeout { get; } = timeout;

        public Func<string, CancellationToken, Task<DownloadPayload>>? ResolveHandler { get; init; }

        public IAsyncEnumerable<ContentInfo> SearchAsync(SearchRequest request, CancellationToken cancellationToken) =>
            AsyncEnumerable.Empty<ContentInfo>();

        public Task<FileListing> ListFilesAsync(string contentId, CancellationToken cancellationToken) =>
            Task.FromResult(new FileListing([]));

        public Task<DownloadPayload> ResolveAsync(string contentId, CancellationToken cancellationToken) =>
            ResolveHandler is not null
                ? ResolveHandler(contentId, cancellationToken)
                : Task.FromResult<DownloadPayload>(new TorrentPayload("hash", "magnet:?xt=urn:btih:1", null));
    }

    private sealed class StubRegistry : ISourceRegistry
    {
        public IReadOnlyList<SourceProviderError> ProviderErrors => [];

        public Task<IReadOnlyList<IContentSource>> GetSourcesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IContentSource>>([]);

        public bool TryGetSources(out IReadOnlyList<IContentSource> sources)
        {
            sources = [];
            return true;
        }

        public Task<IContentSource?> FindAsync(string sourceId, CancellationToken cancellationToken) =>
            Task.FromResult<IContentSource?>(null);

        public Task RefreshNowAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
