using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Convy.Services.Sync;

/// <summary>Sync scheduling options (config section <c>Sync</c>).</summary>
public class SyncOptions
{
    public const string SectionName = "Sync";

    public static TimeSpan MinSyncInterval { get; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Poll interval for the background sync loop. <see cref="TimeSpan.Zero"/> disables automatic syncing.
    /// </summary>
    public TimeSpan Interval { get; set; }

    /// <summary>Parse error captured during configuration binding, surfaced by <see cref="ValidateSyncOptions"/>.</summary>
    internal string? ParseError { get; set; }
}

/// <summary>
/// Binds <see cref="SyncOptions"/> from <c>Sync:Interval</c>, falling back to the legacy
/// <c>QBitTorrent:SyncInterval</c> key when <c>Sync:Interval</c> is unset or empty.
/// An explicit <c>Sync:Interval</c> (including <c>0</c>) always wins.
/// </summary>
public sealed class ConfigureSyncOptions : IConfigureOptions<SyncOptions>
{
    private const string SyncIntervalKey = "Sync:Interval";
    private const string LegacySyncIntervalKey = "QBitTorrent:SyncInterval";

    private readonly IConfiguration _configuration;

    public ConfigureSyncOptions(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public void Configure(SyncOptions options)
    {
        options.ParseError = null;

        var raw = _configuration[SyncIntervalKey];
        if (!string.IsNullOrWhiteSpace(raw))
        {
            ApplyRaw(options, SyncIntervalKey, raw);
            return;
        }

        var legacy = _configuration[LegacySyncIntervalKey];
        if (!string.IsNullOrWhiteSpace(legacy))
        {
            ApplyRaw(options, LegacySyncIntervalKey, legacy);
            return;
        }

        options.Interval = TimeSpan.Zero;
    }

    private static void ApplyRaw(SyncOptions options, string key, string raw)
    {
        if (TimeSpan.TryParse(raw.Trim(), CultureInfo.InvariantCulture, out var parsed))
        {
            options.Interval = parsed;
        }
        else
        {
            options.ParseError = $"{key} is not a valid TimeSpan: '{raw}'.";
        }
    }
}

/// <summary>Triggers <see cref="IOptionsMonitor{TOptions}"/> reloads for <see cref="SyncOptions"/> when configuration changes.</summary>
public sealed class SyncOptionsChangeTokenSource : IOptionsChangeTokenSource<SyncOptions>
{
    private readonly IConfiguration _configuration;

    public SyncOptionsChangeTokenSource(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public string? Name => Options.DefaultName;

    public IChangeToken GetChangeToken() => _configuration.GetReloadToken();
}

/// <summary>Validates <see cref="SyncOptions"/>.</summary>
public sealed class ValidateSyncOptions : IValidateOptions<SyncOptions>
{
    public ValidateOptionsResult Validate(string? name, SyncOptions options)
    {
        if (options.ParseError is not null)
        {
            return ValidateOptionsResult.Fail(options.ParseError);
        }

        if (options.Interval != TimeSpan.Zero
            && options.Interval < SyncOptions.MinSyncInterval)
        {
            return ValidateOptionsResult.Fail(
                $"Sync:Interval must be 0 (disabled) or >= {SyncOptions.MinSyncInterval}. " +
                $"Got {options.Interval}.");
        }

        return ValidateOptionsResult.Success;
    }
}
