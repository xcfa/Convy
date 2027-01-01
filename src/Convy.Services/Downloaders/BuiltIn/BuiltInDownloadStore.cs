using Convy.Data.Context;
using Convy.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Convy.Services.Downloaders.BuiltIn;

/// <summary>Common domain model contract for a download managed by a built-in downloader.</summary>
public interface IBuiltInDownload
{
    string ItemRef { get; }
    BuiltInDownloadState State { get; }
    string? Error { get; }
    int Attempts { get; }
    DateTimeOffset? NextAttemptAt { get; }
    DateTimeOffset CreatedAt { get; }
    DateTimeOffset UpdatedAt { get; }

    /// <summary>Whether the download is still to be worked on.</summary>
    bool IsActive => State.IsActive();
}

/// <summary>Persistence contract for a built-in downloader.</summary>
public interface IBuiltInDownloadStore<TDownload>
    where TDownload : class, IBuiltInDownload
{
    Task<TDownload?> GetAsync(string itemRef, CancellationToken cancellationToken);

    Task<IReadOnlyList<TDownload>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Creates the download or replaces the stored one, whatever its state.</summary>
    Task SaveAsync(TDownload download, CancellationToken cancellationToken);

    /// <summary>
    /// Saves <paramref name="download"/> only if the stored state is still <paramref name="expected"/>;
    /// <c>false</c> when another writer (a cancellation) got there first.
    /// </summary>
    Task<bool> TryUpdateAsync(TDownload download, BuiltInDownloadState expected, CancellationToken cancellationToken);
}

/// <summary>
/// Shared EF Core store implementation for built-in downloaders, providing optimistic concurrency on
/// <see cref="IBuiltInDownloadEntry.State"/> over each downloader's own database table.
/// </summary>
public abstract class EfBuiltInDownloadStore<TEntry, TDownload> : IBuiltInDownloadStore<TDownload>
    where TEntry : class, IBuiltInDownloadEntry
    where TDownload : class, IBuiltInDownload
{
    private readonly IDbContextFactory<ConvyDbContext> _dbFactory;

    protected EfBuiltInDownloadStore(IDbContextFactory<ConvyDbContext> dbFactory) => _dbFactory = dbFactory;

    public async Task<TDownload?> GetAsync(string itemRef, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entry = await Set(db).AsNoTracking()
            .FirstOrDefaultAsync(d => d.ItemRef == itemRef, cancellationToken)
            .ConfigureAwait(false);
        return entry is null ? null : ToDownload(entry);
    }

    public async Task<IReadOnlyList<TDownload>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entries = await Set(db).AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return entries.Select(ToDownload).ToList();
    }

    public async Task SaveAsync(TDownload download, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var set = Set(db);
        var entry = await set
            .FirstOrDefaultAsync(d => d.ItemRef == download.ItemRef, cancellationToken)
            .ConfigureAwait(false);

        if (entry is null)
        {
            entry = CreateEntry(download);
            set.Add(entry);
        }

        ApplyCommon(download, entry);
        Apply(download, entry);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryUpdateAsync(TDownload download, BuiltInDownloadState expected, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entry = await Set(db)
            .FirstOrDefaultAsync(d => d.ItemRef == download.ItemRef, cancellationToken)
            .ConfigureAwait(false);

        if (entry is null || entry.State != expected.ToStorageName())
        {
            return false;
        }

        ApplyCommon(download, entry);
        Apply(download, entry);
        try
        {
            // State is a concurrency token: the UPDATE only applies if nobody changed it since the read.
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    protected abstract DbSet<TEntry> Set(ConvyDbContext db);

    protected abstract TEntry CreateEntry(TDownload download);

    protected abstract void Apply(TDownload download, TEntry entry);

    protected abstract TDownload ToDownload(TEntry entry);

    protected static DateTimeOffset? FromUnixSeconds(long? seconds) =>
        seconds is { } at ? DateTimeOffset.FromUnixTimeSeconds(at) : null;

    private static void ApplyCommon(TDownload download, TEntry entry)
    {
        entry.State = download.State.ToStorageName();
        entry.Error = download.Error;
        entry.Attempts = download.Attempts;
        entry.NextAttemptAt = download.NextAttemptAt?.ToUnixTimeSeconds();
        entry.CreatedAt = download.CreatedAt;
        entry.UpdatedAt = download.UpdatedAt;
    }
}
