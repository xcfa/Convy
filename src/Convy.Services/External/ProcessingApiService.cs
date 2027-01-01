using Convy.Services.Media;

namespace Convy.Services.External;

/// <summary>
/// External REST API service for post-processing agents (<c>GET /api/jobs</c>,
/// <c>POST /api/jobs/{id}/claim|complete|fail</c>). Translates domain exceptions into
/// <see cref="ApiException"/> status codes (<c>400</c>/<c>404</c>/<c>409</c>) for <c>ApiErrorFilter</c>.
/// </summary>
public sealed class ProcessingApiService
{
    private readonly MediaCatalogService _catalog;

    public ProcessingApiService(MediaCatalogService catalog) => _catalog = catalog;

    public Task<JobsResponse> GetJobsAsync(string? status, int? limit, CancellationToken cancellationToken) =>
        TranslateAsync(() => _catalog.GetJobsAsync(status, limit, cancellationToken));

    public Task<JobDto> ClaimJobAsync(string jobId, bool force, CancellationToken cancellationToken) =>
        TranslateAsync(() => _catalog.ClaimJobAsync(jobId, force, cancellationToken));

    public Task<ProcessingActionResponse> CompleteJobAsync(
        string jobId, bool? cleanup, string? path, CancellationToken cancellationToken) =>
        TranslateAsync(() => _catalog.CompleteJobAsync(jobId, cleanup, path, cancellationToken));

    public Task<ProcessingActionResponse> FailJobAsync(
        string jobId, string? error, bool cleanup, CancellationToken cancellationToken) =>
        TranslateAsync(() => _catalog.FailJobAsync(jobId, error, cleanup, cancellationToken));

    private static async Task<T> TranslateAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (JobNotFoundException ex)
        {
            throw new ApiException(404, ex.Message, ex);
        }
        catch (JobStateConflictException ex)
        {
            throw new ApiException(409, ex.Message, ex);
        }
        catch (ConvyRequestException ex)
        {
            var status = ex.Code switch
            {
                ConvyErrorCode.NotFound => 404,
                ConvyErrorCode.InvalidState or ConvyErrorCode.DuplicateJob => 409,
                _ => 400,
            };
            throw new ApiException(status, ex.Message, ex);
        }
    }
}
