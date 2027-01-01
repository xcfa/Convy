using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Convy.Services.Ui;

/// <summary>
/// Signals active UI status SSE subscribers whenever sync, downloader, storage, source,
/// or job state changes. Signals are coalesced per subscriber.
/// </summary>
public interface IUiStatusNotifier
{
    /// <summary>Signals all active subscribers that the UI status may have changed.</summary>
    void Notify();

    /// <summary>Registers a subscriber receiving coalesced change signals until disposed.</summary>
    UiStatusSubscription Subscribe();
}

/// <summary>Active subscription to <see cref="IUiStatusNotifier"/>.</summary>
public sealed class UiStatusSubscription : IDisposable
{
    private readonly Channel<bool> _channel;
    private readonly Action _unsubscribe;
    private int _disposed;

    internal UiStatusSubscription(Channel<bool> channel, Action unsubscribe)
    {
        _channel = channel;
        _unsubscribe = unsubscribe;
    }

    public ChannelReader<bool> Reader => _channel.Reader;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _unsubscribe();
        _channel.Writer.TryComplete();
    }
}

/// <inheritdoc />
public sealed class UiStatusNotifier : IUiStatusNotifier
{
    private readonly ConcurrentDictionary<long, Channel<bool>> _subscribers = new();
    private long _nextId;

    /// <summary>Number of currently active subscribers.</summary>
    public int SubscriberCount => _subscribers.Count;

    public void Notify()
    {
        foreach (var channel in _subscribers.Values)
        {
            channel.Writer.TryWrite(true);
        }
    }

    public UiStatusSubscription Subscribe()
    {
        var id = Interlocked.Increment(ref _nextId);
        var channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
        });
        _subscribers[id] = channel;
        return new UiStatusSubscription(channel, () => _subscribers.TryRemove(id, out _));
    }
}
