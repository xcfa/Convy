using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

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
}

/// <summary>
/// Falls back to the legacy <c>QBitTorrent:SyncInterval</c> key when <c>Sync:Interval</c> is not
/// explicitly configured. An explicit <c>Sync:Interval</c> (including <c>0</c>) always wins.
/// </summary>
public sealed class PostConfigureSyncOptions : IPostConfigureOptions<SyncOptions>
{
    private const string SyncIntervalKey = "Sync:Interval";
    private const string LegacySyncIntervalKey = "QBitTorrent:SyncInterval";

    private readonly IConfiguration _configuration;

    public PostConfigureSyncOptions(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public void PostConfigure(string? name, SyncOptions options)
    {
        if (!string.IsNullOrWhiteSpace(_configuration[SyncIntervalKey]))
        {
            return;
        }

        var legacy = _configuration[LegacySyncIntervalKey];
        if (!string.IsNullOrWhiteSpace(legacy)
            && TimeSpan.TryParse(legacy.Trim(), CultureInfo.InvariantCulture, out var parsed))
        {
            options.Interval = parsed;
        }
    }
}

/// <summary>Validates <see cref="SyncOptions"/>.</summary>
public sealed class ValidateSyncOptions : IValidateOptions<SyncOptions>
{
    public ValidateOptionsResult Validate(string? name, SyncOptions options)
    {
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
