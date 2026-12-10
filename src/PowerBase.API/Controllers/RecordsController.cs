using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using PowerBase.API.Attributes;
using PowerBase.Application.Common.Interfaces;
using PowerBase.API.Models;
using PowerBase.API.Models.Records;
using PowerBase.Application.Records;
using PowerBase.Application.Records.Commands.BulkCreateRecords;
using PowerBase.Application.Records.Commands.BulkDeleteRecords;
using PowerBase.Application.Records.Commands.CreateRecord;
using PowerBase.Application.Records.Commands.DeleteRecord;
using PowerBase.Application.Records.Commands.InvokeButtonAction;
using PowerBase.Application.Records.Commands.MassUpdateRecords;
using PowerBase.Application.Records.Commands.UpdateRecord;
using PowerBase.Application.Records.Queries.GetRecord;
using PowerBase.Application.Records.Queries.ListRecords;
using PowerBase.Application.Records.Queries.GetDistinctFieldValues;
namespace PowerBase.API.Controllers;

[ApiController]
public class RecordsController : ControllerBase
{
    private readonly CreateRecordCommandHandler _createHandler;
    private readonly UpdateRecordCommandHandler _updateHandler;
    private readonly DeleteRecordCommandHandler _deleteHandler;
    private readonly BulkDeleteRecordsCommandHandler _bulkDeleteHandler;
    private readonly BulkCreateRecordsCommandHandler _bulkCreateHandler;
    private readonly MassUpdateRecordsCommandHandler _massUpdateHandler;
    private readonly ListRecordsQueryHandler _listHandler;
    private readonly GetRecordQueryHandler _getHandler;
    private readonly GetDistinctFieldValuesQueryHandler _distinctHandler;
    private readonly InvokeButtonActionCommandHandler _invokeButtonHandler;
    private readonly IAppAccessService _appAccessService;
    private readonly PowerBase.Application.Records.Queries.GetModifiableRecordIds.GetModifiableRecordIdsQueryHandler _modifiableHandler;

    public RecordsController(
        CreateRecordCommandHandler createHandler,
        UpdateRecordCommandHandler updateHandler,
        DeleteRecordCommandHandler deleteHandler,
        BulkDeleteRecordsCommandHandler bulkDeleteHandler,
        BulkCreateRecordsCommandHandler bulkCreateHandler,
        MassUpdateRecordsCommandHandler massUpdateHandler,
        ListRecordsQueryHandler listHandler,
        GetRecordQueryHandler getHandler,
        GetDistinctFieldValuesQueryHandler distinctHandler,
        InvokeButtonActionCommandHandler invokeButtonHandler,
        IAppAccessService appAccessService,
        PowerBase.Application.Records.Queries.GetModifiableRecordIds.GetModifiableRecordIdsQueryHandler modifiableHandler)
    {
        _createHandler = createHandler;
        _updateHandler = updateHandler;
        _deleteHandler = deleteHandler;
        _bulkDeleteHandler = bulkDeleteHandler;
        _bulkCreateHandler = bulkCreateHandler;
        _massUpdateHandler = massUpdateHandler;
        _listHandler = listHandler;
        _getHandler = getHandler;
        _distinctHandler = distinctHandler;
        _invokeButtonHandler = invokeButtonHandler;
        _appAccessService = appAccessService;
        _modifiableHandler = modifiableHandler;
    }

    /// <summary>Of the given record ids, the ones the current user may edit / delete under the role's Modify
    /// Custom Rules (up to 500). Drives which rows show Edit / Delete; the write endpoints enforce the same rules.</summary>
    [HttpPost("tables/{tableId:guid}/records/can-modify")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<Guid>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> CanModify(Guid tableId, [FromBody] BulkDeleteRequest request, CancellationToken ct)
    {
        var ids = await _modifiableHandler.HandleAsync(
            new PowerBase.Application.Records.Queries.GetModifiableRecordIds.GetModifiableRecordIdsQuery(tableId, request.Ids), ct);
        return Ok(new ApiResponse<IReadOnlyList<Guid>>(ids));
    }

    /// <summary>Get distinct values for a field in a table.</summary>
    [HttpGet("tables/{tableId:guid}/records/distinct/{fieldId:int}")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<DistinctValuesResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDistinct(Guid tableId, int fieldId, [FromQuery] int limit = 25, [FromQuery] string? subField = null, CancellationToken ct = default)
    {
        // Through the shared answer cache (see DataAnswerCaching): an answer lives until a table it read is written, or a permission,
        // field or other metadata changes. The handler keeps answers it must not store (decrypted values) out by itself.
        var question = System.Text.Json.JsonSerializer.Serialize(new object?[] { tableId, fieldId, limit, subField });
        return await PowerBase.API.Services.DataAnswerCaching.OkAsync(this, "distinct", tableId, question, question,
            async () => new ApiResponse<DistinctValuesResponse>(await _distinctHandler.HandleAsync(new GetDistinctFieldValuesQuery(tableId, fieldId, limit, subField), ct)), ct);
    }

    /// <summary>Insert a new record into a table.</summary>
    [HttpPost("tables/{tableId:guid}/records")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<RecordResponse>), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Create(Guid tableId, [FromBody] CreateRecordRequest request, CancellationToken ct)
    {
        var command = new CreateRecordCommand(tableId, ParseFieldValues(request.Fields), request.ReportId, request.FormId);
        var result = await _createHandler.HandleAsync(command, ct);
        return StatusCode(StatusCodes.Status201Created, new ApiResponse<RecordResponse>(MapToResponse(result)));
    }

    /// <summary>List records for a table (paged).</summary>
    [HttpGet("tables/{tableId:guid}/records")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiListResponse<RecordResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(
        Guid tableId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] int? filterFid = null,
        [FromQuery] string? filterValue = null,
        CancellationToken ct = default)
    {
        var result = await _listHandler.HandleAsync(new ListRecordsQuery(tableId, page, pageSize, filterFid, filterValue), ct);
        var items = result.Items.Select(MapToResponse).ToList();
        return Ok(new ApiListResponse<RecordResponse>(items, result.TotalCount, result.Page, result.PageSize, result.TotalCountIsCapped));
    }

    /// <summary>Get a single record by its public ID.</summary>
    [HttpGet("tables/{tableId:guid}/records/{id:guid}")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<RecordResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid tableId, Guid id, CancellationToken ct)
    {
        var result = await _getHandler.HandleAsync(new GetRecordQuery(tableId, id), ct);
        return Ok(new ApiResponse<RecordResponse>(MapToResponse(result)));
    }

    /// <summary>Get a single record by its numeric Record ID# (the value in the /rid/{n} URL).</summary>
    [HttpGet("tables/{tableId:guid}/records/by-number/{number:long}")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<RecordResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetByNumber(Guid tableId, long number, CancellationToken ct)
    {
        var id = await _getHandler.ResolveRecordNumberAsync(tableId, number, ct);
        var result = await _getHandler.HandleAsync(new GetRecordQuery(tableId, id), ct);
        return Ok(new ApiResponse<RecordResponse>(MapToResponse(result)));
    }

    /// <summary>Update specific fields on an existing record.</summary>
    [HttpPatch("tables/{tableId:guid}/records/{id:guid}")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Update(Guid tableId, Guid id, [FromBody] UpdateRecordRequest request, CancellationToken ct)
    {
        var command = new UpdateRecordCommand(tableId, id, ParseFieldValues(request.Fields), request.ReportId, request.IsGridEditSave, request.FormId);
        await _updateHandler.HandleAsync(command, ct);
        return NoContent();
    }

    [HttpGet("tables/{tableId:guid}/records/{id:guid}/files/{fid:long}/reservation")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    public async Task<IActionResult> GetFileReservation(Guid tableId, Guid id, long fid,
        [FromServices] FileReservationService fileReservationService, CancellationToken ct)
        => Ok(new ApiResponse<FileReservationResult>(await fileReservationService.GetAsync(tableId, id, fid, ct)));

    [HttpPost("tables/{tableId:guid}/records/{id:guid}/files/{fid:long}/reservation")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    public async Task<IActionResult> ReserveFile(Guid tableId, Guid id, long fid, [FromBody] FileReservationRequest request,
        [FromServices] FileReservationService fileReservationService, CancellationToken ct)
        => Ok(new ApiResponse<FileReservationResult>(await fileReservationService.ReserveAsync(tableId, id, fid, request.Comment, ct)));

    [HttpDelete("tables/{tableId:guid}/records/{id:guid}/files/{fid:long}/reservation")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    public async Task<IActionResult> ReleaseFileReservation(Guid tableId, Guid id, long fid,
        [FromServices] FileReservationService fileReservationService, CancellationToken ct)
        => Ok(new ApiResponse<FileReservationResult>(await fileReservationService.ReleaseAsync(tableId, id, fid, ct)));

    [HttpDelete("tables/{tableId:guid}/records/{id:guid}/files/{fid:long}/revisions")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    public async Task<IActionResult> DeleteFileRevision(Guid tableId, Guid id, long fid, [FromQuery] string path,
        [FromServices] FileReservationService fileReservationService, CancellationToken ct)
        => Ok(new ApiResponse<string?>(await fileReservationService.DeleteRevisionAsync(tableId, id, fid, path, ct)));

    [HttpPost("tables/{tableId:guid}/records/{id:guid}/files/{fid:long}/revisions/delete")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    public async Task<IActionResult> DeleteFileRevisions(Guid tableId, Guid id, long fid,
        [FromBody] DeleteFileRevisionsRequest request,
        [FromServices] FileReservationService fileReservationService, CancellationToken ct)
        => Ok(new ApiResponse<string?>(await fileReservationService.DeleteRevisionsAsync(tableId, id, fid, request.Paths, ct)));

    [HttpPost("tables/{tableId:guid}/records/{id:guid}/files/{fid:long}/revisions/restore")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    public async Task<IActionResult> RestoreFileRevision(Guid tableId, Guid id, long fid,
        [FromBody] RestoreFileRevisionRequest request,
        [FromServices] FileReservationService fileReservationService, CancellationToken ct)
        => Ok(new ApiResponse<string>(await fileReservationService.RestoreRevisionAsync(tableId, id, fid, request.Path, ct)));

    /// <summary>Downloads one version of a record's file attachment by Record ID# — what a Quickbase-style attachment link
    /// (<c>URLRoot() &amp; "up/" &amp; Dbid() &amp; "/a/r" &amp; [Record ID#] &amp; "/e26/v0"</c>) opens. Version 0 is the current file,
    /// N the file's revision N. The caller's role decides whether the record and field are visible.</summary>
    [HttpGet("tables/{tableId:guid}/records/by-rid/{rid:long}/files/{fid:long}/versions/{version:int}/download")]
    // Signed in first (a session, or the link's ?usertoken= sent as a user token): with nobody signed in — a wrong or
    // deleted token included — this answers 401 instead of failing on the missing workspace.
    [RequireAuth(Order = -1)]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadRecordFile(Guid tableId, long rid, long fid, int version,
        [FromServices] RecordFileDownloadService downloads, CancellationToken ct)
    {
        var file = await downloads.OpenAsync(tableId, rid, fid, version, ct);
        // An uploaded file is never a page of PowerBase: no type sniffing, and sandboxed if a browser shows it anyway.
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "sandbox";
        return File(file.Content, "application/octet-stream", file.FileName, enableRangeProcessing: true);
    }

    /// <summary>Pre-flight for an Action Button click: returns 204 if the button is currently
    /// usable, or the same error invoke would give (e.g. 410 when Link Expiration has passed).
    /// Writes nothing — lets the client avoid opening a capture dialog for an expired button.</summary>
    [HttpPost("tables/{tableId:guid}/records/{id:guid}/actions/{fid:int}/check")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    [ProducesResponseType(422)]
    public async Task<IActionResult> CheckButtonAction(Guid tableId, Guid id, int fid, CancellationToken ct)
    {
        await _invokeButtonHandler.CheckAvailabilityAsync(
            new InvokeButtonActionCommand(tableId, id, fid, null, null, null, null, null, null, null), ct);
        return NoContent();
    }

    /// <summary>Invoke an Action Button field on a record: resolves its configured gates and
    /// writes, applies them under the Rule-1 privileged-write exception (works without normal
    /// field-edit permission for exactly the button's configured targets), and returns the
    /// updated values for an in-place UI update (Rule 2 — no page refresh).</summary>
    [HttpPost("tables/{tableId:guid}/records/{id:guid}/actions/{fid:int}")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<InvokeButtonActionResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    [ProducesResponseType(422)]
    public async Task<IActionResult> InvokeButtonAction(Guid tableId, Guid id, int fid, [FromBody] InvokeButtonActionRequest request, CancellationToken ct)
    {
        var command = new InvokeButtonActionCommand(
            tableId, id, fid,
            request.PromptValue, request.CapturedFileRef, request.Password,
            request.GeoLat, request.GeoLng, request.GeoState, request.ClientNow);

        var result = await _invokeButtonHandler.HandleAsync(command, ct);

        var response = new InvokeButtonActionResponse
        {
            UpdatedFields = result.UpdatedFields.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
            Redirect = result.Redirect,
        };
        return Ok(new ApiResponse<InvokeButtonActionResponse>(response));
    }

    /// <summary>Add up to 500 records in one save — the new rows of a report's Grid Edit.
    /// All-or-nothing: every row gets the same checks as a single-record create (Required, Unique —
    /// also between the new rows themselves —, format, references, Custom Data Rule, Form Rules)
    /// before anything is written. A single failure fails the whole request with a 400 listing every
    /// violation (rowIndex, fieldId, constraintType, message); otherwise all rows are written in one
    /// transaction and returned in request order.</summary>
    [HttpPost("tables/{tableId:guid}/records/bulk-create")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<BulkCreateRecordsResponse>), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> BulkCreate(Guid tableId, [FromBody] BulkCreateRecordsRequest request, CancellationToken ct)
    {
        var command = new BulkCreateRecordsCommand(
            tableId, request.Records.Select(r => ParseFieldValues(r.Fields)).ToList(), request.ReportId, request.IsGridEditSave);
        var results = await _bulkCreateHandler.HandleAsync(command, ct);
        var response = new BulkCreateRecordsResponse { Records = results.Select(MapToResponse).ToList() };
        return StatusCode(StatusCodes.Status201Created, new ApiResponse<BulkCreateRecordsResponse>(response));
    }

    /// <summary>Bulk soft-delete up to 500 records by public ID.</summary>
    [HttpPost("tables/{tableId:guid}/records/bulk-delete")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> BulkDelete(Guid tableId, [FromBody] BulkDeleteRequest request, CancellationToken ct)
    {
        await _bulkDeleteHandler.HandleAsync(new BulkDeleteRecordsCommand(tableId, request.Ids), ct);
        return NoContent();
    }

    /// <summary>Apply the same field/value pairs to every listed record in one operation (up to 500).
    /// All-or-nothing: every record and field is validated against the fields' Required/Unique
    /// constraints (meta.AppField) before anything is written — a single validation failure fails the
    /// whole request with a 400 listing every violation (recordId, fieldId, constraint type, message).</summary>
    [HttpPost("tables/{tableId:guid}/records/mass-update")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<MassUpdateResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> MassUpdate(Guid tableId, [FromBody] MassUpdateRecordsRequest request, CancellationToken ct)
    {
        var command = new MassUpdateRecordsCommand(tableId, request.RecordIds, ParseFieldValues(request.Fields));
        var affected = await _massUpdateHandler.HandleAsync(command, ct);
        return Ok(new ApiResponse<MassUpdateResponse>(new MassUpdateResponse(affected)));
    }

    public record MassUpdateResponse(int UpdatedCount);

    /// <summary>Soft-delete a record.</summary>
    [HttpDelete("tables/{tableId:guid}/records/{id:guid}")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid tableId, Guid id, CancellationToken ct)
    {
        await _deleteHandler.HandleAsync(new DeleteRecordCommand(tableId, id), ct);
        return NoContent();
    }

    public record BulkDeleteRequest(List<Guid> Ids);
    public record FileReservationRequest(string? Comment);
    public record DeleteFileRevisionsRequest(List<string> Paths);
    public record RestoreFileRevisionRequest(string Path);

    private static IReadOnlyDictionary<long, object?> ParseFieldValues(Dictionary<string, JsonElement> fields)
    {
        var result = new Dictionary<long, object?>();
        foreach (var (key, el) in fields)
        {
            if (!long.TryParse(key, out var fieldId)) continue;
            result[fieldId] = el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.GetDecimal(),
                JsonValueKind.True => (object?)true,
                JsonValueKind.False => false,
                JsonValueKind.Array => JsonSerializer.Serialize(el),
                JsonValueKind.Null => null,
                JsonValueKind.Object => el, // passed as JsonElement; SplitRangeValue handles {start,end}
                _ => null,
            };
        }
        return result;
    }


    private static RecordResponse MapToResponse(RecordResult r) => new()
    {
        Id = r.Id,
        CreatedOn = r.CreatedOn,
        ModifiedOn = r.ModifiedOn,
        CreatedBy = r.CreatedBy,
        CreatedByName = r.CreatedByName,
        Fields = r.Fields,
    };
}
