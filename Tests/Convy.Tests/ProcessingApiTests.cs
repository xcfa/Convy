using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Convy.Controllers.External;
using Convy.Data.Context;
using Convy.Infrastructure.Helpers;
using Convy.Mcp;
using Convy.Middleware;
using Convy.PathExpressions.Mappings;
using Convy.Services.Downloaders.Gallery;
using Convy.Services.Downloads;
using Convy.Services.External;
using Convy.Services.Jobs;
using Convy.Services.Media;
using Convy.Services.Rules;
using Convy.Services.Security;
using Convy.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Convy.Tests;

public sealed class ProcessingApiTests : IAsyncLifetime
{
    private const string ApiKey = "test-processing-key-123";

    private SqliteConnection _sqlite = null!;
    private WebApplication _app = null!;
    private IJobStore _jobStore = null!;
    private StubFs _fs = null!;
    private HttpClient _client = null!;
    private HttpClient _unauthenticatedClient = null!;

    public async Task InitializeAsync()
    {
        _sqlite = new SqliteConnection("DataSource=:memory:");
        await _sqlite.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<ConvyDbContext>().UseSqlite(_sqlite).Options;
        await using (var db = new ConvyDbContext(dbOptions))
        {
            await db.Database.EnsureCreatedAsync();
        }

        _fs = new StubFs();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mcp:ApiKey"] = ApiKey,
            ["Jobs:processing_path"] = "/data/processing",
            ["Categories:music:description"] = "Music",
            ["Categories:other:description"] = "Other",
        });

        builder.Services
            .AddControllers()
            .AddApplicationPart(typeof(JobsApiController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        builder.Services.AddSingleton<IDbContextFactory<ConvyDbContext>>(new SharedDbFactory(dbOptions));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IRulesProvider>(new StubRules());
        builder.Services.AddSingleton<ISourceRegistry>(new StubRegistry());
        builder.Services.AddSingleton<IDownloaderResolver>(new DownloaderResolver([]));
        builder.Services.AddSingleton<IJobStore, EfJobStore>();
        builder.Services.AddSingleton<IJobEvents, NoOpEvents>();
        builder.Services.AddSingleton<JobTransitions>();
        builder.Services.AddSingleton<IFileSystemInspector>(_fs);
        builder.Services.AddSingleton<IFileLinker>(_fs);
        builder.Services.AddOptions<JobOptions>().Bind(builder.Configuration.GetSection(JobOptions.SectionName));
        builder.Services.AddOptions<CategoriesOptions>().Bind(builder.Configuration);
        builder.Services.AddOptions<GalleryOptions>().Bind(builder.Configuration.GetSection(GalleryOptions.SectionName));
        builder.Services.AddOptions<SearchOptions>().Bind(builder.Configuration.GetSection(SearchOptions.SectionName));
        builder.Services.AddOptions<McpOptions>().Bind(builder.Configuration.GetSection(McpOptions.SectionName));
        builder.Services.AddSingleton<JobQueryService>();
        builder.Services.AddSingleton<JobPreflightService>();
        builder.Services.AddSingleton<JobCommandService>();
        builder.Services.AddSingleton<JobService>();
        builder.Services.AddSingleton<CategoryCatalog>();
        builder.Services.AddSingleton<MediaCatalogService>();
        builder.Services.AddSingleton<IGalleryDownloadLookup>(new GalleryDownloadLookup());
        builder.Services.AddSingleton<GalleryApiService>();
        builder.Services.AddSingleton<ProcessingApiService>();
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton<McpApiKeyValidator>();
        builder.Services.AddConvyMcp(builder.Configuration);

        _app = builder.Build();
        _app.UseConvyApiKey();
        _app.MapConvyMcp();
        _app.MapControllers();
        await _app.StartAsync();

        _jobStore = _app.Services.GetRequiredService<IJobStore>();
        _unauthenticatedClient = _app.GetTestServer().CreateClient();
        _client = _app.GetTestServer().CreateClient();
        _client.DefaultRequestHeaders.Add("X-Api-Key", ApiKey);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        _unauthenticatedClient.Dispose();
        await _app.DisposeAsync();
        await _sqlite.DisposeAsync();
    }

    [Fact]
    public async Task UnauthenticatedRequestsReturn401()
    {
        var listResp = await _unauthenticatedClient.GetAsync("/api/v1/jobs?status=handed_off");
        Assert.Equal(HttpStatusCode.Unauthorized, listResp.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, listResp.Content.Headers.ContentType?.MediaType);

        var claimResp = await _unauthenticatedClient.PostAsJsonAsync("/api/v1/jobs/j_1/claim", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, claimResp.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, claimResp.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ListJobsFiltersByStatusAndReturns400OnInvalidStatus()
    {
        var j1 = await SeedJobAsync(JobStatus.HandedOff, destination: "/data/media/music");
        await SeedJobAsync(JobStatus.Completed, destination: null);

        var ok = await _client.GetAsync("/api/v1/jobs?status=handed_off&limit=10");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var rawJson = await ok.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(rawJson))
        {
            var jobEl = Assert.Single(doc.RootElement.GetProperty("jobs").EnumerateArray());
            // Verify REST v1 camelCase contract and omission of null properties.
            Assert.Equal(j1.JobId, jobEl.GetProperty("jobId").GetString());
            Assert.True(jobEl.TryGetProperty("createdAt", out _));
            Assert.False(jobEl.TryGetProperty("job_id", out _));
            Assert.False(jobEl.TryGetProperty("created_at", out _));
            Assert.False(jobEl.TryGetProperty("speedBytesPerSecond", out _));
            Assert.False(jobEl.TryGetProperty("downloadedBytes", out _));
            Assert.False(jobEl.TryGetProperty("error", out _));
            Assert.False(jobEl.TryGetProperty("releases", out _));
            Assert.DoesNotContain(jobEl.EnumerateObject(), p => p.Value.ValueKind == JsonValueKind.Null);
        }

        var body = JsonSerializer.Deserialize<ApiJobsListResponse>(rawJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(body);
        var only = Assert.Single(body.Jobs);
        Assert.Equal(j1.JobId, only.JobId);
        Assert.Equal("handed_off", only.Status);

        var bad = await _client.GetAsync("/api/v1/jobs?status=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, bad.Content.Headers.ContentType?.MediaType);
        var err = await bad.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("Unknown status", err.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task FullPostProcessingLifecycleClaimFailReclaimCompleteAndErrorStatusCodes()
    {
        var job = await SeedJobAsync(JobStatus.HandedOff, destination: "/data/media/music/Album");
        _fs.Directories.Add($"/data/processing/{job.JobId}");

        // 404 for unknown job
        var notFound = await _client.PostAsJsonAsync("/api/v1/jobs/j_9999/claim", new { });
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, notFound.Content.Headers.ContentType?.MediaType);
        var notFoundBody = await notFound.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("j_9999", notFoundBody.GetProperty("detail").GetString());

        // Claim -> 200 processing
        var claimResp = await _client.PostAsJsonAsync($"/api/v1/jobs/{job.JobId}/claim", new { });
        Assert.Equal(HttpStatusCode.OK, claimResp.StatusCode);
        var claimed = await claimResp.Content.ReadFromJsonAsync<ApiProcessingJobDto>();
        Assert.Equal("processing", claimed!.Status);

        // Duplicate claim without force -> 409 ProblemDetails
        var conflictResp = await _client.PostAsJsonAsync($"/api/v1/jobs/{job.JobId}/claim", new { });
        Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, conflictResp.Content.Headers.ContentType?.MediaType);
        var conflictBody = await conflictResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrWhiteSpace(conflictBody.GetProperty("detail").GetString()));

        // Force re-claim -> 200
        var forceResp = await _client.PostAsJsonAsync($"/api/v1/jobs/{job.JobId}/claim", new { force = true });
        Assert.Equal(HttpStatusCode.OK, forceResp.StatusCode);

        // Fail with empty error -> 400 ProblemDetails
        var emptyFailResp = await _client.PostAsJsonAsync($"/api/v1/jobs/{job.JobId}/fail", new { error = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, emptyFailResp.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, emptyFailResp.Content.Headers.ContentType?.MediaType);
        var emptyFailBody = await emptyFailResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("error", emptyFailBody.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);

        // Fail -> 200 processing_failed, cleanup default false
        var failResp = await _client.PostAsJsonAsync($"/api/v1/jobs/{job.JobId}/fail", new { error = "beets exit 1" });
        Assert.Equal(HttpStatusCode.OK, failResp.StatusCode);
        var failedRaw = await failResp.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(failedRaw))
        {
            Assert.True(doc.RootElement.TryGetProperty("cleanedUp", out var cleanedUpEl));
            Assert.False(cleanedUpEl.GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("cleaned_up", out _));
        }

        var failed = JsonSerializer.Deserialize<ApiProcessingActionResponse>(failedRaw, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("processing_failed", failed!.Job.Status);
        Assert.Equal("beets exit 1", failed.Job.Error);
        Assert.False(failed.CleanedUp);

        // Re-claim processing_failed -> 200 processing
        var reclaimResp = await _client.PostAsJsonAsync($"/api/v1/jobs/{job.JobId}/claim", new { });
        Assert.Equal(HttpStatusCode.OK, reclaimResp.StatusCode);

        // Complete -> 200 completed, cleanedUp true
        var completeResp = await _client.PostAsJsonAsync($"/api/v1/jobs/{job.JobId}/complete", new { });
        Assert.Equal(HttpStatusCode.OK, completeResp.StatusCode);
        var completed = await completeResp.Content.ReadFromJsonAsync<ApiProcessingActionResponse>();
        Assert.Equal("completed", completed!.Job.Status);
        Assert.Equal("/data/media/music/Album", completed.Job.Path);
        Assert.True(completed.CleanedUp);
        Assert.Contains($"/data/processing/{job.JobId}", _fs.DeletedDirectories);

        // Complete again -> 409
        var secondComplete = await _client.PostAsJsonAsync($"/api/v1/jobs/{job.JobId}/complete", new { });
        Assert.Equal(HttpStatusCode.Conflict, secondComplete.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, secondComplete.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ExistingGalleryGetEndpointRemainsUnchanged()
    {
        var job = await SeedJobAsync(JobStatus.HandedOff, destination: "/data/media/music");

        var resp = await _client.GetAsync($"/api/v1/jobs/{job.JobId}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var dto = await resp.Content.ReadFromJsonAsync<ApiJobDto>();
        Assert.NotNull(dto);
        Assert.Equal(job.JobId, dto.JobId);
        Assert.Equal("handed_off", dto.Status);

        var missing = await _client.GetAsync("/api/v1/jobs/j_99999");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, missing.Content.Headers.ContentType?.MediaType);
    }

    private async Task<JobRecord> SeedJobAsync(JobStatus status, string? destination)
    {
        var now = DateTimeOffset.UtcNow;
        var created = await _jobStore.CreateAsync(new JobRecord
        {
            Id = 0,
            Provider = DownloadProviders.QBittorrent,
            ItemRef = Guid.NewGuid().ToString("N"),
            Category = "music",
            Title = "API Test Album",
            Status = status,
            Rule = "music",
            Instruction = "Tag with beets.",
            TargetPath = "/data/processing/tmp",
            Destination = destination,
            LastProgressAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = status.IsTerminal() ? now : null,
        }, CancellationToken.None);

        var updated = created with { TargetPath = $"/data/processing/{created.JobId}" };
        Assert.True(await _jobStore.TryUpdateAsync(updated, status, CancellationToken.None));
        return updated;
    }

    private sealed class SharedDbFactory(DbContextOptions<ConvyDbContext> options) : IDbContextFactory<ConvyDbContext>
    {
        public ConvyDbContext CreateDbContext() => new(options);
    }

    private sealed class StubRules : IRulesProvider
    {
        public RulesSnapshot GetCurrent() => new(ConvyMappings.Empty, 1);
    }

    private sealed class StubRegistry : ISourceRegistry
    {
        public Task<IReadOnlyList<IContentSource>> GetSourcesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IContentSource>>([]);

        public bool TryGetSources(out IReadOnlyList<IContentSource> sources)
        {
            sources = [];
            return true;
        }

        public Task<IContentSource?> FindAsync(string id, CancellationToken ct) => Task.FromResult<IContentSource?>(null);
        public IReadOnlyList<SourceProviderError> ProviderErrors => [];
        public Task RefreshNowAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoOpEvents : IJobEvents
    {
        public Task PublishAsync(JobStatusChange change, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubFs : IFileSystemInspector, IFileLinker
    {
        public HashSet<string> Directories { get; } = new(StringComparer.Ordinal);
        public List<string> DeletedDirectories { get; } = [];

        public string GetRealPath(string path) => path.Replace('\\', '/');
        public Task<string?> GetMountIdAsync(string path, CancellationToken ct) => Task.FromResult<string?>("dev1");
        public long? GetAvailableFreeSpace(string path) => 100L * 1024 * 1024 * 1024;
        public bool DirectoryExists(string path) => Directories.Contains(path.Replace('\\', '/'));
        public bool Exists(string path) => false;
        public void Link(string source, string destination) { }
        public void CloneOrCopy(string source, string destination) { }
        public bool IsSameFile(string source, string destination) => false;

        public void DeleteDirectory(string path)
        {
            var norm = path.Replace('\\', '/').TrimEnd('/');
            DeletedDirectories.Add(norm);
            Directories.Remove(norm);
        }
    }
}
