using Convy.PathExpressions.Mappings;
using Convy.Services.Downloads;
using Convy.Services.Jobs;
using Convy.Services.Rules;
using Convy.Services.Storage;
using Convy.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Convy.Services.Tests;

public class StorageLayoutValidatorTests
{
    private readonly FakeFileSystem _fs = new();
    private readonly StorageLayoutStatus _status = new();
    private readonly FakeTime _time = new();

    private StorageLayoutValidator CreateValidator(
        JobOptions? jobOptions = null,
        params IDownloader[] downloaders)
    {
        return new StorageLayoutValidator(
            new DownloaderResolver(downloaders),
            _fs,
            _status,
            new StaticOptions<JobOptions>(jobOptions ?? new JobOptions()),
            _time,
            NullLogger<StorageLayoutValidator>.Instance);
    }

    [Fact]
    public async Task SkipsRulesIncompatibleWithDownloaderProvider()
    {
        var qbit = new FakeDownloader(DownloadProviders.QBittorrent, Protocol.Torrent)
        {
            DownloadDirectory = "/data/qbit",
        };
        var opds = new FakeDownloader(DownloadProviders.Opds)
        {
            DownloadDirectory = "/data/opds",
        };

        _fs.Directories.Add("/data/qbit");
        _fs.Directories.Add("/data/opds");
        _fs.Mounts["/data/qbit"] = "mount-qbit";
        _fs.Mounts["/data/movies"] = "mount-qbit";
        _fs.Mounts["/data/opds"] = "mount-opds";
        _fs.Mounts["/data/books"] = "mount-opds";

        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - name: movies
                condition: Provider == qbittorrent
                path: /data/movies
              - name: books
                condition: Provider == "opds"
                path: /data/books
            """);

        var validator = CreateValidator(downloaders: [qbit, opds]);
        var allChecked = await validator.ValidateAsync(new RulesSnapshot(mappings, 1), CancellationToken.None);

        Assert.True(allChecked);
        Assert.Empty(_status.Problems);
    }

    [Fact]
    public async Task ReportsMismatchForRuleMatchingDownloaderProvider()
    {
        var qbit = new FakeDownloader(DownloadProviders.QBittorrent, Protocol.Torrent)
        {
            DownloadDirectory = "/data/qbit",
        };
        var opds = new FakeDownloader(DownloadProviders.Opds)
        {
            DownloadDirectory = "/data/opds",
        };

        _fs.Directories.Add("/data/qbit");
        _fs.Directories.Add("/data/opds");
        _fs.Mounts["/data/qbit"] = "mount-qbit";
        _fs.Mounts["/data/opds"] = "mount-opds";
        _fs.Mounts["/data/books"] = "mount-other";

        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - name: books
                condition: Provider == opds
                path: /data/books
            """);

        var validator = CreateValidator(downloaders: [qbit, opds]);
        await validator.ValidateAsync(new RulesSnapshot(mappings, 1), CancellationToken.None);

        var problem = Assert.Single(_status.Problems);
        Assert.Contains("books", problem);
        Assert.Contains(DownloadProviders.Opds, problem);
        Assert.DoesNotContain(DownloadProviders.QBittorrent, problem);
    }

    [Fact]
    public async Task ChecksUnscopedAndDisjunctiveRulesAgainstAllDownloaders()
    {
        var qbit = new FakeDownloader(DownloadProviders.QBittorrent, Protocol.Torrent)
        {
            DownloadDirectory = "/data/qbit",
        };
        var opds = new FakeDownloader(DownloadProviders.Opds)
        {
            DownloadDirectory = "/data/opds",
        };

        _fs.Directories.Add("/data/qbit");
        _fs.Directories.Add("/data/opds");
        _fs.Mounts["/data/qbit"] = "mount-qbit";
        _fs.Mounts["/data/opds"] = "mount-opds";
        _fs.Mounts["/data/shared"] = "mount-other";

        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - name: maybe-books
                condition: Provider == opds || Category == books
                path: /data/shared
            """);

        var validator = CreateValidator(downloaders: [qbit, opds]);
        await validator.ValidateAsync(new RulesSnapshot(mappings, 1), CancellationToken.None);

        Assert.Equal(2, _status.Problems.Count);
        Assert.Contains(_status.Problems, p => p.Contains(DownloadProviders.QBittorrent));
        Assert.Contains(_status.Problems, p => p.Contains(DownloadProviders.Opds));
    }

    [Fact]
    public async Task ChecksProcessingPathAgainstAllDownloaders()
    {
        var opds = new FakeDownloader(DownloadProviders.Opds)
        {
            DownloadDirectory = "/data/opds",
        };

        _fs.Directories.Add("/data/opds");
        _fs.Mounts["/data/opds"] = "mount-opds";
        _fs.Mounts["/data/processing"] = "mount-other";

        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - name: torrents-only
                condition: Provider == qbittorrent
                path: /data/other-mount
            """);

        var validator = CreateValidator(
            new JobOptions { ProcessingPath = "/data/processing" },
            opds);
        await validator.ValidateAsync(new RulesSnapshot(mappings, 1), CancellationToken.None);

        var problem = Assert.Single(_status.Problems);
        Assert.Contains("jobs.processing_path", problem);
        Assert.Contains(DownloadProviders.Opds, problem);
    }
}
