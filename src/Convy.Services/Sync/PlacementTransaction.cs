using Convy.Data.Context;
using Convy.Data.Entities;
using Convy.Infrastructure.Helpers;
using Convy.PathExpressions.Mappings;
using Convy.Services.Downloads;
using Convy.Services.Files;
using Convy.Services.Jobs;
using Convy.Services.Linking;
using Convy.Services.Placement;
using Convy.Services.Tracking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Sync;

/// <summary>Outcome of processing one downloaded item during a sync cycle.</summary>
public enum ProcessOutcome
{
    /// <summary>Placed (or deliberately left in place / handed off); nothing left to do.</summary>
    Handled,

    /// <summary>Matched no rule, or the job failed; skip until the rules change.</summary>
    NoMatch,

    /// <summary>Work remains (missing content / link failure); retry later.</summary>
    Retry,

    /// <summary>
    /// Another writer (e.g. <c>CancelAsync</c>) modified the job before commit; the transaction
    /// was rolled back and the item must neither be confirmed processed nor marked skipped.
    /// </summary>
    ConcurrencyConflict,
}

/// <summary>
/// Persists per-item <see cref="FileEntry"/> rows, <see cref="JobRecord"/> transitions, and
/// <see cref="DownloadStateSnapshot"/> baselines inside one SQLite transaction. In-memory
/// tracker commits (<see cref="IDownloadStateTracker.CommitProcessed"/>) and job status events
/// (<see cref="JobTransitions.PublishAsync"/>) run strictly after <c>CommitAsync</c> succeeds.
/// </summary>
public sealed class PlacementTransaction
{
    private readonly IDbContextFactory<ConvyDbContext> _dbFactory;
    private readonly IFileEntryStore _fileEntries;
    private readonly JobTransitions _transitions;
    private readonly IDownloadStateTracker _tracker;

    public PlacementTransaction(
        IDbContextFactory<ConvyDbContext> dbFactory,
        IFileEntryStore fileEntries,
        JobTransitions transitions,
        IDownloadStateTracker tracker)
    {
        _dbFactory = dbFactory;
        _fileEntries = fileEntries;
        _transitions = transitions;
        _tracker = tracker;
    }

    /// <summary>
    /// Atomically persists <paramref name="fileEntries"/>, the job transition from
    /// <paramref name="current"/> to <paramref name="updated"/>, and optionally the item's
    /// processed state. Returns <c>false</c> (rolling back everything) when another writer
    /// changed the job's status first.
    /// </summary>
    public async Task<bool> CommitJobAsync(
        JobRecord current,
        JobRecord updated,
        IReadOnlyList<FileEntry> fileEntries,
        bool markProcessed,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        if (fileEntries.Count > 0)
        {
            _fileEntries.AddRange(db, fileEntries);
        }

        var transition = await _transitions.ApplyInTransactionAsync(db, current, updated, cancellationToken)
            .ConfigureAwait(false);
        if (transition.Updated is null)
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return false;
        }

        if (fileEntries.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        DownloadStateSnapshot? staged = null;
        if (markProcessed)
        {
            staged = await _tracker.StageProcessedAsync(db, current.Provider, current.ItemRef, cancellationToken)
                .ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (staged is { } snapshot)
        {
            _tracker.CommitProcessed(snapshot);
        }

        if (transition.PendingEvent is { } pendingEvent)
        {
            await _transitions.PublishAsync(pendingEvent, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Atomically persists <paramref name="fileEntries"/> and optionally the item's processed
    /// state for a manual (non-job) item.
    /// </summary>
    public async Task CommitManualAsync(
        string provider,
        string itemRef,
        IReadOnlyList<FileEntry> fileEntries,
        bool markProcessed,
        CancellationToken cancellationToken)
    {
        if (fileEntries.Count == 0 && !markProcessed)
        {
            return;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        if (fileEntries.Count > 0)
        {
            _fileEntries.AddRange(db, fileEntries);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        DownloadStateSnapshot? staged = null;
        if (markProcessed)
        {
            staged = await _tracker.StageProcessedAsync(db, provider, itemRef, cancellationToken)
                .ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (staged is { } snapshot)
        {
            _tracker.CommitProcessed(snapshot);
        }
    }

    /// <summary>
    /// Advances the persisted and in-memory processed baseline for an already-completed or
    /// post-processing item without rewriting <c>Jobs</c> or <c>FileEntries</c>.
    /// </summary>
    public Task CommitTrackerOnlyAsync(string provider, string itemRef, CancellationToken cancellationToken) =>
        CommitManualAsync(provider, itemRef, [], markProcessed: true, cancellationToken);
}

internal readonly record struct LinkStepResult(
    LinkOutcome Outcome,
    IReadOnlyList<FileEntry> Entries,
    ProcessOutcome? Unfinished);

internal static class PlacementHelpers
{
    /// <summary>
    /// Links (or stages via CoW reflink/copy) what is not placed yet. On full success, returns
    /// the newly created <see cref="FileEntry"/> rows for the caller to commit atomically with
    /// the final job transition. On failure, commits any partial entries together with the
    /// retry/failed job update and returns the resulting <see cref="ProcessOutcome"/>.
    /// </summary>
    public static async Task<LinkStepResult> LinkOrRetryAsync(
        IFileEntryStore fileEntries,
        FileLinkingService linkingService,
        PlacementTransaction transaction,
        IOptionsMonitor<JobOptions> jobOptions,
        ILogger logger,
        JobRecord current,
        DownloadItem item,
        IReadOnlyList<PlannedLink> links,
        DateTimeOffset now,
        bool stage,
        JobRecord? stateToPersist,
        CancellationToken cancellationToken)
    {
        // A file counts as placed only when it is linked to this very destination: the item
        // may have been placed elsewhere before (manually, by a rule) and is placed again here.
        var alreadyLinked = await fileEntries.GetLinkedTargetsAsync(item.Provider, item.ItemRef, cancellationToken)
            .ConfigureAwait(false);
        var pending = links.Where(l => !alreadyLinked.Contains((l.Source, l.Destination))).ToList();

        var outcome = stage
            ? linkingService.StagePlanned(item.SavePath, pending)
            : linkingService.LinkPlanned(item.SavePath, pending);
        var entries = BuildFileEntries(item, pending, outcome);

        if (outcome.AllLinked)
        {
            return new LinkStepResult(outcome, entries, Unfinished: null);
        }

        var persisted = stateToPersist ?? current;
        var attempts = current.PlacementAttempts + 1;
        var maxAttempts = jobOptions.CurrentValue.MaxPlacementAttempts;
        var reason = outcome.Errors.Count > 0
            ? string.Join("; ", outcome.Errors.Distinct())
            : MissingReason(item, outcome.Missing);

        logger.LogWarning(
            "Job {JobId}: placement attempt {Attempt} of {MaxAttempts} failed: {Reason}",
            current.JobId, attempts, maxAttempts, reason);

        if (attempts >= maxAttempts)
        {
            var error = $"Placement failed after {attempts} attempt(s): {reason}";
            logger.LogError("Job {JobId} failed: {Error}", current.JobId, error);
            var failed = persisted with
            {
                Status = JobStatus.Failed,
                Error = error,
                UpdatedAt = now,
                CompletedAt = now,
            };
            var committed = await transaction.CommitJobAsync(current, failed, entries, markProcessed: false, cancellationToken)
                .ConfigureAwait(false);
            return new LinkStepResult(outcome, [], committed ? ProcessOutcome.NoMatch : ProcessOutcome.ConcurrencyConflict);
        }

        var retried = persisted with
        {
            PlacementAttempts = attempts,
            Error = reason,
            UpdatedAt = now,
        };
        var retryCommitted = await transaction.CommitJobAsync(current, retried, entries, markProcessed: false, cancellationToken)
            .ConfigureAwait(false);
        return new LinkStepResult(outcome, [], retryCommitted ? ProcessOutcome.Retry : ProcessOutcome.ConcurrencyConflict);
    }

    public static List<FileEntry> BuildFileEntries(
        DownloadItem item, IReadOnlyList<PlannedLink> links, LinkOutcome outcome)
    {
        if (outcome.NewlyLinked.Count == 0)
        {
            return [];
        }

        var destinations = links.ToDictionary(l => l.Source, l => l.Destination, StringComparer.Ordinal);
        var entries = new List<FileEntry>(outcome.NewlyLinked.Count);

        foreach (var path in outcome.NewlyLinked)
        {
            entries.Add(new FileEntry
            {
                Provider = item.Provider,
                InfoHash = item.ItemRef,
                FilePath = path,
                TargetPath = destinations[path],
                TorrentName = item.Name,
                LinkedDate = DateTimeOffset.Now,
            });
        }

        return entries;
    }

    /// <summary>
    /// Drops paths that would leave the save or target directory (<c>..</c> in a name a
    /// downloader reported, e.g. a Soulseek folder); they are never linked.
    /// </summary>
    public static List<string> SafePaths(ILogger logger, DownloadItem item, IEnumerable<string> paths)
    {
        var safe = new List<string>();
        foreach (var path in paths)
        {
            if (PlacementPlanner.IsSafeRelativePath(path))
            {
                safe.Add(path);
            }
            else
            {
                logger.LogError(
                    "{Provider} item {ItemRef}: refusing to link unsafe path '{Path}'.",
                    item.Provider, item.ItemRef, path);
            }
        }

        return safe;
    }

    /// <summary>
    /// Whether the downloader already put the files inside the rule's folder: Convy's own OPDS
    /// downloads under the books folder, a client saving into the library. They are in place
    /// then, and a hard link would only give them a second name in the same library.
    /// </summary>
    public static bool IsInRuleFolder(IFileSystemInspector fileSystem, MappingRule rule, string savePath)
    {
        var ruleFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fileSystem.GetRealPath(rule.OutputPath)));
        var download = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fileSystem.GetRealPath(savePath)));
        return string.Equals(ruleFolder, download, StringComparison.Ordinal) || SubpathValidator.IsInside(ruleFolder, download);
    }

    /// <summary>
    /// The per-item properties sent in the <c>linked</c> webhook batch (hash, name, category,
    /// savePath, targetPath, size, state, tags; plus job_id and provider for job items).
    /// </summary>
    public static Dictionary<string, string> BuildWebhookProperties(
        DownloadItem item, string targetPath, JobRecord? job = null)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["hash"] = item.ItemRef,
            ["name"] = item.Name,
            ["category"] = item.Properties.GetValueOrDefault("Category") as string ?? "",
            ["savePath"] = item.SavePath,
            ["targetPath"] = targetPath,
            ["size"] = item.Size?.ToString() ?? "0",
            ["state"] = item.Properties.GetValueOrDefault("State") as string ?? "",
        };

        if (item.Properties.GetValueOrDefault("Tags") is IEnumerable<string> tags)
        {
            properties["tags"] = string.Join(",", tags);
        }

        if (job is not null)
        {
            properties["job_id"] = job.JobId;
            properties["provider"] = item.Provider;
            properties["category"] = job.ClientCategory ?? properties["category"];
        }

        return properties;
    }

    /// <summary>
    /// Why files of a downloaded item cannot be linked: they are gone although the downloader
    /// reports them complete, so something else took them after the download.
    /// </summary>
    private static string MissingReason(DownloadItem item, IReadOnlyList<string> missing)
    {
        const int Shown = 5;
        var names = string.Join(", ", missing.Take(Shown).Select(m => $"'{m}'"))
                    + (missing.Count > Shown ? $" and {missing.Count - Shown} more" : string.Empty);
        return $"{missing.Count} file(s) missing from '{item.SavePath}': {names}. {item.Provider} reports them downloaded, " +
               "so something else moved or deleted them after the download, e.g. an import that watches the download directory.";
    }
}
