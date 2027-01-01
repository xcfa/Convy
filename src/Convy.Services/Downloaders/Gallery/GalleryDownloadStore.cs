using Convy.Data.Context;
using Convy.Data.Entities;
using Convy.Services.Downloaders.BuiltIn;
using Microsoft.EntityFrameworkCore;

namespace Convy.Services.Downloaders.Gallery;

/// <summary>A gallery Convy downloads from a site source into a CBZ.</summary>
public sealed record GalleryDownload : IBuiltInDownload
{
    public required string ItemRef { get; init; }
    public required string SourceId { get; init; }
    public required string ContentId { get; init; }
    public required string Title { get; init; }
    public required string Folder { get; init; }
    public required string FileName { get; init; }
    public required string SavePath { get; init; }
    public string? Category { get; init; }
    public int? PagesTotal { get; init; }
    public int PagesDone { get; init; }
    public long Bytes { get; init; }
    public required BuiltInDownloadState State { get; init; }
    public string? Error { get; init; }
    public int Attempts { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>The archive's path once <see cref="State"/> is <see cref="BuiltInDownloadState.Completed"/>.</summary>
    public string ArchivePath => Path.Combine(SavePath, Folder, FileName);

    /// <summary>Where the pages are kept while downloading.</summary>
    public string WorkPath => Path.Combine(SavePath, ".pages");

    /// <summary>Whether the download is still to be worked on.</summary>
    public bool IsActive => State.IsActive();
}

/// <summary>Persistence of gallery downloads.</summary>
public interface IGalleryDownloadStore : IBuiltInDownloadStore<GalleryDownload>;

/// <summary>EF Core implementation of <see cref="IGalleryDownloadStore"/>.</summary>
public sealed class EfGalleryDownloadStore(IDbContextFactory<ConvyDbContext> dbFactory)
    : EfBuiltInDownloadStore<GalleryDownloadEntry, GalleryDownload>(dbFactory), IGalleryDownloadStore
{
    protected override DbSet<GalleryDownloadEntry> Set(ConvyDbContext db) => db.GalleryDownloads;

    protected override GalleryDownloadEntry CreateEntry(GalleryDownload download) => new()
    {
        ItemRef = download.ItemRef,
        SourceId = download.SourceId,
        ContentId = download.ContentId,
        Title = download.Title,
        Folder = download.Folder,
        FileName = download.FileName,
        SavePath = download.SavePath,
        State = BuiltInDownloadState.Queued.ToStorageName(),
    };

    protected override void Apply(GalleryDownload download, GalleryDownloadEntry entry)
    {
        entry.SourceId = download.SourceId;
        entry.ContentId = download.ContentId;
        entry.Title = download.Title;
        entry.Folder = download.Folder;
        entry.FileName = download.FileName;
        entry.SavePath = download.SavePath;
        entry.Category = download.Category;
        entry.PagesTotal = download.PagesTotal;
        entry.PagesDone = download.PagesDone;
        entry.Bytes = download.Bytes;
    }

    protected override GalleryDownload ToDownload(GalleryDownloadEntry entry) => new()
    {
        ItemRef = entry.ItemRef,
        SourceId = entry.SourceId,
        ContentId = entry.ContentId,
        Title = entry.Title,
        Folder = entry.Folder,
        FileName = entry.FileName,
        SavePath = entry.SavePath,
        Category = entry.Category,
        PagesTotal = entry.PagesTotal,
        PagesDone = entry.PagesDone,
        Bytes = entry.Bytes,
        State = BuiltInDownloadStateExtensions.Parse(entry.State),
        Error = entry.Error,
        Attempts = entry.Attempts,
        NextAttemptAt = FromUnixSeconds(entry.NextAttemptAt),
        CreatedAt = entry.CreatedAt,
        UpdatedAt = entry.UpdatedAt,
    };
}
