using System.Net;
using System.Text.Json;
using Convy.Mcp;
using Convy.Middleware;
using Convy.Services.Diagnostics;
using Convy.Services.Ui;
using Convy.Ui;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Convy.Tests.Integration;

public sealed class McpAndSseIntegrationTests
{
    [Fact]
    public async Task McpEndpoint_FullHost_SupportsDiscoveryAndToolInvocationOverHttp()
    {
        await using var factory = new ConvyWebApplicationFactory();
        using var httpClient = factory.CreateClient();

        // Unauthenticated request is rejected before MCP transport handles it.
        using (var unauth = await httpClient.PostAsync(McpEndpoint.Path, new StringContent("{}")))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
            Assert.Equal(ProblemDetailsWriter.MediaType, unauth.Content.Headers.ContentType?.MediaType);
        }

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(httpClient.BaseAddress!, McpEndpoint.Path),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["X-Api-Key"] = ConvyWebApplicationFactory.DefaultApiKey,
                },
            },
            httpClient,
            ownsHttpClient: false);

        await using var mcpClient = await McpClient.CreateAsync(transport);

        var tools = await mcpClient.ListToolsAsync();
        var toolNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("get_categories", toolNames);
        Assert.Contains("get_sources", toolNames);
        Assert.Contains("get_jobs", toolNames);
        Assert.Contains("download", toolNames);

        var categoriesResult = await mcpClient.CallToolAsync("get_categories");
        Assert.NotEqual(true, categoriesResult.IsError);
        var categoriesText = categoriesResult.Content.OfType<TextContentBlock>().Single().Text;
        using (var doc = JsonDocument.Parse(categoriesText))
        {
            Assert.True(doc.RootElement.TryGetProperty("categories", out var categories));
            Assert.Equal(JsonValueKind.Array, categories.ValueKind);
        }

        var jobsResult = await mcpClient.CallToolAsync("get_jobs", new Dictionary<string, object?> { ["limit"] = 10 });
        Assert.NotEqual(true, jobsResult.IsError);
        var jobsText = jobsResult.Content.OfType<TextContentBlock>().Single().Text;
        using (var doc = JsonDocument.Parse(jobsText))
        {
            Assert.True(doc.RootElement.TryGetProperty("jobs", out var jobs));
            Assert.Equal(JsonValueKind.Array, jobs.ValueKind);
        }
    }

    [Fact]
    public async Task LogsStream_FullHost_FiltersFramesResumesAndCleansUpOnCancellation()
    {
        await using var factory = new ConvyWebApplicationFactory(
            configureServices: services =>
            {
                services.Configure<UiSseOptions>(options =>
                {
                    options.LogKeepAliveInterval = TimeSpan.FromMilliseconds(150);
                });
            });

        using var client = factory.CreateClient();
        var logBuffer = factory.Services.GetRequiredService<LogBuffer>();

        logBuffer.Add(DateTimeOffset.UtcNow, LogSeverity.Debug, "Test.Cat", "debug needle", null, null);
        logBuffer.Add(DateTimeOffset.UtcNow, LogSeverity.Warning, "Test.Cat", "snapshot needle", null, new Dictionary<string, object?> { ["JobId"] = "j_7" });
        logBuffer.Add(DateTimeOffset.UtcNow, LogSeverity.Warning, "Test.Cat", "other warning", null, null);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/ui/logs/stream?level=Warning&q=needle");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        Assert.Equal("no", response.Headers.GetValues("X-Accel-Buffering").Single());

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        var snapshotFrame = await ReadSseFrameAsync(reader, cts.Token);
        Assert.Equal("log", snapshotFrame.Event);
        Assert.True(long.TryParse(snapshotFrame.Id, out var snapshotSeq) && snapshotSeq > 0);
        using (var doc = JsonDocument.Parse(snapshotFrame.Data!))
        {
            Assert.Equal("snapshot needle", doc.RootElement.GetProperty("message").GetString());
            Assert.Equal("Warning", doc.RootElement.GetProperty("level").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("exception").ValueKind);
        }

        var readyFrame = await ReadSseFrameAsync(reader, cts.Token);
        Assert.Equal("ready", readyFrame.Event);
        Assert.Null(readyFrame.Id);
        using (var doc = JsonDocument.Parse(readyFrame.Data!))
        {
            Assert.True(doc.RootElement.GetProperty("last_seq").GetInt64() >= snapshotSeq);
        }

        // Non-matching live entry must be filtered out; matching live entry must stream.
        logBuffer.Add(DateTimeOffset.UtcNow, LogSeverity.Error, "Test.Cat", "unrelated error", null, null);
        logBuffer.Add(DateTimeOffset.UtcNow, LogSeverity.Error, "Test.Cat", "live needle", null, null);

        SseFrame liveFrame;
        do
        {
            liveFrame = await ReadSseFrameAsync(reader, cts.Token);
        }
        while (liveFrame.Comment is not null);

        Assert.Equal("log", liveFrame.Event);
        Assert.True(long.TryParse(liveFrame.Id, out var liveSeq) && liveSeq > snapshotSeq);
        using (var doc = JsonDocument.Parse(liveFrame.Data!))
        {
            Assert.Equal("live needle", doc.RootElement.GetProperty("message").GetString());
        }

        await cts.CancelAsync();
        response.Dispose();

        await WaitUntilAsync(() => logBuffer.SubscriberCount == 0, TimeSpan.FromSeconds(5));
        Assert.Equal(0, logBuffer.SubscriberCount);
    }

    [Fact]
    public async Task StatusStream_FullHost_EmitsInitialAndNotifiedStatusAndCleansUpOnCancellation()
    {
        await using var factory = new ConvyWebApplicationFactory(
            configureServices: services =>
            {
                services.Configure<UiSseOptions>(options =>
                {
                    options.StatusDebounceInterval = TimeSpan.FromMilliseconds(20);
                    options.StatusHeartbeatInterval = TimeSpan.FromSeconds(5);
                });
            });

        using var client = factory.CreateClient();
        var notifier = Assert.IsType<UiStatusNotifier>(factory.Services.GetRequiredService<IUiStatusNotifier>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await client.GetAsync("/api/ui/status/stream", HttpCompletionOption.ResponseHeadersRead, cts.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        var initial = await ReadSseFrameAsync(reader, cts.Token);
        Assert.Equal("status", initial.Event);
        using (var doc = JsonDocument.Parse(initial.Data!))
        {
            Assert.True(doc.RootElement.GetProperty("mcp_enabled").GetBoolean());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("sync").GetProperty("last_error").ValueKind);
        }

        notifier.Notify();

        var pushed = await ReadSseFrameAsync(reader, cts.Token);
        Assert.Equal("status", pushed.Event);
        Assert.NotNull(pushed.Data);

        await cts.CancelAsync();
        response.Dispose();

        await WaitUntilAsync(() => notifier.SubscriberCount == 0, TimeSpan.FromSeconds(5));
        Assert.Equal(0, notifier.SubscriberCount);
    }

    private static async Task<SseFrame> ReadSseFrameAsync(StreamReader reader, CancellationToken ct)
    {
        string? eventName = null;
        string? id = null;
        string? comment = null;
        var dataLines = new List<string>();

        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                throw new EndOfStreamException("SSE stream closed before completing frame.");
            }

            if (line.Length == 0)
            {
                if (eventName is not null || id is not null || comment is not null || dataLines.Count > 0)
                {
                    return new SseFrame(eventName, id, dataLines.Count > 0 ? string.Join('\n', dataLines) : null, comment);
                }

                continue;
            }

            if (line.StartsWith(": ", StringComparison.Ordinal))
            {
                comment = line[2..];
            }
            else if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                eventName = line[7..];
            }
            else if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                id = line[4..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                dataLines.Add(line[6..]);
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    private sealed record SseFrame(string? Event, string? Id, string? Data, string? Comment);
}
