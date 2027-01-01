using Convy.Data.Context;
using Convy.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Convy.Services.Files;

/// <summary>EF Core implementation of <see cref="IFileEntryStore"/>.</summary>
public sealed class EfFileEntryStore : IFileEntryStore
{
    private readonly IDbContextFactory<ConvyDbContext> _dbFactory;

    public EfFileEntryStore(IDbContextFactory<ConvyDbContext> dbFactory) => _dbFactory = dbFactory;

    public async Task<HashSet<string>> GetLinkedPathsAsync(
        string provider, string infoHash, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var paths = await db.FileEntries
            .AsNoTracking()
            .Where(x => x.Provider == provider && x.InfoHash == infoHash)
            .Select(x => x.FilePath)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return paths.ToHashSet();
    }

    public async Task<HashSet<(string FilePath, string TargetPath)>> GetLinkedTargetsAsync(
        string provider, string infoHash, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var targets = await db.FileEntries
            .AsNoTracking()
            .Where(x => x.Provider == provider && x.InfoHash == infoHash)
            .Select(x => new { x.FilePath, x.TargetPath })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return targets.Select(x => (x.FilePath, x.TargetPath)).ToHashSet();
    }

    public void AddRange(ConvyDbContext db, IEnumerable<FileEntry> entries) =>
        db.FileEntries.AddRange(entries);
}
