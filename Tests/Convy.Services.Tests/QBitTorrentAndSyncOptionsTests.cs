using System.ComponentModel.DataAnnotations;
using Convy.Services.Settings;
using Convy.Services.Sync;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Convy.Services.Tests;

public class QBitTorrentConnectionSettingsTests
{
    private readonly ValidateQBitTorrentConnectionSettings _validator = new();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void UnconfiguredSettingsPassValidationWithoutUsername(string? url)
    {
        var settings = new QBitTorrentConnectionSettings { Url = url, Username = null };

        Assert.False(settings.IsConfigured);
        Assert.Equal(ValidateOptionsResult.Success, _validator.Validate(null, settings));
    }

    [Theory]
    [InlineData("http://qbittorrent:8080")]
    [InlineData("https://qbittorrent.example.com")]
    public void ConfiguredSettingsWithValidHttpOrHttpsUrlAndUsernamePass(string url)
    {
        var settings = new QBitTorrentConnectionSettings { Url = url, Username = "admin" };

        Assert.True(settings.IsConfigured);
        Assert.Equal(ValidateOptionsResult.Success, _validator.Validate(null, settings));
    }

    [Theory]
    [InlineData("not-a-url")]
    [InlineData("ftp://qbittorrent:21")]
    [InlineData("/relative/path")]
    public void ConfiguredSettingsWithInvalidUrlFail(string url)
    {
        var settings = new QBitTorrentConnectionSettings { Url = url, Username = "admin" };

        var result = _validator.Validate(null, settings);

        Assert.True(result.Failed);
        Assert.Contains("HTTP or HTTPS", result.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ConfiguredSettingsWithoutUsernameFail(string? username)
    {
        var settings = new QBitTorrentConnectionSettings
        {
            Url = "http://qbittorrent:8080",
            Username = username,
        };

        var result = _validator.Validate(null, settings);

        Assert.True(result.Failed);
        Assert.Contains("Username", result.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }
}

public class SyncOptionsTests
{
    private static SyncOptions ResolveOptions(IDictionary<string, string?> values)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddOptions<SyncOptions>();
        services.AddSingleton<IConfigureOptions<SyncOptions>, ConfigureSyncOptions>();
        services.AddSingleton<IOptionsChangeTokenSource<SyncOptions>, SyncOptionsChangeTokenSource>();
        services.AddSingleton<IValidateOptions<SyncOptions>, ValidateSyncOptions>();

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptionsMonitor<SyncOptions>>().CurrentValue;
    }

    [Fact]
    public void UsesExplicitSyncInterval()
    {
        var options = ResolveOptions(new Dictionary<string, string?>
        {
            ["Sync:Interval"] = "00:00:15",
            ["QBitTorrent:SyncInterval"] = "00:00:30",
        });

        Assert.Equal(TimeSpan.FromSeconds(15), options.Interval);
    }

    [Fact]
    public void FallsBackToLegacyQBitTorrentSyncIntervalWhenUnset()
    {
        var options = ResolveOptions(new Dictionary<string, string?>
        {
            ["QBitTorrent:SyncInterval"] = "00:00:20",
        });

        Assert.Equal(TimeSpan.FromSeconds(20), options.Interval);
    }

    [Fact]
    public void FallsBackToLegacyQBitTorrentSyncIntervalWhenSyncIntervalIsEmpty()
    {
        var options = ResolveOptions(new Dictionary<string, string?>
        {
            ["Sync:Interval"] = "",
            ["QBitTorrent:SyncInterval"] = "00:00:25",
        });

        Assert.Equal(TimeSpan.FromSeconds(25), options.Interval);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("00:00:00")]
    public void ExplicitZeroSyncIntervalOverridesLegacyFallback(string explicitZero)
    {
        var options = ResolveOptions(new Dictionary<string, string?>
        {
            ["Sync:Interval"] = explicitZero,
            ["QBitTorrent:SyncInterval"] = "00:00:20",
        });

        Assert.Equal(TimeSpan.Zero, options.Interval);
    }

    [Fact]
    public void DefaultsToZeroWhenNeitherKeyIsSet()
    {
        var options = ResolveOptions(new Dictionary<string, string?>());

        Assert.Equal(TimeSpan.Zero, options.Interval);
    }

    [Theory]
    [InlineData("Sync:Interval", "not-a-timespan")]
    [InlineData("QBitTorrent:SyncInterval", "not-a-timespan")]
    public void UnparseableIntervalFailsValidation(string key, string badValue)
    {
        var ex = Assert.Throws<OptionsValidationException>(() => ResolveOptions(new Dictionary<string, string?>
        {
            [key] = badValue,
        }));

        Assert.Contains(key, ex.Message);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(5, true)]
    [InlineData(60, true)]
    [InlineData(4, false)]
    [InlineData(-1, false)]
    public void ValidatesIntervalAgainstMinimum(int seconds, bool shouldSucceed)
    {
        var validator = new ValidateSyncOptions();
        var result = validator.Validate(null, new SyncOptions { Interval = TimeSpan.FromSeconds(seconds) });

        Assert.Equal(shouldSucceed, result.Succeeded);
    }

    [Fact]
    public void SyncSettingsUpdateDtoRejectsIntervalBelowMinimum()
    {
        var dto = new SyncSettingsUpdateDto { IntervalSeconds = 4 };
        var results = dto.Validate(new ValidationContext(dto)).ToList();

        Assert.Single(results);
    }

    [Fact]
    public void SyncControlServiceUsesSyncOptionsMonitor()
    {
        var syncOptions = new MutableOptionsMonitor<SyncOptions>(new SyncOptions { Interval = TimeSpan.FromSeconds(10) });
        var userSettings = new StaticOptions<UserSettings>(new UserSettings());
        var service = new SyncControlService(
            new NoOpUserSettingsService(),
            new DummySyncTrigger(),
            userSettings,
            syncOptions);

        var initial = service.GetStatus();
        Assert.True(initial.AutoSyncEnabled);
        Assert.Equal(10, initial.IntervalSeconds);

        syncOptions.Update(new SyncOptions { Interval = TimeSpan.Zero });
        var updated = service.GetStatus();
        Assert.False(updated.AutoSyncEnabled);
        Assert.Equal(0, updated.IntervalSeconds);
    }

    private sealed class MutableOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; private set; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
        public void Update(T next) => CurrentValue = next;
    }

    private sealed class NoOpUserSettingsService : IUserSettingsService
    {
        public Task UpdateAsync(UserSettingsUpdate update, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task WriteAsync(IReadOnlyDictionary<string, string?> entries, string? updatedBy, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class DummySyncTrigger : ISyncTrigger
    {
        public bool IsSyncing => false;
        public void TriggerSync() { }
    }
}
