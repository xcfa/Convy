using Convy.Data.Entities;
using Convy.Services.Downloaders.Gallery;
using Convy.Services.Downloaders.Opds;
using Convy.Services.Downloads;
using Convy.Services.Jobs;
using Convy.Services.Retention;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public sealed class RetentionOptionsValidationTests
{
    private readonly ValidateRetentionOptions _validator = new();

    [Fact]
    public void DefaultsAreValid()
    {
        var options = new RetentionOptions();
        Assert.Equal(TimeSpan.FromHours(6), options.RunInterval);
        Assert.Equal(30, options.JobsRetentionDays);
        Assert.Equal(30, options.DownloadsRetentionDays);
        Assert.Equal(90, options.FileEntriesRetentionDays);
        Assert.True(_validator.Validate(null, options).Succeeded);
    }

    [Fact]
    public void ZeroRetentionDaysAreValidToDisablePerTable()
    {
        var options = new RetentionOptions
        {
            RunInterval = TimeSpan.FromMinutes(10),
            JobsRetentionDays = 0,
            DownloadsRetentionDays = 0,
            FileEntriesRetentionDays = 0,
        };

        Assert.True(_validator.Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void RejectsNonPositiveRunInterval(int seconds)
    {
        var result = _validator.Validate(null, new RetentionOptions
        {
            RunInterval = TimeSpan.FromSeconds(seconds),
        });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("RunInterval", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-1, 30, 90, "JobsRetentionDays")]
    [InlineData(30, -1, 90, "DownloadsRetentionDays")]
    [InlineData(30, 30, -1, "FileEntriesRetentionDays")]
    public void RejectsNegativeRetentionDays(int jobs, int downloads, int fileEntries, string expectedField)
    {
        var result = _validator.Validate(null, new RetentionOptions
        {
            JobsRetentionDays = jobs,
            DownloadsRetentionDays = downloads,
            FileEntriesRetentionDays = fileEntries,
        });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains(expectedField, StringComparison.Ordinal));
    }
}

public sealed class RetentionServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeTime _time = new() { Now = new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero) };

    public void Dispose() => _db.Dispose();

    private RetentionService CreateService(MutableOptions<RetentionOptions> options) =>
        new(_db, options, _time, NullLogger<RetentionService>.Instance);

    [Fact]
    public async Task PurgesExpiredSearchCacheAndKeepsFreshRows()
    {
        var nowUnix = _time.Now.ToUnixTimeSeconds();
        await using (var db = _db.CreateDbContext())
        {
            db.SearchSessions.AddRange(
                new SearchSessionEntry { Id = "s-expired", Category = "movies", QueriesJson = "[]", SourcesJson = "[]", CreatedAt = nowUnix - 100, ExpiresAt = nowUnix },
                new SearchSessionEntry { Id = "s-fresh", Category = "movies", QueriesJson = "[]", SourcesJson = "[]", CreatedAt = nowUnix - 10, ExpiresAt = nowUnix + 60 });
            db.SearchResults.AddRange(
                new SearchResultEntry { Id = "r-expired", SearchId = "s-expired", Protocol = "torrent", Title = "Old", AvailabilityJson = "{}", SourcesJson = "[]", MatchedQueriesJson = "[]", SourceId = "src", ContentId = "c1", CreatedAt = nowUnix - 100, ExpiresAt = nowUnix - 1 },
                new SearchResultEntry { Id = "r-fresh", SearchId = "s-fresh", Protocol = "torrent", Title = "New", AvailabilityJson = "{}", SourcesJson = "[]", MatchedQueriesJson = "[]", SourceId = "src", ContentId = "c2", CreatedAt = nowUnix - 10, ExpiresAt = nowUnix + 60 });
            db.FileListings.AddRange(
                new FileListingEntry { ResultId = "r-expired", FilesJson = "[]", CreatedAt = nowUnix - 100, ExpiresAt = nowUnix - 5 },
                new FileListingEntry { ResultId = "r-fresh", FilesJson = "[]", CreatedAt = nowUnix - 10, ExpiresAt = nowUnix + 60 });
            await db.SaveChangesAsync();
        }

        var service = CreateService(new MutableOptions<RetentionOptions>(new RetentionOptions()));
        var result = await service.RunOnceAsync();

        Assert.Equal((1, 1, 1), (result.SearchSessions, result.SearchResults, result.FileListings));

        await using var verify = _db.CreateDbContext();
        Assert.Equal(["s-fresh"], await verify.SearchSessions.Select(s => s.Id).ToListAsync());
        Assert.Equal(["r-fresh"], await verify.SearchResults.Select(r => r.Id).ToListAsync());
        Assert.Equal(["r-fresh"], await verify.FileListings.Select(l => l.ResultId).ToListAsync());
    }

    [Fact]
    public async Task PurgesOldTerminalDownloadsAndPreservesActiveAndRecent()
    {
        var oldTime = _time.Now.AddDays(-35);
        var recentTime = _time.Now.AddDays(-5);

        await using (var db = _db.CreateDbContext())
        {
            db.OpdsDownloads.AddRange(
                MakeOpds("opds-old-completed", OpdsDownloadState.Completed, oldTime),
                MakeOpds("opds-old-failed", OpdsDownloadState.Failed, oldTime),
                MakeOpds("opds-old-cancelled", OpdsDownloadState.Cancelled, oldTime),
                MakeOpds("opds-old-queued", OpdsDownloadState.Queued, oldTime),
                MakeOpds("opds-old-downloading", OpdsDownloadState.Downloading, oldTime),
                MakeOpds("opds-old-retrying", OpdsDownloadState.Retrying, oldTime),
                MakeOpds("opds-recent-completed", OpdsDownloadState.Completed, recentTime));

            db.GalleryDownloads.AddRange(
                MakeGallery("gal-old-completed", GalleryDownloadState.Completed, oldTime),
                MakeGallery("gal-old-failed", GalleryDownloadState.Failed, oldTime),
                MakeGallery("gal-old-cancelled", GalleryDownloadState.Cancelled, oldTime),
                MakeGallery("gal-old-queued", GalleryDownloadState.Queued, oldTime),
                MakeGallery("gal-old-downloading", GalleryDownloadState.Downloading, oldTime),
                MakeGallery("gal-old-retrying", GalleryDownloadState.Retrying, oldTime),
                MakeGallery("gal-recent-completed", GalleryDownloadState.Completed, recentTime));

            await db.SaveChangesAsync();
        }

        var service = CreateService(new MutableOptions<RetentionOptions>(new RetentionOptions { DownloadsRetentionDays = 30 }));
        var result = await service.RunOnceAsync();

        Assert.Equal(3, result.OpdsDownloads);
        Assert.Equal(3, result.GalleryDownloads);

        await using var verify = _db.CreateDbContext();
        var remainingOpds = await verify.OpdsDownloads.Select(d => d.ItemRef).Order().ToListAsync();
        var remainingGallery = await verify.GalleryDownloads.Select(d => d.ItemRef).Order().ToListAsync();

        Assert.Equal(["opds-old-downloading", "opds-old-queued", "opds-old-retrying", "opds-recent-completed"], remainingOpds);
        Assert.Equal(["gal-old-downloading", "gal-old-queued", "gal-old-retrying", "gal-recent-completed"], remainingGallery);
    }

    [Fact]
    public async Task PurgesOldFileEntriesRespectingLocalOffsets()
    {
        // Cutoff is 2026-10-07T12:00:00Z - 90 days = 2026-07-09T12:00:00Z.
        // Local-offset instant BEFORE cutoff (14:00+05:00 == 09:00Z): must be deleted even though wall-clock time > 12:00.
        var oldWithPositiveOffset = new DateTimeOffset(2026, 7, 9, 14, 0, 0, TimeSpan.FromHours(5));
        // Local-offset instant AFTER cutoff (10:00-05:00 == 15:00Z): must be kept even though wall-clock time < 12:00.
        var recentWithNegativeOffset = new DateTimeOffset(2026, 7, 9, 10, 0, 0, TimeSpan.FromHours(-5));

        await using (var db = _db.CreateDbContext())
        {
            db.FileEntries.AddRange(
                new FileEntry { Provider = DownloadProviders.QBittorrent, InfoHash = "h1", FilePath = "/a/old.mkv", TargetPath = "/t/old.mkv", LinkedDate = oldWithPositiveOffset },
                new FileEntry { Provider = DownloadProviders.QBittorrent, InfoHash = "h2", FilePath = "/a/new.mkv", TargetPath = "/t/new.mkv", LinkedDate = recentWithNegativeOffset });
            await db.SaveChangesAsync();
        }

        var service = CreateService(new MutableOptions<RetentionOptions>(new RetentionOptions { FileEntriesRetentionDays = 90 }));
        var result = await service.RunOnceAsync();

        Assert.Equal(1, result.FileEntries);

        await using var verify = _db.CreateDbContext();
        var remaining = Assert.Single(await verify.FileEntries.ToListAsync());
        Assert.Equal("h2", remaining.InfoHash);
    }

    [Fact]
    public async Task PurgesJobsStrictlyByWholeGroupId()
    {
        var oldTime = _time.Now.AddDays(-40);
        var olderTime = _time.Now.AddDays(-50);
        var recentTime = _time.Now.AddDays(-5);

        await using (var db = _db.CreateDbContext())
        {
            db.Jobs.AddRange(
                // Group 1: single old completed release -> DELETE
                MakeJob(1, "item-1a", JobStatus.Completed, oldTime, oldTime),

                // Group 2: multi-release, all old terminal (one with null CompletedAt falling back to UpdatedAt) -> DELETE BOTH
                MakeJob(2, "item-2a", JobStatus.Completed, olderTime, olderTime),
                MakeJob(2, "item-2b", JobStatus.Failed, oldTime, null),

                // Group 3: multi-release, cancelled + completed, both old -> DELETE BOTH
                MakeJob(3, "item-3a", JobStatus.Cancelled, oldTime, oldTime),
                MakeJob(3, "item-3b", JobStatus.Completed, olderTime, olderTime),

                // Group 4: mixed active + old terminal -> KEEP BOTH
                MakeJob(4, "item-4a", JobStatus.Completed, olderTime, olderTime),
                MakeJob(4, "item-4b", JobStatus.Downloading, oldTime, null),

                // Group 5: multi-release, all terminal, but one sibling completed recently -> KEEP BOTH
                MakeJob(5, "item-5a", JobStatus.Completed, olderTime, olderTime),
                MakeJob(5, "item-5b", JobStatus.Completed, recentTime, recentTime),

                // Group 6: ProcessingFailed (can be retried) + old completed sibling -> KEEP BOTH
                MakeJob(6, "item-6a", JobStatus.Completed, olderTime, olderTime),
                MakeJob(6, "item-6b", JobStatus.ProcessingFailed, olderTime, olderTime),

                // Group 7: single failed release with null CompletedAt and recent UpdatedAt -> KEEP
                MakeJob(7, "item-7a", JobStatus.Failed, recentTime, null));

            await db.SaveChangesAsync();
        }

        var service = CreateService(new MutableOptions<RetentionOptions>(new RetentionOptions { JobsRetentionDays = 30 }));
        var result = await service.RunOnceAsync();

        // Groups 1 (1), 2 (2), and 3 (2) = 5 rows deleted.
        Assert.Equal(5, result.Jobs);

        await using var verify = _db.CreateDbContext();
        var remainingGroups = await verify.Jobs
            .GroupBy(j => j.GroupId)
            .Select(g => new { GroupId = g.Key, Count = g.Count() })
            .OrderBy(g => g.GroupId)
            .ToListAsync();

        Assert.Equal(4, remainingGroups.Count);
        Assert.Equal((4, 2), (remainingGroups[0].GroupId, remainingGroups[0].Count));
        Assert.Equal((5, 2), (remainingGroups[1].GroupId, remainingGroups[1].Count));
        Assert.Equal((6, 2), (remainingGroups[2].GroupId, remainingGroups[2].Count));
        Assert.Equal((7, 1), (remainingGroups[3].GroupId, remainingGroups[3].Count));
    }

    [Fact]
    public async Task ZeroRetentionDaysDisablesCleanupForEachTableAndMonitorReloadEnablesIt()
    {
        var oldTime = _time.Now.AddDays(-120);
        var nowUnix = _time.Now.ToUnixTimeSeconds();

        await using (var db = _db.CreateDbContext())
        {
            db.SearchSessions.Add(new SearchSessionEntry { Id = "s1", Category = "movies", QueriesJson = "[]", SourcesJson = "[]", CreatedAt = nowUnix - 100, ExpiresAt = nowUnix - 1 });
            db.OpdsDownloads.Add(MakeOpds("opds-1", OpdsDownloadState.Completed, oldTime));
            db.GalleryDownloads.Add(MakeGallery("gal-1", GalleryDownloadState.Completed, oldTime));
            db.FileEntries.Add(new FileEntry { Provider = DownloadProviders.QBittorrent, InfoHash = "h1", FilePath = "/a", TargetPath = "/b", LinkedDate = oldTime });
            db.Jobs.Add(MakeJob(1, "j1", JobStatus.Completed, oldTime, oldTime));
            await db.SaveChangesAsync();
        }

        var options = new MutableOptions<RetentionOptions>(new RetentionOptions
        {
            JobsRetentionDays = 0,
            DownloadsRetentionDays = 0,
            FileEntriesRetentionDays = 0,
        });
        var service = CreateService(options);

        var first = await service.RunOnceAsync();
        Assert.Equal(1, first.SearchSessions);
        Assert.Equal(0, first.OpdsDownloads);
        Assert.Equal(0, first.GalleryDownloads);
        Assert.Equal(0, first.FileEntries);
        Assert.Equal(0, first.Jobs);

        // Hot-reload retention days > 0 and verify all tables are purged on the next run.
        options.Update(new RetentionOptions
        {
            JobsRetentionDays = 30,
            DownloadsRetentionDays = 30,
            FileEntriesRetentionDays = 90,
        });

        var second = await service.RunOnceAsync();
        Assert.Equal(1, second.OpdsDownloads);
        Assert.Equal(1, second.GalleryDownloads);
        Assert.Equal(1, second.FileEntries);
        Assert.Equal(1, second.Jobs);
    }

    private static OpdsDownloadEntry MakeOpds(string itemRef, OpdsDownloadState state, DateTimeOffset updatedAt) => new()
    {
        ItemRef = itemRef,
        CatalogId = "cat",
        Folder = "Book",
        SavePath = "/data/opds/cat/book",
        FilesJson = "[]",
        State = state.ToString().ToLowerInvariant(),
        CreatedAt = updatedAt,
        UpdatedAt = updatedAt,
    };

    private static GalleryDownloadEntry MakeGallery(string itemRef, GalleryDownloadState state, DateTimeOffset updatedAt) => new()
    {
        ItemRef = itemRef,
        SourceId = "src",
        ContentId = itemRef,
        Title = "Gallery",
        Folder = "Gallery",
        FileName = "Gallery.cbz",
        SavePath = "/data/gallery/src/key",
        State = state.ToString().ToLowerInvariant(),
        CreatedAt = updatedAt,
        UpdatedAt = updatedAt,
    };

    private static JobEntry MakeJob(int groupId, string itemRef, JobStatus status, DateTimeOffset updatedAt, DateTimeOffset? completedAt) => new()
    {
        GroupId = groupId,
        Provider = DownloadProviders.QBittorrent,
        ItemRef = itemRef,
        Category = "movies",
        Title = $"Title {itemRef}",
        Status = JobStatusNames.ToName(status),
        LastProgressAt = updatedAt,
        CreatedAt = updatedAt,
        UpdatedAt = updatedAt,
        CompletedAt = completedAt,
    };
}
