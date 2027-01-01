using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Convy.Services.Captcha;
using Convy.Services.Extensions;
using Convy.Ui;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Captcha;

/// <summary>
/// <c>/api/ui/captcha</c>: the sockets of the web UI's checks. While the UI is open its tab is a solver at the service of
/// checks for the extensions' domains (an offer is a banner, «Pass» opens the window with the page of the check). Unlike
/// <see cref="CaptchaRelay"/> for API clients, this one is behind the UI's sign-in and lets only the few messages a
/// window needs go up: a tab cannot register as an automatic solver or name itself.
/// </summary>
public sealed class CaptchaWindowRelay : IDisposable
{
    /// <summary>Where the sockets are mapped.</summary>
    public const string Prefix = "/api/ui/captcha";

    /// <summary>The solver's name at the service (its settings there are by name: <c>Solvers:convy</c>).</summary>
    public const string SolverName = "convy";

    /// <summary>The check the screen socket asked for is unknown to the service (or over).</summary>
    public const int CloseNotFound = 4404;

    /// <summary>No service of checks is set up (<c>captcha.url</c>, <c>captcha.key</c>).</summary>
    public const int CloseNotSetUp = 4409;

    /// <summary>The service refused the socket, did not answer or broke it.</summary>
    public const int CloseUnavailable = 4502;

    /// <summary>A message from the browser larger than this closes its socket (the window's are a few hundred bytes).</summary>
    private const int MaxUpMessage = 16 * 1024;

    private static readonly HashSet<string> SolverUp = ["accept", "decline"];
    private static readonly HashSet<string> ScreenUp = ["take", "input", "done"];
    private static readonly WebSocketPipeOptions SolverPipeOptions = CreatePipeOptions(SolverUp);
    private static readonly WebSocketPipeOptions ScreenPipeOptions = CreatePipeOptions(ScreenUp);

    private readonly CaptchaRelay _relay;
    private readonly IOptionsMonitor<CaptchaOptions> _options;
    private readonly Func<IEnumerable<string>> _domains;
    private readonly ILogger<CaptchaWindowRelay> _logger;
    private readonly ExtensionHost? _extensions;
    private readonly object _solversLock = new();
    private readonly List<ActiveSolver> _solvers = [];
    private int _disposed;

    /// <param name="relay">Opens the service's sockets with Convy's key.</param>
    /// <param name="domains">The extensions' domains, the ones the tab passes checks for.</param>
    public CaptchaWindowRelay(
        CaptchaRelay relay, IOptionsMonitor<CaptchaOptions> options, Func<IEnumerable<string>> domains, ILogger<CaptchaWindowRelay> logger)
    {
        _relay = relay;
        _options = options;
        _domains = domains;
        _logger = logger;
    }

    /// <param name="relay">Opens the service's sockets with Convy's key.</param>
    /// <param name="extensions">The extension host providing solver domains and change notifications.</param>
    public CaptchaWindowRelay(
        CaptchaRelay relay, IOptionsMonitor<CaptchaOptions> options, ExtensionHost extensions, ILogger<CaptchaWindowRelay> logger)
        : this(relay, options, () => extensions.Domains, logger)
    {
        _extensions = extensions;
        _extensions.Changed += NotifyDomainsChanged;
    }

    /// <summary>Maps the sockets at <see cref="Prefix"/> behind the UI's policy; the app needs <c>UseWebSockets</c>.</summary>
    public static void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(Prefix).RequireAuthorization(UiSetup.Policy).ExcludeFromDescription();
        group.MapGet("/solvers/connect", (HttpContext http, CaptchaWindowRelay relay) => relay.SolverAsync(http));
        group.MapGet("/challenges/{id:guid}/screen", (HttpContext http, Guid id, CaptchaWindowRelay relay) => relay.ScreenAsync(http, id));
    }

    /// <summary>
    /// Re-evaluates the normalized extension domains and cleanly closes any active solver socket whose registered
    /// domains no longer match so open UI tabs reconnect and receive an updated <c>hello</c>.
    /// </summary>
    public void NotifyDomainsChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var current = Domains();
        List<ActiveSolver>? toClose = null;
        lock (_solversLock)
        {
            for (var i = _solvers.Count - 1; i >= 0; i--)
            {
                if (!_solvers[i].Domains.SetEquals(current))
                {
                    toClose ??= [];
                    toClose.Add(_solvers[i]);
                    _solvers.RemoveAt(i);
                }
            }
        }

        if (toClose is null)
        {
            return;
        }

        foreach (var solver in toClose)
        {
            _ = CloseSolverAsync(solver.Pipe);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_extensions is not null)
        {
            _extensions.Changed -= NotifyDomainsChanged;
        }

        List<ActiveSolver> active;
        lock (_solversLock)
        {
            active = [.. _solvers];
            _solvers.Clear();
        }

        foreach (var solver in active)
        {
            _ = CloseSolverAsync(solver.Pipe);
        }
    }

    private async Task SolverAsync(HttpContext http)
    {
        if (await AcceptAsync(http).ConfigureAwait(false) is not { } client)
        {
            return;
        }

        using (client)
        {
            using var upstream = await OpenAsync(client, "solvers/connect", CloseUnavailable, http.RequestAborted).ConfigureAwait(false);
            if (upstream is null)
            {
                return;
            }

            using var pipe = new WebSocketPipe(client, upstream, SolverPipeOptions);
            var domains = Domains();
            try
            {
                var hello = new JsonObject
                {
                    ["type"] = "hello",
                    ["name"] = SolverName,
                    ["kind"] = "interactive",
                    ["domains"] = new JsonArray(domains.Select(d => (JsonNode?)d).ToArray()),
                };
                await pipe.SendUpAsync(Encoding.UTF8.GetBytes(hello.ToJsonString()), http.RequestAborted).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                return;
            }
            catch (WebSocketException)
            {
                // Closed at once (a service without solvers): the tab hears it as unavailable.
                await CloseAsync(client, CloseUnavailable, "the service of checks is unavailable").ConfigureAwait(false);
                return;
            }

            var solver = new ActiveSolver(pipe, domains);
            lock (_solversLock)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    _solvers.Add(solver);
                }
            }

            try
            {
                if (Volatile.Read(ref _disposed) != 0 || !domains.SetEquals(Domains()))
                {
                    await pipe.CloseAsync(WebSocketCloseStatus.NormalClosure, "domains changed").ConfigureAwait(false);
                }

                await pipe.RunAsync(http.RequestAborted).ConfigureAwait(false);
            }
            finally
            {
                lock (_solversLock)
                {
                    _solvers.Remove(solver);
                }
            }
        }
    }

    private async Task ScreenAsync(HttpContext http, Guid id)
    {
        if (await AcceptAsync(http).ConfigureAwait(false) is not { } client)
        {
            return;
        }

        using (client)
        {
            using var upstream = await OpenAsync(client, $"challenges/{id}/screen", CloseNotFound, http.RequestAborted).ConfigureAwait(false);
            if (upstream is null)
            {
                return;
            }

            using var pipe = new WebSocketPipe(client, upstream, ScreenPipeOptions);
            await pipe.RunAsync(http.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The browser's socket, from a page of this host and port (a missing <c>Origin</c> is not a browser's); otherwise
    /// 400 or 403. A WebSocket carries no <see cref="UiSetup.RequestHeader"/>, and another app on another port of the
    /// same host gets the session cookie too (cookies ignore ports).
    /// </summary>
    private static async Task<WebSocket?> AcceptAsync(HttpContext http)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsJsonAsync(new { error = "A WebSocket request is expected." }).ConfigureAwait(false);
            return null;
        }

        var origin = http.Request.Headers.Origin.ToString();
        if (origin.Length > 0
            && !(Uri.TryCreate(origin, UriKind.Absolute, out var from)
                && string.Equals(from.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return null;
        }

        return await http.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
    }

    /// <summary>The extensions' domains, without a leading dot, in lower case.</summary>
    private SortedSet<string> Domains() =>
        new(_domains().Select(d => d.Trim().TrimStart('.').ToLowerInvariant()).Where(d => d.Length > 0), StringComparer.Ordinal);

    /// <summary>The service's socket at <paramref name="path"/>; null — the browser's is closed with the reason.</summary>
    private async Task<WebSocket?> OpenAsync(WebSocket client, string path, int notFound, CancellationToken ct)
    {
        if (_options.CurrentValue.Upstream is not { } upstream)
        {
            await CloseAsync(client, CloseNotSetUp, "the service of checks is not set up").ConfigureAwait(false);
            return null;
        }

        var (service, key) = upstream;
        var url = new UriBuilder(new Uri(service, path)) { Scheme = service.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" }.Uri;
        try
        {
            return await _relay.ConnectWebSocket(url, key, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The tab left while the service's socket was opening.
        }
        catch (CaptchaRelay.RefusedException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            await CloseAsync(client, notFound, "the service of checks does not know it").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CaptchaRelay.RefusedException or WebSocketException or HttpRequestException or IOException
            or InvalidOperationException)
        {
            _logger.LogWarning("The service of checks refused or did not answer the socket {Path}: {Message}", path, ex.Message);
            await CloseAsync(client, CloseUnavailable, "the service of checks is unavailable").ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>Closes and waits a little for the other side's answer (a peer that never answers is dropped).</summary>
    private static async Task CloseAsync(WebSocket socket, int code, string reason)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseAsync((WebSocketCloseStatus)code, reason, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
        }
    }

    private static async Task CloseSolverAsync(WebSocketPipe pipe)
    {
        try
        {
            await pipe.CloseAsync(WebSocketCloseStatus.NormalClosure, "domains changed").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private static WebSocketPipeOptions CreatePipeOptions(IReadOnlySet<string> allowed) => new()
    {
        DownFaultStatus = (WebSocketCloseStatus)CloseUnavailable,
        DownFaultReason = "the service of checks is unavailable",
        ForwardClientClose = false,
        MaxUpMessageBytes = MaxUpMessage,
        TransformUp = message => Allowed(message, allowed),
    };

    /// <summary>
    /// The message as it goes up, written again from what was checked (the service reads JSON its own way, so the
    /// bytes it gets are the ones judged); null — not a JSON object with an allowed <c>type</c>, or a duplicate key.
    /// </summary>
    private static byte[]? Allowed(ReadOnlyMemory<byte> message, IReadOnlySet<string> allowed)
    {
        try
        {
            // Written inside the check: a lone surrogate parses but does not write, and is dropped like the rest.
            return JsonNode.Parse(message.Span) is JsonObject node
                && node["type"] is JsonValue type && type.TryGetValue<string>(out var name) && allowed.Contains(name)
                ? Encoding.UTF8.GetBytes(node.ToJsonString())
                : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed record ActiveSolver(WebSocketPipe Pipe, SortedSet<string> Domains);
}
