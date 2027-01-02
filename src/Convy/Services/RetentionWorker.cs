using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Convy.Services.Retention;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services;

/// <summary>
/// Periodically runs <see cref="IRetentionService"/> on the interval configured in
/// <see cref="RetentionOptions"/>, reacting to runtime interval changes.
/// </summary>
public sealed class RetentionWorker : BackgroundService
{
    private readonly IRetentionService _retentionService;
    private readonly IOptionsMonitor<RetentionOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RetentionWorker> _logger;
    private readonly Channel<bool> _wakeUps = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private IDisposable? _optionsChangeRegistration;
    private TimeSpan _lastRunInterval;

    public RetentionWorker(
        IRetentionService retentionService,
        IOptionsMonitor<RetentionOptions> options,
        TimeProvider timeProvider,
        ILogger<RetentionWorker> logger)
    {
        _retentionService = retentionService;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _lastRunInterval = _options.CurrentValue.RunInterval;
        _optionsChangeRegistration = _options.OnChange(updated =>
        {
            if (updated.RunInterval != _lastRunInterval)
            {
                _lastRunInterval = updated.RunInterval;
                _wakeUps.Writer.TryWrite(true);
            }
        });

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunPassSafeAsync(stoppingToken).ConfigureAwait(false);
                await WaitForNextRunAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    public override void Dispose()
    {
        _optionsChangeRegistration?.Dispose();
        _optionsChangeRegistration = null;
        base.Dispose();
    }

    private async Task RunPassSafeAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _retentionService.RunOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Retention pass failed; will retry on the next scheduled interval.");
        }
    }

    private async Task WaitForNextRunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            while (_wakeUps.Reader.TryRead(out _))
            {
            }

            var interval = GetSafeInterval();
            using var timer = new PeriodicTimer(interval, _timeProvider);
            using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

            var tickTask = timer.WaitForNextTickAsync(stepCts.Token).AsTask();
            var wakeTask = _wakeUps.Reader.ReadAsync(stepCts.Token).AsTask();

            var completed = await Task.WhenAny(tickTask, wakeTask).ConfigureAwait(false);
            await stepCts.CancelAsync().ConfigureAwait(false);

            try
            {
                await tickTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                await wakeTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            if (completed == tickTask)
            {
                return;
            }
        }
    }

    private TimeSpan GetSafeInterval()
    {
        var interval = _options.CurrentValue.RunInterval;
        if (interval <= TimeSpan.Zero)
        {
            _logger.LogWarning(
                "Retention:RunInterval ({Interval}) must be greater than zero; falling back to {DefaultInterval}.",
                interval,
                RetentionOptions.DefaultRunInterval);
            return RetentionOptions.DefaultRunInterval;
        }

        return interval;
    }
}
