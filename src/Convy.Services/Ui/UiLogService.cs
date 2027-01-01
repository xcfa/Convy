using System.Runtime.CompilerServices;
using Convy.Services.Diagnostics;
using Convy.Services.Jobs;

namespace Convy.Services.Ui;

/// <summary>
/// One item yielded by <see cref="UiLogService.StreamAsync"/>: either a matching log entry
/// or the end-of-snapshot readiness marker carrying the newest buffer sequence.
/// </summary>
public sealed record LogStreamItem(LogEntry? Entry, long? ReadyLastSequence)
{
    public static LogStreamItem Log(LogEntry entry) => new(entry, null);
    public static LogStreamItem Ready(long lastSequence) => new(null, lastSequence);
}

/// <summary>
/// The log entries the web UI shows, each with the job it is about. Entries written for a job
/// carry its id; those of a downloader only know the item, so the job is looked up by it.
/// </summary>
public sealed class UiLogService
{
    private const int MaxItemJobCacheSize = 2048;

    private readonly LogBuffer _buffer;
    private readonly IJobStore _jobs;

    public UiLogService(LogBuffer buffer, IJobStore jobs)
    {
        _buffer = buffer;
        _jobs = jobs;
    }

    /// <summary>
    /// Entries newer than <paramref name="after"/> at <paramref name="minimum"/> severity or above,
    /// containing <paramref name="contains"/> (in the message, logger, exception or job id) and
    /// about <paramref name="job"/> (<c>j_42</c> or <c>42</c>) when given; at most
    /// <paramref name="limit"/>, the newest ones when there are more.
    /// </summary>
    public async Task<LogPage> ReadAsync(
        long after, LogSeverity minimum, string? contains, string? job, int limit, CancellationToken cancellationToken)
    {
        var (entries, last) = _buffer.Snapshot(after);
        var wantedJob = NormalizeJobId(job);
        var text = string.IsNullOrWhiteSpace(contains) ? null : contains.Trim();
        var matching = await FilterAndEnrichAsync(entries, minimum, text, wantedJob, limit, cancellationToken)
            .ConfigureAwait(false);
        return new LogPage(matching, last);
    }

    /// <summary>
    /// Streams the initial filtered snapshot, a readiness marker with the snapshot's last sequence,
    /// and then matching live entries as they arrive in <see cref="LogBuffer"/>. Subscribes before
    /// taking the snapshot and deduplicates overlap by sequence number.
    /// </summary>
    public async IAsyncEnumerable<LogStreamItem> StreamAsync(
        long after,
        LogSeverity minimum,
        string? contains,
        string? job,
        int limit = 500,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var wantedJob = NormalizeJobId(job);
        var text = string.IsNullOrWhiteSpace(contains) ? null : contains.Trim();

        using var subscription = _buffer.Subscribe();
        var (entries, last) = _buffer.Snapshot(after);
        var initial = await FilterAndEnrichAsync(entries, minimum, text, wantedJob, limit, cancellationToken)
            .ConfigureAwait(false);

        foreach (var entry in initial)
        {
            yield return LogStreamItem.Log(entry);
        }

        yield return LogStreamItem.Ready(last);

        var lastSeen = last;
        var itemJobCache = new Dictionary<string, string>(StringComparer.Ordinal);

        await foreach (var raw in subscription.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (raw.Sequence <= lastSeen)
            {
                continue;
            }

            lastSeen = raw.Sequence;
            if (raw.Level < minimum)
            {
                continue;
            }

            var enriched = await EnrichSingleAsync(raw, itemJobCache, cancellationToken).ConfigureAwait(false);
            if (MatchesFilters(enriched, wantedJob, text))
            {
                yield return LogStreamItem.Log(enriched);
            }
        }
    }

    private async Task<List<LogEntry>> FilterAndEnrichAsync(
        IReadOnlyList<LogEntry> entries,
        LogSeverity minimum,
        string? text,
        string? wantedJob,
        int limit,
        CancellationToken cancellationToken)
    {
        var candidates = entries.Where(e => e.Level >= minimum).ToList();

        var items = candidates
            .Where(e => e.JobId is null)
            .Select(ItemRefOf)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var jobsByItem = items.Count == 0
            ? new Dictionary<string, string>()
            : await _jobs.GetJobIdsByItemAsync(items, cancellationToken).ConfigureAwait(false);

        var matching = candidates
            .Select(e => e.JobId is null && ItemRefOf(e) is { } item && jobsByItem.TryGetValue(item, out var id) ? e with { JobId = id } : e)
            .Where(e => MatchesFilters(e, wantedJob, text))
            .ToList();

        var take = Math.Clamp(limit, 1, LogBuffer.DefaultCapacity);
        return matching.Count > take ? matching.GetRange(matching.Count - take, take) : matching;
    }

    private async Task<LogEntry> EnrichSingleAsync(
        LogEntry entry, Dictionary<string, string> cache, CancellationToken cancellationToken)
    {
        if (entry.JobId is not null || ItemRefOf(entry) is not { } item)
        {
            return entry;
        }

        if (cache.TryGetValue(item, out var cachedJobId))
        {
            return entry with { JobId = cachedJobId };
        }

        var resolved = await _jobs.GetJobIdsByItemAsync([item], cancellationToken).ConfigureAwait(false);
        if (!resolved.TryGetValue(item, out var jobId))
        {
            return entry;
        }

        if (cache.Count >= MaxItemJobCacheSize)
        {
            cache.Clear();
        }

        cache[item] = jobId;
        return entry with { JobId = jobId };
    }

    private static bool MatchesFilters(LogEntry entry, string? wantedJob, string? text) =>
        (wantedJob is null || string.Equals(entry.JobId, wantedJob, StringComparison.OrdinalIgnoreCase))
        && (text is null || Matches(entry, text));

    private static string? ItemRefOf(LogEntry entry) =>
        entry.Properties?.GetValueOrDefault(LogScopes.ItemRef) as string;

    private static string? NormalizeJobId(string? job)
    {
        if (string.IsNullOrWhiteSpace(job))
        {
            return null;
        }

        var trimmed = job.Trim();
        return int.TryParse(trimmed, out var id) ? JobIds.Format(id) : trimmed;
    }

    private static bool Matches(LogEntry entry, string text) =>
        entry.Message.Contains(text, StringComparison.OrdinalIgnoreCase)
        || entry.Category?.Contains(text, StringComparison.OrdinalIgnoreCase) == true
        || entry.Exception?.Contains(text, StringComparison.OrdinalIgnoreCase) == true
        || entry.JobId?.Equals(text, StringComparison.OrdinalIgnoreCase) == true;
}
