using Convy.Services.Media;

namespace Convy.Services.External;

/// <summary>
/// External REST API service for post-processing agents (<c>GET /api/v1/jobs</c>,
/// <c>POST /api/v1/jobs/{id}/claim|complete|fail</c>). Translates domain exceptions into
/// <see cref="ApiException"/> status codes (<c>400</c>/<c>404</c>/<c>409</c>) for <c>ApiErrorFilter</c>.
/// </summary>
public sealed class ProcessingApiService
{
    private readonly MediaCatalogService _catalog;

    public ProcessingApiService(MediaCatalogService catalog) => _catalog = catalog;

    public Task<ApiJobsListResponse> GetJobsAsync(string? status, int? limit, CancellationToken cancellationToken) =>
        TranslateAsync(async () => ApiJobsListResponse.From(await _catalog.GetJobsAsync(status, limit, cancellationToken).ConfigureAwait(false)));

    public Task<ApiProcessingJobDto> ClaimJobAsync(string jobId, bool force, CancellationToken cancellationToken) =>
        TranslateAsync(async () => ApiProcessingJobDto.From(await _catalog.ClaimJobAsync(jobId, force, cancellationToken).ConfigureAwait(false)));

    public Task<ApiProcessingActionResponse> CompleteJobAsync(
        string jobId, bool? cleanup, string? path, CancellationToken cancellationToken) =>
        TranslateAsync(async () => ApiProcessingActionResponse.From(await _catalog.CompleteJobAsync(jobId, cleanup, path, cancellationToken).ConfigureAwait(false)));

    public Task<ApiProcessingActionResponse> FailJobAsync(
        string jobId, string? error, bool cleanup, CancellationToken cancellationToken) =>
        TranslateAsync(async () => ApiProcessingActionResponse.From(await _catalog.FailJobAsync(jobId, error, cleanup, cancellationToken).ConfigureAwait(false)));

    private static async Task<T> TranslateAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (ConvyRequestException ex)
        {
            throw new ApiException(SourceCallRunner.MapErrorCodeToHttpStatus(ex.Code), ex.Message, ex);
        }
    }
}
