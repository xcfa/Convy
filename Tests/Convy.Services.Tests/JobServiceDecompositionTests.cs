using Convy.Services.Downloads;
using Convy.Services.Jobs;
using Convy.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public sealed class JobServiceDecompositionTests : IDisposable
{
    private const string RulesYaml =
        """
        rules:
          - name: movies
            condition: "Category == Movies"
            path: /data/media/movies
          - name: music
            condition: "Category == Music"
            path: /data/media/music
            instruction: "Tag tracks with beets."
        """;

    private readonly TestDb _db = new();
    private readonly FakeTime _time = new();
    private readonly FakeRules _rules = new() { Yaml = RulesYaml };
    private readonly FakeFileSystem _fs = new();
    private readonly FakeDownloader _downloader = new();
    private readonly RecordingJobEvents _events = new();
    private readonly JobOptions _options = new() { ProcessingPath = "/data/processing" };
    private readonly EfJobStore _store;
    private readonly JobQueryService _queries;
    private readonly JobPreflightService _preflight;
    private readonly JobCommandService _commands;
    private readonly JobService _facade;

    public JobServiceDecompositionTests()
    {
        _store = new EfJobStore(_db);
        _downloader.OnAdd = p => FakeDownloader.Item(((TorrentPayload)p).InfoHash, DownloadState.Queued, category: "Movies");

        var resolver = new DownloaderResolver([_downloader]);
        var options = new StaticOptions<JobOptions>(_options);
        var transitions = new JobTransitions(_store, _events);

        _queries = new JobQueryService(resolver, _store, options, _time, NullLogger<JobQueryService>.Instance);
        _preflight = new JobPreflightService(resolver, _store, _fs, options, NullLogger<JobPreflightService>.Instance);
        _commands = new JobCommandService(
            resolver, _rules, _store, transitions, _preflight, _fs, _fs, options, _time,
            NullLogger<JobCommandService>.Instance);
        _facade = new JobService(_queries, _commands);
    }

    public void Dispose() => _db.Dispose();

    private static StartJobRequest Request(
        string hash = "abc",
        string? category = "Movies",
        string? subpath = "Movie (2026)",
        long? size = 1024,
        string? instruction = null) => new()
    {
        Payload = new TorrentPayload(hash, $"magnet:?xt=urn:btih:{hash}", null),
        Selection = FileSelection.All,
        Category = category?.ToLowerInvariant() ?? "movies",
        ClientCategory = category,
        Subpath = subpath,
        Title = $"Release-{hash}",
        SizeBytes = size,
        FileCount = 1,
        SourceId = "prowlarr:1",
        Instruction = instruction,
    };

    [Fact]
    public async Task PreflightRejectsInvalidSubpathAndDuplicateWithinBatch()
    {
        var rules = _rules.GetCurrent();

        var invalid = await Assert.ThrowsAsync<ConvyRequestException>(() =>
            _preflight.PrepareAllAsync([Request(subpath: "../escape")], rules, CancellationToken.None));
        Assert.Equal(ConvyErrorCode.InvalidSubpath, invalid.Code);

        var dup = await Assert.ThrowsAsync<ConvyRequestException>(() =>
            _preflight.PrepareAllAsync([Request(hash: "same"), Request(hash: "same")], rules, CancellationToken.None));
        Assert.Equal(ConvyErrorCode.DuplicateJob, dup.Code);
    }

    [Fact]
    public async Task PreflightRejectsOversizedJobAndInsufficientFreeSpace()
    {
        _options.MaxSizeGb = 1;
        var rules = _rules.GetCurrent();

        var tooBig = await Assert.ThrowsAsync<ConvyRequestException>(() =>
            _preflight.PrepareAllAsync([Request(size: 2L * 1024 * 1024 * 1024)], rules, CancellationToken.None));
        Assert.Equal(ConvyErrorCode.SizeLimitExceeded, tooBig.Code);

        _options.MaxSizeGb = 100;
        _options.MinFreeSpaceGb = 5;
        _fs.FreeSpace = 6L * 1024 * 1024 * 1024;

        var noSpace = await Assert.ThrowsAsync<ConvyRequestException>(() =>
            _preflight.PrepareAllAsync([Request(size: 2L * 1024 * 1024 * 1024)], rules, CancellationToken.None));
        Assert.Equal(ConvyErrorCode.InsufficientSpace, noSpace.Code);
    }

    [Fact]
    public async Task PreflightForecastPlacementCombinesRuleAndRequestInstructions()
    {
        var rules = _rules.GetCurrent();
        var prepared = await _preflight.PrepareAllAsync(
            [Request(hash: "m1", category: "Music", subpath: "Artist/Album", instruction: "Normalize volume.")],
            rules,
            CancellationToken.None);

        var liveItem = FakeDownloader.Item("m1", DownloadState.Queued, savePath: "/data/downloads", category: "Music");
        var forecast = _preflight.ForecastPlacement(prepared[0], liveItem, rules);

        Assert.Equal("music", forecast.RuleName);
        Assert.Equal(Path.Combine("/data/media/music", "Artist/Album"), forecast.ExpectedPath);
        Assert.Equal(Path.Combine("/data/media/music", "Artist/Album"), forecast.Destination);
        Assert.Equal("Tag tracks with beets.", forecast.RuleInstruction);
        Assert.Contains("Tag tracks with beets.", forecast.CombinedInstruction);
        Assert.Contains("Normalize volume.", forecast.CombinedInstruction);
    }

    [Fact]
    public void PreflightBasicPropertiesIncludesMetadataAndSourceId()
    {
        var request = Request(hash: "p1", category: "Movies", size: 500) with
        {
            Metadata = new Dictionary<string, string> { ["language"] = "en" },
        };

        var props = JobPreflightService.BasicProperties(DownloadProviders.QBittorrent, request);

        Assert.Equal(DownloadProviders.QBittorrent, props["Provider"]);
        Assert.Equal("Release-p1", props["Name"]);
        Assert.Equal("Movies", props["Category"]);
        Assert.Equal(500d, props["Size"]);
        Assert.Equal("prowlarr:1", props["SourceId"]);
        Assert.Equal("en", props["Language"]);
    }

    [Fact]
    public async Task QueryServiceReturnsLiveProgressAndSkipsDownloaderForPostProcessing()
    {
        var started = await _commands.StartAsync(Request(hash: "live1"), CancellationToken.None);
        _downloader.Items["live1"] = FakeDownloader.Item(
            "live1", DownloadState.Downloading, size: 1000, downloaded: 400);

        var liveView = await _queries.GetAsync(started.Job.JobId, CancellationToken.None);
        Assert.NotNull(liveView);
        Assert.Equal(JobStatus.Downloading, liveView!.Status);
        Assert.Equal(0.4, liveView.Progress);

        // Seed a HandedOff release: QueryService must not query the downloader for it.
        var handedOff = await _store.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.QBittorrent,
            ItemRef = "pp1",
            Category = "music",
            Title = "Handed Off Album",
            Status = JobStatus.HandedOff,
            TargetPath = "/data/processing/j_2",
            Destination = "/data/media/music",
            LastProgressAt = _time.Now,
            CreatedAt = _time.Now,
            UpdatedAt = _time.Now,
        }, CancellationToken.None);

        var readsBefore = _downloader.ItemReads;
        var ppView = await _queries.GetAsync(handedOff.JobId, CancellationToken.None);
        Assert.NotNull(ppView);
        Assert.Equal(JobStatus.HandedOff, ppView!.Status);
        Assert.Equal(1.0, ppView.Progress);
        Assert.Equal(readsBefore, _downloader.ItemReads);

        // ListAsync filters by live status.
        var downloadingOnly = await _queries.ListAsync(JobStatus.Downloading, limit: 10, CancellationToken.None);
        Assert.Single(downloadingOnly);
        Assert.Equal(started.Job.JobId, downloadingOnly[0].Job.JobId);
    }

    [Fact]
    public async Task CommandServiceOrchestratesStartCancelAndPostProcessing()
    {
        var started = await _commands.StartAsync(Request(hash: "cmd1"), CancellationToken.None);
        Assert.Equal(JobStatus.Queued, started.Job.Status);

        var cancelled = await _commands.CancelWithOutcomeAsync(started.Job.JobId, CancellationToken.None);
        Assert.Equal(JobStatus.Cancelled, cancelled.Job.Status);
        Assert.False(cancelled.WasPostProcessing);
        Assert.Contains("cmd1", _downloader.Cancelled);

        // Post-processing lifecycle via CommandService: HandedOff -> Processing -> Completed + cleanup.
        var ppJob = await _store.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.QBittorrent,
            ItemRef = "cmd-pp",
            Category = "music",
            Title = "PP Album",
            Status = JobStatus.HandedOff,
            TargetPath = "/data/processing/j_2",
            Destination = "/data/media/music",
            LastProgressAt = _time.Now,
            CreatedAt = _time.Now,
            UpdatedAt = _time.Now,
        }, CancellationToken.None);
        _fs.Directories.Add($"/data/processing/{ppJob.JobId}");

        var claimed = await _commands.ClaimProcessingAsync(ppJob.JobId, force: false, CancellationToken.None);
        Assert.Equal(JobStatus.Processing, claimed.Status);

        var completed = await _commands.CompleteProcessingAsync(ppJob.JobId, cleanup: null, path: null, CancellationToken.None);
        Assert.Equal(JobStatus.Completed, completed.Job.Status);
        Assert.True(completed.CleanedUp);
        Assert.Contains($"/data/processing/{ppJob.JobId}", _fs.DeletedDirectories);
    }

    [Fact]
    public async Task JobServiceFacadeDelegatesToQueryAndCommandServices()
    {
        var started = await _facade.StartAsync(Request(hash: "fac1"), CancellationToken.None);
        var fetched = await _facade.GetAsync(started.Job.JobId, CancellationToken.None);
        Assert.NotNull(fetched);
        Assert.Equal(started.Job.JobId, fetched!.Job.JobId);

        var listed = await _facade.ListAsync(null, 10, CancellationToken.None);
        Assert.Contains(listed, v => v.Job.JobId == started.Job.JobId);

        var cancelled = await _facade.CancelAsync(started.Job.JobId, CancellationToken.None);
        Assert.Equal(JobStatus.Cancelled, cancelled.Status);
    }
}
