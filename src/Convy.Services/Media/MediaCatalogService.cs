using Convy.Services.Jobs;
using Convy.Sources;

namespace Convy.Services.Media;

/// <summary>
/// The small read/act tools: <c>get_categories</c>, <c>get_sources</c>, <c>get_jobs</c>,
/// <c>cancel_job</c>. Maps the services' models to the agent-facing responses.
/// </summary>
public sealed class MediaCatalogService
{
    private readonly CategoryCatalog _catalog;
    private readonly ISourceRegistry _registry;
    private readonly JobService _jobs;

    public MediaCatalogService(CategoryCatalog catalog, ISourceRegistry registry, JobService jobs)
    {
        _catalog = catalog;
        _registry = registry;
        _jobs = jobs;
    }

    /// <summary>Categories with the sources each one searches, in priority order.</summary>
    public async Task<CategoriesResponse> GetCategoriesAsync(CancellationToken cancellationToken)
    {
        var sources = await _registry.GetSourcesAsync(cancellationToken).ConfigureAwait(false);

        var categories = _catalog.All
            .Select(c => new CategoryDto(c.Id, c.Description, c.PathHint,
                CategorySources.Resolve(c, sources, out _).Select(s => s.Id).ToList()))
            .ToList();

        return new CategoriesResponse(categories);
    }

    public async Task<SourcesResponse> GetSourcesAsync(CancellationToken cancellationToken)
    {
        var sources = await _registry.GetSourcesAsync(cancellationToken).ConfigureAwait(false);
        return new SourcesResponse(ToDtos(sources));
    }

    /// <summary>The sources as last listed, without waiting for a listing; <c>null</c> before the first one.</summary>
    public IReadOnlyList<SourceDto>? TryGetSources() =>
        _registry.TryGetSources(out var sources) ? ToDtos(sources) : null;

    private static List<SourceDto> ToDtos(IReadOnlyList<IContentSource> sources) => sources
        .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
        .Select(s => new SourceDto(s.Id, s.Name, ProtocolNames.ToName(s.Protocol), SourceStatusNames.ToName(s.Status), s.StatusMessage))
        .ToList();

    public async Task<JobsResponse> GetJobsAsync(string? status, int? limit, CancellationToken cancellationToken)
    {
        JobStatus? filter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            filter = JobStatusNames.TryParse(status, out var parsed)
                ? parsed
                : throw new ConvyRequestException(
                    ConvyErrorCode.InvalidArgument,
                    $"Unknown status '{status}'. Use one of: {string.Join(", ", Enum.GetValues<JobStatus>().Select(s => s.ToName()))}.",
                    new Dictionary<string, object?> { ["status"] = status });
        }

        var views = await _jobs.ListAsync(filter, limit, cancellationToken).ConfigureAwait(false);
        return new JobsResponse(views.Select(ToDto).ToList());
    }

    public async Task<JobDto> GetJobAsync(string jobId, CancellationToken cancellationToken)
    {
        if (!JobIds.TryParse(jobId, out _))
        {
            throw new ConvyRequestException(
                ConvyErrorCode.InvalidArgument,
                $"'{jobId}' is not a job id (expected e.g. j_42).",
                new Dictionary<string, object?> { ["job_id"] = jobId });
        }

        var view = await _jobs.GetAsync(jobId, cancellationToken).ConfigureAwait(false)
                   ?? throw new JobNotFoundException(jobId);

        return ToDto(view);
    }

    public Task<JobsResponse> GetPendingJobsAsync(int? limit, CancellationToken cancellationToken) =>
        GetJobsAsync(JobStatus.HandedOff.ToName(), limit, cancellationToken);

    public async Task<JobDto> ClaimJobAsync(string jobId, bool force, CancellationToken cancellationToken)
    {
        var job = await _jobs.ClaimProcessingAsync(jobId, force, cancellationToken).ConfigureAwait(false);
        return ToDto(job);
    }

    public async Task<ProcessingActionResponse> CompleteJobAsync(
        string jobId, bool? cleanup, string? path, CancellationToken cancellationToken)
    {
        var outcome = await _jobs.CompleteProcessingAsync(jobId, cleanup, path, cancellationToken).ConfigureAwait(false);
        return new ProcessingActionResponse(ToDto(outcome.Job), outcome.CleanedUp);
    }

    public async Task<ProcessingActionResponse> FailJobAsync(
        string jobId, string? error, bool cleanup, CancellationToken cancellationToken)
    {
        var outcome = await _jobs.FailProcessingAsync(jobId, error, cleanup, cancellationToken).ConfigureAwait(false);
        return new ProcessingActionResponse(ToDto(outcome.Job), outcome.CleanedUp);
    }

    public async Task<CancelJobResponse> CancelJobAsync(string jobId, CancellationToken cancellationToken)
    {
        var outcome = await _jobs.CancelWithOutcomeAsync(jobId, cancellationToken).ConfigureAwait(false);
        var note = outcome.WasPostProcessing
            ? outcome.CleanedUp
                ? "Post-processing was cancelled and the staging folder was cleaned up; the seeding download was left untouched."
                : "Post-processing was cancelled; the seeding download was left untouched."
            : outcome.CleanedUp
                ? "The download was stopped and the post-processing staging folder was cleaned up; downloaded data and created links are kept."
                : "The download was stopped; downloaded data and created links are kept.";

        return new CancelJobResponse(outcome.Job.JobId, outcome.Job.Status.ToName(), note);
    }

    private static JobDto ToDto(JobState job) => new(
        job.JobId,
        job.Status.ToName(),
        job.Title,
        job.Category,
        job.Provider,
        job.Status.IsDownloadFinished() ? 1 : null,
        null,
        job.SizeBytes,
        null,
        job.TargetPath,
        job.Rule,
        job.Instruction,
        job.Destination,
        job.Error,
        job.CreatedAt,
        job.HasManyReleases
            ? job.Releases.Select(r => new JobReleaseDto(
                r.Title,
                r.Status.ToName(),
                r.Provider,
                r.Status.IsDownloadFinished() ? 1 : null,
                r.SizeBytes,
                r.TargetPath,
                r.Rule,
                r.EffectiveInstruction,
                r.Destination,
                r.Error)).ToList()
            : null);

    private static JobDto ToDto(JobView view) => new(
        view.Job.JobId,
        view.Status.ToName(),
        view.Job.Title,
        view.Job.Category,
        view.Job.Provider,
        view.Progress,
        view.DownloadedBytes,
        view.Job.SizeBytes,
        view.SpeedBytesPerSecond,
        view.Job.TargetPath,
        view.Job.Rule,
        view.Job.Instruction,
        view.Job.Destination,
        view.Error,
        view.Job.CreatedAt,
        view.Releases.Count > 1
            ? view.Releases.Select(r => new JobReleaseDto(
                r.Release.Title,
                r.Status.ToName(),
                r.Release.Provider,
                r.Progress,
                r.TotalBytes ?? r.Release.SizeBytes,
                r.Release.TargetPath,
                r.Release.Rule,
                r.Release.EffectiveInstruction,
                r.Release.Destination,
                r.Error)).ToList()
            : null);
}
