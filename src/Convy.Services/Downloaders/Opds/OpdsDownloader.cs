using Convy.Services.Diagnostics;
using Convy.Services.Downloaders.BuiltIn;
using Convy.Services.Downloads;
using Convy.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Downloaders.Opds;

/// <summary>
/// Convy's own downloader for books from OPDS catalogs. A book is stored as
/// <c>&lt;downloads_path&gt;/&lt;catalog&gt;/&lt;book key&gt;/&lt;Author - Title&gt;/&lt;file&gt;</c>;
/// the background worker downloads it, and the sync cycle places it like any other download
/// (the <c>Author - Title</c> folder is the root a job's sub-path replaces).
/// </summary>
public sealed class OpdsDownloader : BuiltInDownloaderBase<OpdsDownload>
{
    private readonly ILogger<OpdsDownloader> _logger;

    public OpdsDownloader(
        IOptionsMonitor<OpdsOptions> options, IOpdsDownloadStore store, OpdsDownloadQueue queue, TimeProvider timeProvider, ILogger<OpdsDownloader> logger)
        : base(() => options.CurrentValue.DownloadsPath, store, queue, timeProvider)
    {
        _logger = logger;
    }

    public override string Provider => DownloadProviders.Opds;

    public override Protocol Protocol => Protocol.Opds;

    public override async Task<string> AddAsync(DownloadPayload payload, FileSelection selection, AddOptions options, CancellationToken cancellationToken)
    {
        var book = Book(payload);
        var itemRef = GetItemRef(book);
        var existing = await Store.GetAsync(itemRef, cancellationToken).ConfigureAwait(false);
        if (existing is { IsActive: true })
        {
            _logger.LogInformation("{Folder} is already being downloaded.", book.Folder);
            return itemRef;
        }

        var downloadsPath = GetRequiredDownloadsPath("opds.downloads_path");
        var savePath = Path.Combine(downloadsPath, book.CatalogId, book.BookKey);

        // Without a selection: the best ranked format (or the only one there is), with fallback.
        var best = book.Files.Where(f => f.Preference is not null).MinBy(f => f.Preference) ?? book.Files.FirstOrDefault();
        var wanted = selection.IsAll
            ? new HashSet<string>(best is null ? [] : [best.Name], StringComparer.Ordinal)
            : selection.Paths!.ToHashSet(StringComparer.Ordinal);

        var files = book.Files
            .Select(f =>
            {
                // A file of an earlier download that is still on disk is not fetched again.
                var earlier = existing?.Files.FirstOrDefault(e => e.Name == f.Name && e.Done);
                var onDisk = earlier is not null && File.Exists(Path.Combine(savePath, book.Folder, f.Name));
                return new OpdsDownloadFile(
                    f.Name, f.Url, f.Size, f.Unzip, f.Preference, wanted.Contains(f.Name), onDisk, onDisk ? earlier!.Bytes : 0);
            })
            .ToList();

        if (!files.Any(f => f.Wanted))
        {
            throw new ConvyRequestException("None of the selected files is a format of this book.");
        }

        using var scope = LogScopes.Item(_logger, Provider, itemRef);
        var now = TimeProvider.GetUtcNow();
        var complete = files.Where(f => f.Wanted).All(f => f.Done);
        await Store.SaveAsync(new OpdsDownload
        {
            ItemRef = itemRef,
            CatalogId = book.CatalogId,
            Folder = book.Folder,
            SavePath = savePath,
            Category = options.Category,
            Files = files,
            Fallback = selection.IsAll,
            State = complete ? BuiltInDownloadState.Completed : BuiltInDownloadState.Queued,
            CreatedAt = existing?.CreatedAt ?? now,
            UpdatedAt = now,
        }, cancellationToken).ConfigureAwait(false);

        if (!complete)
        {
            Queue.Enqueue(itemRef);
        }

        _logger.LogInformation("Queued {Folder} ({Files}).", book.Folder, string.Join(", ", files.Where(f => f.Wanted).Select(f => f.Name)));
        return itemRef;
    }

    public override string GetItemRef(DownloadPayload payload)
    {
        var book = Book(payload);
        return $"{book.CatalogId}/{book.BookKey}";
    }

    protected override DownloadItem ToItem(OpdsDownload download)
    {
        var wanted = download.WantedFiles.ToList();
        var live = download.State == BuiltInDownloadState.Downloading ? Queue.LiveBytes(download.ItemRef) : 0;
        long? size = wanted.All(f => f.Done || f.Size is not null) ? wanted.Sum(f => f.Done ? f.Bytes : f.Size!.Value) : null;

        var properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = download.Folder,
            ["Category"] = download.Category,
            ["SavePath"] = download.SavePath,
        };
        if (size is { } known)
        {
            properties["Size"] = (double)known;
        }

        return new DownloadItem
        {
            Provider = Provider,
            ItemRef = download.ItemRef,
            Name = download.Folder,
            SavePath = download.SavePath,
            State = download.State.ToDownloadState(),
            Size = size,
            Downloaded = wanted.Where(f => f.Done).Sum(f => f.Bytes) + live,
            Error = download.Error,
            Files = wanted
                .Select(f => new DownloadFile($"{download.Folder}/{f.Name}", f.Done ? f.Bytes : f.Size ?? 0, f.Done ? 1 : 0, Selected: true))
                .ToList(),
            Properties = properties,
        };
    }

    protected override OpdsDownload WithCancelled(OpdsDownload download, DateTimeOffset updatedAt) =>
        download with { State = BuiltInDownloadState.Cancelled, UpdatedAt = updatedAt };

    private static OpdsPayload Book(DownloadPayload payload) =>
        payload as OpdsPayload ?? throw new ArgumentException($"The OPDS downloader cannot download {payload.GetType().Name}.", nameof(payload));
}
