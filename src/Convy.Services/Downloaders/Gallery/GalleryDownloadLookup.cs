namespace Convy.Services.Downloaders.Gallery;

/// <summary>Read-only lookup of stored gallery downloads for the REST API (pages, archive path).</summary>
public interface IGalleryDownloadLookup
{
    Task<GalleryDownload?> FindAsync(string itemRef, CancellationToken cancellationToken);
}

/// <summary>
/// Always-registered lookup backed by an optional <see cref="IGalleryDownloadStore"/>;
/// returns <c>null</c> when gallery downloading is not configured.
/// </summary>
public sealed class GalleryDownloadLookup(IGalleryDownloadStore? store = null) : IGalleryDownloadLookup
{
    public Task<GalleryDownload?> FindAsync(string itemRef, CancellationToken cancellationToken) =>
        store is null ? Task.FromResult<GalleryDownload?>(null) : store.GetAsync(itemRef, cancellationToken);
}
