using System.Globalization;
using Convy.Data.Context;
using Convy.Data.Entities;
using Convy.Infrastructure.Helpers;
using Convy.Services.Diagnostics;
using Convy.PathExpressions.Mappings;
using Convy.Services.Downloads;
using Convy.Services.Jobs;
using Convy.Services.Linking;
using Convy.Services.Placement;
using Convy.Services.Rules;
using Convy.Services.Storage;
using Convy.Services.Tracking;
using Convy.Services.Webhooks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Sync;

/// <summary>
/// Performs one sync cycle on demand: refreshes the routing rules, asks every downloader
/// for its items, updates the status of agent jobs, and hard-links the files of finished
/// items into their destinations. Downloaders are isolated from each other: one failing does
/// not stop the others.
/// </summary>
/// <remarks>
/// Items that belong to a job are placed according to the job (sub-path, file selection,
/// job category); every other item is placed by the rules alone, exactly as before jobs existed.
/// </remarks>
public sealed class SyncCycleService
{
    private readonly IDownloaderResolver _downloaders;
    private readonly IDbContextFactory<ConvyDbContext> _dbFactory;
    private readonly IRulesProvider _rulesProvider;
    private readonly IDownloadStateTracker _tracker;
    private readonly FileLinkingService _linkingService;
    private readonly IWebhookNotifier _webhookNotifier;
    private readonly IJobStore _jobStore;
    private readonly JobTransitions _transitions;
    private readonly IOptionsMonitor<JobOptions> _jobOptions;
    private readonly IFileSystemInspector _fileSystem;
    private readonly StorageLayoutValidator _storageValidator;
    private readonly SyncStatusTracker _syncStatus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SyncCycleService> _logger;

    private long _lastRulesVersion;
    private bool _storageCheckPending = true;
    private readonly Dictionary<(string Provider, string ItemRef), int> _manualAttempts = new();

    public SyncCycleService(
        IDownloaderResolver downloaders,
        IDbContextFactory<ConvyDbContext> dbFactory,
        IRulesProvider rulesProvider,
        IDownloadStateTracker tracker,
        FileLinkingService linkingService,
        IWebhookNotifier webhookNotifier,
        IJobStore jobStore,
        JobTransitions transitions,
        IOptionsMonitor<JobOptions> jobOptions,
        IFileSystemInspector fileSystem,
        StorageLayoutValidator storageValidator,
        SyncStatusTracker syncStatus,
        TimeProvider timeProvider,
        ILogger<SyncCycleService> logger)
    {
        _downloaders = downloaders;
        _dbFactory = dbFactory;
        _rulesProvider = rulesProvider;
        _tracker = tracker;
        _linkingService = linkingService;
        _webhookNotifier = webhookNotifier;
        _jobStore = jobStore;
        _transitions = transitions;
        _jobOptions = jobOptions;
        _fileSystem = fileSystem;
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

        await using var context = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var processed = new List<string>();
        var skipped = new List<string>();

        foreach (var itemRef in work)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var isJob = jobsByItem.TryGetValue(itemRef, out var job);
            var manualKey = (provider, itemRef);

            try
            {
                var outcome = isJob
                    ? await ProcessJobAsync(downloader, context, job!, rules, webhookBatch, cancellationToken).ConfigureAwait(false)
                    : await ProcessManualAsync(downloader, context, itemRef, rules, webhookBatch, cancellationToken).ConfigureAwait(false);

                switch (outcome)
                {
                    case ProcessOutcome.Handled:
                        if (!isJob)
                        {
                            _manualAttempts.Remove(manualKey);
                        }
                        processed.Add(itemRef);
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

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Advance the tracker baseline only after the links are durably recorded.
        await _tracker.ConfirmProcessedAsync(provider, processed, cancellationToken).ConfigureAwait(false);
        await _tracker.MarkSkippedAsync(provider, skipped, cancellationToken).ConfigureAwait(false);

        return (items.Count, processed.Count + skipped.Count);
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

    private async Task<ProcessOutcome> ProcessJobAsync(
        IDownloader downloader,
        ConvyDbContext context,
        JobRecord job,
        RulesSnapshot rules,
        WebhookBatch webhookBatch,
        CancellationToken cancellationToken)
    {
        if (job.Status == JobStatus.Completed)
        {
            return ProcessOutcome.Handled;
        }

        if (job.Status == JobStatus.Failed)
        {
            // A failed job is not placed automatically; it is re-evaluated after a rules
            // change or a restart and skipped again.
            return ProcessOutcome.NoMatch;
        }

        if (job.Status is JobStatus.HandedOff or JobStatus.Processing or JobStatus.ProcessingFailed)
        {
            // Post-processing releases are owned by the external processing loop and must not
            // be re-evaluated or re-staged on later sync cycles.
            return ProcessOutcome.Handled;
        }

        using var scope = LogScopes.Job(_logger, job);

        var item = await downloader.GetItemAsync(job.ItemRef, cancellationToken).ConfigureAwait(false);
        if (item is null || !item.IsDownloaded)
        {
            // The status refresh reports removal or a regression; nothing to place yet.
            return ProcessOutcome.Retry;
        }

        var rule = rules.ResolveRule(RuleInputs.For(item, job.ClientCategory, job.Metadata, job.SourceId));
        var target = PlacementPlanner.ResolveTarget(rule, job.Subpath, item.SavePath);
        var now = _timeProvider.GetUtcNow();
        var instruction = JobInstructions.Combine(rule?.Instruction, job.Instruction);
        if ((instruction is not null || job.EffectiveInstruction is not null) && job.Status == JobStatus.Completed)
        {
            // An instruction job that already completed post-processing must not be re-staged
            // when its item is re-emitted (e.g. after a rules reload or restart).
            return ProcessOutcome.Handled;
        }

        if (instruction is null)
        {
            // Placed by the rule after all (the rule changed since the forecast): no hand-off.
            job = job with { RuleInstruction = null, Destination = null };
        }

        if (target.LeaveInPlace && instruction is null)
        {
            _logger.LogInformation(
                "Job {JobId}: no rule and no sub-path; files stay in '{SavePath}'.", job.JobId, item.SavePath);
            await CompleteJobAsync(job, null, item.SavePath, [], now, cancellationToken).ConfigureAwait(false);
            return ProcessOutcome.Handled;
        }

        if (target.ReplaceRoot
            && !SubpathValidator.IsInside(_fileSystem.GetRealPath(target.BaseDirectory!), _fileSystem.GetRealPath(target.Directory!)))
        {
            await FailJobAsync(job, $"Sub-path resolves outside '{target.BaseDirectory}'.", now, cancellationToken)
                .ConfigureAwait(false);
            return ProcessOutcome.NoMatch;
        }

        var selection = job.SelectedFiles is null ? null : new HashSet<string>(job.SelectedFiles, StringComparer.Ordinal);
        var itemRoot = PlacementPlanner.FindRoot(item.Files);
        var root = target.ReplaceRoot ? itemRoot : null;
        var wanted = SafePaths(item, item.Files
            .Where(f => f.IsComplete && PlacementPlanner.IsInSelection(f.Path, itemRoot, selection))
            .Select(f => f.Path));

        if (wanted.Count == 0)
        {
            // Never report "completed" for a job that placed nothing.
            await FailJobAsync(job, $"None of the selected files is complete in {item.Provider}.", now, cancellationToken)
                .ConfigureAwait(false);
            return ProcessOutcome.NoMatch;
        }

        if (instruction is not null)
        {
            return await HandOffAsync(context, job, item, rule, target, wanted, now, cancellationToken).ConfigureAwait(false);
        }

        if (rule is not null && IsInRuleFolder(rule, item.SavePath))
        {
            _logger.LogInformation(
                "Job {JobId}: the files are already in the folder of rule {Rule}, '{RulePath}' (in '{SavePath}'); nothing to link{Note}.",
                job.JobId, rule.Name ?? rule.RawCondition, rule.OutputPath, item.SavePath,
                job.Subpath is null ? string.Empty : $", so the sub-path '{job.Subpath}' is not applied");
            await CompleteJobAsync(job, rule.Name, item.SavePath, wanted, now, cancellationToken).ConfigureAwait(false);
            return ProcessOutcome.Handled;
        }

        _logger.LogInformation("Job {JobId}: {Provider} item {ItemRef} -> {Target}", job.JobId, item.Provider, item.ItemRef, target.Directory);

        var links = PlacementPlanner.PlanLinks(wanted, target.Directory!, root);
        var (outcome, unfinished) = await LinkOrRetryAsync(context, job, item, links, now, cancellationToken).ConfigureAwait(false);
        if (unfinished is { } stop)
        {
            return stop;
        }

        var placedFiles = wanted.Select(path => PlacementPlanner.MapPath(path, root)).ToList();
        await CompleteJobAsync(job, rule?.Name, target.Directory!, placedFiles, now, cancellationToken).ConfigureAwait(false);

        if (outcome.NewlyLinked.Count > 0)
        {
            webhookBatch.AddLinked(rule?.Name, BuildWebhookProperties(item, target.Directory!, job));
        }

        return ProcessOutcome.Handled;
    }

    /// <summary>
    /// Hands a job with an instruction off for processing by an agent: its files are staged
    /// (CoW reflink with copy fallback) into its own folder under <c>jobs.processing_path</c>
    /// (<c>&lt;job_id&gt;</c> for a single release, <c>&lt;job_id&gt;/&lt;release_id&gt;</c> for
    /// multi-release jobs; left where the downloader put them without one), and the release
    /// transitions to <see cref="JobStatus.HandedOff"/>. The rule's folder becomes the destination
    /// reported in the <c>job_status</c> webhook, API, and MCP tools.
    /// </summary>
    private async Task<ProcessOutcome> HandOffAsync(
        ConvyDbContext context,
        JobRecord job,
        DownloadItem item,
        MappingRule? rule,
        PlacementTarget target,
        IReadOnlyList<string> files,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var handedOff = job with { RuleInstruction = rule?.Instruction, Destination = rule is null ? null : target.Directory };

        var processingPath = _jobOptions.CurrentValue.ProcessingPath;
        if (string.IsNullOrWhiteSpace(processingPath))
        {
            _logger.LogInformation(
                "Job {JobId}: handed off for processing; files stay in '{SavePath}' (jobs.processing_path is not set).",
                job.JobId, item.SavePath);
            await HandOffJobAsync(job, handedOff, rule?.Name, item.SavePath, files, now, cancellationToken).ConfigureAwait(false);
            return ProcessOutcome.Handled;
        }

        var groupId = job.GroupId == 0 ? job.Id : job.GroupId;
        var group = await _jobStore.GetGroupAsync(groupId, cancellationToken).ConfigureAwait(false);
        var directory = group.Count > 1
            ? Path.Combine(processingPath.Trim(), job.JobId, job.Id.ToString(CultureInfo.InvariantCulture))
            : Path.Combine(processingPath.Trim(), job.JobId);

        _logger.LogInformation(
            "Job {JobId}: {Provider} item {ItemRef} handed off for processing in {Directory}; destination {Destination}.",
            job.JobId, item.Provider, item.ItemRef, directory, handedOff.Destination ?? "none");

        var links = PlacementPlanner.PlanLinks(files, directory, null);
        var (_, unfinished) = await LinkOrRetryAsync(context, job, item, links, now, cancellationToken, stage: true, stateToPersist: handedOff).ConfigureAwait(false);
        if (unfinished is { } stop)
        {
            return stop;
        }

        await HandOffJobAsync(job, handedOff, rule?.Name, directory, files, now, cancellationToken).ConfigureAwait(false);
        return ProcessOutcome.Handled;
    }

    /// <summary>
    /// Links (or stages via CoW reflink/copy) what is not placed yet. When something fails, the
    /// attempt is counted and the job fails after <c>jobs.max_placement_attempts</c>;
    /// <c>Unfinished</c> then says how the caller should report the item.
    /// </summary>
    private async Task<(LinkOutcome Outcome, ProcessOutcome? Unfinished)> LinkOrRetryAsync(
        ConvyDbContext context,
        JobRecord job,
        DownloadItem item,
        IReadOnlyList<PlannedLink> links,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        bool stage = false,
        JobRecord? stateToPersist = null)
    {
        // A file counts as placed only when it is linked to this very destination: the item
        // may have been placed elsewhere before (manually, by a rule) and is placed again here.
        var alreadyLinked = await LoadLinkedTargetsAsync(context, item.Provider, item.ItemRef, cancellationToken).ConfigureAwait(false);
        var pending = links.Where(l => !alreadyLinked.Contains((l.Source, l.Destination))).ToList();

        var outcome = stage
            ? _linkingService.StagePlanned(item.SavePath, pending)
            : _linkingService.LinkPlanned(item.SavePath, pending);
        RecordLinks(context, item, pending, outcome);

        if (outcome.AllLinked)
        {
            return (outcome, null);
        }

        var persisted = stateToPersist ?? job;
        var attempts = job.PlacementAttempts + 1;
        var maxAttempts = _jobOptions.CurrentValue.MaxPlacementAttempts;
        var reason = outcome.Errors.Count > 0
            ? string.Join("; ", outcome.Errors.Distinct())
            : MissingReason(item, outcome.Missing);

        _logger.LogWarning(
            "Job {JobId}: placement attempt {Attempt} of {MaxAttempts} failed: {Reason}", job.JobId, attempts, maxAttempts, reason);

        if (attempts >= maxAttempts)
        {
            await FailJobAsync(job, $"Placement failed after {attempts} attempt(s): {reason}", now, cancellationToken)
                .ConfigureAwait(false);
            return (outcome, ProcessOutcome.NoMatch);
        }

        await _transitions.ApplyAsync(
            job, persisted with { PlacementAttempts = attempts, Error = reason, UpdatedAt = now }, cancellationToken)
            .ConfigureAwait(false);
        return (outcome, ProcessOutcome.Retry);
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

    private async Task<ProcessOutcome> ProcessManualAsync(
        IDownloader downloader,
        ConvyDbContext context,
        string itemRef,
        RulesSnapshot rules,
        WebhookBatch webhookBatch,
        CancellationToken cancellationToken)
    {
        var provider = downloader.Provider;

        var item = await downloader.GetItemAsync(itemRef, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            _logger.LogWarning("{Provider} item {ItemRef} info unavailable; will retry.", provider, itemRef);
            return ProcessOutcome.Retry;
        }

        var rule = rules.ResolveRule(RuleInputs.For(item));
        if (rule is null)
        {
            _logger.LogDebug("No rule matched {Provider} item {ItemRef}; marking skipped.", provider, itemRef);
            return ProcessOutcome.NoMatch;
        }

        var targetPath = rule.OutputPath;

        if (string.IsNullOrEmpty(item.SavePath))
        {
            _logger.LogWarning("{Provider} item {ItemRef} has no save path yet; will retry.", provider, itemRef);
            return ProcessOutcome.Retry;
        }

        if (IsInRuleFolder(rule, item.SavePath))
        {
            return await RecordInPlaceAsync(context, item, rule, webhookBatch, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("{Provider} item {ItemRef} -> {Target}", provider, itemRef, targetPath);

        var alreadyLinked = await LoadLinkedAsync(context, provider, itemRef, cancellationToken).ConfigureAwait(false);

        // Only hand the linker the complete, selected files we haven't linked yet.
        var pending = SafePaths(item, item.Files
            .Where(f => f.IsComplete)
            .Select(f => f.Path)
            .Where(path => !alreadyLinked.Contains(path)));

        var links = PlacementPlanner.PlanLinks(pending, targetPath, stripRoot: null);
        var outcome = _linkingService.LinkPlanned(item.SavePath, links);
        RecordLinks(context, item, links, outcome);

        if (outcome.MissingSources > 0)
        {
            _logger.LogWarning(
                "{Provider} item {ItemRef}: {Missing} file(s) not found under '{SavePath}' inside the container. " +
                "Is the download path mounted here at the same absolute path? Will retry.",
                provider, itemRef, outcome.MissingSources, item.SavePath);
        }

        if (!outcome.AllLinked)
        {
            return ProcessOutcome.Retry;
        }

        webhookBatch.AddLinked(rule.Name, BuildWebhookProperties(item, targetPath));
        return ProcessOutcome.Handled;
    }

    private Task HandOffJobAsync(
        JobRecord current, JobRecord handedOff, string? ruleName, string targetPath, IReadOnlyList<string> placedFiles,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var updated = handedOff with
        {
            Status = JobStatus.HandedOff,
            Rule = ruleName,
            TargetPath = targetPath,
            Error = null,
            PlacedFiles = current.PlacedFiles is not null && current.PlacedFiles.SequenceEqual(placedFiles) ? current.PlacedFiles : placedFiles,
            UpdatedAt = now,
            CompletedAt = null,
        };

        return _transitions.ApplyAsync(current, updated, cancellationToken);
    }

    private Task CompleteJobAsync(
        JobRecord job, string? ruleName, string targetPath, IReadOnlyList<string> placedFiles,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var completed = job with
        {
            Status = JobStatus.Completed,
            Rule = ruleName,
            TargetPath = targetPath,
            Error = null,
            // Keep the stored list when nothing changed, so placing again is not an update.
            PlacedFiles = job.PlacedFiles is not null && job.PlacedFiles.SequenceEqual(placedFiles) ? job.PlacedFiles : placedFiles,
            UpdatedAt = job.Status == JobStatus.Completed && job.TargetPath == targetPath ? job.UpdatedAt : now,
            CompletedAt = job.CompletedAt ?? now,
        };

        return _transitions.ApplyAsync(job, completed, cancellationToken);
    }

    private Task FailJobAsync(JobRecord job, string error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        _logger.LogError("Job {JobId} failed: {Error}", job.JobId, error);
        return _transitions.ApplyAsync(
            job, job with { Status = JobStatus.Failed, Error = error, UpdatedAt = now, CompletedAt = now }, cancellationToken);
    }

    private static async Task<HashSet<string>> LoadLinkedAsync(
        ConvyDbContext context, string provider, string itemRef, CancellationToken cancellationToken) =>
        (await context.FileEntries
            .Where(x => x.Provider == provider && x.InfoHash == itemRef)
            .Select(x => x.FilePath)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false)).ToHashSet();

    private static async Task<HashSet<(string FilePath, string TargetPath)>> LoadLinkedTargetsAsync(
        ConvyDbContext context, string provider, string itemRef, CancellationToken cancellationToken) =>
        (await context.FileEntries
            .Where(x => x.Provider == provider && x.InfoHash == itemRef)
            .Select(x => new { x.FilePath, x.TargetPath })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
        .Select(x => (x.FilePath, x.TargetPath))
        .ToHashSet();

    /// <summary>
    /// Drops paths that would leave the save or target directory (<c>..</c> in a name a
    /// downloader reported, e.g. a Soulseek folder); they are never linked.
    /// </summary>
    private List<string> SafePaths(DownloadItem item, IEnumerable<string> paths)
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
                _logger.LogError("{Provider} item {ItemRef}: refusing to link unsafe path '{Path}'.", item.Provider, item.ItemRef, path);
            }
        }

        return safe;
    }

    /// <summary>
    /// Whether the downloader already put the files inside the rule's folder: Convy's own OPDS
    /// downloads under the books folder, a client saving into the library. They are in place
    /// then, and a hard link would only give them a second name in the same library.
    /// </summary>
    private bool IsInRuleFolder(MappingRule rule, string savePath)
    {
        var ruleFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_fileSystem.GetRealPath(rule.OutputPath)));
        var download = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_fileSystem.GetRealPath(savePath)));
        return string.Equals(ruleFolder, download, StringComparison.Ordinal) || SubpathValidator.IsInside(ruleFolder, download);
    }

    /// <summary>
    /// A download that is already inside its rule's folder: nothing is linked, its files are
    /// recorded as placed where they are and reported in the <c>linked</c> batch once.
    /// </summary>
    private async Task<ProcessOutcome> RecordInPlaceAsync(
        ConvyDbContext context, DownloadItem item, MappingRule rule, WebhookBatch webhookBatch, CancellationToken cancellationToken)
    {
        var recorded = await LoadLinkedAsync(context, item.Provider, item.ItemRef, cancellationToken).ConfigureAwait(false);
        var fresh = SafePaths(item, item.Files
            .Where(f => f.IsComplete)
            .Select(f => f.Path)
            .Where(path => !recorded.Contains(path)));
        if (fresh.Count == 0)
        {
            return ProcessOutcome.Handled;
        }

        _logger.LogInformation(
            "{Provider} item {ItemRef} is already in the folder of rule {Rule}, '{RulePath}' (in '{SavePath}'); nothing to link.",
            item.Provider, item.ItemRef, rule.Name ?? rule.RawCondition, rule.OutputPath, item.SavePath);

        var inPlace = fresh.Select(path => new PlannedLink(path, Path.Combine(item.SavePath, path))).ToList();
        RecordLinks(context, item, inPlace, new LinkOutcome(fresh, [], AllLinked: true, []));
        webhookBatch.AddLinked(rule.Name, BuildWebhookProperties(item, item.SavePath));
        return ProcessOutcome.Handled;
    }

    private static void RecordLinks(ConvyDbContext context, DownloadItem item, IReadOnlyList<PlannedLink> links, LinkOutcome outcome)
    {
        var destinations = links.ToDictionary(l => l.Source, l => l.Destination, StringComparer.Ordinal);

        foreach (var path in outcome.NewlyLinked)
        {
            context.FileEntries.Add(new FileEntry
            {
                Provider = item.Provider,
                InfoHash = item.ItemRef,
                FilePath = path,
                TargetPath = destinations[path],
                TorrentName = item.Name,
                LinkedDate = DateTimeOffset.Now,
            });
        }
    }

    /// <summary>
    /// The per-item properties sent in the <c>linked</c> webhook batch (hash, name, category,
    /// savePath, targetPath, size, state, tags; plus job_id and provider for job items).
    /// </summary>
    private static Dictionary<string, string> BuildWebhookProperties(DownloadItem item, string targetPath, JobRecord? job = null)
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

    private enum ProcessOutcome
    {
        /// <summary>Placed (or deliberately left in place); nothing left to do.</summary>
        Handled,

        /// <summary>Matched no rule, or the job failed; skip until the rules change.</summary>
        NoMatch,

        /// <summary>Work remains (missing content / link failure); retry later.</summary>
        Retry,
    }
}
