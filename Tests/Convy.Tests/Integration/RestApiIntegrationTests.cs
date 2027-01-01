using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Convy.Data.Context;
using Convy.Data.Entities;
using Convy.Middleware;
using Convy.Services.Downloads;
using Convy.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Convy.Tests.Integration;

public sealed class RestApiIntegrationTests
{
    [Fact]
    public async Task RestV1AndUiEndpoints_VerifySerializationProblemDetailsChallengeAndRemovedRoutes()
    {
        var challengeId = Guid.NewGuid();
        var challengeUrl = new Uri("https://challenge.example/verify");
        var fakeSource = new TestGallerySource(challengeId, challengeUrl);

        await using var factory = new ConvyWebApplicationFactory(
            configureServices: services =>
            {
                services.RemoveAll<IDownloader>();
                services.AddSingleton<IDownloader, NoOpDownloader>();
                services.AddSingleton<ISourceProvider>(new StaticSourceProvider(fakeSource));
            });

        // Seed FileEntry (with null TorrentName) and JobEntry (with null Error/Rule/Destination) in SQLite.
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ConvyDbContext>>();
        int jobGroupId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.FileEntries.Add(new FileEntry
            {
                Provider = "fake",
                InfoHash = "abc123",
                FilePath = "/downloads/sample.mkv",
                TargetPath = "/media/movies/sample.mkv",
                TorrentName = null,
                LinkedDate = DateTimeOffset.UtcNow,
            });

            var now = DateTimeOffset.UtcNow;
            var job = new JobEntry
            {
                Provider = "fake",
                ItemRef = "item-1",
                Category = "movies",
                Title = "Sample Movie",
                Status = "completed",
                LastProgressAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                CompletedAt = now,
            };
            db.Jobs.Add(job);
            await db.SaveChangesAsync();

            job.GroupId = job.Id;
            jobGroupId = job.GroupId;
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateApiClient();

        // 1. GET /api/v1/sources — camelCase + omit null properties (message, defaultAgeRating)
        using (var res = await client.GetAsync("/api/v1/sources"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var sourceEl = Assert.Single(doc.RootElement.EnumerateArray(), e => e.GetProperty("id").GetString() == fakeSource.Id);
            Assert.Equal("Test Gallery", sourceEl.GetProperty("name").GetString());
            Assert.True(sourceEl.GetProperty("canSearch").GetBoolean());
            Assert.False(sourceEl.TryGetProperty("message", out _));
            Assert.False(sourceEl.TryGetProperty("defaultAgeRating", out _));
            AssertNoNullProperties(sourceEl);
        }

        // 2. GET /api/v1/sources/{id}/search — camelCase + omit null properties (nextPage, sizeBytes, fileCount, infoUrl)
        using (var res = await client.GetAsync($"/api/v1/sources/{fakeSource.Id}/search?q=hello"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.TryGetProperty("nextPage", out _));
            var item = Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal("c-1", item.GetProperty("contentId").GetString());
            Assert.Equal("Hello Gallery", item.GetProperty("title").GetString());
            Assert.False(item.TryGetProperty("sizeBytes", out _));
            Assert.False(item.TryGetProperty("fileCount", out _));
            Assert.False(item.TryGetProperty("infoUrl", out _));
            AssertNoNullProperties(doc.RootElement);
        }

        // 3. GET /api/v1/sources/{id}/search triggering challenge -> 403 RFC 7807 ProblemDetails with challengeUrl & challengeId
        using (var res = await client.GetAsync($"/api/v1/sources/{fakeSource.Id}/search?q=trigger-challenge"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal(ProblemDetailsWriter.MediaType, res.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(403, doc.RootElement.GetProperty("status").GetInt32());
            Assert.Contains("Bot check required", doc.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
            Assert.Equal(challengeUrl.AbsoluteUri, doc.RootElement.GetProperty("challengeUrl").GetString());
            Assert.Equal(challengeId.ToString(), doc.RootElement.GetProperty("challengeId").GetString());
        }

        // 4. GET /api/v1/jobs & GET /api/v1/jobs/{missing} — camelCase, omit nulls, 404 ProblemDetails
        using (var res = await client.GetAsync("/api/v1/jobs"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var jobs = doc.RootElement.GetProperty("jobs");
            var jobEl = Assert.Single(jobs.EnumerateArray());
            Assert.Equal($"j_{jobGroupId}", jobEl.GetProperty("jobId").GetString());
            Assert.Equal("completed", jobEl.GetProperty("status").GetString());
            AssertNoNullProperties(doc.RootElement);
        }

        using (var res = await client.GetAsync("/api/v1/jobs/j_999999"))
        {
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            Assert.Equal(ProblemDetailsWriter.MediaType, res.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(404, doc.RootElement.GetProperty("status").GetInt32());
        }

        // 5. GET /api/v1/files — camelCase + omit null torrentName
        using (var res = await client.GetAsync("/api/v1/files"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var fileEl = Assert.Single(doc.RootElement.EnumerateArray());
            Assert.Equal("abc123", fileEl.GetProperty("infoHash").GetString());
            Assert.Equal("/downloads/sample.mkv", fileEl.GetProperty("filePath").GetString());
            Assert.False(fileEl.TryGetProperty("torrentName", out _));
            AssertNoNullProperties(doc.RootElement);
        }

        // 6. /api/ui/* preserves explicit null values (checked before sync mutates storage.checked_at)
        using (var res = await client.GetAsync("/api/ui/me"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.TryGetProperty("name", out var nameEl));
            Assert.Equal(JsonValueKind.Null, nameEl.ValueKind);
        }

        using (var res = await client.GetAsync("/api/ui/status"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("sync").GetProperty("last_error").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("storage").GetProperty("checked_at").ValueKind);
        }

        using (var res = await client.GetAsync("/api/ui/jobs"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var jobEl = Assert.Single(doc.RootElement.GetProperty("jobs").EnumerateArray());
            Assert.True(jobEl.TryGetProperty("error", out var errorEl));
            Assert.Equal(JsonValueKind.Null, errorEl.ValueKind);
            Assert.True(jobEl.TryGetProperty("rule", out var ruleEl));
            Assert.Equal(JsonValueKind.Null, ruleEl.ValueKind);
        }

        // 7. /api/v1/sync, /api/v1/sync/queue, /api/v1/sync/trigger and /api/ui/sync X-Convy-UI enforcement
        using (var res = await client.GetAsync("/api/v1/sync"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.TryGetProperty("autoSyncEnabled", out _));
            Assert.True(doc.RootElement.TryGetProperty("intervalSeconds", out _));
            Assert.True(doc.RootElement.TryGetProperty("isSyncing", out _));
        }

        using (var res = await client.PostAsync("/api/v1/sync/queue", content: null))
        {
            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("Sync queued.", doc.RootElement.GetProperty("message").GetString());
        }

        using (var res = await client.PostAsync("/api/v1/sync/trigger", content: null))
        {
            Assert.True(
                res.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.Conflict,
                $"Expected 202 Accepted or 409 Conflict from /api/v1/sync/trigger, got {(int)res.StatusCode}");
        }

        using (var res = await client.PostAsync("/api/ui/sync", content: null))
        {
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(ProblemDetailsWriter.MediaType, res.Content.Headers.ContentType?.MediaType);
        }

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/ui/sync"))
        {
            req.Headers.Add("X-Convy-UI", "1");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        }

        // 8. Removed legacy routes return 404 NotFound
        using (var res = await client.GetAsync("/api/sources"))
        {
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        using (var res = await client.GetAsync("/api/jobs"))
        {
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        using (var res = await client.PostAsync("/sync", content: null))
        {
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }

    [Fact]
    public async Task CaptchaRelay_ReturnsProblemDetailsForUnconfiguredOwnProfileAndMalformedJson()
    {
        // Without Captcha:url/key configured -> 503 ProblemDetails
        await using (var unconfiguredFactory = new ConvyWebApplicationFactory())
        {
            using var client = unconfiguredFactory.CreateApiClient();
            using var res = await client.GetAsync("/api/captcha/challenges");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
            Assert.Equal(ProblemDetailsWriter.MediaType, res.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(503, doc.RootElement.GetProperty("status").GetInt32());
        }

        // With Captcha configured -> own profile is forbidden (403) and malformed JSON is 400 ProblemDetails
        await using (var configuredFactory = new ConvyWebApplicationFactory(new Dictionary<string, string?>
        {
            ["Captcha:url"] = "http://127.0.0.1:19999",
            ["Captcha:key"] = "captcha-secret",
            ["Captcha:profile"] = "convy",
        }))
        {
            using var client = configuredFactory.CreateApiClient();

            using (var res = await client.PostAsJsonAsync("/api/captcha/solve", new { profile = "example.com#convy", url = "https://example.com" }))
            {
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                Assert.Equal(ProblemDetailsWriter.MediaType, res.Content.Headers.ContentType?.MediaType);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(403, doc.RootElement.GetProperty("status").GetInt32());
            }

            using (var res = await client.PostAsync("/api/captcha/solve", new StringContent("{not-json", Encoding.UTF8, "application/json")))
            {
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.Equal(ProblemDetailsWriter.MediaType, res.Content.Headers.ContentType?.MediaType);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(400, doc.RootElement.GetProperty("status").GetInt32());
            }
        }
    }

    private static void AssertNoNullProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    Assert.True(
                        prop.Value.ValueKind != JsonValueKind.Null,
                        $"Unexpected explicit null property '{prop.Name}' in /api/v1 payload.");
                    AssertNoNullProperties(prop.Value);
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AssertNoNullProperties(item);
                }
                break;
        }
    }

    private sealed class StaticSourceProvider(IContentSource source) : ISourceProvider
    {
        public string Name => "test-provider";
        public Task<IReadOnlyList<IContentSource>> GetSourcesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<IContentSource>>([source]);
    }

    private sealed class TestGallerySource(Guid challengeId, Uri challengeUrl) : IGallerySource
    {
        public string Id => "test-gallery";
        public string Name => "Test Gallery";
        public Protocol Protocol => Protocol.Gallery;
        public SourceStatus Status => SourceStatus.Ok;
        public string? StatusMessage => null;

        public GalleryManifest Manifest { get; } = new()
        {
            Domains = ["gallery.example"],
            CanSearch = true,
            Languages = ["en"],
        };

        public async IAsyncEnumerable<ContentInfo> SearchAsync(
            SearchRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (string.Equals(request.Query, "trigger-challenge", StringComparison.Ordinal))
            {
                throw new SourceException(SourceErrorKind.Challenge, "Bot check required")
                {
                    ChallengeUrl = challengeUrl,
                    ChallengeId = challengeId.ToString(),
                };
            }

            yield return new ContentInfo
            {
                ContentId = "c-1",
                Title = "Hello Gallery",
                SizeBytes = null,
                FileCount = null,
                InfoUrl = null,
            };
            await Task.CompletedTask;
        }

        public Task<FileListing> ListFilesAsync(string contentId, CancellationToken cancellationToken)
            => Task.FromResult(new FileListing([]));

        public Task<DownloadPayload> ResolveAsync(string contentId, CancellationToken cancellationToken)
            => Task.FromResult<DownloadPayload>(new GalleryPayload(Id, contentId, "Hello Gallery"));

        public Task<ContentInfo?> ResolveUrlAsync(Uri url, CancellationToken cancellationToken)
            => Task.FromResult<ContentInfo?>(null);

        public Task<IReadOnlyList<GalleryPage>> GetPagesAsync(string contentId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<GalleryPage>>([]);

        public Task<Uri> GetImageUrlAsync(GalleryPage page, CancellationToken cancellationToken)
            => Task.FromResult(page.Url);

        public Task<GalleryImage> OpenImageAsync(Uri url, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class NoOpDownloader : IDownloader
    {
        public string Provider => "fake";
        public Protocol Protocol => Protocol.Torrent;

        public Task<string> AddAsync(DownloadPayload payload, FileSelection selection, AddOptions options, CancellationToken cancellationToken)
            => Task.FromResult("item-1");

        public string GetItemRef(DownloadPayload payload) => "item-1";
        public Task CancelAsync(string itemRef, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadItem>> GetItemsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<DownloadItem>>([]);
        public Task<DownloadItem?> GetItemAsync(string itemRef, CancellationToken cancellationToken)
            => Task.FromResult<DownloadItem?>(null);
        public Task<IReadOnlyList<string>> GetDownloadDirectoriesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> GetDownloadDirectoryAsync(AddOptions options, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);
    }
}
