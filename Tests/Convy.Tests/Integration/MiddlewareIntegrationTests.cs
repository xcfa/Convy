using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Convy.Middleware;
using Convy.Services.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Convy.Tests.Integration;

public sealed class MiddlewareIntegrationTests
{
    [Fact]
    public async Task ParallelFactories_StartAndDisposeCleanly_WithoutSerilogConflicts()
    {
        var factories = Enumerable.Range(0, 3)
            .Select(_ => new ConvyWebApplicationFactory())
            .ToArray();

        try
        {
            var responses = await Task.WhenAll(factories.Select(async factory =>
            {
                using var client = factory.CreateClient();
                var health = await client.GetAsync("/health");
                var me = await client.GetAsync("/api/ui/me");
                var logBuffer = factory.Services.GetRequiredService<LogBuffer>();
                return (health.StatusCode, me.StatusCode, logBuffer);
            }));

            foreach (var (healthStatus, meStatus, logBuffer) in responses)
            {
                Assert.Equal(HttpStatusCode.OK, healthStatus);
                Assert.Equal(HttpStatusCode.OK, meStatus);
                Assert.NotNull(logBuffer);
            }
        }
        finally
        {
            await Task.WhenAll(factories.Select(f => f.DisposeAsync().AsTask()));
        }
    }

    [Theory]
    [InlineData("/mcp")]
    [InlineData("/api/v1/sources")]
    [InlineData("/api/v1/jobs")]
    [InlineData("/api/captcha/challenges")]
    public async Task McpApiKeyMiddleware_Returns503ProblemDetails_WhenKeyNotConfigured(string path)
    {
        await using var factory = new ConvyWebApplicationFactory(
            new Dictionary<string, string?> { ["Mcp:ApiKey"] = "" });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(ProblemDetailsWriter.MediaType, response.Content.Headers.ContentType?.MediaType);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(503, doc.RootElement.GetProperty("status").GetInt32());
        Assert.Contains("MCP__APIKEY", doc.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpApiKeyMiddleware_Enforces401AndAcceptsXApiKeyAndBearer()
    {
        await using var factory = new ConvyWebApplicationFactory();
        using var client = factory.CreateClient();

        // Missing key -> 401 ProblemDetails
        using (var missing = await client.GetAsync("/api/v1/sources"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
            Assert.Equal(ProblemDetailsWriter.MediaType, missing.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await missing.Content.ReadAsStringAsync());
            Assert.Equal(401, doc.RootElement.GetProperty("status").GetInt32());
        }

        // Wrong X-Api-Key -> 401
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/sources"))
        {
            req.Headers.Add("X-Api-Key", "wrong-key");
            using var wrong = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        // Wrong Bearer -> 401
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/sources"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-key");
            using var wrong = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        // Valid X-Api-Key -> 200
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/sources"))
        {
            req.Headers.Add("X-Api-Key", ConvyWebApplicationFactory.DefaultApiKey);
            using var ok = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        // Valid Authorization: Bearer -> 200
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/sources"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ConvyWebApplicationFactory.DefaultApiKey);
            using var ok = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
    }

    [Fact]
    public async Task IpAccessControl_RejectsNullRemoteIp_AndDisallowedIp()
    {
        await using var factory = new ConvyWebApplicationFactory(useDefaultLoopbackIp: false);
        using var client = factory.CreateClient();

        // TestServer leaves RemoteIpAddress == null -> 403 ProblemDetails
        using (var nullIpResponse = await client.GetAsync("/health"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, nullIpResponse.StatusCode);
            Assert.Equal(ProblemDetailsWriter.MediaType, nullIpResponse.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await nullIpResponse.Content.ReadAsStringAsync());
            Assert.Equal(403, doc.RootElement.GetProperty("status").GetInt32());
        }

        // Public IP outside default allowed ranges -> 403
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/health"))
        {
            req.Headers.Add(ConvyWebApplicationFactory.RemoteIpHeader, "203.0.113.42");
            using var denied = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        // Loopback IP -> 200
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/health"))
        {
            req.Headers.Add(ConvyWebApplicationFactory.RemoteIpHeader, "127.0.0.1");
            using var allowed = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
    }

    [Fact]
    public async Task ForwardedHeaders_HonorsKnownProxiesAndNetworks_AndIgnoresUntrustedSpoofing()
    {
        await using var factory = new ConvyWebApplicationFactory(new Dictionary<string, string?>
        {
            ["IpAccessControl:AllowedNetworks:0"] = "198.51.100.0/24",
            ["ForwardedHeaders:KnownProxies:0"] = "10.10.0.2",
            ["ForwardedHeaders:KnownIPNetworks:0"] = "10.20.0.0/24",
            ["ForwardedHeaders:ForwardLimit"] = "1",
        });
        using var client = factory.CreateClient();

        // Untrusted client spoofing X-Forwarded-For with an allowed IP -> must be rejected (403).
        using (var spoofedReq = new HttpRequestMessage(HttpMethod.Get, "/health"))
        {
            spoofedReq.Headers.Add(ConvyWebApplicationFactory.RemoteIpHeader, "203.0.113.9");
            spoofedReq.Headers.Add("X-Forwarded-For", "198.51.100.10");
            using var spoofedRes = await client.SendAsync(spoofedReq);
            Assert.Equal(HttpStatusCode.Forbidden, spoofedRes.StatusCode);
        }

        // Known proxy forwarding an allowed client IP -> 200 OK.
        using (var proxyAllowedReq = new HttpRequestMessage(HttpMethod.Get, "/health"))
        {
            proxyAllowedReq.Headers.Add(ConvyWebApplicationFactory.RemoteIpHeader, "10.10.0.2");
            proxyAllowedReq.Headers.Add("X-Forwarded-For", "198.51.100.10");
            using var proxyAllowedRes = await client.SendAsync(proxyAllowedReq);
            Assert.Equal(HttpStatusCode.OK, proxyAllowedRes.StatusCode);
        }

        // Known proxy forwarding a disallowed client IP -> 403 Forbidden.
        using (var proxyDeniedReq = new HttpRequestMessage(HttpMethod.Get, "/health"))
        {
            proxyDeniedReq.Headers.Add(ConvyWebApplicationFactory.RemoteIpHeader, "10.10.0.2");
            proxyDeniedReq.Headers.Add("X-Forwarded-For", "203.0.113.55");
            using var proxyDeniedRes = await client.SendAsync(proxyDeniedReq);
            Assert.Equal(HttpStatusCode.Forbidden, proxyDeniedRes.StatusCode);
        }

        // Known IP network proxy forwarding an allowed client IP -> 200 OK.
        using (var networkProxyReq = new HttpRequestMessage(HttpMethod.Get, "/health"))
        {
            networkProxyReq.Headers.Add(ConvyWebApplicationFactory.RemoteIpHeader, "10.20.0.42");
            networkProxyReq.Headers.Add("X-Forwarded-For", "198.51.100.25");
            using var networkProxyRes = await client.SendAsync(networkProxyReq);
            Assert.Equal(HttpStatusCode.OK, networkProxyRes.StatusCode);
        }
    }
}
