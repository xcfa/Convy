using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Convy.Data.Context;
using Convy.Infrastructure.Helpers;
using Convy.PathExpressions.Mappings;
using Convy.Services.Downloads;
using Convy.Services.Files;
using Convy.Services.Jobs;
using Convy.Services.Media;
using Convy.Services.Rules;
using Convy.Services.Security;
using Convy.Services.Webhooks;
using Convy.Sources;
using Convy.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace Convy.Tests.Mcp;

public sealed class McpServerTests : IAsyncLifetime
{
    private const string ApiKey = "test-mcp-key";

    private SqliteConnection _sqlite = null!;
    private WebApplication _app = null!;
    private StubSource _source = null!;
    private StubDownloader _downloader = null!;
    private StubRulesProvider _rules = null!;

    public async Task InitializeAsync()
    {
        (_app, _sqlite, _source, _downloader, _rules) = await StartServerAsync(includePreferences: true);
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        await _sqlite.DisposeAsync();
    }

    private static async Task<(WebApplication App, SqliteConnection Sqlite, StubSource Source, StubDownloader Downloader, StubRulesProvider Rules)> StartServerAsync(
        bool includePreferences)
    {
        var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();

        var source = new StubSource("prowlarr:1", "TrackerOne");
        var downloader = new StubDownloader();
        var rules = new StubRulesProvider(
            """
            rules:
              - name: movies
                condition: "Category == Movies"
                path: /data/media/movies
              - name: catchall
                condition: ""
                path: /data/media/other
              - name: dead_rule
                condition: "Category == Never"
                path: /data/media/dead
            """);

        var configValues = new Dictionary<string, string?>
        {
            ["Mcp:ApiKey"] = ApiKey,
            ["Mcp:task_ttl_min"] = "30",
            ["Mcp:task_poll_interval_ms"] = "150",
            ["Categories:movies:description"] = "Movies for Jellyfin",
            ["Categories:movies:path_hint"] = "Title (Year)",
            ["Categories:movies:qbittorrent_category"] = "Movies",
            ["Categories:movies:sources:0"] = "prowlarr:1",
            ["Categories:other:description"] = "Other media",
            ["Categories:other:qbittorrent_category"] = "Other",
            ["Search:batch_size"] = "2",
            ["Search:max_results"] = "20",
            ["Search:source_timeout_sec"] = "5",
            ["Files:metadata_timeout_sec"] = "5",
            ["Jobs:max_size_gb"] = "50",
            ["Jobs:downloader_query_timeout_sec"] = "2",
        };

        if (includePreferences)
        {
            configValues["Mcp:preferences"] = "Always prefer high-seeder complete releases.";
            configValues["Categories:movies:preferences"] = "Prefer 2160p HDR BDRip with Russian audio.";
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(configValues);

        builder.Services.AddDbContextFactory<ConvyDbContext>(o => o.UseSqlite(sqlite));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IRulesProvider>(rules);
        builder.Services.AddSingleton<IWebhookEventQueue, NoOpWebhookQueue>();
        builder.Services.AddSingleton<ISourceHealth, SourceHealthMonitor>();
        builder.Services.AddSingleton<ISourceProvider>(new StaticSourceProvider(source));
        builder.Services.AddSingleton<SourceRegistry>();
        builder.Services.AddSingleton<ISourceRegistry>(sp => sp.GetRequiredService<SourceRegistry>());

        builder.Services.AddSingleton<IDownloader>(downloader);
        builder.Services.AddSingleton<IDownloaderResolver, DownloaderResolver>();
        builder.Services.AddSingleton<IJobStore, EfJobStore>();
        builder.Services.AddSingleton<IJobEvents, NoOpJobEvents>();
        builder.Services.AddSingleton<JobTransitions>();
        builder.Services.AddSingleton<StubFileSystemInspector>();
        builder.Services.AddSingleton<IFileSystemInspector>(sp => sp.GetRequiredService<StubFileSystemInspector>());
        builder.Services.AddSingleton<IFileLinker>(sp => sp.GetRequiredService<StubFileSystemInspector>());
        builder.Services.AddOptions<JobOptions>().Bind(builder.Configuration.GetSection(JobOptions.SectionName));
        builder.Services.AddSingleton<JobQueryService>();
        builder.Services.AddSingleton<JobPreflightService>();
        builder.Services.AddSingleton<JobCommandService>();
        builder.Services.AddSingleton<JobService>();

        builder.Services.AddOptions<CategoriesOptions>().Bind(builder.Configuration);
        builder.Services.AddOptions<SearchOptions>().Bind(builder.Configuration.GetSection(SearchOptions.SectionName));
        builder.Services.AddOptions<FilesOptions>().Bind(builder.Configuration.GetSection(FilesOptions.SectionName));
        builder.Services.AddOptions<McpOptions>().Bind(builder.Configuration.GetSection(McpOptions.SectionName));

        builder.Services.AddSingleton<CategoryCatalog>();
        builder.Services.AddSingleton<ISearchCache, EfSearchCache>();
        builder.Services.AddSingleton<SearchService>();
        builder.Services.AddSingleton<FileListingService>(sp =>
        {
            var svc = new FileListingService(
                sp.GetRequiredService<ISearchCache>(),
                sp.GetRequiredService<ISourceRegistry>(),
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<FilesOptions>>(),
                sp.GetRequiredService<ILogger<FileListingService>>())
            {
                ProgressHeartbeatInterval = TimeSpan.FromMilliseconds(80),
            };
            return svc;
        });
        builder.Services.AddSingleton<MediaDownloadService>();
        builder.Services.AddSingleton<MediaCatalogService>();
        builder.Services.AddSingleton<McpApiKeyValidator>();
        builder.Services.AddConvyMcp(builder.Configuration);

        var app = builder.Build();

        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<ConvyDbContext>>().CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
        }

        app.MapConvyMcp();
        await app.StartAsync();

        return (app, sqlite, source, downloader, rules);
    }

    private Task<McpClient> CreateClientAsync(WebApplication? app = null, string? protocolVersion = null)
    {
        var server = (app ?? _app).GetTestServer();
        var httpClient = server.CreateClient();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(httpClient.BaseAddress!, McpEndpoint.Path),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["X-Api-Key"] = ApiKey,
                },
            },
            httpClient,
            ownsHttpClient: true);

        var options = protocolVersion is null ? null : new McpClientOptions { ProtocolVersion = protocolVersion };
        return McpClient.CreateAsync(transport, options);
    }

    [Fact]
    public async Task ToolsListExposesOutputSchemaTitleAnnotationsAndUnifiedDownloadSchema()
    {
        await using var client = await CreateClientAsync();
        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name, StringComparer.Ordinal);

        var expectedAnnotations = new Dictionary<string, (bool ReadOnly, bool Idempotent, bool Destructive, bool OpenWorld)>
        {
            ["get_categories"] = (true, true, false, false),
            ["get_sources"] = (true, true, false, false),
            ["get_jobs"] = (true, true, false, false),
            ["get_job"] = (true, true, false, false),
            ["get_pending_jobs"] = (true, true, false, false),
            ["claim_job"] = (false, false, false, false),
            ["complete_job"] = (false, false, false, false),
            ["fail_job"] = (false, false, false, false),
            ["list_files"] = (true, true, false, true),
            ["search"] = (true, false, false, true),
            ["search_next"] = (true, false, false, true),
            ["download"] = (false, false, true, true),
            ["cancel_job"] = (false, true, false, false),
        };

        Assert.Equal(expectedAnnotations.Count, tools.Count);

        foreach (var (name, expected) in expectedAnnotations)
        {
            Assert.True(tools.TryGetValue(name, out var tool), $"Missing tool '{name}'.");
            Assert.False(string.IsNullOrWhiteSpace(tool.ProtocolTool.Title), $"Tool '{name}' missing Title.");
            Assert.True(tool.ProtocolTool.OutputSchema.HasValue, $"Tool '{name}' missing OutputSchema.");
            Assert.Equal(JsonValueKind.Object, tool.ProtocolTool.OutputSchema!.Value.ValueKind);
            Assert.True(tool.ProtocolTool.OutputSchema.Value.TryGetProperty("properties", out _), $"Tool '{name}' OutputSchema has no properties.");

            var annotations = tool.ProtocolTool.Annotations;
            Assert.NotNull(annotations);
            Assert.Equal(expected.ReadOnly, annotations.ReadOnlyHint);
            Assert.Equal(expected.Idempotent, annotations.IdempotentHint);
            Assert.Equal(expected.Destructive, annotations.DestructiveHint);
            Assert.Equal(expected.OpenWorld, annotations.OpenWorldHint);
        }

        // download input schema must only expose category, releases, instruction (no top-level result_id/subpath/include/exclude)
        var downloadProps = tools["download"].ProtocolTool.InputSchema.GetProperty("properties");
        Assert.True(downloadProps.TryGetProperty("category", out _));
        Assert.True(downloadProps.TryGetProperty("releases", out _));
        Assert.True(downloadProps.TryGetProperty("instruction", out _));
        Assert.False(downloadProps.TryGetProperty("result_id", out _));
        Assert.False(downloadProps.TryGetProperty("subpath", out _));
        Assert.False(downloadProps.TryGetProperty("include", out _));
        Assert.False(downloadProps.TryGetProperty("exclude", out _));

        // IProgress parameters must not leak into tool input schemas
        Assert.False(tools["search"].ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("progress", out _));
        Assert.False(tools["search_next"].ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("progress", out _));
        Assert.False(tools["list_files"].ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("progress", out _));
    }

    [Fact]
    public async Task ToolSuccessPopulatesCompactContentAndNullPreservingStructuredContentAndJobLifecycle()
    {
        _source.Results["dune"] =
        [
            new ContentInfo
            {
                ContentId = "c1",
                Title = "Dune.2021.2160p.HDR",
                SizeBytes = null,
                FileCount = 1,
                DedupKey = "btih:dune1",
                Availability = new Availability(), // all null -> AvailabilityDto must be null, never {}
            },
        ];

        await using var client = await CreateClientAsync();

        var searchResult = await client.CallToolAsync(
            "search",
            new Dictionary<string, object?> { ["category"] = "movies", ["queries"] = new[] { "dune" } });

        Assert.NotEqual(true, searchResult.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(searchResult.Content)).Text;
        using var compactDoc = JsonDocument.Parse(text);
        var compactFirst = compactDoc.RootElement.GetProperty("results")[0];
        Assert.False(compactFirst.TryGetProperty("availability", out _)); // omitted in compact Content
        Assert.False(compactFirst.TryGetProperty("size_bytes", out _));   // omitted in compact Content

        Assert.True(searchResult.StructuredContent.HasValue);
        var structured = searchResult.StructuredContent!.Value;
        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name, StringComparer.Ordinal);
        var searchOutputSchema = tools["search"].ProtocolTool.OutputSchema!.Value;
        foreach (var reqProp in searchOutputSchema.GetProperty("required").EnumerateArray())
        {
            Assert.True(structured.TryGetProperty(reqProp.GetString()!, out _), $"StructuredContent missing required OutputSchema property '{reqProp.GetString()}'.");
        }

        Assert.Equal(JsonValueKind.Null, structured.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, structured.GetProperty("next_offset").ValueKind);
        var structuredFirst = structured.GetProperty("results")[0];
        Assert.Equal(JsonValueKind.Null, structuredFirst.GetProperty("availability").ValueKind);
        Assert.Equal(JsonValueKind.Null, structuredFirst.GetProperty("size_bytes").ValueKind);

        var resultId = structuredFirst.GetProperty("id").GetString()!;

        // Download using unified releases array
        var downloadResult = await client.CallToolAsync(
            "download",
            new Dictionary<string, object?>
            {
                ["category"] = "movies",
                ["releases"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["result_id"] = resultId,
                        ["subpath"] = "Dune (2021)",
                    },
                },
            });

        Assert.NotEqual(true, downloadResult.IsError);
        var jobId = downloadResult.StructuredContent!.Value.GetProperty("job_id").GetString()!;
        Assert.StartsWith("j_", jobId);

        // Fetch single job via get_job
        var getJobResult = await client.CallToolAsync(
            "get_job",
            new Dictionary<string, object?> { ["job_id"] = jobId });

        Assert.NotEqual(true, getJobResult.IsError);
        Assert.Equal(jobId, getJobResult.StructuredContent!.Value.GetProperty("job_id").GetString());
        Assert.Equal("movies", getJobResult.StructuredContent.Value.GetProperty("category").GetString());
    }

    [Fact]
    public async Task PostProcessingMcpToolsDriveClosedLoopAndReturnStructuredErrors()
    {
        var jobStore = _app.Services.GetRequiredService<IJobStore>();
        var now = DateTimeOffset.UtcNow;
        var seeded = await jobStore.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.QBittorrent,
            ItemRef = "mcp-pp-hash",
            Category = "movies",
            Title = "Handed Off Film",
            Status = JobStatus.HandedOff,
            Rule = "movies",
            Instruction = "Transcode subtitles.",
            TargetPath = "/data/processing/j_seed",
            Destination = "/data/media/movies/Handed Off Film",
            LastProgressAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        }, CancellationToken.None);

        await using var client = await CreateClientAsync();

        // get_pending_jobs lists handed_off job
        var pending = await client.CallToolAsync("get_pending_jobs", new Dictionary<string, object?>());
        Assert.NotEqual(true, pending.IsError);
        var jobs = pending.StructuredContent!.Value.GetProperty("jobs").EnumerateArray().ToList();
        Assert.Contains(jobs, j => j.GetProperty("job_id").GetString() == seeded.JobId);

        // claim_job -> processing
        var claimed = await client.CallToolAsync("claim_job", new Dictionary<string, object?> { ["job_id"] = seeded.JobId });
        Assert.NotEqual(true, claimed.IsError);
        Assert.Equal("processing", claimed.StructuredContent!.Value.GetProperty("status").GetString());

        // second claim without force -> invalid_state error
        var duplicate = await client.CallToolAsync("claim_job", new Dictionary<string, object?> { ["job_id"] = seeded.JobId });
        Assert.Equal(true, duplicate.IsError);
        Assert.Equal("invalid_state", duplicate.StructuredContent!.Value.GetProperty("code").GetString());

        // fail_job -> processing_failed
        var failed = await client.CallToolAsync("fail_job", new Dictionary<string, object?>
        {
            ["job_id"] = seeded.JobId,
            ["error"] = "subtitle tool failed",
        });
        Assert.NotEqual(true, failed.IsError);
        Assert.Equal("processing_failed", failed.StructuredContent!.Value.GetProperty("job").GetProperty("status").GetString());
        Assert.False(failed.StructuredContent.Value.GetProperty("cleaned_up").GetBoolean());

        // re-claim processing_failed -> processing, then complete_job -> completed
        var reclaimed = await client.CallToolAsync("claim_job", new Dictionary<string, object?> { ["job_id"] = seeded.JobId });
        Assert.NotEqual(true, reclaimed.IsError);
        Assert.Equal("processing", reclaimed.StructuredContent!.Value.GetProperty("status").GetString());

        var completed = await client.CallToolAsync("complete_job", new Dictionary<string, object?> { ["job_id"] = seeded.JobId });
        Assert.NotEqual(true, completed.IsError);
        Assert.Equal("completed", completed.StructuredContent!.Value.GetProperty("job").GetProperty("status").GetString());
        Assert.Equal("/data/media/movies/Handed Off Film", completed.StructuredContent.Value.GetProperty("job").GetProperty("path").GetString());

        // cancel_job on a handed_off job returns the post-processing cancellation note
        var handedOff2 = await jobStore.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.QBittorrent,
            ItemRef = "mcp-pp-cancel",
            Category = "movies",
            Title = "Cancelable Handed Off",
            Status = JobStatus.HandedOff,
            Instruction = "Do something.",
            TargetPath = "/data/processing/j_cancel",
            LastProgressAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        }, CancellationToken.None);

        var cancelled = await client.CallToolAsync("cancel_job", new Dictionary<string, object?> { ["job_id"] = handedOff2.JobId });
        Assert.NotEqual(true, cancelled.IsError);
        Assert.Equal("cancelled", cancelled.StructuredContent!.Value.GetProperty("status").GetString());
        Assert.Contains("seeding download was left untouched", cancelled.StructuredContent.Value.GetProperty("note").GetString());
    }

    [Fact]
    public async Task ToolErrorsReturnIsErrorAndStructuredErrorCode()
    {
        await using var client = await CreateClientAsync();

        var badCategory = await client.CallToolAsync(
            "search",
            new Dictionary<string, object?> { ["category"] = "nonexistent", ["queries"] = new[] { "x" } });

        Assert.True(badCategory.IsError);
        Assert.True(badCategory.StructuredContent.HasValue);
        Assert.Equal("unknown_category", badCategory.StructuredContent!.Value.GetProperty("code").GetString());
        Assert.Contains("nonexistent", badCategory.StructuredContent.Value.GetProperty("message").GetString());
        Assert.True(badCategory.StructuredContent.Value.GetProperty("details").TryGetProperty("available", out _));

        var missingJob = await client.CallToolAsync(
            "get_job",
            new Dictionary<string, object?> { ["job_id"] = "j_999" });

        Assert.True(missingJob.IsError);
        Assert.Equal("not_found", missingJob.StructuredContent!.Value.GetProperty("code").GetString());

        var badJobId = await client.CallToolAsync(
            "get_job",
            new Dictionary<string, object?> { ["job_id"] = "not-a-job" });

        Assert.True(badJobId.IsError);
        Assert.Equal("invalid_argument", badJobId.StructuredContent!.Value.GetProperty("code").GetString());

        var emptyReleases = await client.CallToolAsync(
            "download",
            new Dictionary<string, object?> { ["category"] = "movies", ["releases"] = Array.Empty<object>() });

        Assert.True(emptyReleases.IsError);
        Assert.Equal("invalid_argument", emptyReleases.StructuredContent!.Value.GetProperty("code").GetString());

        var nullReleaseEntry = await client.CallToolAsync(
            "download",
            new Dictionary<string, object?> { ["category"] = "movies", ["releases"] = new object?[] { null } });

        Assert.True(nullReleaseEntry.IsError);
        Assert.Equal("invalid_argument", nullReleaseEntry.StructuredContent!.Value.GetProperty("code").GetString());
    }

    [Fact]
    public async Task SearchAndListFilesStreamProgressNotificationsOverStatelessHttp()
    {
        _source.Results["matrix"] =
        [
            new ContentInfo
            {
                ContentId = "m1",
                Title = "The.Matrix.1999",
                SizeBytes = 1000,
                FileCount = 2,
                DedupKey = "btih:matrix1",
                Availability = new Availability { Seeders = 12 },
            },
        ];
        _source.ListingDelay = TimeSpan.FromMilliseconds(220);
        _source.Listing = new FileListing([new("movie.mkv", 990), new("subs.srt", 10)], null);

        await using var client = await CreateClientAsync();

        var searchProgress = new ConcurrentQueue<ProgressNotificationValue>();
        var searchRes = await client.CallToolAsync(
            "search",
            new Dictionary<string, object?> { ["category"] = "movies", ["queries"] = new[] { "matrix" } },
            progress: new SyncProgress<ProgressNotificationValue>(searchProgress.Enqueue));

        Assert.NotEqual(true, searchRes.IsError);
        Assert.True(searchProgress.Count >= 2, $"Expected >=2 search progress notifications, got {searchProgress.Count}.");

        var resultId = searchRes.StructuredContent!.Value.GetProperty("results")[0].GetProperty("id").GetString()!;

        var listProgress = new ConcurrentQueue<ProgressNotificationValue>();
        var listRes = await client.CallToolAsync(
            "list_files",
            new Dictionary<string, object?> { ["result_id"] = resultId },
            progress: new SyncProgress<ProgressNotificationValue>(listProgress.Enqueue));

        Assert.NotEqual(true, listRes.IsError);
        Assert.True(listProgress.Count >= 3, $"Expected start + heartbeat + completion progress notifications, got {listProgress.Count}.");
    }

    [Fact]
    public async Task ResourcesExposeCategoriesSourcesRulesAndJobsWithoutLeakingLocalPath()
    {
        _source.Results["alien"] =
        [
            new ContentInfo
            {
                ContentId = "a1",
                Title = "Alien.1979",
                SizeBytes = 500,
                FileCount = 1,
                DedupKey = "btih:alien1",
                Availability = new Availability { Seeders = 5 },
            },
        ];

        await using var client = await CreateClientAsync();

        var resources = await client.ListResourcesAsync();
        var uris = resources.Select(r => r.Uri).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("convy://categories", uris);
        Assert.Contains("convy://sources", uris);
        Assert.Contains("convy://rules", uris);

        var templates = await client.ListResourceTemplatesAsync();
        Assert.Contains(templates, t => t.UriTemplate == "convy://jobs/{id}");

        var catRead = await client.ReadResourceAsync("convy://categories");
        var catText = Assert.IsType<TextResourceContents>(Assert.Single(catRead.Contents)).Text;
        using var catDoc = JsonDocument.Parse(catText);
        Assert.Contains(catDoc.RootElement.GetProperty("categories").EnumerateArray(), c => c.GetProperty("id").GetString() == "movies");

        var srcRead = await client.ReadResourceAsync("convy://sources");
        var srcText = Assert.IsType<TextResourceContents>(Assert.Single(srcRead.Contents)).Text;
        using var srcDoc = JsonDocument.Parse(srcText);
        Assert.Contains(srcDoc.RootElement.GetProperty("sources").EnumerateArray(), s => s.GetProperty("id").GetString() == "prowlarr:1");

        var rulesRead = await client.ReadResourceAsync("convy://rules");
        var rulesText = Assert.IsType<TextResourceContents>(Assert.Single(rulesRead.Contents)).Text;
        Assert.DoesNotContain("rules.yaml", rulesText, StringComparison.OrdinalIgnoreCase);
        using var rulesDoc = JsonDocument.Parse(rulesText);
        Assert.Equal(1, rulesDoc.RootElement.GetProperty("version").GetInt64());
        var ruleItems = rulesDoc.RootElement.GetProperty("rules").EnumerateArray().ToList();
        Assert.Equal(3, ruleItems.Count);
        Assert.True(ruleItems[1].GetProperty("matches_everything").GetBoolean());
        Assert.True(ruleItems[2].GetProperty("unreachable").GetBoolean());

        // Start a job and read convy://jobs/{id}
        var searchRes = await client.CallToolAsync(
            "search",
            new Dictionary<string, object?> { ["category"] = "movies", ["queries"] = new[] { "alien" } });
        var resultId = searchRes.StructuredContent!.Value.GetProperty("results")[0].GetProperty("id").GetString()!;
        var dlRes = await client.CallToolAsync(
            "download",
            new Dictionary<string, object?>
            {
                ["category"] = "movies",
                ["releases"] = new[] { new Dictionary<string, object?> { ["result_id"] = resultId } },
            });
        var jobId = dlRes.StructuredContent!.Value.GetProperty("job_id").GetString()!;

        var jobRead = await client.ReadResourceAsync($"convy://jobs/{jobId}");
        var jobText = Assert.IsType<TextResourceContents>(Assert.Single(jobRead.Contents)).Text;
        using var jobDoc = JsonDocument.Parse(jobText);
        Assert.Equal(jobId, jobDoc.RootElement.GetProperty("job_id").GetString());

        // Unknown or malformed job id returns clean MCP error without stack trace
        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () => await client.ReadResourceAsync("convy://jobs/j_999"));
        Assert.Contains("not_found", ex.Message);
        Assert.DoesNotContain("Exception", ex.Message);

        var malformed = await Assert.ThrowsAsync<McpProtocolException>(async () => await client.ReadResourceAsync("convy://jobs/bad"));
        Assert.Contains("invalid_argument", malformed.Message);
    }

    [Fact]
    public async Task PromptsReflectLiveCategoriesRulesLimitsAndConfiguredPreferences()
    {
        await using var client = await CreateClientAsync();

        var prompts = await client.ListPromptsAsync();
        var names = prompts.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("convy_media_guide", names);
        Assert.Contains("convy_release_selection", names);

        var guide = await client.GetPromptAsync("convy_media_guide");
        var guideText = Assert.IsType<TextContentBlock>(Assert.Single(guide.Messages).Content).Text;
        Assert.Contains("movies", guideText);
        Assert.Contains("Title (Year)", guideText);
        Assert.Contains("Always prefer high-seeder complete releases.", guideText);
        Assert.Contains("Prefer 2160p HDR BDRip with Russian audio.", guideText);
        Assert.Contains("/data/media/movies", guideText);
        Assert.Contains("max_size_gb=50", guideText);

        var selection = await client.GetPromptAsync(
            "convy_release_selection",
            new Dictionary<string, object?> { ["category"] = "movies" });
        var selText = Assert.IsType<TextContentBlock>(Assert.Single(selection.Messages).Content).Text;
        Assert.Contains("Release Selection: `movies`", selText);
        Assert.Contains("Prefer 2160p HDR BDRip with Russian audio.", selText);

        // Also verify prompts render cleanly when preferences are omitted in configuration.yml
        var (noPrefApp, noPrefSqlite, _, _, _) = await StartServerAsync(includePreferences: false);
        try
        {
            await using var noPrefClient = await CreateClientAsync(noPrefApp);
            var noPrefGuide = await noPrefClient.GetPromptAsync("convy_media_guide");
            var noPrefText = Assert.IsType<TextContentBlock>(Assert.Single(noPrefGuide.Messages).Content).Text;
            Assert.Contains("No custom preferences are configured", noPrefText);
            Assert.Contains("movies", noPrefText);
        }
        finally
        {
            await noPrefApp.DisposeAsync();
            await noPrefSqlite.DisposeAsync();
        }
    }

    [Fact]
    public async Task McpTasksExecuteAndReturnResultsViaTasksGetUnderStatelessHttp()
    {
        _source.Results["interstellar"] =
        [
            new ContentInfo
            {
                ContentId = "i1",
                Title = "Interstellar.2014.2160p",
                SizeBytes = 2048,
                FileCount = 1,
                DedupKey = "btih:inter1",
                Availability = new Availability { Seeders = 42 },
            },
        ];

        await using var client = await CreateClientAsync(protocolVersion: "2026-07-28");

#pragma warning disable MCPEXP001
        var created = await client.CallToolAsTaskAsync(new CallToolRequestParams
        {
            Name = "search",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["category"] = JsonSerializer.SerializeToElement("movies"),
                ["queries"] = JsonSerializer.SerializeToElement(new[] { "interstellar" }),
            },
        });

        Assert.True(created.IsTask);
        Assert.NotNull(created.TaskCreated);
        Assert.False(string.IsNullOrWhiteSpace(created.TaskCreated!.TaskId));
        Assert.Equal(150, created.TaskCreated.PollIntervalMs);

        GetTaskResult state;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        do
        {
            state = await client.GetTaskAsync(created.TaskCreated.TaskId);
            if (state.Status is McpTaskStatus.Completed or McpTaskStatus.Failed or McpTaskStatus.Cancelled)
            {
                break;
            }

            await Task.Delay(30);
        }
        while (DateTime.UtcNow < deadline);

        var completed = Assert.IsType<CompletedTaskResult>(state);
        Assert.Equal(JsonValueKind.Object, completed.Result.ValueKind);
        var structured = completed.Result.GetProperty("structuredContent");
        Assert.Equal("Interstellar.2014.2160p", structured.GetProperty("results")[0].GetProperty("title").GetString());
#pragma warning restore MCPEXP001
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class StaticSourceProvider(params IContentSource[] sources) : ISourceProvider
    {
        public string Name => "static";
        public Task<IReadOnlyList<IContentSource>> GetSourcesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IContentSource>>(sources);
    }

    private sealed class StubSource(string id, string name) : IContentSource
    {
        public string Id => id;
        public string Name => name;
        public Protocol Protocol => Protocol.Torrent;
        public SourceStatus Status => SourceStatus.Ok;
        public string? StatusMessage => null;

        public Dictionary<string, List<ContentInfo>> Results { get; } = new(StringComparer.OrdinalIgnoreCase);
        public FileListing Listing { get; set; } = new([], null);
        public TimeSpan ListingDelay { get; set; }

        public async IAsyncEnumerable<ContentInfo> SearchAsync(
            SearchRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (Results.TryGetValue(request.Query, out var list))
            {
                foreach (var item in list)
                {
                    yield return item;
                }
            }
        }

        public async Task<FileListing> ListFilesAsync(string contentId, CancellationToken cancellationToken)
        {
            if (ListingDelay > TimeSpan.Zero)
            {
                await Task.Delay(ListingDelay, cancellationToken);
            }

            return Listing;
        }

        public Task<DownloadPayload> ResolveAsync(string contentId, CancellationToken cancellationToken) =>
            Task.FromResult<DownloadPayload>(new TorrentPayload(contentId, $"magnet:?xt=urn:btih:{contentId}", null));
    }

    private sealed class StubDownloader : IDownloader
    {
        public string Provider => DownloadProviders.QBittorrent;
        public Protocol Protocol => Protocol.Torrent;
        public Dictionary<string, DownloadItem> Items { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string GetItemRef(DownloadPayload payload) => ((TorrentPayload)payload).InfoHash;

        public Task<IReadOnlyList<DownloadItem>> GetItemsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DownloadItem>>(Items.Values.ToList());

        public Task<DownloadItem?> GetItemAsync(string itemRef, CancellationToken ct) =>
            Task.FromResult(Items.GetValueOrDefault(itemRef));

        public Task<string> AddAsync(DownloadPayload payload, FileSelection selection, AddOptions options, CancellationToken ct)
        {
            var hash = ((TorrentPayload)payload).InfoHash;
            Items[hash] = new DownloadItem
            {
                Provider = Provider,
                ItemRef = hash,
                Name = hash,
                SavePath = "/data/downloads",
                State = DownloadState.Queued,
                Size = 1000,
                Downloaded = 0,
                DownloadSpeed = 0,
                Properties = new Dictionary<string, object?> { ["Category"] = options.Category },
            };
            return Task.FromResult(hash);
        }

        public Task CancelAsync(string itemRef, CancellationToken ct)
        {
            Items.Remove(itemRef);
            return Task.CompletedTask;
        }

        public Task<string?> GetDownloadDirectoryAsync(AddOptions options, CancellationToken ct) =>
            Task.FromResult<string?>("/data/downloads");

        public Task<IReadOnlyList<string>> GetDownloadDirectoriesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["/data/downloads"]);
    }

    private sealed class StubRulesProvider(string yaml) : IRulesProvider
    {
        private readonly RulesSnapshot _snapshot = new(ConvyMappings.ParseYaml(yaml), version: 1);
        public RulesSnapshot GetCurrent() => _snapshot;
    }

    private sealed class NoOpWebhookQueue : IWebhookEventQueue
    {
        public void Enqueue(WebhookEvent webhookEvent) { }

        public Task EnqueueAsync(WebhookEvent webhookEvent, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoOpJobEvents : IJobEvents
    {
        public Task PublishAsync(JobStatusChange change, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubFileSystemInspector : IFileSystemInspector, IFileLinker
    {
        public string GetRealPath(string path) => path.Replace('\\', '/');
        public Task<string?> GetMountIdAsync(string path, CancellationToken cancellationToken) => Task.FromResult<string?>("dev1");
        public long? GetAvailableFreeSpace(string path) => 100L * 1024 * 1024 * 1024;
        public bool DirectoryExists(string path) => true;
        public bool Exists(string path) => false;
        public void Link(string source, string destination) { }
        public void CloneOrCopy(string source, string destination) { }
        public void DeleteDirectory(string path) { }
        public bool IsSameFile(string source, string destination) => false;
    }

    [Fact]
    public void SearchToolDescriptionDocumentsChallengeAndProperties()
    {
        var method = typeof(ConvyMcpTools).GetMethod(nameof(ConvyMcpTools.Search));
        Assert.NotNull(method);
        var description = method!
            .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), inherit: false)
            .OfType<System.ComponentModel.DescriptionAttribute>()
            .Single()
            .Description;

        Assert.Contains("challenge", description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("properties", description, StringComparison.OrdinalIgnoreCase);
    }
}
