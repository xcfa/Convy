using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Convy.Captcha;
using Convy.Services.Captcha;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Convy.Tests;

/// <summary>
/// The relay of the service of checks: Convy's client (on a test server) talks to <c>/api/captcha</c>, the relay talks to
/// a fake captcha-solver on a real loopback port with its own HTTP client and WebSocket, as in production.
/// </summary>
public sealed class CaptchaRelayTests : IAsyncLifetime
{
    private WebApplication _service = null!;
    private WebApplication _convy = null!;
    private Uri _serviceUrl = null!;
    private readonly List<(string Path, string? Authorization, string? Body)> _calls = [];
    private readonly CaptchaOptions _options = new() { Key = "convy-key" };

    public async Task InitializeAsync()
    {
        // The service: echoes the calls, a solver socket that greets and echoes, a screen it does not know.
        var service = WebApplication.CreateBuilder();
        service.WebHost.UseUrls("http://127.0.0.1:0");
        _service = service.Build();
        _service.UseWebSockets();
        _service.MapPost("/solve", async (HttpContext http) =>
        {
            var body = await new StreamReader(http.Request.Body).ReadToEndAsync();
            Record(http, body);
            var profile = (string?)JsonNode.Parse(body)!["profile"] ?? "gallery.test";
            return Results.Json(new { id = Guid.Empty, state = "solved", profile, cookies = new[] { new { name = "cf_clearance", value = "ok" } } });
        });
        _service.MapGet("/challenges", (HttpContext http) =>
        {
            Record(http, null);
            // Convy's own check (an extension's sign-in in its cookies) next to a client's.
            return Results.Json(new object[]
            {
                new { id = Guid.NewGuid(), state = "solved", profile = "gallery.test#convy.e-hentai", cookies = new[] { new { name = "ipb_pass_hash", value = "secret" } } },
                new { id = Guid.NewGuid(), state = "solved", profile = "gallery.test#shizuka", cookies = new[] { new { name = "cf_clearance", value = "ok" } } },
            });
        });
        _service.MapGet("/challenges/{id:guid}", (HttpContext http) =>
        {
            Record(http, null);
            return Results.Json(new { error = "no such challenge" }, statusCode: 404);
        });
        _service.MapGet("/solvers/connect", async (HttpContext http) =>
        {
            if (http.Request.Headers.Authorization != "Bearer convy-key")
            {
                http.Response.StatusCode = 403;
                return;
            }

            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            await socket.SendAsync("""{"type":"ready"}"""u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
            var buffer = new byte[1024];
            while (true)
            {
                var received = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync((WebSocketCloseStatus)4000, "bye", CancellationToken.None);
                    return;
                }

                await socket.SendAsync(buffer.AsMemory(0, received.Count), received.MessageType, received.EndOfMessage, CancellationToken.None);
            }
        });
        _service.MapGet("/challenges/{id:guid}/screen", () => Results.Json(new { error = "no such challenge" }, statusCode: 404));
        await _service.StartAsync();
        _serviceUrl = new Uri(_service.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/");

        var convy = WebApplication.CreateBuilder();
        convy.WebHost.UseTestServer();
        convy.Services.AddSingleton<IOptionsMonitor<CaptchaOptions>>(new Options(_options));
        convy.Services.AddSingleton<CaptchaRelay>();
        _convy = convy.Build();
        _convy.UseWebSockets();
        CaptchaRelay.Map(_convy);
        await _convy.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _convy.DisposeAsync();
        await _service.DisposeAsync();
    }

    private void Record(HttpContext http, string? body)
    {
        lock (_calls) _calls.Add((http.Request.Path + http.Request.QueryString, http.Request.Headers.Authorization, body));
    }

    private TestServer Convy => _convy.GetTestServer();

    [Fact]
    public async Task CallsGoToTheServiceWithConvysKeyAndComeBackAsTheyAre()
    {
        _options.Url = _serviceUrl.AbsoluteUri;
        using var client = Convy.CreateClient();

        var solved = await client.PostAsJsonAsync("/api/captcha/solve", new { url = "https://gallery.test/", wait = 0 });
        var listed = await client.GetAsync("/api/captcha/challenges?state=pending&domain=gallery.test");
        var unknown = await client.GetAsync($"/api/captcha/challenges/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.OK, solved.StatusCode);
        Assert.Equal("ok", (string?)JsonNode.Parse(await solved.Content.ReadAsStringAsync())!["cookies"]![0]!["value"]);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var checks = JsonNode.Parse(await listed.Content.ReadAsStringAsync())!.AsArray();
        Assert.Null(checks[0]!["cookies"]);
        Assert.NotNull(checks[1]!["cookies"]);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("application/json; charset=utf-8", unknown.Content.Headers.ContentType?.ToString());
        Assert.Equal(("/solve", "Bearer convy-key"), (_calls[0].Path, _calls[0].Authorization));
        Assert.Contains("\"url\":\"https://gallery.test/\"", _calls[0].Body);
        Assert.Equal("/challenges?state=pending&domain=gallery.test", _calls[1].Path);
    }

    [Fact]
    public async Task AClientCannotWorkInConvysOwnProfiles()
    {
        _options.Url = _serviceUrl.AbsoluteUri;
        using var client = Convy.CreateClient();

        var own = await client.PostAsJsonAsync("/api/captcha/solve", new { url = "https://exhentai.org/", profile = "exhentai.org#Convy.e-hentai" });
        var fetch = await client.PostAsJsonAsync("/api/captcha/fetch", new { url = "https://exhentai.org/", profile = "exhentai.org#convy" });
        // A repeated key could read as another profile at the service: refused rather than guessed.
        var twice = await client.PostAsync("/api/captcha/solve", new StringContent(
            """{"url":"https://exhentai.org/","profile":"exhentai.org#shizuka","profile":"exhentai.org#convy.e-hentai"}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Forbidden, own.StatusCode);
        Assert.Equal("application/problem+json", own.Content.Headers.ContentType?.MediaType);
        var ownProblem = JsonNode.Parse(await own.Content.ReadAsStringAsync())!;
        Assert.Equal(403, (int)ownProblem["status"]!);
        Assert.Contains("profiles", (string)ownProblem["detail"]!);

        Assert.Equal(HttpStatusCode.Forbidden, fetch.StatusCode);
        Assert.Equal("application/problem+json", fetch.Content.Headers.ContentType?.MediaType);

        Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);
        Assert.Equal("application/problem+json", twice.Content.Headers.ContentType?.MediaType);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task WithoutAServiceTheRelayAnswers503()
    {
        _options.Url = null;
        using var client = Convy.CreateClient();

        var answer = await client.PostAsJsonAsync("/api/captcha/solve", new { url = "https://gallery.test/" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
        Assert.Equal("application/problem+json", answer.Content.Headers.ContentType?.MediaType);
        var body = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!;
        Assert.Equal(503, (int)body["status"]!);
        Assert.Contains("captcha.url", (string)body["detail"]!);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task SocketsArePipedBothWaysAndARefusedOneIsRefusedWithTheSameStatus()
    {
        _options.Url = _serviceUrl.AbsoluteUri;

        using var solver = await Convy.CreateWebSocketClient().ConnectAsync(new Uri(Convy.BaseAddress, "/api/captcha/solvers/connect"), CancellationToken.None);
        Assert.Equal("""{"type":"ready"}""", await ReceiveTextAsync(solver));
        await solver.SendAsync("""{"type":"accept"}"""u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
        Assert.Equal("""{"type":"accept"}""", await ReceiveTextAsync(solver));
        // The client closes: the service hears it and closes too, with its own code.
        await solver.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        var closed = await solver.ReceiveAsync(new byte[16], CancellationToken.None);
        Assert.Equal((WebSocketCloseStatus)4000, closed.CloseStatus);

        // A check the service does not know: the client's handshake is a 404 too.
        var refused = await Assert.ThrowsAnyAsync<Exception>(() =>
            Convy.CreateWebSocketClient().ConnectAsync(new Uri(Convy.BaseAddress, $"/api/captcha/challenges/{Guid.NewGuid()}/screen"), CancellationToken.None));
        Assert.Contains("404", refused.Message);

        // A wrong key: the service's 403.
        _options.Key = "wrong";
        refused = await Assert.ThrowsAnyAsync<Exception>(() =>
            Convy.CreateWebSocketClient().ConnectAsync(new Uri(Convy.BaseAddress, "/api/captcha/solvers/connect"), CancellationToken.None));
        Assert.Contains("403", refused.Message);
    }

    [Fact]
    public async Task PipeAsyncCompletesCleanlyWhenRequestAbortedDuringCloseGraceWindow()
    {
        using var abortCts = new CancellationTokenSource();
        var pipeCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outer = new ClosingOnceWebSocket();

        var appBuilder = WebApplication.CreateBuilder();
        appBuilder.WebHost.UseTestServer();
        appBuilder.Services.AddSingleton<IOptionsMonitor<CaptchaOptions>>(new Options(new CaptchaOptions { Url = _serviceUrl.AbsoluteUri, Key = "convy-key" }));
        appBuilder.Services.AddSingleton(sp => new CaptchaRelay(sp.GetRequiredService<IOptionsMonitor<CaptchaOptions>>())
        {
            ConnectWebSocket = (_, _, _) => Task.FromResult<WebSocket>(outer),
        });

        await using var app = appBuilder.Build();
        app.Use(async (ctx, next) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, abortCts.Token);
            ctx.RequestAborted = linked.Token;
            try
            {
                await next(ctx);
            }
            finally
            {
                pipeCompleted.TrySetResult();
            }
        });
        app.UseWebSockets();
        CaptchaRelay.Map(app);
        await app.StartAsync();

        var server = app.GetTestServer();
        using var client = await server.CreateWebSocketClient().ConnectAsync(
            new Uri(server.BaseAddress, "/api/captcha/solvers/connect"), CancellationToken.None);

        // Outer closes immediately -> PipeAsync forwards Close to client and enters the 5 s close grace delay waiting on client.
        var received = await client.ReceiveAsync(new byte[16], CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Close, received.MessageType);
        Assert.False(pipeCompleted.Task.IsCompleted);

        // Firing http.RequestAborted during the grace window must abort the delay immediately and close cleanly.
        await abortCts.CancelAsync();
        await pipeCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(outer.Disposed);
    }

    [Fact]
    public async Task PassthroughStreamsLargeBinaryAndTextFramesWithoutSizeCap()
    {
        _options.Url = _serviceUrl.AbsoluteUri;

        using var solver = await Convy.CreateWebSocketClient().ConnectAsync(new Uri(Convy.BaseAddress, "/api/captcha/solvers/connect"), CancellationToken.None);
        Assert.Equal("""{"type":"ready"}""", await ReceiveTextAsync(solver));

        // Binary payload larger than CaptchaWindowRelay's 16 KB limit must stream through untouched.
        var binary = new byte[32 * 1024];
        for (var i = 0; i < binary.Length; i++)
        {
            binary[i] = (byte)(i % 251);
        }

        await solver.SendAsync(binary, WebSocketMessageType.Binary, true, CancellationToken.None);
        var (binaryType, binaryEcho) = await ReceiveFullMessageAsync(solver);
        Assert.Equal(WebSocketMessageType.Binary, binaryType);
        Assert.Equal(binary, binaryEcho);

        // Text payload larger than 16 KB must also pass through unfiltered.
        var largeText = new string('a', 24 * 1024);
        await solver.SendAsync(Encoding.UTF8.GetBytes(largeText), WebSocketMessageType.Text, true, CancellationToken.None);
        var (textType, textEcho) = await ReceiveFullMessageAsync(solver);
        Assert.Equal(WebSocketMessageType.Text, textType);
        Assert.Equal(largeText, Encoding.UTF8.GetString(textEcho));

        await solver.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        var closed = await solver.ReceiveAsync(new byte[16], CancellationToken.None);
        Assert.Equal((WebSocketCloseStatus)4000, closed.CloseStatus);
    }

    [Fact]
    public async Task UpstreamFaultClosesClientWithEndpointUnavailable()
    {
        var faulted = new FaultingWebSocket();
        var appBuilder = WebApplication.CreateBuilder();
        appBuilder.WebHost.UseTestServer();
        appBuilder.Services.AddSingleton<IOptionsMonitor<CaptchaOptions>>(new Options(new CaptchaOptions { Url = _serviceUrl.AbsoluteUri, Key = "convy-key" }));
        appBuilder.Services.AddSingleton(sp => new CaptchaRelay(sp.GetRequiredService<IOptionsMonitor<CaptchaOptions>>())
        {
            ConnectWebSocket = (_, _, _) => Task.FromResult<WebSocket>(faulted),
        });

        await using var app = appBuilder.Build();
        app.UseWebSockets();
        CaptchaRelay.Map(app);
        await app.StartAsync();

        var server = app.GetTestServer();
        using var client = await server.CreateWebSocketClient().ConnectAsync(
            new Uri(server.BaseAddress, "/api/captcha/solvers/connect"), CancellationToken.None);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var closed = await client.ReceiveAsync(new byte[16], timeout.Token);
        Assert.Equal(WebSocketMessageType.Close, closed.MessageType);
        Assert.Equal(WebSocketCloseStatus.EndpointUnavailable, closed.CloseStatus);
    }

    private static async Task<(WebSocketMessageType Type, byte[] Payload)> ReceiveFullMessageAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, timeout.Token);
            ms.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return (result.MessageType, ms.ToArray());
    }

    private sealed class FaultingWebSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromException<WebSocketReceiveResult>(new WebSocketException("upstream reset"));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class ClosingOnceWebSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        private bool _sentClose;
        public bool Disposed { get; private set; }

        public override WebSocketCloseStatus? CloseStatus => _state == WebSocketState.Closed ? WebSocketCloseStatus.NormalClosure : null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose()
        {
            Disposed = true;
            _state = WebSocketState.Closed;
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!_sentClose)
            {
                _sentClose = true;
                _state = WebSocketState.CloseReceived;
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, "bye"));
            }

            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith<WebSocketReceiveResult>(
                _ => throw new OperationCanceledException(cancellationToken), cancellationToken);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private static async Task<string> ReceiveTextAsync(WebSocket socket)
    {
        var buffer = new byte[1024];
        var received = await socket.ReceiveAsync(buffer, CancellationToken.None);
        return Encoding.UTF8.GetString(buffer, 0, received.Count);
    }

    private sealed class Options(CaptchaOptions value) : IOptionsMonitor<CaptchaOptions>
    {
        public CaptchaOptions CurrentValue => value;

        public CaptchaOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<CaptchaOptions, string?> listener) => null;
    }
}
