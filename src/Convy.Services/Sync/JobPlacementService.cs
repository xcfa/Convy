using Convy.Infrastructure.Helpers;
using Convy.Services.Diagnostics;
using Convy.Services.Downloads;
using Convy.Services.Files;
using Convy.Services.Jobs;
using Convy.Services.Linking;
using Convy.Services.Placement;
using Convy.Services.Rules;
using Convy.Services.Webhooks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Sync;

/// <summary>
/// Places finished downloads belonging to a <see cref="JobRecord"/> according to its rule,
/// sub-path, file selection, and optional post-processing instruction. Commits file records,
/// job transitions, and download-state baselines atomically via <see cref="PlacementTransaction"/>.
/// </summary>
public sealed class JobPlacementService
{
    private readonly IFileEntryStore _fileEntries;
    private readonly FileLinkingService _linkingService;
    private readonly PlacementTransaction _transaction;
    private readonly JobHandoffService _handoff;
    private readonly IOptionsMonitor<JobOptions> _jobOptions;
    private readonly IFileSystemInspector _fileSystem;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<JobPlacementService> _logger;

    public JobPlacementService(
        IFileEntryStore fileEntries,
        FileLinkingService linkingService,
        PlacementTransaction transaction,
        JobHandoffService handoff,
        IOptionsMonitor<JobOptions> jobOptions,
        IFileSystemInspector fileSystem,
        TimeProvider timeProvider,
        ILogger<JobPlacementService> logger)
    {
        _fileEntries = fileEntries;
        _linkingService = linkingService;
        _transaction = transaction;
        _handoff = handoff;
        _jobOptions = jobOptions;
        _fileSystem = fileSystem;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<ProcessOutcome> ProcessAsync(
        IDownloader downloader,
        JobRecord job,
        RulesSnapshot rules,
        WebhookBatch webhookBatch,
        CancellationToken cancellationToken)
    {
        if (job.Status == JobStatus.Completed)
        {
            // Already completed (including after post-processing): do not re-place or re-stage
            // when the item is re-emitted (e.g. after a rules reload or restart).
            await _transaction.CommitTrackerOnlyAsync(job.Provider, job.ItemRef, cancellationToken)
                .ConfigureAwait(false);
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
            await _transaction.CommitTrackerOnlyAsync(job.Provider, job.ItemRef, cancellationToken)
                .ConfigureAwait(false);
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
        var targetState = instruction is null
            ? job with { RuleInstruction = null, Destination = null }
            : job;

        if (target.LeaveInPlace && instruction is null)
        {
            _logger.LogInformation(
                "Job {JobId}: no rule and no sub-path; files stay in '{SavePath}'.", job.JobId, item.SavePath);
            var completedInPlace = BuildCompleted(targetState, null, item.SavePath, [], now);
            var saved = await _transaction.CommitJobAsync(job, completedInPlace, [], markProcessed: true, cancellationToken)
                .ConfigureAwait(false);
            return saved ? ProcessOutcome.Handled : ProcessOutcome.ConcurrencyConflict;
        }

        if (target.ReplaceRoot
            && !SubpathValidator.IsInside(_fileSystem.GetRealPath(target.BaseDirectory!), _fileSystem.GetRealPath(target.Directory!)))
        {
            var error = $"Sub-path resolves outside '{target.BaseDirectory}'.";
            _logger.LogError("Job {JobId} failed: {Error}", job.JobId, error);
            var failed = BuildFailed(targetState, error, now);
            var saved = await _transaction.CommitJobAsync(job, failed, [], markProcessed: false, cancellationToken)
                .ConfigureAwait(false);
            return saved ? ProcessOutcome.NoMatch : ProcessOutcome.ConcurrencyConflict;
        }

        var selection = job.SelectedFiles is null ? null : new HashSet<string>(job.SelectedFiles, StringComparer.Ordinal);
        var itemRoot = PlacementPlanner.FindRoot(item.Files);
        var root = target.ReplaceRoot ? itemRoot : null;
        var wanted = PlacementHelpers.SafePaths(_logger, item, item.Files
            .Where(f => f.IsComplete && PlacementPlanner.IsInSelection(f.Path, itemRoot, selection))
            .Select(f => f.Path));

        if (wanted.Count == 0)
        {
            // Never report "completed" for a job that placed nothing.
            var error = $"None of the selected files is complete in {item.Provider}.";
            _logger.LogError("Job {JobId} failed: {Error}", job.JobId, error);
            var failed = BuildFailed(targetState, error, now);
            var saved = await _transaction.CommitJobAsync(job, failed, [], markProcessed: false, cancellationToken)
                .ConfigureAwait(false);
            return saved ? ProcessOutcome.NoMatch : ProcessOutcome.ConcurrencyConflict;
        }

        if (instruction is not null)
        {
            return await _handoff.HandOffAsync(job, item, rule, target, wanted, now, cancellationToken)
                .ConfigureAwait(false);
        }

        if (rule is not null && PlacementHelpers.IsInRuleFolder(_fileSystem, rule, item.SavePath))
        {
            _logger.LogInformation(
                "Job {JobId}: the files are already in the folder of rule {Rule}, '{RulePath}' (in '{SavePath}'); nothing to link{Note}.",
                job.JobId, rule.Name ?? rule.RawCondition, rule.OutputPath, item.SavePath,
                job.Subpath is null ? string.Empty : $", so the sub-path '{job.Subpath}' is not applied");
            var alreadyInRule = BuildCompleted(targetState, rule.Name, item.SavePath, wanted, now);
            var saved = await _transaction.CommitJobAsync(job, alreadyInRule, [], markProcessed: true, cancellationToken)
                .ConfigureAwait(false);
            return saved ? ProcessOutcome.Handled : ProcessOutcome.ConcurrencyConflict;
        }

        _logger.LogInformation("Job {JobId}: {Provider} item {ItemRef} -> {Target}", job.JobId, item.Provider, item.ItemRef, target.Directory);

        var links = PlacementPlanner.PlanLinks(wanted, target.Directory!, root);
        var linkResult = await PlacementHelpers.LinkOrRetryAsync(
            _fileEntries,
            _linkingService,
            _transaction,
            _jobOptions,
            _logger,
            job,
            item,
            links,
            now,
            stage: false,
            stateToPersist: targetState,
            cancellationToken).ConfigureAwait(false);

        if (linkResult.Unfinished is { } stop)
        {
            return stop;
        }

        var placedFiles = wanted.Select(path => PlacementPlanner.MapPath(path, root)).ToList();
        var completed = BuildCompleted(targetState, rule?.Name, target.Directory!, placedFiles, now);
        var committed = await _transaction.CommitJobAsync(job, completed, linkResult.Entries, markProcessed: true, cancellationToken)
            .ConfigureAwait(false);
        if (!committed)
        {
            return ProcessOutcome.ConcurrencyConflict;
        }

        if (linkResult.Outcome.NewlyLinked.Count > 0)
        {
            webhookBatch.AddLinked(rule?.Name, PlacementHelpers.BuildWebhookProperties(item, target.Directory!, job));
        }

        return ProcessOutcome.Handled;
    }

    private static JobRecord BuildCompleted(
        JobRecord job,
        string? ruleName,
        string targetPath,
        IReadOnlyList<string> placedFiles,
        DateTimeOffset now) =>
        job with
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

    private static JobRecord BuildFailed(JobRecord job, string error, DateTimeOffset now) =>
        job with
        {
            Status = JobStatus.Failed,
            Error = error,
            UpdatedAt = now,
            CompletedAt = now,
        };
}
