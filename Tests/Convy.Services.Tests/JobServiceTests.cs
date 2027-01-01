using Convy.Services.Downloads;
using Microsoft.EntityFrameworkCore;
using Convy.Services.Jobs;
using Convy.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public sealed class JobServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeTime _time = new();
    private readonly FakeRules _rules = new()
    {
        Yaml =
            """
            rules:
              - name: movies
                condition: "Category == Movies"
                path: /data/media/movies
            """,
    };
    private readonly FakeFileSystem _fs = new();
    private readonly FakeDownloader _downloader = new();
    private readonly RecordingJobEvents _events = new();
    private readonly JobOptions _options = new();
    private readonly EfJobStore _store;
    private readonly JobService _service;

    public JobServiceTests()
    {
        _store = new EfJobStore(_db);
        _downloader.OnAdd = p => FakeDownloader.Item(((TorrentPayload)p).InfoHash, DownloadState.Queued, category: "Movies");
        _service = new JobService(
            new DownloaderResolver([_downloader]),
            _rules,
            _store,
            new JobTransitions(_store, _events),
            _fs,
            _fs,
            new StaticOptions<JobOptions>(_options),
            _time,
            NullLogger<JobService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static StartJobRequest Request(string? subpath = "Movie (2019)", long? size = 1000) => new()
    {
        Payload = new TorrentPayload("abc", "magnet:?xt=urn:btih:abc", null),
        Selection = FileSelection.All,
        Category = "movies",
        ClientCategory = "Movies",
        Subpath = subpath,
        Title = "Movie.2019.2160p",
        SizeBytes = size,
        FileCount = 1,
        ResultId = "r_1",
        SourceId = "prowlarr:12",
    };

    [Fact]
    public async Task StartAddsTheDownloadAndForecastsThePlacement()
    {
        var result = await _service.StartAsync(Request(), CancellationToken.None);

        var (payload, _, options) = Assert.Single(_downloader.Added);
        Assert.Equal("abc", ((TorrentPayload)payload).InfoHash);
        Assert.Equal("Movies", options.Category);

        Assert.Equal("j_1", result.Job.JobId);
        Assert.Equal(JobStatus.Queued, result.Job.Status);
        Assert.Equal("movies", result.Rule);
        Assert.Equal("/data/media/movies/Movie (2019)", FakeFileSystem.Norm(result.ExpectedPath!));

        var stored = await _store.GetAsync(result.Job.Id, CancellationToken.None);
        Assert.Equal("Movie (2019)", stored!.Subpath);
        Assert.Equal("movies", stored.Rule);

        var created = Assert.Single(_events.Changes);
        Assert.Null(created.PreviousStatus);
        Assert.Equal("movies", created.Job.Rule);                       // the first event is complete
        Assert.Equal(result.ExpectedPath, created.Job.TargetPath);
    }

    [Fact]
    public async Task InvalidSubpathIsRejectedBeforeDownloading()
    {
        var ex = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.StartAsync(Request("../etc"), CancellationToken.None));

        Assert.Contains("..", ex.Message);
        Assert.Empty(_downloader.Added);
    }

    [Fact]
    public async Task SubpathThroughSymlinkOutsideTheRulePathIsRejected()
    {
        _fs.Symlinks["/data/media/movies/Evil"] = "/etc";

        await Assert.ThrowsAsync<ConvyRequestException>(() => _service.StartAsync(Request("Evil"), CancellationToken.None));
        Assert.Empty(_downloader.Added);
    }

    [Fact]
    public async Task JobsAboveTheSizeLimitAreRejected()
    {
        _options.MaxSizeGb = 1;

        var ex = await Assert.ThrowsAsync<ConvyRequestException>(
            () => _service.StartAsync(Request(size: 2L * 1024 * 1024 * 1024), CancellationToken.None));

        Assert.Contains("limit", ex.Message);
        Assert.Empty(_downloader.Added);
    }

    [Fact]
    public async Task NotEnoughFreeSpaceIsRejected()
    {
        _fs.FreeSpace = 500;

        var ex = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.StartAsync(Request(), CancellationToken.None));

        Assert.Contains("free space", ex.Message);
        Assert.Empty(_downloader.Added);
    }

    [Fact]
    public async Task CancelStopsTheDownloadAndKeepsItsData()
    {
        var started = await _service.StartAsync(Request(), CancellationToken.None);

        var cancelled = await _service.CancelAsync(started.Job.JobId, CancellationToken.None);

        Assert.Equal(JobStatus.Cancelled, cancelled.Status);
        Assert.Equal("abc", Assert.Single(_downloader.Cancelled));
        Assert.Equal(JobStatus.Cancelled, _events.Changes[^1].Job.Status);
        Assert.Equal(JobStatus.Queued, _events.Changes[^1].PreviousStatus);

        var again = await Assert.ThrowsAsync<JobStateConflictException>(
            () => _service.CancelAsync(started.Job.JobId, CancellationToken.None));
        Assert.Contains("already cancelled", again.Message);
    }

    [Fact]
    public async Task SecondDownloadOfAnActiveItemIsRejected()
    {
        var first = await _service.StartAsync(Request(), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.StartAsync(Request(), CancellationToken.None));

        Assert.Contains(first.Job.JobId, ex.Message);
        Assert.Single(_downloader.Added);
    }

    [Fact]
    public async Task FinishedItemCanBeDownloadedAgain()
    {
        var first = await _service.StartAsync(Request(), CancellationToken.None);
        await _service.CancelAsync(first.Job.JobId, CancellationToken.None);

        var second = await _service.StartAsync(Request(), CancellationToken.None);

        Assert.NotEqual(first.Job.Id, second.Job.Id);
    }

    [Fact]
    public async Task CancelThatCannotStopTheDownloadKeepsTheJobActive()
    {
        var started = await _service.StartAsync(Request(), CancellationToken.None);
        _downloader.CancelFailure = new HttpRequestException("qBittorrent is down");

        await Assert.ThrowsAsync<HttpRequestException>(() => _service.CancelAsync(started.Job.JobId, CancellationToken.None));

        Assert.Equal(JobStatus.Queued, (await _store.GetAsync(started.Job.Id, CancellationToken.None))!.Status);
        Assert.DoesNotContain(_events.Changes, c => c.Job.Status == JobStatus.Cancelled);
    }

    [Theory]
    [InlineData("j_99", "does not exist")]
    [InlineData("42", "not a job id")]
    public async Task CancelUnknownJobExplainsWhy(string jobId, string reason)
    {
        var ex = await Assert.ThrowsAnyAsync<ConvyRequestException>(() => _service.CancelAsync(jobId, CancellationToken.None));
        Assert.Contains(reason, ex.Message);
    }

    [Fact]
    public async Task ListShowsTheLiveStateFromTheDownloader()
    {
        var started = await _service.StartAsync(Request(), CancellationToken.None);
        _downloader.Items["abc"] = FakeDownloader.Item("abc", DownloadState.Downloading, size: 1000, downloaded: 250)
            with { DownloadSpeed = 4096 };

        var view = Assert.Single(await _service.ListAsync(null, null, CancellationToken.None));

        Assert.Equal(started.Job.Id, view.Job.Id);
        Assert.Equal(JobStatus.Downloading, view.Status);
        Assert.Equal(0.25, view.Progress);
        Assert.Equal(4096, view.SpeedBytesPerSecond);

        Assert.Single(await _service.ListAsync(JobStatus.Downloading, null, CancellationToken.None));
        Assert.Empty(await _service.ListAsync(JobStatus.Queued, null, CancellationToken.None));
    }

    [Fact]
    public async Task ListKeepsTheStoredStatusWhenTheDownloaderIsUnreachable()
    {
        await _service.StartAsync(Request(), CancellationToken.None);
        _downloader.Unreachable = true;

        var view = Assert.Single(await _service.ListAsync(null, null, CancellationToken.None));

        Assert.Equal(JobStatus.Queued, view.Status);
        Assert.Contains("unreachable", view.Error);
    }

    [Fact]
    public async Task ListAsksAnUnreachableDownloaderOnlyOnce()
    {
        await _service.StartAsync(Request(), CancellationToken.None);
        var second = Request() with { Payload = new TorrentPayload("def", "magnet:?xt=urn:btih:def", null) };
        await _service.StartAsync(second, CancellationToken.None);
        _downloader.Unreachable = true;
        var reads = _downloader.ItemReads;

        var views = await _service.ListAsync(null, null, CancellationToken.None);

        Assert.Equal(2, views.Count);
        Assert.All(views, v => Assert.Contains("unreachable", v.Error));
        Assert.Equal(reads + 1, _downloader.ItemReads);
    }

    private static StartJobRequest Release(string hash, string title, string? subpath = null, long? size = 1000) =>
        Request(subpath, size) with { Payload = new TorrentPayload(hash, $"magnet:?xt=urn:btih:{hash}", null), Title = title };

    [Fact]
    public async Task SeveralReleasesMakeOneJobAnnouncedOnce()
    {
        var result = await _service.StartAsync(
            [Release("abc", "Movie One", "Movie One (2019)"), Release("def", "Movie Two", "Movie Two (2020)")],
            CancellationToken.None);

        Assert.Equal("j_1", result.Job.JobId);
        Assert.Equal(2, result.Job.Releases.Count);
        Assert.All(result.Job.Releases, r => Assert.Equal(result.Job.Id, r.GroupId));
        Assert.All(result.Job.Releases, r => Assert.Equal("j_1", r.JobId));
        Assert.Equal("Movie One (+1 more)", result.Job.Title);
        Assert.Equal("/data/media/movies", FakeFileSystem.Norm(result.ExpectedPath!));
        Assert.Equal("movies", result.Rule);
        Assert.Empty(result.Failed);
        Assert.Equal(["abc", "def"], _downloader.Added.Select(a => ((TorrentPayload)a.Payload).InfoHash));

        var created = Assert.Single(_events.Changes);
        Assert.Null(created.PreviousStatus);
        Assert.Equal(2, created.Job.Releases.Count);
    }

    [Fact]
    public async Task AProblemWithAnyReleaseRejectsTheWholeRequestBeforeAdding()
    {
        var invalid = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.StartAsync(
            [Release("abc", "Movie One"), Release("def", "Movie Two", "../evil")], CancellationToken.None));
        Assert.StartsWith("'Movie Two': ", invalid.Message);

        var twin = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.StartAsync(
            [Release("abc", "Movie One"), Release("abc", "Movie One again")], CancellationToken.None));
        Assert.Contains("same download as 'Movie One'", twin.Message);

        _options.MaxSizeGb = 1.5;
        var tooBig = await Assert.ThrowsAsync<ConvyRequestException>(() => _service.StartAsync(
            [Release("abc", "One", size: 1L << 30), Release("def", "Two", size: 1L << 30)], CancellationToken.None));
        Assert.Contains("above the 1.5 GiB limit per job", tooBig.Message);

        Assert.Empty(_downloader.Added);
        Assert.Empty(_events.Changes);
    }

    [Fact]
    public async Task AReleaseTheDownloaderRefusesIsReportedAndTheJobKeepsTheOthers()
    {
        _downloader.OnAdd = p => ((TorrentPayload)p).InfoHash == "def"
            ? throw new InvalidOperationException("refused")
            : FakeDownloader.Item(((TorrentPayload)p).InfoHash, DownloadState.Queued, category: "Movies");

        var result = await _service.StartAsync([Release("abc", "One"), Release("def", "Two")], CancellationToken.None);

        Assert.Equal("abc", Assert.Single(result.Job.Releases).ItemRef);
        var failed = Assert.Single(result.Failed);
        Assert.Equal(("Two", "refused"), (failed.Request.Title, failed.Error));

        _downloader.OnAdd = _ => throw new InvalidOperationException("refused");
        var none = await Assert.ThrowsAsync<ConvyRequestException>(
            () => _service.StartAsync([Release("ghi", "Three"), Release("jkl", "Four")], CancellationToken.None));
        Assert.Contains("No release could be added", none.Message);
    }

    [Fact]
    public async Task SingleReleaseDownloaderFailureThrowsConvyRequestExceptionWithMessage()
    {
        _downloader.OnAdd = _ => throw new InvalidOperationException("qBittorrent rejected torrent");

        var ex = await Assert.ThrowsAsync<ConvyRequestException>(
            () => _service.StartAsync(Request(), CancellationToken.None));

        Assert.Equal(ConvyErrorCode.DownloaderError, ex.Code);
        Assert.Contains("qBittorrent rejected torrent", ex.Message);
        Assert.Empty(_events.Changes);
    }

    [Fact]
    public async Task CancelStopsEveryUnfinishedReleaseWithOneEvent()
    {
        var started = await _service.StartAsync([Release("abc", "One"), Release("def", "Two")], CancellationToken.None);
        _events.Changes.Clear();

        var cancelled = await _service.CancelAsync(started.Job.JobId, CancellationToken.None);

        Assert.Equal(JobStatus.Cancelled, cancelled.Status);
        Assert.All(cancelled.Releases, r => Assert.Equal(JobStatus.Cancelled, r.Status));
        Assert.Equal(["abc", "def"], _downloader.Cancelled);
        var change = Assert.Single(_events.Changes);
        Assert.Equal((JobStatus.Cancelled, JobStatus.Queued), (change.Job.Status, change.PreviousStatus));
    }

    [Fact]
    public async Task ListCombinesTheLiveStateOfTheReleases()
    {
        await _service.StartAsync([Release("abc", "One"), Release("def", "Two")], CancellationToken.None);
        _downloader.Items["abc"] = FakeDownloader.Item("abc", DownloadState.Downloading, size: 1000, downloaded: 1000)
            with { DownloadSpeed = 0 };
        _downloader.Items["def"] = FakeDownloader.Item("def", DownloadState.Downloading, size: 3000, downloaded: 1000)
            with { DownloadSpeed = 512 };

        var view = Assert.Single(await _service.ListAsync(null, null, CancellationToken.None));

        Assert.Equal(JobStatus.Downloading, view.Status);
        Assert.Equal(0.5, view.Progress);
        Assert.Equal(2000, view.DownloadedBytes);
        Assert.Equal(512, view.SpeedBytesPerSecond);
        Assert.Equal(["One", "Two"], view.Releases.Select(r => r.Release.Title));
        Assert.Single(await _service.ListAsync(JobStatus.Downloading, null, CancellationToken.None));
        Assert.Equal(1, (await _store.CountByStatusAsync(CancellationToken.None))[JobStatus.Queued]);
    }

    [Fact]
    public async Task GetReturnsLiveSingleJobAndNullForUnknown()
    {
        var started = await _service.StartAsync(Request(), CancellationToken.None);
        _downloader.Items["abc"] = FakeDownloader.Item("abc", DownloadState.Downloading, size: 1000, downloaded: 500)
            with { DownloadSpeed = 2048 };

        var view = await _service.GetAsync(started.Job.JobId, CancellationToken.None);

        Assert.NotNull(view);
        Assert.Equal(started.Job.JobId, view.Job.JobId);
        Assert.Equal(JobStatus.Downloading, view.Status);
        Assert.Equal(0.5, view.Progress);
        Assert.Null(await _service.GetAsync("j_999", CancellationToken.None));
        Assert.Null(await _service.GetAsync("not_an_id", CancellationToken.None));
    }

    [Fact]
    public async Task PerCallDownloaderTimeoutMarksHungProviderUnreachableWithoutBlockingHealthyProvider()
    {
        _options.DownloaderQueryTimeoutSeconds = 0.15;
        var hung = new HangingDownloader(DownloadProviders.Slskd, Protocol.Soulseek);
        var service = new JobService(
            new DownloaderResolver([_downloader, hung]),
            _rules,
            _store,
            new JobTransitions(_store, _events),
            _fs,
            _fs,
            new StaticOptions<JobOptions>(_options),
            _time,
            NullLogger<JobService>.Instance);

        var healthyJob = await service.StartAsync(Request(), CancellationToken.None);
        _downloader.Items["abc"] = FakeDownloader.Item("abc", DownloadState.Downloading, size: 1000, downloaded: 300);

        var slskdReq1 = Request() with { Payload = new SoulseekPayload("alice", "album1", [new("a.mp3", 100)]), Title = "Album 1" };
        var slskdReq2 = Request() with { Payload = new SoulseekPayload("bob", "album2", [new("b.mp3", 100)]), Title = "Album 2" };
        var hungJob1 = await service.StartAsync(slskdReq1, CancellationToken.None);
        var hungJob2 = await service.StartAsync(slskdReq2, CancellationToken.None);

        hung.HangOnGetItem = true;
        var views = await service.ListAsync(null, null, CancellationToken.None);

        Assert.Equal(3, views.Count);
        var healthyView = views.Single(v => v.Job.JobId == healthyJob.Job.JobId);
        Assert.Equal(JobStatus.Downloading, healthyView.Status);
        Assert.Null(healthyView.Error);

        var hungView1 = views.Single(v => v.Job.JobId == hungJob1.Job.JobId);
        var hungView2 = views.Single(v => v.Job.JobId == hungJob2.Job.JobId);
        Assert.Equal(JobStatus.Queued, hungView1.Status);
        Assert.Contains("unreachable", hungView1.Error);
        Assert.Contains("timed out", hungView1.Error);
        Assert.Equal(hungView1.Error, hungView2.Error);
        Assert.Equal(1, hung.GetItemCallsAfterHang);
    }

    [Fact]
    public async Task CallerCancellationPropagatesFromGetAsync()
    {
        _options.DownloaderQueryTimeoutSeconds = 30;
        var hung = new HangingDownloader(DownloadProviders.Slskd, Protocol.Soulseek);
        var service = new JobService(
            new DownloaderResolver([_downloader, hung]),
            _rules,
            _store,
            new JobTransitions(_store, _events),
            _fs,
            _fs,
            new StaticOptions<JobOptions>(_options),
            _time,
            NullLogger<JobService>.Instance);

        var slskdReq = Request() with { Payload = new SoulseekPayload("alice", "album1", [new("a.mp3", 100)]), Title = "Album 1" };
        var started = await service.StartAsync(slskdReq, CancellationToken.None);

        hung.HangOnGetItem = true;
        using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetAsync(started.Job.JobId, callerCts.Token));
    }

    [Fact]
    public async Task MetadataPersistsAndDrivesForecastRule()
    {
        _rules.Yaml = """
            rules:
              - name: curated
                condition: "SourceId == \"e-hentai\" && Language == \"en\" && Rating >= 4.5 && Meta.scanGroup.StartsWith(\"Team\")"
                path: /data/media/curated
              - name: movies
                condition: "Category == Movies"
                path: /data/media/movies
            """;

        var metadata = new Dictionary<string, string>
        {
            ["language"] = "en",
            ["rating"] = "4.8",
            ["scanGroup"] = "Team Alpha",
        };

        var started = await _service.StartAsync(
            Request() with { SourceId = "e-hentai", Metadata = metadata },
            CancellationToken.None);

        Assert.Equal("curated", started.Rule);
        Assert.Equal(Path.Combine("/data/media/curated", "Movie (2019)"), started.ExpectedPath);

        var reloaded = await _store.GetAsync(started.Job.Releases[0].Id, CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.NotNull(reloaded!.Metadata);
        Assert.Equal("en", reloaded.Metadata!["language"]);
        Assert.Equal("4.8", reloaded.Metadata["rating"]);
        Assert.Equal("Team Alpha", reloaded.Metadata["scanGroup"]);
    }

    [Fact]
    public async Task ClaimTransitionsHandedOffToProcessingAndRejectsSecondClaim()
    {
        var job = await SeedPostProcessingJobAsync(JobStatus.HandedOff, destination: "/data/media/music");

        var claimed = await _service.ClaimProcessingAsync(job.JobId, force: false, CancellationToken.None);
        Assert.Equal(JobStatus.Processing, claimed.Status);
        Assert.Equal(JobStatus.Processing, _events.Changes[^1].Job.Status);
        Assert.Equal(JobStatus.HandedOff, _events.Changes[^1].PreviousStatus);

        await Assert.ThrowsAsync<JobStateConflictException>(() =>
            _service.ClaimProcessingAsync(job.JobId, force: false, CancellationToken.None));

        var forced = await _service.ClaimProcessingAsync(job.JobId, force: true, CancellationToken.None);
        Assert.Equal(JobStatus.Processing, forced.Status);
    }

    [Fact]
    public async Task ClaimAllowsReclaimingProcessingFailedJob()
    {
        var job = await SeedPostProcessingJobAsync(JobStatus.ProcessingFailed, destination: "/data/media/music", error: "beets crashed");

        var claimed = await _service.ClaimProcessingAsync(job.JobId, force: false, CancellationToken.None);
        Assert.Equal(JobStatus.Processing, claimed.Status);
        Assert.Null(claimed.Error);
    }

    [Fact]
    public async Task ConcurrentClaimAllowsOnlyOneWinner()
    {
        // Use a real file-backed SQLite database so each DbContext opens its own connection
        // (sharing a single in-memory SqliteConnection across concurrent DbContexts is not thread-safe).
        var dbPath = Path.Combine(Path.GetTempPath(), $"convy-concurrent-claim-{Guid.NewGuid():N}.db");
        try
        {
            var connString = $"Data Source={dbPath}";
            var dbFactory = new FileSqliteDbFactory(connString);
            await using (var init = dbFactory.CreateDbContext())
            {
                await init.Database.EnsureCreatedAsync();
            }

            var store = new EfJobStore(dbFactory);
            var service = new JobService(
                new DownloaderResolver([_downloader]),
                _rules,
                store,
                new JobTransitions(store, _events),
                _fs,
                _fs,
                new StaticOptions<JobOptions>(_options),
                _time,
                NullLogger<JobService>.Instance);

            var now = _time.Now;
            var created = await store.CreateAsync(new JobRecord
            {
                Id = 0,
                Provider = DownloadProviders.QBittorrent,
                ItemRef = Guid.NewGuid().ToString("N"),
                Category = "music",
                Title = "Concurrent Album",
                Status = JobStatus.HandedOff,
                Rule = "music",
                Instruction = "Tag with beets.",
                TargetPath = "/data/processing/j_1",
                Destination = "/data/media/music",
                LastProgressAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            }, CancellationToken.None);

            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 4)
                .Select(_ => Task.Run(async () =>
                {
                    await barrier.Task;
                    try
                    {
                        await service.ClaimProcessingAsync(created.JobId, force: false, CancellationToken.None);
                        return true;
                    }
                    catch (JobStateConflictException)
                    {
                        return false;
                    }
                }))
                .ToArray();

            barrier.SetResult();
            var results = await Task.WhenAll(tasks);
            Assert.Equal(1, results.Count(r => r));
            Assert.Equal(3, results.Count(r => !r));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task CompleteDefaultsCleanupBasedOnDestinationOrPathAndAllowsPathOverride()
    {
        _options.ProcessingPath = "/data/processing";

        // With destination set: cleanup defaults to true, TargetPath becomes Destination.
        var withDest = await SeedPostProcessingJobAsync(JobStatus.Processing, destination: "/data/media/music/Album");
        _fs.Directories.Add($"/data/processing/{withDest.JobId}");
        var res1 = await _service.CompleteProcessingAsync(withDest.JobId, cleanup: null, path: null, CancellationToken.None);
        Assert.Equal(JobStatus.Completed, res1.Job.Status);
        Assert.Equal("/data/media/music/Album", res1.Job.TargetPath);
        Assert.True(res1.CleanedUp);
        Assert.Contains($"/data/processing/{withDest.JobId}", _fs.DeletedDirectories);

        // Without destination and without path: cleanup defaults to false.
        var withoutDest = await SeedPostProcessingJobAsync(JobStatus.HandedOff, destination: null);
        _fs.Directories.Add($"/data/processing/{withoutDest.JobId}");
        var res2 = await _service.CompleteProcessingAsync(withoutDest.JobId, cleanup: null, path: null, CancellationToken.None);
        Assert.Equal(JobStatus.Completed, res2.Job.Status);
        Assert.False(res2.CleanedUp);
        Assert.DoesNotContain($"/data/processing/{withoutDest.JobId}", _fs.DeletedDirectories);

        // Without destination, with explicit path override: cleanup defaults to true and TargetPath becomes path.
        var withPath = await SeedPostProcessingJobAsync(JobStatus.Processing, destination: null);
        _fs.Directories.Add($"/data/processing/{withPath.JobId}");
        var res3 = await _service.CompleteProcessingAsync(withPath.JobId, cleanup: null, path: "/data/media/custom", CancellationToken.None);
        Assert.Equal("/data/media/custom", res3.Job.TargetPath);
        Assert.True(res3.CleanedUp);
        Assert.Contains($"/data/processing/{withPath.JobId}", _fs.DeletedDirectories);
    }

    [Fact]
    public async Task CleanupRefusesSymlinkEscapeAndDoesNotFailCompleteOnDeleteError()
    {
        _options.ProcessingPath = "/data/processing";

        var escaped = await SeedPostProcessingJobAsync(JobStatus.Processing, destination: "/data/media/music");
        _fs.Directories.Add($"/data/processing/{escaped.JobId}");
        _fs.Symlinks[$"/data/processing/{escaped.JobId}"] = "/data/downloads";
        var res1 = await _service.CompleteProcessingAsync(escaped.JobId, cleanup: true, path: null, CancellationToken.None);
        Assert.Equal(JobStatus.Completed, res1.Job.Status);
        Assert.False(res1.CleanedUp);
        Assert.Empty(_fs.DeletedDirectories);

        // Delete exception after DB commit still completes the job and returns cleaned_up = false.
        var failing = await SeedPostProcessingJobAsync(JobStatus.Processing, destination: "/data/media/music");
        _fs.Directories.Add($"/data/processing/{failing.JobId}");
        _fs.DeleteFailure = new IOException("permission denied");
        var res2 = await _service.CompleteProcessingAsync(failing.JobId, cleanup: true, path: null, CancellationToken.None);
        Assert.Equal(JobStatus.Completed, res2.Job.Status);
        Assert.False(res2.CleanedUp);
    }

    [Fact]
    public async Task FailRequiresErrorAndDefaultsCleanupToFalse()
    {
        _options.ProcessingPath = "/data/processing";
        var job = await SeedPostProcessingJobAsync(JobStatus.Processing, destination: "/data/media/music");
        _fs.Directories.Add($"/data/processing/{job.JobId}");

        await Assert.ThrowsAsync<ConvyRequestException>(() =>
            _service.FailProcessingAsync(job.JobId, "   ", cleanup: false, CancellationToken.None));

        var failed = await _service.FailProcessingAsync(job.JobId, "ffmpeg failed", cleanup: false, CancellationToken.None);
        Assert.Equal(JobStatus.ProcessingFailed, failed.Job.Status);
        Assert.Equal("ffmpeg failed", failed.Job.Error);
        Assert.False(failed.CleanedUp);
        Assert.Empty(_fs.DeletedDirectories);
    }

    [Fact]
    public async Task CancelOnHandedOffOrProcessingCleansStagingWithoutCancellingDownloader()
    {
        _options.ProcessingPath = "/data/processing";
        var job = await SeedPostProcessingJobAsync(JobStatus.HandedOff, destination: "/data/media/music");
        _fs.Directories.Add($"/data/processing/{job.JobId}");

        var outcome = await _service.CancelWithOutcomeAsync(job.JobId, CancellationToken.None);

        Assert.Equal(JobStatus.Cancelled, outcome.Job.Status);
        Assert.True(outcome.WasPostProcessing);
        Assert.True(outcome.CleanedUp);
        Assert.Empty(_downloader.Cancelled);
        Assert.Contains($"/data/processing/{job.JobId}", _fs.DeletedDirectories);
    }

    [Fact]
    public async Task ViewIgnoresMissingDownloadOnceInPostProcessing()
    {
        var job = await SeedPostProcessingJobAsync(JobStatus.HandedOff, destination: "/data/media/music");
        // Downloader does not have this item anymore (removed after handoff).
        _downloader.Items.Clear();

        var view = await _service.GetAsync(job.JobId, CancellationToken.None);
        Assert.NotNull(view);
        Assert.Equal(JobStatus.HandedOff, view.Status);
        Assert.Equal(1.0, view.Progress);
        Assert.Equal(0, _downloader.ItemReads);
    }

    [Fact]
    public async Task MixedMultiReleasePostProcessingLeavesCompletedReleaseUntouched()
    {
        var now = _time.Now;
        var created = await _store.CreateGroupAsync(
        [
            new JobRecord
            {
                Id = 0,
                Provider = DownloadProviders.QBittorrent,
                ItemRef = "mix-1",
                Category = "music",
                Title = "Album 1",
                Status = JobStatus.HandedOff,
                RuleInstruction = "Tag with beets.",
                TargetPath = "/data/processing/j_1/1",
                Destination = "/data/media/music/Album 1",
                LastProgressAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            },
            new JobRecord
            {
                Id = 0,
                Provider = DownloadProviders.QBittorrent,
                ItemRef = "mix-2",
                Category = "movies",
                Title = "Movie 2",
                Status = JobStatus.Completed,
                TargetPath = "/data/media/movies/Movie 2",
                LastProgressAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                CompletedAt = now,
            },
        ], CancellationToken.None);

        var jobId = created[0].JobId;
        var claimed = await _service.ClaimProcessingAsync(jobId, force: false, CancellationToken.None);
        Assert.Equal(JobStatus.Processing, claimed.Status);
        Assert.Equal(JobStatus.Processing, claimed.Releases[0].Status);
        Assert.Equal(JobStatus.Completed, claimed.Releases[1].Status);
        Assert.Equal("/data/media/movies/Movie 2", claimed.Releases[1].TargetPath);

        var completed = await _service.CompleteProcessingAsync(jobId, cleanup: false, path: null, CancellationToken.None);
        Assert.Equal(JobStatus.Completed, completed.Job.Status);
        Assert.Equal("/data/media/music/Album 1", completed.Job.Releases[0].TargetPath);
        Assert.Equal("/data/media/movies/Movie 2", completed.Job.Releases[1].TargetPath);
    }

    private async Task<JobRecord> SeedPostProcessingJobAsync(JobStatus status, string? destination, string? error = null)
    {
        var now = _time.Now;
        var created = await _store.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.QBittorrent,
            ItemRef = Guid.NewGuid().ToString("N"),
            Category = "music",
            Title = "Test Album",
            Status = status,
            Rule = "music",
            Instruction = "Tag with beets.",
            TargetPath = "/data/processing/placeholder",
            Destination = destination,
            Error = error,
            LastProgressAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = status.IsTerminal() ? now : null,
        }, CancellationToken.None);

        var withPath = created with { TargetPath = $"/data/processing/{created.JobId}" };
        Assert.True(await _store.TryUpdateAsync(withPath, status, CancellationToken.None));
        return withPath;
    }

    private sealed class FileSqliteDbFactory(string connectionString) : IDbContextFactory<Convy.Data.Context.ConvyDbContext>
    {
        private readonly DbContextOptions<Convy.Data.Context.ConvyDbContext> _options =
            new DbContextOptionsBuilder<Convy.Data.Context.ConvyDbContext>()
                .UseSqlite(connectionString)
                .AddInterceptors(new Convy.Data.Context.SqlitePragmaConnectionInterceptor())
                .Options;

        public Convy.Data.Context.ConvyDbContext CreateDbContext() => new(_options);
    }

    private sealed class HangingDownloader(string provider, Protocol protocol) : IDownloader
    {
        private int _callsAfterHang;
        public bool HangOnGetItem { get; set; }
        public int GetItemCallsAfterHang => Volatile.Read(ref _callsAfterHang);
        public string Provider => provider;
        public Protocol Protocol => protocol;

        public string GetItemRef(DownloadPayload payload) =>
            payload is SoulseekPayload s ? $"{s.Username}/{s.Directory}" : "ref";

        public Task<IReadOnlyList<DownloadItem>> GetItemsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DownloadItem>>([]);

        public async Task<DownloadItem?> GetItemAsync(string itemRef, CancellationToken ct)
        {
            if (HangOnGetItem)
            {
                Interlocked.Increment(ref _callsAfterHang);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            return FakeDownloader.Item(itemRef, DownloadState.Queued);
        }

        public Task<string> AddAsync(DownloadPayload payload, FileSelection selection, AddOptions options, CancellationToken ct) =>
            Task.FromResult(GetItemRef(payload));

        public Task CancelAsync(string itemRef, CancellationToken ct) => Task.CompletedTask;

        public Task<string?> GetDownloadDirectoryAsync(AddOptions options, CancellationToken ct) =>
            Task.FromResult<string?>("/data/downloads");

        public Task<IReadOnlyList<string>> GetDownloadDirectoriesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["/data/downloads"]);
    }
}
