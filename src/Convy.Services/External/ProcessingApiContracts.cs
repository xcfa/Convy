using System.Text.Json.Serialization;

namespace Convy.Services.External;

/// <summary>Request body for <c>POST /api/v1/jobs/{id}/claim</c>.</summary>
public sealed record ApiClaimJobRequest(
    [property: JsonPropertyName("force")] bool Force = false);

/// <summary>Request body for <c>POST /api/v1/jobs/{id}/complete</c>.</summary>
public sealed record ApiCompleteJobRequest(
    [property: JsonPropertyName("cleanup")] bool? Cleanup = null,
    [property: JsonPropertyName("path")] string? Path = null);

/// <summary>Request body for <c>POST /api/v1/jobs/{id}/fail</c>.</summary>
public sealed record ApiFailJobRequest(
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("cleanup")] bool Cleanup = false);
