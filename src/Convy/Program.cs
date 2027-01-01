using System;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Convy.Mcp;
using Convy.Startup;
using Convy.Ui;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Convy;

public class Program
{
    public static async Task Main(string[] args)
    {
        // Capture failures during host construction until the full logger is built.
        Log.Logger = new LoggerConfiguration()
            .WriteTo.Console(outputTemplate: ConvyConfigurationExtensions.ConsoleOutputTemplate)
            .CreateBootstrapLogger();

        var builder = WebApplication.CreateBuilder(args);

        var dbConfigSource = builder.AddConvyConfiguration(args);
        builder.AddConvyLogging();

        var connectionString = builder.Configuration.GetConnectionString("SQLite");
        builder.AddConvyPersistence(connectionString, dbConfigSource);

        builder.Services
            .AddConvyCoreServices(builder.Configuration)
            .AddConvyJobs(builder.Configuration)
            .AddConvyWebhooks(builder.Configuration)
            .AddConvyDownloaders(builder.Configuration)
            .AddConvyMediaAndExtensions(builder.Configuration);

        builder.Services.AddConvyMcp(builder.Configuration);
        builder.AddConvyUi(connectionString);
        builder.Services.AddConvySync();

        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        var app = builder.Build();

        await app.InitializeConvyAsync(dbConfigSource);
        app.UseConvyPipeline();

        try
        {
            await app.RunAsync();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Convy terminated unexpectedly");
            throw;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }
}
