using Convy.Services.Downloads;
using Convy.Services.Jobs;
using Convy.Services.Linking;
using Convy.Services.Storage;
using Convy.Services.Sync;
using Convy.Services.Tracking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public sealed class SyncCycleServiceTests : IDisposable
{
    private const string Rules =
        """
        rules:
          - name: movies
            condition: "Category == Movies"
            path: /data/media/movies
        """;

    private readonly TestDb _db = new();
    private readonly FakeTime _time = new();
    private readonly FakeRules _rules = new() { Yaml = Rules };
    private readonly FakeFileSystem _fs = new();
    private readonly FakeDownloader _downloader = new();
    private readonly RecordingWebhooks _webhooks = new();
    private readonly RecordingJobEvents _events = new();
    private readonly StorageLayoutStatus _storage = new();
    private readonly SyncStatusTracker _syncStatus = new();
    private readonly EfJobStore _jobs;
    private readonly JobOptions _jobOptions = new() { MaxPlacementAttempts = 3 };
    private readonly SyncCycleService _cycle;

    public SyncCycleServiceTests()
    {
        _jobs = new EfJobStore(_db);
        var resolver = new DownloaderResolver([_downloader]);
        _cycle = new SyncCycleService(
            resolver,
            _db,
            _rules,
            new DownloadStateTracker(new EfDownloadStateStore(_db)),
            new FileLinkingService(_fs, NullLogger<FileLinkingService>.Instance),
            _webhooks,
            _jobs,
            new JobTransitions(_jobs, _events),
            new StaticOptions<JobOptions>(_jobOptions),
            _fs,
            new StorageLayoutValidator(resolver, _fs, _storage, new StaticOptions<JobOptions>(_jobOptions), _time, NullLogger<StorageLayoutValidator>.Instance),
            _syncStatus,
            _time,
            NullLogger<SyncCycleService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private Task Run() => _cycle.RunAsync(CancellationToken.None);

    private void AddCompletedItem(string itemRef, string? category, params string[] files)
    {
        foreach (var file in files)
            _fs.AddFile($"/data/downloads/{file}");

        _downloader.Items[itemRef] = FakeDownloader.Item(
            itemRef, DownloadState.Completed, category: category, files: files.Select(f => FakeDownloader.Done(f)).ToArray());
    }

    private async Task<JobRecord> AddJob(
        string itemRef, string? clientCategory, string? subpath, JobStatus status = JobStatus.Downloading,
        IReadOnlyList<string>? selection = null, string? instruction = null) =>
        await _jobs.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.QBittorrent,
            ItemRef = itemRef,
            Category = "movies",
            ClientCategory = clientCategory,
            Subpath = subpath,
            SelectedFiles = selection,
            Title = itemRef,
            Instruction = instruction,
            Status = status,
            LastProgressAt = _time.Now,
            CreatedAt = _time.Now,
            UpdatedAt = _time.Now,
        }, CancellationToken.None);

    private async Task<JobRecord> Reload(JobRecord job) => (await _jobs.GetAsync(job.Id, CancellationToken.None))!;

    private string[] LinkedDestinations() => _fs.Links.Select(l => l.Destination).Order(StringComparer.Ordinal).ToArray();

    private string[] ClonedDestinations() => _fs.Clones.Select(l => l.Destination).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task ManualItemIsPlacedByRulesAsBefore()
    {
        AddCompletedItem("h1", "Movies", "Movie.2019/movie.mkv");

        await Run();

        Assert.Equal(["/data/media/movies/Movie.2019/movie.mkv"], LinkedDestinations());
        var batch = Assert.Single(_webhooks.Batches);
        Assert.Equal("movies", Assert.Single(batch.Linked).RuleName);
        Assert.Empty(_events.Changes);
    }

    [Fact]
    public async Task RecordsTheCycleAndEachDownloadersOutcome()
    {
        AddCompletedItem("h1", "Movies", "Movie.2019/movie.mkv");
        _downloader.Items["h2"] = FakeDownloader.Item("h2", DownloadState.Downloading);

        await Run();

        var cycle = _syncStatus.LastCycle!;
        Assert.Equal(_time.Now, cycle.StartedAt);
        Assert.Equal(_time.Now, cycle.FinishedAt);
        Assert.Null(cycle.Error);
        // Both items are reported; only the finished one needed work.
        var result = Assert.Single(_syncStatus.Downloaders);
        Assert.Equal((DownloadProviders.QBittorrent, true, 2, 1, (string?)null),
            (result.Provider, result.Ok, result.Items, result.Processed, result.Error));

        _downloader.Unreachable = true;
        await Run();

        result = Assert.Single(_syncStatus.Downloaders);
        Assert.False(result.Ok);
        Assert.Equal("down", result.Error);
        Assert.Null(_syncStatus.LastCycle!.Error);
    }

    [Fact]
    public async Task AJobWithSeveralReleasesCompletesOnceWhenAllArePlaced()
    {
        JobRecord Release(string itemRef, string subpath) => new()
        {
            Id = 0,
            Provider = DownloadProviders.QBittorrent,
            ItemRef = itemRef,
            Category = "movies",
            ClientCategory = "Movies",
            Subpath = subpath,
            Title = itemRef,
            Status = JobStatus.Queued,
            LastProgressAt = _time.Now,
            CreatedAt = _time.Now,
            UpdatedAt = _time.Now,
        };

        var releases = await _jobs.CreateGroupAsync([Release("h1", "One (2019)"), Release("h2", "Two (2020)")], CancellationToken.None);
        AddCompletedItem("h1", "Movies", "One.2019/movie.mkv");
        _downloader.Items["h2"] = FakeDownloader.Item("h2", DownloadState.Downloading, category: "Movies", size: 100, downloaded: 10);

        await Run();

        // The first release is in place, but the job is still downloading the second.
        Assert.Equal(JobStatus.Completed, (await Reload(releases[0])).Status);
        Assert.Equal([JobStatus.Downloading], _events.Changes.Select(c => c.Job.Status));

        AddCompletedItem("h2", "Movies", "Two.2020/movie.mkv");
        await Run();

        Assert.Equal([JobStatus.Downloading, JobStatus.Placing, JobStatus.Completed], _events.Changes.Select(c => c.Job.Status));
        var completed = _events.Changes[^1].Job;
        Assert.Equal(releases[0].JobId, completed.JobId);
        Assert.Equal("/data/media/movies", FakeFileSystem.Norm(completed.TargetPath!));
        Assert.Equal(["One (2019)/movie.mkv", "Two (2020)/movie.mkv"], completed.PlacedFiles.Order(StringComparer.Ordinal));
        Assert.Equal(
            ["/data/media/movies/One (2019)/movie.mkv", "/data/media/movies/Two (2020)/movie.mkv"],
            LinkedDestinations());
    }

    [Fact]
    public async Task ManualItemWithoutRuleIsSkipped()
    {
        AddCompletedItem("h1", "Other", "x.mkv");

        await Run();

        Assert.Empty(_fs.Links);
        Assert.Empty(_webhooks.Batches);
    }

    [Fact]
    public async Task JobWithRuleAndSubpathReplacesTheRootFolder()
    {
        AddCompletedItem("h1", "Manual", "Movie.2019.2160p.WEB-DL/movie.mkv", "Movie.2019.2160p.WEB-DL/Subs/en.srt");
        var job = await AddJob("h1", "Movies", "Movie (2019)");

        await Run();

        Assert.Equal(
            ["/data/media/movies/Movie (2019)/Subs/en.srt", "/data/media/movies/Movie (2019)/movie.mkv"],
            LinkedDestinations());

        var done = await Reload(job);
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal("movies", done.Rule);
        Assert.Equal("/data/media/movies/Movie (2019)", FakeFileSystem.Norm(done.TargetPath!));

        var linked = Assert.Single(Assert.Single(_webhooks.Batches).Linked);
        Assert.Equal("movies", linked.RuleName);
        Assert.Equal(job.JobId, linked.Properties["job_id"]);
        Assert.Equal("qbittorrent", linked.Properties["provider"]);
        Assert.Equal("Movies", linked.Properties["category"]);

        // downloading -> placing -> completed, the last one carrying the placed files.
        Assert.Equal([JobStatus.Placing, JobStatus.Completed], _events.Changes.Select(c => c.Job.Status));
        Assert.Equal(["Subs/en.srt", "movie.mkv"], _events.Changes[^1].Job.PlacedFiles.Order(StringComparer.Ordinal));

        await using var db = _db.CreateDbContext();
        var entries = await db.FileEntries.OrderBy(e => e.FilePath).ToListAsync();
        Assert.Equal("Movie.2019.2160p.WEB-DL/Subs/en.srt", entries[0].FilePath);
        Assert.Equal("/data/media/movies/Movie (2019)/Subs/en.srt", FakeFileSystem.Norm(entries[0].TargetPath));
    }

    [Fact]
    public async Task JobWithRuleWithoutSubpathKeepsTheStructure()
    {
        AddCompletedItem("h1", null, "Movie.2019/movie.mkv");
        var job = await AddJob("h1", "Movies", subpath: null);

        await Run();

        Assert.Equal(["/data/media/movies/Movie.2019/movie.mkv"], LinkedDestinations());
        Assert.Equal(JobStatus.Completed, (await Reload(job)).Status);
    }

    [Fact]
    public async Task JobWithoutRuleButWithSubpathStaysInTheDownloadDirectory()
    {
        AddCompletedItem("h1", null, "Show.S01/e1.mkv");
        var job = await AddJob("h1", "Series", "Show (2019)");

        await Run();

        Assert.Equal(["/data/downloads/Show (2019)/e1.mkv"], LinkedDestinations());
        Assert.Equal(JobStatus.Completed, (await Reload(job)).Status);
    }

    [Fact]
    public async Task JobWithoutRuleAndSubpathLeavesFilesInPlace()
    {
        AddCompletedItem("h1", null, "x.mkv");
        var job = await AddJob("h1", "Other", subpath: null);

        await Run();

        Assert.Empty(_fs.Links);
        var done = await Reload(job);
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal("/data/downloads", done.TargetPath);
    }

    [Fact]
    public async Task JobWithAnInstructionIsHandedOffToItsOwnProcessingFolder()
    {
        _jobOptions.ProcessingPath = "/data/processing";
        AddCompletedItem("h1", "Manual", "Movie.2019/movie.mkv", "Movie.2019/Subs/en.srt");
        var job = await AddJob("h1", "Movies", "Movie (2019)", instruction: "Add Russian subtitles.");

        await Run();

        // Staged via CoW reflink/copy (not hard-linked) into the job's own folder.
        Assert.Empty(_fs.Links);
        Assert.Equal(
            [$"/data/processing/{job.JobId}/Movie.2019/Subs/en.srt", $"/data/processing/{job.JobId}/Movie.2019/movie.mkv"],
            ClonedDestinations());

        var handedOff = await Reload(job);
        Assert.Equal((JobStatus.HandedOff, "movies"), (handedOff.Status, handedOff.Rule));
        Assert.Null(handedOff.CompletedAt);
        Assert.Equal($"/data/processing/{job.JobId}", FakeFileSystem.Norm(handedOff.TargetPath!));
        Assert.Equal("/data/media/movies/Movie (2019)", FakeFileSystem.Norm(handedOff.Destination!));
        Assert.Equal(["Movie.2019/Subs/en.srt", "Movie.2019/movie.mkv"], handedOff.PlacedFiles!.Order(StringComparer.Ordinal));

        // job_status tells the processing agent; "linked" stays for files placed by a rule.
        Assert.Empty(_webhooks.Batches.SelectMany(b => b.Linked));
        var eventJob = _events.Changes[^1].Job;
        Assert.Equal(JobStatus.HandedOff, eventJob.Status);
        Assert.Equal("Add Russian subtitles.", eventJob.Instruction);
        Assert.Equal("/data/media/movies/Movie (2019)", FakeFileSystem.Norm(eventJob.Destination!));

        // Subsequent sync cycles do not re-stage or re-evaluate even if staged files are removed.
        _fs.Clones.Clear();
        _fs.Files.RemoveWhere(f => f.StartsWith("/data/processing/", StringComparison.Ordinal));
        _rules.Yaml = _rules.GetCurrent().Mappings.Rules.Count > 0
            ? """
              rules:
                - name: movies
                  condition: "Category == Movies"
                  path: /data/media/movies
              """
            : string.Empty;
        await Run();
        Assert.Empty(_fs.Clones);
        Assert.Equal(JobStatus.HandedOff, (await Reload(job)).Status);
    }

    [Fact]
    public async Task RuleInstructionHandsOffEveryJobItMatchesAndComesFirst()
    {
        _rules.Yaml =
            """
            rules:
              - name: music
                condition: "Category == Music"
                path: /data/media/music
                instruction: |
                  Import the album with beets.
            """;
        _jobOptions.ProcessingPath = "/data/processing";
        AddCompletedItem("h1", null, "Album/01.flac");
        var plain = await AddJob("h1", "Music", subpath: null);
        AddCompletedItem("h2", null, "Other/01.flac");
        var asked = await AddJob("h2", "Music", "Artist/2020 - Album", instruction: "Use the original release year.");

        await Run();

        var first = await Reload(plain);
        Assert.Equal(JobStatus.HandedOff, first.Status);
        Assert.Equal(("Import the album with beets.", (string?)null), (first.RuleInstruction, first.Instruction));
        Assert.Equal("Import the album with beets.", first.EffectiveInstruction);
        Assert.Equal("/data/media/music", FakeFileSystem.Norm(first.Destination!));

        var second = await Reload(asked);
        Assert.Equal(JobStatus.HandedOff, second.Status);
        Assert.Equal("Import the album with beets.\n\nUse the original release year.", second.EffectiveInstruction);
        Assert.Equal("/data/media/music/Artist/2020 - Album", FakeFileSystem.Norm(second.Destination!));

        Assert.Empty(_fs.Links);
        Assert.Equal(2, ClonedDestinations().Count(d => d.StartsWith("/data/processing/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AForecastHandOffIsDroppedWhenTheRuleNoLongerHasAnInstruction()
    {
        _jobOptions.ProcessingPath = "/data/processing";
        AddCompletedItem("h1", null, "Movie.2019/movie.mkv");
        var job = await AddJob("h1", "Movies", subpath: null);
        job = job with { RuleInstruction = "Add subtitles.", Destination = "/data/media/movies" };
        Assert.True(await _jobs.TryUpdateAsync(job, job.Status, CancellationToken.None));

        await Run();

        Assert.Equal(["/data/media/movies/Movie.2019/movie.mkv"], LinkedDestinations());
        var done = await Reload(job);
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(((string?)null, (string?)null, (string?)null), (done.RuleInstruction, done.Destination, done.EffectiveInstruction));
    }

    [Fact]
    public async Task WithoutAProcessingPathHandedOffFilesStayWhereTheyWereDownloaded()
    {
        AddCompletedItem("h1", null, "Book/book.epub");
        var job = await AddJob("h1", "Other", subpath: null, instruction: "Convert to FB2.");

        await Run();

        Assert.Empty(_fs.Links);
        Assert.Empty(_fs.Clones);
        var done = await Reload(job);
        Assert.Equal((JobStatus.HandedOff, "/data/downloads", (string?)null), (done.Status, done.TargetPath, done.Destination));
        Assert.Equal(["Book/book.epub"], done.PlacedFiles);
        Assert.Equal("Convert to FB2.", done.EffectiveInstruction);
    }

    [Fact]
    public async Task MultiReleaseInstructionJobStagesIntoPerReleaseSubfoldersAndFiresHandedOffOnlyWhenAllReady()
    {
        _jobOptions.ProcessingPath = "/data/processing";
        AddCompletedItem("m1", null, "01.flac");
        _downloader.Items["m2"] = FakeDownloader.Item("m2", DownloadState.Downloading, downloaded: 50, size: 100);

        var releases = await _jobs.CreateGroupAsync(
        [
            new JobRecord
            {
                Id = 0, Provider = DownloadProviders.QBittorrent, ItemRef = "m1", Category = "music",
                ClientCategory = "Movies", Title = "Album 1", Instruction = "Tag with beets.",
                Status = JobStatus.Downloading, LastProgressAt = _time.Now, CreatedAt = _time.Now, UpdatedAt = _time.Now,
            },
            new JobRecord
            {
                Id = 0, Provider = DownloadProviders.QBittorrent, ItemRef = "m2", Category = "music",
                ClientCategory = "Movies", Title = "Album 2", Instruction = "Tag with beets.",
                Status = JobStatus.Downloading, LastProgressAt = _time.Now, CreatedAt = _time.Now, UpdatedAt = _time.Now,
            },
        ], CancellationToken.None);

        // Cycle 1: release 1 finishes and stages into <processing_path>/<job_id>/<r1.Id>, release 2 still downloading.
        await Run();

        Assert.Equal(JobStatus.HandedOff, (await Reload(releases[0])).Status);
        Assert.Equal(JobStatus.Downloading, (await Reload(releases[1])).Status);
        Assert.Equal([ $"/data/processing/{releases[0].JobId}/{releases[0].Id}/01.flac" ], ClonedDestinations());
        Assert.DoesNotContain(_events.Changes, c => c.Job.Status == JobStatus.HandedOff);

        // Cycle 2: release 2 finishes with the same filename "01.flac" — staged into its own <release_id> folder.
        AddCompletedItem("m2", null, "01.flac");
        await Run();

        Assert.Equal(
            [
                $"/data/processing/{releases[0].JobId}/{releases[0].Id}/01.flac",
                $"/data/processing/{releases[0].JobId}/{releases[1].Id}/01.flac",
            ],
            ClonedDestinations());

        var handedOffEvent = Assert.Single(_events.Changes, c => c.Job.Status == JobStatus.HandedOff);
        Assert.Equal($"/data/processing/{releases[0].JobId}", handedOffEvent.Job.TargetPath);
        Assert.Equal([$"{releases[0].Id}/01.flac", $"{releases[1].Id}/01.flac"], handedOffEvent.Job.PlacedFiles);
    }

    [Fact]
    public async Task CompletedInstructionJobIsNotReStagedAndRemovedDownloadDoesNotFailHandedOffJob()
    {
        _jobOptions.ProcessingPath = "/data/processing";
        AddCompletedItem("h1", null, "Album/01.flac");
        var job = await AddJob("h1", "Movies", subpath: null, instruction: "Tag with beets.");

        await Run();
        var handedOff = await Reload(job);
        Assert.Equal(JobStatus.HandedOff, handedOff.Status);

        // Removing the item from the downloader must NOT turn a HandedOff release into Failed.
        _downloader.Items.Remove("h1");
        await Run();
        Assert.Equal(JobStatus.HandedOff, (await Reload(job)).Status);

        // Once post-processing completes, re-emitting the item (e.g. after a rules reload) must NOT re-stage it.
        var completed = handedOff with { Status = JobStatus.Completed, TargetPath = "/data/media/movies", CompletedAt = _time.Now };
        Assert.True(await _jobs.TryUpdateAsync(completed, JobStatus.HandedOff, CancellationToken.None));
        AddCompletedItem("h1", null, "Album/01.flac");
        _fs.Clones.Clear();
        _rules.Yaml =
            """
            rules:
              - name: movies
                condition: "Category == Movies"
                path: /data/media/movies
            """;

        await Run();
        Assert.Empty(_fs.Clones);
        Assert.Equal(JobStatus.Completed, (await Reload(job)).Status);
    }

    [Fact]
    public async Task OnlySelectedCompleteFilesArePlaced()
    {
        _fs.AddFile("/data/downloads/Show/Season 01/e1.mkv");
        _fs.AddFile("/data/downloads/Show/Season 02/e1.mkv");
        _downloader.Items["h1"] = FakeDownloader.Item("h1", DownloadState.Completed, files:
        [
            FakeDownloader.Done("Show/Season 01/e1.mkv") with { Selected = false },
            FakeDownloader.Done("Show/Season 02/e1.mkv"),
            new DownloadFile("Show/Season 02/sample.mkv", 1, 0.2, true),
        ]);
        await AddJob("h1", "Movies", "Show (2019)", selection: ["Season 02/e1.mkv", "Season 02/sample.mkv"]);

        await Run();

        Assert.Equal(["/data/media/movies/Show (2019)/Season 02/e1.mkv"], LinkedDestinations());
    }

    private const string BooksRules =
        """
        rules:
          - name: books
            condition: 'Category == "convy-books"'
            path: /data/books
        """;

    [Fact]
    public async Task AJobDownloadedIntoItsRulesFolderIsNotLinkedAgain()
    {
        _rules.Yaml = BooksRules;
        _fs.AddFile("/data/books/flibusta/b1/Dickens - Pickwick/Dickens - Pickwick.fb2");
        _downloader.Items["b1"] = FakeDownloader.Item(
            "b1", DownloadState.Completed, savePath: "/data/books/flibusta/b1",
            files: [FakeDownloader.Done("Dickens - Pickwick/Dickens - Pickwick.fb2")]);
        var job = await AddJob("b1", "convy-books", "Dickens - The Pickwick Papers");

        await Run();

        Assert.Empty(_fs.Links);
        var done = await Reload(job);
        Assert.Equal((JobStatus.Completed, "books", "/data/books/flibusta/b1"), (done.Status, done.Rule, done.TargetPath));
        Assert.Equal(["Dickens - Pickwick/Dickens - Pickwick.fb2"], done.PlacedFiles);
    }

    [Fact]
    public async Task AManualDownloadInsideItsRulesFolderIsRecordedInPlaceOnce()
    {
        _rules.Yaml = BooksRules;
        _fs.AddFile("/data/books/Some Book/book.epub");
        _downloader.Items["h1"] = FakeDownloader.Item(
            "h1", DownloadState.Completed, savePath: "/data/books", category: "convy-books",
            files: [FakeDownloader.Done("Some Book/book.epub")]);

        await Run();

        Assert.Empty(_fs.Links);
        var linked = Assert.Single(Assert.Single(_webhooks.Batches).Linked);
        Assert.Equal("books", linked.RuleName);
        Assert.Equal("/data/books", linked.Properties["targetPath"]);

        await using (var db = _db.CreateDbContext())
        {
            var entry = Assert.Single(await db.FileEntries.ToListAsync());
            Assert.Equal("/data/books/Some Book/book.epub", FakeFileSystem.Norm(entry.TargetPath));
        }

        // Seen again (e.g. its state changed): nothing new to report.
        _downloader.Items["h1"] = _downloader.Items["h1"] with { State = DownloadState.Paused };
        await Run();
        Assert.Single(_webhooks.Batches);
    }

    [Fact]
    public async Task AFileTakenAwayAfterTheDownloadIsNamedWithTheLikelyCause()
    {
        _downloader.Items["h1"] = FakeDownloader.Item(
            "h1", DownloadState.Completed, files: [FakeDownloader.Done("Book/book.fb2")]);
        var job = await AddJob("h1", "Movies", subpath: null);

        await Run();

        var placing = await Reload(job);
        Assert.Equal(1, placing.PlacementAttempts);
        Assert.Contains("1 file(s) missing from '/data/downloads': 'Book/book.fb2'", placing.Error);
        Assert.Contains("reports them downloaded, so something else moved or deleted them", placing.Error);
    }

    [Fact]
    public async Task FailedPlacementIsRetriedUntilAttemptsRunOut()
    {
        AddCompletedItem("h1", null, "Movie/movie.mkv");
        _fs.FailingSources.Add("/data/downloads/Movie/movie.mkv");
        var job = await AddJob("h1", "Movies", "Movie (2019)");

        await Run();
        var placing = await Reload(job);
        Assert.Equal(JobStatus.Placing, placing.Status);
        Assert.Equal(1, placing.PlacementAttempts);
        Assert.Contains("EXDEV", placing.Error);

        await Run();
        await Run();

        var failed = await Reload(job);
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.Contains("3 attempt", failed.Error);

        // A failed job is not retried any more.
        _fs.FailingSources.Clear();
        await Run();
        Assert.Empty(_fs.Links);
    }

    [Fact]
    public async Task RemovedDownloadFailsTheJob()
    {
        var job = await AddJob("gone", "Movies", null);

        await Run();

        var failed = await Reload(job);
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.Contains("removed", failed.Error);
    }

    [Fact]
    public async Task ProgressUpdatesTheJobStatus()
    {
        _downloader.Items["h1"] = FakeDownloader.Item("h1", DownloadState.Queued);
        var job = await AddJob("h1", "Movies", null, JobStatus.Queued);

        await Run();
        Assert.Equal(JobStatus.Queued, (await Reload(job)).Status);

        _downloader.Items["h1"] = FakeDownloader.Item("h1", DownloadState.Downloading, downloaded: 10);
        await Run();
        Assert.Equal(JobStatus.Downloading, (await Reload(job)).Status);

        _time.Now += TimeSpan.FromHours(1);
        await Run();
        Assert.Equal(JobStatus.Stalled, (await Reload(job)).Status);

        Assert.Equal([JobStatus.Downloading, JobStatus.Stalled], _events.Changes.Select(c => c.Job.Status));
    }

    [Fact]
    public async Task SubpathEscapingThroughASymlinkFailsTheJob()
    {
        AddCompletedItem("h1", null, "Movie/movie.mkv");
        _fs.Symlinks["/data/media/movies/Evil"] = "/etc";
        var job = await AddJob("h1", "Movies", "Evil");

        await Run();

        Assert.Empty(_fs.Links);
        Assert.Equal(JobStatus.Failed, (await Reload(job)).Status);
    }

    [Fact]
    public async Task CancelledJobItemIsTreatedAsManual()
    {
        AddCompletedItem("h1", "Movies", "Movie/movie.mkv");
        await AddJob("h1", "Series", "Ignored", JobStatus.Cancelled);

        await Run();

        Assert.Equal(["/data/media/movies/Movie/movie.mkv"], LinkedDestinations());
    }

    [Fact]
    public async Task ReusedTorrentAlreadyProcessedIsStillPlacedForTheJob()
    {
        AddCompletedItem("h1", "Other", "Movie/movie.mkv");
        await Run(); // no rule for "Other": skipped as a manual item

        var job = await AddJob("h1", "Movies", "Movie (2019)", JobStatus.Queued);
        await Run();

        Assert.Equal(["/data/media/movies/Movie (2019)/movie.mkv"], LinkedDestinations());
        Assert.Equal(JobStatus.Completed, (await Reload(job)).Status);
    }

    [Fact]
    public async Task TorrentPlacedManuallyBeforeIsLinkedAgainToTheJobTarget()
    {
        AddCompletedItem("h1", "Movies", "Movie/movie.mkv");
        await Run(); // placed by the rule: /data/media/movies/Movie/movie.mkv

        var job = await AddJob("h1", "Movies", "Movie (2019)", JobStatus.Queued);
        await Run();

        Assert.Equal(
            ["/data/media/movies/Movie (2019)/movie.mkv", "/data/media/movies/Movie/movie.mkv"],
            LinkedDestinations());
        Assert.Equal(JobStatus.Completed, (await Reload(job)).Status);
    }

    [Fact]
    public async Task JobWithoutCompleteSelectedFilesFailsInsteadOfCompleting()
    {
        _downloader.Items["h1"] = FakeDownloader.Item("h1", DownloadState.Completed,
            files: [FakeDownloader.Done("Show/e1.mkv")]);
        var job = await AddJob("h1", "Movies", "Show", selection: ["e9.mkv"]);

        await Run();

        Assert.Empty(_fs.Links);
        var failed = await Reload(job);
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.Contains("None of the selected files", failed.Error);
    }

    [Fact]
    public async Task UnsafePathsReportedByADownloaderAreNeverLinked()
    {
        _fs.AddFile("/data/downloads/Album/01.flac");
        _downloader.Items["h1"] = FakeDownloader.Item("h1", DownloadState.Completed, category: "Movies",
            files: [FakeDownloader.Done("Album/01.flac"), FakeDownloader.Done("../escape.flac")]);

        await Run();

        Assert.Equal(["/data/media/movies/Album/01.flac"], LinkedDestinations());
    }

    [Fact]
    public async Task StorageCheckReportsRulePathsOnAnotherMount()
    {
        _fs.Directories.Add("/data/downloads");
        _fs.Mounts["/data/downloads"] = "10";
        _fs.Mounts["/data/media"] = "11";

        await Run();

        var problem = Assert.Single(_storage.Problems);
        Assert.Contains("movies", problem);
        Assert.Contains("EXDEV", problem);
    }

    [Fact]
    public async Task StorageCheckAllowsCrossMountProcessingPathAndReportsInvisibleProcessingPath()
    {
        _jobOptions.ProcessingPath = "/mnt/processing";
        _fs.Directories.Add("/data/downloads");
        _fs.Directories.Add("/mnt/processing");
        _fs.Mounts["/data"] = "10";
        _fs.Mounts["/mnt/processing"] = "12";

        await Run();

        // Cross-mount processing_path is valid because staging uses CoW reflink with copy fallback.
        Assert.Empty(_storage.Problems);

        // When processing_path is not visible inside Convy, storage check still reports a problem.
        _fs.Directories.Remove("/mnt/processing");
        _rules.Yaml =
            """
            rules:
              - name: movies
                condition: "Category == Movies"
                path: /data/media/movies
            """;

        await Run();

        var problem = Assert.Single(_storage.Problems);
        Assert.Contains("jobs.processing_path '/mnt/processing'", problem);
        Assert.Contains("not visible", problem);
    }

    [Fact]
    public async Task StorageCheckReportsInvisibleDownloadDirectory()
    {
        await Run();

        Assert.Contains("not visible", Assert.Single(_storage.Problems));
    }

    [Fact]
    public async Task AnOpdsBookIsPlacedUnderTheJobsSubpath()
    {
        var store = new Downloaders.Opds.EfOpdsDownloadStore(_db);
        var opds = new Downloaders.Opds.OpdsDownloader(
            "/data/downloads/opds", store, new Downloaders.Opds.OpdsDownloadQueue(), _time,
            NullLogger<Downloaders.Opds.OpdsDownloader>.Instance);
        var resolver = new DownloaderResolver([opds]);
        var cycle = new SyncCycleService(
            resolver, _db, _rules, new DownloadStateTracker(new EfDownloadStateStore(_db)),
            new FileLinkingService(_fs, NullLogger<FileLinkingService>.Instance), _webhooks, _jobs,
            new JobTransitions(_jobs, _events), new StaticOptions<JobOptions>(_jobOptions), _fs,
            new StorageLayoutValidator(resolver, _fs, _storage, new StaticOptions<JobOptions>(_jobOptions), _time, NullLogger<StorageLayoutValidator>.Instance),
            new SyncStatusTracker(), _time, NullLogger<SyncCycleService>.Instance);
        _rules.Yaml =
            """
            rules:
              - name: books
                condition: "Category == Books"
                path: /data/media/books
            """;

        await store.SaveAsync(new Downloaders.Opds.OpdsDownload
        {
            ItemRef = "flibusta/b1",
            CatalogId = "flibusta",
            Folder = "Автор - Книга",
            SavePath = "/data/downloads/opds/flibusta/b1",
            Category = "Books",
            Files = [new("Автор - Книга.epub", "https://x/b/1/epub", null, false, 0, Wanted: true, Done: true, Bytes: 10)],
            State = Downloaders.Opds.OpdsDownloadState.Completed,
            CreatedAt = _time.Now,
            UpdatedAt = _time.Now,
        }, CancellationToken.None);
        _fs.AddFile("/data/downloads/opds/flibusta/b1/Автор - Книга/Автор - Книга.epub");
        var job = await _jobs.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.Opds,
            ItemRef = "flibusta/b1",
            Category = "books",
            ClientCategory = "Books",
            Subpath = "Автор/Книга",
            Title = "Автор — Книга",
            Status = JobStatus.Downloading,
            LastProgressAt = _time.Now,
            CreatedAt = _time.Now,
            UpdatedAt = _time.Now,
        }, CancellationToken.None);

        await cycle.RunAsync(CancellationToken.None);

        Assert.Equal(["/data/media/books/Автор/Книга/Автор - Книга.epub"], LinkedDestinations());
        var done = await Reload(job);
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal("books", done.Rule);
    }

    [Fact]
    public async Task SoulseekJobUsesTheJobCategoryAndReplacesTheUserFolder()
    {
        var slskd = new FakeDownloader(DownloadProviders.Slskd, Sources.Protocol.Soulseek) { DownloadDirectory = "/data/slskd" };
        var resolver = new DownloaderResolver([slskd]);
        var cycle = new SyncCycleService(
            resolver, _db, _rules, new DownloadStateTracker(new EfDownloadStateStore(_db)),
            new FileLinkingService(_fs, NullLogger<FileLinkingService>.Instance), _webhooks, _jobs,
            new JobTransitions(_jobs, _events), new StaticOptions<JobOptions>(_jobOptions), _fs,
            new StorageLayoutValidator(resolver, _fs, _storage, new StaticOptions<JobOptions>(_jobOptions), _time, NullLogger<StorageLayoutValidator>.Instance),
            new SyncStatusTracker(), _time, NullLogger<SyncCycleService>.Instance);

        // A rule on Tags comes first: Soulseek items have no tags, so it must be skipped.
        _rules.Yaml =
            """
            rules:
              - name: untagged
                condition: "!Tags.Contains(skip)"
                path: /data/media/untagged
              - name: music
                condition: "Category == Music"
                path: /data/media/music
            """;

        _fs.AddFile("/data/slskd/2003 - Fallen/01.flac");
        _fs.AddFile("/data/slskd/2003 - Fallen/CD2/01.flac");
        _fs.AddFile("/data/slskd/2003 - Fallen/cover.jpg");
        slskd.Items["bob/album"] = new DownloadItem
        {
            Provider = DownloadProviders.Slskd,
            ItemRef = "bob/album",
            Name = "2003 - Fallen",
            SavePath = "/data/slskd",
            State = DownloadState.Completed,
            Files =
            [
                FakeDownloader.Done("2003 - Fallen/01.flac"),
                FakeDownloader.Done("2003 - Fallen/CD2/01.flac"),
                FakeDownloader.Done("2003 - Fallen/cover.jpg"),
            ],
            Properties = new Dictionary<string, object?> { ["Name"] = "2003 - Fallen", ["Username"] = "bob" },
        };

        var job = await _jobs.CreateAsync(new JobRecord
        {
            Id = 0, Provider = DownloadProviders.Slskd, ItemRef = "bob/album", Category = "music", ClientCategory = "Music",
            Subpath = "Evanescence/2003 - Fallen", Title = "Fallen", Status = JobStatus.Queued,
            LastProgressAt = _time.Now, CreatedAt = _time.Now, UpdatedAt = _time.Now,
        }, CancellationToken.None);

        await cycle.RunAsync(CancellationToken.None);

        Assert.Equal(
            [
                "/data/media/music/Evanescence/2003 - Fallen/01.flac",
                "/data/media/music/Evanescence/2003 - Fallen/CD2/01.flac",
                "/data/media/music/Evanescence/2003 - Fallen/cover.jpg",
            ],
            LinkedDestinations());
        var done = await Reload(job);
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal("music", done.Rule);
    }

    [Fact]
    public async Task UnreachableDownloaderDoesNotBreakTheCycle()
    {
        _downloader.Unreachable = true;

        await Run();

        Assert.Empty(_webhooks.Batches);
    }

    [Fact]
    public async Task JobMetadataAndSourceIdDrivePlacementRule()
    {
        _rules.Yaml = """
            rules:
              - name: color-manga
                condition: "SourceId == \"e-hentai\" && Tags.Contains(\"full color\") && Language == \"en\" && Meta.scanGroup.Matches(\"Team\\s+\\w+\")"
                path: /data/media/manga/color
              - name: other-manga
                condition: "Provider == gallery"
                path: /data/media/manga/other
            """;

        var gallery = new FakeDownloader(DownloadProviders.Gallery, Convy.Sources.Protocol.Gallery) { DownloadDirectory = "/data/gallery" };
        var resolver = new DownloaderResolver([gallery]);
        var cycle = new SyncCycleService(
            resolver, _db, _rules,
            new DownloadStateTracker(new EfDownloadStateStore(_db)),
            new FileLinkingService(_fs, NullLogger<FileLinkingService>.Instance),
            _webhooks, _jobs, new JobTransitions(_jobs, _events), new StaticOptions<JobOptions>(_jobOptions),
            _fs,
            new StorageLayoutValidator(resolver, _fs, _storage, new StaticOptions<JobOptions>(_jobOptions), _time, NullLogger<StorageLayoutValidator>.Instance),
            _syncStatus, _time, NullLogger<SyncCycleService>.Instance);

        _fs.AddFile("/data/gallery/One/One.cbz");
        gallery.Items["g1"] = new DownloadItem
        {
            Provider = DownloadProviders.Gallery,
            ItemRef = "g1",
            Name = "One",
            SavePath = "/data/gallery",
            State = DownloadState.Completed,
            Files = [FakeDownloader.Done("One/One.cbz")],
            Properties = new Dictionary<string, object?> { ["Name"] = "One" },
        };

        var job = await _jobs.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.Gallery,
            ItemRef = "g1",
            Category = "manga",
            ClientCategory = "Manga",
            Title = "One",
            SourceId = "e-hentai",
            Metadata = new Dictionary<string, string>
            {
                ["tags"] = "female:glasses, full color",
                ["language"] = "en",
                ["scanGroup"] = "Team Alpha",
            },
            Status = JobStatus.Queued,
            LastProgressAt = _time.Now,
            CreatedAt = _time.Now,
            UpdatedAt = _time.Now,
        }, CancellationToken.None);

        await cycle.RunAsync(CancellationToken.None);

        Assert.Equal(["/data/media/manga/color/One/One.cbz"], LinkedDestinations());
        var done = await Reload(job);
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal("color-manga", done.Rule);
    }

    [Fact]
    public async Task GetPlacementJobsExcludesTerminalJobsAndLatestLookupIncludesThem()
    {
        var queued = await AddJob("h-queued", "Movies", null, JobStatus.Queued);
        var downloading = await AddJob("h-dl", "Movies", null, JobStatus.Downloading);
        var stalled = await AddJob("h-stalled", "Movies", null, JobStatus.Stalled);
        var placing = await AddJob("h-placing", "Movies", null, JobStatus.Placing);
        var completed = await AddJob("h-done", "Movies", null, JobStatus.Completed);
        var failed = await AddJob("h-fail", "Movies", null, JobStatus.Failed);
        _ = await AddJob("h-cancel", "Movies", null, JobStatus.Cancelled);

        var placement = await _jobs.GetPlacementJobsAsync(DownloadProviders.QBittorrent, CancellationToken.None);
        Assert.Equal(
            [queued.Id, downloading.Id, stalled.Id, placing.Id],
            placement.Select(j => j.Id));

        var latest = await _jobs.GetLatestByItemRefsAsync(
            DownloadProviders.QBittorrent,
            ["h-done", "h-fail", "h-cancel", "h-missing"],
            CancellationToken.None);

        Assert.Equal(2, latest.Count);
        Assert.Equal(completed.Id, latest["h-done"].Id);
        Assert.Equal(failed.Id, latest["h-fail"].Id);
        Assert.False(latest.ContainsKey("h-cancel"));
    }

    [Fact]
    public async Task ReEmittedCompletedJobIsConfirmedWithoutMutatingOrFailing()
    {
        var initialTime = _time.Now;
        var job = await _jobs.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.QBittorrent,
            ItemRef = "done-1",
            Category = "movies",
            ClientCategory = "Movies",
            Title = "Already Placed",
            Status = JobStatus.Completed,
            Rule = "movies",
            TargetPath = "/data/media/movies/Already",
            PlacedFiles = ["movie.mkv"],
            LastProgressAt = initialTime,
            CreatedAt = initialTime,
            UpdatedAt = initialTime,
            CompletedAt = initialTime,
        }, CancellationToken.None);

        // Source file is gone from disk (e.g., already moved/deleted after placement).
        // If ProcessJobAsync ran placement again it would fail or mutate the job.
        _downloader.Items["done-1"] = FakeDownloader.Item(
            "done-1", DownloadState.Completed, category: "Movies", files: [FakeDownloader.Done("movie.mkv")]);

        _time.Now += TimeSpan.FromMinutes(10);
        await Run();

        var after = await Reload(job);
        Assert.Equal(JobStatus.Completed, after.Status);
        Assert.Equal(initialTime, after.UpdatedAt);
        Assert.Equal("/data/media/movies/Already", after.TargetPath);
        Assert.Equal(["movie.mkv"], after.PlacedFiles);
        Assert.Equal(0, after.PlacementAttempts);
        Assert.Empty(_events.Changes);
        Assert.Empty(_fs.Links);
    }

    [Fact]
    public async Task ReEmittedFailedJobAfterRestartOrRulesReloadIsNotTreatedAsManual()
    {
        var job = await AddJob("fail-1", "Movies", null, JobStatus.Failed);
        AddCompletedItem("fail-1", "Movies", "movie.mkv");

        await Run();

        Assert.Empty(_fs.Links);
        Assert.Equal(JobStatus.Failed, (await Reload(job)).Status);

        // Rules reload clears tracker's skipped set; targeted terminal lookup must still block manual fallback.
        _rules.Yaml = """
            rules:
              - name: movies-v2
                condition: "Category == Movies"
                path: /data/media/movies-v2
            """;
        await Run();

        Assert.Empty(_fs.Links);
        Assert.Equal(JobStatus.Failed, (await Reload(job)).Status);
    }

    [Fact]
    public async Task ManualDownloadExceedingMaxPlacementAttemptsViaRetryIsMarkedSkipped()
    {
        // Source file missing on disk -> ProcessManualAsync returns Retry each cycle.
        _downloader.Items["m1"] = FakeDownloader.Item(
            "m1", DownloadState.Completed, category: "Movies", files: [FakeDownloader.Done("missing.mkv")]);

        // MaxPlacementAttempts is 3.
        await Run();
        await Run();
        await Run();

        Assert.Empty(_fs.Links);

        // Even after the source file appears on disk, item was marked skipped after 3 attempts.
        _fs.AddFile("/data/downloads/missing.mkv");
        await Run();
        Assert.Empty(_fs.Links);

        // Rules reload clears skipped and manual attempt counters, allowing placement to succeed.
        _rules.Yaml = """
            rules:
              - name: movies-reloaded
                condition: "Category == Movies"
                path: /data/media/movies
            """;
        await Run();
        Assert.Equal(["/data/media/movies/missing.mkv"], LinkedDestinations());
    }

    [Fact]
    public async Task ManualDownloadExceedingMaxPlacementAttemptsViaExceptionIsMarkedSkipped()
    {
        var throwing = new ThrowingGetItemDownloader(
            FakeDownloader.Item("m-err", DownloadState.Completed, category: "Movies", files: [FakeDownloader.Done("a.mkv")]));
        var resolver = new DownloaderResolver([throwing]);
        var cycle = new SyncCycleService(
            resolver, _db, _rules,
            new DownloadStateTracker(new EfDownloadStateStore(_db)),
            new FileLinkingService(_fs, NullLogger<FileLinkingService>.Instance),
            _webhooks, _jobs, new JobTransitions(_jobs, _events), new StaticOptions<JobOptions>(_jobOptions),
            _fs,
            new StorageLayoutValidator(resolver, _fs, _storage, new StaticOptions<JobOptions>(_jobOptions), _time, NullLogger<StorageLayoutValidator>.Instance),
            _syncStatus, _time, NullLogger<SyncCycleService>.Instance);

        await cycle.RunAsync(CancellationToken.None);
        await cycle.RunAsync(CancellationToken.None);
        await cycle.RunAsync(CancellationToken.None);
        Assert.Equal(3, throwing.GetItemCalls);

        // Fourth cycle: marked skipped after reaching MaxPlacementAttempts = 3, so no longer queried.
        await cycle.RunAsync(CancellationToken.None);
        Assert.Equal(3, throwing.GetItemCalls);
    }

    private sealed class ThrowingGetItemDownloader(DownloadItem item) : IDownloader
    {
        public int GetItemCalls { get; private set; }
        public string Provider => item.Provider;
        public Convy.Sources.Protocol Protocol => Convy.Sources.Protocol.Torrent;
        public string GetItemRef(Convy.Sources.DownloadPayload payload) => item.ItemRef;
        public Task<IReadOnlyList<DownloadItem>> GetItemsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DownloadItem>>([item]);
        public Task<DownloadItem?> GetItemAsync(string itemRef, CancellationToken ct)
        {
            GetItemCalls++;
            throw new IOException("transient downloader failure");
        }
        public Task<string> AddAsync(Convy.Sources.DownloadPayload payload, FileSelection selection, AddOptions options, CancellationToken ct) =>
            Task.FromResult(item.ItemRef);
        public Task CancelAsync(string itemRef, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> GetDownloadDirectoryAsync(AddOptions options, CancellationToken ct) =>
            Task.FromResult<string?>("/data/downloads");
        public Task<IReadOnlyList<string>> GetDownloadDirectoriesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["/data/downloads"]);
    }
}
