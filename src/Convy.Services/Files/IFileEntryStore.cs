using Convy.Data.Context;
using Convy.Data.Entities;

namespace Convy.Services.Files;

/// <summary>
/// Persistence boundary for linked file records (<see cref="FileEntry"/>). Reads run on
/// their own context; writes attach to a caller-owned <see cref="ConvyDbContext"/> so they
/// can commit atomically with job and download-state updates.
/// </summary>
public interface IFileEntryStore
{
    /// <summary>Relative file paths already recorded for the item.</summary>
    Task<HashSet<string>> GetLinkedPathsAsync(string provider, string infoHash, CancellationToken cancellationToken);

    /// <summary>Pairs of (relative source path, target path) already recorded for the item.</summary>
    Task<HashSet<(string FilePath, string TargetPath)>> GetLinkedTargetsAsync(
        string provider, string infoHash, CancellationToken cancellationToken);

    /// <summary>Stages new <see cref="FileEntry"/> rows on <paramref name="db"/> without saving.</summary>
    void AddRange(ConvyDbContext db, IEnumerable<FileEntry> entries);
}
