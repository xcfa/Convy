using Convy.Services.Downloads;
using Convy.Services.Extensions;
using Convy.Services.External;
using Convy.Services.Jobs;
using Convy.Sources;

namespace Convy.Services.Media;

/// <summary>Thrown when a source call exceeds its deadline while the caller's token was not cancelled.</summary>
public sealed class SourceTimeoutException : Exception
{
    public SourceTimeoutException(TimeSpan timeout, Exception? inner = null)
        : base($"The source did not answer within {timeout.TotalSeconds:0} s.", inner)
    {
        Timeout = timeout;
    }

    public TimeSpan Timeout { get; }
}

/// <summary>
/// Shared source lookup, timeout/budget execution, error mapping, and job request construction
/// used across both the MCP media services and the external gallery REST API.
/// </summary>
public static class SourceCallRunner
{
    /// <summary>Uses the source's own timeout when configured, otherwise <paramref name="defaultTimeout"/>.</summary>
    public static TimeSpan ResolveTimeout(IContentSource source, TimeSpan defaultTimeout) =>
        source.Timeout ?? defaultTimeout;

    /// <summary>Uses the source's own timeout when configured, otherwise <paramref name="defaultTimeoutSeconds"/> (at least 1 s).</summary>
    public static TimeSpan ResolveTimeout(IContentSource source, double defaultTimeoutSeconds) =>
        ResolveTimeout(source, TimeSpan.FromSeconds(Math.Max(1, defaultTimeoutSeconds)));

    /// <summary>Uses whichever is longer: <paramref name="configuredTimeout"/> or the source's own timeout.</summary>
    public static TimeSpan ResolveLongestTimeout(IContentSource source, TimeSpan configuredTimeout) =>
        source.Timeout is { } own && own > configuredTimeout ? own : configuredTimeout;

    /// <summary>Finds a source in the registry or throws <see cref="ConvyErrorCode.SourceUnavailable"/>.</summary>
    public static async Task<IContentSource> FindRequiredSourceAsync(
        ISourceRegistry registry, string sourceId, CancellationToken cancellationToken) =>
        await registry.FindAsync(sourceId, cancellationToken).ConfigureAwait(false)
        ?? throw new ConvyRequestException(
            ConvyErrorCode.SourceUnavailable,
            $"Source '{sourceId}' of this result is no longer available.",
            new Dictionary<string, object?> { ["source_id"] = sourceId });

    /// <summary>
    /// Runs <paramref name="call"/> under a linked deadline and <see cref="CallBudget"/>.
    /// Converts deadline expiration (when the caller did not cancel) into <see cref="SourceTimeoutException"/>.
    /// </summary>
    public static async Task<T> RunWithinBudgetAsync<T>(
        TimeSpan timeout,
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var waits = CallBudget.Within(timeout);

        try
        {
            return await call(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SourceTimeoutException(timeout, ex);
        }
    }

    /// <summary>
    /// Resolves a download payload from <paramref name="source"/> within <paramref name="timeout"/>,
    /// mapping timeouts and source errors into <see cref="ConvyRequestException"/>.
    /// </summary>
    public static async Task<DownloadPayload> ResolvePayloadAsync(
        IContentSource source,
        string contentId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RunWithinBudgetAsync(
                timeout,
                ct => source.ResolveAsync(contentId, ct),
                cancellationToken).ConfigureAwait(false);
        }
        catch (SourceTimeoutException ex)
        {
            throw new ConvyRequestException(
                ConvyErrorCode.SourceTimeout,
                $"{source.Name} did not provide the download within {ex.Timeout.TotalSeconds:0} s.",
                ex,
                new Dictionary<string, object?> { ["source_id"] = source.Id });
        }
        catch (SourceException ex)
        {
            throw new ConvyRequestException(
                ConvyErrorCode.SourceError,
                $"{source.Name} could not provide the download: {ex.Message}",
                ex,
                new Dictionary<string, object?> { ["source_id"] = source.Id });
        }
    }

    /// <summary>
    /// Runs an external REST API source call within <paramref name="timeout"/>, mapping timeouts
    /// to HTTP 504 and <see cref="SourceException"/> to HTTP 401/403/502 with challenge details.
    /// </summary>
    public static async Task<T> RunForApiAsync<T>(
        IContentSource source,
        TimeSpan timeout,
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RunWithinBudgetAsync(timeout, call, cancellationToken).ConfigureAwait(false);
        }
        catch (SourceTimeoutException ex)
        {
            throw new ApiException(504, $"{source.Name} did not answer within {ex.Timeout.TotalSeconds:0} s.", ex);
        }
        catch (SourceException ex)
        {
            throw new ApiException(
                ex.Kind switch
                {
                    SourceErrorKind.AuthFailed => 401,
                    SourceErrorKind.Challenge => 403,
                    _ => 502,
                },
                $"{source.Name}: {ex.Message}",
                ex)
            {
                ChallengeUrl = ex.Kind == SourceErrorKind.Challenge ? ex.ChallengeUrl : null,
                ChallengeId = ex.Kind == SourceErrorKind.Challenge && Guid.TryParse(ex.ChallengeId, out var id) ? id : null,
            };
        }
    }

    /// <summary>Maps a machine-readable <see cref="ConvyErrorCode"/> to an HTTP status code.</summary>
    public static int MapErrorCodeToHttpStatus(ConvyErrorCode code) => code switch
    {
        ConvyErrorCode.DuplicateJob or ConvyErrorCode.InvalidState or ConvyErrorCode.SearchBusy => 409,
        ConvyErrorCode.NotFound => 404,
        ConvyErrorCode.SourceTimeout or ConvyErrorCode.FileListTimeout => 504,
        ConvyErrorCode.SourceError or ConvyErrorCode.DownloaderError => 502,
        ConvyErrorCode.SourceUnavailable => 503,
        ConvyErrorCode.InternalError => 500,
        _ => 400,
    };

    /// <summary>Creates a <see cref="StartJobRequest"/> with consistent category, origin, and metadata fields.</summary>
    public static StartJobRequest CreateStartJobRequest(
        DownloadPayload payload,
        FileSelection selection,
        Category category,
        string title,
        string sourceId,
        long? sizeBytes = null,
        int? fileCount = null,
        string? subpath = null,
        string? resultId = null,
        string? originUrl = null,
        string? originQuery = null,
        string? instruction = null,
        IReadOnlyDictionary<string, string>? metadata = null) =>
        new()
        {
            Payload = payload,
            Selection = selection,
            Category = category.Id,
            ClientCategory = category.ClientCategory,
            Subpath = subpath,
            Title = title,
            SizeBytes = sizeBytes,
            FileCount = fileCount,
            ResultId = resultId,
            SourceId = sourceId,
            OriginUrl = originUrl,
            OriginQuery = originQuery,
            Instruction = instruction,
            Metadata = metadata,
        };
}
