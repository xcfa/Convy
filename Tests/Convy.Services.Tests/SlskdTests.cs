using System.Net;
using System.Text;
using System.Text.Json;
using Convy.Services.Downloaders.Slskd;
using Convy.Services.Downloads;
using Convy.Services.Placement;
using Convy.Sources;
using Convy.Sources.Slskd;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public class SoulseekPathsTests
{
    private const string Album = @"@@abcde\Music\Evanescence\2003 - Fallen";

    [Fact]
    public void SplitsRemoteNames()
    {
        const string file = Album + @"\CD1\01.flac";

        Assert.Equal(Album + @"\CD1", SoulseekPaths.DirectoryOf(file));
        Assert.Equal("01.flac", SoulseekPaths.FileNameOf(file));
        Assert.Equal("CD1/01.flac", SoulseekPaths.RelativeTo(Album, file));
        Assert.Equal(file, SoulseekPaths.Combine(Album, "CD1/01.flac"));
        Assert.True(SoulseekPaths.IsUnder(Album + @"\CD1", Album));
        Assert.False(SoulseekPaths.IsUnder(Album + " (Remaster)", Album));
    }

    [Theory]
    [InlineData(@"@@abcde\Music\Album\01.flac", "Album/01.flac")]
    [InlineData(@"@@abcde\01.flac", "01.flac")]               // share root: no folder
    [InlineData(@"@@abcde\AC/DC\01.flac", "AC_DC/01.flac")]   // '/' is not allowed in a local name
    public void ManualDownloadsFollowSlskdDefaultLayout(string remote, string local) =>
        Assert.Equal(local, SoulseekPaths.LocalPathOf(remote));

    [Fact]
    public void DestinationKeepsSubfoldersUnderAFolderKey()
    {
        var key = SoulseekPaths.FolderKey("bob", Album);

        Assert.Equal(12, key.Length);
        Assert.Equal($"convy/{key}/2003 - Fallen", SoulseekPaths.DestinationOf("bob", Album, ""));
        Assert.Equal($"convy/{key}/2003 - Fallen/CD2", SoulseekPaths.DestinationOf("bob", Album, "CD2"));
        Assert.Equal($"convy/{key}/2003 - Fallen/_/x", SoulseekPaths.DestinationOf("bob", Album, "../x"));
        Assert.NotEqual(key, SoulseekPaths.FolderKey("eve", Album));
    }

    [Theory]
    [InlineData("", Album + @"\01.flac", "2003 - Fallen/01.flac")]
    [InlineData("CD2", Album + @"\CD2\01.flac", "2003 - Fallen/CD2/01.flac")]
    public void DestinationParsesBackToTheFolderAndItemPath(string subfolder, string file, string itemPath)
    {
        var destination = SoulseekPaths.DestinationOf("bob", Album, subfolder);

        Assert.True(SoulseekPaths.TryParseDestination(destination, "bob", file, out var directory, out var path));
        Assert.Equal(Album, directory);
        Assert.Equal(itemPath, path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("music/inbox")]
    [InlineData("convy/000000000000/2003 - Fallen")] // key of another folder
    public void ForeignDestinationsAreNotConvys(string? destination) =>
        Assert.False(SoulseekPaths.TryParseDestination(destination, "bob", Album + @"\01.flac", out _, out _));

    [Theory]
    [InlineData(@"x\Album\CD1", true)]
    [InlineData(@"x\Album\Disc 2", true)]
    [InlineData(@"x\Album\cd03 bonus", true)]
    [InlineData(@"x\Album\Scans", false)]
    [InlineData(@"x\CDs I like", false)]
    public void RecognisesDiscFolders(string directory, bool expected) =>
        Assert.Equal(expected, SoulseekPaths.IsDiscFolder(directory));

    [Fact]
    public void ItemRefsRoundTripAndKeepManualDownloadsApart()
    {
        var itemRef = SoulseekPaths.ItemRef("bob/the builder", @"@@abc12\Music\A&B");
        var manual = SoulseekPaths.ManualItemRef("bob/the builder", @"@@abc12\Music\A&B");

        Assert.True(SoulseekPaths.TryParseItemRef(itemRef, out var user, out var directory, out var isManual));
        Assert.Equal(("bob/the builder", @"@@abc12\Music\A&B", false), (user, directory, isManual));

        Assert.True(SoulseekPaths.TryParseItemRef(manual, out user, out directory, out isManual));
        Assert.Equal(("bob/the builder", @"@@abc12\Music\A&B", true), (user, directory, isManual));

        Assert.NotEqual(itemRef, manual);
        Assert.False(SoulseekPaths.TryParseItemRef("0123456789abcdef", out _, out _, out _));
    }
}

internal sealed class FakeSlskd : HttpMessageHandler
{
    public List<(string Method, string Path, string? Body)> Requests { get; } = [];
    public List<(string Method, Uri Uri, string? ApiKey, string? Body)> DetailedRequests { get; } = [];
    public Func<string, string, string?, HttpResponseMessage> Respond { get; set; } = (_, _, _) => Json("[]");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.PathAndQuery;
        var apiKey = request.Headers.TryGetValues("X-API-Key", out var keys) ? keys.FirstOrDefault() : null;
        lock (Requests)
        {
            Requests.Add((request.Method.Method, path, body));
            DetailedRequests.Add((request.Method.Method, request.RequestUri!, apiKey, body));
        }

        return Respond(request.Method.Method, path, body);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static SlskdClient Client(FakeSlskd handler, string? downloadsPath = "/data/slskd") =>
        Client(handler, new StaticOptions<SlskdOptions>(new SlskdOptions
        {
            Url = "http://slskd:5030",
            ApiKey = "k",
            DownloadsPath = downloadsPath,
        }));

    public static SlskdClient Client(FakeSlskd handler, Microsoft.Extensions.Options.IOptionsMonitor<SlskdOptions> options) =>
        new(new HttpClient(handler), options);

    public static string Escape(string value) => JsonSerializer.Serialize(value)[1..^1];
}

public class SlskdDownloaderTests
{
    private const string Dir = @"@@abcde\Music\Evanescence\2003 - Fallen";
    private static readonly Guid RootBatch = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid DiscBatch = Guid.Parse("11111111-0000-0000-0000-000000000002");

    private readonly FakeTime _time = new();

    private SlskdDownloader Create(FakeSlskd handler) =>
        new(FakeSlskd.Client(handler), _time, NullLogger<SlskdDownloader>.Instance);

    private static SlskdTransfer T(string file, string state, long size = 100, long done = 0, DateTimeOffset? retry = null,
        string? error = null, Guid? batch = null) => new()
    {
        Id = Guid.NewGuid(),
        Username = "bob",
        Filename = Dir + "\\" + file,
        Size = size,
        State = state,
        BytesTransferred = done,
        NextAttemptAt = retry,
        Exception = error,
        BatchId = batch,
    };

    private static string TransferJson(SlskdTransfer t) =>
        $$"""{"id":"{{t.Id}}","username":"bob","filename":"{{FakeSlskd.Escape(t.Filename)}}","size":{{t.Size}},"state":"{{t.State}}"{{(t.BatchId is { } b ? $",\"batchId\":\"{b}\"" : "")}}{{(t.Exception is { } e ? $",\"exception\":\"{e}\"" : "")}}}""";

    /// <summary>slskd answering transfer and batch queries for the given transfers.</summary>
    private static FakeSlskd Slskd(params SlskdTransfer[] transfers)
    {
        var files = string.Join(",", transfers.Select(TransferJson));
        return new FakeSlskd
        {
            Respond = (method, path, _) => (method, path) switch
            {
                ("GET", "/api/v0/transfers/downloads") => FakeSlskd.Json($$"""[{"username":"bob","directories":[{"directory":"x","files":[{{files}}]}]}]"""),
                ("GET", "/api/v0/transfers/downloads/bob") => FakeSlskd.Json($$"""{"username":"bob","directories":[{"directory":"x","files":[{{files}}]}]}"""),
                ("GET", var p) when p.EndsWith(RootBatch.ToString()) =>
                    FakeSlskd.Json($$$"""{"id":"{{{RootBatch}}}","options":{"destination":"{{{SoulseekPaths.DestinationOf("bob", Dir, "")}}}"}}"""),
                ("GET", var p) when p.EndsWith(DiscBatch.ToString()) =>
                    FakeSlskd.Json($$$"""{"id":"{{{DiscBatch}}}","options":{"destination":"{{{SoulseekPaths.DestinationOf("bob", Dir, "CD2")}}}"}}"""),
                ("GET", var p) when p.Contains("/batches/") => new HttpResponseMessage(HttpStatusCode.NotFound),
                _ => new HttpResponseMessage(HttpStatusCode.NoContent),
            },
        };
    }

    private async Task<DownloadItem> Item(params SlskdTransfer[] transfers) =>
        Assert.Single(await Create(Slskd(transfers)).GetItemsAsync(CancellationToken.None));

    [Fact]
    public async Task ConvyDownloadKeepsItsSubfoldersInOneItem()
    {
        var item = await Item(
            T("01.flac", "Completed, Succeeded", batch: RootBatch),
            T(@"CD2\01.flac", "Completed, Succeeded", batch: DiscBatch));

        var key = SoulseekPaths.FolderKey("bob", Dir);
        Assert.Equal(SoulseekPaths.ItemRef("bob", Dir), item.ItemRef);
        Assert.Equal(DownloadState.Completed, item.State);
        Assert.Equal(Path.Combine("/data/slskd", "convy", key), item.SavePath);
        Assert.Equal(["2003 - Fallen/01.flac", "2003 - Fallen/CD2/01.flac"], item.Files.Select(f => f.Path));
        Assert.Equal("2003 - Fallen", PlacementPlanner.FindRoot(item.Files));
        Assert.Equal("bob", item.Properties["Username"]);
        Assert.False(item.Properties.ContainsKey("Tags"));
    }

    [Fact]
    public async Task ManualDownloadsUseTheDefaultLayout()
    {
        var item = await Item(T("01.flac", "Completed, Succeeded"));

        Assert.Equal(SoulseekPaths.ManualItemRef("bob", Dir), item.ItemRef);
        Assert.Equal("/data/slskd", item.SavePath);
        Assert.Equal("2003 - Fallen/01.flac", Assert.Single(item.Files).Path);
    }

    [Fact]
    public async Task FinalFailuresFailTheItemListingTheFiles()
    {
        var item = await Item(
            T("01.flac", "Completed, Succeeded", batch: RootBatch),
            T("02.flac", "Completed, Rejected", error: "File not shared", batch: RootBatch));

        Assert.Equal(DownloadState.Failed, item.State);
        Assert.Contains("1 file(s) were not downloaded", item.Error);
        Assert.Contains("02.flac (Rejected: File not shared)", item.Error);
    }

    [Fact]
    public void FailureWithAPendingRetryIsNotFinal()
    {
        var downloader = Create(new FakeSlskd());
        var item = downloader.ToItem(
        [
            new PlacedTransfer(T("01.flac", "Completed, Succeeded"), "r", Dir, "/d", "a/01.flac"),
            new PlacedTransfer(T("02.flac", "Completed, Errored", retry: _time.Now.AddMinutes(1)), "r", Dir, "/d", "a/02.flac"),
        ]);

        Assert.Equal(DownloadState.Downloading, item.State);
    }

    [Theory]
    [InlineData("Queued, Remotely", DownloadState.Queued)]
    [InlineData("Requested", DownloadState.Queued)]
    [InlineData("InProgress", DownloadState.Downloading)]
    [InlineData("Initializing", DownloadState.Downloading)]
    public void MapsTransferStates(string state, DownloadState expected) =>
        Assert.Equal(expected, Create(new FakeSlskd())
            .ToItem([new PlacedTransfer(T("01.flac", state, done: 10), "r", Dir, "/d", "a/01.flac")]).State);

    [Fact]
    public async Task AddQueuesOneBatchPerSubfolderWithItsDestination()
    {
        var http = new FakeSlskd
        {
            Respond = (_, _, body) => FakeSlskd.Json(
                $$"""{"batch":{"id":"{{Guid.NewGuid()}}","transfers":[{"id":"{{Guid.NewGuid()}}","username":"bob","filename":"x"}]},"failures":[]}""",
                HttpStatusCode.Created),
        };
        var payload = new SoulseekPayload("bob", Dir,
        [
            new SoulseekFile(Dir + @"\01.flac", 10),
            new SoulseekFile(Dir + @"\cover.jpg", 1),
            new SoulseekFile(Dir + @"\CD2\01.flac", 12),
        ]);

        var itemRef = await Create(http).AddAsync(
            payload, new FileSelection(["01.flac", "CD2/01.flac"]), new AddOptions("Music"), CancellationToken.None);

        Assert.Equal(SoulseekPaths.ItemRef("bob", Dir), itemRef);
        Assert.All(http.Requests, r => Assert.Equal(("POST", "/api/v0/transfers/downloads/batches"), (r.Method, r.Path)));

        var batches = http.Requests.Select(r => JsonDocument.Parse(r.Body!).RootElement).ToList();
        Assert.Equal(2, batches.Count);
        Assert.Equal(SoulseekPaths.DestinationOf("bob", Dir, ""), batches[0].GetProperty("options").GetProperty("destination").GetString());
        Assert.Equal([Dir + @"\01.flac"], batches[0].GetProperty("files").EnumerateArray().Select(f => f.GetProperty("filename").GetString()));
        Assert.Equal(SoulseekPaths.DestinationOf("bob", Dir, "CD2"), batches[1].GetProperty("options").GetProperty("destination").GetString());
        Assert.Equal("bob", batches[1].GetProperty("username").GetString());
    }

    [Fact]
    public async Task AddFailsWhenNothingWasQueued()
    {
        var http = new FakeSlskd
        {
            Respond = (_, _, _) => FakeSlskd.Json("""{"batch":{"transfers":[]},"failures":[{"filename":"a\\01.flac","message":"User is offline"}]}"""),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Create(http).AddAsync(
            new SoulseekPayload("bob", Dir, [new SoulseekFile(Dir + @"\01.flac", 10)]), FileSelection.All, new AddOptions(null), CancellationToken.None));

        Assert.Contains("User is offline", ex.Message);
    }

    [Fact]
    public async Task OldSlskdIsReportedClearly()
    {
        var http = new FakeSlskd { Respond = (_, _, _) => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("The JSON value could not be converted") } };

        var ex = await Assert.ThrowsAsync<SourceException>(() => Create(http).AddAsync(
            new SoulseekPayload("bob", Dir, [new SoulseekFile(Dir + @"\01.flac", 10)]), FileSelection.All, new AddOptions(null), CancellationToken.None));

        Assert.Contains("0.26", ex.Message);
    }

    [Fact]
    public async Task CancelStopsOnlyUnfinishedTransfersOfTheItem()
    {
        var running = T("01.flac", "InProgress", batch: RootBatch);
        var done = T("02.flac", "Completed, Succeeded", batch: RootBatch);
        var manual = T("03.flac", "InProgress");
        var http = Slskd(running, done, manual);

        await Create(http).CancelAsync(SoulseekPaths.ItemRef("bob", Dir), CancellationToken.None);

        var delete = Assert.Single(http.Requests, r => r.Method == "DELETE");
        Assert.Equal($"/api/v0/transfers/downloads/bob/{running.Id}?remove=false", delete.Path);
    }

    [Fact]
    public async Task BatchDestinationsAreLookedUpOnce()
    {
        var http = Slskd(T("01.flac", "InProgress", batch: RootBatch), T("02.flac", "InProgress", batch: RootBatch));
        var downloader = Create(http);

        await downloader.GetItemsAsync(CancellationToken.None);
        await downloader.GetItemsAsync(CancellationToken.None);

        Assert.Single(http.Requests, r => r.Path.Contains("/batches/"));
    }

    [Fact]
    public async Task ClientPicksUpUpdatedUrlAndApiKeyFromOptionsMonitor()
    {
        var http = new FakeSlskd { Respond = (_, _, _) => FakeSlskd.Json("[]") };
        var options = new MutableOptions<SlskdOptions>(new SlskdOptions
        {
            Url = "http://slskd-a:5030",
            ApiKey = "key-a",
        });
        var client = FakeSlskd.Client(http, options);

        await client.GetDownloadsAsync(CancellationToken.None);

        options.Update(new SlskdOptions
        {
            Url = "http://slskd-b:6040/",
            ApiKey = "key-b",
        });

        await client.GetDownloadsAsync(CancellationToken.None);

        Assert.Equal(2, http.DetailedRequests.Count);
        Assert.Equal("http://slskd-a:5030/api/v0/transfers/downloads", http.DetailedRequests[0].Uri.AbsoluteUri);
        Assert.Equal("key-a", http.DetailedRequests[0].ApiKey);
        Assert.Equal("http://slskd-b:6040/api/v0/transfers/downloads", http.DetailedRequests[1].Uri.AbsoluteUri);
        Assert.Equal("key-b", http.DetailedRequests[1].ApiKey);
    }

    [Fact]
    public async Task DownloaderPicksUpUpdatedDownloadsPathAndInvalidatesDiscoveredFallbackWhenUrlChanges()
    {
        var optionsCalls = 0;
        var http = new FakeSlskd
        {
            Respond = (method, path, _) => (method, path) switch
            {
                ("GET", "/api/v0/options") => FakeSlskd.Json(
                    $$$"""{"directories":{"downloads":"/discovered-{{{++optionsCalls}}}"}}"""),
                _ => FakeSlskd.Json("[]"),
            },
        };
        var options = new MutableOptions<SlskdOptions>(new SlskdOptions
        {
            Url = "http://slskd-a:5030",
            ApiKey = "k",
            DownloadsPath = "/configured-a",
        });
        var downloader = new SlskdDownloader(FakeSlskd.Client(http, options), _time, NullLogger<SlskdDownloader>.Instance);

        Assert.Equal("/configured-a", await downloader.GetDownloadDirectoryAsync(new AddOptions(null), CancellationToken.None));

        // Live configured DownloadsPath update takes effect immediately.
        options.Update(new SlskdOptions
        {
            Url = "http://slskd-a:5030",
            ApiKey = "k",
            DownloadsPath = "/configured-b",
        });
        Assert.Equal("/configured-b", await downloader.GetDownloadDirectoryAsync(new AddOptions(null), CancellationToken.None));

        // Clearing DownloadsPath falls back to API discovery and caches per URL.
        options.Update(new SlskdOptions
        {
            Url = "http://slskd-a:5030",
            ApiKey = "k",
            DownloadsPath = null,
        });
        Assert.Equal("/discovered-1", await downloader.GetDownloadDirectoryAsync(new AddOptions(null), CancellationToken.None));
        Assert.Equal("/discovered-1", await downloader.GetDownloadDirectoryAsync(new AddOptions(null), CancellationToken.None));
        Assert.Equal(1, optionsCalls);

        // Changing Url invalidates the API-discovered fallback cache.
        options.Update(new SlskdOptions
        {
            Url = "http://slskd-b:5030",
            ApiKey = "k",
            DownloadsPath = null,
        });
        Assert.Equal("/discovered-2", await downloader.GetDownloadDirectoryAsync(new AddOptions(null), CancellationToken.None));
        Assert.Equal(2, optionsCalls);
    }

    [Fact]
    public async Task EvictsBatchDestinationsAbsentFromActiveTransfers()
    {
        var active = new List<SlskdTransfer> { T("01.flac", "InProgress", batch: RootBatch) };
        var http = new FakeSlskd
        {
            Respond = (method, path, _) => (method, path) switch
            {
                ("GET", "/api/v0/transfers/downloads") => FakeSlskd.Json(
                    $$"""[{"username":"bob","directories":[{"directory":"x","files":[{{string.Join(",", active.Select(TransferJson))}}]}]}]"""),
                ("GET", var p) when p.EndsWith(RootBatch.ToString()) =>
                    FakeSlskd.Json($$$"""{"id":"{{{RootBatch}}}","options":{"destination":"{{{SoulseekPaths.DestinationOf("bob", Dir, "")}}}"}}"""),
                ("GET", var p) when p.EndsWith(DiscBatch.ToString()) =>
                    FakeSlskd.Json($$$"""{"id":"{{{DiscBatch}}}","options":{"destination":"{{{SoulseekPaths.DestinationOf("bob", Dir, "CD2")}}}"}}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            },
        };
        var downloader = Create(http);

        // Poll 1: caches RootBatch.
        await downloader.GetItemsAsync(CancellationToken.None);
        Assert.Equal(1, http.Requests.Count(r => r.Path.EndsWith(RootBatch.ToString())));

        // Poll 2: RootBatch is no longer in active transfers -> evicted.
        active.Clear();
        active.Add(T(@"CD2\01.flac", "InProgress", batch: DiscBatch));
        await downloader.GetItemsAsync(CancellationToken.None);

        // Poll 3: RootBatch returns -> must query slskd again.
        active.Add(T("01.flac", "InProgress", batch: RootBatch));
        await downloader.GetItemsAsync(CancellationToken.None);
        Assert.Equal(2, http.Requests.Count(r => r.Path.EndsWith(RootBatch.ToString())));
    }

    [Fact]
    public async Task EvictsBatchDestinationsPastTtl()
    {
        var http = Slskd(T("01.flac", "InProgress", batch: RootBatch));
        var downloader = Create(http);

        await downloader.GetItemsAsync(CancellationToken.None);
        Assert.Equal(1, http.Requests.Count(r => r.Path.Contains("/batches/")));

        _time.Now += TimeSpan.FromHours(5);
        await downloader.GetItemsAsync(CancellationToken.None);
        Assert.Equal(1, http.Requests.Count(r => r.Path.Contains("/batches/")));

        _time.Now += TimeSpan.FromHours(1);
        await downloader.GetItemsAsync(CancellationToken.None);
        Assert.Equal(2, http.Requests.Count(r => r.Path.Contains("/batches/")));
    }

    [Fact]
    public async Task EnforcesMaxBatchDestinationCacheSizeByEvictingOldest()
    {
        var batch1 = Guid.Parse("22222222-0000-0000-0000-000000000001");
        var batch2 = Guid.Parse("22222222-0000-0000-0000-000000000002");
        var batch3 = Guid.Parse("22222222-0000-0000-0000-000000000003");
        var destination = SoulseekPaths.DestinationOf("bob", Dir, "");

        var active = new List<SlskdTransfer>
        {
            T("01.flac", "InProgress", batch: batch1),
            T("02.flac", "InProgress", batch: batch2),
            T("03.flac", "InProgress", batch: batch3),
        };
        var http = new FakeSlskd
        {
            Respond = (method, path, _) =>
            {
                if (method == "GET" && path == "/api/v0/transfers/downloads")
                {
                    return FakeSlskd.Json(
                        $$"""[{"username":"bob","directories":[{"directory":"x","files":[{{string.Join(",", active.Select(TransferJson))}}]}]}]""");
                }

                if (method == "GET" && path.Contains("/batches/"))
                {
                    _time.Now += TimeSpan.FromSeconds(1);
                    return FakeSlskd.Json($$$"""{"id":"{{{path[(path.LastIndexOf('/') + 1)..]}}}","options":{"destination":"{{{destination}}}"}}""");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            },
        };

        var downloader = new SlskdDownloader(
            FakeSlskd.Client(http), _time, NullLogger<SlskdDownloader>.Instance,
            batchDestinationTtl: TimeSpan.FromHours(6), maxBatchDestinations: 2);

        // Poll 1: fetches batch1 (T+1), batch2 (T+2), batch3 (T+3 -> evicts oldest batch1).
        await downloader.GetItemsAsync(CancellationToken.None);
        Assert.Equal(1, http.Requests.Count(r => r.Path.EndsWith(batch1.ToString())));
        Assert.Equal(1, http.Requests.Count(r => r.Path.EndsWith(batch2.ToString())));
        Assert.Equal(1, http.Requests.Count(r => r.Path.EndsWith(batch3.ToString())));

        // Poll 2 with only batch2 & batch3: both are still cached (0 new batch lookups).
        active.RemoveAt(0);
        await downloader.GetItemsAsync(CancellationToken.None);
        Assert.Equal(1, http.Requests.Count(r => r.Path.EndsWith(batch2.ToString())));
        Assert.Equal(1, http.Requests.Count(r => r.Path.EndsWith(batch3.ToString())));

        // Poll 3 with batch1 again: batch1 was evicted, so it must be queried again.
        active.Insert(0, T("01.flac", "InProgress", batch: batch1));
        await downloader.GetItemsAsync(CancellationToken.None);
        Assert.Equal(2, http.Requests.Count(r => r.Path.EndsWith(batch1.ToString())));
    }

    [Fact]
    public async Task MissingBatchResponseIsDeduplicatedWithinOnePollAndNotCachedAcrossPolls()
    {
        var unknownBatch = Guid.Parse("33333333-0000-0000-0000-000000000001");
        var destinationAvailable = false;
        var transfers = new[]
        {
            T("01.flac", "InProgress", batch: unknownBatch),
            T("02.flac", "InProgress", batch: unknownBatch),
        };
        var http = new FakeSlskd
        {
            Respond = (method, path, _) => (method, path) switch
            {
                ("GET", "/api/v0/transfers/downloads") => FakeSlskd.Json(
                    $$"""[{"username":"bob","directories":[{"directory":"x","files":[{{string.Join(",", transfers.Select(TransferJson))}}]}]}]"""),
                ("GET", var p) when p.EndsWith(unknownBatch.ToString()) => destinationAvailable
                    ? FakeSlskd.Json($$$"""{"id":"{{{unknownBatch}}}","options":{"destination":"{{{SoulseekPaths.DestinationOf("bob", Dir, "")}}}"}}""")
                    : new HttpResponseMessage(HttpStatusCode.NotFound),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            },
        };
        var downloader = Create(http);

        // Poll 1: 404 is deduplicated across both transfers of the same batch, falling back to manual layout.
        var first = Assert.Single(await downloader.GetItemsAsync(CancellationToken.None));
        Assert.Equal(SoulseekPaths.ManualItemRef("bob", Dir), first.ItemRef);
        Assert.Equal(1, http.Requests.Count(r => r.Path.EndsWith(unknownBatch.ToString())));

        // Poll 2: batch destination is now available; since 404 was not cached, slskd is queried again.
        destinationAvailable = true;
        var second = Assert.Single(await downloader.GetItemsAsync(CancellationToken.None));
        Assert.Equal(SoulseekPaths.ItemRef("bob", Dir), second.ItemRef);
        Assert.Equal(2, http.Requests.Count(r => r.Path.EndsWith(unknownBatch.ToString())));
    }
}
