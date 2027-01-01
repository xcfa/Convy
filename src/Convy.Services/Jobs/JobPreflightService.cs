using Convy.Infrastructure.Helpers;
using Convy.Services.Downloads;
using Convy.Services.Placement;
using Convy.Services.Rules;
using Convy.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Jobs;

/// <summary>A release that passed preflight validation and is ready to be added to its downloader.</summary>
public sealed record PreparedRelease(
    StartJobRequest Request,
    IDownloader Downloader,
    AddOptions Options,
    string ItemRef,
    string? Subpath,
    string? DownloadDirectory,
    Dictionary<string, object?> Preliminary);

/// <summary>Forecasted rule, destination, and instruction for a newly added release.</summary>
public sealed record PlacementForecast(
    string? ExpectedPath,
    string? RuleName,
    string? RuleInstruction,
    string? CombinedInstruction,
    string? Destination);

/// <summary>
/// Validates incoming job requests before anything is added to a downloader (sub-path safety,
/// duplicate detection, job size limits, free disk space) and forecasts placement from rules.
/// </summary>
public sealed class JobPreflightService
{
    private const long GiB = 1024L * 1024 * 1024;

    private readonly IDownloaderResolver _downloaders;
    private readonly IJobStore _store;
    private readonly IFileSystemInspector _fileSystem;
    private readonly IOptionsMonitor<JobOptions> _options;
    private readonly ILogger<JobPreflightService> _logger;

    public JobPreflightService(
        IDownloaderResolver downloaders,
        IJobStore store,
        IFileSystemInspector fileSystem,
        IOptionsMonitor<JobOptions> options,
        ILogger<JobPreflightService> logger)
    {
        _downloaders = downloaders;
        _store = store;
        _fileSystem = fileSystem;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// Validates every release in <paramref name="requests"/> as a unit (sub-path, duplicates,
    /// total size limit, and per-directory free space) before any download is added.
    /// </summary>
    public async Task<IReadOnlyList<PreparedRelease>> PrepareAllAsync(
        IReadOnlyList<StartJobRequest> requests, RulesSnapshot rules, CancellationToken cancellationToken)
    {
        if (requests.Count == 0)
        {
            throw new ConvyRequestException(ConvyErrorCode.InvalidArgument, "Nothing to download.");
        }

        var limits = _options.CurrentValue;
        var directories = new Dictionary<(string Provider, string? Category), string?>();
        var prepared = new List<PreparedRelease>(requests.Count);

        foreach (var request in requests)
        {
            prepared.Add(await PrepareAsync(request, requests.Count, prepared, rules, directories, cancellationToken)
                .ConfigureAwait(false));
        }

        var total = requests.Any(r => r.SizeBytes is not null) ? requests.Sum(r => r.SizeBytes ?? 0) : (long?)null;
        if (limits.MaxSizeGb > 0 && total > limits.MaxSizeGb * GiB)
        {
            throw new ConvyRequestException(
                ConvyErrorCode.SizeLimitExceeded,
                $"The download is {FormatGiB(total.Value)}, above the {limits.MaxSizeGb:0.##} GiB limit per job.",
                new Dictionary<string, object?> { ["size_bytes"] = total.Value, ["max_size_gb"] = limits.MaxSizeGb });
        }

        foreach (var directory in prepared.Where(p => p.DownloadDirectory is not null).GroupBy(p => p.DownloadDirectory!))
        {
            var size = directory.Any(p => p.Request.SizeBytes is not null) ? directory.Sum(p => p.Request.SizeBytes ?? 0) : (long?)null;
            EnsureFreeSpace(directory.Key, size, limits);
        }

        return prepared;
    }

    /// <summary>Checks one release of a request; nothing is added yet.</summary>
    public async Task<PreparedRelease> PrepareAsync(
        StartJobRequest request,
        int releaseCount,
        IReadOnlyList<PreparedRelease> earlier,
        RulesSnapshot rules,
        Dictionary<(string Provider, string? Category), string?> directories,
        CancellationToken cancellationToken)
    {
        // With several releases every message says which one it is about.
        var prefix = releaseCount > 1 ? $"'{request.Title}': " : string.Empty;

        if (!SubpathValidator.TryValidate(request.Subpath, out var subpath, out var subpathError))
        {
            throw new ConvyRequestException(
                ConvyErrorCode.InvalidSubpath,
                prefix + subpathError,
                new Dictionary<string, object?> { ["subpath"] = request.Subpath });
        }

        var downloader = ResolveDownloader(request.Payload.Protocol);
        var options = new AddOptions(request.ClientCategory);

        // One job per download: a repeated request (e.g. after a client timeout) must not
        // create a second job that would never be placed.
        var itemRef = downloader.GetItemRef(request.Payload);
        if (await _store.FindActiveAsync(downloader.Provider, itemRef, cancellationToken).ConfigureAwait(false) is { } active)
        {
            throw new ConvyRequestException(
                ConvyErrorCode.DuplicateJob,
                $"{prefix}This download is already job {active.JobId} ({active.Status.ToName()}); check it with get_jobs or cancel it first.",
                new Dictionary<string, object?> { ["existing_job_id"] = active.JobId, ["status"] = active.Status.ToName() });
        }

        if (earlier.FirstOrDefault(e => e.Downloader.Provider == downloader.Provider && e.ItemRef == itemRef) is { } twin)
        {
            throw new ConvyRequestException(
                ConvyErrorCode.DuplicateJob,
                $"{prefix}It is the same download as '{twin.Request.Title}'.");
        }

        var key = (downloader.Provider, request.ClientCategory);
        if (!directories.TryGetValue(key, out var downloadDirectory))
        {
            downloadDirectory = await TryGetDownloadDirectoryAsync(downloader, options, cancellationToken).ConfigureAwait(false);
            directories[key] = downloadDirectory;
        }

        // Check the sub-path against the expected base before anything is downloaded.
        var preliminary = BasicProperties(downloader.Provider, request);
        if (subpath is not null && downloadDirectory is not null)
        {
            var target = PlacementPlanner.ResolveTarget(rules.ResolveRule(preliminary), subpath, downloadDirectory);
            if (!SubpathValidator.IsInside(_fileSystem.GetRealPath(target.BaseDirectory!), _fileSystem.GetRealPath(target.Directory!)))
            {
                throw new ConvyRequestException(
                    ConvyErrorCode.InvalidSubpath,
                    $"{prefix}subpath resolves outside '{target.BaseDirectory}'.",
                    new Dictionary<string, object?> { ["subpath"] = request.Subpath });
            }
        }

        return new PreparedRelease(request, downloader, options, itemRef, subpath, downloadDirectory, preliminary);
    }

    /// <summary>Verifies <paramref name="downloadDirectory"/> has room for <paramref name="size"/> plus reserve.</summary>
    public void EnsureFreeSpace(string? downloadDirectory, long? size, JobOptions limits)
    {
        if (downloadDirectory is null || size is null)
        {
            return;
        }

        var free = _fileSystem.GetAvailableFreeSpace(downloadDirectory);
        var reserve = (long)(limits.MinFreeSpaceGb * GiB);
        if (free is not null && size.Value + reserve > free.Value)
        {
            throw new ConvyRequestException(
                ConvyErrorCode.InsufficientSpace,
                $"Not enough free space in '{downloadDirectory}': {FormatGiB(free.Value)} free, " +
                $"{FormatGiB(size.Value)} needed" + (reserve > 0 ? $" plus a {FormatGiB(reserve)} reserve." : "."),
                new Dictionary<string, object?>
                {
                    ["free_bytes"] = free.Value,
                    ["needed_bytes"] = size.Value,
                    ["reserve_bytes"] = reserve,
                });
        }
    }

    /// <summary>
    /// Forecasts placement for <paramref name="release"/> using the live item when available or
    /// the preliminary request properties otherwise.
    /// </summary>
    public PlacementForecast ForecastPlacement(PreparedRelease release, DownloadItem? item, RulesSnapshot rules)
    {
        var request = release.Request;
        var properties = item is null
            ? release.Preliminary
            : RuleInputs.For(item, request.ClientCategory, request.Metadata, request.SourceId);
        var savePath = item?.SavePath is { Length: > 0 } itemPath ? itemPath : release.DownloadDirectory;
        var rule = rules.ResolveRule(properties);
        var expected = PlacementPlanner.ResolveTarget(rule, release.Subpath, savePath ?? string.Empty);
        var expectedPath = expected.LeaveInPlace ? savePath : expected.Directory;
        var instruction = JobInstructions.Combine(rule?.Instruction, request.Instruction);
        var destination = instruction is null || rule is null ? null : expected.Directory;

        return new PlacementForecast(expectedPath, rule?.Name, rule?.Instruction, instruction, destination);
    }

    /// <summary>The properties known before the downloader has the item.</summary>
    public static Dictionary<string, object?> BasicProperties(string provider, StartJobRequest request)
    {
        var properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Provider"] = provider,
            ["Name"] = request.Title,
            ["Category"] = request.ClientCategory,
        };

        if (request.SizeBytes is { } size)
        {
            properties["Size"] = (double)size;
        }

        RuleInputs.ApplyMetadata(properties, request.Metadata, request.SourceId);
        return properties;
    }

    private IDownloader ResolveDownloader(Protocol protocol)
    {
        try
        {
            return _downloaders.Resolve(protocol);
        }
        catch (InvalidOperationException ex)
        {
            throw new ConvyRequestException(ConvyErrorCode.DownloaderError, ex.Message, ex);
        }
    }

    private async Task<string?> TryGetDownloadDirectoryAsync(IDownloader downloader, AddOptions options, CancellationToken cancellationToken)
    {
        try
        {
            return await downloader.GetDownloadDirectoryAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the download directory of {Provider}.", downloader.Provider);
            return null;
        }
    }

    private static string FormatGiB(long bytes) => $"{bytes / (double)GiB:0.##} GiB";
}
