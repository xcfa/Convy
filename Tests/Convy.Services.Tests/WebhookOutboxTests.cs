using System.Net;
using System.Text.Json;
using Convy.Data.Context;
using Convy.Data.Entities;
using Convy.Services.Jobs;
using Convy.Services.Ui;
using Convy.Services.Webhooks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Convy.Services.Tests;

/// <summary>
/// Named shared-cache in-memory SQLite factory where every <see cref="ConvyDbContext"/> opens its own
/// <see cref="SqliteConnection"/> (matching production <c>AddDbContextFactory</c>), allowing concurrent
/// per-webhook workers and test queries without sharing a single non-thread-safe connection instance.
/// </summary>
internal sealed class OutboxTestDb : IDbContextFactory<ConvyDbContext>, IDisposable
{
    private readonly SqliteConnection _keeper;
    private readonly DbContextOptions<ConvyDbContext> _options;

    public OutboxTestDb()
    {
        var connectionString = $"Data Source=outbox_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keeper = new SqliteConnection(connectionString);
        _keeper.Open();
        _options = new DbContextOptionsBuilder<ConvyDbContext>().UseSqlite(connectionString).Options;
        using var db = CreateDbContext();
        db.Database.EnsureCreated();
    }

    public ConvyDbContext CreateDbContext() => new(_options);

    public void Dispose() => _keeper.Dispose();
}

public class WebhookOutboxTests
{
    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public List<(Uri Uri, string Body, Dictionary<string, string[]> Headers)> Requests { get; } = [];
        public Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>>? OnSend { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var headers = request.Headers.ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
            lock (Requests)
            {
                Requests.Add((request.RequestUri!, body, headers));
            }

            if (OnSend is not null)
            {
                return await OnSend(request, body, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.True(await predicate(), "Timed out waiting for condition.");
    }

    [Fact]
    public async Task PersistsAndDeliversLinkedJobStatusAndSourceErrorEndToEnd()
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var fileOptions = new StaticOptions<List<WebhookConfig>>(
        [
            new WebhookConfig
            {
                Name = "all-events",
                Url = "http://receiver.example/hook",
                Events = [WebhookEvents.Linked, WebhookEvents.JobStatus, WebhookEvents.SourceError],
            },
        ]);
        var catalog = new WebhookCatalog(
            new WebhookConfigSource(fileOptions, NullLogger<WebhookConfigSource>.Instance),
            new EfWebhookStore(db, time),
            NullLogger<WebhookCatalog>.Instance);
        var outbox = new EfWebhookOutboxStore(db, time);
        var handler = new RecordingHttpHandler();
        var dispatcher = new WebhookEventDispatcher(
            catalog,
            outbox,
            new WebhookSender(new HttpClient(handler), NullLogger<WebhookSender>.Instance),
            new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions()),
            time,
            NullLogger<WebhookEventDispatcher>.Instance);
        var notifier = new WebhookNotifier(catalog, outbox, dispatcher, NullLogger<WebhookNotifier>.Instance);
        var jobEvents = new WebhookJobEvents(dispatcher, NullLogger<WebhookJobEvents>.Instance);
        var sourceHealth = new SourceHealthMonitor(dispatcher, NullLogger<SourceHealthMonitor>.Instance);

        // 1. linked
        var batch = new WebhookBatch();
        batch.AddLinked("movies", new Dictionary<string, string> { ["hash"] = "h1", ["name"] = "Film" });
        await notifier.NotifyAsync(batch, CancellationToken.None);

        // 2. job_status
        var job = new JobRecord { Id = 1, Provider = "qbittorrent", ItemRef = "h1", Category = "movies", Title = "Film", Status = JobStatus.Completed };
        await jobEvents.PublishAsync(new JobStatusChange(JobState.From([job]), JobStatus.Placing), CancellationToken.None);

        // 3. source_error
        sourceHealth.Report("prowlarr:1", "error", "Indexer down");

        // All 3 rows are persisted in SQLite before the dispatcher even starts.
        await using (var ctx = db.CreateDbContext())
        {
            var persisted = await ctx.WebhookOutbox.OrderBy(e => e.Id).ToListAsync();
            Assert.Equal([WebhookEvents.Linked, WebhookEvents.JobStatus, WebhookEvents.SourceError], persisted.Select(e => e.EventName));
            Assert.All(persisted, e => Assert.Equal(WebhookOutboxStatus.Pending, e.Status));
        }

        // Start dispatcher and wait for all 3 to deliver.
        using var stop = new CancellationTokenSource();
        var run = dispatcher.RunAsync(stop.Token);

        await WaitUntilAsync(async () =>
        {
            await using var ctx = db.CreateDbContext();
            return await ctx.WebhookOutbox.CountAsync(e => e.Status == WebhookOutboxStatus.Delivered) == 3;
        });

        await stop.CancelAsync();
        await run;

        Assert.Equal(3, handler.Requests.Count);
        var deliveredEvents = handler.Requests
            .Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("event").GetString())
            .ToList();
        Assert.Equal([WebhookEvents.Linked, WebhookEvents.JobStatus, WebhookEvents.SourceError], deliveredEvents);

        await using (var ctx = db.CreateDbContext())
        {
            var rows = await ctx.WebhookOutbox.ToListAsync();
            Assert.All(rows, r =>
            {
                Assert.Equal(WebhookOutboxStatus.Delivered, r.Status);
                Assert.Equal(1, r.AttemptCount);
                Assert.NotNull(r.CompletedAt);
                Assert.NotNull(r.ExpiresAt);
            });
        }
    }

    [Fact]
    public async Task RestartRecovery_DeliversPendingAndInFlightDeliveringRows()
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var now = time.GetUtcNow();

        // Seed one row left in "delivering" (simulated crash mid-delivery) and one in "pending".
        await using (var ctx = db.CreateDbContext())
        {
            ctx.WebhookOutbox.AddRange(
                new WebhookOutboxEntry
                {
                    WebhookId = "file:name:ops",
                    EventName = WebhookEvents.SourceError,
                    BodyJson = """{"event":"source_error","seq":1}""",
                    Status = WebhookOutboxStatus.Delivering,
                    AttemptCount = 0,
                    NextAttemptAt = now.ToUnixTimeSeconds(),
                    CreatedAt = now,
                    UpdatedAt = now,
                },
                new WebhookOutboxEntry
                {
                    WebhookId = "file:name:ops",
                    EventName = WebhookEvents.SourceError,
                    BodyJson = """{"event":"source_error","seq":2}""",
                    Status = WebhookOutboxStatus.Pending,
                    AttemptCount = 0,
                    NextAttemptAt = now.ToUnixTimeSeconds(),
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            await ctx.SaveChangesAsync();
        }

        // Brand-new dispatcher instance starts against the same SQLite DB.
        var catalog = new WebhookCatalog(
            new WebhookConfigSource(
                new StaticOptions<List<WebhookConfig>>([new WebhookConfig { Name = "ops", Url = "http://ops.example/hook", Events = [WebhookEvents.SourceError] }]),
                NullLogger<WebhookConfigSource>.Instance),
            new EfWebhookStore(db, time),
            NullLogger<WebhookCatalog>.Instance);
        var handler = new RecordingHttpHandler();
        var dispatcher = new WebhookEventDispatcher(
            catalog,
            new EfWebhookOutboxStore(db, time),
            new WebhookSender(new HttpClient(handler), NullLogger<WebhookSender>.Instance),
            new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions()),
            time,
            NullLogger<WebhookEventDispatcher>.Instance);

        using var stop = new CancellationTokenSource();
        var run = dispatcher.RunAsync(stop.Token);

        await WaitUntilAsync(async () =>
        {
            await using var ctx = db.CreateDbContext();
            return await ctx.WebhookOutbox.CountAsync(e => e.Status == WebhookOutboxStatus.Delivered) == 2;
        });

        await stop.CancelAsync();
        await run;

        Assert.Equal(["""{"event":"source_error","seq":1}""", """{"event":"source_error","seq":2}"""], handler.Requests.Select(r => r.Body));
    }

    [Fact]
    public async Task HeadOfLineIsolation_SlowOrFailingWebhookDoesNotDelayHealthyWebhook()
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var catalog = new WebhookCatalog(
            new WebhookConfigSource(
                new StaticOptions<List<WebhookConfig>>(
                [
                    new WebhookConfig { Name = "slow", Url = "http://slow.example/hook", Events = [WebhookEvents.SourceError] },
                    new WebhookConfig { Name = "healthy", Url = "http://healthy.example/hook", Events = [WebhookEvents.SourceError] },
                ]),
                NullLogger<WebhookConfigSource>.Instance),
            new EfWebhookStore(db, time),
            NullLogger<WebhookCatalog>.Instance);

        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHttpHandler
        {
            OnSend = async (req, _, ct) =>
            {
                if (req.RequestUri!.Host == "slow.example")
                {
                    slowStarted.TrySetResult();
                    return await releaseSlow.Task.WaitAsync(ct);
                }

                return new HttpResponseMessage(HttpStatusCode.OK);
            },
        };

        var dispatcher = new WebhookEventDispatcher(
            catalog,
            new EfWebhookOutboxStore(db, time),
            new WebhookSender(new HttpClient(handler), NullLogger<WebhookSender>.Instance),
            new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions { MaxRetries = 3, FirstRetryDelaySeconds = 60 }),
            time,
            NullLogger<WebhookEventDispatcher>.Instance);

        using var stop = new CancellationTokenSource();
        var run = dispatcher.RunAsync(stop.Token);

        // Enqueue first event for both webhooks; slow hangs mid-HTTP.
        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["n"] = 1 }), CancellationToken.None);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While slow is still blocked, enqueue two more events; healthy must deliver all 3 immediately.
        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["n"] = 2 }), CancellationToken.None);
        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["n"] = 3 }), CancellationToken.None);

        await WaitUntilAsync(() =>
        {
            lock (handler.Requests)
            {
                return Task.FromResult(handler.Requests.Count(r => r.Uri.Host == "healthy.example") == 3);
            }
        });

        // Release slow with a 500 error so it enters backoff, then send a 4th event -> healthy still delivers immediately.
        releaseSlow.TrySetResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["n"] = 4 }), CancellationToken.None);

        await WaitUntilAsync(() =>
        {
            lock (handler.Requests)
            {
                return Task.FromResult(handler.Requests.Count(r => r.Uri.Host == "healthy.example") == 4);
            }
        });

        await stop.CancelAsync();
        await run;

        List<string> healthyBodies;
        lock (handler.Requests)
        {
            healthyBodies = handler.Requests.Where(r => r.Uri.Host == "healthy.example").Select(r => r.Body).ToList();
        }
        Assert.Equal(["""{"n":1}""", """{"n":2}""", """{"n":3}""", """{"n":4}"""], healthyBodies);
    }

    [Fact]
    public async Task PerWebhookFifoAndExponentialBackoffCappedAtMaxRetryDelay()
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var t0 = time.GetUtcNow();

        var catalog = new WebhookCatalog(
            new WebhookConfigSource(
                new StaticOptions<List<WebhookConfig>>([new WebhookConfig { Name = "flaky", Url = "http://flaky.example/hook", Events = [WebhookEvents.SourceError] }]),
                NullLogger<WebhookConfigSource>.Instance),
            new EfWebhookStore(db, time),
            NullLogger<WebhookCatalog>.Instance);

        var handler = new RecordingHttpHandler
        {
            OnSend = (_, body, _) => Task.FromResult(
                body.Contains("\"seq\":1")
                    ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("bad gateway") }
                    : new HttpResponseMessage(HttpStatusCode.OK)),
        };

        var options = new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions
        {
            MaxRetries = 4,
            FirstRetryDelaySeconds = 2,
            MaxRetryDelaySeconds = 10,
            PollIntervalSeconds = 60,
        });

        var dispatcher = new WebhookEventDispatcher(
            catalog,
            new EfWebhookOutboxStore(db, time),
            new WebhookSender(new HttpClient(handler), NullLogger<WebhookSender>.Instance),
            options,
            time,
            NullLogger<WebhookEventDispatcher>.Instance);

        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["seq"] = 1 }), CancellationToken.None);
        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["seq"] = 2 }), CancellationToken.None);

        using var stop = new CancellationTokenSource();
        var run = dispatcher.RunAsync(stop.Token);

        // Expected backoff steps after attempts 1..4: +2s, +4s, +8s, +10s (capped from 16s)
        var expectedDelays = new[] { 2, 4, 8, 10 };
        var expectedUnix = t0.ToUnixTimeSeconds();

        for (var attempt = 1; attempt <= expectedDelays.Length; attempt++)
        {
            expectedUnix += expectedDelays[attempt - 1];
            var targetAttempt = attempt;
            var targetNext = expectedUnix;

            await WaitUntilAsync(async () =>
            {
                await using var ctx = db.CreateDbContext();
                var first = await ctx.WebhookOutbox.OrderBy(e => e.Id).FirstAsync();
                return first.Status == WebhookOutboxStatus.Pending && first.AttemptCount == targetAttempt;
            });

            await using (var ctx = db.CreateDbContext())
            {
                var rows = await ctx.WebhookOutbox.OrderBy(e => e.Id).ToListAsync();
                Assert.Equal(targetNext, rows[0].NextAttemptAt);
                // Strict FIFO: second row must NOT be attempted while first row is still pending retry.
                Assert.Equal(WebhookOutboxStatus.Pending, rows[1].Status);
                Assert.Equal(0, rows[1].AttemptCount);
            }

            // Advance time to exact NextAttemptAt and wake worker.
            time.Now = DateTimeOffset.FromUnixTimeSeconds(targetNext);
            dispatcher.WakeUp();
        }

        // 5th attempt (initial + 4 retries) fails -> row 1 transitions to "failed", and row 2 is delivered next!
        await WaitUntilAsync(async () =>
        {
            await using var ctx = db.CreateDbContext();
            var rows = await ctx.WebhookOutbox.OrderBy(e => e.Id).ToListAsync();
            return rows[0].Status == WebhookOutboxStatus.Failed && rows[1].Status == WebhookOutboxStatus.Delivered;
        });

        await stop.CancelAsync();
        await run;

        await using (var ctx = db.CreateDbContext())
        {
            var rows = await ctx.WebhookOutbox.OrderBy(e => e.Id).ToListAsync();
            Assert.Equal(WebhookOutboxStatus.Failed, rows[0].Status);
            Assert.Equal(5, rows[0].AttemptCount);
            Assert.Contains("502", rows[0].LastError);
            Assert.NotNull(rows[0].ExpiresAt);

            Assert.Equal(WebhookOutboxStatus.Delivered, rows[1].Status);
            Assert.Equal(1, rows[1].AttemptCount);
        }

        // Verify strict FIFO in HTTP requests: 5 attempts of seq:1, followed by 1 attempt of seq:2.
        Assert.Equal(6, handler.Requests.Count);
        Assert.All(handler.Requests.Take(5), r => Assert.Contains("\"seq\":1", r.Body));
        Assert.Contains("\"seq\":2", handler.Requests[5].Body);
    }

    [Fact]
    public async Task DeletedOrDisabledWebhookCancelsPendingRowsInsteadOfRetrying()
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var store = new EfWebhookStore(db, time);
        var stored = await store.AddAsync(
            new WebhookConfig { Name = "ui-hook", Url = "http://ui.example/hook", Events = [WebhookEvents.SourceError] },
            enabled: true,
            CancellationToken.None);

        var fileOptions = new StaticOptions<List<WebhookConfig>>(
        [
            new WebhookConfig { Name = "file-hook", Url = "http://file.example/hook", Events = [WebhookEvents.SourceError] },
        ]);
        var catalog = new WebhookCatalog(
            new WebhookConfigSource(fileOptions, NullLogger<WebhookConfigSource>.Instance),
            store,
            NullLogger<WebhookCatalog>.Instance);
        await catalog.ReloadAsync(CancellationToken.None);

        var handler = new RecordingHttpHandler
        {
            OnSend = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
        };
        var dispatcher = new WebhookEventDispatcher(
            catalog,
            new EfWebhookOutboxStore(db, time),
            new WebhookSender(new HttpClient(handler), NullLogger<WebhookSender>.Instance),
            new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions { MaxRetries = 5, FirstRetryDelaySeconds = 2, PollIntervalSeconds = 60 }),
            time,
            NullLogger<WebhookEventDispatcher>.Instance);

        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["k"] = "v" }), CancellationToken.None);

        using var stop = new CancellationTokenSource();
        var run = dispatcher.RunAsync(stop.Token);

        // Both fail their first attempt and enter retry backoff.
        await WaitUntilAsync(async () =>
        {
            await using var ctx = db.CreateDbContext();
            return await ctx.WebhookOutbox.CountAsync(e => e.Status == WebhookOutboxStatus.Pending && e.AttemptCount == 1) == 2;
        });

        // Disable UI webhook and remove file webhook before retry time arrives.
        await store.UpdateAsync(stored.Id, stored.Config, enabled: false, CancellationToken.None);
        await catalog.ReloadAsync(CancellationToken.None);
        fileOptions.CurrentValue = [];

        time.Now += TimeSpan.FromSeconds(5);
        dispatcher.WakeUp();

        await WaitUntilAsync(async () =>
        {
            await using var ctx = db.CreateDbContext();
            return await ctx.WebhookOutbox.CountAsync(e => e.Status == WebhookOutboxStatus.Cancelled) == 2;
        });

        await stop.CancelAsync();
        await run;

        // Still only the 2 initial requests; neither was retried after disable/removal.
        Assert.Equal(2, handler.Requests.Count);
        await using (var ctx = db.CreateDbContext())
        {
            var rows = await ctx.WebhookOutbox.ToListAsync();
            Assert.All(rows, r =>
            {
                Assert.Equal(WebhookOutboxStatus.Cancelled, r.Status);
                Assert.NotNull(r.ExpiresAt);
                Assert.NotNull(r.CompletedAt);
            });
        }
    }

    [Fact]
    public async Task ReorderingFileWebhooksPreservesIdentityAndHandlesDuplicatesAndLongKeys()
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var longUrl = "http://long.example/" + new string('a', 140);
        var fileOptions = new StaticOptions<List<WebhookConfig>>(
        [
            new WebhookConfig { Name = "alpha", Url = "http://alpha.example/hook", Events = [WebhookEvents.SourceError] },
            new WebhookConfig { Url = "http://beta.example/hook", Events = [WebhookEvents.SourceError] },
            new WebhookConfig { Name = "alpha", Url = "http://alpha2.example/hook" },
            new WebhookConfig { Url = longUrl },
            new WebhookConfig { Url = longUrl },
        ]);
        var catalog = new WebhookCatalog(
            new WebhookConfigSource(fileOptions, NullLogger<WebhookConfigSource>.Instance),
            new EfWebhookStore(db, time),
            NullLogger<WebhookCatalog>.Instance);

        var targets = catalog.ActiveTargets;
        Assert.Equal("file:name:alpha", targets[0].WebhookId);
        Assert.Equal("file:url:http://beta.example/hook", targets[1].WebhookId);
        Assert.Equal("file:name:alpha#2", targets[2].WebhookId);
        Assert.StartsWith("file:sha256:", targets[3].WebhookId);
        Assert.True(targets[3].WebhookId.Length <= WebhookCatalog.MaxWebhookIdLength);
        Assert.Equal(targets[3].WebhookId + "#2", targets[4].WebhookId);
        Assert.True(targets[4].WebhookId.Length <= WebhookCatalog.MaxWebhookIdLength);

        // Enqueue an event while alpha is first and beta is second, then swap their order before delivery.
        fileOptions.CurrentValue =
        [
            new WebhookConfig { Name = "alpha", Url = "http://alpha.example/hook", Events = [WebhookEvents.SourceError] },
            new WebhookConfig { Name = "beta", Url = "http://beta.example/hook", Events = [WebhookEvents.SourceError] },
        ];
        var handler = new RecordingHttpHandler();
        var dispatcher = new WebhookEventDispatcher(
            catalog,
            new EfWebhookOutboxStore(db, time),
            new WebhookSender(new HttpClient(handler), NullLogger<WebhookSender>.Instance),
            new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions()),
            time,
            NullLogger<WebhookEventDispatcher>.Instance);

        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["k"] = "1" }), CancellationToken.None);

        // Reorder entries in configuration.yml (beta first, alpha second) before delivery.
        fileOptions.CurrentValue =
        [
            new WebhookConfig { Name = "beta", Url = "http://beta.example/hook", Events = [WebhookEvents.SourceError] },
            new WebhookConfig { Name = "alpha", Url = "http://alpha.example/hook", Events = [WebhookEvents.SourceError] },
        ];

        using var stop = new CancellationTokenSource();
        var run = dispatcher.RunAsync(stop.Token);

        await WaitUntilAsync(async () =>
        {
            await using var ctx = db.CreateDbContext();
            return await ctx.WebhookOutbox.CountAsync(e => e.Status == WebhookOutboxStatus.Delivered) == 2;
        });

        await stop.CancelAsync();
        await run;

        Assert.Equal(["alpha.example", "beta.example"], handler.Requests.Select(r => r.Uri.Host).Order());
    }

    [Fact]
    public async Task LiveHeaderAndUrlResolutionOnRetry_AndNoSecretsStoredInOutbox()
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var store = new EfWebhookStore(db, time);
        var stored = await store.AddAsync(
            new WebhookConfig
            {
                Name = "secret-hook",
                Url = "http://old.example/hook",
                Events = [WebhookEvents.SourceError],
                Headers = [new WebhookHeader { Name = "Authorization", Value = "Bearer old-secret-token" }],
            },
            enabled: true,
            CancellationToken.None);

        var catalog = new WebhookCatalog(
            new WebhookConfigSource(new StaticOptions<List<WebhookConfig>>([]), NullLogger<WebhookConfigSource>.Instance),
            store,
            NullLogger<WebhookCatalog>.Instance);
        await catalog.ReloadAsync(CancellationToken.None);

        var handler = new RecordingHttpHandler
        {
            OnSend = (req, _, _) => Task.FromResult(
                req.RequestUri!.Host == "old.example"
                    ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("invalid token") }
                    : new HttpResponseMessage(HttpStatusCode.OK)),
        };

        var dispatcher = new WebhookEventDispatcher(
            catalog,
            new EfWebhookOutboxStore(db, time),
            new WebhookSender(new HttpClient(handler), NullLogger<WebhookSender>.Instance),
            new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions { MaxRetries = 3, FirstRetryDelaySeconds = 2, PollIntervalSeconds = 60 }),
            time,
            NullLogger<WebhookEventDispatcher>.Instance);

        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["msg"] = "boom" }), CancellationToken.None);

        // Verify secret header value is NEVER persisted in WebhookOutbox.
        await using (var ctx = db.CreateDbContext())
        {
            var row = Assert.Single(await ctx.WebhookOutbox.ToListAsync());
            Assert.DoesNotContain("old-secret-token", row.BodyJson);
            Assert.DoesNotContain("old-secret-token", row.QueryJson ?? "");
            Assert.DoesNotContain("old-secret-token", row.LastError ?? "");
            Assert.DoesNotContain("Authorization", row.BodyJson);
        }

        using var stop = new CancellationTokenSource();
        var run = dispatcher.RunAsync(stop.Token);

        await WaitUntilAsync(async () =>
        {
            await using var ctx = db.CreateDbContext();
            var row = await ctx.WebhookOutbox.FirstAsync();
            return row.Status == WebhookOutboxStatus.Pending && row.AttemptCount == 1;
        });

        // Rotate secret header and fix URL before the retry.
        await store.UpdateAsync(
            stored.Id,
            new WebhookConfig
            {
                Name = "secret-hook",
                Url = "http://new.example/hook",
                Events = [WebhookEvents.SourceError],
                Headers = [new WebhookHeader { Name = "Authorization", Value = "Bearer rotated-secret-token" }],
            },
            enabled: true,
            CancellationToken.None);
        await catalog.ReloadAsync(CancellationToken.None);

        time.Now += TimeSpan.FromSeconds(5);
        dispatcher.WakeUp();

        await WaitUntilAsync(async () =>
        {
            await using var ctx = db.CreateDbContext();
            var row = await ctx.WebhookOutbox.FirstAsync();
            return row.Status == WebhookOutboxStatus.Delivered;
        });

        await stop.CancelAsync();
        await run;

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("old.example", handler.Requests[0].Uri.Host);
        Assert.Equal("Bearer old-secret-token", Assert.Single(handler.Requests[0].Headers["Authorization"]));

        Assert.Equal("new.example", handler.Requests[1].Uri.Host);
        Assert.Equal("Bearer rotated-secret-token", Assert.Single(handler.Requests[1].Headers["Authorization"]));
    }

    [Fact]
    public async Task RetentionPurgeRemovesExpiredTerminalRowsAndKeepsPendingRows()
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var now = time.GetUtcNow();
        var expiresAt = now.AddDays(7).ToUnixTimeSeconds();
        var store = new EfWebhookOutboxStore(db, time);

        await using (var ctx = db.CreateDbContext())
        {
            ctx.WebhookOutbox.AddRange(
                new WebhookOutboxEntry
                {
                    WebhookId = "file:name:a", EventName = WebhookEvents.Linked, BodyJson = "{}",
                    Status = WebhookOutboxStatus.Delivered, NextAttemptAt = now.ToUnixTimeSeconds(),
                    CreatedAt = now, UpdatedAt = now, CompletedAt = now, ExpiresAt = expiresAt,
                },
                new WebhookOutboxEntry
                {
                    WebhookId = "file:name:a", EventName = WebhookEvents.JobStatus, BodyJson = "{}",
                    Status = WebhookOutboxStatus.Failed, NextAttemptAt = now.ToUnixTimeSeconds(),
                    CreatedAt = now, UpdatedAt = now, CompletedAt = now, ExpiresAt = expiresAt,
                },
                new WebhookOutboxEntry
                {
                    WebhookId = "file:name:a", EventName = WebhookEvents.SourceError, BodyJson = "{}",
                    Status = WebhookOutboxStatus.Cancelled, NextAttemptAt = now.ToUnixTimeSeconds(),
                    CreatedAt = now, UpdatedAt = now, CompletedAt = now, ExpiresAt = expiresAt,
                },
                new WebhookOutboxEntry
                {
                    WebhookId = "file:name:a", EventName = WebhookEvents.Linked, BodyJson = "{}",
                    Status = WebhookOutboxStatus.Pending, NextAttemptAt = now.ToUnixTimeSeconds(),
                    CreatedAt = now, UpdatedAt = now,
                });
            await ctx.SaveChangesAsync();
        }

        // Before expiry: nothing purged.
        time.Now = now.AddDays(6);
        Assert.Equal(0, await store.PurgeExpiredAsync(CancellationToken.None));

        // After expiry: all 3 terminal rows purged, pending row preserved.
        time.Now = now.AddDays(8);
        Assert.Equal(3, await store.PurgeExpiredAsync(CancellationToken.None));

        await using (var ctx = db.CreateDbContext())
        {
            var remaining = Assert.Single(await ctx.WebhookOutbox.ToListAsync());
            Assert.Equal(WebhookOutboxStatus.Pending, remaining.Status);
        }
    }

    [Fact]
    public async Task TransientStateUpdateFailureRetriesWithoutStrandingDeliveringRow()
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var innerStore = new EfWebhookOutboxStore(db, time);
        var flakyStore = new FailFirstMarkDeliveredStore(innerStore, failuresRemaining: 2);
        var catalog = new WebhookCatalog(
            new WebhookConfigSource(
                new StaticOptions<List<WebhookConfig>>([new WebhookConfig { Name = "ops", Url = "http://ops.example/hook", Events = [WebhookEvents.SourceError] }]),
                NullLogger<WebhookConfigSource>.Instance),
            new EfWebhookStore(db, time),
            NullLogger<WebhookCatalog>.Instance);
        var handler = new RecordingHttpHandler();
        var dispatcher = new WebhookEventDispatcher(
            catalog,
            flakyStore,
            new WebhookSender(new HttpClient(handler), NullLogger<WebhookSender>.Instance),
            new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions { PollIntervalSeconds = 1 }),
            time,
            NullLogger<WebhookEventDispatcher>.Instance);

        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["seq"] = 1 }), CancellationToken.None);
        await dispatcher.EnqueueAsync(new WebhookEvent(WebhookEvents.SourceError, null, new Dictionary<string, object?> { ["seq"] = 2 }), CancellationToken.None);

        using var stop = new CancellationTokenSource();
        var run = dispatcher.RunAsync(stop.Token);

        await WaitUntilAsync(async () =>
        {
            await using var ctx = db.CreateDbContext();
            return await ctx.WebhookOutbox.CountAsync(e => e.Status == WebhookOutboxStatus.Delivered) == 2;
        });

        await stop.CancelAsync();
        await run;

        // First row was delivered via HTTP only once (state update retried, not HTTP), and second row also delivered.
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(0, flakyStore.FailuresRemaining);
    }

    private sealed class FailFirstMarkDeliveredStore(IWebhookOutboxStore inner, int failuresRemaining) : IWebhookOutboxStore
    {
        public int FailuresRemaining { get; private set; } = failuresRemaining;

        public Task EnqueueAsync(IReadOnlyList<NewWebhookOutboxItem> items, CancellationToken cancellationToken) =>
            inner.EnqueueAsync(items, cancellationToken);

        public Task<int> RecoverInFlightAsync(CancellationToken cancellationToken) =>
            inner.RecoverInFlightAsync(cancellationToken);

        public Task<IReadOnlyList<string>> GetPendingWebhookIdsAsync(CancellationToken cancellationToken) =>
            inner.GetPendingWebhookIdsAsync(cancellationToken);

        public Task<OutboxClaimResult> TryClaimNextAsync(string webhookId, CancellationToken cancellationToken) =>
            inner.TryClaimNextAsync(webhookId, cancellationToken);

        public Task MarkDeliveredAsync(int id, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new InvalidOperationException("Simulated transient SQLITE_BUSY");
            }

            return inner.MarkDeliveredAsync(id, expiresAt, cancellationToken);
        }

        public Task MarkRetryAsync(int id, long nextAttemptAtUnixSeconds, string? lastError, CancellationToken cancellationToken) =>
            inner.MarkRetryAsync(id, nextAttemptAtUnixSeconds, lastError, cancellationToken);

        public Task MarkFailedAsync(int id, string? lastError, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
            inner.MarkFailedAsync(id, lastError, expiresAt, cancellationToken);

        public Task MarkCancelledAsync(int id, string? reason, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
            inner.MarkCancelledAsync(id, reason, expiresAt, cancellationToken);

        public Task<int> PurgeExpiredAsync(CancellationToken cancellationToken) =>
            inner.PurgeExpiredAsync(cancellationToken);
    }

    [Fact]
    public void WebhookDeliveryOptionsBindsFromConfigurationAndIsListedInAboutService()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["webhookDelivery:max_retries"] = "8",
                ["webhookDelivery:first_retry_delay_sec"] = "3",
                ["webhookDelivery:max_retry_delay_sec"] = "120",
                ["webhookDelivery:poll_interval_sec"] = "10",
                ["webhookDelivery:retention_days"] = "14",
            })
            .Build();

        var services = new ServiceCollection();
        services
            .AddOptions<WebhookDeliveryOptions>()
            .Bind(config.GetSection(WebhookDeliveryOptions.SectionName));

        using var sp = services.BuildServiceProvider();
        var bound = sp.GetRequiredService<IOptionsMonitor<WebhookDeliveryOptions>>().CurrentValue;

        Assert.Equal(8, bound.EffectiveMaxRetries);
        Assert.Equal(3, bound.EffectiveFirstRetryDelaySeconds);
        Assert.Equal(TimeSpan.FromSeconds(3), bound.FirstRetryDelay);
        Assert.Equal(120, bound.EffectiveMaxRetryDelaySeconds);
        Assert.Equal(10, bound.EffectivePollIntervalSeconds);
        Assert.Equal(14, bound.EffectiveRetentionDays);

        // Verify defaults.
        var defaults = new WebhookDeliveryOptions();
        Assert.Equal(5, defaults.EffectiveMaxRetries);
        Assert.Equal(2, defaults.EffectiveFirstRetryDelaySeconds);
        Assert.Equal(300, defaults.EffectiveMaxRetryDelaySeconds);
        Assert.Equal(5, defaults.EffectivePollIntervalSeconds);
        Assert.Equal(7, defaults.EffectiveRetentionDays);

        // Verify clamping of invalid values.
        var clamped = new WebhookDeliveryOptions
        {
            MaxRetries = -3,
            FirstRetryDelaySeconds = 0,
            MaxRetryDelaySeconds = 0,
            PollIntervalSeconds = -5,
            RetentionDays = 0,
        };
        Assert.Equal(0, clamped.EffectiveMaxRetries);
        Assert.Equal(1, clamped.EffectiveFirstRetryDelaySeconds);
        Assert.Equal(1, clamped.EffectiveMaxRetryDelaySeconds);
        Assert.Equal(1, clamped.EffectivePollIntervalSeconds);
        Assert.Equal(1, clamped.EffectiveRetentionDays);

        // MaxRetryDelaySeconds clamped up to FirstRetryDelaySeconds.
        var maxBelowFirst = new WebhookDeliveryOptions { FirstRetryDelaySeconds = 10, MaxRetryDelaySeconds = 4 };
        Assert.Equal(10, maxBelowFirst.EffectiveMaxRetryDelaySeconds);

        // AboutService exposes the WebhookDelivery section.
        Assert.Contains(WebhookDeliveryOptions.SectionName, AboutService.Sections);
    }
}
