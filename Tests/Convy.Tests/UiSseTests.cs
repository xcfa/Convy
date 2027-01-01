using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Convy.Controllers;
using Convy.Data.Context;
using Convy.Services;
using Convy.Services.Diagnostics;
using Convy.Services.Downloads;
using Convy.Services.Jobs;
using Convy.Services.Media;
using Convy.Services.Security;
using Convy.Services.Storage;
using Convy.Services.Sync;
using Convy.Services.Ui;
using Convy.Services.Webhooks;
using Convy.Sources;
using Convy.Ui;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Convy.Tests;

public sealed class UiSseTests : IAsyncLifetime
{
    private const string AuthScheme = "TestUiAuth";
    private const string AuthHeader = "X-Test-Auth";

    private readonly LogBuffer _logBuffer = new();
    private readonly UiStatusNotifier _statusNotifier = new();
    private readonly SyncStatusTracker _syncTracker;
    private readonly StorageLayoutStatus _storageStatus;
    private readonly StubJobStore _jobStore = new();
    private WebApplication _app = null!;

    public UiSseTests()
    {
        _syncTracker = new SyncStatusTracker(_statusNotifier);
        _storageStatus = new StorageLayoutStatus(_statusNotifier);
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services
            .AddControllers()
            .AddApplicationPart(typeof(UiController).Assembly)
            .AddJsonOptions(options =>
                options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        builder.Services.Configure<MvcOptions>(mvc =>
            mvc.Conventions.Add(new UiControllersConvention(enabled: true)));

        builder.Services.Configure<UiSseOptions>(options =>
        {
            options.LogKeepAliveInterval = TimeSpan.FromMilliseconds(80);
            options.StatusHeartbeatInterval = TimeSpan.FromMilliseconds(150);
            options.StatusDebounceInterval = TimeSpan.FromMilliseconds(15);
        });

        builder.Services
            .AddAuthentication(AuthScheme)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(AuthScheme, _ => { });

        builder.Services.AddAuthorization(authorization =>
            authorization.AddPolicy(UiSetup.Policy, policy =>
                policy.RequireAuthenticatedUser()
                    .RequireAssertion(ctx => ctx.User.HasClaim("groups", "admins"))));

        var uiOptions = new UiOptions { Auth = "oidc" };
        var downloaders = new DownloaderResolver([]);
        var registry = new StubSourceRegistry();
        var jobService = (JobService)RuntimeHelpers.GetUninitializedObject(typeof(JobService));
        var catalog = new MediaCatalogService(
            new CategoryCatalog(
                new StaticOptionsMonitor<CategoriesOptions>(new CategoriesOptions()),
                NullLogger<CategoryCatalog>.Instance),
            registry,
            jobService);

        builder.Services.AddSingleton(_logBuffer);
        builder.Services.AddSingleton<IUiStatusNotifier>(_statusNotifier);
        builder.Services.AddSingleton(new UiAuthService(uiOptions, new UiState(UiMode.Oidc, null)));
        builder.Services.AddSingleton<ISyncControlService>(new StubSyncControl());
        builder.Services.AddSingleton(new UiLogService(_logBuffer, _jobStore));
        builder.Services.AddSingleton(new UiStatusService(
            new StubSyncControl(),
            _syncTracker,
            downloaders,
            catalog,
            _storageStatus,
            _jobStore,
            new StaticOptionsMonitor<McpOptions>(new McpOptions { ApiKey = "secret" }),
            TimeProvider.System));
        builder.Services.AddSingleton(catalog);
        builder.Services.AddSingleton((DataBrowserService)RuntimeHelpers.GetUninitializedObject(typeof(DataBrowserService)));
        builder.Services.AddSingleton((WebhookAdminService)RuntimeHelpers.GetUninitializedObject(typeof(WebhookAdminService)));
        builder.Services.AddSingleton((RulesViewService)RuntimeHelpers.GetUninitializedObject(typeof(RulesViewService)));
        builder.Services.AddSingleton((AboutService)RuntimeHelpers.GetUninitializedObject(typeof(AboutService)));
        builder.Services.AddSingleton<UiRequestErrorFilter>();

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task LogsStream_EmitsSnapshotReadyLivePushAndCleansUpOnDisconnect()
    {
        var at = new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);
        _logBuffer.Add(at, LogSeverity.Debug, "Test", "debug hidden", null);
        _logBuffer.Add(at, LogSeverity.Information, "Test.Sync", "initial info", null);

        using var client = _app.GetTestServer().CreateClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = AuthorizedRequest("/api/ui/logs/stream?level=Information");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        var first = await ReadSseMessageAsync(reader, cts.Token);
        Assert.Equal("log", first.Event);
        Assert.Equal("2", first.Id);
        using (var doc = JsonDocument.Parse(first.Data!))
        {
            Assert.Equal("Information", doc.RootElement.GetProperty("level").GetString());
            Assert.Equal("initial info", doc.RootElement.GetProperty("message").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("job_id").ValueKind);
        }

        var ready = await ReadSseMessageAsync(reader, cts.Token);
        Assert.Equal("ready", ready.Event);
        using (var doc = JsonDocument.Parse(ready.Data!))
        {
            Assert.Equal(2L, doc.RootElement.GetProperty("last_seq").GetInt64());
        }

        Assert.Equal(1, _logBuffer.SubscriberCount);

        _logBuffer.Add(at.AddSeconds(1), LogSeverity.Warning, "Test.Jobs", "live warning", null);

        var live = await ReadSseMessageAsync(reader, cts.Token);
        Assert.Equal("log", live.Event);
        Assert.Equal("3", live.Id);
        using (var doc = JsonDocument.Parse(live.Data!))
        {
            Assert.Equal("Warning", doc.RootElement.GetProperty("level").GetString());
            Assert.Equal("live warning", doc.RootElement.GetProperty("message").GetString());
        }

        await cts.CancelAsync();
        response.Dispose();

        await WaitUntilAsync(() => _logBuffer.SubscriberCount == 0, TimeSpan.FromSeconds(2));
        Assert.Equal(0, _logBuffer.SubscriberCount);
    }

    [Fact]
    public async Task LogsStream_ResumesUsingLastEventIdHeader()
    {
        var at = new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);
        _logBuffer.Add(at, LogSeverity.Information, "Test", "one", null);
        _logBuffer.Add(at, LogSeverity.Information, "Test", "two", null);
        _logBuffer.Add(at, LogSeverity.Information, "Test", "three", null);

        using var client = _app.GetTestServer().CreateClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = AuthorizedRequest("/api/ui/logs/stream?after=1&level=Information");
        request.Headers.Add("Last-Event-ID", "2");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        var resumed = await ReadSseMessageAsync(reader, cts.Token);
        Assert.Equal("log", resumed.Event);
        Assert.Equal("3", resumed.Id);
        using (var doc = JsonDocument.Parse(resumed.Data!))
        {
            Assert.Equal("three", doc.RootElement.GetProperty("message").GetString());
        }

        var ready = await ReadSseMessageAsync(reader, cts.Token);
        Assert.Equal("ready", ready.Event);
        using (var doc = JsonDocument.Parse(ready.Data!))
        {
            Assert.Equal(3L, doc.RootElement.GetProperty("last_seq").GetInt64());
        }

        await cts.CancelAsync();
    }

    [Fact]
    public async Task LogsStream_EmitsKeepAlivePingWhenIdle()
    {
        using var client = _app.GetTestServer().CreateClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = AuthorizedRequest("/api/ui/logs/stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        var ready = await ReadSseMessageAsync(reader, cts.Token);
        Assert.Equal("ready", ready.Event);

        var ping = await ReadSseMessageAsync(reader, cts.Token);
        Assert.Equal("ping", ping.Comment);

        await cts.CancelAsync();
    }

    [Fact]
    public async Task StatusStream_EmitsInitialStatusPushesOnNotifyAndHeartbeat()
    {
        using var client = _app.GetTestServer().CreateClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = AuthorizedRequest("/api/ui/status/stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        var initial = await ReadSseMessageAsync(reader, cts.Token);
        Assert.Equal("status", initial.Event);
        using (var doc = JsonDocument.Parse(initial.Data!))
        {
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("sources").ValueKind);
            Assert.True(doc.RootElement.GetProperty("mcp_enabled").GetBoolean());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("sync").GetProperty("last_started_at").ValueKind);
        }

        Assert.Equal(1, _statusNotifier.SubscriberCount);

        var startedAt = new DateTimeOffset(2026, 10, 14, 12, 30, 0, TimeSpan.Zero);
        _syncTracker.CycleStarted(startedAt);
        _statusNotifier.Notify();
        _statusNotifier.Notify();

        var pushed = await ReadSseMessageAsync(reader, cts.Token);
        Assert.Equal("status", pushed.Event);
        using (var doc = JsonDocument.Parse(pushed.Data!))
        {
            Assert.Equal(startedAt, doc.RootElement.GetProperty("sync").GetProperty("last_started_at").GetDateTimeOffset());
        }

        // Wait for periodic heartbeat without calling Notify().
        var heartbeat = await ReadSseMessageAsync(reader, cts.Token);
        Assert.Equal("status", heartbeat.Event);
        Assert.NotNull(heartbeat.Data);

        await cts.CancelAsync();
        response.Dispose();

        await WaitUntilAsync(() => _statusNotifier.SubscriberCount == 0, TimeSpan.FromSeconds(2));
        Assert.Equal(0, _statusNotifier.SubscriberCount);
    }

    [Theory]
    [InlineData("/api/ui/logs/stream")]
    [InlineData("/api/ui/status/stream")]
    public async Task SseEndpoints_EnforceUiSetupPolicy(string path)
    {
        using var client = _app.GetTestServer().CreateClient();

        using var unauth = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        using var forbiddenReq = new HttpRequestMessage(HttpMethod.Get, path);
        forbiddenReq.Headers.Add(AuthHeader, "forbidden");
        using var forbidden = await client.SendAsync(forbiddenReq);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    private static HttpRequestMessage AuthorizedRequest(string path)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add(AuthHeader, "admin");
        return req;
    }

    private static async Task<SseMessage> ReadSseMessageAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        string? eventName = null;
        string? id = null;
        string? data = null;
        string? comment = null;

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                throw new EndOfStreamException("SSE stream ended before message delimiter.");
            }

            if (line.Length == 0)
            {
                if (eventName is not null || data is not null || comment is not null)
                {
                    return new SseMessage(eventName, id, data, comment);
                }

                continue;
            }

            if (line.StartsWith(": ", StringComparison.Ordinal))
            {
                comment = line[2..];
            }
            else if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                eventName = line[7..];
            }
            else if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                id = line[4..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data = data is null ? line[6..] : $"{data}\n{line[6..]}";
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    private sealed record SseMessage(string? Event, string? Id, string? Data, string? Comment);

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(AuthHeader, out var values))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var role = values.ToString();
            var group = string.Equals(role, "admin", StringComparison.Ordinal) ? "admins" : "guests";
            var claims = new[]
            {
                new Claim("preferred_username", role),
                new Claim("groups", group),
            };
            var identity = new ClaimsIdentity(claims, AuthScheme);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), AuthScheme);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    private sealed class StubSyncControl : ISyncControlService
    {
        public SyncStatusDto GetStatus() => new() { AutoSyncEnabled = true, IntervalSeconds = 60 };
        public Task<SyncStatusDto> UpdateSettingsAsync(SyncSettingsUpdateDto dto, CancellationToken cancellationToken) =>
            Task.FromResult(GetStatus());
        public bool TryTriggerSync() => true;
        public void QueueSync() { }
    }

    private sealed class StubSourceRegistry : ISourceRegistry
    {
        public Task<IReadOnlyList<IContentSource>> GetSourcesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IContentSource>>([]);
        public bool TryGetSources([NotNullWhen(true)] out IReadOnlyList<IContentSource>? sources)
        {
            sources = null;
            return false;
        }
        public Task<IContentSource?> FindAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult<IContentSource?>(null);
        public IReadOnlyList<SourceProviderError> ProviderErrors => [];
        public Task RefreshNowAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubJobStore : IJobStore
    {
        public Task<IReadOnlyDictionary<string, string>> GetJobIdsByItemAsync(
            IReadOnlyCollection<string> itemRefs, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        public Task<IReadOnlyDictionary<JobStatus, int>> CountByStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<JobStatus, int>>(new Dictionary<JobStatus, int>());
        public Task<JobRecord> CreateAsync(JobRecord job, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRecord>> CreateGroupAsync(IReadOnlyList<JobRecord> releases, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<JobRecord?> GetAsync(int id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRecord>> GetGroupAsync(int groupId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRecord>> GetGroupAsync(ConvyDbContext db, int groupId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<JobRecord?> FindActiveAsync(string provider, string itemRef, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<IReadOnlyList<JobRecord>>> ListGroupsAsync(int limit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRecord>> GetPlacementJobsAsync(string provider, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, JobRecord>> GetLatestByItemRefsAsync(string provider, IReadOnlyCollection<string> itemRefs, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryUpdateAsync(JobRecord updated, JobStatus expectedStatus, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryUpdateAsync(ConvyDbContext db, JobRecord updated, JobStatus expectedStatus, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
