using Microsoft.AspNetCore.Mvc;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.API.QuickbaseApi.V1.Models;
using PowerBase.API.QuickbaseApi.V1.Services;

namespace PowerBase.API.QuickbaseApi.V1.Controllers;

/// <summary>Quickbase-compatible "Records" API, version 1.</summary>
[Route(QbV1.ROUTE_PREFIX + "/records")]
[QbRestExceptionFilter, QbRequireAuth, QbRealmHostname, QbSortedJson]
public sealed class QbRecordsController : ControllerBase
{
    private readonly QbRecordService _records;
    public QbRecordsController(QbRecordService records) => _records = records;

    /// <summary>
    /// Live realm: JSON that does not parse → 400 "Invalid Input"; a JSON value that is not an object → "must be object";
    /// an empty body is read as {} so the service lists the missing keys ("Required key 'from' not found").
    /// </summary>
    private T Body<T>(T? request, Func<T> empty) where T : class
    {
        if (request is not null) return request;
        if (!ModelState.IsValid)
        {
            var error = ModelState.Values.SelectMany(v => v.Errors).FirstOrDefault();
            var text = error?.Exception?.Message ?? error?.ErrorMessage ?? "";
            if (text.Contains("could not be converted", StringComparison.Ordinal))
            {
                var described = QbJsonErrors.TypeError(text);
                // Live realm: where is "string or array", so a wrong type lists all three schema errors.
                if (described == "'where' must be string")
                    throw new QbApiException(400, "Bad Request", "Multiple errors found")
                    { Details = new[] { "'where' must be string", "'where' must be array", "'where' must match a schema in anyOf" } };
                throw QbApiException.BadRequest(described);
            }
            throw new QbApiException(400, "Invalid Input", QbJsonErrors.Describe(text));
        }
        return empty();
    }

    /// <summary>Insert/Update record(s) (Quickbase upsert): POST /v1/records. 207 when some rows failed (see metadata.lineErrors).</summary>
    [HttpPost]
    [ProducesResponseType(typeof(QbUpsertResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(QbUpsertResponse), StatusCodes.Status207MultiStatus)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Upsert([FromBody] QbUpsertRequest? request, CancellationToken ct)
    {
        request = Body(request, () => new QbUpsertRequest());
        // Quickbase never runs form rules on an API call (live realm 2026-12-08).
        V1.Services.QbRecordService.UpsertOutcome outcome;
        using (Application.Records.FormRuleBypass.Begin())
            outcome = await _records.UpsertAsync(request, ct);
        return StatusCode(outcome.HasLineErrors ? StatusCodes.Status207MultiStatus : StatusCodes.Status200OK, outcome.Response);
    }

    /// <summary>Delete record(s) (Quickbase deleteRecords): DELETE /v1/records with body { from, where }.</summary>
    [HttpDelete]
    [ProducesResponseType(typeof(QbDeleteRecordsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete([FromBody] QbDeleteRecordsRequest? request, CancellationToken ct)
    {
        request = Body(request, () => new QbDeleteRecordsRequest());
        return Ok(await _records.DeleteAsync(request, ct));
    }
    /// <summary>Query for data (Quickbase runQuery): POST /v1/records/query with body { from, select, where, sortBy, groupBy, options }.</summary>
    [HttpPost("query")]
    [ProducesResponseType(typeof(QbRunReportResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(QbErrorBody), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Query([FromBody] QbQueryRequest? request, CancellationToken ct)
    {
        request = Body(request, () => new QbQueryRequest());
        return Ok(await _records.QueryAsync(request, ct));
    }
}
