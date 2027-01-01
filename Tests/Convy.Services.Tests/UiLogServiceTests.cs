using Convy.Data.Context;
using Convy.Services.Diagnostics;
using Convy.Services.Downloads;
using Convy.Services.Jobs;
using Convy.Services.Ui;

namespace Convy.Services.Tests;

public sealed class UiLogServiceTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    private readonly TestDb _db = new();
    private readonly EfJobStore _jobs;
    private readonly LogBuffer _buffer = new();
    private readonly UiLogService _service;

    public UiLogServiceTests()
    {
        _jobs = new EfJobStore(_db);
        _service = new UiLogService(_buffer, _jobs);
    }

    public void Dispose() => _db.Dispose();

    private Task<JobRecord> AddJob(string provider, string itemRef) => _jobs.CreateAsync(new JobRecord
    {
        Id = 0,
        Provider = provider,
        ItemRef = itemRef,
        Category = "books",
        Title = itemRef,
        Status = JobStatus.Downloading,
        LastProgressAt = At,
        CreatedAt = At,
        UpdatedAt = At,
    }, CancellationToken.None);

    private void Log(string message, LogSeverity level = LogSeverity.Information, params (string Key, object? Value)[] properties) =>
        _buffer.Add(At, level, "Test", message, null, properties.ToDictionary(p => p.Key, p => p.Value));

    [Fact]
    public async Task TellsTheJobOfEveryEntryAlsoOfThoseThatOnlyKnowTheItem()
    {
        var book = await AddJob(DownloadProviders.Opds, "flibusta/b598916");
        var movie = await AddJob(DownloadProviders.QBittorrent, "abc");

        Log("Queued Dickens - Pickwick (fb2).", properties: [(LogScopes.Provider, "opds"), (LogScopes.ItemRef, "flibusta/b598916")]);
        Log("Downloaded Dickens - Pickwick.fb2 into /books/flibusta/b598916/Dickens - Pickwick.", properties: [(LogScopes.ItemRef, "flibusta/b598916")]);
        Log("Placement attempt 1 of 10 failed.", LogSeverity.Warning, (LogScopes.JobId, book.JobId), (LogScopes.ItemRef, "flibusta/b598916"));
        Log("Linked the movie.", properties: [(LogScopes.JobId, movie.JobId)]);
        Log("Sync cycle done.");

        var all = await _service.ReadAsync(0, LogSeverity.Verbose, null, null, 100, CancellationToken.None);
        Assert.Equal([book.JobId, book.JobId, book.JobId, movie.JobId, null], all.Entries.Select(e => e.JobId));

        // The story of one job, by its id or its number.
        var story = await _service.ReadAsync(0, LogSeverity.Verbose, null, book.JobId, 100, CancellationToken.None);
        Assert.Equal(3, story.Entries.Count);
        Assert.Equal(3, (await _service.ReadAsync(0, LogSeverity.Verbose, null, book.JobId[2..], 100, CancellationToken.None)).Entries.Count);
        Assert.Single((await _service.ReadAsync(0, LogSeverity.Warning, null, book.JobId, 100, CancellationToken.None)).Entries);

        // The text filter also finds entries by job id.
        Assert.Single((await _service.ReadAsync(0, LogSeverity.Verbose, movie.JobId, null, 100, CancellationToken.None)).Entries);
    }

    [Fact]
    public async Task KeepsTheStructuredProperties()
    {
        Log("Job j_7: placement attempt 2 of 10 failed.", LogSeverity.Warning, (LogScopes.JobId, "j_7"), ("Attempt", 2));

        var entry = Assert.Single((await _service.ReadAsync(0, LogSeverity.Verbose, null, null, 100, CancellationToken.None)).Entries);

        Assert.Equal("j_7", entry.JobId);
        Assert.Equal(2, entry.Properties!["Attempt"]);
    }

    [Fact]
    public async Task StreamsInitialSnapshotReadyAndLiveFilteredEntriesWithEnrichment()
    {
        var book = await AddJob(DownloadProviders.Opds, "flibusta/b598916");
        var movie = await AddJob(DownloadProviders.QBittorrent, "abc");

        Log("Debug skipped.", LogSeverity.Debug, (LogScopes.ItemRef, "flibusta/b598916"));
        Log("Snapshot matched.", LogSeverity.Information, (LogScopes.ItemRef, "flibusta/b598916"));
        Log("Other job.", LogSeverity.Information, (LogScopes.JobId, movie.JobId));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var enumerator = _service
            .StreamAsync(after: 0, LogSeverity.Information, contains: "matched", job: book.JobId[2..], limit: 100, cts.Token)
            .GetAsyncEnumerator(cts.Token);

        Assert.True(await enumerator.MoveNextAsync());
        Assert.NotNull(enumerator.Current.Entry);
        Assert.Equal("Snapshot matched.", enumerator.Current.Entry.Message);
        Assert.Equal(book.JobId, enumerator.Current.Entry.JobId);

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(3L, enumerator.Current.ReadyLastSequence);
        Assert.Equal(1, _buffer.SubscriberCount);

        var nextTask = enumerator.MoveNextAsync().AsTask();

        // These should be filtered out by level, text, or job.
        Log("Debug matched.", LogSeverity.Debug, (LogScopes.ItemRef, "flibusta/b598916"));
        Log("Wrong text.", LogSeverity.Warning, (LogScopes.ItemRef, "flibusta/b598916"));
        Log("Wrong job matched.", LogSeverity.Warning, (LogScopes.JobId, movie.JobId));
        // This should pass enrichment + all filters.
        Log("Live matched.", LogSeverity.Warning, (LogScopes.ItemRef, "flibusta/b598916"));

        Assert.True(await nextTask);
        Assert.NotNull(enumerator.Current.Entry);
        Assert.Equal("Live matched.", enumerator.Current.Entry.Message);
        Assert.Equal(book.JobId, enumerator.Current.Entry.JobId);

        await cts.CancelAsync();
        await enumerator.DisposeAsync();
        Assert.Equal(0, _buffer.SubscriberCount);
    }

    [Fact]
    public async Task StreamSubscribesBeforeSnapshotAndDeduplicatesOverlap()
    {
        var enteredLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new BlockingJobStore(enteredLookup, releaseLookup);
        var service = new UiLogService(_buffer, store);

        Log("Initial item entry.", LogSeverity.Information, (LogScopes.ItemRef, "item-1"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var enumerator = service
            .StreamAsync(after: 0, LogSeverity.Information, contains: null, job: null, limit: 100, cts.Token)
            .GetAsyncEnumerator(cts.Token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        await enteredLookup.Task;

        // Already subscribed before Snapshot completed; entries arriving now must be delivered once after Ready.
        Assert.Equal(1, _buffer.SubscriberCount);
        Log("Arrived during snapshot enrichment.", LogSeverity.Information);
        releaseLookup.SetResult();

        Assert.True(await firstMove);
        Assert.Equal((1L, "j_99"), (enumerator.Current.Entry!.Sequence, enumerator.Current.Entry.JobId));

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(1L, enumerator.Current.ReadyLastSequence);

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal((2L, "Arrived during snapshot enrichment."), (enumerator.Current.Entry!.Sequence, enumerator.Current.Entry.Message));

        await cts.CancelAsync();
        await enumerator.DisposeAsync();
        Assert.Equal(0, _buffer.SubscriberCount);
    }

    private sealed class BlockingJobStore(
        TaskCompletionSource enteredLookup,
        TaskCompletionSource releaseLookup) : IJobStore
    {
        public async Task<IReadOnlyDictionary<string, string>> GetJobIdsByItemAsync(
            IReadOnlyCollection<string> itemRefs, CancellationToken cancellationToken)
        {
            enteredLookup.TrySetResult();
            await releaseLookup.Task.WaitAsync(cancellationToken);
            return itemRefs.ToDictionary(r => r, _ => "j_99", StringComparer.Ordinal);
        }

        public Task<JobRecord> CreateAsync(JobRecord job, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRecord>> CreateGroupAsync(IReadOnlyList<JobRecord> releases, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<JobRecord?> GetAsync(int id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRecord>> GetGroupAsync(int groupId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRecord>> GetGroupAsync(ConvyDbContext db, int groupId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<JobRecord?> FindActiveAsync(string provider, string itemRef, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<IReadOnlyList<JobRecord>>> ListGroupsAsync(int limit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<JobStatus, int>> CountByStatusAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRecord>> GetPlacementJobsAsync(string provider, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, JobRecord>> GetLatestByItemRefsAsync(string provider, IReadOnlyCollection<string> itemRefs, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryUpdateAsync(JobRecord updated, JobStatus expectedStatus, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryUpdateAsync(ConvyDbContext db, JobRecord updated, JobStatus expectedStatus, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
