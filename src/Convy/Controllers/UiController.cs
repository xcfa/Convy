using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Convy.Services.Diagnostics;
using Convy.Services.Media;
using Convy.Services.Sync;
using Convy.Services.Ui;
using Convy.Services.Webhooks;
using Convy.Ui;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Convy.Controllers;

/// <summary>The web UI's API. Signed-in users only (see <see cref="UiSetup"/>).</summary>
[ApiController]
[UiController]
[Route("api/ui")]
[Authorize(Policy = UiSetup.Policy)]
[ApiExplorerSettings(GroupName = "ui")]
[ServiceFilter(typeof(UiRequestErrorFilter))]
public sealed class UiController : ControllerBase
{
    private readonly UiAuthService _auth;
    private readonly UiStatusService _status;
    private readonly IUiStatusNotifier _statusNotifier;
    private readonly UiLogService _logs;
    private readonly MediaCatalogService _catalog;
    private readonly ISyncControlService _sync;
    private readonly DataBrowserService _data;
    private readonly WebhookAdminService _webhooks;
    private readonly RulesViewService _rules;
    private readonly AboutService _about;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly UiSseOptions _sseOptions;

    public UiController(
        UiAuthService auth,
        UiStatusService status,
        IUiStatusNotifier statusNotifier,
        UiLogService logs,
        MediaCatalogService catalog,
        ISyncControlService sync,
        DataBrowserService data,
        WebhookAdminService webhooks,
        RulesViewService rules,
        AboutService about,
        IOptions<JsonOptions> jsonOptions,
        IOptions<UiSseOptions> sseOptions)
    {
        _auth = auth;
        _status = status;
        _statusNotifier = statusNotifier;
        _logs = logs;
        _catalog = catalog;
        _sync = sync;
        _data = data;
        _webhooks = webhooks;
        _rules = rules;
        _about = about;
        _jsonOptions = jsonOptions.Value.JsonSerializerOptions;
        _sseOptions = sseOptions.Value;
    }

    /// <summary>The signed-in user.</summary>
    [HttpGet("me")]
    public UiUser Me() => _auth.Describe(User);

    /// <summary>Sync, downloaders, sources, storage check and job counts.</summary>
    [HttpGet("status")]
    public Task<UiStatus> Status(CancellationToken cancellationToken) => _status.GetAsync(cancellationToken);

    /// <summary>Live stream of system status snapshots over Server-Sent Events.</summary>
    [HttpGet("status/stream")]
    public async Task StatusStream(CancellationToken cancellationToken)
    {
        ConfigureSseResponse();

        using var subscription = _statusNotifier.Subscribe();
        try
        {
            var initial = await _status.GetAsync(cancellationToken).ConfigureAwait(false);
            await WriteSseEventAsync("status", JsonSerializer.Serialize(initial, _jsonOptions), id: null, cancellationToken)
                .ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                waitCts.CancelAfter(_sseOptions.StatusHeartbeatInterval);
                var notified = false;
                try
                {
                    if (await subscription.Reader.WaitToReadAsync(waitCts.Token).ConfigureAwait(false))
                    {
                        notified = true;
                    }
                    else
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Heartbeat interval elapsed.
                }

                if (notified)
                {
                    while (subscription.Reader.TryRead(out _))
                    {
                    }

                    if (_sseOptions.StatusDebounceInterval > TimeSpan.Zero)
                    {
                        await Task.Delay(_sseOptions.StatusDebounceInterval, cancellationToken).ConfigureAwait(false);
                        while (subscription.Reader.TryRead(out _))
                        {
                        }
                    }
                }

                var current = await _status.GetAsync(cancellationToken).ConfigureAwait(false);
                await WriteSseEventAsync("status", JsonSerializer.Serialize(current, _jsonOptions), id: null, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected.
        }
    }

    /// <summary>Recent log entries newer than <paramref name="after"/>, each with its job; only those of <paramref name="job"/> when given.</summary>
    [HttpGet("logs")]
    public Task<LogPage> Logs(
        long after = 0, LogSeverity level = LogSeverity.Information, string? q = null, string? job = null, int limit = 500,
        CancellationToken cancellationToken = default)
        => _logs.ReadAsync(after, level, q, job, limit, cancellationToken);

    /// <summary>Live stream of filtered log entries over Server-Sent Events.</summary>
    [HttpGet("logs/stream")]
    public async Task LogsStream(
        long after = 0, LogSeverity level = LogSeverity.Information, string? q = null, string? job = null, int limit = 500,
        CancellationToken cancellationToken = default)
    {
        var effectiveAfter = Math.Max(0L, after);
        if (long.TryParse(
                Request.Headers["Last-Event-ID"].FirstOrDefault(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var lastEventId)
            && lastEventId >= 0)
        {
            effectiveAfter = Math.Max(effectiveAfter, lastEventId);
        }

        ConfigureSseResponse();

        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var enumerator = _logs
            .StreamAsync(effectiveAfter, level, q, job, limit, streamCts.Token)
            .GetAsyncEnumerator(streamCts.Token);

        Task<bool>? moveNextTask = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                moveNextTask ??= enumerator.MoveNextAsync().AsTask();

                if (!moveNextTask.IsCompleted)
                {
                    using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var delayTask = Task.Delay(_sseOptions.LogKeepAliveInterval, pingCts.Token);
                    var completed = await Task.WhenAny(moveNextTask, delayTask).ConfigureAwait(false);
                    if (completed == moveNextTask)
                    {
                        await pingCts.CancelAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await WriteSseCommentAsync("ping", cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }

                var hasNext = await moveNextTask.ConfigureAwait(false);
                moveNextTask = null;
                if (!hasNext)
                {
                    break;
                }

                var item = enumerator.Current;
                if (item.Entry is { } entry)
                {
                    var payload = JsonSerializer.Serialize(entry, _jsonOptions);
                    await WriteSseEventAsync(
                            "log",
                            payload,
                            entry.Sequence.ToString(CultureInfo.InvariantCulture),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (item.ReadyLastSequence is { } readyLastSeq)
                {
                    var payload = JsonSerializer.Serialize(new { last_seq = readyLastSeq }, _jsonOptions);
                    await WriteSseEventAsync("ready", payload, id: null, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected.
        }
        finally
        {
            await streamCts.CancelAsync().ConfigureAwait(false);
            if (moveNextTask is not null && !moveNextTask.IsCompleted)
            {
                try
                {
                    await moveNextTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected on disconnect.
                }
            }
        }
    }

    /// <summary>Jobs, newest first.</summary>
    [HttpGet("jobs")]
    public Task<JobsResponse> Jobs(string? status, int? limit, CancellationToken cancellationToken)
        => _catalog.GetJobsAsync(status, limit, cancellationToken);

    /// <summary>Stops a job's download.</summary>
    [HttpPost("jobs/{jobId}/cancel")]
    public Task<CancelJobResponse> CancelJob(string jobId, CancellationToken cancellationToken)
        => _catalog.CancelJobAsync(jobId, cancellationToken);

    /// <summary>Queues a sync cycle now.</summary>
    [HttpPost("sync")]
    public IActionResult Sync()
    {
        _sync.QueueSync();
        return Accepted();
    }

    /// <summary>The tables that can be browsed.</summary>
    [HttpGet("data")]
    public Task<IReadOnlyList<DataTableInfo>> Tables(CancellationToken cancellationToken) => _data.GetTablesAsync(cancellationToken);

    /// <summary>One page of a table.</summary>
    [HttpGet("data/{table}")]
    public Task<DataPage> Table(
        string table, string? q, string? sort, bool desc = true, int offset = 0, int limit = 50, CancellationToken cancellationToken = default)
        => _data.ReadAsync(table, new DataQuery(q, sort, desc, offset, limit), cancellationToken);

    /// <summary>Webhooks from configuration.yml (read-only) and from the UI, with the events, fields and rules to choose from.</summary>
    [HttpGet("webhooks")]
    public WebhookListResponse Webhooks() => _webhooks.List();

    /// <summary>Creates a webhook.</summary>
    [HttpPost("webhooks")]
    public Task<WebhookDto> CreateWebhook([FromBody] WebhookInput input, CancellationToken cancellationToken)
        => _webhooks.CreateAsync(input, cancellationToken);

    /// <summary>Replaces a webhook created in the UI.</summary>
    [HttpPut("webhooks/{id:int}")]
    public Task<WebhookDto> UpdateWebhook(int id, [FromBody] WebhookInput input, CancellationToken cancellationToken)
        => _webhooks.UpdateAsync(id, input, cancellationToken);

    /// <summary>Deletes a webhook created in the UI.</summary>
    [HttpDelete("webhooks/{id:int}")]
    public Task DeleteWebhook(int id, CancellationToken cancellationToken) => _webhooks.DeleteAsync(id, cancellationToken);

    /// <summary>Sends a sample event to a webhook as it is in the editor and reports the answer.</summary>
    [HttpPost("webhooks/test")]
    public Task<WebhookTestResult> TestWebhook([FromBody] WebhookTestRequest request, CancellationToken cancellationToken)
        => _webhooks.TestAsync(request, cancellationToken);

    /// <summary>The rules file and the rules in effect.</summary>
    [HttpGet("rules")]
    public Task<RulesView> Rules(CancellationToken cancellationToken) => _rules.GetAsync(cancellationToken);

    /// <summary>Version, runtime, paths, search sources and Convy's settings with their sources (secrets hidden).</summary>
    [HttpGet("about")]
    public AboutInfo About() => _about.Get();

    private void ConfigureSseResponse()
    {
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";
    }

    private async Task WriteSseEventAsync(string eventName, string jsonPayload, string? id, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        if (id is not null)
        {
            builder.Append("id: ").Append(id).Append('\n');
        }

        builder.Append("event: ").Append(eventName).Append('\n');
        builder.Append("data: ").Append(jsonPayload).Append("\n\n");
        await Response.WriteAsync(builder.ToString(), cancellationToken).ConfigureAwait(false);
        await Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteSseCommentAsync(string comment, CancellationToken cancellationToken)
    {
        await Response.WriteAsync($": {comment}\n\n", cancellationToken).ConfigureAwait(false);
        await Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
