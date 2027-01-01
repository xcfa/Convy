using Convy.Services;
using Convy.Services.Retention;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Convy.Tests;

public sealed class RetentionWorkerTests
{
    [Fact]
    public async Task RunsScheduledPassesAndStopsCleanlyOnCancellation()
    {
        var secondPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        var service = new StubRetentionService(_ =>
        {
            if (Interlocked.Increment(ref runs) >= 2)
            {
                secondPass.TrySetResult();
            }

            return Task.FromResult(new RetentionRunResult(0, 0, 0, 0, 0, 0, 0));
        });

        var options = new TestOptionsMonitor<RetentionOptions>(new RetentionOptions
        {
            RunInterval = TimeSpan.FromMilliseconds(25),
        });

        using var worker = new RetentionWorker(service, options, TimeProvider.System, NullLogger<RetentionWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);

        await secondPass.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        Assert.True(Volatile.Read(ref runs) >= 2);
    }

    [Fact]
    public async Task SurvivesTransientErrorsAndRunsSubsequentPass()
    {
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        var service = new StubRetentionService(_ =>
        {
            var attempt = Interlocked.Increment(ref runs);
            if (attempt == 1)
            {
                throw new InvalidOperationException("transient sqlite lock");
            }

            recovered.TrySetResult();
            return Task.FromResult(new RetentionRunResult(1, 0, 0, 0, 0, 0, 0));
        });

        var options = new TestOptionsMonitor<RetentionOptions>(new RetentionOptions
        {
            RunInterval = TimeSpan.FromMilliseconds(25),
        });

        using var worker = new RetentionWorker(service, options, TimeProvider.System, NullLogger<RetentionWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);

        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        Assert.True(Volatile.Read(ref runs) >= 2);
    }

    [Fact]
    public async Task ReactsToRunIntervalUpdatesWithoutWaitingForPreviousLongInterval()
    {
        var firstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        var service = new StubRetentionService(_ =>
        {
            var count = Interlocked.Increment(ref runs);
            if (count == 1)
            {
                firstPass.TrySetResult();
            }
            else if (count >= 2)
            {
                secondPass.TrySetResult();
            }

            return Task.FromResult(new RetentionRunResult(0, 0, 0, 0, 0, 0, 0));
        });

        var options = new TestOptionsMonitor<RetentionOptions>(new RetentionOptions
        {
            RunInterval = TimeSpan.FromHours(6),
        });

        using var worker = new RetentionWorker(service, options, TimeProvider.System, NullLogger<RetentionWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);

        await firstPass.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Shorten RunInterval via IOptionsMonitor.OnChange: worker must wake from its 6h wait.
        options.Update(new RetentionOptions
        {
            RunInterval = TimeSpan.FromMilliseconds(25),
        });

        await secondPass.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        Assert.True(Volatile.Read(ref runs) >= 2);
    }

    private sealed class StubRetentionService(Func<CancellationToken, Task<RetentionRunResult>> onRun) : IRetentionService
    {
        public Task<RetentionRunResult> RunOnceAsync(CancellationToken cancellationToken = default) =>
            onRun(cancellationToken);
    }

    private sealed class TestOptionsMonitor<T>(T initial) : IOptionsMonitor<T>
    {
        private readonly List<Action<T, string?>> _listeners = [];
        private T _current = initial;

        public T CurrentValue => _current;

        public T Get(string? name) => _current;

        public void Update(T value)
        {
            _current = value;
            Action<T, string?>[] snapshot;
            lock (_listeners)
            {
                snapshot = [.. _listeners];
            }

            foreach (var listener in snapshot)
            {
                listener(value, Microsoft.Extensions.Options.Options.DefaultName);
            }
        }

        public IDisposable OnChange(Action<T, string?> listener)
        {
            lock (_listeners)
            {
                _listeners.Add(listener);
            }

            return new Registration(_listeners, listener);
        }

        private sealed class Registration(List<Action<T, string?>> listeners, Action<T, string?> listener) : IDisposable
        {
            public void Dispose()
            {
                lock (listeners)
                {
                    listeners.Remove(listener);
                }
            }
        }
    }
}
