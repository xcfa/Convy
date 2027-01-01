using System;
using System.Threading;
using System.Threading.Tasks;
using Convy.Captcha;
using Convy.Configuration;
using Convy.Data.Context;
using Convy.Health;
using Convy.Mcp;
using Convy.Middleware;
using Convy.Services.Downloaders.Gallery;
using Convy.Services.Extensions;
using Convy.Services.Webhooks;
using Convy.Ui;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Startup;

public static class ConvyPipelineExtensions
{
    public static async Task InitializeConvyAsync(this WebApplication app, DbConfigurationSource dbConfigSource)
    {
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<ConvyDbContext>>().CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        await using (var settingsDb = await app.Services.GetRequiredService<IDbContextFactory<SettingsDbContext>>().CreateDbContextAsync())
        {
            await settingsDb.Database.MigrateAsync();
        }

        await app.Services.GetRequiredService<WebhookCatalog>().ReloadAsync(CancellationToken.None);

        // Extensions load once, before the sources are first listed; a broken package is logged and skipped.
        var extensions = app.Services.GetRequiredService<ExtensionHost>();
        extensions.LoadAll();
        var galleryDownloadsPath = app.Services.GetRequiredService<IOptions<GalleryOptions>>().Value.DownloadsPath;
        if (extensions.Extensions.Count > 0 && string.IsNullOrWhiteSpace(galleryDownloadsPath))
        {
            app.Logger.LogWarning("gallery.downloads_path is not set: galleries can be found but not downloaded.");
        }

        // Load DB-backed settings now that the table exists — async, so startup never
        // blocks on the database. Subsequent writes refresh it via UserSettingsService.
        if (dbConfigSource.Provider is not null)
        {
            await dbConfigSource.Provider.ReloadAsync();
        }
    }

    public static WebApplication UseConvyPipeline(this WebApplication app)
    {
        // Reject clients outside the configured IP allow-list before anything else.
        app.UseMiddleware<IpAccessControlMiddleware>();

        if (app.Environment.IsDevelopment())
        {
            // Serve the OpenAPI JSON (Microsoft.AspNetCore.OpenApi) at /openapi/v1.json …
            app.MapOpenApi();

            // … and an interactive Swagger UI over it at /swagger.
            app.UseSwaggerUI(options =>
            {
                // WHERE the UI loads the spec from (the JSON document), NOT the UI route.
                options.SwaggerEndpoint("/openapi/v1.json", "Convy API v1");
                // WHERE the UI page itself lives → /swagger.
                options.RoutePrefix = "swagger";
            });
        }

        // Web UI sign-in. Must come before the HTTPS redirect: it may set the public scheme
        // of the request (Ui:PublicUrl).
        app.UseConvyUi();

        // In dev/containers we expose plain HTTP and test over it (Postman/Swagger); redirecting
        // to HTTPS here would bounce those calls to a port that isn't mapped outside the container.
        if (!app.Environment.IsDevelopment())
        {
            app.UseHttpsRedirection();
        }

        // The sockets of the relay of checks (a solver's registration, the page of a check).
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

        app.MapControllers();
        app.MapConvyUi();
        CaptchaRelay.Map(app);

        // MCP endpoint for the agent; behind the IP allow-list and MCP__APIKEY.
        app.MapConvyMcp();

        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResponseWriter = HealthCheckResponseWriter.WriteAsync,
        });

        return app;
    }
}
