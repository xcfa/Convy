using Convy.Services.Downloads;
using Convy.Sources;

namespace Convy.Services.Jobs;

/// <summary>What to download and how to place it.</summary>
public sealed record StartJobRequest
{
    public required DownloadPayload Payload { get; init; }
    public required FileSelection Selection { get; init; }

    /// <summary>Category id from the configuration.</summary>
    public required string Category { get; init; }

    /// <summary>Client category (<c>qbittorrent_category</c>); the rules see it as <c>Category</c>.</summary>
    public string? ClientCategory { get; init; }

    /// <summary>Relative directory replacing the download's root folder; validated here.</summary>
    public string? Subpath { get; init; }

    public required string Title { get; init; }

    /// <summary>Size of the selected files in bytes, when known.</summary>
    public long? SizeBytes { get; init; }

    public int? FileCount { get; init; }
    public string? ResultId { get; init; }
    public string? SourceId { get; init; }

    /// <summary>Page of the release for a human; see <see cref="JobOrigin"/>.</summary>
    public string? OriginUrl { get; init; }

    /// <summary>The query that found the release; see <see cref="JobOrigin"/>.</summary>
    public string? OriginQuery { get; init; }

    /// <summary>What an agent should do with the files after the download; see <see cref="JobRecord.Instruction"/>.</summary>
    public string? Instruction { get; init; }

    /// <summary>Source metadata carried from the release for routing rules; <c>null</c> when none.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>A release that was added to its downloader, with the placement expected at that moment.</summary>
/// <param name="Request">What was asked for.</param>
/// <param name="Release">The stored release.</param>
/// <param name="ExpectedPath">
/// Where the files are expected to end up. A forecast: rules that depend on changing
/// properties (<c>Ratio</c>, <c>SeedingTime</c>) are evaluated again on placement.
/// </param>
/// <param name="Rule">Name of the rule expected to place the files, or <c>null</c>.</param>
/// <param name="Instruction">
/// The instructions expected to apply (the rule's, then the request's): the files are then
/// handed off for processing instead of placed. A forecast, like <paramref name="ExpectedPath"/>.
/// </param>
public sealed record StartedRelease(StartJobRequest Request, JobRecord Release, string? ExpectedPath, string? Rule, string? Instruction);

/// <summary>A release its downloader did not accept; the job was started without it.</summary>
public sealed record FailedRelease(StartJobRequest Request, string Error);

/// <summary>A started job: the releases that were added and those that were not.</summary>
public sealed record StartJobResult(JobState Job, IReadOnlyList<StartedRelease> Started, IReadOnlyList<FailedRelease> Failed)
{
    /// <summary>The expected directory: the release's, or the one containing every release's.</summary>
    public string? ExpectedPath => Started.Count == 1
        ? Started[0].ExpectedPath
        : JobState.CommonDirectory(Started.Select(s => s.ExpectedPath));

    /// <summary>The rule expected for every release, or <c>null</c> when they differ.</summary>
    public string? Rule => Started.Select(s => s.Rule).Distinct(StringComparer.Ordinal).Count() == 1 ? Started[0].Rule : null;

    /// <summary>The instructions expected for every release, or <c>null</c> when there are none or they differ.</summary>
    public string? Instruction =>
        Started.Select(s => s.Instruction).Distinct(StringComparer.Ordinal).Count() == 1 ? Started[0].Instruction : null;
}

/// <summary>A job with its live state, combined from its releases.</summary>
public sealed record JobView
{
    public required JobState Job { get; init; }

    /// <summary>Status derived from the downloaders right now (stored status for finished releases).</summary>
    public required JobStatus Status { get; init; }

    /// <summary>Completion between 0 and 1, when known.</summary>
    public double? Progress { get; init; }

    public long? DownloadedBytes { get; init; }
    public long? SpeedBytesPerSecond { get; init; }
    public string? Error { get; init; }

    /// <summary>Each release with its live state, in the job's order.</summary>
    public required IReadOnlyList<ReleaseView> Releases { get; init; }
}

/// <summary>One release of a job with its live state.</summary>
public sealed record ReleaseView
{
    public required JobRecord Release { get; init; }
    public required JobStatus Status { get; init; }
    public double? Progress { get; init; }

    /// <summary>Size reported by the downloader, when it knows the item.</summary>
    public long? TotalBytes { get; init; }

    public long? DownloadedBytes { get; init; }
    public long? SpeedBytesPerSecond { get; init; }
    public string? Error { get; init; }
}

/// <summary>Result of completing or failing post-processing on a job.</summary>
public sealed record ProcessingOutcome(JobState Job, bool CleanedUp);

/// <summary>Result of cancelling a job, including whether post-processing staging was cleaned up.</summary>
public sealed record CancelJobOutcome(JobState Job, bool WasPostProcessing, bool CleanedUp);

/// <summary>
/// Facade over <see cref="JobQueryService"/> and <see cref="JobCommandService"/>.
/// Starts, lists, cancels and manages post-processing for jobs. All MCP job tools and REST endpoints delegate here.
/// </summary>
public sealed class JobService
{
    private readonly JobQueryService _queries;
    private readonly JobCommandService _commands;

    public JobService(JobQueryService queries, JobCommandService commands)
    {
        _queries = queries;
        _commands = commands;
    }

    /// <summary>
    /// Validates the request, adds the download to its downloader right away and records a job
    /// with one release. Throws <see cref="ConvyRequestException"/> when it cannot be accepted.
    /// </summary>
    public Task<StartJobResult> StartAsync(StartJobRequest request, CancellationToken cancellationToken) =>
        _commands.StartAsync(request, cancellationToken);

    /// <summary>
    /// Starts one job made of several releases. Every release is checked first (sub-path,
    /// duplicates, size limit, free space); a problem with any of them rejects the whole
    /// request before anything is added. Releases are then added to their downloaders one by
    /// one: those a downloader refuses are reported in <see cref="StartJobResult.Failed"/> and
    /// the job is made of the rest. Throws when none could be added.
    /// </summary>
    public Task<StartJobResult> StartAsync(IReadOnlyList<StartJobRequest> requests, CancellationToken cancellationToken) =>
        _commands.StartAsync(requests, cancellationToken);

    /// <summary>
    /// Stops the downloads of the job's unfinished releases (data and created links are kept)
    /// or cancels post-processing (cleaning up the staging folder without touching seeding files)
    /// and marks them cancelled.
    /// </summary>
    public Task<JobState> CancelAsync(string jobId, CancellationToken cancellationToken) =>
        _commands.CancelAsync(jobId, cancellationToken);

    /// <summary>
    /// Cancels a job and reports whether post-processing releases were cancelled and whether
    /// the staging folder was cleaned up.
    /// </summary>
    public Task<CancelJobOutcome> CancelWithOutcomeAsync(string jobId, CancellationToken cancellationToken) =>
        _commands.CancelWithOutcomeAsync(jobId, cancellationToken);

    /// <summary>
    /// Claims a handed-off (or previously failed, or forced in-progress) job for post-processing,
    /// transitioning its post-processing releases to <see cref="JobStatus.Processing"/> with
    /// optimistic concurrency.
    /// </summary>
    public Task<JobState> ClaimProcessingAsync(string jobId, bool force, CancellationToken cancellationToken) =>
        _commands.ClaimProcessingAsync(jobId, force, cancellationToken);

    /// <summary>
    /// Marks a post-processing job (<see cref="JobStatus.Processing"/> or <see cref="JobStatus.HandedOff"/>)
    /// as <see cref="JobStatus.Completed"/> and optionally cleans up its staging directory.
    /// </summary>
    public Task<ProcessingOutcome> CompleteProcessingAsync(
        string jobId, bool? cleanup, string? path, CancellationToken cancellationToken) =>
        _commands.CompleteProcessingAsync(jobId, cleanup, path, cancellationToken);

    /// <summary>
    /// Marks a post-processing job (<see cref="JobStatus.Processing"/> or <see cref="JobStatus.HandedOff"/>)
    /// as <see cref="JobStatus.ProcessingFailed"/> with <paramref name="error"/>, optionally cleaning
    /// up its staging directory.
    /// </summary>
    public Task<ProcessingOutcome> FailProcessingAsync(
        string jobId, string? error, bool cleanup, CancellationToken cancellationToken) =>
        _commands.FailProcessingAsync(jobId, error, cleanup, cancellationToken);

    /// <summary>One job with its live state (its active releases asked of their downloaders), or <c>null</c> for an unknown id.</summary>
    public Task<JobView?> GetAsync(string jobId, CancellationToken cancellationToken) =>
        _queries.GetAsync(jobId, cancellationToken);

    /// <summary>
    /// Newest jobs first with their live state. Active releases are looked up in their
    /// downloader directly, so the result does not wait for a sync cycle.
    /// </summary>
    public Task<IReadOnlyList<JobView>> ListAsync(JobStatus? status, int? limit, CancellationToken cancellationToken) =>
        _queries.ListAsync(status, limit, cancellationToken);
}
