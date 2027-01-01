using System.Threading;
using System.Threading.Tasks;
using Convy.Middleware;
using Convy.Services.External;
using Convy.Services.Media;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Convy.Controllers.External;

/// <summary>
/// External REST API for gallery downloads and post-processing agents, behind the API key.
/// </summary>
[ApiController]
[Route("api/v1/jobs")]
[ApiExplorerSettings(GroupName = "v1")]
[TypeFilter(typeof(ApiErrorFilter))]
public sealed class JobsApiController : ControllerBase
{
    private readonly GalleryApiService _api;
    private readonly ProcessingApiService _processing;

    public JobsApiController(GalleryApiService api, ProcessingApiService processing)
    {
        _api = api;
        _processing = processing;
    }

    /// <summary>Lists jobs, optionally filtered by status (default limit 20, max 100).</summary>
    [HttpGet]
    public Task<JobsResponse> List(
        [FromQuery] string? status,
        [FromQuery] int? limit,
        CancellationToken cancellationToken) =>
        _processing.GetJobsAsync(status, limit, cancellationToken);

    /// <summary>Starts a job for a release of a gallery source (or returns the one already running for it).</summary>
    [HttpPost]
    public Task<ApiJobDto> Start([FromBody] ApiStartJobRequest request, CancellationToken cancellationToken) =>
        _api.StartJobAsync(request, cancellationToken);

    /// <summary>The job's status and the gallery's progress.</summary>
    [HttpGet("{id}")]
    public async Task<ActionResult<ApiJobDto>> Get(string id, CancellationToken cancellationToken) =>
        await _api.GetJobAsync(id, cancellationToken) is { } job
            ? job
            : ProblemDetailsWriter.ToObjectResult(
                ProblemDetailsWriter.Create(StatusCodes.Status404NotFound, detail: $"Job {id} does not exist."));

    /// <summary>The finished CBZ; 404 until the download is complete.</summary>
    [HttpGet("{id}/archive")]
    public async Task<IActionResult> Archive(string id, CancellationToken cancellationToken)
    {
        var (path, fileName) = await _api.GetArchiveAsync(id, cancellationToken);
        return PhysicalFile(path, "application/vnd.comicbook+zip", fileName, enableRangeProcessing: true);
    }

    /// <summary>Claims a handed-off (or failed, or forced in-progress) job for post-processing.</summary>
    [HttpPost("{id}/claim")]
    public Task<JobDto> Claim(
        string id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ApiClaimJobRequest? request,
        CancellationToken cancellationToken) =>
        _processing.ClaimJobAsync(id, request?.Force ?? false, cancellationToken);

    /// <summary>Marks a post-processing job completed and optionally cleans up its staging folder.</summary>
    [HttpPost("{id}/complete")]
    public Task<ProcessingActionResponse> Complete(
        string id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ApiCompleteJobRequest? request,
        CancellationToken cancellationToken) =>
        _processing.CompleteJobAsync(id, request?.Cleanup, request?.Path, cancellationToken);

    /// <summary>Marks a post-processing job failed and optionally cleans up its staging folder.</summary>
    [HttpPost("{id}/fail")]
    public Task<ProcessingActionResponse> Fail(
        string id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ApiFailJobRequest? request,
        CancellationToken cancellationToken) =>
        _processing.FailJobAsync(id, request?.Error, request?.Cleanup ?? false, cancellationToken);
}
