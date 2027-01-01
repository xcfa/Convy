using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Convy.Services.Webhooks;

/// <summary>
/// The current webhook configuration from <c>configuration.yml</c>. Reading it never throws:
/// a version that cannot be bound (e.g. an unknown <c>place</c>) is logged and the last good
/// one stays in effect. Invalid headers are validated and stripped on load/reload with a
/// deduplicated error log (never logging header values), keeping the webhook active.
/// </summary>
public sealed class WebhookConfigSource : IDisposable
{
    private readonly Func<List<WebhookConfig>> _loader;
    private readonly ILogger<WebhookConfigSource> _logger;
    private readonly bool _usesReloadToken;
    private readonly IDisposable? _changeRegistration;
    private readonly object _gate = new();

    private long _configVersion;
    private long _loadedVersion = -1;
    private List<WebhookConfig>? _lastRaw;
    private IReadOnlyList<WebhookConfig> _lastGood = [];
    private string? _lastError;
    private string? _lastHeaderProblemsKey;

    public WebhookConfigSource(IOptionsMonitor<List<WebhookConfig>> monitor, ILogger<WebhookConfigSource> logger)
        : this(() => monitor.CurrentValue ?? [], logger, configuration: null)
    {
    }

    /// <summary>
    /// Creates a config source backed by <paramref name="loader"/> and optionally observing
    /// <paramref name="configuration"/> reload tokens. Binding always runs inside <see cref="Current"/>'s
    /// exception guard (never inside <c>OptionsMonitor.InvokeChanged</c>), so an un-bindable reload
    /// logs once and keeps the previous good configuration without throwing out of the reload callback.
    /// </summary>
    public WebhookConfigSource(
        Func<List<WebhookConfig>> loader,
        ILogger<WebhookConfigSource> logger,
        IConfiguration? configuration = null)
    {
        _loader = loader;
        _logger = logger;

        if (configuration is not null)
        {
            _usesReloadToken = true;
            _changeRegistration = ChangeToken.OnChange(configuration.GetReloadToken, RefreshOnReload);
            _ = Current;
        }
    }

    public IReadOnlyList<WebhookConfig> Current
    {
        get
        {
            var version = Volatile.Read(ref _configVersion);
            if (_usesReloadToken)
            {
                lock (_gate)
                {
                    if (_loadedVersion == version)
                    {
                        return _lastGood;
                    }
                }
            }

            try
            {
                var current = _loader() ?? [];
                return Apply(current, version);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (_usesReloadToken)
                    {
                        if (version <= _loadedVersion)
                        {
                            return _lastGood;
                        }

                        _loadedVersion = version;
                    }

                    if (_lastError != ex.Message)
                    {
                        _lastError = ex.Message;
                        _logger.LogError(ex, "The webhooks configuration is invalid; the previous one stays in effect.");
                    }

                    return _lastGood;
                }
            }
        }
    }

    public void Dispose() => _changeRegistration?.Dispose();

    private void RefreshOnReload()
    {
        Interlocked.Increment(ref _configVersion);
        _ = Current;
    }

    private IReadOnlyList<WebhookConfig> Apply(List<WebhookConfig> raw, long version)
    {
        lock (_gate)
        {
            if (_usesReloadToken && version <= _loadedVersion)
            {
                return _lastGood;
            }

            if (!_usesReloadToken && ReferenceEquals(raw, _lastRaw))
            {
                _lastError = null;
                return _lastGood;
            }

            var (sanitized, problems) = Sanitize(raw);

            if (problems.Count == 0)
            {
                _lastHeaderProblemsKey = null;
            }
            else
            {
                var problemsKey = string.Join("\n", problems.Select(p => $"{p.WebhookLabel}|{p.Problem}"));
                if (!string.Equals(_lastHeaderProblemsKey, problemsKey, StringComparison.Ordinal))
                {
                    _lastHeaderProblemsKey = problemsKey;
                    foreach (var (webhookLabel, problem) in problems)
                    {
                        _logger.LogError("Webhook '{Name}': invalid header ignored. {Problem}", webhookLabel, problem);
                    }
                }
            }

            if (_usesReloadToken)
            {
                _loadedVersion = version;
            }

            _lastRaw = raw;
            _lastGood = sanitized;
            _lastError = null;
            return sanitized;
        }
    }

    private static (IReadOnlyList<WebhookConfig> Sanitized, List<(string WebhookLabel, string Problem)> Problems) Sanitize(
        List<WebhookConfig> raw)
    {
        var sanitized = new List<WebhookConfig>(raw.Count);
        var problems = new List<(string WebhookLabel, string Problem)>();

        for (var i = 0; i < raw.Count; i++)
        {
            var config = raw[i];
            if (config is null)
            {
                continue;
            }

            if (config.Headers is not { Count: > 0 } headers)
            {
                sanitized.Add(config);
                continue;
            }

            var webhookLabel = !string.IsNullOrWhiteSpace(config.Name)
                ? config.Name.Trim()
                : !string.IsNullOrWhiteSpace(config.Url)
                    ? config.Url.Trim()
                    : $"#{i}";

            var validHeaders = new List<WebhookHeader>(headers.Count);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var modified = false;

            for (var h = 0; h < headers.Count; h++)
            {
                var header = headers[h];
                if (header is null)
                {
                    problems.Add((webhookLabel, $"Header {h + 1} is empty."));
                    modified = true;
                    continue;
                }

                var name = header.Name?.Trim() ?? string.Empty;
                if (name.Length == 0)
                {
                    problems.Add((webhookLabel, $"Header {h + 1} needs a name."));
                    modified = true;
                    continue;
                }

                var rawValue = header.Value ?? string.Empty;
                if (WebhookHeader.Problem(name, rawValue) is { } problem)
                {
                    problems.Add((webhookLabel, problem));
                    modified = true;
                    continue;
                }

                var value = rawValue.Trim();
                if (value.Length == 0)
                {
                    problems.Add((webhookLabel, $"Header {name} needs a value."));
                    modified = true;
                    continue;
                }

                if (!seenNames.Add(name))
                {
                    problems.Add((webhookLabel, $"Header {name} is given twice."));
                    modified = true;
                    continue;
                }

                if (!string.Equals(name, header.Name, StringComparison.Ordinal)
                    || !string.Equals(value, header.Value, StringComparison.Ordinal))
                {
                    modified = true;
                }

                validHeaders.Add(new WebhookHeader { Name = name, Value = value });
            }

            sanitized.Add(modified
                ? new WebhookConfig
                {
                    Name = config.Name,
                    Url = config.Url,
                    Names = config.Names,
                    Events = config.Events,
                    Params = config.Params,
                    Headers = validHeaders.Count > 0 ? validHeaders : null,
                }
                : config);
        }

        return (sanitized, problems);
    }
}
