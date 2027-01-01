using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Convy.Tests;

/// <summary>
/// Full-host <see cref="WebApplicationFactory{TEntryPoint}"/> for <see cref="Program"/> with an isolated
/// temporary SQLite database, the <c>Testing</c> environment (preventing Serilog static-logger freezes and
/// <c>/var/log/convy/*</c> file sinks), valid baseline downloader/UI/MCP settings, and controllable client IP.
/// </summary>
public sealed class ConvyWebApplicationFactory : WebApplicationFactory<Program>
{
    public const string DefaultApiKey = "integration-test-api-key";
    public const string RemoteIpHeader = "X-Test-Remote-Ip";

    private readonly IDictionary<string, string?>? _settings;
    private readonly Action<IServiceCollection>? _configureServices;
    private readonly IPAddress? _defaultRemoteIp;

    public string TempDirectory { get; }
    public string DatabasePath { get; }
    public string ConnectionString => $"Data Source={DatabasePath}";

    public ConvyWebApplicationFactory(
        IDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configureServices = null,
        IPAddress? defaultRemoteIp = null,
        bool useDefaultLoopbackIp = true)
    {
        _settings = settings;
        _configureServices = configureServices;
        _defaultRemoteIp = useDefaultLoopbackIp ? (defaultRemoteIp ?? IPAddress.Loopback) : defaultRemoteIp;

        TempDirectory = Path.Combine(Path.GetTempPath(), $"convy-int-{Guid.NewGuid():N}");
        Directory.CreateDirectory(TempDirectory);
        DatabasePath = Path.Combine(TempDirectory, "convy.db");
    }

    public HttpClient CreateApiClient(string? apiKey = DefaultApiKey)
    {
        var client = CreateClient();
        if (!string.IsNullOrEmpty(apiKey))
        {
            client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        }

        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        var extensionsDir = Path.Combine(TempDirectory, "extensions");
        Directory.CreateDirectory(extensionsDir);
        var rulesPath = Path.Combine(TempDirectory, "rules.yaml");

        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ConnectionStrings:SQLite"] = ConnectionString,
            ["Convy:RulesPath"] = rulesPath,
            ["Extensions:path"] = extensionsDir,
            ["QBitTorrent:Url"] = "http://127.0.0.1:8080",
            ["QBitTorrent:Username"] = "test-user",
            ["QBitTorrent:Password"] = "test-pass",
            ["Ui:Auth"] = "none",
            ["Mcp:ApiKey"] = DefaultApiKey,
            ["Sync:Interval"] = "00:00:00",
        };

        if (_settings is not null)
        {
            foreach (var (key, value) in _settings)
            {
                merged[key] = value;
            }
        }

        // Program.Main reads ConnectionStrings:SQLite, QBitTorrent, Ui, Opds, and Gallery before builder.Build(),
        // so settings must be supplied via UseSetting in addition to ConfigureAppConfiguration.
        foreach (var (key, value) in merged)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(merged);
        });

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter>(new TestRemoteIpStartupFilter(_defaultRemoteIp));
            _configureServices?.Invoke(services);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        CleanupTempDirectory();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            CleanupTempDirectory();
        }
    }

    private void CleanupTempDirectory()
    {
        SqliteConnection.ClearAllPools();
        if (!Directory.Exists(TempDirectory))
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(TempDirectory, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                SqliteConnection.ClearAllPools();
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                SqliteConnection.ClearAllPools();
                Thread.Sleep(50);
            }
        }
    }

    private sealed class TestRemoteIpStartupFilter(IPAddress? defaultRemoteIp) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use((context, nextMiddleware) =>
                {
                    if (context.Request.Headers.TryGetValue(RemoteIpHeader, out var raw)
                        && IPAddress.TryParse(raw.ToString(), out var parsed))
                    {
                        context.Connection.RemoteIpAddress = parsed;
                    }
                    else if (defaultRemoteIp is not null && context.Connection.RemoteIpAddress is null)
                    {
                        context.Connection.RemoteIpAddress = defaultRemoteIp;
                    }

                    return nextMiddleware(context);
                });

                next(app);
            };
        }
    }
}
