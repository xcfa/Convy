using Convy.Services.Downloads;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Jobs;

/// <summary>
/// Reads jobs and enriches active releases with live progress from their downloaders.
/// </summary>
public sealed class JobQueryService
{
    private const int MaxListLimit = 100;

    private readonly IDownloaderResolver _downloaders;
    private readonly IJobStore _store;
    private readonly IOptionsMonitor<JobOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<JobQueryService> _logger;

    public JobQueryService(
        IDownloaderResolver downloaders,
        IJobStore store,
        IOptionsMonitor<JobOptions> options,
        TimeProvider timeProvider,
        ILogger<JobQueryService> logger)
    {
        _downloaders = downloaders;
        _store = store;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>One job with its live state (its active releases asked of their downloaders), or <c>null</c> for an unknown id.</summary>
    public async Task<JobView?> GetAsync(string jobId, CancellationToken cancellationToken)
    {
        if (!JobIds.TryParse(jobId, out var id))
        {
            return null;
        }

        var releases = await _store.GetGroupAsync(id, cancellationToken).ConfigureAwait(false);
        return releases.Count == 0
            ? null
            : await ViewAsync(JobState.From(releases), new Dictionary<string, string>(StringComparer.Ordinal), cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Newest jobs first with their live state. Active releases are looked up in their
    /// downloader directly, so the result does not wait for a sync cycle.
    /// </summary>
    public async Task<IReadOnlyList<JobView>> ListAsync(JobStatus? status, int? limit, CancellationToken cancellationToken)
    {
        var take = Math.Clamp(limit ?? 20, 1, MaxListLimit);

        // A job's live status may differ from the stored one, so filtering happens after the
        // downloaders were asked.
        var jobs = await _store.ListGroupsAsync(status is null ? take : 500, cancellationToken).ConfigureAwait(false);

        // A downloader that failed once is not asked again for the other jobs of this list:
        // with retries each attempt can take seconds.
        var unreachable = new Dictionary<string, string>(StringComparer.Ordinal);
        var views = new List<JobView>(jobs.Count);
        foreach (var releases in jobs.Where(r => r.Count > 0))
        {
            var view = await ViewAsync(JobState.From(releases), unreachable, cancellationToken).ConfigureAwait(false);
            if (status is null || view.Status == status)
            {
                views.Add(view);
                if (views.Count == take)
                {
                    break;
                }
            }
        }

        return views;
    }

    private async Task<JobView> ViewAsync(JobState job, Dictionary<string, string> unreachable, CancellationToken cancellationToken)
    {
        var releases = new List<ReleaseView>(job.Releases.Count);
        foreach (var release in job.Releases)
        {
            releases.Add(await ViewReleaseAsync(release, unreachable, cancellationToken).ConfigureAwait(false));
        }

        if (releases.Count == 1)
        {
            var only = releases[0];
            return new JobView
            {
                Job = job,
                Status = only.Status,
                Progress = only.Progress,
                DownloadedBytes = only.DownloadedBytes,
                SpeedBytesPerSecond = only.SpeedBytesPerSecond,
                Error = only.Error,
                Releases = releases,
            };
        }

        // Progress over all releases: a release past downloading counts as fully downloaded.
        var sizes = releases.Select(r => r.TotalBytes ?? r.Release.SizeBytes).ToList();
        var done = releases
            .Select((r, i) => r.DownloadedBytes ?? (r.Status.IsDownloadFinished() ? sizes[i] ?? 0 : 0))
            .ToList();
        double? progress = sizes.All(s => s is not null) && sizes.Sum(s => s!.Value) > 0
            ? Math.Clamp((double)done.Sum() / sizes.Sum(s => s!.Value), 0, 1)
            : null;

        return new JobView
        {
            Job = job,
            Status = JobState.Combine(releases.Select(r => r.Status)),
            Progress = progress,
            DownloadedBytes = releases.Any(r => r.DownloadedBytes is not null) ? releases.Sum(r => r.DownloadedBytes ?? 0) : null,
            SpeedBytesPerSecond = releases.Any(r => r.SpeedBytesPerSecond is not null)
                ? releases.Sum(r => r.SpeedBytesPerSecond ?? 0)
                : null,
            Error = JobState.CombineErrors(releases.Select(r => (r.Release.Title, r.Error))),
            Releases = releases,
        };
    }

    private async Task<ReleaseView> ViewReleaseAsync(
        JobRecord release, Dictionary<string, string> unreachable, CancellationToken cancellationToken)
    {
        if (release.Status.IsTerminal() || release.Status.IsPostProcessing())
        {
            return new ReleaseView
            {
                Release = release,
                Status = release.Status,
                Progress = release.Status.IsDownloadFinished() ? 1 : null,
                Error = release.Error,
            };
        }

        var downloader = _downloaders.FindByProvider(release.Provider);
        if (downloader is null)
        {
            return new ReleaseView { Release = release, Status = release.Status, Error = $"Downloader '{release.Provider}' is not configured." };
        }

        if (unreachable.GetValueOrDefault(release.Provider) is { } knownError)
        {
            return new ReleaseView { Release = release, Status = release.Status, Error = knownError };
        }

        DownloadItem? item;
        var timeout = _options.CurrentValue.DownloaderQueryTimeout;
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callCts.CancelAfter(timeout);
        try
        {
            item = await downloader.GetItemAsync(release.ItemRef, callCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Timed out reading job {JobId} from {Provider} after {Timeout} s.",
                release.JobId, release.Provider, timeout.TotalSeconds);
            var error = $"{release.Provider} is unreachable: timed out after {timeout.TotalSeconds:0.#} s.";
            unreachable.TryAdd(release.Provider, error);
            return new ReleaseView { Release = release, Status = release.Status, Error = error };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read job {JobId} from {Provider}.", release.JobId, release.Provider);
            var error = $"{release.Provider} is unreachable: {ex.Message}";
            unreachable.TryAdd(release.Provider, error);
            return new ReleaseView { Release = release, Status = release.Status, Error = error };
        }

        var observation = JobStatusEvaluator.Observe(
            release, item, _timeProvider.GetUtcNow(), _options.CurrentValue.StalledAfter);

        return new ReleaseView
        {
            Release = release,
            Status = observation.Status,
            Progress = item?.Size is > 0 ? Math.Clamp((double)item.Downloaded / item.Size.Value, 0, 1) : null,
            TotalBytes = item?.Size,
            DownloadedBytes = item?.Downloaded,
            SpeedBytesPerSecond = item?.DownloadSpeed,
            Error = observation.Error ?? release.Error,
        };
    }
}
