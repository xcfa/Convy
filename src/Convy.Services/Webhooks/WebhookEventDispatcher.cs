using System.Collections.Concurrent;
using System.Text.Json;
using Convy.Data.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Webhooks;

/// <summary>A single-request webhook event (<c>job_status</c>, <c>source_error</c>).</summary>
/// <param name="Name">Event name, see <see cref="WebhookEvents"/>.</param>
/// <param name="RuleNames">
/// Rules the event relates to (a job with several releases may have several); a webhook with
/// <see cref="WebhookConfig.Names"/> receives it when one of them is listed.
/// </param>
/// <param name="Payload">The JSON body (field name → value).</param>
public sealed record WebhookEvent(string Name, IReadOnlyList<string>? RuleNames, IReadOnlyDictionary<string, object?> Payload);

/// <summary>Accepts webhook events for delivery; never throws.</summary>
public interface IWebhookEventQueue
{
    void Enqueue(WebhookEvent webhookEvent);

    Task EnqueueAsync(WebhookEvent webhookEvent, CancellationToken cancellationToken);
}

/// <summary>Delivery, retry, polling, and retention settings for the persistent webhook outbox.</summary>
public sealed class WebhookDeliveryOptions
{
    public const string SectionName = "WebhookDelivery";

    /// <summary>Retries after a failed request (0 = no retries, 1 attempt total).</summary>
    [ConfigurationKeyName("max_retries")]
    public int MaxRetries { get; set; } = 5;

    /// <summary>Delay before the first retry in seconds; doubles with every retry.</summary>
    [ConfigurationKeyName("first_retry_delay_sec")]
    public int FirstRetryDelaySeconds { get; set; } = 2;

    /// <summary>Maximum delay between retries in seconds.</summary>
    [ConfigurationKeyName("max_retry_delay_sec")]
    public int MaxRetryDelaySeconds { get; set; } = 300;

    /// <summary>Fallback poll interval in seconds for scanning pending outbox rows.</summary>
    [ConfigurationKeyName("poll_interval_sec")]
    public int PollIntervalSeconds { get; set; } = 5;

    /// <summary>Days to keep terminal outbox rows (<c>delivered</c>, <c>failed</c>, <c>cancelled</c>) before purging.</summary>
    [ConfigurationKeyName("retention_days")]
    public int RetentionDays { get; set; } = 7;

    public int EffectiveMaxRetries => Math.Max(0, MaxRetries);

    public int EffectiveFirstRetryDelaySeconds => Math.Max(1, FirstRetryDelaySeconds);

    public int EffectiveMaxRetryDelaySeconds => Math.Max(EffectiveFirstRetryDelaySeconds, MaxRetryDelaySeconds);

    public int EffectivePollIntervalSeconds => Math.Max(1, PollIntervalSeconds);

    public int EffectiveRetentionDays => Math.Max(1, RetentionDays);

    public TimeSpan FirstRetryDelay => TimeSpan.FromSeconds(EffectiveFirstRetryDelaySeconds);

    public TimeSpan MaxRetryDelay => TimeSpan.FromSeconds(EffectiveMaxRetryDelaySeconds);

    public TimeSpan PollInterval => TimeSpan.FromSeconds(EffectivePollIntervalSeconds);

    public TimeSpan Retention => TimeSpan.FromDays(EffectiveRetentionDays);
}

/// <summary>
/// Persists webhook events into the SQLite outbox and delivers them through isolated per-webhook
/// FIFO worker loops. A slow or failing webhook backs off independently without delaying delivery
/// to healthy webhooks, and undelivered rows survive process restarts.
/// </summary>
public sealed class WebhookEventDispatcher : IWebhookEventQueue, IWebhookOutboxSignal
{
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);
    private static readonly int[] StateTransitionRetryDelaysMs = [100, 250, 500];

    private readonly WebhookCatalog _catalog;
    private readonly IWebhookOutboxStore _outbox;
    private readonly WebhookSender _sender;
    private readonly IOptionsMonitor<WebhookDeliveryOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WebhookEventDispatcher> _logger;

    private readonly object _gate = new();
    private readonly Dictionary<string, WorkerState> _workers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _coordinatorSignal = new(0, 1);
    private readonly ConcurrentDictionary<long, Task> _pendingEnqueues = new();

    private long _enqueueSeq;
    private bool _running;
    private CancellationTokenSource? _runCts;

    public WebhookEventDispatcher(
        WebhookCatalog catalog,
        IWebhookOutboxStore outbox,
        WebhookSender sender,
        IOptionsMonitor<WebhookDeliveryOptions> options,
        TimeProvider timeProvider,
        ILogger<WebhookEventDispatcher> logger)
    {
        _catalog = catalog;
        _outbox = outbox;
        _sender = sender;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public void Enqueue(WebhookEvent webhookEvent)
    {
        // SQLite writes typically complete synchronously without blocking a thread-pool thread;
        // if an async store returns an incomplete task, track it so shutdown can await it.
        var task = EnqueueAsync(webhookEvent, CancellationToken.None);
        if (!task.IsCompleted)
        {
            var id = Interlocked.Increment(ref _enqueueSeq);
            _pendingEnqueues[id] = task;
            _ = RemovePendingEnqueueWhenDoneAsync(id, task);
        }
    }

    private async Task RemovePendingEnqueueWhenDoneAsync(long id, Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // EnqueueAsync already logs and swallows exceptions; avoid unobserved faults.
        }
        finally
        {
            _pendingEnqueues.TryRemove(id, out _);
        }
    }

    public async Task EnqueueAsync(WebhookEvent webhookEvent, CancellationToken cancellationToken)
    {
        try
        {
            var targets = _catalog.ActiveTargets;
            var items = new List<NewWebhookOutboxItem>();

            foreach (var target in targets)
            {
                if (!WebhookEvents.Subscribes(target.Config, webhookEvent.Name)
                    || !MatchesNames(target.Config, webhookEvent))
                {
                    continue;
                }

                var (body, query) = WebhookSender.Project(target.Config, webhookEvent.Payload);
                var bodyJson = JsonSerializer.Serialize(body);
                items.Add(new NewWebhookOutboxItem(target.WebhookId, webhookEvent.Name, bodyJson, query));
            }

            if (items.Count == 0)
            {
                return;
            }

            await _outbox.EnqueueAsync(items, cancellationToken).ConfigureAwait(false);
            Signal(items.Select(i => i.WebhookId));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Producers have already done their work (e.g. saved a job); never fail them.
            _logger.LogError(ex, "Could not persist a {Event} webhook event to the outbox.", webhookEvent.Name);
        }
    }

    /// <summary>Starts or wakes workers for the given <paramref name="webhookIds"/>.</summary>
    public void Signal(IEnumerable<string> webhookIds)
    {
        lock (_gate)
        {
            if (!_running || _runCts is null)
            {
                return;
            }

            foreach (var webhookId in webhookIds)
            {
                EnsureWorkerLocked(webhookId);
            }
        }
    }

    /// <summary>Wakes the coordinator and all active webhook workers to re-check due rows immediately.</summary>
    public void WakeUp()
    {
        lock (_gate)
        {
            if (!_running)
            {
                return;
            }

            foreach (var state in _workers.Values)
            {
                state.Notified = true;
                ReleaseIfEmpty(state.Signal);
            }

            ReleaseIfEmpty(_coordinatorSignal);
        }
    }

    /// <summary>Recovers in-flight rows and dispatches pending outbox rows until <paramref name="cancellationToken"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource runCts;
        lock (_gate)
        {
            if (_running)
            {
                throw new InvalidOperationException("WebhookEventDispatcher is already running.");
            }

            runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _runCts = runCts;
            _running = true;
        }

        var ct = runCts.Token;
        try
        {
            var recovered = await RecoverInFlightSafeAsync(ct).ConfigureAwait(false);
            await PurgeExpiredSafeAsync(ct).ConfigureAwait(false);
            var nextPurgeAt = _timeProvider.GetUtcNow().Add(PurgeInterval);

            await ScanAndEnsureWorkersSafeAsync(ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                var pollInterval = _options.CurrentValue.PollInterval;
                await WaitWithSignalAsync(_coordinatorSignal, pollInterval, ct).ConfigureAwait(false);

                if (!recovered)
                {
                    recovered = await RecoverInFlightSafeAsync(ct).ConfigureAwait(false);
                }

                var now = _timeProvider.GetUtcNow();
                if (now >= nextPurgeAt)
                {
                    await PurgeExpiredSafeAsync(ct).ConfigureAwait(false);
                    nextPurgeAt = now.Add(PurgeInterval);
                }

                await ScanAndEnsureWorkersSafeAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown; any in-flight delivering rows are recovered on the next start.
        }
        finally
        {
            List<Task> workerTasks;
            lock (_gate)
            {
                _running = false;
                workerTasks = _workers.Values.Select(w => w.Task).ToList();
                _workers.Clear();
                _runCts = null;
            }

            await runCts.CancelAsync().ConfigureAwait(false);

            if (workerTasks.Count > 0)
            {
                try
                {
                    await Task.WhenAll(workerTasks).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Workers stopped on cancellation.
                }
            }

            var pendingEnqueues = _pendingEnqueues.Values.ToArray();
            if (pendingEnqueues.Length > 0)
            {
                try
                {
                    await Task.WhenAll(pendingEnqueues).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Pending webhook outbox enqueue failed during shutdown.");
                }
            }

            runCts.Dispose();
        }
    }

    /// <summary>Computes the exponential retry delay capped at <see cref="WebhookDeliveryOptions.MaxRetryDelaySeconds"/>.</summary>
    public static TimeSpan ComputeRetryDelay(int attemptIndex, WebhookDeliveryOptions options)
    {
        var firstSec = options.EffectiveFirstRetryDelaySeconds;
        var maxSec = options.EffectiveMaxRetryDelaySeconds;
        var shift = Math.Clamp(attemptIndex, 0, 30);
        var multiplier = 1L << shift;
        var delaySec = firstSec > maxSec / multiplier ? maxSec : firstSec * multiplier;
        return TimeSpan.FromSeconds(Math.Min(delaySec, maxSec));
    }

    private void EnsureWorkerLocked(string webhookId)
    {
        if (!_running || _runCts is null)
        {
            return;
        }

        if (_workers.TryGetValue(webhookId, out var existing))
        {
            existing.Notified = true;
            ReleaseIfEmpty(existing.Signal);
            return;
        }

        var state = new WorkerState();
        _workers[webhookId] = state;
        var ct = _runCts.Token;
        state.Task = Task.Run(() => RunWebhookLoopAsync(webhookId, state, ct), CancellationToken.None);
    }

    private async Task RunWebhookLoopAsync(string webhookId, WorkerState state, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                lock (_gate)
                {
                    state.Notified = false;
                }

                OutboxClaimResult claim;
                try
                {
                    claim = await _outbox.TryClaimNextAsync(webhookId, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not claim next outbox entry for webhook '{WebhookId}'.", webhookId);
                    await WaitWithSignalAsync(state.Signal, _options.CurrentValue.PollInterval, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (claim.Entry is { } entry)
                {
                    await ProcessClaimedEntryAsync(entry, state, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (claim.WaitUntilUnixSeconds is { } waitUntil)
                {
                    var wait = DateTimeOffset.FromUnixTimeSeconds(waitUntil) - _timeProvider.GetUtcNow();
                    if (wait > TimeSpan.Zero)
                    {
                        bool alreadyNotified;
                        lock (_gate)
                        {
                            alreadyNotified = state.Notified;
                        }

                        if (!alreadyNotified)
                        {
                            await WaitWithSignalAsync(state.Signal, wait, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    continue;
                }

                lock (_gate)
                {
                    if (state.Notified)
                    {
                        continue;
                    }

                    if (_workers.TryGetValue(webhookId, out var current) && ReferenceEquals(current, state))
                    {
                        _workers.Remove(webhookId);
                    }

                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Webhook worker for '{WebhookId}' stopped unexpectedly.", webhookId);
            lock (_gate)
            {
                if (_workers.TryGetValue(webhookId, out var current) && ReferenceEquals(current, state))
                {
                    _workers.Remove(webhookId);
                }
            }
        }
        finally
        {
            state.Signal.Dispose();
        }
    }

    private async Task ProcessClaimedEntryAsync(WebhookOutboxEntry entry, WorkerState state, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var target = _catalog.FindActive(entry.WebhookId);
        if (target is null)
        {
            _logger.LogInformation(
                "Cancelling outbox entry {Id} ({Event}) for removed or disabled webhook '{WebhookId}'.",
                entry.Id, entry.EventName, entry.WebhookId);

            var expiresAt = _timeProvider.GetUtcNow().Add(options.Retention);
            await PersistStateTransitionAsync(
                    entry.Id,
                    WebhookOutboxStatus.Cancelled,
                    ct => _outbox.MarkCancelledAsync(entry.Id, "Webhook was disabled or removed.", expiresAt, ct),
                    state,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        IReadOnlyList<KeyValuePair<string, string>> query;
        try
        {
            query = EfWebhookOutboxStore.DeserializeQuery(entry.QueryJson);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Outbox entry {Id} has malformed query JSON; marking failed.", entry.Id);
            var expiresAt = _timeProvider.GetUtcNow().Add(options.Retention);
            await PersistStateTransitionAsync(
                    entry.Id,
                    WebhookOutboxStatus.Failed,
                    ct => _outbox.MarkFailedAsync(entry.Id, $"Malformed query JSON: {ex.Message}", expiresAt, ct),
                    state,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var delivery = await _sender.DeliverJsonAsync(target.Config, entry.BodyJson, query, test: false, cancellationToken)
            .ConfigureAwait(false);
        _sender.LogDelivery(target.Config, delivery);

        // Re-read options in case they were hot-reloaded during the HTTP call.
        options = _options.CurrentValue;
        var now = _timeProvider.GetUtcNow();

        if (delivery.Success)
        {
            var expiresAt = now.Add(options.Retention);
            await PersistStateTransitionAsync(
                    entry.Id,
                    WebhookOutboxStatus.Delivered,
                    ct => _outbox.MarkDeliveredAsync(entry.Id, expiresAt, ct),
                    state,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var error = FormatError(delivery);
        if (entry.AttemptCount >= options.EffectiveMaxRetries)
        {
            _logger.LogError(
                "Webhook '{Name}' did not accept a {Event} event after {Attempts} attempt(s); giving up.",
                target.Config.Name ?? target.Config.Url, entry.EventName, entry.AttemptCount + 1);
            var expiresAt = now.Add(options.Retention);
            await PersistStateTransitionAsync(
                    entry.Id,
                    WebhookOutboxStatus.Failed,
                    ct => _outbox.MarkFailedAsync(entry.Id, error, expiresAt, ct),
                    state,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var delay = ComputeRetryDelay(entry.AttemptCount, options);
        var nextAttemptAt = now.Add(delay).ToUnixTimeSeconds();
        await PersistStateTransitionAsync(
                entry.Id,
                WebhookOutboxStatus.Pending,
                ct => _outbox.MarkRetryAsync(entry.Id, nextAttemptAt, error, ct),
                state,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task PersistStateTransitionAsync(
        int entryId,
        string transition,
        Func<CancellationToken, Task> persist,
        WorkerState state,
        CancellationToken cancellationToken)
    {
        var attempt = 0;

        while (true)
        {
            try
            {
                await persist(CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Could not persist outbox transition '{Transition}' for entry {Id} (attempt {Attempt}); retrying.",
                    transition, entryId, attempt + 1);

                if (cancellationToken.IsCancellationRequested)
                {
                    // Host is shutting down; row stays in delivering for startup recovery.
                    return;
                }

                var delay = attempt < StateTransitionRetryDelaysMs.Length
                    ? TimeSpan.FromMilliseconds(StateTransitionRetryDelaysMs[attempt])
                    : _options.CurrentValue.PollInterval;
                attempt++;

                await WaitWithSignalAsync(state.Signal, delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> RecoverInFlightSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var recovered = await _outbox.RecoverInFlightAsync(cancellationToken).ConfigureAwait(false);
            if (recovered > 0)
            {
                _logger.LogInformation("Recovered {Count} in-flight webhook outbox row(s) after startup.", recovered);
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not recover in-flight webhook outbox rows.");
            return false;
        }
    }

    private async Task PurgeExpiredSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var purged = await _outbox.PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);
            if (purged > 0)
            {
                _logger.LogDebug("Purged {Count} expired webhook outbox row(s).", purged);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not purge expired webhook outbox rows.");
        }
    }

    private async Task ScanAndEnsureWorkersSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var webhookIds = await _outbox.GetPendingWebhookIdsAsync(cancellationToken).ConfigureAwait(false);
            if (webhookIds.Count == 0)
            {
                return;
            }

            lock (_gate)
            {
                if (!_running || _runCts is null)
                {
                    return;
                }

                foreach (var webhookId in webhookIds)
                {
                    EnsureWorkerLocked(webhookId);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not scan pending webhook outbox rows.");
        }
    }

    private async Task WaitWithSignalAsync(SemaphoreSlim signal, TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var signalTask = signal.WaitAsync(waitCts.Token);
        var delayTask = Task.Delay(delay, _timeProvider, waitCts.Token);

        await Task.WhenAny(signalTask, delayTask).ConfigureAwait(false);
        await waitCts.CancelAsync().ConfigureAwait(false);

        try { await signalTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        try { await delayTask.ConfigureAwait(false); } catch (OperationCanceledException) { }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void ReleaseIfEmpty(SemaphoreSlim signal)
    {
        if (signal.CurrentCount == 0)
        {
            signal.Release();
        }
    }

    private static string FormatError(WebhookDelivery delivery)
    {
        if (delivery.Exception is not null)
        {
            return delivery.Exception.GetBaseException().Message;
        }

        return string.IsNullOrWhiteSpace(delivery.ResponseBody)
            ? $"HTTP {delivery.StatusCode}"
            : $"HTTP {delivery.StatusCode}: {delivery.ResponseBody}";
    }

    /// <summary>The <c>names</c> filter applies to events tied to a rule (job status).</summary>
    private static bool MatchesNames(WebhookConfig webhook, WebhookEvent webhookEvent) =>
        webhookEvent.Name != WebhookEvents.JobStatus
        || webhook.Names is not { Count: > 0 } names
        || webhookEvent.RuleNames?.Any(names.Contains) == true;

    private sealed class WorkerState
    {
        public SemaphoreSlim Signal { get; } = new(0, 1);
        public bool Notified { get; set; }
        public Task Task { get; set; } = Task.CompletedTask;
    }
}
