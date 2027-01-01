using System;
using Microsoft.Extensions.DependencyInjection;

namespace Convy.Middleware;

/// <summary>Registers isolated OpenAPI documents for the REST v1 API and the Web UI API.</summary>
public static class OpenApiExtensions
{
    public const string V1DocumentName = "v1";
    public const string UiDocumentName = "ui";

    public static IServiceCollection AddConvyOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(V1DocumentName, options =>
        {
            options.ShouldInclude = description =>
                string.Equals(description.GroupName, V1DocumentName, StringComparison.OrdinalIgnoreCase);
        });

        services.AddOpenApi(UiDocumentName, options =>
        {
            options.ShouldInclude = description =>
                string.Equals(description.GroupName, UiDocumentName, StringComparison.OrdinalIgnoreCase);
        });

        return services;
    }
}
