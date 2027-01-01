using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Convy.Services.Webhooks;

/// <summary>
/// Persists one <c>linked</c> outbox row per matching active webhook at the end of a sync cycle.
/// The JSON body contains <c>event</c> (<c>"linked"</c>), <c>linked</c> (array of item property
/// objects), and <c>errors</c> (array of <c>{hash, error}</c> objects).
/// When explicit <see cref="WebhookConfig.Params"/> are set, only the configured body-place
/// params appear in each linked item; query-place params are emitted as repeated query parameters
/// (<c>?key=v1&amp;key=v2</c>) across items.
/// When no params are configured, every item property is included.
/// Only webhooks subscribed to <c>linked</c> (the default) are enqueued.
/// </summary>
public sealed class WebhookNotifier : IWebhookNotifier
{
    private readonly WebhookCatalog _catalog;
    private readonly IWebhookOutboxStore _outbox;
    private readonly IWebhookOutboxSignal? _signal;
    private readonly ILogger<WebhookNotifier> _logger;

    public WebhookNotifier(
        WebhookCatalog catalog,
        IWebhookOutboxStore outbox,
        IWebhookOutboxSignal? signal,
        ILogger<WebhookNotifier> logger)
    {
        _catalog = catalog;
        _outbox = outbox;
        _signal = signal;
        _logger = logger;
    }

    public async Task NotifyAsync(WebhookBatch batch, CancellationToken cancellationToken)
    {
        if (!batch.HasEntries)
        {
            return;
        }

        try
        {
            var items = new List<NewWebhookOutboxItem>();
            foreach (var target in _catalog.ActiveTargets)
            {
                if (!WebhookEvents.Subscribes(target.Config, WebhookEvents.Linked))
                {
                    continue;
                }

                var linked = FilterLinked(target.Config, batch.Linked);

                // Skip webhooks whose rule filter matched nothing this cycle and
                // that have no errors to report.
                if (linked.Count == 0 && batch.Errors.Count == 0)
                {
                    continue;
                }

                var (body, query) = BuildLinked(target.Config, linked, batch.Errors);
                var bodyJson = JsonSerializer.Serialize(body);
                items.Add(new NewWebhookOutboxItem(target.WebhookId, WebhookEvents.Linked, bodyJson, query));
            }

            if (items.Count == 0)
            {
                return;
            }

            await _outbox.EnqueueAsync(items, cancellationToken).ConfigureAwait(false);
            _signal?.Signal(items.Select(i => i.WebhookId));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Linking state has already been committed; an outbox failure must not fail the sync cycle.
            _logger.LogError(ex, "Could not persist linked webhook events to the outbox.");
        }
    }

    /// <summary>
    /// Selects the linked items a webhook should receive. A webhook with an
    /// empty <see cref="WebhookConfig.Names"/> list receives every linked item;
    /// otherwise only items routed by a rule whose name is in the list.
    /// </summary>
    private static List<WebhookLinkedItem> FilterLinked(
        WebhookConfig webhook, IReadOnlyList<WebhookLinkedItem> linked)
    {
        if (webhook.Names is not { Count: > 0 } names)
        {
            return [.. linked];
        }

        return linked
            .Where(l => l.RuleName is not null && names.Contains(l.RuleName))
            .ToList();
    }

    /// <summary>The <c>linked</c> request of a webhook: the body and the ordered query parameters.</summary>
    public static (object Body, IReadOnlyList<KeyValuePair<string, string>> Query) BuildLinked(
        WebhookConfig webhook,
        IReadOnlyList<WebhookLinkedItem> linked,
        IReadOnlyList<WebhookError> errors)
    {
        var hasExplicitParams = webhook.Params is { Count: > 0 };
        var queryParams = new List<KeyValuePair<string, string>>();

        var linkedItems = new List<Dictionary<string, string>>();
        foreach (var (_, properties) in linked)
        {
            var item = new Dictionary<string, string>();

            if (!hasExplicitParams)
            {
                foreach (var (key, value) in properties)
                {
                    item[key] = value;
                }
            }
            else
            {
                foreach (var param in webhook.Params!)
                {
                    var resolved = properties.GetValueOrDefault(param.Value, "");
                    if (param.Place == WebhookParamPlace.Body)
                    {
                        item[param.Name] = resolved;
                    }
                    else
                    {
                        queryParams.Add(new KeyValuePair<string, string>(param.Name, resolved));
                    }
                }
            }

            linkedItems.Add(item);
        }

        var errorItems = errors.Select(e => new Dictionary<string, string>
        {
            ["hash"] = e.Hash,
            ["error"] = e.Message,
        }).ToList();

        return (new { @event = WebhookEvents.Linked, linked = linkedItems, errors = errorItems }, queryParams);
    }
}
