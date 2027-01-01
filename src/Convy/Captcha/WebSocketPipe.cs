using System;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace Convy.Captcha;

/// <summary>Configuration for <see cref="WebSocketPipe"/>.</summary>
internal sealed class WebSocketPipeOptions
{
    /// <summary>Close status sent to the client if the upstream receive loop faults.</summary>
    public WebSocketCloseStatus DownFaultStatus { get; init; } = WebSocketCloseStatus.EndpointUnavailable;

    /// <summary>Close description sent to the client if the upstream receive loop faults.</summary>
    public string? DownFaultReason { get; init; }

    /// <summary>
    /// When <c>true</c>, the client's close status and description are forwarded upstream; when <c>false</c>, upstream
    /// receives <see cref="WebSocketCloseStatus.NormalClosure"/> with no description.
    /// </summary>
    public bool ForwardClientClose { get; init; } = true;

    /// <summary>
    /// Optional outgoing text message filter/transformer. When <c>null</c> (passthrough mode), client frames of any
    /// type and size are streamed upstream as they arrive. When set (filtered mode), complete client messages are
    /// buffered up to <see cref="MaxUpMessageBytes"/>, non-text frames are dropped, and text messages are sent only
    /// when this delegate returns non-null bytes.
    /// </summary>
    public Func<ReadOnlyMemory<byte>, byte[]?>? TransformUp { get; init; }

    /// <summary>Maximum buffered client message size in filtered mode; exceeding closes with <see cref="WebSocketCloseStatus.MessageTooBig"/>.</summary>
    public int MaxUpMessageBytes { get; init; } = 16 * 1024;

    /// <summary>Chunk size used for streaming copies.</summary>
    public int BufferBytes { get; init; } = 64 * 1024;
}

/// <summary>
/// Bidirectional WebSocket pipe between a client socket and an upstream socket, with synchronized writes/closes,
/// graceful close handshake, optional outgoing text filtering, and clean server-initiated closure.
/// </summary>
internal sealed class WebSocketPipe : IDisposable
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private readonly WebSocket _client;
    private readonly WebSocket _upstream;
    private readonly WebSocketPipeOptions _options;
    private readonly SemaphoreSlim _up = new(1, 1);
    private readonly SemaphoreSlim _down = new(1, 1);
    private int _closing;
    private int _disposed;

    public WebSocketPipe(WebSocket client, WebSocket upstream, WebSocketPipeOptions? options = null)
    {
        _client = client;
        _upstream = upstream;
        _options = options ?? new WebSocketPipeOptions();
    }

    /// <summary>Sends a complete UTF-8 text message upstream, serialized with any concurrent writes or closes.</summary>
    public async Task SendUpAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        await _up.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _upstream.SendAsync(message, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _up.Release();
        }
    }

    /// <summary>Relays traffic in both directions until either side closes, faults, or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var down = DownAsync(stop.Token);
        var up = _options.TransformUp is null ? UpPassthroughAsync(stop.Token) : UpFilteredAsync(stop.Token);
        await Task.WhenAny(down, up).ConfigureAwait(false);

        // If upstream broke (not due to our own server-initiated close), inform the client immediately so it does not
        // hang waiting for the close grace period or see an abort later.
        if (down.IsFaulted && Volatile.Read(ref _closing) == 0)
        {
            await CloseDownAsync(_options.DownFaultStatus, _options.DownFaultReason).ConfigureAwait(false);
        }

        // If the client broke without closing, inform upstream right away too.
        if (up.IsFaulted)
        {
            await CloseUpAsync(WebSocketCloseStatus.NormalClosure, null).ConfigureAwait(false);
        }

        // One side closed and its close frame went on: the other's answer ends the second copy. A cancelled receive
        // would abort the socket instead of closing it.
        await Task.WhenAny(Task.WhenAll(down, up), Task.Delay(CloseTimeout, stop.Token)).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(Quietly(down), Quietly(up)).ConfigureAwait(false);
        await FinalCloseAsync(_client, _down, WebSocketCloseStatus.NormalClosure, "").ConfigureAwait(false);
        await FinalCloseAsync(_upstream, _up, WebSocketCloseStatus.NormalClosure, "").ConfigureAwait(false);
    }

    /// <summary>
    /// Initiates a clean close handshake on both sockets without cancelling pending receives (which would abort the
    /// sockets in .NET). Safe to call concurrently with <see cref="RunAsync"/> and <see cref="Dispose"/>.
    /// </summary>
    public async Task CloseAsync(WebSocketCloseStatus status, string? description = null)
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await CloseDownAsync(status, description).ConfigureAwait(false);
        await CloseUpAsync(WebSocketCloseStatus.NormalClosure, null).ConfigureAwait(false);
    }

    private async Task DownAsync(CancellationToken ct)
    {
        var buffer = new byte[_options.BufferBytes];
        while (true)
        {
            var result = await _upstream.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await CloseDownAsync(
                    result.CloseStatus ?? _upstream.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                    result.CloseStatusDescription ?? _upstream.CloseStatusDescription).ConfigureAwait(false);
                return;
            }

            await _down.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_client.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
                {
                    return;
                }

                await _client.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, ct).ConfigureAwait(false);
            }
            finally
            {
                _down.Release();
            }
        }
    }

    private async Task UpPassthroughAsync(CancellationToken ct)
    {
        var buffer = new byte[_options.BufferBytes];
        while (true)
        {
            var result = await _client.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                var status = _options.ForwardClientClose
                    ? result.CloseStatus ?? _client.CloseStatus ?? WebSocketCloseStatus.NormalClosure
                    : WebSocketCloseStatus.NormalClosure;
                var description = _options.ForwardClientClose
                    ? result.CloseStatusDescription ?? _client.CloseStatusDescription
                    : null;
                await CloseUpAsync(status, description).ConfigureAwait(false);
                return;
            }

            await _up.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_upstream.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
                {
                    return;
                }

                await _upstream.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, ct).ConfigureAwait(false);
            }
            finally
            {
                _up.Release();
            }
        }
    }

    private async Task UpFilteredAsync(CancellationToken ct)
    {
        var transform = _options.TransformUp!;
        var buffer = new byte[_options.MaxUpMessageBytes];
        while (true)
        {
            var count = 0;
            WebSocketReceiveResult result;
            while (true)
            {
                result = await _client.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count), ct).ConfigureAwait(false);
                count += result.Count;
                if (result.EndOfMessage || result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (count == buffer.Length)
                {
                    await CloseDownAsync(WebSocketCloseStatus.MessageTooBig, "message too big").ConfigureAwait(false);
                    await CloseUpAsync(WebSocketCloseStatus.NormalClosure, null).ConfigureAwait(false);
                    return;
                }
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                var status = _options.ForwardClientClose
                    ? result.CloseStatus ?? _client.CloseStatus ?? WebSocketCloseStatus.NormalClosure
                    : WebSocketCloseStatus.NormalClosure;
                var description = _options.ForwardClientClose
                    ? result.CloseStatusDescription ?? _client.CloseStatusDescription
                    : null;
                await CloseUpAsync(status, description).ConfigureAwait(false);
                return;
            }

            if (result.MessageType == WebSocketMessageType.Text && transform(buffer.AsMemory(0, count)) is { } message)
            {
                await _up.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_upstream.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
                    {
                        return;
                    }

                    await _upstream.SendAsync(message, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                }
                finally
                {
                    _up.Release();
                }
            }
        }
    }

    private Task CloseDownAsync(WebSocketCloseStatus status, string? description) =>
        CloseOutputSafeAsync(_client, _down, status, description);

    private Task CloseUpAsync(WebSocketCloseStatus status, string? description) =>
        CloseOutputSafeAsync(_upstream, _up, status, description);

    private async Task CloseOutputSafeAsync(WebSocket socket, SemaphoreSlim gate, WebSocketCloseStatus status, string? description)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(CloseTimeout);
        var entered = false;
        try
        {
            await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            entered = true;
            if (Volatile.Read(ref _disposed) == 0 && socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync(status, description, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            if (entered)
            {
                try
                {
                    gate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private static async Task FinalCloseAsync(WebSocket socket, SemaphoreSlim gate, WebSocketCloseStatus status, string? description)
    {
        using var timeout = new CancellationTokenSource(CloseTimeout);
        var entered = false;
        try
        {
            await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            entered = true;
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseAsync(status, description, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            if (entered)
            {
                try
                {
                    gate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private static async Task Quietly(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _up.Dispose();
        _down.Dispose();
    }
}
