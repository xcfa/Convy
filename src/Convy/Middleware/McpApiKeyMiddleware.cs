using System.Linq;
using System.Threading.Tasks;
using Convy.Captcha;
using Convy.Mcp;
using Convy.Services.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Convy.Middleware;

/// <summary>
/// Rejects requests to <c>/mcp</c> and external API paths (<c>/api/v1/sources</c>, <c>/api/v1/jobs</c>,
/// <c>/api/captcha</c>) without the configured API key (<c>X-Api-Key</c> or <c>Authorization: Bearer</c>),
/// returning RFC 7807 <c>ProblemDetails</c> on <c>401</c> and <c>503</c>.
/// </summary>
public sealed class McpApiKeyMiddleware
{
    /// <summary>Path prefixes protected by the MCP API key.</summary>
    public static readonly PathString[] ProtectedPaths =
    [
        McpEndpoint.Path,
        "/api/v1/sources",
        "/api/v1/jobs",
        CaptchaRelay.Prefix,
    ];

    private readonly RequestDelegate _next;
    private readonly McpApiKeyValidator _validator;

    public McpApiKeyMiddleware(RequestDelegate next, McpApiKeyValidator validator)
    {
        _next = next;
        _validator = validator;
    }

    public static bool RequiresApiKey(PathString path) =>
        ProtectedPaths.Any(prefix => path.StartsWithSegments(prefix));

    public async Task InvokeAsync(HttpContext context)
    {
        switch (_validator.Check(context.Request.Headers["X-Api-Key"], context.Request.Headers.Authorization))
        {
            case McpAccess.Granted:
                await _next(context).ConfigureAwait(false);
                return;

            case McpAccess.NotConfigured:
                await ProblemDetailsWriter.WriteAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    "The API is disabled: set MCP__APIKEY.").ConfigureAwait(false);
                return;

            default:
                await ProblemDetailsWriter.WriteAsync(
                    context,
                    StatusCodes.Status401Unauthorized,
                    "A valid API key is required.").ConfigureAwait(false);
                return;
        }
    }
}

public static class McpApiKeyMiddlewareExtensions
{
    /// <summary>Enforces API key authentication on <see cref="McpApiKeyMiddleware.ProtectedPaths"/>.</summary>
    public static IApplicationBuilder UseConvyApiKey(this IApplicationBuilder app) =>
        app.UseWhen(
            context => McpApiKeyMiddleware.RequiresApiKey(context.Request.Path),
            branch => branch.UseMiddleware<McpApiKeyMiddleware>());
}
