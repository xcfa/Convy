using Convy.Infrastructure.Helpers;
using Convy.Services.Jobs;
using Convy.Services.Linking;
using Convy.Services.Placement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public sealed class FileLinkerRealFsTests : IDisposable
{
    private readonly string _root;

    public FileLinkerRealFsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "convy-linker-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void CloneOrCopyIsolatesStagedFileFromSourceModification()
    {
        var linker = new FileLinker();
        var src = Path.Combine(_root, "downloads", "Album", "track.txt");
        var dst = Path.Combine(_root, "processing", "j_1", "Album", "track.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        File.WriteAllText(src, "original-seeding-content");

        linker.CloneOrCopy(src, dst);

        Assert.True(File.Exists(dst));
        Assert.Equal("original-seeding-content", File.ReadAllText(dst));

        // Mutating the staged copy in place must never modify the seeding source file.
        File.WriteAllText(dst, "retagged-by-agent");
        Assert.Equal("original-seeding-content", File.ReadAllText(src));
        Assert.Equal("retagged-by-agent", File.ReadAllText(dst));
    }

    [Fact]
    public void DeleteDirectoryRemovesTreeAndIsIdempotent()
    {
        var linker = new FileLinker();
        var dir = Path.Combine(_root, "processing", "j_42");
        var nested = Path.Combine(dir, "1", "sub");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "file.bin"), "data");

        linker.DeleteDirectory(dir);
        Assert.False(Directory.Exists(dir));

        // Second call is a no-op.
        linker.DeleteDirectory(dir);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void StagePlannedSkipsExistingDestinationAndReportsMissingSource()
    {
        var linker = new FileLinker();
        var service = new FileLinkingService(linker, NullLogger<FileLinkingService>.Instance);
        var savePath = Path.Combine(_root, "downloads");
        var stagePath = Path.Combine(_root, "processing", "j_7");
        Directory.CreateDirectory(savePath);
        File.WriteAllText(Path.Combine(savePath, "a.flac"), "audio-a");

        // Pre-create b.flac at destination to verify idempotent recording without overwriting.
        Directory.CreateDirectory(stagePath);
        File.WriteAllText(Path.Combine(stagePath, "b.flac"), "already-staged");

        var links = PlacementPlanner.PlanLinks(["a.flac", "b.flac", "missing.flac"], stagePath, stripRoot: null);
        var outcome = service.StagePlanned(savePath, links);

        Assert.False(outcome.AllLinked);
        Assert.Equal(["a.flac", "b.flac"], outcome.NewlyLinked);
        Assert.Equal(["missing.flac"], outcome.Missing);
        Assert.Empty(outcome.Errors);
        Assert.Equal("audio-a", File.ReadAllText(Path.Combine(stagePath, "a.flac")));
        Assert.Equal("already-staged", File.ReadAllText(Path.Combine(stagePath, "b.flac")));
    }

    [Fact]
    public void MigrationsApplyCleanlyWithNoPendingModelChangesAndStoreProcessingFailedStatus()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Convy.Data.Context.ConvyDbContext>()
            .UseSqlite(connection)
            .Options;

        using var db = new Convy.Data.Context.ConvyDbContext(options);
        db.Database.Migrate();
        Assert.False(db.Database.HasPendingModelChanges());

        db.Jobs.Add(new Convy.Data.Entities.JobEntry
        {
            GroupId = 1,
            Provider = "qbittorrent",
            ItemRef = "abc",
            Category = "music",
            Title = "Album",
            Status = Convy.Services.Jobs.JobStatus.ProcessingFailed.ToName(),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            LastProgressAt = DateTimeOffset.UtcNow,
        });
        db.SaveChanges();

        var stored = db.Jobs.Single();
        Assert.Equal("processing_failed", stored.Status);
    }
}
