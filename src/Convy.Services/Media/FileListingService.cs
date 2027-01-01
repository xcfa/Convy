using Convy.Services.Extensions;
using Convy.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Media;

/// <summary>
/// <c>list_files</c>: obtains a result's file list from its source (a .torrent through the
/// Prowlarr proxy, magnet metadata from the swarm, a Soulseek folder), caches it with the
/// result and renders it page by page.
/// </summary>
public sealed class FileListingService
{
    /// <summary>The configured timeout, or the source's own when it needs longer.</summary>
    private static TimeSpan Longest(TimeSpan configured, TimeSpan? source) =>
        source is { } own && own > configured ? own : configured;

    private readonly ISearchCache _cache;
    private readonly ISourceRegistry _registry;
    private readonly IOptionsMonitor<FilesOptions> _options;
    private readonly ILogger<FileListingService> _logger;

    /// <summary>Interval between periodic progress notifications while awaiting file metadata.</summary>
    public TimeSpan ProgressHeartbeatInterval { get; set; } = TimeSpan.FromSeconds(3);

    public FileListingService(
        ISearchCache cache,
        ISourceRegistry registry,
        IOptionsMonitor<FilesOptions> options,
        ILogger<FileListingService> logger)
    {
        _cache = cache;
        _registry = registry;
        _options = options;
        _logger = logger;
    }

    public async Task<ListFilesResponse> ListAsync(
        string resultId,
        string? path,
        string? glob,
        int? offset,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var result = await GetResultAsync(resultId, cancellationToken).ConfigureAwait(false);
        var listing = await GetListingAsync(result, progress, cancellationToken).ConfigureAwait(false);

        return listing is null
            ? ListFilesResponse.Timeout(result.Id)
            : FileTree.Render(result.Id, listing.Files, path, glob, offset ?? 0, _options.CurrentValue.MaxEntries);
    }

    /// <summary>A cached, unexpired result, or <see cref="ConvyRequestException"/>.</summary>
    public async Task<CachedResult> GetResultAsync(string resultId, CancellationToken cancellationToken) =>
        await _cache.GetResultAsync(resultId, cancellationToken).ConfigureAwait(false)
        ?? throw new ConvyRequestException(
            ConvyErrorCode.Expired,
            $"Result '{resultId}' is unknown or expired; search again.",
            new Dictionary<string, object?> { ["result_id"] = resultId });

    /// <summary>
    /// The result's file list from the cache or its source. Returns <c>null</c> when the
    /// source did not deliver it within <see cref="FilesOptions.MetadataTimeoutSeconds"/>;
    /// the attempt is abandoned then, nothing keeps loading in the background.
    /// </summary>
    public async Task<FileListing?> GetListingAsync(
        CachedResult result,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (await _cache.GetListingAsync(result.Id, cancellationToken).ConfigureAwait(false) is { } cached)
        {
            ReportProgress(progress, 1, 1, $"Loaded cached file list ({cached.Files.Count} file(s)).");
            return cached;
        }

        var source = await _registry.FindAsync(result.SourceId, cancellationToken).ConfigureAwait(false)
                     ?? throw new ConvyRequestException(
                         ConvyErrorCode.SourceUnavailable,
                         $"Source '{result.SourceId}' of this result is no longer available.",
                         new Dictionary<string, object?> { ["source_id"] = result.SourceId });

        var timeout = Longest(TimeSpan.FromSeconds(Math.Max(1, _options.CurrentValue.MetadataTimeoutSeconds)), source.Timeout);
        var totalSeconds = Math.Round(timeout.TotalSeconds, 1);
        ReportProgress(progress, 0, totalSeconds, $"Fetching file list for '{result.Title}' from {source.Name}...");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var waits = CallBudget.Within(timeout);

        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var heartbeatTask = progress is not null
            ? RunHeartbeatAsync(progress, result.Title, source.Name, timeout, heartbeatCts.Token)
            : Task.CompletedTask;

        FileListing listing;
        try
        {
            listing = await source.ListFilesAsync(result.ContentId, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("File list of {ResultId} ({Title}) not received within {Timeout} s.", result.Id, result.Title, timeout.TotalSeconds);
            ReportProgress(progress, totalSeconds, totalSeconds, $"Timed out fetching file list from {source.Name}.");
            return null;
        }
        catch (SourceException ex)
        {
            throw new ConvyRequestException(
                ConvyErrorCode.SourceError,
                $"Could not list the files of '{result.Title}': {ex.Message}",
                ex,
                new Dictionary<string, object?> { ["source_id"] = result.SourceId, ["result_id"] = result.Id });
        }
        finally
        {
            await heartbeatCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await heartbeatTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when the listing completes or times out.
            }
        }

        await _cache.SaveListingAsync(result.Id, listing, result.ExpiresAt, cancellationToken).ConfigureAwait(false);
        ReportProgress(progress, totalSeconds, totalSeconds, $"Received {listing.Files.Count} file(s) from {source.Name}.");
        return listing;
    }

    private async Task RunHeartbeatAsync(
        IProgress<OperationProgress> progress,
        string title,
        string sourceName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var interval = ProgressHeartbeatInterval > TimeSpan.Zero ? ProgressHeartbeatInterval : TimeSpan.FromSeconds(3);
        var totalSeconds = Math.Round(timeout.TotalSeconds, 1);
        var elapsed = TimeSpan.Zero;
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            elapsed += interval;
            var current = Math.Min(Math.Round(elapsed.TotalSeconds, 1), totalSeconds);
            ReportProgress(progress, current, totalSeconds, $"Waiting for file list of '{title}' from {sourceName} ({current:0.#}s / {totalSeconds:0.#}s)...");
        }
    }

    private static void ReportProgress(IProgress<OperationProgress>? progress, double value, double? total, string? message)
    {
        if (progress is null)
        {
            return;
        }

        try
        {
            progress.Report(new OperationProgress(value, total, message));
        }
        catch
        {
            // Progress reporting must never fail file listing.
        }
    }
}
