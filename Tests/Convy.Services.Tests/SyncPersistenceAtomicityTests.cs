using Convy.Data.Context;
using Convy.Services.Downloads;
using Convy.Services.Files;
using Convy.Services.Jobs;
using Convy.Services.Linking;
using Convy.Services.Storage;
using Convy.Services.Sync;
using Convy.Services.Tracking;
using Convy.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public sealed class SyncPersistenceAtomicityTests : IDisposable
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
    private readonly RecordingWebhooks _webhooks = new();
    private readonly RecordingJobEvents _events = new();
    private readonly StorageLayoutStatus _storage = new();
    private readonly SyncStatusTracker _syncStatus = new();
    private readonly EfJobStore _jobs;
    private readonly JobOptions _jobOptions = new() { MaxPlacementAttempts = 3 };

    public SyncPersistenceAtomicityTests()
    {
        _jobs = new EfJobStore(_db);
    }

    public void Dispose() => _db.Dispose();

    private (SyncCycleService Cycle, DownloadStateTracker Tracker, FaultInjectingDownloadStateStore StateStore) CreateCycle(
        IDownloader downloader)
    {
        var innerStateStore = new EfDownloadStateStore(_db);
        var stateStore = new FaultInjectingDownloadStateStore(innerStateStore);
        var tracker = new DownloadStateTracker(stateStore);
        var resolver = new DownloaderResolver([downloader]);
        var cycle = TestFactories.CreateSyncCycleService(
            resolver,
            _db,
            _rules,
            tracker,
            new FileLinkingService(_fs, NullLogger<FileLinkingService>.Instance),
            _webhooks,
            _jobs,
            new JobTransitions(_jobs, _events),
            new StaticOptions<JobOptions>(_jobOptions),
            _fs,
            new StorageLayoutValidator(
                resolver, _fs, _storage, new StaticOptions<JobOptions>(_jobOptions), _time,
                NullLogger<StorageLayoutValidator>.Instance),
            _syncStatus,
            _time);

        return (cycle, tracker, stateStore);
    }

    private async Task<JobRecord> SeedPlacingJobAsync(
        string itemRef, string? clientCategory = "Movies", string? subpath = null, string? instruction = null) =>
        await _jobs.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.QBittorrent,
            ItemRef = itemRef,
            Category = "movies",
            ClientCategory = clientCategory,
            Subpath = subpath,
            Title = itemRef,
            Instruction = instruction,
            Status = JobStatus.Placing,
            LastProgressAt = _time.Now,
            CreatedAt = _time.Now,
            UpdatedAt = _time.Now,
        }, CancellationToken.None);

    [Fact]
    public async Task JobPersistenceFailureRollsBackAllTablesTrackerAndWebhooks()
    {
        var downloader = new FakeDownloader();
        _fs.AddFile("/data/downloads/Movie/movie.mkv");
        downloader.Items["h1"] = FakeDownloader.Item(
            "h1", DownloadState.Completed, category: "Movies", files: [FakeDownloader.Done("Movie/movie.mkv")]);

        // Seed directly in Placing so RefreshJobsAsync does not emit a Downloading -> Placing transition.
        var job = await SeedPlacingJobAsync("h1", subpath: "Movie (2026)");

        var (cycle, _, stateStore) = CreateCycle(downloader);
        stateStore.FailOnTransactionUpsert = true;

        await cycle.RunAsync(CancellationToken.None);

        // All three tables must remain rolled back.
        var afterFailure = (await _jobs.GetAsync(job.Id, CancellationToken.None))!;
        Assert.Equal(JobStatus.Placing, afterFailure.Status);

        await using (var db = _db.CreateDbContext())
        {
            Assert.Empty(await db.FileEntries.ToListAsync());
            Assert.Empty(await db.DownloadStates.ToListAsync());
        }

        // Neither job_status (Completed) nor linked webhooks may be emitted.
        Assert.Empty(_events.Changes);
        Assert.All(_webhooks.Batches, b => Assert.Empty(b.Linked));

        // Once the fault clears, the next cycle retries and commits everything atomically.
        stateStore.FailOnTransactionUpsert = false;
        _webhooks.Batches.Clear();

        await cycle.RunAsync(CancellationToken.None);

        var afterRetry = (await _jobs.GetAsync(job.Id, CancellationToken.None))!;
        Assert.Equal(JobStatus.Completed, afterRetry.Status);

        await using (var db = _db.CreateDbContext())
        {
            Assert.Single(await db.FileEntries.ToListAsync());
            var state = Assert.Single(await db.DownloadStates.ToListAsync());
            Assert.Equal("h1", state.ItemRef);
            Assert.True(state.IsDownloaded);
        }

        var change = Assert.Single(_events.Changes);
        Assert.Equal(JobStatus.Placing, change.PreviousStatus);
        Assert.Equal(JobStatus.Completed, change.Job.Status);

        var batch = Assert.Single(_webhooks.Batches);
        Assert.Single(batch.Linked);

        // Third cycle: _processed was committed, so the item is not re-processed.
        _webhooks.Batches.Clear();
        _events.Changes.Clear();
        var readsBefore = downloader.ItemReads;
        await cycle.RunAsync(CancellationToken.None);
        Assert.Equal(readsBefore, downloader.ItemReads);
        Assert.Empty(_webhooks.Batches);
        Assert.Empty(_events.Changes);
    }

    [Fact]
    public async Task ManualPersistenceFailureRollsBackFileEntriesTrackerAndWebhooks()
    {
        var downloader = new FakeDownloader();
        _fs.AddFile("/data/downloads/Manual/film.mkv");
        downloader.Items["m1"] = FakeDownloader.Item(
            "m1", DownloadState.Completed, category: "Movies", files: [FakeDownloader.Done("Manual/film.mkv")]);

        var (cycle, _, stateStore) = CreateCycle(downloader);
        stateStore.FailOnTransactionUpsert = true;

        await cycle.RunAsync(CancellationToken.None);

        await using (var db = _db.CreateDbContext())
        {
            Assert.Empty(await db.FileEntries.ToListAsync());
            Assert.Empty(await db.DownloadStates.ToListAsync());
        }

        Assert.All(_webhooks.Batches, b => Assert.Empty(b.Linked));

        // Clear fault: next cycle re-emits and commits cleanly.
        stateStore.FailOnTransactionUpsert = false;
        _webhooks.Batches.Clear();

        await cycle.RunAsync(CancellationToken.None);

        await using (var db = _db.CreateDbContext())
        {
            Assert.Single(await db.FileEntries.ToListAsync());
            var state = Assert.Single(await db.DownloadStates.ToListAsync());
            Assert.Equal("m1", state.ItemRef);
            Assert.True(state.IsDownloaded);
        }

        var batch = Assert.Single(_webhooks.Batches);
        Assert.Single(batch.Linked);
    }

    [Fact]
    public async Task CancelAsyncDuringProcessJobRollsBackAndSuppressesAllSideEffects()
    {
        var inner = new FakeDownloader();
        _fs.AddFile("/data/downloads/Race/movie.mkv");
        inner.Items["race1"] = FakeDownloader.Item(
            "race1", DownloadState.Completed, category: "Movies", files: [FakeDownloader.Done("Race/movie.mkv")]);

        var job = await SeedPlacingJobAsync("race1", subpath: "Race (2026)");

        var jobService = TestFactories.CreateJobService(
            new DownloaderResolver([inner]),
            _rules,
            _jobs,
            new JobTransitions(_jobs, _events),
            _fs,
            _fs,
            new StaticOptions<JobOptions>(_jobOptions),
            _time);

        var cancelledDuringHook = false;
        var hooked = new HookedGetItemDownloader(inner, async (_, ct) =>
        {
            if (!cancelledDuringHook)
            {
                cancelledDuringHook = true;
                await jobService.CancelAsync(job.JobId, ct);
            }
        });

        var (cycle, _, _) = CreateCycle(hooked);

        await cycle.RunAsync(CancellationToken.None);

        Assert.True(cancelledDuringHook);

        // Job remains Cancelled; no FileEntries or DownloadStates were persisted.
        var reloaded = (await _jobs.GetAsync(job.Id, CancellationToken.None))!;
        Assert.Equal(JobStatus.Cancelled, reloaded.Status);

        await using (var db = _db.CreateDbContext())
        {
            Assert.Empty(await db.FileEntries.ToListAsync());
            Assert.Empty(await db.DownloadStates.ToListAsync());
        }

        // Only the Cancelled transition from CancelAsync was published — never Completed, and no linked webhook.
        var change = Assert.Single(_events.Changes);
        Assert.Equal(JobStatus.Cancelled, change.Job.Status);
        Assert.Empty(_webhooks.Batches);
    }

    [Fact]
    public async Task CancelAsyncDuringHandOffRollsBackAndSuppressesHandedOffEvent()
    {
        _jobOptions.ProcessingPath = "/data/processing";
        var inner = new FakeDownloader();
        _fs.AddFile("/data/downloads/Album/01.flac");
        inner.Items["race-handoff"] = FakeDownloader.Item(
            "race-handoff", DownloadState.Completed, category: "Movies", files: [FakeDownloader.Done("Album/01.flac")]);

        var job = await SeedPlacingJobAsync("race-handoff", instruction: "Tag audio files");

        var jobService = TestFactories.CreateJobService(
            new DownloaderResolver([inner]),
            _rules,
            _jobs,
            new JobTransitions(_jobs, _events),
            _fs,
            _fs,
            new StaticOptions<JobOptions>(_jobOptions),
            _time);

        var cancelled = false;
        var hooked = new HookedGetItemDownloader(inner, async (_, ct) =>
        {
            if (!cancelled)
            {
                cancelled = true;
                await jobService.CancelAsync(job.JobId, ct);
            }
        });

        var (cycle, _, _) = CreateCycle(hooked);

        await cycle.RunAsync(CancellationToken.None);

        Assert.True(cancelled);
        var reloaded = (await _jobs.GetAsync(job.Id, CancellationToken.None))!;
        Assert.Equal(JobStatus.Cancelled, reloaded.Status);

        await using (var db = _db.CreateDbContext())
        {
            Assert.Empty(await db.FileEntries.ToListAsync());
            Assert.Empty(await db.DownloadStates.ToListAsync());
        }

        var change = Assert.Single(_events.Changes);
        Assert.Equal(JobStatus.Cancelled, change.Job.Status);
        Assert.Empty(_webhooks.Batches);
    }

    [Fact]
    public async Task StageProcessedDoesNotMutateInMemoryStateUntilCommitProcessed()
    {
        var store = new EfDownloadStateStore(_db);
        var tracker = new DownloadStateTracker(store);
        var item = FakeDownloader.Item("t1", DownloadState.Completed, size: 42);

        var first = await tracker.ApplyAsync(DownloadProviders.QBittorrent, [item], CancellationToken.None);
        Assert.Equal(["t1"], first);

        // Stage inside a rolled-back transaction and do NOT call CommitProcessed.
        DownloadStateSnapshot? staged;
        await using (var db = _db.CreateDbContext())
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            staged = await tracker.StageProcessedAsync(db, DownloadProviders.QBittorrent, "t1", CancellationToken.None);
            Assert.NotNull(staged);
            await tx.RollbackAsync();
        }

        // Because CommitProcessed was never called, ApplyAsync still re-emits the item.
        var second = await tracker.ApplyAsync(DownloadProviders.QBittorrent, [item], CancellationToken.None);
        Assert.Equal(["t1"], second);

        // Now stage, commit, and call CommitProcessed.
        await using (var db = _db.CreateDbContext())
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            staged = await tracker.StageProcessedAsync(db, DownloadProviders.QBittorrent, "t1", CancellationToken.None);
            Assert.NotNull(staged);
            await tx.CommitAsync();
        }

        tracker.CommitProcessed(staged!.Value);

        var third = await tracker.ApplyAsync(DownloadProviders.QBittorrent, [item], CancellationToken.None);
        Assert.Empty(third);
    }

    private sealed class FaultInjectingDownloadStateStore(IDownloadStateStore inner) : IDownloadStateStore
    {
        public bool FailOnTransactionUpsert { get; set; }

        public Task<IReadOnlyList<DownloadStateSnapshot>> LoadAllAsync(CancellationToken cancellationToken) =>
            inner.LoadAllAsync(cancellationToken);

        public Task UpsertAsync(IReadOnlyCollection<DownloadStateSnapshot> snapshots, CancellationToken cancellationToken) =>
            inner.UpsertAsync(snapshots, cancellationToken);

        public Task UpsertAsync(
            ConvyDbContext db, IReadOnlyCollection<DownloadStateSnapshot> snapshots, CancellationToken cancellationToken)
        {
            if (FailOnTransactionUpsert)
            {
                throw new InvalidOperationException("Simulated download state persistence failure.");
            }

            return inner.UpsertAsync(db, snapshots, cancellationToken);
        }

        public Task RemoveAsync(string provider, IReadOnlyCollection<string> itemRefs, CancellationToken cancellationToken) =>
            inner.RemoveAsync(provider, itemRefs, cancellationToken);
    }

    private sealed class HookedGetItemDownloader(
        IDownloader inner, Func<string, CancellationToken, Task> onGetItem) : IDownloader
    {
        public string Provider => inner.Provider;
        public Protocol Protocol => inner.Protocol;
        public string GetItemRef(DownloadPayload payload) => inner.GetItemRef(payload);
        public Task<IReadOnlyList<DownloadItem>> GetItemsAsync(CancellationToken ct) => inner.GetItemsAsync(ct);

        public async Task<DownloadItem?> GetItemAsync(string itemRef, CancellationToken ct)
        {
            var item = await inner.GetItemAsync(itemRef, ct);
            await onGetItem(itemRef, ct);
            return item;
        }

        public Task<string> AddAsync(DownloadPayload payload, FileSelection selection, AddOptions options, CancellationToken ct) =>
            inner.AddAsync(payload, selection, options, ct);
        public Task CancelAsync(string itemRef, CancellationToken ct) => inner.CancelAsync(itemRef, ct);
        public Task<string?> GetDownloadDirectoryAsync(AddOptions options, CancellationToken ct) =>
            inner.GetDownloadDirectoryAsync(options, ct);
        public Task<IReadOnlyList<string>> GetDownloadDirectoriesAsync(CancellationToken ct) =>
            inner.GetDownloadDirectoriesAsync(ct);
    }
}
