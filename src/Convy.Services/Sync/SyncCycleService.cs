using Convy.Services.Downloads;
using Convy.Services.Jobs;
using Convy.Services.Rules;
using Convy.Services.Storage;
using Convy.Services.Tracking;
using Convy.Services.Webhooks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Sync;

/// <summary>
/// Performs one sync cycle on demand: refreshes the routing rules, asks every downloader
/// for its items, updates the status of agent jobs, and delegates placement of finished
/// items to <see cref="JobPlacementService"/> and <see cref="ManualPlacementService"/>.
/// Downloaders are isolated from each other: one failing does not stop the others.
/// </summary>
public sealed class SyncCycleService
{
    private readonly IDownloaderResolver _downloaders;
    private readonly IRulesProvider _rulesProvider;
    private readonly IDownloadStateTracker _tracker;
    private readonly IWebhookNotifier _webhookNotifier;
    private readonly IJobStore _jobStore;
    private readonly JobTransitions _transitions;
    private readonly JobPlacementService _jobPlacement;
    private readonly ManualPlacementService _manualPlacement;
    private readonly IOptionsMonitor<JobOptions> _jobOptions;
    private readonly StorageLayoutValidator _storageValidator;
    private readonly SyncStatusTracker _syncStatus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SyncCycleService> _logger;

    private long _lastRulesVersion;
    private bool _storageCheckPending = true;
    private readonly Dictionary<(string Provider, string ItemRef), int> _manualAttempts = new();

    public SyncCycleService(
        IDownloaderResolver downloaders,
        IRulesProvider rulesProvider,
        IDownloadStateTracker tracker,
        IWebhookNotifier webhookNotifier,
        IJobStore jobStore,
        JobTransitions transitions,
        JobPlacementService jobPlacement,
        ManualPlacementService manualPlacement,
        IOptionsMonitor<JobOptions> jobOptions,
        StorageLayoutValidator storageValidator,
        SyncStatusTracker syncStatus,
        TimeProvider timeProvider,
        ILogger<SyncCycleService> logger)
    {
        _downloaders = downloaders;
        _rulesProvider = rulesProvider;
        _tracker = tracker;
        _webhookNotifier = webhookNotifier;
        _jobStore = jobStore;
        _transitions = transitions;
        _jobPlacement = jobPlacement;
        _manualPlacement = manualPlacement;
        _jobOptions = jobOptions;
        _storageValidator = storageValidator;
        _syncStatus = syncStatus;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _syncStatus.CycleStarted(_timeProvider.GetUtcNow());
        string? error = null;

        try
        {
            await RunCycleAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex is OperationCanceledException ? "Cancelled." : ex.Message;
            throw;
        }
        finally
        {
            _syncStatus.CycleFinished(_timeProvider.GetUtcNow(), error);
        }
    }

    private async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        // Capture an immutable rules snapshot once per cycle; a concurrent reload only
        // affects the next cycle, so there is no race with this run.
        var rules = _rulesProvider.GetCurrent();

        if (rules.Version != _lastRulesVersion)
        {
            // Rules changed: forget skipped items so they are re-emitted below and
            // re-evaluated against the new rules.
            await _tracker.ClearSkippedAsync(cancellationToken).ConfigureAwait(false);
            _manualAttempts.Clear();
            _lastRulesVersion = rules.Version;
            _storageCheckPending = true;
        }

        if (_storageCheckPending)
        {
            await CheckStorageAsync(rules, cancellationToken).ConfigureAwait(false);
        }

        var webhookBatch = new WebhookBatch();

        foreach (var downloader in _downloaders.All)
        {
            try
            {
                var (items, processed) = await SyncDownloaderAsync(downloader, rules, webhookBatch, cancellationToken)
                    .ConfigureAwait(false);
                _syncStatus.DownloaderSynced(new DownloaderSyncResult(
                    downloader.Provider, _timeProvider.GetUtcNow(), true, items, processed, null));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Provider} sync failed.", downloader.Provider);
                _syncStatus.DownloaderSynced(new DownloaderSyncResult(
                    downloader.Provider, _timeProvider.GetUtcNow(), false, 0, 0, ex.Message));
            }
        }

        if (webhookBatch.HasEntries)
        {
            try
            {
                await _webhookNotifier.NotifyAsync(webhookBatch, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Webhook notification failed.");
            }
        }
    }

    private async Task CheckStorageAsync(RulesSnapshot rules, CancellationToken cancellationToken)
    {
        try
        {
            // Repeat on the next cycle while a downloader could not be asked.
            _storageCheckPending = !await _storageValidator.ValidateAsync(rules, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Storage layout check failed.");
        }
    }

    /// <returns>How many items the downloader reported and how many changes were handled.</returns>
    private async Task<(int Items, int Processed)> SyncDownloaderAsync(
        IDownloader downloader, RulesSnapshot rules, WebhookBatch webhookBatch, CancellationToken cancellationToken)
    {
        var provider = downloader.Provider;

        // Jobs are read before the item list: a job created after this read had its item
        // added after it too, so it can never be mistaken for a download that vanished.
        var jobs = await _jobStore.GetPlacementJobsAsync(provider, cancellationToken).ConfigureAwait(false);
        var items = await downloader.GetItemsAsync(cancellationToken).ConfigureAwait(false);

        var changes = await _tracker.ApplyAsync(provider, items, cancellationToken).ConfigureAwait(false);
        var jobsByItem = await RefreshJobsAsync(jobs, items, cancellationToken).ConfigureAwait(false);

        // Finished job items are placed even if the tracker has seen them before (e.g. an
        // agent download that reused a torrent already in the client).
        var work = changes.ToList();
        foreach (var job in jobsByItem.Values)
        {
            if (job.Status == JobStatus.Placing && !work.Contains(job.ItemRef))
            {
                work.Add(job.ItemRef);
            }
        }

        if (work.Count == 0)
        {
            return (items.Count, 0);
        }

        // Unmatched changes may belong to a terminal (Completed/Failed) job excluded from
        // GetPlacementJobsAsync; look them up so they do not fall back to manual placement
        // after a restart or rules reload.
        var unmatched = work.Where(itemRef => !jobsByItem.ContainsKey(itemRef)).ToList();
        if (unmatched.Count > 0)
        {
            var terminalJobs = await _jobStore.GetLatestByItemRefsAsync(provider, unmatched, cancellationToken)
                .ConfigureAwait(false);
            foreach (var (itemRef, job) in terminalJobs)
            {
                jobsByItem.TryAdd(itemRef, job);
            }
        }

        _logger.LogInformation("{Count} {Provider} change(s) to process.", work.Count, provider);

        var handledCount = 0;
        var skipped = new List<string>();

        foreach (var itemRef in work)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var isJob = jobsByItem.TryGetValue(itemRef, out var job);
            var manualKey = (provider, itemRef);

            try
            {
                var outcome = isJob
                    ? await _jobPlacement.ProcessAsync(downloader, job!, rules, webhookBatch, cancellationToken).ConfigureAwait(false)
                    : await _manualPlacement.ProcessAsync(downloader, itemRef, rules, webhookBatch, cancellationToken).ConfigureAwait(false);

                switch (outcome)
                {
                    case ProcessOutcome.Handled:
                        if (!isJob)
                        {
                            _manualAttempts.Remove(manualKey);
                        }
                        handledCount++;
                        break;

                    case ProcessOutcome.NoMatch:
                        if (!isJob)
                        {
                            _manualAttempts.Remove(manualKey);
                        }
                        skipped.Add(itemRef);
                        break;

                    case ProcessOutcome.Retry:
                        if (!isJob && RecordManualFailure(provider, itemRef))
                        {
                            skipped.Add(itemRef);
                        }
                        // Otherwise neither confirmed nor skipped -> re-emitted on a later cycle.
                        break;

                    case ProcessOutcome.ConcurrencyConflict:
                        // Rolled back because another writer changed the job; do not confirm or skip.
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Isolate per item: one failure must neither abort the batch nor
                // advance this item's baseline.
                _logger.LogError(ex, "Failed to process {Provider} item {ItemRef}.", provider, itemRef);
                webhookBatch.Errors.Add(new WebhookError(itemRef, ex.Message));

                if (!isJob && RecordManualFailure(provider, itemRef))
                {
                    skipped.Add(itemRef);
                }
            }
        }

        await _tracker.MarkSkippedAsync(provider, skipped, cancellationToken).ConfigureAwait(false);

        return (items.Count, handledCount + skipped.Count);
    }

    /// <summary>
    /// Updates the status of every active job from the downloader's item list and returns
    /// the job that drives placement for each item (the newest one).
    /// </summary>
    private async Task<Dictionary<string, JobRecord>> RefreshJobsAsync(
        IReadOnlyList<JobRecord> jobs, IReadOnlyList<DownloadItem> items, CancellationToken cancellationToken)
    {
        var itemsByRef = new Dictionary<string, DownloadItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            itemsByRef.TryAdd(item.ItemRef, item);
        }

        var now = _timeProvider.GetUtcNow();
        var stalledAfter = _jobOptions.CurrentValue.StalledAfter;
        var latest = new Dictionary<string, JobRecord>(StringComparer.Ordinal);

        foreach (var job in jobs)
        {
            var current = job;

            if (!job.Status.IsTerminal() && !job.Status.IsPostProcessing())
            {
                var observation = JobStatusEvaluator.Observe(job, itemsByRef.GetValueOrDefault(job.ItemRef), now, stalledAfter);
                var updated = job with
                {
                    Status = observation.Status,
                    LastDownloadedBytes = observation.DownloadedBytes,
                    LastProgressAt = observation.LastProgressAt,
                    Error = observation.Status == JobStatus.Failed ? observation.Error : job.Error,
                };

                if (updated != job)
                {
                    updated = updated with
                    {
                        UpdatedAt = now,
                        CompletedAt = updated.Status.IsTerminal() ? now : null,
                    };

                    current = await _transitions.ApplyAsync(job, updated, cancellationToken).ConfigureAwait(false)
                              ?? await _jobStore.GetAsync(job.Id, cancellationToken).ConfigureAwait(false)
                              ?? job;
                }
            }

            if (current.Status != JobStatus.Cancelled)
            {
                latest[current.ItemRef] = current;
            }
        }

        return latest;
    }

    private bool RecordManualFailure(string provider, string itemRef)
    {
        var key = (provider, itemRef);
        var attempts = _manualAttempts.GetValueOrDefault(key) + 1;
        var maxAttempts = Math.Max(1, _jobOptions.CurrentValue.MaxPlacementAttempts);
        if (attempts >= maxAttempts)
        {
            _manualAttempts.Remove(key);
            _logger.LogWarning(
                "{Provider} item {ItemRef}: manual placement failed after {Attempts} attempt(s); marking skipped.",
                provider, itemRef, attempts);
            return true;
        }

        _manualAttempts[key] = attempts;
        return false;
    }
}
