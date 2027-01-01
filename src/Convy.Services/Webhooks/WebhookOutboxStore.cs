using System.Text.Json;
using Convy.Data.Context;
using Convy.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Convy.Services.Webhooks;

/// <summary>Status values persisted in <see cref="WebhookOutboxEntry.Status"/>.</summary>
public static class WebhookOutboxStatus
{
    public const string Pending = "pending";
    public const string Delivering = "delivering";
    public const string Delivered = "delivered";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

/// <summary>One pre-projected webhook delivery to persist into <c>WebhookOutbox</c>.</summary>
public sealed record NewWebhookOutboxItem(
    string WebhookId,
    string EventName,
    string BodyJson,
    IReadOnlyList<KeyValuePair<string, string>> Query);

/// <summary>Result of trying to claim the oldest pending row for a single webhook.</summary>
/// <param name="Entry">Claimed row (now in <c>delivering</c>), or <c>null</c> when nothing is ready yet.</param>
/// <param name="WaitUntilUnixSeconds">
/// When <paramref name="Entry"/> is <c>null</c> because the FIFO head row is scheduled for a future retry,
/// the UTC Unix timestamp when that row becomes eligible; <c>null</c> when the webhook has no pending rows.
/// </param>
public sealed record OutboxClaimResult(WebhookOutboxEntry? Entry, long? WaitUntilUnixSeconds);

/// <summary>Wakes the background webhook dispatcher when new outbox rows are persisted.</summary>
public interface IWebhookOutboxSignal
{
    void Signal(IEnumerable<string> webhookIds);
}

/// <summary>Persistence of the SQLite webhook delivery outbox.</summary>
public interface IWebhookOutboxStore
{
    Task EnqueueAsync(IReadOnlyList<NewWebhookOutboxItem> items, CancellationToken cancellationToken);

    /// <summary>Resets rows stuck in <c>delivering</c> (e.g. after a crash/restart) back to <c>pending</c>.</summary>
    Task<int> RecoverInFlightAsync(CancellationToken cancellationToken);

    /// <summary>Returns distinct <c>webhook_id</c> values that currently have at least one <c>pending</c> row.</summary>
    Task<IReadOnlyList<string>> GetPendingWebhookIdsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Inspects the oldest <c>pending</c> row for <paramref name="webhookId"/> (strict FIFO).
    /// Claims it (<c>delivering</c>) if <c>NextAttemptAt &lt;= now</c>; otherwise returns when to wait until.
    /// </summary>
    Task<OutboxClaimResult> TryClaimNextAsync(string webhookId, CancellationToken cancellationToken);

    Task MarkDeliveredAsync(int id, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    Task MarkRetryAsync(int id, long nextAttemptAtUnixSeconds, string? lastError, CancellationToken cancellationToken);

    Task MarkFailedAsync(int id, string? lastError, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    Task MarkCancelledAsync(int id, string? reason, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>Deletes terminal rows whose <c>ExpiresAt</c> has passed.</summary>
    Task<int> PurgeExpiredAsync(CancellationToken cancellationToken);
}

/// <summary>EF Core implementation of <see cref="IWebhookOutboxStore"/>.</summary>
public sealed class EfWebhookOutboxStore : IWebhookOutboxStore
{
    public const int MaxErrorLength = 1000;

    private readonly IDbContextFactory<ConvyDbContext> _dbFactory;
    private readonly TimeProvider _timeProvider;
    // Serializes short SQLite outbox reads/writes across concurrent per-webhook workers so
    // SQLite never hits write-lock contention (HTTP delivery always runs outside this gate).
    private readonly SemaphoreSlim _dbGate = new(1, 1);

    public EfWebhookOutboxStore(IDbContextFactory<ConvyDbContext> dbFactory, TimeProvider timeProvider)
    {
        _dbFactory = dbFactory;
        _timeProvider = timeProvider;
    }

    public async Task EnqueueAsync(IReadOnlyList<NewWebhookOutboxItem> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0)
        {
            return;
        }

        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();
            var nowUnix = now.ToUnixTimeSeconds();

            var entries = new List<WebhookOutboxEntry>(items.Count);
            foreach (var item in items)
            {
                entries.Add(new WebhookOutboxEntry
                {
                    WebhookId = item.WebhookId,
                    EventName = item.EventName,
                    BodyJson = item.BodyJson,
                    QueryJson = item.Query.Count > 0 ? JsonSerializer.Serialize(item.Query) : null,
                    Status = WebhookOutboxStatus.Pending,
                    AttemptCount = 0,
                    NextAttemptAt = nowUnix,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }

            db.WebhookOutbox.AddRange(entries);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<int> RecoverInFlightAsync(CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();

            return await db.WebhookOutbox
                .Where(e => e.Status == WebhookOutboxStatus.Delivering)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(e => e.Status, WebhookOutboxStatus.Pending)
                        .SetProperty(e => e.UpdatedAt, now),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetPendingWebhookIdsAsync(CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            return await db.WebhookOutbox
                .AsNoTracking()
                .Where(e => e.Status == WebhookOutboxStatus.Pending)
                .Select(e => e.WebhookId)
                .Distinct()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<OutboxClaimResult> TryClaimNextAsync(string webhookId, CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

            var head = await db.WebhookOutbox
                .Where(e => e.WebhookId == webhookId && e.Status == WebhookOutboxStatus.Pending)
                .OrderBy(e => e.Id)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (head is null)
            {
                return new OutboxClaimResult(null, null);
            }

            var now = _timeProvider.GetUtcNow();
            var nowUnix = now.ToUnixTimeSeconds();
            if (head.NextAttemptAt > nowUnix)
            {
                return new OutboxClaimResult(null, head.NextAttemptAt);
            }

            head.Status = WebhookOutboxStatus.Delivering;
            head.UpdatedAt = now;

            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return new OutboxClaimResult(head, null);
            }
            catch (DbUpdateConcurrencyException)
            {
                return new OutboxClaimResult(null, null);
            }
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task MarkDeliveredAsync(int id, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var entry = await db.WebhookOutbox.FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false);
            if (entry is null)
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            entry.Status = WebhookOutboxStatus.Delivered;
            entry.AttemptCount++;
            entry.LastError = null;
            entry.UpdatedAt = now;
            entry.CompletedAt = now;
            entry.ExpiresAt = expiresAt.ToUnixTimeSeconds();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task MarkRetryAsync(int id, long nextAttemptAtUnixSeconds, string? lastError, CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var entry = await db.WebhookOutbox.FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false);
            if (entry is null)
            {
                return;
            }

            entry.Status = WebhookOutboxStatus.Pending;
            entry.AttemptCount++;
            entry.NextAttemptAt = nextAttemptAtUnixSeconds;
            entry.LastError = Truncate(lastError);
            entry.UpdatedAt = _timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task MarkFailedAsync(int id, string? lastError, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var entry = await db.WebhookOutbox.FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false);
            if (entry is null)
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            entry.Status = WebhookOutboxStatus.Failed;
            entry.AttemptCount++;
            entry.LastError = Truncate(lastError);
            entry.UpdatedAt = now;
            entry.CompletedAt = now;
            entry.ExpiresAt = expiresAt.ToUnixTimeSeconds();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task MarkCancelledAsync(int id, string? reason, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var entry = await db.WebhookOutbox.FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false);
            if (entry is null)
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            entry.Status = WebhookOutboxStatus.Cancelled;
            entry.LastError = Truncate(reason);
            entry.UpdatedAt = now;
            entry.CompletedAt = now;
            entry.ExpiresAt = expiresAt.ToUnixTimeSeconds();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken)
    {
        await _dbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var nowUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();

            return await db.WebhookOutbox
                .Where(e => e.ExpiresAt != null
                            && e.ExpiresAt <= nowUnix
                            && e.Status != WebhookOutboxStatus.Pending
                            && e.Status != WebhookOutboxStatus.Delivering)
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    /// <summary>Deserializes <see cref="WebhookOutboxEntry.QueryJson"/> back into ordered key-value pairs.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> DeserializeQuery(string? queryJson)
    {
        if (string.IsNullOrEmpty(queryJson))
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<KeyValuePair<string, string>>>(queryJson) ?? [];
    }

    private static string? Truncate(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return text.Length <= MaxErrorLength ? text : text[..(MaxErrorLength - 1)] + "…";
    }
}
