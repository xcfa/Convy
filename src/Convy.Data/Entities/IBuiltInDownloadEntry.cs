using System;

namespace Convy.Data.Entities
{
    /// <summary>
    /// Common persistence contract for Convy's built-in downloaders (OPDS, Gallery).
    /// </summary>
    public interface IBuiltInDownloadEntry
    {
        string ItemRef { get; set; }

        string State { get; set; }

        string? Error { get; set; }

        int Attempts { get; set; }

        long? NextAttemptAt { get; set; }

        DateTimeOffset CreatedAt { get; set; }

        DateTimeOffset UpdatedAt { get; set; }
    }
}
