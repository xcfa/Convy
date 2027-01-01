using Convy.Services.Ui;
using Convy.Services.Webhooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Tests;

public class WebhookConfigurationTests
{
    private sealed class ReloadableConfigSource : IConfigurationSource
    {
        public ReloadableConfigProvider Provider { get; } = new();
        public IConfigurationProvider Build(IConfigurationBuilder builder) => Provider;
    }

    private sealed class ReloadableConfigProvider : ConfigurationProvider
    {
        public void SetData(Dictionary<string, string?> data)
        {
            Data = new Dictionary<string, string?>(data, StringComparer.OrdinalIgnoreCase);
            OnReload();
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public void WebhookDeliveryOptionsBindsAndHotReloadsThroughRealOptionsMonitor()
    {
        var configSource = new ReloadableConfigSource();
        configSource.Provider.SetData(new Dictionary<string, string?>
        {
            ["webhookDelivery:max_retries"] = "8",
            ["webhookDelivery:first_retry_delay_sec"] = "3",
            ["webhookDelivery:max_retry_delay_sec"] = "120",
            ["webhookDelivery:poll_interval_sec"] = "10",
            ["webhookDelivery:retention_days"] = "14",
        });
        var config = new ConfigurationBuilder().Add(configSource).Build();

        var services = new ServiceCollection();
        services
            .AddOptions<WebhookDeliveryOptions>()
            .Bind(config.GetSection(WebhookDeliveryOptions.SectionName));

        using var sp = services.BuildServiceProvider();
        var monitor = sp.GetRequiredService<IOptionsMonitor<WebhookDeliveryOptions>>();

        var bound = monitor.CurrentValue;
        Assert.Equal(8, bound.EffectiveMaxRetries);
        Assert.Equal(3, bound.EffectiveFirstRetryDelaySeconds);
        Assert.Equal(TimeSpan.FromSeconds(3), bound.FirstRetryDelay);
        Assert.Equal(120, bound.EffectiveMaxRetryDelaySeconds);
        Assert.Equal(10, bound.EffectivePollIntervalSeconds);
        Assert.Equal(14, bound.EffectiveRetentionDays);
        Assert.Contains(WebhookDeliveryOptions.SectionName, AboutService.Sections);

        // Hot-reload updates IOptionsMonitor<WebhookDeliveryOptions>.CurrentValue.
        configSource.Provider.SetData(new Dictionary<string, string?>
        {
            ["webhookDelivery:max_retries"] = "2",
            ["webhookDelivery:first_retry_delay_sec"] = "5",
        });

        var reloaded = monitor.CurrentValue;
        Assert.Equal(2, reloaded.EffectiveMaxRetries);
        Assert.Equal(5, reloaded.EffectiveFirstRetryDelaySeconds);
        Assert.Equal(300, reloaded.EffectiveMaxRetryDelaySeconds);
        Assert.Equal(5, reloaded.EffectivePollIntervalSeconds);
        Assert.Equal(7, reloaded.EffectiveRetentionDays);
    }

    [Fact]
    public void WebhookConfigSourceBindsAndHandlesUnbindableReloadThroughConfigurationBinder()
    {
        var configSource = new ReloadableConfigSource();
        configSource.Provider.SetData(new Dictionary<string, string?>
        {
            ["Webhooks:0:Name"] = "good",
            ["Webhooks:0:Url"] = "http://good.example/hook",
            ["Webhooks:0:Headers:0:Name"] = "Host",
            ["Webhooks:0:Headers:0:Value"] = "bad-secret",
            ["Webhooks:0:Headers:1:Name"] = "Authorization",
            ["Webhooks:0:Headers:1:Value"] = "Bearer ok-token",
        });
        var config = new ConfigurationBuilder().Add(configSource).Build();
        var logger = new ListLogger<WebhookConfigSource>();

        using var source = new WebhookConfigSource(
            () =>
            {
                var paramSection = config.GetSection("Webhooks:0:Params:0");
                if (paramSection.Exists())
                {
                    _ = paramSection.Get<WebhookParam>();
                }

                return config.GetSection("Webhooks").Get<List<WebhookConfig>>() ?? [];
            },
            logger,
            config);

        // Initial load stripped reserved Host header without leaking secret value.
        var initial = Assert.Single(source.Current);
        Assert.Equal("http://good.example/hook", initial.Url);
        Assert.Equal("Authorization", Assert.Single(initial.Headers!).Name);
        Assert.Single(logger.Entries);
        Assert.DoesNotContain("bad-secret", logger.Entries[0].Message);

        // Reload with an un-bindable enum value ("header" is not a valid WebhookParamPlace):
        // must not throw out of reload, logs once, and preserves last good config.
        configSource.Provider.SetData(new Dictionary<string, string?>
        {
            ["Webhooks:0:Name"] = "broken",
            ["Webhooks:0:Url"] = "http://broken.example/hook",
            ["Webhooks:0:Params:0:Place"] = "header",
            ["Webhooks:0:Params:0:Name"] = "x",
            ["Webhooks:0:Params:0:Value"] = "hash",
        });

        Assert.Equal(2, logger.Entries.Count);
        Assert.Equal(LogLevel.Error, logger.Entries[1].Level);
        Assert.Equal("http://good.example/hook", Assert.Single(source.Current).Url);

        // Fixing the config recovers cleanly.
        configSource.Provider.SetData(new Dictionary<string, string?>
        {
            ["Webhooks:0:Name"] = "recovered",
            ["Webhooks:0:Url"] = "http://recovered.example/hook",
        });

        Assert.Equal("http://recovered.example/hook", Assert.Single(source.Current).Url);
    }
}
