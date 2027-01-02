namespace Convy.Services.Retention;

/// <summary>Counts of rows deleted during a single retention cleanup pass.</summary>
public sealed record RetentionRunResult(
    int SearchSessions,
    int SearchResults,
    int FileListings,
    int OpdsDownloads,
    int GalleryDownloads,
    int FileEntries,
    int Jobs)
{
    public int TotalDeleted =>
        SearchSessions + SearchResults + FileListings + OpdsDownloads + GalleryDownloads + FileEntries + Jobs;
}

/// <summary>Purges expired search cache rows and old historical records from SQLite.</summary>
public interface IRetentionService
{
    Task<RetentionRunResult> RunOnceAsync(CancellationToken cancellationToken = default);
}
