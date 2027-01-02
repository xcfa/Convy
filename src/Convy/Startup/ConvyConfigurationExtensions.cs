using Convy.Configuration;
using Convy.Services.Diagnostics;
using Convy.Ui;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Events;

namespace Convy.Startup;

public static class ConvyConfigurationExtensions
{
    // Console template with a full date (yyyy-MM-dd) in addition to the time. Shared by
    // the bootstrap logger and the main logger so startup and runtime lines match.
    public const string ConsoleOutputTemplate =
        "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}";

    public static DbConfigurationSource AddConvyConfiguration(this WebApplicationBuilder builder, string[] args)
    {
        builder.Configuration.AddJsonFile("config/appsettings.json", optional: true, reloadOnChange: true);
        builder.Configuration.AddJsonFile($"config/appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true);
        // User configuration; a broken edit keeps the previous version in effect.
        builder.Configuration.Add<ResilientYamlConfigurationSource>(source =>
        {
            source.Path = "config/configuration.yml";
            source.Optional = true;
            source.ReloadOnChange = true;
            source.ResolveFileProvider();
        });
        builder.Configuration.AddEnvironmentVariables();
        builder.Configuration.AddKeyPerFile(ConfigurationInspector.SecretsDirectory, optional: true);  // секреты перекрывают env
        var dbConfigSource = builder.Configuration.AddDbConfiguration();
        builder.Configuration.AddCommandLine(args);
        return dbConfigSource;
    }

    public static WebApplicationBuilder AddConvyLogging(this WebApplicationBuilder builder)
    {
        // Recent log entries for the web UI; filled by a Serilog sink below.
        var logBuffer = new LogBuffer();
        builder.Services.AddSingleton(logBuffer);

        var isTesting = builder.Environment.IsEnvironment("Testing");

        // Console and baseline levels are configured here so Docker stdout always works,
        // even if the config file is missing. File sinks and Seq are added from the
        // `Serilog` section of configuration.yml via ReadFrom.Configuration.
        // In the Testing environment we skip ReadFrom.Configuration (no /var/log/convy/*
        // file sinks) and preserve the static Log.Logger so parallel test hosts do not clash.
        builder.Host.UseSerilog(
            (context, loggerConfiguration) =>
            {
                loggerConfiguration
                    .MinimumLevel.Information()
                    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                    .Enrich.FromLogContext()
                    .WriteTo.Console(outputTemplate: ConsoleOutputTemplate)
                    .WriteTo.Sink(new LogBufferSink(logBuffer));

                if (!isTesting)
                {
                    loggerConfiguration.ReadFrom.Configuration(context.Configuration);
                }
            },
            preserveStaticLogger: isTesting);

        return builder;
    }
}
