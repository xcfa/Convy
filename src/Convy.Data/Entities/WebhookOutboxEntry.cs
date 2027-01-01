using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Convy.Data.Entities
{
    /// <summary>
    /// Persistent webhook delivery outbox entry. Stores one row per matching active webhook target
    /// so events survive restarts and each webhook is delivered and retried independently.
    /// Never stores secret header values; headers and URL are resolved live at delivery time.
    /// </summary>
    [Index(nameof(Status), nameof(NextAttemptAt))]
    [Index(nameof(WebhookId), nameof(Status), nameof(Id))]
    [Index(nameof(ExpiresAt))]
    public class WebhookOutboxEntry
    {
        public int Id { get; set; }

        [MaxLength(128)]
        public required string WebhookId { get; set; }

        [MaxLength(32)]
        public required string EventName { get; set; }

        public required string BodyJson { get; set; }

        public string? QueryJson { get; set; }

        /// <summary>
        /// <c>pending</c>, <c>delivering</c>, <c>delivered</c>, <c>failed</c> or <c>cancelled</c>.
        /// Concurrency token so concurrent state transitions never overwrite each other.
        /// </summary>
        [MaxLength(16)]
        [ConcurrencyCheck]
        public required string Status { get; set; }

        public int AttemptCount { get; set; }

        /// <summary>UTC Unix seconds when eligible for delivery (SQLite can compare it).</summary>
        public long NextAttemptAt { get; set; }

        [MaxLength(1000)]
        public string? LastError { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public DateTimeOffset? CompletedAt { get; set; }

        /// <summary>UTC Unix seconds when a terminal row may be purged (<c>null</c> for active rows).</summary>
        public long? ExpiresAt { get; set; }
    }
}
