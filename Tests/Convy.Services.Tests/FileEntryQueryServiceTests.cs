using Convy.Data.Entities;
using Convy.Services.Files;

namespace Convy.Services.Tests;

public class FileEntryQueryServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly FileEntryQueryService _service;

    public FileEntryQueryServiceTests()
    {
        _service = new FileEntryQueryService(_db);
    }

    public void Dispose() => _db.Dispose();

    private async Task SeedAsync(params FileEntry[] entries)
    {
        await using var ctx = _db.CreateDbContext();
        ctx.FileEntries.AddRange(entries);
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task FiltersByProviderCaseInsensitivelyAndProjectsProvider()
    {
        var now = new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero);
        await SeedAsync(
            new FileEntry
            {
                Provider = "qbittorrent",
                InfoHash = "hash-1",
                FilePath = "/downloads/movie.mkv",
                TargetPath = "/media/movies/movie.mkv",
                TorrentName = "Movie",
                LinkedDate = now,
            },
            new FileEntry
            {
                Provider = "opds",
                InfoHash = "book-1",
                FilePath = "/opds/book.epub",
                TargetPath = "/media/books/book.epub",
                TorrentName = "Book",
                LinkedDate = now.AddMinutes(1),
            });

        var result = await _service.QueryAsync(
            new FileEntryFilter { Provider = "  OPDS " },
            CancellationToken.None);

        var entry = Assert.Single(result);
        Assert.Equal("opds", entry.Provider);
        Assert.Equal("book-1", entry.InfoHash);
        Assert.Equal("/media/books/book.epub", entry.TargetPath);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmptyOrWhitespaceProviderReturnsAllProviders(string? providerFilter)
    {
        var now = new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero);
        await SeedAsync(
            new FileEntry
            {
                Provider = "qbittorrent",
                InfoHash = "hash-1",
                FilePath = "/downloads/movie.mkv",
                TargetPath = "/media/movies/movie.mkv",
                LinkedDate = now,
            },
            new FileEntry
            {
                Provider = "slskd",
                InfoHash = "album-1",
                FilePath = "/slskd/track.flac",
                TargetPath = "/media/music/track.flac",
                LinkedDate = now.AddMinutes(1),
            });

        var result = await _service.QueryAsync(
            new FileEntryFilter { Provider = providerFilter },
            CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.Equal(["slskd", "qbittorrent"], result.Select(e => e.Provider).ToArray());
    }
}
