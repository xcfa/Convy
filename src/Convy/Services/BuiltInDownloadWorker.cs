using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Convy.Services.Diagnostics;
using Convy.Services.Downloaders.BuiltIn;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Convy.Services;

/// <summary>
/// Runs queued downloads of one built-in downloader one at a time, resumes downloads interrupted by a restart,
/// and re-queues retrying downloads once their backoff expires.
/// </summary>
public sealed class BuiltInDownloadWorker<TDownload> : BackgroundService
    where TDownload : class, IBuiltInDownload
{
    private static readonly TimeSpan RetryCheckInterval = TimeSpan.FromSeconds(30);

    private readonly IBuiltInDownloadStore<TDownload> _store;
    private readonly BuiltInDownloadRunnerBase<TDownload> _runner;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BuiltInDownloadWorker<TDownload>> _logger;

    public BuiltInDownloadWorker(
        IBuiltInDownloadStore<TDownload> store,
        BuiltInDownloadRunnerBase<TDownload> runner,
        TimeProvider timeProvider,
        ILogger<BuiltInDownloadWorker<TDownload>> logger)
    {
        _store = store;
        _runner = runner;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ResumeAsync(stoppingToken).ConfigureAwait(false);
            await Task.WhenAll(DownloadAsync(stoppingToken), RetryAsync(stoppingToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>Queues what was queued or running when Convy stopped.</summary>
    private async Task ResumeAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var download in await _store.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (download.State == BuiltInDownloadState.Downloading)
            {
                if (await _store.TryUpdateAsync(_runner.WithQueued(download, now), download.State, cancellationToken)
                        .ConfigureAwait(false))
                {
                    _runner.Queue.Enqueue(download.ItemRef);
                }
            }
            else if (download.State == BuiltInDownloadState.Queued)
            {
                _runner.Queue.Enqueue(download.ItemRef);
            }
        }
    }

    private async Task DownloadAsync(CancellationToken stoppingToken)
    {
        await foreach (var itemRef in _runner.Queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            using var scope = LogScopes.Item(_logger, _runner.Provider, itemRef);
            _runner.Queue.Started(itemRef, stop);
            try
            {
                await _runner.RunAsync(itemRef, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Stopped downloading {Item}.", itemRef);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Downloading {Item} failed.", itemRef);
            }
            finally
            {
                _runner.Queue.Finished(itemRef);
            }
        }
    }

    /// <summary>Queues retrying downloads whose time has come.</summary>
    private async Task RetryAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RetryCheckInterval, _timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                var now = _timeProvider.GetUtcNow();
                var due = (await _store.ListAsync(stoppingToken).ConfigureAwait(false))
                    .Where(d => d.State == BuiltInDownloadState.Retrying && d.NextAttemptAt <= now);

                foreach (var download in due)
                {
                    // Only one writer moves it back to the queue.
                    if (await _store.TryUpdateAsync(_runner.WithQueued(download, now), download.State, stoppingToken)
                            .ConfigureAwait(false))
                    {
                        _runner.Queue.Enqueue(download.ItemRef);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Could not queue {Provider} downloads for a retry.", _runner.Provider);
            }
        }
    }
}
