using Convy.Services.Downloads;
using Convy.Sources;

namespace Convy.Services.Downloaders.BuiltIn;

/// <summary>
/// Shared <see cref="IDownloader"/> skeleton for Convy's built-in downloaders (OPDS, Gallery):
/// 5-attempt optimistic cancellation, item lookup/listing, and side-effect-free directory reporting.
/// </summary>
public abstract class BuiltInDownloaderBase<TDownload> : IDownloader
    where TDownload : class, IBuiltInDownload
{
    private const int MaxCancelAttempts = 5;

    protected BuiltInDownloaderBase(
        string downloadsPath,
        IBuiltInDownloadStore<TDownload> store,
        WorkQueue queue,
        TimeProvider timeProvider)
    {
        DownloadsPath = downloadsPath;
        Store = store;
        Queue = queue;
        TimeProvider = timeProvider;
    }

    protected string DownloadsPath { get; }
    protected IBuiltInDownloadStore<TDownload> Store { get; }
    protected WorkQueue Queue { get; }
    protected TimeProvider TimeProvider { get; }

    public abstract string Provider { get; }

    public abstract Protocol Protocol { get; }

    public abstract Task<string> AddAsync(DownloadPayload payload, FileSelection selection, AddOptions options, CancellationToken cancellationToken);

    public abstract string GetItemRef(DownloadPayload payload);

    public async Task CancelAsync(string itemRef, CancellationToken cancellationToken)
    {
        // The worker may be saving progress at the same moment; retry on its fresh state.
        for (var attempt = 0; attempt < MaxCancelAttempts; attempt++)
        {
            var download = await Store.GetAsync(itemRef, cancellationToken).ConfigureAwait(false);
            if (download is null || !download.State.IsActive())
            {
                break;
            }

            var cancelled = WithCancelled(download, TimeProvider.GetUtcNow());
            if (await Store.TryUpdateAsync(cancelled, download.State, cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }

        Queue.Stop(itemRef);
    }

    public async Task<IReadOnlyList<DownloadItem>> GetItemsAsync(CancellationToken cancellationToken)
    {
        var downloads = await Store.ListAsync(cancellationToken).ConfigureAwait(false);
        return downloads.Select(ToItem).ToList();
    }

    public async Task<DownloadItem?> GetItemAsync(string itemRef, CancellationToken cancellationToken)
    {
        var download = await Store.GetAsync(itemRef, cancellationToken).ConfigureAwait(false);
        return download is null ? null : ToItem(download);
    }

    public Task<IReadOnlyList<string>> GetDownloadDirectoriesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([DownloadsPath]);

    public Task<string?> GetDownloadDirectoryAsync(AddOptions options, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(DownloadsPath);

    protected abstract DownloadItem ToItem(TDownload download);

    protected abstract TDownload WithCancelled(TDownload download, DateTimeOffset updatedAt);
}
