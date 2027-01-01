using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;

namespace Convy.Middleware;

/// <summary>
/// Configuration for trusting reverse-proxy <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> headers.
/// Only proxies listed in <see cref="KnownProxies"/> or <see cref="KnownIPNetworks"/> (in addition to
/// ASP.NET Core's loopback defaults) are trusted.
/// </summary>
public sealed class ForwardedHeadersSettings
{
    public const string SectionName = "ForwardedHeaders";

    /// <summary>Trusted proxy IP addresses (parsed with <see cref="IPAddress.Parse(string)"/>).</summary>
    public List<string> KnownProxies { get; set; } = new();

    /// <summary>Trusted proxy CIDR networks (parsed with <see cref="System.Net.IPNetwork.Parse(string)"/>).</summary>
    public List<string> KnownIPNetworks { get; set; } = new();

    /// <summary>Maximum number of forwarded header entries to process (default: 1).</summary>
    public int ForwardLimit { get; set; } = 1;
}

/// <summary>Applies <see cref="ForwardedHeadersSettings"/> onto ASP.NET Core <see cref="ForwardedHeadersOptions"/>.</summary>
public static class ForwardedHeadersConfigurator
{
    public static void Configure(ForwardedHeadersOptions options, IConfiguration configuration)
    {
        var settings = configuration.GetSection(ForwardedHeadersSettings.SectionName).Get<ForwardedHeadersSettings>()
                       ?? new ForwardedHeadersSettings();
        Configure(options, settings);
    }

    public static void Configure(ForwardedHeadersOptions options, ForwardedHeadersSettings settings)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.ForwardLimit < 1)
        {
            throw new FormatException(
                $"Invalid {ForwardedHeadersSettings.SectionName}:ForwardLimit '{settings.ForwardLimit}'. Must be >= 1.");
        }

        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = settings.ForwardLimit;

        foreach (var rawProxy in settings.KnownProxies)
        {
            if (string.IsNullOrWhiteSpace(rawProxy))
            {
                continue;
            }

            var trimmed = rawProxy.Trim();
            if (!IPAddress.TryParse(trimmed, out var ip))
            {
                throw new FormatException(
                    $"Invalid IP address '{trimmed}' in {ForwardedHeadersSettings.SectionName}:KnownProxies.");
            }

            if (!options.KnownProxies.Contains(ip))
            {
                options.KnownProxies.Add(ip);
            }
        }

        foreach (var rawNetwork in settings.KnownIPNetworks)
        {
            if (string.IsNullOrWhiteSpace(rawNetwork))
            {
                continue;
            }

            var trimmed = rawNetwork.Trim();
            if (!System.Net.IPNetwork.TryParse(trimmed, out var network))
            {
                throw new FormatException(
                    $"Invalid CIDR network '{trimmed}' in {ForwardedHeadersSettings.SectionName}:KnownIPNetworks.");
            }

            if (!options.KnownIPNetworks.Contains(network))
            {
                options.KnownIPNetworks.Add(network);
            }
        }
    }
}
