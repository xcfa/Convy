using Convy.Services.Extensions;
using Convy.Services.Webhooks;
using Convy.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Media;

/// <summary>Outcome of one source in a search step, as reported to the agent.</summary>
public enum SourceSearchStatus
{
    Ok,
    Empty,
    Timeout,
    AuthFailed,
    Challenge,
    Error,
}

/// <summary>
/// Searches the sources of a category in batches. Each step searches the next
/// <see cref="SearchOptions.BatchSize"/> sources with every query variant in parallel,
/// merges and ranks what they found and caches it; whether to go on with
/// <c>search_next</c> is the agent's decision.
/// </summary>
public sealed class SearchService
{
    private readonly CategoryCatalog _catalog;
    private readonly ISourceRegistry _registry;
    private readonly ISearchCache _cache;
    private readonly ISourceHealth _health;
    private readonly IOptionsMonitor<SearchOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SearchService> _logger;
    private readonly object _locksGate = new();
    private readonly Dictionary<string, RefCountedLock> _searchLocks = new(StringComparer.Ordinal);

    public SearchService(
        CategoryCatalog catalog,
        ISourceRegistry registry,
        ISearchCache cache,
        ISourceHealth health,
        IOptionsMonitor<SearchOptions> options,
        TimeProvider timeProvider,
        ILogger<SearchService> logger)
    {
        _catalog = catalog;
        _registry = registry;
        _cache = cache;
        _health = health;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>Starts a search and runs its first batch.</summary>
    /// <param name="categoryId">Category id.</param>
    /// <param name="queries">Variants of the title (spelling, dashes, original title).</param>
    /// <param name="sourceIds">Sources to search instead of the category's list.</param>
    /// <param name="limit">Maximum results in this page (clamped to <c>[1, MaxResults]</c>).</param>
    /// <param name="progress">Optional progress receiver invoked as each source finishes.</param>
    /// <param name="cancellationToken">Cancellation of the request.</param>
    public async Task<SearchResponse> StartAsync(
        string categoryId,
        IReadOnlyList<string>? queries,
        IReadOnlyList<string>? sourceIds,
        int? limit = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var category = _catalog.Get(categoryId);
        var options = _options.CurrentValue;
        var variants = NormalizeQueries(queries, options.MaxQueryVariants);
        var pageSize = ClampLimit(limit, options.MaxResults);

        var all = await _registry.GetSourcesAsync(cancellationToken).ConfigureAwait(false);
        var (selected, rejected) = SelectSources(category, sourceIds, all);
        if (selected.Count == 0 && rejected.Count == 0)
        {
            throw new ConvyRequestException(
                ConvyErrorCode.NoSources,
                $"No source is available for category '{category.Id}'.",
                new Dictionary<string, object?> { ["category"] = category.Id });
        }

        await _cache.PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);

        var session = new SearchSession(
            CacheIds.NewSearchId(),
            category.Id,
            variants,
            selected.Select(s => s.Id).ToList(),
            NextSourceIndex: 0,
            _timeProvider.GetUtcNow() + TimeSpan.FromHours(options.CacheTtlHours));
        await _cache.CreateSessionAsync(session, cancellationToken).ConfigureAwait(false);

        var response = await RunBatchAsync(session, category, pageSize, requestedOffset: 0, progress, cancellationToken).ConfigureAwait(false);

        // Sources the agent asked for that do not exist (or are disabled) are reported, not hidden.
        var unknown = rejected.Select(id => new SourceSearchStatusDto(id, "error", 0, "Unknown or disabled source."));
        return response with { Sources = response.Sources.Concat(unknown).ToList() };
    }

    /// <summary>
    /// Pages through cached results of an earlier search, or runs its next batch of sources.
    /// Concurrent calls for the same <paramref name="searchId"/> are serialized and guarded by
    /// an atomic CAS update on <see cref="SearchSession.NextSourceIndex"/>.
    /// </summary>
    public async Task<SearchResponse> NextAsync(
        string searchId,
        int? offset = null,
        int? limit = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (offset is < 0)
        {
            throw new ConvyRequestException(
                ConvyErrorCode.InvalidArgument,
                "offset must be 0 or greater.",
                new Dictionary<string, object?> { ["offset"] = offset });
        }

        await using var _ = await AcquireSearchLockAsync(searchId, cancellationToken).ConfigureAwait(false);

        var session = await _cache.GetSessionAsync(searchId, cancellationToken).ConfigureAwait(false)
                      ?? throw new ConvyRequestException(
                          ConvyErrorCode.Expired,
                          $"Search '{searchId}' is unknown or expired; start a new search.",
                          new Dictionary<string, object?> { ["search_id"] = searchId });

        var options = _options.CurrentValue;
        var pageSize = ClampLimit(limit, options.MaxResults);
        var cached = RankCached(await _cache.GetSessionResultsAsync(session.Id, cancellationToken).ConfigureAwait(false), session);

        if (offset is { } requestedOffset && requestedOffset < cached.Count)
        {
            var slice = cached.Skip(requestedOffset).Take(pageSize).ToList();
            int? nextOffset = requestedOffset + slice.Count < cached.Count ? requestedOffset + slice.Count : null;
            var hasMoreSources = session.NextSourceIndex < session.Sources.Count;
            var hasMore = nextOffset is not null || hasMoreSources;
            var note = BuildPaginationNote(slice.Count, cached.Count, requestedOffset, nextOffset, hasMoreSources);

            return new SearchResponse(
                session.Id,
                slice.Select(ToDto).ToList(),
                [],
                slice.Count,
                cached.Count,
                requestedOffset,
                nextOffset,
                hasMore,
                hasMoreSources,
                note);
        }

        if (session.NextSourceIndex >= session.Sources.Count)
        {
            var finalOffset = offset ?? cached.Count;
            return new SearchResponse(
                session.Id,
                [],
                [],
                0,
                cached.Count,
                finalOffset,
                null,
                HasMore: false,
                HasMoreSources: false,
                "Every source of this search has been searched.");
        }

        var category = _catalog.Get(session.Category);
        return await RunBatchAsync(session, category, pageSize, offset, progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SearchResponse> RunBatchAsync(
        SearchSession session,
        Category category,
        int pageSize,
        int? requestedOffset,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var batchSize = Math.Max(1, options.BatchSize);
        var timeout = TimeSpan.FromSeconds(Math.Max(1, options.SourceTimeoutSeconds));

        var batch = session.Sources.Skip(session.NextSourceIndex).Take(batchSize).ToList();
        var nextIndex = session.NextSourceIndex + batch.Count;

        var available = await _registry.GetSourcesAsync(cancellationToken).ConfigureAwait(false);
        var totalSources = batch.Count;
        var completedSources = 0;

        if (totalSources > 0)
        {
            ReportProgress(progress, 0, totalSources, $"Searching {totalSources} source(s)...");
        }

        var sourceTasks = new List<Task<(SourceSearchStatusDto Status, IReadOnlyList<QueryOutcome> Outcomes)>>(batch.Count);

        foreach (var sourceId in batch)
        {
            var source = available.FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase));
            if (source is null)
            {
                var missingStatus = new SourceSearchStatusDto(sourceId, "error", 0, "The source is no longer available.");
                var done = Interlocked.Increment(ref completedSources);
                ReportProgress(progress, done, totalSources, $"{sourceId}: unavailable");
                sourceTasks.Add(Task.FromResult((missingStatus, (IReadOnlyList<QueryOutcome>)[])));
                continue;
            }

            sourceTasks.Add(SearchSourceAsync(source, session.Queries, category, timeout, progress, totalSources, () => Interlocked.Increment(ref completedSources), cancellationToken));
        }

        var batchResults = await Task.WhenAll(sourceTasks).ConfigureAwait(false);
        var statuses = batchResults.Select(r => r.Status).ToList();
        var outcomes = batchResults.SelectMany(r => r.Outcomes).ToList();

        var (newResults, previousCount, updated) = await MergeAsync(session, outcomes, cancellationToken).ConfigureAwait(false);

        var advanced = await _cache.TryAdvanceSessionAsync(session.Id, session.NextSourceIndex, nextIndex, cancellationToken).ConfigureAwait(false);
        if (!advanced)
        {
            throw new ConvyRequestException(
                ConvyErrorCode.SearchBusy,
                $"Search '{session.Id}' was advanced concurrently; retry search_next.",
                new Dictionary<string, object?> { ["search_id"] = session.Id });
        }

        await _cache.SaveResultsAsync(newResults.Concat(updated).ToList(), cancellationToken).ConfigureAwait(false);

        var total = previousCount + newResults.Count;
        var pageOffset = requestedOffset ?? previousCount;
        var skipInNew = Math.Max(0, pageOffset - previousCount);
        var page = newResults.Skip(skipInNew).Take(pageSize).ToList();
        int? nextOffset = pageOffset + page.Count < total ? pageOffset + page.Count : null;
        var hasMoreSources = nextIndex < session.Sources.Count;
        var hasMore = nextOffset is not null || hasMoreSources;
        var note = BuildPaginationNote(page.Count, total, pageOffset, nextOffset, hasMoreSources);

        return new SearchResponse(
            session.Id,
            page.Select(ToDto).ToList(),
            statuses,
            page.Count,
            total,
            pageOffset,
            nextOffset,
            hasMore,
            hasMoreSources,
            note);
    }

    private async Task<(SourceSearchStatusDto Status, IReadOnlyList<QueryOutcome> Outcomes)> SearchSourceAsync(
        IContentSource source,
        IReadOnlyList<string> queries,
        Category category,
        TimeSpan defaultTimeout,
        IProgress<OperationProgress>? progress,
        int totalSources,
        Func<int> incrementCompleted,
        CancellationToken cancellationToken)
    {
        var queryTasks = new List<Task<QueryOutcome>>(queries.Count);
        for (var q = 0; q < queries.Count; q++)
        {
            queryTasks.Add(SearchOneAsync(
                source, new SearchRequest(queries[q], category.SearchSettings), q, source.Timeout ?? defaultTimeout, cancellationToken));
        }

        var outcomes = await Task.WhenAll(queryTasks).ConfigureAwait(false);
        var status = Summarize(source.Id, outcomes);
        _health.Report(status.Id, status.Status, status.Message);

        var completed = incrementCompleted();
        ReportProgress(progress, completed, totalSources, $"{source.Name}: {status.Status} ({status.Results} result(s))");
        return (status, outcomes);
    }

    /// <summary>
    /// Merges the batch's findings: one result per identity (info hash, user + folder),
    /// carrying every source and query variant that found it. Results already cached by an
    /// earlier step of the same search are not repeated; they only gain the new sources.
    /// Every newly discovered ranked result is preserved for result-level pagination.
    /// </summary>
    private async Task<(List<CachedResult> NewResults, int PreviousCount, List<CachedResult> Updated)> MergeAsync(
        SearchSession session, IReadOnlyList<QueryOutcome> outcomes, CancellationToken cancellationToken)
    {
        // Deduplicate any duplicate cached rows by DedupKey; keep first.
        var previous = (await _cache.GetSessionResultsAsync(session.Id, cancellationToken).ConfigureAwait(false))
            .GroupBy(r => r.DedupKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var updated = new Dictionary<string, CachedResult>(StringComparer.Ordinal);
        var merged = new Dictionary<string, Candidate>(StringComparer.Ordinal);

        var priority = session.Sources
            .Select((id, index) => (id, index))
            .ToDictionary(x => x.id, x => x.index, StringComparer.OrdinalIgnoreCase);

        var findings = outcomes
            .SelectMany(o => o.Results.Select(content => (o.Source, o.QueryIndex, Content: content)))
            .OrderBy(f => priority.GetValueOrDefault(f.Source.Id, int.MaxValue))
            .ThenBy(f => f.QueryIndex);

        foreach (var (source, queryIndex, content) in findings)
        {
            var key = content.DedupKey ?? $"{source.Id}\n{content.ContentId}";
            var query = session.Queries[queryIndex];

            if (previous.TryGetValue(key, out var earlier))
            {
                var current = updated.GetValueOrDefault(key) ?? earlier;
                updated[key] = current with
                {
                    Sources = AddDistinct(current.Sources, source.Id),
                    MatchedQueries = AddDistinct(current.MatchedQueries, query),
                };
                continue;
            }

            if (merged.TryGetValue(key, out var candidate))
            {
                candidate.Add(source.Id, query, content.Availability);
            }
            else
            {
                merged[key] = new Candidate(key, source, content, query, priority.GetValueOrDefault(source.Id, int.MaxValue));
            }
        }

        var expiresAt = session.ExpiresAt;
        var ranked = merged.Values
            .OrderBy(c => c.Priority)
            .ThenByDescending(c => Rank(c.Availability))
            .ThenBy(c => c.Title, StringComparer.Ordinal)
            .ThenBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => c.ToResult(session.Id, expiresAt))
            .ToList();

        return (ranked, previous.Count, updated.Values.ToList());
    }

    private async Task<QueryOutcome> SearchOneAsync(
        IContentSource source, SearchRequest request, int queryIndex, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        // A bot check is waited for only while the search can still say which check it is.
        using var waits = CallBudget.Within(timeout);

        var results = new List<ContentInfo>();
        try
        {
            await foreach (var content in source.SearchAsync(request, deadline.Token).WithCancellation(deadline.Token).ConfigureAwait(false))
            {
                results.Add(content);
            }

            return new QueryOutcome(source, queryIndex, results, SourceSearchStatus.Ok, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new QueryOutcome(source, queryIndex, results, SourceSearchStatus.Timeout, $"No answer within {timeout.TotalSeconds:0} s.");
        }
        catch (SourceException ex)
        {
            var status = ex.Kind switch
            {
                SourceErrorKind.AuthFailed => SourceSearchStatus.AuthFailed,
                SourceErrorKind.Challenge => SourceSearchStatus.Challenge,
                _ => SourceSearchStatus.Error,
            };
            _logger.LogWarning("Source {Source} failed for '{Query}': {Message}", source.Id, request.Query, ex.Message);
            return new QueryOutcome(
                source,
                queryIndex,
                results,
                status,
                ex.Message,
                ex.ChallengeUrl?.AbsoluteUri,
                ex.ChallengeId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Source {Source} failed for '{Query}'.", source.Id, request.Query);
            return new QueryOutcome(source, queryIndex, results, SourceSearchStatus.Error, ex.Message);
        }
    }

    /// <summary>
    /// One status per source: <c>ok</c> when any variant found something; otherwise the most
    /// telling failure (challenge, auth, error, timeout); <c>empty</c> only when every variant
    /// answered without results.
    /// </summary>
    private static SourceSearchStatusDto Summarize(string sourceId, IReadOnlyList<QueryOutcome> outcomes)
    {
        // Distinct contents: the same release found by several variants counts once.
        var found = outcomes
            .SelectMany(o => o.Results)
            .Select(c => c.DedupKey ?? c.ContentId)
            .Distinct(StringComparer.Ordinal)
            .Count();
        if (found > 0)
        {
            return new SourceSearchStatusDto(sourceId, "ok", found, null);
        }

        foreach (var status in new[] { SourceSearchStatus.Challenge, SourceSearchStatus.AuthFailed, SourceSearchStatus.Error, SourceSearchStatus.Timeout })
        {
            if (outcomes.FirstOrDefault(o => o.Status == status) is { } failed)
            {
                return new SourceSearchStatusDto(
                    sourceId,
                    ToName(status),
                    0,
                    failed.Message,
                    status == SourceSearchStatus.Challenge ? failed.ChallengeUrl : null,
                    status == SourceSearchStatus.Challenge ? failed.ChallengeId : null);
            }
        }

        return new SourceSearchStatusDto(sourceId, "empty", 0, null);
    }

    public static string ToName(SourceSearchStatus status) => status switch
    {
        SourceSearchStatus.Ok => "ok",
        SourceSearchStatus.Empty => "empty",
        SourceSearchStatus.Timeout => "timeout",
        SourceSearchStatus.AuthFailed => "auth_failed",
        SourceSearchStatus.Challenge => "challenge",
        _ => "error",
    };

    private static List<string> NormalizeQueries(IReadOnlyList<string>? queries, int max)
    {
        var variants = (queries ?? [])
            .Select(q => q?.Trim() ?? string.Empty)
            .Where(q => q.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, max))
            .ToList();

        return variants.Count > 0
            ? variants
            : throw new ConvyRequestException(
                ConvyErrorCode.InvalidArgument,
                "queries must contain at least one non-empty title variant.");
    }

    /// <summary>
    /// The sources to search, in priority order: the agent's list, else the category's list,
    /// else every active source by name. Missing or disabled sources of the category are
    /// skipped with a warning; those requested by the agent are reported back.
    /// </summary>
    private (List<IContentSource> Selected, List<string> Rejected) SelectSources(
        Category category, IReadOnlyList<string>? requested, IReadOnlyList<IContentSource> all)
    {
        IContentSource? Find(string id) =>
            all.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase) && s.Status != SourceStatus.Disabled);

        var selected = new List<IContentSource>();
        var rejected = new List<string>();

        if (requested is { Count: > 0 })
        {
            foreach (var id in requested.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Find(id.Trim()) is { } source)
                    selected.Add(source);
                else
                    rejected.Add(id.Trim());
            }

            return (selected, rejected);
        }

        selected.AddRange(CategorySources.Resolve(category, all, out var skipped));
        foreach (var id in skipped)
            _logger.LogWarning("Category '{Category}' lists source '{Source}', which is missing or disabled; skipped.", category.Id, id);

        return (selected, rejected);
    }

    /// <summary>Higher is better: seeders for torrents; free slot, short queue and speed for Soulseek.</summary>
    private static double Rank(Availability a) =>
        a.Seeders
        ?? (a.FreeUploadSlot == true ? 1_000_000 : 0) - (a.QueueLength ?? 0) * 100.0 + (a.UploadSpeed ?? 0) / 1_000_000.0;

    private static IReadOnlyList<string> AddDistinct(IReadOnlyList<string> list, string value) =>
        list.Contains(value, StringComparer.OrdinalIgnoreCase) ? list : [.. list, value];

    private static SearchResultDto ToDto(CachedResult r) => new(
        r.Id,
        r.Sources,
        ProtocolNames.ToName(r.Protocol),
        r.Title,
        r.SizeBytes,
        r.FileCount,
        ToAvailabilityDto(r.Availability),
        r.MatchedQueries,
        r.Properties is { Count: > 0 } ? r.Properties : null);

    private static AvailabilityDto? ToAvailabilityDto(Availability a) =>
        a.Seeders is null && a.Leechers is null && a.FreeUploadSlot is null && a.QueueLength is null && a.UploadSpeed is null
            ? null
            : new AvailabilityDto(a.Seeders, a.Leechers, a.FreeUploadSlot, a.QueueLength, a.UploadSpeed);

    private static int ClampLimit(int? limit, int maxResults)
    {
        var max = Math.Max(1, maxResults);
        return Math.Clamp(limit ?? max, 1, max);
    }

    private static string? BuildPaginationNote(int shown, int total, int offset, int? nextOffset, bool hasMoreSources)
    {
        if (nextOffset is not null)
        {
            return $"Showing {shown} of {total} results (offset {offset}); call search_next with offset {nextOffset} for more.";
        }

        return null;
    }

    private static List<CachedResult> RankCached(IReadOnlyList<CachedResult> cached, SearchSession session)
    {
        var priority = session.Sources
            .Select((id, index) => (id, index))
            .ToDictionary(x => x.id, x => x.index, StringComparer.OrdinalIgnoreCase);

        int MinPriority(CachedResult r) =>
            r.Sources.Count == 0
                ? priority.GetValueOrDefault(r.SourceId, int.MaxValue)
                : r.Sources.Min(s => priority.GetValueOrDefault(s, int.MaxValue));

        return cached
            .GroupBy(r => r.DedupKey, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(MinPriority)
            .ThenByDescending(r => Rank(r.Availability))
            .ThenBy(r => r.Title, StringComparer.Ordinal)
            .ThenBy(r => r.DedupKey, StringComparer.Ordinal)
            .ToList();
    }

    private static void ReportProgress(IProgress<OperationProgress>? progress, double value, double? total, string? message)
    {
        if (progress is null)
        {
            return;
        }

        try
        {
            progress.Report(new OperationProgress(value, total, message));
        }
        catch
        {
            // Progress reporting must never fail the search.
        }
    }

    private async ValueTask<IAsyncDisposable> AcquireSearchLockAsync(string searchId, CancellationToken cancellationToken)
    {
        RefCountedLock entry;
        lock (_locksGate)
        {
            if (!_searchLocks.TryGetValue(searchId, out entry!))
            {
                entry = new RefCountedLock();
                _searchLocks[searchId] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleaseLockReference(searchId, entry);
            throw;
        }

        return new LockReleaser(this, searchId, entry);
    }

    private void ReleaseLockReference(string searchId, RefCountedLock entry)
    {
        lock (_locksGate)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                _searchLocks.Remove(searchId);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class RefCountedLock
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private sealed class LockReleaser(SearchService owner, string searchId, RefCountedLock entry) : IAsyncDisposable
    {
        private bool _disposed;

        public ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                entry.Semaphore.Release();
                owner.ReleaseLockReference(searchId, entry);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed record QueryOutcome(
        IContentSource Source,
        int QueryIndex,
        IReadOnlyList<ContentInfo> Results,
        SourceSearchStatus Status,
        string? Message,
        string? ChallengeUrl = null,
        string? ChallengeId = null);

    /// <summary>A result being merged; the first (highest-priority) finding defines it.</summary>
    private sealed class Candidate
    {
        private readonly IContentSource _source;
        private readonly ContentInfo _content;
        private readonly List<string> _sources;
        private readonly List<string> _queries;

        public Candidate(string key, IContentSource source, ContentInfo content, string query, int priority)
        {
            Key = key;
            _source = source;
            _content = content;
            _sources = [source.Id];
            _queries = [query];
            Priority = priority;
            Availability = content.Availability;
        }

        public string Key { get; }
        public string Title => _content.Title;
        public int Priority { get; }
        public Availability Availability { get; private set; }

        public void Add(string sourceId, string query, Availability availability)
        {
            if (!_sources.Contains(sourceId, StringComparer.OrdinalIgnoreCase))
                _sources.Add(sourceId);
            if (!_queries.Contains(query, StringComparer.OrdinalIgnoreCase))
                _queries.Add(query);
            if ((availability.Seeders ?? -1) > (Availability.Seeders ?? -1))
                Availability = Availability with { Seeders = availability.Seeders, Leechers = availability.Leechers };
        }

        public CachedResult ToResult(string searchId, DateTimeOffset expiresAt) => new()
        {
            Id = CacheIds.NewResultId(),
            SearchId = searchId,
            Protocol = _source.Protocol,
            Title = _content.Title,
            SizeBytes = _content.SizeBytes,
            FileCount = _content.FileCount,
            Availability = Availability,
            Sources = _sources,
            MatchedQueries = _queries,
            DedupKey = Key,
            SourceId = _source.Id,
            InfoUrl = _content.InfoUrl,
            ContentId = _content.ContentId,
            Properties = _content.Properties is { Count: > 0 }
                ? new Dictionary<string, string>(_content.Properties, StringComparer.Ordinal)
                : null,
            ExpiresAt = expiresAt,
        };
    }
}
