using Microsoft.AspNetCore.Mvc;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.API.QuickbaseApi.V1.Services;

namespace PowerBase.API.QuickbaseApi.V1.Controllers;

/// <summary>Quickbase-compatible "Apps" (getApp, getAppEvents) and "Relationships" (getRelationships) read APIs, version 1.</summary>
[Route(QbV1.ROUTE_PREFIX)]
[QbRestExceptionFilter, QbRequireAuth, QbRealmHostname, QbSortedJson]
public sealed class QbAppsController : ControllerBase
{
    private readonly QbAppService _apps;
    private readonly QbIdResolver _ids;
    public QbAppsController(QbAppService apps, QbIdResolver ids)
    {
        _apps = apps;
        _ids = ids;
    }

    /// <summary>Get an app (Quickbase getApp): GET /v1/apps/{appId}. appId: app Guid, numeric id or Quickbase dbid.</summary>
    [HttpGet("apps/{appId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetApp(string appId, CancellationToken ct) =>
        Ok(await _apps.GetAppAsync(await _ids.AppAsync(appId, "appId", ct), ct));

    /// <summary>Get app events (Quickbase getAppEvents): GET /v1/apps/{appId}/events.</summary>
    [HttpGet("apps/{appId}/events")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAppEvents(string appId, CancellationToken ct) =>
        Ok(await _apps.GetAppEventsAsync(await _ids.AppAsync(appId, "appId", ct), ct));

    /// <summary>Get relationships for a table (Quickbase getRelationships): GET /v1/tables/{tableId}/relationships?skip=N.</summary>
    [HttpGet("tables/{tableId}/relationships")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetRelationships(string tableId, [FromQuery] string? skip, CancellationToken ct)
    {
        // Live realm: skip must be an integer ("'skip' must be integer"); a negative one reads from the start.
        var skipValue = 0;
        if (!string.IsNullOrWhiteSpace(skip) && !int.TryParse(skip.Trim(), out skipValue))
            throw QbApiException.BadRequest("'skip' must be integer");
        return Ok(await _apps.GetRelationshipsAsync(await _ids.TableAsync(tableId, "tableId", ct), skipValue, ct));
    }
}
