using System.Text.Json;
using Convy.Data.Context;
using Convy.Data.Entities;
using Convy.Services.Downloaders.BuiltIn;
using Microsoft.EntityFrameworkCore;

namespace Convy.Services.Downloaders.Opds;

/// <summary>One file of a book download.</summary>
/// <param name="Name">File name inside the book's folder.</param>
/// <param name="Url">Download address.</param>
/// <param name="Size">Size the catalog announced, when known.</param>
/// <param name="Unzip">Store the single file inside the downloaded zip.</param>
/// <param name="Preference">Rank among the preferred formats, or <c>null</c>.</param>
/// <param name="Wanted">The file is to be downloaded.</param>
/// <param name="Done">The file is complete on disk.</param>
/// <param name="Bytes">Size on disk once done.</param>
/// <param name="Failed">The file failed for good (a fallback took its place).</param>
public sealed record OpdsDownloadFile(
    string Name, string Url, long? Size, bool Unzip, int? Preference, bool Wanted, bool Done = false, long Bytes = 0, bool Failed = false);

/// <summary>A book Convy downloads from an OPDS catalog.</summary>
public sealed record OpdsDownload : IBuiltInDownload
{
    public required string ItemRef { get; init; }
    public required string CatalogId { get; init; }
    public required string Folder { get; init; }
    public required string SavePath { get; init; }
    public string? Category { get; init; }
    public required IReadOnlyList<OpdsDownloadFile> Files { get; init; }
    public bool Fallback { get; init; }
    public required BuiltInDownloadState State { get; init; }
    public string? Error { get; init; }
    public int Attempts { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    public IEnumerable<OpdsDownloadFile> WantedFiles => Files.Where(f => f.Wanted);

    /// <summary>Whether the download is still to be worked on.</summary>
    public bool IsActive => State.IsActive();
}

/// <summary>Persistence of book downloads.</summary>
public interface IOpdsDownloadStore : IBuiltInDownloadStore<OpdsDownload>;

/// <summary>EF Core implementation of <see cref="IOpdsDownloadStore"/>.</summary>
public sealed class EfOpdsDownloadStore(IDbContextFactory<ConvyDbContext> dbFactory)
    : EfBuiltInDownloadStore<OpdsDownloadEntry, OpdsDownload>(dbFactory), IOpdsDownloadStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override DbSet<OpdsDownloadEntry> Set(ConvyDbContext db) => db.OpdsDownloads;

    protected override OpdsDownloadEntry CreateEntry(OpdsDownload download) => new()
    {
        ItemRef = download.ItemRef,
        CatalogId = download.CatalogId,
        Folder = download.Folder,
        SavePath = download.SavePath,
        FilesJson = "[]",
        State = BuiltInDownloadState.Queued.ToStorageName(),
    };

    protected override void Apply(OpdsDownload download, OpdsDownloadEntry entry)
    {
        entry.CatalogId = download.CatalogId;
        entry.Folder = download.Folder;
        entry.SavePath = download.SavePath;
        entry.Category = download.Category;
        entry.FilesJson = JsonSerializer.Serialize(download.Files, Json);
        entry.Fallback = download.Fallback;
    }

    protected override OpdsDownload ToDownload(OpdsDownloadEntry entry) => new()
    {
        ItemRef = entry.ItemRef,
        CatalogId = entry.CatalogId,
        Folder = entry.Folder,
        SavePath = entry.SavePath,
        Category = entry.Category,
        Files = JsonSerializer.Deserialize<List<OpdsDownloadFile>>(entry.FilesJson, Json) ?? [],
        Fallback = entry.Fallback,
        State = BuiltInDownloadStateExtensions.Parse(entry.State),
        Error = entry.Error,
        Attempts = entry.Attempts,
        NextAttemptAt = FromUnixSeconds(entry.NextAttemptAt),
        CreatedAt = entry.CreatedAt,
        UpdatedAt = entry.UpdatedAt,
    };
}
