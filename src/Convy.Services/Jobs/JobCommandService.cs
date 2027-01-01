using Convy.Infrastructure.Helpers;
using Convy.Services.Downloads;
using Convy.Services.Placement;
using Convy.Services.Rules;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Jobs;

/// <summary>
/// Orchestrates job lifecycle commands: starting downloads, cancelling active or post-processing
/// jobs, and claiming/completing/failing post-processing.
/// </summary>
public sealed class JobCommandService
{
    private const int MaxErrorLength = 4096;

    private readonly IDownloaderResolver _downloaders;
    private readonly IRulesProvider _rulesProvider;
    private readonly IJobStore _store;
    private readonly JobTransitions _transitions;
    private readonly JobPreflightService _preflight;
    private readonly IFileSystemInspector _fileSystem;
    private readonly IFileLinker _fileLinker;
    private readonly IOptionsMonitor<JobOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<JobCommandService> _logger;

    public JobCommandService(
        IDownloaderResolver downloaders,
        IRulesProvider rulesProvider,
        IJobStore store,
        JobTransitions transitions,
        JobPreflightService preflight,
        IFileSystemInspector fileSystem,
        IFileLinker fileLinker,
        IOptionsMonitor<JobOptions> options,
        TimeProvider timeProvider,
        ILogger<JobCommandService> logger)
    {
        _downloaders = downloaders;
        _rulesProvider = rulesProvider;
        _store = store;
        _transitions = transitions;
        _preflight = preflight;
        _fileSystem = fileSystem;
        _fileLinker = fileLinker;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public Task<StartJobResult> StartAsync(StartJobRequest request, CancellationToken cancellationToken) =>
        StartAsync([request], cancellationToken);

    public async Task<StartJobResult> StartAsync(IReadOnlyList<StartJobRequest> requests, CancellationToken cancellationToken)
    {
        var rules = _rulesProvider.GetCurrent();
        var prepared = await _preflight.PrepareAllAsync(requests, rules, cancellationToken).ConfigureAwait(false);

        var started = new List<(PreparedRelease Release, JobRecord Record, PlacementForecast Forecast)>();
        var failed = new List<FailedRelease>();
        Exception? firstFailure = null;

        foreach (var release in prepared)
        {
            try
            {
                started.Add(await AddAsync(release, rules, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "{Provider} did not accept '{Title}'.", release.Downloader.Provider, release.Request.Title);
                failed.Add(new FailedRelease(release.Request, ex.Message));
                firstFailure ??= ex;
            }
        }

        if (started.Count == 0)
        {
            var failureCode = firstFailure is ConvyRequestException req ? req.Code : ConvyErrorCode.DownloaderError;
            var failureDetails = firstFailure is ConvyRequestException reqDetails ? reqDetails.Details : null;
            throw new ConvyRequestException(
                failureCode,
                "No release could be added: " + string.Join("; ", failed.Select(f => $"{f.Request.Title}: {f.Error}")),
                firstFailure,
                failureDetails);
        }

        var job = await _transitions.CreateGroupAsync(started.Select(s => s.Record).ToList(), cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Job {JobId} started: {Title} ({Count} release(s)).", job.JobId, job.Title, job.Releases.Count);

        return new StartJobResult(
            job,
            started.Select((s, i) => new StartedRelease(
                s.Release.Request,
                job.Releases[i],
                s.Forecast.ExpectedPath,
                s.Forecast.RuleName,
                s.Forecast.CombinedInstruction)).ToList(),
            failed);
    }

    public async Task<JobState> CancelAsync(string jobId, CancellationToken cancellationToken) =>
        (await CancelWithOutcomeAsync(jobId, cancellationToken).ConfigureAwait(false)).Job;

    public async Task<CancelJobOutcome> CancelWithOutcomeAsync(string jobId, CancellationToken cancellationToken)
    {
        var job = await GetRequiredAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job.Status.IsTerminal())
        {
            throw new JobStateConflictException(
                $"Job {job.JobId} is already {job.Status.ToName()}.",
                new Dictionary<string, object?> { ["job_id"] = job.JobId, ["status"] = job.Status.ToName() });
        }

        var hadPostProcessing = false;
        var hadDownloading = false;

        try
        {
            foreach (var release in job.Releases.Where(r => !r.Status.IsTerminal()))
            {
                if (release.Status.IsPostProcessing())
                {
                    hadPostProcessing = true;
                }
                else
                {
                    hadDownloading = true;
                }

                await CancelReleaseAsync(release, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // Announce what was cancelled, even if a later release could not be stopped.
            var after = JobState.From(await _store.GetGroupAsync(job.Id, CancellationToken.None).ConfigureAwait(false));
            if (after.Status != job.Status)
            {
                await _transitions.PublishAsync(new JobStatusChange(after, job.Status), CancellationToken.None).ConfigureAwait(false);
            }
        }

        var cancelled = JobState.From(await _store.GetGroupAsync(job.Id, cancellationToken).ConfigureAwait(false));
        var cleanedUp = hadPostProcessing && TryCleanupProcessingDir(cancelled);
        _logger.LogInformation("Job {JobId} cancelled.", cancelled.JobId);
        return new CancelJobOutcome(cancelled, WasPostProcessing: hadPostProcessing && !hadDownloading, CleanedUp: cleanedUp);
    }

    public async Task<JobState> ClaimProcessingAsync(string jobId, bool force, CancellationToken cancellationToken)
    {
        var job = await GetRequiredAsync(jobId, cancellationToken).ConfigureAwait(false);
        var allowed = job.Status is JobStatus.HandedOff or JobStatus.ProcessingFailed
                      || (force && job.Status == JobStatus.Processing);
        if (!allowed)
        {
            throw new JobStateConflictException(
                job.Status == JobStatus.Processing
                    ? $"Job {job.JobId} is already being processed; pass force=true to re-claim it."
                    : $"Job {job.JobId} cannot be claimed in status '{job.Status.ToName()}'.",
                new Dictionary<string, object?> { ["job_id"] = job.JobId, ["status"] = job.Status.ToName() });
        }

        var targets = job.Releases
            .Where(r => r.Status is JobStatus.HandedOff or JobStatus.ProcessingFailed
                        || (force && r.Status == JobStatus.Processing))
            .ToList();
        if (targets.Count == 0)
        {
            throw new JobStateConflictException(
                $"Job {job.JobId} has no releases eligible for post-processing.",
                new Dictionary<string, object?> { ["job_id"] = job.JobId, ["status"] = job.Status.ToName() });
        }

        var now = _timeProvider.GetUtcNow();
        try
        {
            foreach (var release in targets)
            {
                var updated = release with
                {
                    Status = JobStatus.Processing,
                    Error = null,
                    UpdatedAt = now,
                    CompletedAt = null,
                };

                var saved = await _transitions.SaveAsync(release, updated, cancellationToken).ConfigureAwait(false);
                if (saved is null)
                {
                    throw new JobStateConflictException(
                        $"Job {job.JobId} was already modified by another caller.",
                        new Dictionary<string, object?> { ["job_id"] = job.JobId, ["status"] = job.Status.ToName() });
                }
            }
        }
        finally
        {
            var after = JobState.From(await _store.GetGroupAsync(job.Id, CancellationToken.None).ConfigureAwait(false));
            if (after.Status != job.Status)
            {
                await _transitions.PublishAsync(new JobStatusChange(after, job.Status), CancellationToken.None).ConfigureAwait(false);
            }
        }

        var claimed = JobState.From(await _store.GetGroupAsync(job.Id, cancellationToken).ConfigureAwait(false));
        _logger.LogInformation("Job {JobId} claimed for post-processing (force={Force}).", claimed.JobId, force);
        return claimed;
    }

    public async Task<ProcessingOutcome> CompleteProcessingAsync(
        string jobId, bool? cleanup, string? path, CancellationToken cancellationToken)
    {
        var job = await GetRequiredAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job.Status is not (JobStatus.Processing or JobStatus.HandedOff))
        {
            throw new JobStateConflictException(
                $"Job {job.JobId} cannot be completed in status '{job.Status.ToName()}'.",
                new Dictionary<string, object?> { ["job_id"] = job.JobId, ["status"] = job.Status.ToName() });
        }

        var targets = job.Releases
            .Where(r => r.Status is JobStatus.Processing or JobStatus.HandedOff)
            .ToList();
        if (targets.Count == 0)
        {
            throw new JobStateConflictException(
                $"Job {job.JobId} has no post-processing releases to complete.",
                new Dictionary<string, object?> { ["job_id"] = job.JobId, ["status"] = job.Status.ToName() });
        }

        var resolvedPath = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
        var shouldCleanup = cleanup ?? (resolvedPath is not null || !string.IsNullOrWhiteSpace(job.Destination));
        var now = _timeProvider.GetUtcNow();

        try
        {
            foreach (var release in targets)
            {
                var updated = release with
                {
                    Status = JobStatus.Completed,
                    TargetPath = resolvedPath ?? release.Destination ?? release.TargetPath,
                    Error = null,
                    UpdatedAt = now,
                    CompletedAt = now,
                };

                var saved = await _transitions.SaveAsync(release, updated, cancellationToken).ConfigureAwait(false);
                if (saved is null)
                {
                    throw new JobStateConflictException(
                        $"Job {job.JobId} was already modified by another caller.",
                        new Dictionary<string, object?> { ["job_id"] = job.JobId, ["status"] = job.Status.ToName() });
                }
            }
        }
        finally
        {
            var after = JobState.From(await _store.GetGroupAsync(job.Id, CancellationToken.None).ConfigureAwait(false));
            if (after.Status != job.Status)
            {
                await _transitions.PublishAsync(new JobStatusChange(after, job.Status), CancellationToken.None).ConfigureAwait(false);
            }
        }

        var completed = JobState.From(await _store.GetGroupAsync(job.Id, cancellationToken).ConfigureAwait(false));
        var cleanedUp = shouldCleanup && TryCleanupProcessingDir(completed);
        _logger.LogInformation("Job {JobId} post-processing completed (cleaned_up={CleanedUp}).", completed.JobId, cleanedUp);
        return new ProcessingOutcome(completed, cleanedUp);
    }

    public async Task<ProcessingOutcome> FailProcessingAsync(
        string jobId, string? error, bool cleanup, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            throw new ConvyRequestException(
                ConvyErrorCode.InvalidArgument,
                "error is required.",
                new Dictionary<string, object?> { ["field"] = "error" });
        }

        var job = await GetRequiredAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job.Status is not (JobStatus.Processing or JobStatus.HandedOff))
        {
            throw new JobStateConflictException(
                $"Job {job.JobId} cannot be marked failed in status '{job.Status.ToName()}'.",
                new Dictionary<string, object?> { ["job_id"] = job.JobId, ["status"] = job.Status.ToName() });
        }

        var targets = job.Releases
            .Where(r => r.Status is JobStatus.Processing or JobStatus.HandedOff)
            .ToList();
        if (targets.Count == 0)
        {
            throw new JobStateConflictException(
                $"Job {job.JobId} has no post-processing releases to fail.",
                new Dictionary<string, object?> { ["job_id"] = job.JobId, ["status"] = job.Status.ToName() });
        }

        var trimmedError = error.Trim();
        if (trimmedError.Length > MaxErrorLength)
        {
            trimmedError = trimmedError[..MaxErrorLength];
        }

        var now = _timeProvider.GetUtcNow();
        try
        {
            foreach (var release in targets)
            {
                var updated = release with
                {
                    Status = JobStatus.ProcessingFailed,
                    Error = trimmedError,
                    UpdatedAt = now,
                    CompletedAt = now,
                };

                var saved = await _transitions.SaveAsync(release, updated, cancellationToken).ConfigureAwait(false);
                if (saved is null)
                {
                    throw new JobStateConflictException(
                        $"Job {job.JobId} was already modified by another caller.",
                        new Dictionary<string, object?> { ["job_id"] = job.JobId, ["status"] = job.Status.ToName() });
                }
            }
        }
        finally
        {
            var after = JobState.From(await _store.GetGroupAsync(job.Id, CancellationToken.None).ConfigureAwait(false));
            if (after.Status != job.Status)
            {
                await _transitions.PublishAsync(new JobStatusChange(after, job.Status), CancellationToken.None).ConfigureAwait(false);
            }
        }

        var failed = JobState.From(await _store.GetGroupAsync(job.Id, cancellationToken).ConfigureAwait(false));
        var cleanedUp = cleanup && TryCleanupProcessingDir(failed);
        _logger.LogWarning("Job {JobId} post-processing failed: {Error} (cleaned_up={CleanedUp}).", failed.JobId, trimmedError, cleanedUp);
        return new ProcessingOutcome(failed, cleanedUp);
    }

    /// <summary>Adds one checked release to its downloader and forecasts its placement.</summary>
    private async Task<(PreparedRelease Release, JobRecord Record, PlacementForecast Forecast)> AddAsync(
        PreparedRelease release, RulesSnapshot rules, CancellationToken cancellationToken)
    {
        var request = release.Request;
        var downloader = release.Downloader;
        var itemRef = await downloader.AddAsync(request.Payload, request.Selection, release.Options, cancellationToken)
            .ConfigureAwait(false);

        // Forecast the placement with the item as the downloader reports it now, so the job
        // (and its first status event) already carries the expected rule and path.
        var item = await TryGetItemAsync(downloader, itemRef, cancellationToken).ConfigureAwait(false);
        var forecast = _preflight.ForecastPlacement(release, item, rules);
        var now = _timeProvider.GetUtcNow();

        var record = new JobRecord
        {
            Id = 0,
            Provider = downloader.Provider,
            ItemRef = itemRef,
            Category = request.Category,
            ClientCategory = request.ClientCategory,
            Subpath = release.Subpath,
            SelectedFiles = request.Selection.Paths?.ToList(),
            Title = request.Title,
            SizeBytes = request.SizeBytes,
            FileCount = request.FileCount,
            ResultId = request.ResultId,
            SourceId = request.SourceId,
            OriginUrl = request.OriginUrl,
            OriginQuery = request.OriginQuery,
            Metadata = request.Metadata is { Count: > 0 }
                ? new Dictionary<string, string>(request.Metadata, StringComparer.Ordinal)
                : null,
            Instruction = request.Instruction,
            // Forecast like Rule and TargetPath, so the job's events say from the start that it
            // is to be handed off; evaluated again when the files are placed.
            RuleInstruction = forecast.RuleInstruction,
            Destination = forecast.Destination,
            Status = JobStatus.Queued,
            Rule = forecast.RuleName,
            TargetPath = forecast.ExpectedPath,
            LastProgressAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        _logger.LogInformation("Added '{Title}' to {Provider} ({ItemRef}).", request.Title, downloader.Provider, itemRef);
        return (release, record, forecast);
    }

    /// <summary>
    /// Records the cancellation of one release first, then stops its download (unless it is
    /// already in post-processing, where the seeding download stays intact): once the release is
    /// final, the sync worker cannot turn the stopped download into "failed" in between. If the
    /// download cannot be stopped, the release is restored and the error rethrown.
    /// </summary>
    private async Task CancelReleaseAsync(JobRecord release, CancellationToken cancellationToken)
    {
        var isPostProcessing = release.Status.IsPostProcessing();
        IDownloader? downloader = null;
        if (!isPostProcessing)
        {
            downloader = _downloaders.FindByProvider(release.Provider)
                         ?? throw new ConvyRequestException(
                             ConvyErrorCode.DownloaderError,
                             $"Downloader '{release.Provider}' is not configured.",
                             new Dictionary<string, object?> { ["provider"] = release.Provider });
        }

        // The sync worker or a processing agent may update the release concurrently; retry on its fresh state.
        JobRecord? cancelled = null;
        for (var attempt = 0; attempt < 5 && cancelled is null; attempt++)
        {
            var now = _timeProvider.GetUtcNow();
            cancelled = await _transitions.SaveAsync(
                release, release with { Status = JobStatus.Cancelled, UpdatedAt = now, CompletedAt = now }, cancellationToken)
                .ConfigureAwait(false);

            if (cancelled is null)
            {
                release = await _store.GetAsync(release.Id, cancellationToken).ConfigureAwait(false) ?? release;
                if (release.Status.IsTerminal())
                {
                    return;
                }

                isPostProcessing = release.Status.IsPostProcessing();
            }
        }

        if (cancelled is null)
        {
            throw new InvalidOperationException($"Job {release.JobId} kept changing; cancellation was not recorded.");
        }

        if (isPostProcessing)
        {
            // Seeding download stays intact; only the post-processing stage is cancelled.
            return;
        }

        try
        {
            await downloader!.CancelAsync(release.ItemRef, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The download keeps running, so the release is not cancelled after all.
            await _transitions.SaveAsync(cancelled, release, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private bool TryCleanupProcessingDir(JobState job)
    {
        var processingPath = _options.CurrentValue.ProcessingPath;
        if (string.IsNullOrWhiteSpace(processingPath))
        {
            return false;
        }

        var baseDir = processingPath.Trim();
        var candidate = Path.Combine(baseDir, job.JobId);

        var realBase = Path.TrimEndingDirectorySeparator(_fileSystem.GetRealPath(baseDir));
        var realCandidate = Path.TrimEndingDirectorySeparator(_fileSystem.GetRealPath(candidate));

        if (string.Equals(realBase, realCandidate, StringComparison.Ordinal)
            || !SubpathValidator.IsInside(realBase, realCandidate))
        {
            _logger.LogWarning(
                "Refusing to delete processing directory '{Candidate}' for job {JobId}: outside '{Base}'.",
                candidate, job.JobId, baseDir);
            return false;
        }

        if (!_fileSystem.DirectoryExists(candidate))
        {
            return false;
        }

        try
        {
            _fileLinker.DeleteDirectory(candidate);
            _logger.LogInformation("Cleaned up processing directory '{Directory}' for job {JobId}.", candidate, job.JobId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clean up processing directory '{Directory}' for job {JobId}.", candidate, job.JobId);
            return false;
        }
    }

    private async Task<JobState> GetRequiredAsync(string jobId, CancellationToken cancellationToken)
    {
        if (!JobIds.TryParse(jobId, out var id))
        {
            throw new ConvyRequestException(
                ConvyErrorCode.InvalidArgument,
                $"'{jobId}' is not a job id (expected e.g. j_42).",
                new Dictionary<string, object?> { ["job_id"] = jobId });
        }

        var releases = await _store.GetGroupAsync(id, cancellationToken).ConfigureAwait(false);
        return releases.Count > 0
            ? JobState.From(releases)
            : throw new JobNotFoundException(jobId);
    }

    private async Task<DownloadItem?> TryGetItemAsync(IDownloader downloader, string itemRef, CancellationToken cancellationToken)
    {
        try
        {
            return await downloader.GetItemAsync(itemRef, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read {Provider} item {ItemRef} after adding it.", downloader.Provider, itemRef);
            return null;
        }
    }
}
