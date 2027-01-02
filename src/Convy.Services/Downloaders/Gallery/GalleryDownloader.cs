using System.Security.Cryptography;
using System.Text;
using Convy.Services.Diagnostics;
using Convy.Services.Downloaders.BuiltIn;
using Convy.Services.Downloads;
using Convy.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Downloaders.Gallery;

/// <summary>
/// Convy's own downloader for galleries from site sources (<see cref="Protocol.Gallery"/>). A gallery is stored as
/// <c>&lt;downloads_path&gt;/&lt;source&gt;/&lt;key&gt;/&lt;Title&gt;/&lt;Title&gt;.cbz</c>; the background worker fetches
/// its pages through the source and zips them, and the sync cycle places the archive like any other download (the
/// <c>Title</c> folder is the root a job's sub-path replaces). The same archive is what the REST API streams to Shizuka.
/// </summary>
public sealed class GalleryDownloader : BuiltInDownloaderBase<GalleryDownload>
{
    private readonly ILogger<GalleryDownloader> _logger;

    public GalleryDownloader(
        IOptionsMonitor<GalleryOptions> options, IGalleryDownloadStore store, GalleryDownloadQueue queue, TimeProvider timeProvider, ILogger<GalleryDownloader> logger)
        : base(() => options.CurrentValue.DownloadsPath, store, queue, timeProvider)
    {
        _logger = logger;
    }

    public override string Provider => DownloadProviders.Gallery;

    public override Protocol Protocol => Protocol.Gallery;

    public override async Task<string> AddAsync(DownloadPayload payload, FileSelection selection, AddOptions options, CancellationToken cancellationToken)
    {
        var gallery = Gallery(payload);
        if (!selection.IsAll)
        {
            throw new ConvyRequestException("A gallery is downloaded whole: it has no files to select.");
        }

        var downloadsPath = GetRequiredDownloadsPath("gallery.downloads_path");
        var itemRef = GetItemRef(gallery);
        var existing = await Store.GetAsync(itemRef, cancellationToken).ConfigureAwait(false);
        var folder = SafeName(gallery.Title);
        var now = TimeProvider.GetUtcNow();
        var download = new GalleryDownload
        {
            ItemRef = itemRef,
            SourceId = gallery.SourceId,
            ContentId = gallery.ContentId,
            Title = gallery.Title,
            Folder = folder,
            FileName = folder + ".cbz",
            SavePath = Path.Combine(downloadsPath, SafeName(gallery.SourceId), Key(gallery.ContentId)),
            Category = options.Category,
            PagesTotal = gallery.PageCount,
            State = BuiltInDownloadState.Queued,
            CreatedAt = existing?.CreatedAt ?? now,
            UpdatedAt = now,
        };

        // A download of the same release that is running keeps running: a second record would race it for the folder.
        if (existing is { IsActive: true })
        {
            _logger.LogInformation("{Title} from {Source} is already being downloaded.", gallery.Title, gallery.SourceId);
            return itemRef;
        }

        // An archive of an earlier download that is still on disk is not fetched again.
        if (existing is { State: BuiltInDownloadState.Completed } && File.Exists(existing.ArchivePath))
        {
            download = download with
            {
                Folder = existing.Folder, FileName = existing.FileName, SavePath = existing.SavePath,
                PagesTotal = existing.PagesTotal, PagesDone = existing.PagesDone, Bytes = existing.Bytes, State = BuiltInDownloadState.Completed,
            };
        }

        using var scope = LogScopes.Item(_logger, Provider, itemRef);
        await Store.SaveAsync(download, cancellationToken).ConfigureAwait(false);
        if (download.State != BuiltInDownloadState.Completed)
        {
            Queue.Enqueue(itemRef);
        }

        _logger.LogInformation("Queued {Title} from {Source}.", gallery.Title, gallery.SourceId);
        return itemRef;
    }

    public override string GetItemRef(DownloadPayload payload)
    {
        var gallery = Gallery(payload);
        return $"{gallery.SourceId}:{gallery.ContentId}";
    }

    private const string UnsafeChars = "/\\:*?\"<>|";

    /// <summary>
    /// A file-system safe name, the same on every platform: no path separators, none of <c>: * ? " &lt; &gt; |</c>, no
    /// control characters, trimmed, at most <see cref="MaxNameBytes"/> bytes of UTF-8 (Linux allows 255 per name, and
    /// <c>.cbz</c> is added), cut between characters, never inside one.
    /// </summary>
    public static string SafeName(string title)
    {
        var builder = new StringBuilder(title.Length);
        foreach (var c in title)
        {
            builder.Append(UnsafeChars.Contains(c) || char.IsControl(c) ? '_' : c);
        }

        var name = builder.ToString().Trim().TrimEnd('.');
        if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes)
        {
            var bytes = 0;
            var length = 0;
            foreach (var rune in name.EnumerateRunes())
            {
                if (bytes + rune.Utf8SequenceLength > MaxNameBytes)
                {
                    break;
                }

                bytes += rune.Utf8SequenceLength;
                length += rune.Utf16SequenceLength;
            }

            name = name[..length].TrimEnd().TrimEnd('.');
        }

        return name.Length == 0 ? "gallery" : name;
    }

    /// <summary>The longest name in bytes of UTF-8: room for <c>.cbz</c> and <c>.part</c> under the 255 of Linux and ext4.</summary>
    public const int MaxNameBytes = 200;

    /// <summary>A short, file-system safe key of a content id (which may hold slashes).</summary>
    public static string Key(string contentId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(contentId)))[..16];

    protected override DownloadItem ToItem(GalleryDownload download)
    {
        var complete = download.State == BuiltInDownloadState.Completed;
        var properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = download.Folder,
            ["Category"] = download.Category,
            ["SavePath"] = download.SavePath,
        };
        if (complete)
        {
            properties["Size"] = (double)download.Bytes;
        }

        return new DownloadItem
        {
            Provider = Provider,
            ItemRef = download.ItemRef,
            Name = download.Folder,
            SavePath = download.SavePath,
            State = download.State.ToDownloadState(),
            Size = complete ? download.Bytes : null,
            Downloaded = download.Bytes,
            Error = download.Error,
            Files = [new DownloadFile($"{download.Folder}/{download.FileName}", complete ? download.Bytes : 0, complete ? 1 : Progress(download), Selected: true)],
            Properties = properties,
        };
    }

    protected override GalleryDownload WithCancelled(GalleryDownload download, DateTimeOffset updatedAt) =>
        download with { State = BuiltInDownloadState.Cancelled, UpdatedAt = updatedAt };

    private static double Progress(GalleryDownload download) =>
        download.PagesTotal is { } total and > 0 ? Math.Clamp((double)download.PagesDone / total, 0, 0.99) : 0;

    private static GalleryPayload Gallery(DownloadPayload payload) =>
        payload as GalleryPayload ?? throw new ArgumentException($"The gallery downloader cannot download {payload.GetType().Name}.", nameof(payload));
}
