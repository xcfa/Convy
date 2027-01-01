using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Convy.Services.Webhooks;

/// <summary>
/// The current webhook configuration from <c>configuration.yml</c>. Reading it never throws:
/// a version that cannot be bound (e.g. an unknown <c>place</c>) is logged and the last good
/// one stays in effect. Invalid headers are validated and stripped on load/reload with a
/// deduplicated error log (never logging header values), keeping the webhook active.
/// </summary>
public sealed class WebhookConfigSource : IDisposable
{
    private readonly IOptionsMonitor<List<WebhookConfig>> _monitor;
    private readonly ILogger<WebhookConfigSource> _logger;
    private readonly IDisposable? _changeRegistration;
    private readonly object _gate = new();

    private List<WebhookConfig>? _lastRaw;
    private IReadOnlyList<WebhookConfig> _lastGood = [];
    private string? _lastError;
    private string? _lastHeaderProblemsKey;

    public WebhookConfigSource(IOptionsMonitor<List<WebhookConfig>> monitor, ILogger<WebhookConfigSource> logger)
    {
        _monitor = monitor;
        _logger = logger;
        _changeRegistration = _monitor.OnChange(OnOptionsChanged);
    }

    public IReadOnlyList<WebhookConfig> Current
    {
        get
        {
            try
            {
                var current = _monitor.CurrentValue ?? [];
                return Apply(current);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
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

    private void OnOptionsChanged(List<WebhookConfig>? updated, string? _)
    {
        try
        {
            Apply(updated ?? []);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (_lastError != ex.Message)
                {
                    _lastError = ex.Message;
                    _logger.LogError(ex, "The webhooks configuration is invalid; the previous one stays in effect.");
                }
            }
        }
    }

    private IReadOnlyList<WebhookConfig> Apply(List<WebhookConfig> raw)
    {
        lock (_gate)
        {
            if (ReferenceEquals(raw, _lastRaw))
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
