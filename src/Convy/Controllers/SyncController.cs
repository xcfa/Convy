using System.Threading;
using System.Threading.Tasks;
using Convy.Middleware;
using Convy.Services.Sync;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Convy.Controllers;

[ApiController]
[Route("api/v1/sync")]
[ApiExplorerSettings(GroupName = "v1")]
public class SyncController : ControllerBase
{
    private readonly ISyncControlService _service;

    public SyncController(ISyncControlService service)
    {
        _service = service;
    }

    /// <summary>Returns the current sync state.</summary>
    [HttpGet]
    public SyncStatusDto GetStatus() => _service.GetStatus();

    /// <summary>Updates sync settings. Only provided fields are changed.</summary>
    [HttpPatch]
    public Task<SyncStatusDto> UpdateSettings(
        [FromBody] SyncSettingsUpdateDto dto, CancellationToken cancellationToken)
        => _service.UpdateSettingsAsync(dto, cancellationToken);

    /// <summary>
    /// Queues a sync cycle outside the schedule so finished downloads are placed right away.
    /// Meant for hooks such as qBittorrent's "run external program on torrent finished".
    /// </summary>
    [HttpPost("queue")]
    public IActionResult QueueSync()
    {
        _service.QueueSync();
        return Accepted(new { message = "Sync queued." });
    }

    /// <summary>Triggers a one-off sync cycle regardless of auto-sync state.</summary>
    [HttpPost("trigger")]
    public IActionResult TriggerSync()
        => _service.TryTriggerSync()
            ? Accepted(new { message = "Sync triggered." })
            : ProblemDetailsWriter.ToObjectResult(
                ProblemDetailsWriter.Create(StatusCodes.Status409Conflict, detail: "A sync cycle is already running."));
}
