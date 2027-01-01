using System.Text.Json.Serialization;
using Convy.Services.Media;

namespace Convy.Services.External;

/// <summary>Request body for <c>POST /api/v1/jobs/{id}/claim</c>.</summary>
public sealed record ApiClaimJobRequest(bool Force = false);

/// <summary>Request body for <c>POST /api/v1/jobs/{id}/complete</c>.</summary>
public sealed record ApiCompleteJobRequest(bool? Cleanup = null, string? Path = null);

/// <summary>Request body for <c>POST /api/v1/jobs/{id}/fail</c>.</summary>
public sealed record ApiFailJobRequest(string? Error = null, bool Cleanup = false);

/// <summary><c>GET /api/v1/jobs</c> response (camelCase, null properties omitted).</summary>
public sealed record ApiJobsListResponse(IReadOnlyList<ApiProcessingJobDto> Jobs)
{
    public static ApiJobsListResponse From(JobsResponse response) =>
        new(response.Jobs.Select(ApiProcessingJobDto.From).ToList());
}

/// <summary>Job representation for <c>/api/v1/jobs</c> list and post-processing actions (camelCase, null properties omitted).</summary>
public sealed record ApiProcessingJobDto(
    string JobId,
    string Status,
    string Title,
    string Category,
    string Provider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Progress,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? DownloadedBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SizeBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SpeedBytesPerSecond,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Rule,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Instruction,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Destination,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ApiProcessingJobReleaseDto>? Releases = null)
{
    public static ApiProcessingJobDto From(JobDto dto) =>
        new(
            dto.JobId,
            dto.Status,
            dto.Title,
            dto.Category,
            dto.Provider,
            dto.Progress,
            dto.DownloadedBytes,
            dto.SizeBytes,
            dto.SpeedBytesPerSecond,
            dto.Path,
            dto.Rule,
            dto.Instruction,
            dto.Destination,
            dto.Error,
            dto.CreatedAt,
            dto.Releases?.Select(ApiProcessingJobReleaseDto.From).ToList());
}

/// <summary>One release of a multi-release job in <c>/api/v1/jobs</c> (camelCase, null properties omitted).</summary>
public sealed record ApiProcessingJobReleaseDto(
    string Title,
    string Status,
    string Provider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Progress,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SizeBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Rule,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Instruction,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Destination,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error)
{
    public static ApiProcessingJobReleaseDto From(JobReleaseDto dto) =>
        new(
            dto.Title,
            dto.Status,
            dto.Provider,
            dto.Progress,
            dto.SizeBytes,
            dto.Path,
            dto.Rule,
            dto.Instruction,
            dto.Destination,
            dto.Error);
}

/// <summary><c>POST /api/v1/jobs/{id}/complete</c> and <c>/fail</c> response (camelCase).</summary>
public sealed record ApiProcessingActionResponse(ApiProcessingJobDto Job, bool CleanedUp)
{
    public static ApiProcessingActionResponse From(ProcessingActionResponse response) =>
        new(ApiProcessingJobDto.From(response.Job), response.CleanedUp);
}
