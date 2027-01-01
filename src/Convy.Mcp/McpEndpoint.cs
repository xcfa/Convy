using Convy.Services.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Extensions.Tasks;

namespace Convy.Mcp;

/// <summary>Registers and maps the MCP endpoint.</summary>
public static class McpEndpoint
{
    /// <summary>Route of the MCP endpoint.</summary>
    public const string Path = "/mcp";

    /// <summary>
    /// Adds the MCP server (streamable HTTP, stateless) with Convy's tools, resources,
    /// prompts, and experimental MCP Tasks backed by a singleton <see cref="InMemoryMcpTaskStore"/>.
    /// </summary>
    public static IServiceCollection AddConvyMcp(this IServiceCollection services, IConfiguration configuration)
    {
        var mcpOptions = configuration.GetSection(McpOptions.SectionName).Get<McpOptions>() ?? new McpOptions();

        services.AddSingleton<ToolRunner>();
        var mcp = services
            .AddMcpServer(options => options.ServerInfo = new() { Name = "convy", Version = "1.0" })
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<ConvyMcpTools>()
            .WithResources<ConvyMcpResources>()
            .WithPrompts<ConvyMcpPrompts>();

#pragma warning disable MCPEXP001
        var taskStore = new InMemoryMcpTaskStore
        {
            DefaultTimeToLive = mcpOptions.TaskTtlMinutes > 0
                ? TimeSpan.FromMinutes(mcpOptions.TaskTtlMinutes)
                : null,
            DefaultPollIntervalMs = Math.Max(100, mcpOptions.TaskPollIntervalMs),
        };
        services.AddSingleton<IMcpTaskStore>(taskStore);
        mcp.WithTasks(taskStore);
#pragma warning restore MCPEXP001

        return services;
    }

    /// <summary>The REST paths for external clients that share the MCP key (the Shizuka provider, the relay of checks).</summary>
    public static readonly string[] ApiPaths = ["/api/sources", "/api/jobs", "/api/captcha"];

    /// <summary>
    /// Maps <c>/mcp</c> behind the API key check, and puts the external REST paths (<see cref="ApiPaths"/>) behind the
    /// same check. Call after the IP allow-list middleware, so both apply.
    /// </summary>
    public static WebApplication MapConvyMcp(this WebApplication app)
    {
        app.UseWhen(
            context => context.Request.Path.StartsWithSegments(Path) || ApiPaths.Any(p => context.Request.Path.StartsWithSegments(p)),
            branch => branch.UseMiddleware<McpApiKeyMiddleware>());

        app.MapMcp(Path);
        return app;
    }
}

/// <summary>Rejects requests to <c>/mcp</c> and the external REST API without the right key (<c>X-Api-Key</c> or <c>Authorization: Bearer</c>).</summary>
public sealed class McpApiKeyMiddleware
{
    private readonly RequestDelegate _next;
    private readonly McpApiKeyValidator _validator;

    public McpApiKeyMiddleware(RequestDelegate next, McpApiKeyValidator validator)
    {
        _next = next;
        _validator = validator;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        switch (_validator.Check(context.Request.Headers["X-Api-Key"], context.Request.Headers.Authorization))
        {
            case McpAccess.Granted:
                await _next(context).ConfigureAwait(false);
                return;

            case McpAccess.NotConfigured:
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsync("The API is disabled: set MCP__APIKEY.", context.RequestAborted).ConfigureAwait(false);
                return;

            default:
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
        }
    }
}
