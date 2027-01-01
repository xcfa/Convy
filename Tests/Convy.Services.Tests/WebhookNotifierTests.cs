using System.Net;
using System.Text.Json;
using Convy.Services.Webhooks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public class WebhookNotifierTests
{
    private static readonly IReadOnlyDictionary<string, string> Torrent1 =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["hash"] = "abc123",
            ["name"] = "Test Torrent",
            ["category"] = "Movies",
            ["savePath"] = "/data/downloads",
            ["targetPath"] = "/data/media/movies",
            ["size"] = "1073741824",
            ["state"] = "StalledUpload",
            ["tags"] = "hd,action",
        };

    private static readonly IReadOnlyDictionary<string, string> Torrent2 =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["hash"] = "def456",
            ["name"] = "Another Torrent",
            ["category"] = "Anime",
            ["savePath"] = "/data/downloads",
            ["targetPath"] = "/data/media/anime",
            ["size"] = "524288",
            ["state"] = "Uploading",
            ["tags"] = "sub",
        };

    private static WebhookBatch BatchWith(
        IReadOnlyDictionary<string, string>[]? linked = null,
        WebhookError[]? errors = null,
        string? ruleName = null)
    {
        var batch = new WebhookBatch();
        if (linked is not null)
            foreach (var item in linked) batch.AddLinked(ruleName, item);
        if (errors is not null)
            foreach (var err in errors) batch.Errors.Add(err);
        return batch;
    }

    private static async Task NotifyAndDeliverAsync(
        IReadOnlyList<WebhookConfig> configs,
        FakeHandler handler,
        WebhookBatch batch,
        int maxRetries = 0)
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var catalog = new WebhookCatalog(
            new WebhookConfigSource(new StaticOptions<List<WebhookConfig>>([.. configs]), NullLogger<WebhookConfigSource>.Instance),
            new EfWebhookStore(db, time),
            NullLogger<WebhookCatalog>.Instance);
        var outbox = new EfWebhookOutboxStore(db, time);
        var sender = new WebhookSender(new HttpClient(handler), NullLogger<WebhookSender>.Instance);
        var dispatcher = new WebhookEventDispatcher(
            catalog,
            outbox,
            sender,
            new StaticOptions<WebhookDeliveryOptions>(new WebhookDeliveryOptions { MaxRetries = maxRetries }),
            time,
            NullLogger<WebhookEventDispatcher>.Instance);
        var notifier = new WebhookNotifier(catalog, outbox, dispatcher, NullLogger<WebhookNotifier>.Instance);

        await notifier.NotifyAsync(batch, CancellationToken.None);

        using var stop = new CancellationTokenSource();
        var run = dispatcher.RunAsync(stop.Token);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            await using var ctx = db.CreateDbContext();
            var remaining = await ctx.WebhookOutbox.CountAsync(
                e => e.Status == WebhookOutboxStatus.Pending || e.Status == WebhookOutboxStatus.Delivering);
            if (remaining == 0)
            {
                break;
            }

            await Task.Delay(10);
        }

        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task NoWebhooks_DoesNothing()
    {
        var handler = new FakeHandler();
        await NotifyAndDeliverAsync([], handler, BatchWith([Torrent1]));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EmptyBatch_DoesNothing()
    {
        var handler = new FakeHandler();
        await NotifyAndDeliverAsync([new WebhookConfig { Url = "https://example.com/hook" }], handler, new WebhookBatch());

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task NoParams_SendsAllPropertiesAndEventNameInBody()
    {
        var handler = new FakeHandler();
        await NotifyAndDeliverAsync(
            [new WebhookConfig { Url = "https://example.com/hook" }],
            handler,
            BatchWith([Torrent1, Torrent2]));

        Assert.Single(handler.Requests);
        var (method, uri, body) = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal("", uri.Query);

        var json = JsonSerializer.Deserialize<JsonElement>(body!);
        Assert.Equal("linked", json.GetProperty("event").GetString());

        var linked = json.GetProperty("linked");
        Assert.Equal(2, linked.GetArrayLength());
        Assert.Equal("abc123", linked[0].GetProperty("hash").GetString());
        Assert.Equal("Movies", linked[0].GetProperty("category").GetString());
        Assert.Equal("def456", linked[1].GetProperty("hash").GetString());
        Assert.Equal("Anime", linked[1].GetProperty("category").GetString());

        var errors = json.GetProperty("errors");
        Assert.Equal(0, errors.GetArrayLength());
    }

    [Fact]
    public async Task ErrorsIncludedInBody()
    {
        var handler = new FakeHandler();
        var batch = BatchWith(
            linked: [Torrent1],
            errors: [new WebhookError("bad789", "Link failed")]);

        await NotifyAndDeliverAsync([new WebhookConfig { Url = "https://example.com/hook" }], handler, batch);

        var json = JsonSerializer.Deserialize<JsonElement>(handler.Requests[0].Body!);
        Assert.Equal("linked", json.GetProperty("event").GetString());
        var linked = json.GetProperty("linked");
        Assert.Equal(1, linked.GetArrayLength());

        var errors = json.GetProperty("errors");
        Assert.Equal(1, errors.GetArrayLength());
        Assert.Equal("bad789", errors[0].GetProperty("hash").GetString());
        Assert.Equal("Link failed", errors[0].GetProperty("error").GetString());
    }

    [Fact]
    public async Task ErrorsOnly_StillSendsWebhook()
    {
        var handler = new FakeHandler();
        var batch = BatchWith(errors: [new WebhookError("bad789", "Boom")]);

        await NotifyAndDeliverAsync([new WebhookConfig { Url = "https://example.com/hook" }], handler, batch);

        Assert.Single(handler.Requests);
        var json = JsonSerializer.Deserialize<JsonElement>(handler.Requests[0].Body!);
        Assert.Equal("linked", json.GetProperty("event").GetString());
        Assert.Equal(0, json.GetProperty("linked").GetArrayLength());
        Assert.Equal(1, json.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task ExplicitBodyParams_OnlyIncludesConfigured()
    {
        var handler = new FakeHandler();
        var config = new WebhookConfig
        {
            Url = "https://example.com/hook",
            Params =
            [
                new WebhookParam { Place = WebhookParamPlace.Body, Name = "cat", Value = "category" },
                new WebhookParam { Place = WebhookParamPlace.Body, Name = "h", Value = "hash" },
            ]
        };

        await NotifyAndDeliverAsync([config], handler, BatchWith([Torrent1]));

        var json = JsonSerializer.Deserialize<JsonElement>(handler.Requests[0].Body!);
        Assert.Equal("linked", json.GetProperty("event").GetString());
        var item = json.GetProperty("linked")[0];
        Assert.Equal("Movies", item.GetProperty("cat").GetString());
        Assert.Equal("abc123", item.GetProperty("h").GetString());

        Assert.False(item.TryGetProperty("name", out _));
        Assert.False(item.TryGetProperty("savePath", out _));
    }

    [Fact]
    public async Task QueryParams_AppendedToUrl()
    {
        var handler = new FakeHandler();
        var config = new WebhookConfig
        {
            Url = "https://example.com/hook",
            Params =
            [
                new WebhookParam { Place = WebhookParamPlace.Query, Name = "cat", Value = "category" },
                new WebhookParam { Place = WebhookParamPlace.Body, Name = "h", Value = "hash" },
            ]
        };

        await NotifyAndDeliverAsync([config], handler, BatchWith([Torrent1]));

        var (_, uri, _) = handler.Requests[0];
        Assert.Contains("cat=Movies", uri.Query);
    }

    [Fact]
    public async Task MultipleLinkedItems_QueryParamsAreRepeatedWithoutOverwriting()
    {
        var handler = new FakeHandler();
        var config = new WebhookConfig
        {
            Url = "https://example.com/hook",
            Params =
            [
                new WebhookParam { Place = WebhookParamPlace.Query, Name = "cat", Value = "category" },
                new WebhookParam { Place = WebhookParamPlace.Query, Name = "h", Value = "hash" },
                new WebhookParam { Place = WebhookParamPlace.Body, Name = "title", Value = "name" },
            ]
        };

        await NotifyAndDeliverAsync([config], handler, BatchWith([Torrent1, Torrent2]));

        var (_, uri, body) = Assert.Single(handler.Requests);
        Assert.Equal("?cat=Movies&h=abc123&cat=Anime&h=def456", uri.Query);

        var json = JsonSerializer.Deserialize<JsonElement>(body!);
        Assert.Equal("linked", json.GetProperty("event").GetString());
        Assert.Equal(2, json.GetProperty("linked").GetArrayLength());
    }

    [Fact]
    public async Task NotifyAsync_EnqueuesToOutboxWithoutWaitingForHttpDelivery()
    {
        using var db = new OutboxTestDb();
        var time = new FakeTime();
        var blocker = new TaskCompletionSource<HttpResponseMessage>();
        var handler = new FakeHandler { BlockedResponse = blocker.Task };
        var catalog = new WebhookCatalog(
            new WebhookConfigSource(
                new StaticOptions<List<WebhookConfig>>([new WebhookConfig { Name = "slow", Url = "https://example.com/slow" }]),
                NullLogger<WebhookConfigSource>.Instance),
            new EfWebhookStore(db, time),
            NullLogger<WebhookCatalog>.Instance);
        var outbox = new EfWebhookOutboxStore(db, time);
        var notifier = new WebhookNotifier(catalog, outbox, signal: null, NullLogger<WebhookNotifier>.Instance);

        await notifier.NotifyAsync(BatchWith([Torrent1]), CancellationToken.None);

        Assert.Empty(handler.Requests);
        await using var ctx = db.CreateDbContext();
        var row = Assert.Single(await ctx.WebhookOutbox.ToListAsync());
        Assert.Equal("file:name:slow", row.WebhookId);
        Assert.Equal(WebhookEvents.Linked, row.EventName);
        Assert.Equal(WebhookOutboxStatus.Pending, row.Status);
        var payload = JsonDocument.Parse(row.BodyJson).RootElement;
        Assert.Equal("linked", payload.GetProperty("event").GetString());
    }

    [Fact]
    public async Task NotifyAsync_SwallowsOutboxPersistenceErrors()
    {
        using var db = new OutboxTestDb();
        var catalog = new WebhookCatalog(
            new WebhookConfigSource(
                new StaticOptions<List<WebhookConfig>>([new WebhookConfig { Url = "https://example.com/hook" }]),
                NullLogger<WebhookConfigSource>.Instance),
            new EfWebhookStore(db, new FakeTime()),
            NullLogger<WebhookCatalog>.Instance);
        var notifier = new WebhookNotifier(catalog, new FailingOutboxStore(), signal: null, NullLogger<WebhookNotifier>.Instance);

        // Must not throw even when SQLite persistence fails.
        await notifier.NotifyAsync(BatchWith([Torrent1]), CancellationToken.None);
    }

    [Fact]
    public async Task MultipleWebhooks_AllCalled()
    {
        var handler = new FakeHandler();
        var configs = new List<WebhookConfig>
        {
            new() { Url = "https://example.com/hook1" },
            new() { Url = "https://example.com/hook2" },
        };

        await NotifyAndDeliverAsync(configs, handler, BatchWith([Torrent1]));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task FailingWebhook_DoesNotPreventOthers()
    {
        var handler = new FakeHandler { FailOnUrl = "https://example.com/hook1" };
        var configs = new List<WebhookConfig>
        {
            new() { Url = "https://example.com/hook1" },
            new() { Url = "https://example.com/hook2" },
        };

        await NotifyAndDeliverAsync(configs, handler, BatchWith([Torrent1]));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task UnknownPropertyValue_ResolvesToEmpty()
    {
        var handler = new FakeHandler();
        var config = new WebhookConfig
        {
            Url = "https://example.com/hook",
            Params =
            [
                new WebhookParam { Place = WebhookParamPlace.Body, Name = "x", Value = "nonExistent" },
            ]
        };

        await NotifyAndDeliverAsync([config], handler, BatchWith([Torrent1]));

        var json = JsonSerializer.Deserialize<JsonElement>(handler.Requests[0].Body!);
        Assert.Equal("", json.GetProperty("linked")[0].GetProperty("x").GetString());
    }

    [Fact]
    public async Task UrlWithExistingQueryString_AppendsParams()
    {
        var handler = new FakeHandler();
        var config = new WebhookConfig
        {
            Url = "https://example.com/hook?token=secret",
            Params =
            [
                new WebhookParam { Place = WebhookParamPlace.Query, Name = "h", Value = "hash" },
            ]
        };

        await NotifyAndDeliverAsync([config], handler, BatchWith([Torrent1]));

        var (_, uri, _) = handler.Requests[0];
        Assert.Contains("token=secret", uri.Query);
        Assert.Contains("h=abc123", uri.Query);
    }

    [Fact]
    public async Task Names_FilterLinkedItemsByRule()
    {
        var handler = new FakeHandler();
        var config = new WebhookConfig
        {
            Url = "https://example.com/hook",
            Names = ["anime"],
        };

        var batch = new WebhookBatch();
        batch.AddLinked("movies", Torrent1);
        batch.AddLinked("anime", Torrent2);

        await NotifyAndDeliverAsync([config], handler, batch);

        Assert.Single(handler.Requests);
        var json = JsonSerializer.Deserialize<JsonElement>(handler.Requests[0].Body!);
        var linked = json.GetProperty("linked");
        Assert.Equal(1, linked.GetArrayLength());
        Assert.Equal("def456", linked[0].GetProperty("hash").GetString());
    }

    [Fact]
    public async Task EmptyNames_ReceivesAllRules()
    {
        var handler = new FakeHandler();
        var config = new WebhookConfig { Url = "https://example.com/hook" };

        var batch = new WebhookBatch();
        batch.AddLinked("movies", Torrent1);
        batch.AddLinked("anime", Torrent2);

        await NotifyAndDeliverAsync([config], handler, batch);

        Assert.Single(handler.Requests);
        var json = JsonSerializer.Deserialize<JsonElement>(handler.Requests[0].Body!);
        Assert.Equal(2, json.GetProperty("linked").GetArrayLength());
    }

    [Fact]
    public async Task Names_NoMatchAndNoErrors_WebhookNotCalled()
    {
        var handler = new FakeHandler();
        var config = new WebhookConfig
        {
            Url = "https://example.com/hook",
            Names = ["tv"],
        };

        var batch = new WebhookBatch();
        batch.AddLinked("movies", Torrent1);

        await NotifyAndDeliverAsync([config], handler, batch);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Names_NoMatchButErrors_WebhookStillCalledWithErrorsOnly()
    {
        var handler = new FakeHandler();
        var config = new WebhookConfig
        {
            Url = "https://example.com/hook",
            Names = ["tv"],
        };

        var batch = new WebhookBatch();
        batch.AddLinked("movies", Torrent1);
        batch.Errors.Add(new WebhookError("bad789", "Boom"));

        await NotifyAndDeliverAsync([config], handler, batch);

        Assert.Single(handler.Requests);
        var json = JsonSerializer.Deserialize<JsonElement>(handler.Requests[0].Body!);
        Assert.Equal(0, json.GetProperty("linked").GetArrayLength());
        Assert.Equal(1, json.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task Names_RouteDifferentRulesToDifferentWebhooks()
    {
        var handler = new FakeHandler();
        var configs = new List<WebhookConfig>
        {
            new() { Url = "https://example.com/movies", Names = ["movies"] },
            new() { Url = "https://example.com/anime", Names = ["anime"] },
        };

        var batch = new WebhookBatch();
        batch.AddLinked("movies", Torrent1);
        batch.AddLinked("anime", Torrent2);

        await NotifyAndDeliverAsync(configs, handler, batch);

        Assert.Equal(2, handler.Requests.Count);

        var moviesReq = handler.Requests.Single(r => r.Uri.ToString().Contains("/movies"));
        var moviesJson = JsonSerializer.Deserialize<JsonElement>(moviesReq.Body!);
        var moviesLinked = moviesJson.GetProperty("linked");
        Assert.Equal(1, moviesLinked.GetArrayLength());
        Assert.Equal("abc123", moviesLinked[0].GetProperty("hash").GetString());

        var animeReq = handler.Requests.Single(r => r.Uri.ToString().Contains("/anime"));
        var animeJson = JsonSerializer.Deserialize<JsonElement>(animeReq.Body!);
        var animeLinked = animeJson.GetProperty("linked");
        Assert.Equal(1, animeLinked.GetArrayLength());
        Assert.Equal("def456", animeLinked[0].GetProperty("hash").GetString());
    }

    [Fact]
    public async Task UnnamedRule_OnlyReachesUnfilteredWebhooks()
    {
        var handler = new FakeHandler();
        var config = new WebhookConfig
        {
            Url = "https://example.com/hook",
            Names = ["movies"],
        };

        // Rule name is null (unnamed rule) -> should not match a scoped webhook.
        var batch = BatchWith([Torrent1], ruleName: null);

        await NotifyAndDeliverAsync([config], handler, batch);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task WebhooksWithoutLinkedEventAreNotCalled()
    {
        var handler = new FakeHandler();
        await NotifyAndDeliverAsync(
        [
            new WebhookConfig { Url = "https://jobs.example.com/hook", Events = ["job_status"] },
            new WebhookConfig { Url = "https://both.example.com/hook", Events = ["job_status", "linked"] },
        ], handler, BatchWith([Torrent1]));

        Assert.Equal("both.example.com", Assert.Single(handler.Requests).Uri.Host);
    }

    internal sealed class FakeHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = [];
        public string? FailOnUrl { get; init; }
        public Task<HttpResponseMessage>? BlockedResponse { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (BlockedResponse is not null)
            {
                return await BlockedResponse.WaitAsync(cancellationToken);
            }

            string? body = null;
            if (request.Content is not null)
            {
                body = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            lock (Requests)
            {
                Requests.Add((request.Method, request.RequestUri!, body));
            }

            if (FailOnUrl is not null && request.RequestUri!.ToString().StartsWith(FailOnUrl))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class FailingOutboxStore : IWebhookOutboxStore
    {
        public Task EnqueueAsync(IReadOnlyList<NewWebhookOutboxItem> items, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("SQLite database is locked.");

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
