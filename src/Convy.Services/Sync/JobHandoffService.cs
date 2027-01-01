using System.Globalization;
using Convy.Data.Entities;
using Convy.PathExpressions.Mappings;
using Convy.Services.Downloads;
using Convy.Services.Files;
using Convy.Services.Jobs;
using Convy.Services.Linking;
using Convy.Services.Placement;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Sync;

/// <summary>
/// Hands a job with an instruction off for external post-processing: stages its files into a
/// dedicated folder under <c>jobs.processing_path</c> (CoW reflink with copy fallback) and
/// transitions the release to <see cref="JobStatus.HandedOff"/> inside an atomic transaction.
/// </summary>
public sealed class JobHandoffService
{
    private readonly IJobStore _jobStore;
    private readonly IFileEntryStore _fileEntries;
    private readonly FileLinkingService _linkingService;
    private readonly PlacementTransaction _transaction;
    private readonly IOptionsMonitor<JobOptions> _jobOptions;
    private readonly ILogger<JobHandoffService> _logger;

    public JobHandoffService(
        IJobStore jobStore,
        IFileEntryStore fileEntries,
        FileLinkingService linkingService,
        PlacementTransaction transaction,
        IOptionsMonitor<JobOptions> jobOptions,
        ILogger<JobHandoffService> logger)
    {
        _jobStore = jobStore;
        _fileEntries = fileEntries;
        _linkingService = linkingService;
        _transaction = transaction;
        _jobOptions = jobOptions;
        _logger = logger;
    }

    public async Task<ProcessOutcome> HandOffAsync(
        JobRecord job,
        DownloadItem item,
        MappingRule? rule,
        PlacementTarget target,
        IReadOnlyList<string> files,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var handedOff = job with
        {
            RuleInstruction = rule?.Instruction,
            Destination = rule is null ? null : target.Directory,
        };

        var processingPath = _jobOptions.CurrentValue.ProcessingPath;
        if (string.IsNullOrWhiteSpace(processingPath))
        {
            _logger.LogInformation(
                "Job {JobId}: handed off for processing; files stay in '{SavePath}' (jobs.processing_path is not set).",
                job.JobId, item.SavePath);

            var inPlace = BuildHandedOff(job, handedOff, rule?.Name, item.SavePath, files, now);
            var committed = await _transaction.CommitJobAsync(job, inPlace, [], markProcessed: true, cancellationToken)
                .ConfigureAwait(false);
            return committed ? ProcessOutcome.Handled : ProcessOutcome.ConcurrencyConflict;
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
            stage: true,
            stateToPersist: handedOff,
            cancellationToken).ConfigureAwait(false);

        if (linkResult.Unfinished is { } stop)
        {
            return stop;
        }

        var updated = BuildHandedOff(job, handedOff, rule?.Name, directory, files, now);
        var saved = await _transaction.CommitJobAsync(job, updated, linkResult.Entries, markProcessed: true, cancellationToken)
            .ConfigureAwait(false);
        return saved ? ProcessOutcome.Handled : ProcessOutcome.ConcurrencyConflict;
    }

    private static JobRecord BuildHandedOff(
        JobRecord current,
        JobRecord handedOff,
        string? ruleName,
        string targetPath,
        IReadOnlyList<string> placedFiles,
        DateTimeOffset now) =>
        handedOff with
        {
            Status = JobStatus.HandedOff,
            Rule = ruleName,
            TargetPath = targetPath,
            Error = null,
            PlacedFiles = current.PlacedFiles is not null && current.PlacedFiles.SequenceEqual(placedFiles)
                ? current.PlacedFiles
                : placedFiles,
            UpdatedAt = now,
            CompletedAt = null,
        };
}
