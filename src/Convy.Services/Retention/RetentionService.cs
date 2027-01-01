using Convy.Data.Context;
using Convy.Data.Entities;
using Convy.Services.Downloaders.Opds;
using Convy.Services.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Retention;

/// <summary>
/// Periodically purges expired search cache entries, old terminal OPDS/Gallery downloads,
/// old <see cref="FileEntry"/> records, and old terminal <see cref="JobEntry"/> groups from SQLite.
/// </summary>
public sealed class RetentionService(
    IDbContextFactory<ConvyDbContext> dbFactory,
    IOptionsMonitor<RetentionOptions> options,
    TimeProvider timeProvider,
    ILogger<RetentionService> logger) : IRetentionService
{
    private const int DeleteBatchSize = 500;

    private static readonly string[] TerminalDownloadStates =
    [
        OpdsDownloadState.Completed.ToString().ToLowerInvariant(),
        OpdsDownloadState.Failed.ToString().ToLowerInvariant(),
        OpdsDownloadState.Cancelled.ToString().ToLowerInvariant(),
    ];

    // ProcessingFailed is intentionally excluded: it can still be re-claimed for retry.
    private static readonly string[] EligibleTerminalJobStatusNames =
    [
        JobStatusNames.ToName(JobStatus.Completed),
        JobStatusNames.ToName(JobStatus.Failed),
        JobStatusNames.ToName(JobStatus.Cancelled),
    ];

    private static readonly HashSet<string> EligibleTerminalJobStatuses =
        new(EligibleTerminalJobStatusNames, StringComparer.OrdinalIgnoreCase);

    public async Task<RetentionRunResult> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        var current = options.CurrentValue;

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var (searchSessions, searchResults, fileListings) = await PurgeSearchCacheAsync(db, now, cancellationToken).ConfigureAwait(false);

        var opdsDownloads = 0;
        var galleryDownloads = 0;
        if (current.DownloadsRetentionDays > 0)
        {
            var downloadsCutoff = now.AddDays(-current.DownloadsRetentionDays);
            opdsDownloads = await PurgeOpdsDownloadsAsync(db, downloadsCutoff, cancellationToken).ConfigureAwait(false);
            galleryDownloads = await PurgeGalleryDownloadsAsync(db, downloadsCutoff, cancellationToken).ConfigureAwait(false);
        }

        var fileEntries = 0;
        if (current.FileEntriesRetentionDays > 0)
        {
            var fileEntriesCutoff = now.AddDays(-current.FileEntriesRetentionDays);
            fileEntries = await PurgeFileEntriesAsync(db, fileEntriesCutoff, cancellationToken).ConfigureAwait(false);
        }

        var jobs = 0;
        if (current.JobsRetentionDays > 0)
        {
            var jobsCutoff = now.AddDays(-current.JobsRetentionDays);
            jobs = await PurgeJobsAsync(db, jobsCutoff, cancellationToken).ConfigureAwait(false);
        }

        var result = new RetentionRunResult(
            searchSessions,
            searchResults,
            fileListings,
            opdsDownloads,
            galleryDownloads,
            fileEntries,
            jobs);

        if (result.TotalDeleted > 0)
        {
            logger.LogInformation(
                "Retention pass deleted {Total} rows (SearchSessions={SearchSessions}, SearchResults={SearchResults}, FileListings={FileListings}, OpdsDownloads={OpdsDownloads}, GalleryDownloads={GalleryDownloads}, FileEntries={FileEntries}, Jobs={Jobs}).",
                result.TotalDeleted,
                result.SearchSessions,
                result.SearchResults,
                result.FileListings,
                result.OpdsDownloads,
                result.GalleryDownloads,
                result.FileEntries,
                result.Jobs);
        }
        else
        {
            logger.LogDebug("Retention pass completed with 0 rows deleted.");
        }

        return result;
    }

    private static async Task<(int SearchSessions, int SearchResults, int FileListings)> PurgeSearchCacheAsync(
        ConvyDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var nowUnix = now.ToUnixTimeSeconds();
        var fileListings = await db.FileListings
            .Where(l => l.ExpiresAt <= nowUnix)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        var searchResults = await db.SearchResults
            .Where(r => r.ExpiresAt <= nowUnix)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        var searchSessions = await db.SearchSessions
            .Where(s => s.ExpiresAt <= nowUnix)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        return (searchSessions, searchResults, fileListings);
    }

    private static async Task<int> PurgeOpdsDownloadsAsync(
        ConvyDbContext db, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var candidates = await db.OpdsDownloads
            .AsNoTracking()
            .Where(d => TerminalDownloadStates.Contains(d.State))
            .Select(d => new { d.ItemRef, d.UpdatedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var expiredKeys = candidates
            .Where(d => d.UpdatedAt <= cutoff)
            .Select(d => d.ItemRef)
            .ToList();

        var deleted = 0;
        foreach (var batch in expiredKeys.Chunk(DeleteBatchSize))
        {
            deleted += await db.OpdsDownloads
                .Where(d => batch.Contains(d.ItemRef) && TerminalDownloadStates.Contains(d.State))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return deleted;
    }

    private static async Task<int> PurgeGalleryDownloadsAsync(
        ConvyDbContext db, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var candidates = await db.GalleryDownloads
            .AsNoTracking()
            .Where(d => TerminalDownloadStates.Contains(d.State))
            .Select(d => new { d.ItemRef, d.UpdatedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var expiredKeys = candidates
            .Where(d => d.UpdatedAt <= cutoff)
            .Select(d => d.ItemRef)
            .ToList();

        var deleted = 0;
        foreach (var batch in expiredKeys.Chunk(DeleteBatchSize))
        {
            deleted += await db.GalleryDownloads
                .Where(d => batch.Contains(d.ItemRef) && TerminalDownloadStates.Contains(d.State))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return deleted;
    }

    private static async Task<int> PurgeFileEntriesAsync(
        ConvyDbContext db, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var entries = await db.FileEntries
            .AsNoTracking()
            .Select(e => new { e.Provider, e.InfoHash, e.FilePath, e.TargetPath, e.LinkedDate })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var expired = entries
            .Where(e => e.LinkedDate <= cutoff)
            .ToList();

        var deleted = 0;
        foreach (var batch in expired.Chunk(DeleteBatchSize))
        {
            var stubs = batch.Select(e => new FileEntry
            {
                Provider = e.Provider,
                InfoHash = e.InfoHash,
                FilePath = e.FilePath,
                TargetPath = e.TargetPath,
            }).ToList();

            try
            {
                db.FileEntries.RemoveRange(stubs);
                deleted += await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                db.ChangeTracker.Clear();
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                foreach (var item in batch)
                {
                    deleted += await db.FileEntries
                        .Where(e => e.Provider == item.Provider
                            && e.InfoHash == item.InfoHash
                            && e.FilePath == item.FilePath
                            && e.TargetPath == item.TargetPath)
                        .ExecuteDeleteAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        return deleted;
    }

    private static async Task<int> PurgeJobsAsync(
        ConvyDbContext db, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var allJobs = await db.Jobs
            .AsNoTracking()
            .Select(j => new { j.GroupId, j.Status, j.CompletedAt, j.UpdatedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var expiredGroupIds = new List<int>();
        foreach (var group in allJobs.GroupBy(j => j.GroupId))
        {
            var allEligibleTerminal = true;
            var maxTimestamp = DateTimeOffset.MinValue;

            foreach (var job in group)
            {
                if (!EligibleTerminalJobStatuses.Contains(job.Status))
                {
                    allEligibleTerminal = false;
                    break;
                }

                var effectiveTime = job.CompletedAt ?? job.UpdatedAt;
                if (effectiveTime > maxTimestamp)
                {
                    maxTimestamp = effectiveTime;
                }
            }

            if (allEligibleTerminal && maxTimestamp <= cutoff)
            {
                expiredGroupIds.Add(group.Key);
            }
        }

        var deleted = 0;
        foreach (var batch in expiredGroupIds.Chunk(DeleteBatchSize))
        {
            deleted += await db.Jobs
                .Where(j => batch.Contains(j.GroupId)
                    && !db.Jobs.Any(other => other.GroupId == j.GroupId
                        && !EligibleTerminalJobStatusNames.Contains(other.Status)))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return deleted;
    }
}
