using Convy.Services.Downloads;
using Microsoft.Extensions.Logging;

namespace Convy.Services.Downloaders.BuiltIn;

/// <summary>
/// Shared execution and retry skeleton for built-in download runners (OPDS, Gallery):
/// 1m/5m retry backoff up to <see cref="MaxAttempts"/>, cancellation-safe state persistence, and
/// a virtual <see cref="OnAttemptsExhaustedAsync"/> hook for downloader-specific fallback handling.
/// </summary>
public abstract class BuiltInDownloadRunnerBase<TDownload>
    where TDownload : class, IBuiltInDownload
{
    public const int MaxAttempts = 3;

    protected static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    protected BuiltInDownloadRunnerBase(
        IBuiltInDownloadStore<TDownload> store,
        WorkQueue queue,
        TimeProvider timeProvider,
        ILogger logger)
    {
        Store = store;
        Queue = queue;
        TimeProvider = timeProvider;
        Logger = logger;
    }

    public abstract string Provider { get; }

    public WorkQueue Queue { get; }

    protected IBuiltInDownloadStore<TDownload> Store { get; }

    protected TimeProvider TimeProvider { get; }

    protected ILogger Logger { get; }

    public abstract Task RunAsync(string itemRef, CancellationToken cancellationToken);

    /// <summary>Returns a copy transitioned to <see cref="BuiltInDownloadState.Queued"/>.</summary>
    public abstract TDownload WithQueued(TDownload download, DateTimeOffset updatedAt);

    /// <summary>Returns a copy transitioned to <see cref="BuiltInDownloadState.Retrying"/>.</summary>
    protected abstract TDownload WithRetrying(
        TDownload download, string error, int attempts, DateTimeOffset nextAttemptAt, DateTimeOffset updatedAt);

    /// <summary>Returns a copy transitioned to <see cref="BuiltInDownloadState.Failed"/>.</summary>
    protected abstract TDownload WithFailed(
        TDownload download, string error, int attempts, DateTimeOffset updatedAt);

    /// <summary>Returns a copy with <see cref="IBuiltInDownload.UpdatedAt"/> stamped.</summary>
    protected abstract TDownload WithUpdatedAt(TDownload download, DateTimeOffset updatedAt);

    /// <summary>Saves if the stored state is still <paramref name="expected"/>; <c>false</c> when a cancellation came first.</summary>
    protected Task<bool> UpdateAsync(TDownload download, BuiltInDownloadState expected) =>
        Store.TryUpdateAsync(WithUpdatedAt(download, TimeProvider.GetUtcNow()), expected, CancellationToken.None);

    /// <summary>Schedules a retry when attempts remain; otherwise invokes <see cref="OnAttemptsExhaustedAsync"/>.</summary>
    protected async Task HandleFailureAsync(TDownload download, string subject, string reason)
    {
        var now = TimeProvider.GetUtcNow();
        var attempts = download.Attempts + 1;

        if (attempts < MaxAttempts)
        {
            var delay = RetryDelays[Math.Min(attempts - 1, RetryDelays.Length - 1)];
            Logger.LogWarning("{Subject}: {Reason} Trying again in {Delay} min.", subject, reason, delay.TotalMinutes);
            await UpdateAsync(
                    WithRetrying(download, reason, attempts, now + delay, now),
                    BuiltInDownloadState.Downloading)
                .ConfigureAwait(false);
            return;
        }

        await OnAttemptsExhaustedAsync(download, subject, reason, attempts, now).ConfigureAwait(false);
    }

    /// <summary>Called when all retry attempts are exhausted. Defaults to transitioning the download to <see cref="BuiltInDownloadState.Failed"/>.</summary>
    protected virtual async Task OnAttemptsExhaustedAsync(
        TDownload download, string subject, string reason, int attempts, DateTimeOffset now)
    {
        Logger.LogError("{Subject} failed for good: {Reason}", subject, reason);
        await UpdateAsync(
                WithFailed(download, reason, attempts, now),
                BuiltInDownloadState.Downloading)
            .ConfigureAwait(false);
    }
}
