using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Convy.Controllers;
using Convy.Controllers.External;
using Convy.Middleware;
using Convy.Services;
using Convy.Services.External;
using Convy.Services.Security;
using Convy.Ui;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Convy.Tests;

public sealed class ForwardedHeadersConfiguratorTests
{
    [Fact]
    public void ConfigureParsesKnownProxiesKnownIPNetworksAndForwardLimitWhileKeepingDefaults()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ForwardedHeaders:ForwardLimit"] = "2",
                ["ForwardedHeaders:KnownProxies:0"] = "172.18.0.2",
                ["ForwardedHeaders:KnownProxies:1"] = "2001:db8::1",
                ["ForwardedHeaders:KnownIPNetworks:0"] = "172.18.0.0/16",
                ["ForwardedHeaders:KnownIPNetworks:1"] = "10.0.0.0/8",
            })
            .Build();

        var options = new ForwardedHeadersOptions();
        var defaultProxyCount = options.KnownProxies.Count;
        var defaultNetworkCount = options.KnownIPNetworks.Count;

        ForwardedHeadersConfigurator.Configure(options, config);

        Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
        Assert.Equal(2, options.ForwardLimit);
        Assert.True(options.KnownProxies.Count >= defaultProxyCount + 2);
        Assert.Contains(IPAddress.Parse("172.18.0.2"), options.KnownProxies);
        Assert.Contains(IPAddress.Parse("2001:db8::1"), options.KnownProxies);
        Assert.True(options.KnownIPNetworks.Count >= defaultNetworkCount + 2);
        Assert.Contains(System.Net.IPNetwork.Parse("172.18.0.0/16"), options.KnownIPNetworks);
        Assert.Contains(System.Net.IPNetwork.Parse("10.0.0.0/8"), options.KnownIPNetworks);
    }

    [Fact]
    public void ConfigureWithEmptySectionUsesSafeDefaults()
    {
        var config = new ConfigurationBuilder().Build();
        var options = new ForwardedHeadersOptions();

        ForwardedHeadersConfigurator.Configure(options, config);

        Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
        Assert.Equal(1, options.ForwardLimit);
        Assert.NotEmpty(options.KnownProxies);
        Assert.NotEmpty(options.KnownIPNetworks);
    }

    [Theory]
    [InlineData("not-an-ip", null, 1)]
    [InlineData(null, "not-a-cidr", 1)]
    [InlineData(null, null, 0)]
    public void ConfigureRejectsInvalidValues(string? proxy, string? network, int forwardLimit)
    {
        var settings = new ForwardedHeadersSettings
        {
            ForwardLimit = forwardLimit,
            KnownProxies = proxy is null ? [] : [proxy],
            KnownIPNetworks = network is null ? [] : [network],
        };

        Assert.Throws<FormatException>(() => ForwardedHeadersConfigurator.Configure(new ForwardedHeadersOptions(), settings));
    }

    [Fact]
    public async Task TrustedProxyXForwardedForIsAppliedAndUntrustedSpoofingIsIgnored()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddProblemDetails();
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
            ForwardedHeadersConfigurator.Configure(options, new ForwardedHeadersSettings
            {
                KnownProxies = ["10.0.0.5"],
                KnownIPNetworks = ["172.20.0.0/16"],
                ForwardLimit = 1,
            }));
        builder.Services.Configure<IpAccessControlOptions>(options =>
        {
            options.AllowedNetworks = ["192.168.1.0/24", "127.0.0.1"];
        });
        builder.Services.AddSingleton<IClientIpValidator, ClientIpValidator>();

        await using var app = builder.Build();
        // Simulate peer RemoteIpAddress passed by test header before UseForwardedHeaders runs.
        app.Use((ctx, next) =>
        {
            if (ctx.Request.Headers.TryGetValue("X-Test-Remote-Ip", out var raw) && IPAddress.TryParse(raw, out var ip))
            {
                ctx.Connection.RemoteIpAddress = ip;
            }
            return next(ctx);
        });
        app.UseForwardedHeaders();
        app.UseMiddleware<IpAccessControlMiddleware>();
        app.MapGet("/ping", (HttpContext ctx) => Results.Ok(new { ip = ctx.Connection.RemoteIpAddress?.ToString() }));

        await app.StartAsync();
        using var client = app.GetTestServer().CreateClient();

        // 1. Trusted proxy forwards allowed client IP -> 200 OK with resolved client IP
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/ping"))
        {
            req.Headers.Add("X-Test-Remote-Ip", "10.0.0.5");
            req.Headers.Add("X-Forwarded-For", "192.168.1.42");
            var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var json = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
            Assert.Equal("192.168.1.42", (string)json["ip"]!);
        }

        // 2. Trusted proxy network forwards disallowed client IP -> 403 ProblemDetails
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/ping"))
        {
            req.Headers.Add("X-Test-Remote-Ip", "172.20.0.10");
            req.Headers.Add("X-Forwarded-For", "198.51.100.77");
            var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal(ProblemDetailsWriter.MediaType, res.Content.Headers.ContentType?.MediaType);
            var problem = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
            Assert.Equal(403, (int)problem["status"]!);
            Assert.False(string.IsNullOrWhiteSpace((string?)problem["title"]));
            Assert.False(string.IsNullOrWhiteSpace((string?)problem["detail"]));
        }

        // 3. Untrusted client spoofing X-Forwarded-For: 127.0.0.1 -> ignored, 403 ProblemDetails
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/ping"))
        {
            req.Headers.Add("X-Test-Remote-Ip", "203.0.113.99");
            req.Headers.Add("X-Forwarded-For", "127.0.0.1");
            var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal(ProblemDetailsWriter.MediaType, res.Content.Headers.ContentType?.MediaType);
        }
    }
}

public sealed class SecurityMiddlewareAndErrorFilterTests
{
    [Theory]
    [InlineData("/mcp", true)]
    [InlineData("/mcp/messages", true)]
    [InlineData("/api/v1/sources", true)]
    [InlineData("/api/v1/sources/s1/search", true)]
    [InlineData("/api/v1/jobs", true)]
    [InlineData("/api/v1/jobs/j_1/archive", true)]
    [InlineData("/api/captcha", true)]
    [InlineData("/api/captcha/solve", true)]
    [InlineData("/api/sources", false)]
    [InlineData("/api/jobs", false)]
    [InlineData("/api/v1/sync", false)]
    [InlineData("/api/v1/sync/queue", false)]
    [InlineData("/api/v1/files", false)]
    [InlineData("/api/ui/status", false)]
    [InlineData("/health", false)]
    public void RequiresApiKeyMatchesExpectedPaths(string path, bool expected)
    {
        Assert.Equal(expected, McpApiKeyMiddleware.RequiresApiKey(path));
    }

    [Fact]
    public async Task McpApiKeyMiddlewareReturnsProblemDetailsOn503And401AndAllowsValidKeys()
    {
        var mcpOptions = new McpOptions { ApiKey = null };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton<IOptionsMonitor<McpOptions>>(new StaticOptionsMonitor<McpOptions>(mcpOptions));
        builder.Services.AddSingleton<McpApiKeyValidator>();

        await using var app = builder.Build();
        app.UseConvyApiKey();
        app.MapGet("/api/v1/sources", () => Results.Ok(new { ok = true }));
        app.MapGet("/api/v1/sync", () => Results.Ok(new { ok = true }));

        await app.StartAsync();
        using var client = app.GetTestServer().CreateClient();

        // Unconfigured key -> 503 ProblemDetails on protected path, 200 on unprotected path
        var disabled = await client.GetAsync("/api/v1/sources");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, disabled.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, disabled.Content.Headers.ContentType?.MediaType);
        var disabledBody = JsonNode.Parse(await disabled.Content.ReadAsStringAsync())!;
        Assert.Equal(503, (int)disabledBody["status"]!);
        Assert.Contains("MCP__APIKEY", (string)disabledBody["detail"]!);

        var unprotected = await client.GetAsync("/api/v1/sync");
        Assert.Equal(HttpStatusCode.OK, unprotected.StatusCode);

        // Configured key -> 401 ProblemDetails without key, 200 with X-Api-Key or Bearer
        mcpOptions.ApiKey = "secret-key";

        var unauthorized = await client.GetAsync("/api/v1/sources");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, unauthorized.Content.Headers.ContentType?.MediaType);
        var unauthBody = JsonNode.Parse(await unauthorized.Content.ReadAsStringAsync())!;
        Assert.Equal(401, (int)unauthBody["status"]!);
        Assert.Equal("Unauthorized", (string)unauthBody["title"]!);

        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/sources"))
        {
            req.Headers.Add("X-Api-Key", "secret-key");
            var ok = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/sources"))
        {
            req.Headers.Add("Authorization", "Bearer secret-key");
            var ok = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
    }

    [Fact]
    public void ApiErrorFilterMapsApiExceptionToProblemDetailsWithChallengeExtensions()
    {
        var challengeId = Guid.NewGuid();
        var challengeUrl = new Uri("https://example.test/challenge");
        var exception = new ApiException(403, "Source needs captcha")
        {
            ChallengeUrl = challengeUrl,
            ChallengeId = challengeId,
        };

        var context = CreateExceptionContext(exception);
        new ApiErrorFilter().OnException(context);

        Assert.True(context.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(403, result.StatusCode);
        Assert.Contains(ProblemDetailsWriter.MediaType, result.ContentTypes);
        var problem = Assert.IsType<ProblemDetails>(result.Value);
        Assert.Equal(403, problem.Status);
        Assert.Equal("Source needs captcha", problem.Detail);
        Assert.Equal(challengeUrl.AbsoluteUri, problem.Extensions["challengeUrl"]);
        Assert.Equal(challengeId, problem.Extensions["challengeId"]);

        var serialized = JsonNode.Parse(JsonSerializer.Serialize(problem))!;
        Assert.Equal(challengeUrl.AbsoluteUri, (string)serialized["challengeUrl"]!);
        Assert.Equal(challengeId.ToString(), (string)serialized["challengeId"]!);
    }

    [Fact]
    public void UiRequestErrorFilterMapsConvyRequestExceptionTo400ProblemDetails()
    {
        var context = CreateExceptionContext(new ConvyRequestException(ConvyErrorCode.InvalidArgument, "Bad input"));
        new UiRequestErrorFilter().OnException(context);

        Assert.True(context.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(400, result.StatusCode);
        Assert.Contains(ProblemDetailsWriter.MediaType, result.ContentTypes);
        var problem = Assert.IsType<ProblemDetails>(result.Value);
        Assert.Equal(400, problem.Status);
        Assert.Equal("Bad Request", problem.Title);
        Assert.Equal("Bad input", problem.Detail);
    }

    [Fact]
    public async Task OpenApiDocumentsIsolateV1AndUiGroupsWithExpectedRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddControllers()
            .AddApplicationPart(typeof(SyncController).Assembly)
            .AddJsonOptions(options =>
                options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.Configure<MvcOptions>(mvc => mvc.Conventions.Add(new UiControllersConvention(enabled: true)));
        builder.Services.AddConvyOpenApi();

        await using var app = builder.Build();
        app.MapOpenApi();
        app.MapControllers();
        app.MapGet("/health", () => Results.Ok());
        app.MapGet("/api/captcha/challenges", () => Results.Ok());

        await app.StartAsync();
        using var client = app.GetTestServer().CreateClient();

        // /openapi/v1.json
        var v1Response = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, v1Response.StatusCode);
        var v1Doc = JsonNode.Parse(await v1Response.Content.ReadAsStringAsync())!;
        var v1Paths = v1Doc["paths"]!.AsObject().Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("/api/v1/sources", v1Paths);
        Assert.Contains("/api/v1/sources/{id}/search", v1Paths);
        Assert.Contains("/api/v1/sources/{id}/resolve", v1Paths);
        Assert.Contains("/api/v1/jobs", v1Paths);
        Assert.Contains("/api/v1/jobs/{id}", v1Paths);
        Assert.Contains("/api/v1/jobs/{id}/archive", v1Paths);
        Assert.Contains("/api/v1/jobs/{id}/claim", v1Paths);
        Assert.Contains("/api/v1/jobs/{id}/complete", v1Paths);
        Assert.Contains("/api/v1/jobs/{id}/fail", v1Paths);
        Assert.Contains("/api/v1/files", v1Paths);
        Assert.Contains("/api/v1/sync", v1Paths);
        Assert.Contains("/api/v1/sync/queue", v1Paths);
        Assert.Contains("/api/v1/sync/trigger", v1Paths);
        Assert.Contains("/api/v1/added", v1Paths);

        Assert.DoesNotContain("/sync", v1Paths);
        Assert.DoesNotContain("/api/sources", v1Paths);
        Assert.DoesNotContain("/api/jobs", v1Paths);
        Assert.DoesNotContain("/health", v1Paths);
        Assert.DoesNotContain("/api/captcha/challenges", v1Paths);
        Assert.All(v1Paths, p => Assert.StartsWith("/api/v1/", p));

        // /openapi/ui.json
        var uiResponse = await client.GetAsync("/openapi/ui.json");
        Assert.Equal(HttpStatusCode.OK, uiResponse.StatusCode);
        var uiRaw = await uiResponse.Content.ReadAsStringAsync();
        var uiDoc = JsonNode.Parse(uiRaw)!;
        var uiPaths = uiDoc["paths"]!.AsObject().Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("/api/ui/me", uiPaths);
        Assert.Contains("/api/ui/status", uiPaths);
        Assert.Contains("/api/ui/logs", uiPaths);
        Assert.Contains("/api/ui/sources", uiPaths);
        Assert.All(uiPaths, p => Assert.StartsWith("/api/ui", p));
        Assert.DoesNotContain("/api/v1/sync", uiPaths);
        Assert.Contains("\"job_id\"", uiRaw);
    }

    private static ExceptionContext CreateExceptionContext(Exception exception)
    {
        var actionContext = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        return new ExceptionContext(actionContext, []) { Exception = exception };
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
