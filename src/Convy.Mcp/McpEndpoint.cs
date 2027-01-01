using Convy.Services.Security;
using Microsoft.AspNetCore.Builder;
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

    /// <summary>
    /// Maps the <c>/mcp</c> endpoint. Authentication and IP access control are configured by the host.
    /// </summary>
    public static WebApplication MapConvyMcp(this WebApplication app)
    {
        app.MapMcp(Path);
        return app;
    }
}
