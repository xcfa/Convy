using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Convy.Services;
using Convy.Services.Media;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace Convy.Mcp;

/// <summary>
/// Runs a tool's service call and builds the tool result: compact JSON text (omitting nulls)
/// plus schema-conforming <see cref="CallToolResult.StructuredContent"/> (preserving explicit
/// nulls so positional record properties satisfy the SDK-generated <c>OutputSchema</c>) on
/// success, and a structured error payload on rejection or unexpected failure.
/// </summary>
public sealed class ToolRunner
{
    // Compact text for LLM consumption: omit null properties, keep non-ASCII text readable.
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // StructuredContent: keep explicit null properties so nullable positional record members
    // validate strictly against the SDK-generated JSON Schema (OutputSchema).
    private static readonly JsonSerializerOptions StructuredJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ILogger<ToolRunner> _logger;

    public ToolRunner(ILogger<ToolRunner> logger) => _logger = logger;

    public static string SerializeCompact<T>(T value) => JsonSerializer.Serialize(value, CompactJson);

    public async Task<CallToolResult> Run<T>(string tool, Func<Task<T>> call)
    {
        try
        {
            var value = await call().ConfigureAwait(false);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(value, CompactJson) }],
                StructuredContent = JsonSerializer.SerializeToElement(value, StructuredJson),
                IsError = false,
            };
        }
        catch (ConvyRequestException ex)
        {
            _logger.LogInformation("MCP tool {Tool} rejected the request ({Code}): {Reason}", tool, ex.Code.ToName(), ex.Message);
            var error = new McpErrorDto(ex.Code.ToName(), ex.Message, ex.Details);
            return ErrorResult(ex.Message, error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "MCP tool {Tool} failed.", tool);
            var message = $"{tool} failed because of an internal error; see the Convy logs.";
            var error = new McpErrorDto(ConvyErrorCode.InternalError.ToName(), message);
            return ErrorResult(message, error);
        }
    }

    private static CallToolResult ErrorResult(string text, McpErrorDto error) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        StructuredContent = JsonSerializer.SerializeToElement(error, CompactJson),
        IsError = true,
    };
}
