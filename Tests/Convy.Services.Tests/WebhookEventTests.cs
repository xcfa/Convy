using System.Net;
using System.Text.Json;
using Convy.Services.Downloads;
using Convy.Services.Jobs;
using Convy.Services.Media;
using Convy.Services.Webhooks;
using Convy.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Convy.Services.Tests;

public class WebhookEventDispatcherTests
{
    private sealed class FlakyHandler : HttpMessageHandler
    {
        public List<(Uri Uri, string Body)> Requests { get; } = [];
        public Dictionary<string, int> FailuresLeft { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Requests) Requests.Add((request.RequestUri!, body));

            var host = request.RequestUri!.Host;
            lock (FailuresLeft)
            {
                if (FailuresLeft.TryGetValue(host, out var left) && left > 0)
                {
                    FailuresLeft[host] = left - 1;
                    return new HttpResponseMessage(HttpStatusCode.BadGateway);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class Harness : IDisposable
    {
        public OutboxTestDb Db { get; } = new();
        public FakeTime Time { get; } = new();
        public WebhookEventDispatcher Dispatcher { get; }

        public Harness(IReadOnlyList<WebhookConfig> webhooks, FlakyHandler handler, int maxRetries = 5)
        {
            var catalog = new WebhookCatalog(
                new WebhookConfigSource(new StaticOptions<List<WebhookConfig>>([.. webhooks]), NullLogger<WebhookConfigSource>.Instance),
                new EfWebhookStore(Db, Time),
                NullLogger<WebhookCatalog>.Instance);
            var outbox = new EfWebhookOutboxStore(Db, Time);
            var options = new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions
            {
                MaxRetries = maxRetries,
                FirstRetryDelaySeconds = 1,
                MaxRetryDelaySeconds = 10,
                PollIntervalSeconds = 1,
            });
            Dispatcher = new WebhookEventDispatcher(
                catalog,
                outbox,
                new WebhookSender(new HttpClient(handler), NullLogger<WebhookSender>.Instance),
                options,
                Time,
                NullLogger<WebhookEventDispatcher>.Instance);
        }

        public async Task DrainAsync(params WebhookEvent[] events)
        {
            foreach (var evt in events)
            {
                await Dispatcher.EnqueueAsync(evt, CancellationToken.None);
            }

            using var stop = new CancellationTokenSource();
            var run = Dispatcher.RunAsync(stop.Token);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                await using var ctx = Db.CreateDbContext();
                var active = await ctx.WebhookOutbox
                    .Where(e => e.Status == WebhookOutboxStatus.Pending || e.Status == WebhookOutboxStatus.Delivering)
                    .ToListAsync();
                if (active.Count == 0)
                {
                    break;
                }

                var pending = active.Where(e => e.Status == WebhookOutboxStatus.Pending).ToList();
                if (pending.Count == active.Count)
                {
                    var minNext = pending.Min(e => e.NextAttemptAt);
                    var nowUnix = Time.GetUtcNow().ToUnixTimeSeconds();
                    if (minNext > nowUnix)
                    {
                        Time.Now = DateTimeOffset.FromUnixTimeSeconds(minNext);
                        Dispatcher.WakeUp();
                    }
                }

                await Task.Delay(5);
            }

            await stop.CancelAsync();
            await run;
        }

        public void Dispose() => Db.Dispose();
    }

    private static WebhookEvent JobEvent(string? rule) => new(WebhookEvents.JobStatus, rule is null ? [] : [rule],
        new Dictionary<string, object?> { ["event"] = "job_status", ["job_id"] = "j_1", ["status"] = "completed", ["files"] = new[] { "a", "b" } });

    [Fact]
    public async Task OnlySubscribedWebhooksReceiveEvents()
    {
        var handler = new FlakyHandler();
        using var harness = new Harness(
        [
            new WebhookConfig { Url = "http://legacy/" },                                        // linked only
            new WebhookConfig { Url = "http://jobs/", Events = ["job_status", "source_error"] },
            new WebhookConfig { Url = "http://linked/", Events = ["linked"] },
        ], handler);

        await harness.DrainAsync(JobEvent("music"));

        Assert.Equal("jobs", Assert.Single(handler.Requests).Uri.Host);
    }

    [Fact]
    public async Task NamesFilterJobEventsByRule()
    {
        var handler = new FlakyHandler();
        using var harness = new Harness(
        [
            new WebhookConfig { Url = "http://music/", Events = ["job_status"], Names = ["music"] },
            new WebhookConfig { Url = "http://all/", Events = ["job_status"] },
        ], handler);

        await harness.DrainAsync(JobEvent("movies"), JobEvent(null), JobEvent("music"));

        Assert.Equal(["all", "all", "all", "music"], handler.Requests.Select(r => r.Uri.Host).Order());
    }

    [Fact]
    public async Task SourceErrorsIgnoreTheNamesFilter()
    {
        var handler = new FlakyHandler();
        using var harness = new Harness([new WebhookConfig { Url = "http://ops/", Events = ["source_error"], Names = ["music"] }], handler);

        await harness.DrainAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?>()));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task FailedDeliveryIsRetriedUntilAccepted()
    {
        var handler = new FlakyHandler { FailuresLeft = { ["jobs"] = 3 } };
        using var harness = new Harness([new WebhookConfig { Url = "http://jobs/", Events = ["job_status"] }], handler);

        await harness.DrainAsync(JobEvent(null));

        Assert.Equal(4, handler.Requests.Count);
        await using var ctx = harness.Db.CreateDbContext();
        var row = Assert.Single(await ctx.WebhookOutbox.ToListAsync());
        Assert.Equal(WebhookOutboxStatus.Delivered, row.Status);
        Assert.Equal(4, row.AttemptCount);
    }

    [Fact]
    public async Task GivesUpAfterTheMaximumRetries()
    {
        var handler = new FlakyHandler { FailuresLeft = { ["jobs"] = 100 } };
        using var harness = new Harness([new WebhookConfig { Url = "http://jobs/", Events = ["job_status"] }], handler, maxRetries: 5);

        await harness.DrainAsync(JobEvent(null));

        Assert.Equal(6, handler.Requests.Count); // first attempt + 5 retries
        await using var ctx = harness.Db.CreateDbContext();
        var row = Assert.Single(await ctx.WebhookOutbox.ToListAsync());
        Assert.Equal(WebhookOutboxStatus.Failed, row.Status);
        Assert.Equal(6, row.AttemptCount);
        Assert.NotNull(row.ExpiresAt);
    }

    [Fact]
    public async Task ParamsSelectEventFields()
    {
        var handler = new FlakyHandler();
        using var harness = new Harness([new WebhookConfig
        {
            Url = "http://n8n/hook?x=1",
            Events = ["job_status"],
            Params =
            [
                new WebhookParam { Place = WebhookParamPlace.Body, Name = "id", Value = "job_id" },
                new WebhookParam { Place = WebhookParamPlace.Query, Name = "s", Value = "status" },
                new WebhookParam { Place = WebhookParamPlace.Query, Name = "f", Value = "files" },
            ],
        }], handler);

        await harness.DrainAsync(JobEvent(null));

        var (uri, body) = Assert.Single(handler.Requests);
        Assert.Equal("?x=1&s=completed&f=a%2Cb", uri.Query);
        Assert.Equal("""{"id":"j_1"}""", body);
    }

    [Fact]
    public async Task RunDeliversQueuedEventsInOrder()
    {
        var handler = new FlakyHandler();
        using var harness = new Harness([new WebhookConfig { Url = "http://jobs/", Events = ["job_status"] }], handler);
        using var stop = new CancellationTokenSource();

        var run = harness.Dispatcher.RunAsync(stop.Token);
        for (var i = 0; i < 3; i++)
        {
            harness.Dispatcher.Enqueue(new WebhookEvent(WebhookEvents.JobStatus, null, new Dictionary<string, object?> { ["n"] = i }));
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            int count;
            lock (handler.Requests) count = handler.Requests.Count;
            if (count >= 3) break;
            await Task.Delay(10);
        }

        await stop.CancelAsync();
        await run;

        Assert.Equal(["""{"n":0}""", """{"n":1}""", """{"n":2}"""], handler.Requests.Select(r => r.Body));
    }

    [Fact]
    public async Task EventsWithoutSubscribersAreNotQueued()
    {
        using var harness = new Harness([new WebhookConfig { Url = "http://legacy/" }], new FlakyHandler());

        harness.Dispatcher.Enqueue(JobEvent(null)); // nobody listens; must neither throw nor persist

        await using var ctx = harness.Db.CreateDbContext();
        Assert.Empty(await ctx.WebhookOutbox.ToListAsync());
    }
}

public class WebhookConfigSourceTests
{
    private sealed class BrokenMonitor : IOptionsMonitor<List<WebhookConfig>>
    {
        public bool Broken { get; set; }

        public List<WebhookConfig> CurrentValue => Broken
            ? throw new InvalidOperationException("Failed to convert configuration value 'header' to type 'WebhookParamPlace'.")
            : [new WebhookConfig { Url = "http://ok/" }];

        public List<WebhookConfig> Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<List<WebhookConfig>, string?> listener) => null;
    }

    private sealed class ReloadableConfigSource : IConfigurationSource
    {
        public ReloadableConfigProvider Provider { get; } = new();
        public IConfigurationProvider Build(IConfigurationBuilder builder) => Provider;
    }

    private sealed class ReloadableConfigProvider : ConfigurationProvider
    {
        public void SetData(Dictionary<string, string?> data)
        {
            Data = new Dictionary<string, string?>(data, StringComparer.OrdinalIgnoreCase);
            OnReload();
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public void InvalidConfigurationKeepsTheLastGoodOne()
    {
        var monitor = new BrokenMonitor();
        using var source = new WebhookConfigSource(monitor, NullLogger<WebhookConfigSource>.Instance);

        Assert.Single(source.Current);
        monitor.Broken = true;
        Assert.Equal("http://ok/", Assert.Single(source.Current).Url);
    }

    [Fact]
    public void InvalidHeadersAreStrippedOnLoadAndLoggedOnceWithoutLeakingValues()
    {
        var monitor = new StaticOptions<List<WebhookConfig>>(
        [
            new WebhookConfig
            {
                Name = "n8n",
                Url = "http://n8n/hook",
                Headers =
                [
                    new WebhookHeader { Name = "", Value = "empty-name-secret" },
                    new WebhookHeader { Name = "Bad Name", Value = "bad-name-secret" },
                    new WebhookHeader { Name = "Host", Value = "reserved-secret" },
                    new WebhookHeader { Name = "X-Convy-Test", Value = "test-header-secret" },
                    new WebhookHeader { Name = "X-Ctrl", Value = "ctrl-secret\r\ninjected" },
                    new WebhookHeader { Name = "X-Long", Value = new string('s', WebhookHeader.MaxValueLength + 1) },
                    new WebhookHeader { Name = "X-Empty", Value = "   " },
                    new WebhookHeader { Name = "X-Api-Key", Value = "first-valid-secret" },
                    new WebhookHeader { Name = "x-api-key", Value = "duplicate-secret" },
                ],
            },
        ]);
        var logger = new ListLogger<WebhookConfigSource>();
        using var source = new WebhookConfigSource(monitor, logger);

        var first = source.Current;
        var second = source.Current;

        var webhook = Assert.Single(first);
        Assert.Equal("http://n8n/hook", webhook.Url);
        var kept = Assert.Single(webhook.Headers!);
        Assert.Equal("X-Api-Key", kept.Name);
        Assert.Equal("first-valid-secret", kept.Value);
        Assert.Same(first, second);

        // 8 invalid/duplicate headers logged once at Error level, never leaking any secret value.
        Assert.Equal(8, logger.Entries.Count);
        Assert.All(logger.Entries, e => Assert.Equal(LogLevel.Error, e.Level));
        foreach (var secret in new[] { "empty-name-secret", "bad-name-secret", "reserved-secret", "test-header-secret", "ctrl-secret", "first-valid-secret", "duplicate-secret" })
        {
            Assert.All(logger.Entries, e => Assert.DoesNotContain(secret, e.Message));
        }
    }

    [Fact]
    public void DuplicateHeaderNameKeepsFirstValidOccurrence()
    {
        var monitor = new StaticOptions<List<WebhookConfig>>(
        [
            new WebhookConfig
            {
                Name = "hook",
                Url = "http://hook/",
                Headers =
                [
                    new WebhookHeader { Name = "X-Token", Value = "bad\nvalue" },
                    new WebhookHeader { Name = "x-token", Value = "good-value" },
                    new WebhookHeader { Name = "X-TOKEN", Value = "second-good" },
                ],
            },
        ]);
        var logger = new ListLogger<WebhookConfigSource>();
        using var source = new WebhookConfigSource(monitor, logger);

        var kept = Assert.Single(Assert.Single(source.Current).Headers!);
        Assert.Equal("x-token", kept.Name);
        Assert.Equal("good-value", kept.Value);
        Assert.Equal(2, logger.Entries.Count);
    }

    [Fact]
    public void HotReloadValidatesAndLogsOncePerConfigVersion()
    {
        var configSource = new ReloadableConfigSource();
        var current = new List<WebhookConfig> { new() { Name = "hook", Url = "http://hook/" } };
        var config = new ConfigurationBuilder().Add(configSource).Build();
        var logger = new ListLogger<WebhookConfigSource>();

        using var source = new WebhookConfigSource(() => current, logger, config);

        Assert.Empty(logger.Entries);
        Assert.Single(source.Current);

        // Hot-reload introduces an invalid header -> validated and logged immediately on reload.
        current =
        [
            new WebhookConfig
            {
                Name = "hook",
                Url = "http://hook/",
                Headers =
                [
                    new WebhookHeader { Name = "Content-Length", Value = "123-secret" },
                    new WebhookHeader { Name = "Authorization", Value = "Bearer valid-token" },
                ],
            },
        ];
        configSource.Provider.SetData(new Dictionary<string, string?> { ["v"] = "2" });

        Assert.Single(logger.Entries);
        Assert.DoesNotContain("123-secret", logger.Entries[0].Message);

        // Repeated reads of Current do not spam logs.
        var afterReload = source.Current;
        _ = source.Current;
        Assert.Single(logger.Entries);
        Assert.Equal("Authorization", Assert.Single(Assert.Single(afterReload).Headers!).Name);

        // Reload to valid clears deduplication; a subsequent bad reload logs again.
        current = [new WebhookConfig { Name = "hook", Url = "http://hook/" }];
        configSource.Provider.SetData(new Dictionary<string, string?> { ["v"] = "3" });
        Assert.Single(logger.Entries);

        current =
        [
            new WebhookConfig
            {
                Name = "hook",
                Url = "http://hook/",
                Headers = [new WebhookHeader { Name = "Content-Length", Value = "456-secret" }],
            },
        ];
        configSource.Provider.SetData(new Dictionary<string, string?> { ["v"] = "4" });

        Assert.Equal(2, logger.Entries.Count);
        Assert.Null(Assert.Single(source.Current).Headers);
    }

    [Fact]
    public void UnbindableReloadDoesNotThrowAndKeepsLastGoodConfig()
    {
        var configSource = new ReloadableConfigSource();
        var broken = false;
        var url = "http://good.example/hook";
        var config = new ConfigurationBuilder().Add(configSource).Build();
        var logger = new ListLogger<WebhookConfigSource>();

        using var source = new WebhookConfigSource(
            () => broken
                ? throw new InvalidOperationException("Failed to convert configuration value 'header' to type 'WebhookParamPlace'.")
                : [new WebhookConfig { Name = "hook", Url = url }],
            logger,
            config);

        Assert.Equal("http://good.example/hook", Assert.Single(source.Current).Url);
        Assert.Empty(logger.Entries);

        // Reload throws during binding -> must not escape reload, logs once, keeps last good config.
        broken = true;
        configSource.Provider.SetData(new Dictionary<string, string?> { ["v"] = "broken" });

        Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, logger.Entries[0].Level);
        Assert.Equal("http://good.example/hook", Assert.Single(source.Current).Url);
        _ = source.Current;
        Assert.Single(logger.Entries);

        // Fixing the config on the next reload recovers cleanly.
        broken = false;
        url = "http://recovered.example/hook";
        configSource.Provider.SetData(new Dictionary<string, string?> { ["v"] = "recovered" });

        Assert.Equal("http://recovered.example/hook", Assert.Single(source.Current).Url);
    }

    [Fact]
    public async Task StaleReadCannotOverwriteNewerReloadedConfig()
    {
        var configSource = new ReloadableConfigSource();
        var config = new ConfigurationBuilder().Add(configSource).Build();
        var logger = new ListLogger<WebhookConfigSource>();

        var staleLoaderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleLoader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callNumber = 0;

        using var source = new WebhookConfigSource(
            () =>
            {
                var call = Interlocked.Increment(ref callNumber);
                if (call == 1)
                {
                    return [new WebhookConfig { Name = "v0", Url = "http://v0.example/hook" }];
                }

                if (call == 2)
                {
                    // Simulate a slow read of version 1 that pauses while version 2 reloads and finishes first.
                    staleLoaderEntered.SetResult();
                    releaseStaleLoader.Task.GetAwaiter().GetResult();
                    return [new WebhookConfig { Name = "v1-stale", Url = "http://v1-stale.example/hook" }];
                }

                return [new WebhookConfig { Name = "v2-fresh", Url = "http://v2-fresh.example/hook" }];
            },
            logger,
            config);

        Assert.Equal("http://v0.example/hook", Assert.Single(source.Current).Url);

        // Start reload #1 on a background thread; its loader blocks after reading version 1.
        var slowReload = Task.Run(() => configSource.Provider.SetData(new Dictionary<string, string?> { ["v"] = "1" }));
        await staleLoaderEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While reload #1 is blocked in _loader(), reload #2 completes and applies version 2.
        configSource.Provider.SetData(new Dictionary<string, string?> { ["v"] = "2" });
        Assert.Equal("http://v2-fresh.example/hook", Assert.Single(source.Current).Url);

        // Release reload #1; its stale v1 result must NOT overwrite v2.
        releaseStaleLoader.SetResult();
        await slowReload.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("http://v2-fresh.example/hook", Assert.Single(source.Current).Url);
    }

    [Fact]
    public void EnqueueNeverThrows()
    {
        using var db = new TestDb();
        var catalog = new WebhookCatalog(
            new WebhookConfigSource(
                new StaticOptions<List<WebhookConfig>>([new WebhookConfig { Url = "http://hook/", Events = ["job_status"] }]),
                NullLogger<WebhookConfigSource>.Instance),
            new EfWebhookStore(db, new FakeTime()),
            NullLogger<WebhookCatalog>.Instance);

        var dispatcher = new WebhookEventDispatcher(
            catalog,
            new ThrowingOutboxStore(),
            new WebhookSender(new HttpClient(), NullLogger<WebhookSender>.Instance),
            new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions()),
            TimeProvider.System,
            NullLogger<WebhookEventDispatcher>.Instance);

        dispatcher.Enqueue(new WebhookEvent(WebhookEvents.JobStatus, null, new Dictionary<string, object?>()));
    }

    private sealed class ThrowingOutboxStore : IWebhookOutboxStore
    {
        public Task EnqueueAsync(IReadOnlyList<NewWebhookOutboxItem> items, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("bad db");

        public Task<int> RecoverInFlightAsync(CancellationToken cancellationToken) => Task.FromResult(0);
        public Task<IReadOnlyList<string>> GetPendingWebhookIdsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<OutboxClaimResult> TryClaimNextAsync(string webhookId, CancellationToken cancellationToken) => Task.FromResult(new OutboxClaimResult(null, null));
        public Task MarkDeliveredAsync(int id, DateTimeOffset expiresAt, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkRetryAsync(int id, long nextAttemptAtUnixSeconds, string? lastError, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkFailedAsync(int id, string? lastError, DateTimeOffset expiresAt, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkCancelledAsync(int id, string? reason, DateTimeOffset expiresAt, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<int> PurgeExpiredAsync(CancellationToken cancellationToken) => Task.FromResult(0);
    }
}

public class JobStatusEventTests
{
    [Fact]
    public void BodyMatchesTheContract()
    {
        var job = new JobRecord
        {
            Id = 42,
            Provider = DownloadProviders.Slskd,
            ItemRef = "bob/album",
            Category = "music",
            ClientCategory = "Music",
            Title = "Evanescence - Fallen",
            Status = JobStatus.Completed,
            Rule = "music",
            TargetPath = "/data/media/music/Evanescence/2003 - Fallen",
            SizeBytes = 432000000,
            FileCount = 250,
            PlacedFiles = Enumerable.Range(1, 250).Select(i => $"{i:000}.flac").ToList(),
        };

        var webhookEvent = WebhookJobEvents.ToEvent(new JobStatusChange(JobState.From([job]), JobStatus.Placing));
        var json = JsonSerializer.SerializeToElement(webhookEvent.Payload);

        Assert.Equal("job_status", webhookEvent.Name);
        Assert.Equal(["music"], webhookEvent.RuleNames);
        Assert.Equal("job_status", json.GetProperty("event").GetString());
        Assert.Equal("j_42", json.GetProperty("job_id").GetString());
        Assert.Equal("completed", json.GetProperty("status").GetString());
        Assert.Equal("placing", json.GetProperty("previous_status").GetString());
        Assert.Equal("slskd", json.GetProperty("provider").GetString());
        Assert.Equal("music", json.GetProperty("category").GetString());
        Assert.Equal("/data/media/music/Evanescence/2003 - Fallen", json.GetProperty("path").GetString());
        Assert.Equal(200, json.GetProperty("files").GetArrayLength());
        Assert.Equal(250, json.GetProperty("files_total").GetInt32());
        Assert.Equal(432000000, json.GetProperty("size_bytes").GetInt64());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("error").ValueKind);
        Assert.False(json.TryGetProperty("releases", out _));
    }

    [Fact]
    public void OriginIsNestedAndAlsoFlatForParams()
    {
        var job = new JobRecord
        {
            Id = 7, Provider = "qbittorrent", ItemRef = "h", Category = "manga", Title = "Berserk", Status = JobStatus.Completed,
            SourceId = "prowlarr:3", OriginUrl = "https://tracker.example/topic/9", OriginQuery = "berserk",
        };

        var json = JsonSerializer.SerializeToElement(WebhookJobEvents.ToEvent(new JobStatusChange(JobState.From([job]), null)).Payload);

        var origin = json.GetProperty("origin");
        Assert.Equal("prowlarr:3", origin.GetProperty("source").GetString());
        Assert.Equal("https://tracker.example/topic/9", origin.GetProperty("url").GetString());
        Assert.Equal("berserk", origin.GetProperty("query").GetString());
        Assert.Equal("prowlarr:3", json.GetProperty("origin_source").GetString());
        Assert.Equal("https://tracker.example/topic/9", json.GetProperty("origin_url").GetString());
        Assert.Equal("berserk", json.GetProperty("origin_query").GetString());
    }

    [Fact]
    public void OriginPartsMayBeMissing()
    {
        var job = new JobRecord
        {
            Id = 8, Provider = "slskd", ItemRef = "bob/album", Category = "music", Title = "Album", Status = JobStatus.Queued,
            SourceId = "soulseek", OriginQuery = "album",
        };

        var json = JsonSerializer.SerializeToElement(WebhookJobEvents.ToEvent(new JobStatusChange(JobState.From([job]), null)).Payload);

        Assert.Equal(JsonValueKind.Null, json.GetProperty("origin").GetProperty("url").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("origin_url").ValueKind);
        Assert.Equal("soulseek", json.GetProperty("origin_source").GetString());
    }

    [Fact]
    public void ReleasesCarryTheirOwnOriginAndTheJobOnlyACommonOne()
    {
        JobRecord Release(int id, string url) => new()
        {
            Id = id, GroupId = 1, Provider = "qbittorrent", ItemRef = $"h{id}", Category = "manga", Title = $"R{id}", Status = JobStatus.Queued,
            SourceId = "prowlarr:3", OriginUrl = url,
        };

        var json = JsonSerializer.SerializeToElement(
            WebhookJobEvents.ToEvent(new JobStatusChange(JobState.From([Release(1, "https://t/1"), Release(2, "https://t/2")]), null)).Payload);

        Assert.Equal(JsonValueKind.Null, json.GetProperty("origin").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("origin_url").ValueKind);
        var releases = json.GetProperty("releases");
        Assert.Equal("https://t/1", releases[0].GetProperty("origin").GetProperty("url").GetString());
        Assert.Equal("https://t/2", releases[1].GetProperty("origin").GetProperty("url").GetString());
    }

    [Fact]
    public void NewJobHasNoPreviousStatus()
    {
        var job = new JobRecord
        {
            Id = 1, Provider = "qbittorrent", ItemRef = "h", Category = "movies", Title = "M", Status = JobStatus.Queued, FileCount = 3,
        };

        var json = JsonSerializer.SerializeToElement(WebhookJobEvents.ToEvent(new JobStatusChange(JobState.From([job]), null)).Payload);

        Assert.Equal(JsonValueKind.Null, json.GetProperty("previous_status").ValueKind);
        Assert.Equal(0, json.GetProperty("files").GetArrayLength());
        Assert.Equal(3, json.GetProperty("files_total").GetInt32());
    }
}

public class SourceHealthMonitorTests
{
    [Fact]
    public void RaisesSourceErrorOnTransitionsIntoFailureOnly()
    {
        var queue = new RecordingQueue();
        var monitor = Media.Health(queue);

        monitor.Report("prowlarr:12", "ok", null);
        monitor.Report("prowlarr:12", "error", "Indexer is failing");
        monitor.Report("prowlarr:12", "error", "still failing");         // no repeat
        monitor.Report("prowlarr:12", "timeout", null);                  // says nothing
        monitor.Report("prowlarr:12", "auth_failed", "cookies expired"); // different failure
        monitor.Report("prowlarr:12", "empty", null);
        monitor.Report("prowlarr:12", "error", "again");

        Assert.Equal(["error", "auth_failed", "error"], queue.Events.Select(e => (string)e.Payload["status"]!));
        var first = queue.Events[0];
        Assert.Equal("source_error", first.Name);
        Assert.Equal("prowlarr:12", first.Payload["source"]);
        Assert.Equal("Indexer is failing", first.Payload["message"]);
    }

    [Fact]
    public async Task SearchReportsFailingSources()
    {
        using var db = new TestDb();
        var time = new FakeTime();
        var queue = new RecordingQueue();
        var failing = new FakeSource("prowlarr:1") { Failure = new SourceException(SourceErrorKind.AuthFailed, "Prowlarr rejected the API key.") };
        var health = Media.Health(queue);
        var service = new SearchService(
            Media.Catalog(Media.Categories("prowlarr:1")),
            new SourceRegistry([new StaticProvider(failing)], health, time, NullLogger<SourceRegistry>.Instance),
            new EfSearchCache(db, time),
            health,
            new StaticOptions<SearchOptions>(new SearchOptions { SourceTimeoutSeconds = 1 }),
            time,
            NullLogger<SearchService>.Instance);

        await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        var sourceError = Assert.Single(queue.Events);
        Assert.Equal("auth_failed", sourceError.Payload["status"]);
    }

    [Fact]
    public async Task RegistryReportsAFailingProviderBeforeAnySourceIsKnown()
    {
        var queue = new RecordingQueue();
        var provider = new StaticProvider { Failure = new SourceException(SourceErrorKind.AuthFailed, "Prowlarr rejected the API key.") };
        var registry = new SourceRegistry([provider], Media.Health(queue), new FakeTime(), NullLogger<SourceRegistry>.Instance);

        await registry.GetSourcesAsync(CancellationToken.None);

        var sourceError = Assert.Single(queue.Events);
        Assert.Equal("static", sourceError.Payload["source"]);
        Assert.Equal("auth_failed", sourceError.Payload["status"]);
    }

    [Fact]
    public void RaisesSourceErrorOnChallengeTransitions()
    {
        var queue = new RecordingQueue();
        var monitor = Media.Health(queue);

        monitor.Report("ext:1", "ok", null);
        monitor.Report("ext:1", "challenge", "Solve captcha");
        monitor.Report("ext:1", "challenge", "Still blocked"); // no repeat
        monitor.Report("ext:1", "ok", null);
        monitor.Report("ext:1", "challenge", "Again");

        Assert.Equal(["challenge", "challenge"], queue.Events.Select(e => (string)e.Payload["status"]!));
        Assert.Equal("Solve captcha", queue.Events[0].Payload["message"]);
    }

    [Fact]
    public async Task SearchReportsChallengeSources()
    {
        using var db = new TestDb();
        var time = new FakeTime();
        var queue = new RecordingQueue();
        var failing = new FakeSource("ext:1")
        {
            Failure = new SourceException(SourceErrorKind.Challenge, "Bot check required.")
            {
                ChallengeUrl = new Uri("https://example.test/challenge/1"),
                ChallengeId = "chk_1",
            },
        };
        var health = Media.Health(queue);
        var service = new SearchService(
            Media.Catalog(Media.Categories("ext:1")),
            new SourceRegistry([new StaticProvider(failing)], health, time, NullLogger<SourceRegistry>.Instance),
            new EfSearchCache(db, time),
            health,
            new StaticOptions<SearchOptions>(new SearchOptions { SourceTimeoutSeconds = 1 }),
            time,
            NullLogger<SearchService>.Instance);

        await service.StartAsync("music", ["q"], null, cancellationToken: CancellationToken.None);

        var sourceError = Assert.Single(queue.Events);
        Assert.Equal("challenge", sourceError.Payload["status"]);
    }

    [Fact]
    public async Task RegistryReportsChallengeOnProviderFailure()
    {
        var queue = new RecordingQueue();
        var provider = new StaticProvider { Failure = new SourceException(SourceErrorKind.Challenge, "Bot check required.") };
        var registry = new SourceRegistry([provider], Media.Health(queue), new FakeTime(), NullLogger<SourceRegistry>.Instance);

        await registry.GetSourcesAsync(CancellationToken.None);

        var sourceError = Assert.Single(queue.Events);
        Assert.Equal("static", sourceError.Payload["source"]);
        Assert.Equal("challenge", sourceError.Payload["status"]);
    }
}
