using Microsoft.AspNetCore.Mvc;
using PowerBase.API.Attributes;
using PowerBase.Application.Common.Interfaces;
using PowerBase.API.Models;
using PowerBase.API.Models.Fields;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Fields.Commands.BulkCreateFields;
using PowerBase.Application.Fields.Commands.CreateField;
using PowerBase.Application.Fields.Commands.DeleteField;
using PowerBase.Application.Fields.Commands.UpdateField;
using PowerBase.Application.Fields.Commands.RestoreFieldVersion;
using PowerBase.Application.Fields.Queries.GetField;
using PowerBase.Application.Fields.Queries.ListFields;
using PowerBase.Application.Fields.Queries.ListFieldTypes;
using PowerBase.Application.Fields.Queries.GetFieldUsage;
using PowerBase.Application.Fields.Queries.ListFieldVersions;
using PowerBase.Application.Fields.Queries.GetFieldVersionDetail;
using PowerBase.Application.Fields.SnapshotJobs;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.API.Controllers;

[ApiController]
public class FieldsController : ControllerBase
{
    private readonly CreateFieldCommandHandler _createHandler;
    private readonly BulkCreateFieldsCommandHandler _bulkCreateHandler;
    private readonly UpdateFieldCommandHandler _updateHandler;
    private readonly DeleteFieldCommandHandler _deleteHandler;
    private readonly ListFieldsQueryHandler _listHandler;
    private readonly ListAllFieldsQueryHandler _listAllHandler;
    private readonly ListFieldTypesQueryHandler _listFieldTypesHandler;
    private readonly GetFieldQueryHandler _getHandler;
    private readonly RestoreFieldVersionCommandHandler _restoreVersionHandler;
    private readonly ListFieldVersionsQueryHandler _listVersionsHandler;
    private readonly GetFieldVersionDetailQueryHandler _getVersionDetailHandler;
    private readonly PowerBase.Application.Compute.IMaterializedFieldState? _materialized;

    public FieldsController(
        CreateFieldCommandHandler createHandler,
        BulkCreateFieldsCommandHandler bulkCreateHandler,
        UpdateFieldCommandHandler updateHandler,
        DeleteFieldCommandHandler deleteHandler,
        ListFieldsQueryHandler listHandler,
        ListAllFieldsQueryHandler listAllHandler,
        ListFieldTypesQueryHandler listFieldTypesHandler,
        GetFieldQueryHandler getHandler,
        RestoreFieldVersionCommandHandler restoreVersionHandler,
        ListFieldVersionsQueryHandler listVersionsHandler,
        GetFieldVersionDetailQueryHandler getVersionDetailHandler,
        PowerBase.Application.Compute.IMaterializedFieldState? materialized = null)
    {
        _createHandler = createHandler;
        _bulkCreateHandler = bulkCreateHandler;
        _updateHandler = updateHandler;
        _deleteHandler = deleteHandler;
        _listHandler = listHandler;
        _listAllHandler = listAllHandler;
        _listFieldTypesHandler = listFieldTypesHandler;
        _getHandler = getHandler;
        _restoreVersionHandler = restoreVersionHandler;
        _listVersionsHandler = listVersionsHandler;
        _getVersionDetailHandler = getVersionDetailHandler;
        _materialized = materialized;
    }

    /// <summary>Add a field to a table (also runs ALTER TABLE on the physical data table).</summary>
    [HttpPost("tables/{tableId:guid}/fields")]
    [RequireAppPermission(PermissionCodes.FieldsCreate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<FieldResponse>), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create(Guid tableId, [FromBody] CreateFieldRequest request, CancellationToken ct)
    {
        var command = new CreateFieldCommand(tableId, request.TypeCode, request.Label, request.Description, request.IsRequired, request.IsAuditable, request.Settings, request.DefaultValue, request.IsEncrypted);
        var result = await _createHandler.HandleAsync(command, ct);
        return StatusCode(StatusCodes.Status201Created, new ApiResponse<FieldResponse>(MapToResponse(result)));
    }

    /// <summary>Bulk-add multiple fields to a table in one call.</summary>
    [HttpPost("tables/{tableId:guid}/fields/bulk")]
    [RequireAppPermission(PermissionCodes.FieldsCreate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiListResponse<FieldResponse>), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BulkCreate(Guid tableId, [FromBody] BulkCreateFieldsRequest request, CancellationToken ct)
    {
        var items = request.Fields
            .Select(f => new BulkCreateFieldItem(f.TypeCode, f.Label, f.Description, f.IsRequired, f.IsAuditable, f.Settings, f.DefaultValue, f.IsEncrypted))
            .ToList();
        var command = new BulkCreateFieldsCommand(tableId, items);
        var results = await _bulkCreateHandler.HandleAsync(command, ct);
        var responses = results.Select(MapToResponse).ToList();
        return StatusCode(StatusCodes.Status201Created, new ApiListResponse<FieldResponse>(responses, responses.Count, 1, responses.Count));
    }

    /// <summary>List fields for a table. Supports paging, sorting (any grid column except Settings),
    /// search (by Label, case-insensitive, partial match), and dropdown/category filtering.</summary>
    [HttpGet("tables/{tableId:guid}/fields")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiListResponse<FieldListItemResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(
        Guid tableId,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string sortBy = "label",
        [FromQuery] string sortDirection = "asc",
        [FromQuery] string? filter = null,
        [FromServices] PowerBase.Application.Compute.IMaterializedFieldState materialized = null!,
        CancellationToken ct = default)
    {
        var sortDesc = string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase);
        var result = await _listHandler.HandleAsync(new ListFieldsQuery(tableId, pageNumber, pageSize, search, sortBy, sortDesc, filter), ct);
        var runtimeFieldIds = await materialized.RuntimeFieldIdsAsync(ct);   // never-stored fields are not sortable (D2)
        var items = result.Items.Select(f => MapToListItemResponse(f, runtimeFieldIds)).ToList();
        return Ok(new ApiListResponse<FieldListItemResponse>(items, result.Total, result.Page, result.PageSize));
    }

    /// <summary>Every field on a table in one call — same search/sort/filter as <see cref="List"/>,
    /// but genuinely unpaginated (no page/pageSize at all). Backs the Fields settings grid (which
    /// no longer paginates) and Field Detail's Prev/Next.</summary>
    [HttpGet("tables/{tableId:guid}/fields/all")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiListResponse<FieldListItemResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListAll(
        Guid tableId,
        [FromQuery] string? search = null,
        [FromQuery] string sortBy = "label",
        [FromQuery] string sortDirection = "asc",
        [FromQuery] string? filter = null,
        [FromServices] PowerBase.Application.Compute.IMaterializedFieldState materialized = null!,
        CancellationToken ct = default)
    {
        var sortDesc = string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase);
        var result = await _listAllHandler.HandleAsync(new ListAllFieldsQuery(tableId, search, sortBy, sortDesc, filter), ct);
        var runtimeFieldIds = await materialized.RuntimeFieldIdsAsync(ct);   // never-stored fields are not sortable (D2)
        var items = result.Items.Select(f => MapToListItemResponse(f, runtimeFieldIds)).ToList();
        return Ok(new ApiListResponse<FieldListItemResponse>(items, items.Count, 1, items.Count));
    }

    /// <summary>Get a single field's full details by its public ID.</summary>
    [HttpGet("tables/{tableId:guid}/fields/{publicId:guid}")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<FieldDetailResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid tableId, Guid publicId, CancellationToken ct)
    {
        var result = await _getHandler.HandleAsync(new GetFieldQuery(tableId, publicId), ct);
        return Ok(new ApiResponse<FieldDetailResponse>(
            MapToDetailResponse(result.Field, result.HasRecords, result.IsKeyField, result.RelationshipKeyUsages, await StoredReadyAsync(result.Field, ct))));
    }

    /// <summary>List every supported field type configuration (reference data — not tenant- or table-scoped).</summary>
    [HttpGet("/field-types")]
    [RequireAuth]
    [ProducesResponseType(typeof(ApiListResponse<FieldTypeResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> ListFieldTypes(CancellationToken ct)
    {
        var fieldTypes = await _listFieldTypesHandler.HandleAsync(new ListFieldTypesQuery(), ct);
        var items = fieldTypes.Select(MapToResponse).ToList();
        return Ok(new ApiListResponse<FieldTypeResponse>(items, items.Count, 1, items.Count));
    }

    /// <summary>Update a field's properties (label, required, searchable, reportable, etc.). Name is
    /// immutable after creation and cannot be changed here.</summary>
    [HttpPatch("tables/{tableId:guid}/fields/{publicId:guid}")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Update(Guid tableId, Guid publicId, [FromBody] UpdateFieldRequest request, CancellationToken ct)
    {
        await _updateHandler.HandleAsync(new UpdateFieldCommand(
            tableId, publicId,
            request.Label, request.Description,
            request.IsRequired, request.DefaultValue,
            request.IsSearchable, request.IsSortable,
            request.IsFilterable, request.IsReportable, request.IsAuditable,
            request.IsUnique, request.IsEncrypted, request.IsAutoFill, request.Settings, request.CommitMessage,
            request.SnapshotSourceFid, request.SnapshotEditable, IsSharedValues: request.IsSharedValues,
            InitializeSnapshotForExisting: request.InitializeSnapshotForExisting,
            CheckExistingForDuplicates: request.CheckExistingForDuplicates,
            HelpText: request.HelpText), ct);
        return NoContent();
    }

    /// <summary>Starts a background job that re-captures a Snapshot field's source value for every existing record of the
    /// table, overwriting the current values. Returns at once with the job; poll <c>snapshot/jobs/{jobId}</c> for progress.</summary>
    [HttpPost("tables/{tableId:guid}/fields/{publicId:guid}/snapshot/reinitialize")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<FieldSnapshotJobResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReinitializeSnapshot(
        [FromServices] FieldSnapshotJobService jobs, Guid tableId, Guid publicId, CancellationToken ct)
    {
        var result = await jobs.StartAsync(tableId, publicId, ct);
        return Ok(new ApiResponse<FieldSnapshotJobResponse>(MapToSnapshotJobResponse(result)));
    }

    /// <summary>The Snapshot field's most recent Reinitialize job (null data when it never ran).</summary>
    [HttpGet("tables/{tableId:guid}/fields/{publicId:guid}/snapshot/jobs/latest")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<FieldSnapshotJobResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetLatestSnapshotJob(
        [FromServices] FieldSnapshotJobService jobs, Guid tableId, Guid publicId, CancellationToken ct)
    {
        var result = await jobs.GetLatestAsync(tableId, publicId, ct);
        return Ok(new ApiResponse<FieldSnapshotJobResponse?>(result is null ? null : MapToSnapshotJobResponse(result)));
    }

    /// <summary>Progress of one Reinitialize job.</summary>
    [HttpGet("tables/{tableId:guid}/fields/{publicId:guid}/snapshot/jobs/{jobId:guid}")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<FieldSnapshotJobResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSnapshotJob(
        [FromServices] FieldSnapshotJobService jobs, Guid tableId, Guid publicId, Guid jobId, CancellationToken ct)
    {
        var result = await jobs.GetAsync(tableId, publicId, jobId, ct);
        return Ok(new ApiResponse<FieldSnapshotJobResponse>(MapToSnapshotJobResponse(result)));
    }

    /// <summary>Stops a Reinitialize job: a queued one at once, a running one after its current chunk. Records already processed keep their new value.</summary>
    [HttpPost("tables/{tableId:guid}/fields/{publicId:guid}/snapshot/jobs/{jobId:guid}/cancel")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<FieldSnapshotJobResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelSnapshotJob(
        [FromServices] FieldSnapshotJobService jobs, Guid tableId, Guid publicId, Guid jobId, CancellationToken ct)
    {
        var result = await jobs.CancelAsync(tableId, publicId, jobId, ct);
        return Ok(new ApiResponse<FieldSnapshotJobResponse>(MapToSnapshotJobResponse(result)));
    }

    /// <summary>Repairs the saved value type of this table's Lookup fields: a lookup whose parent field's type was changed
    /// earlier can still say the old type (a Date lookup of what is now a Number), which hides it from places that read it —
    /// such as a Snapshot's source list. Safe to run any time; returns how many lookups were corrected.</summary>
    [HttpPost("tables/{tableId:guid}/fields/refresh-lookup-types")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<int>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RefreshLookupTypes(
        [FromServices] IAppTableRepository tableRepo, [FromServices] IAppFieldRepository fieldRepo,
        [FromServices] PowerBase.Application.Relationships.LookupResultTypeRepairService repair,
        Guid tableId, CancellationToken ct)
    {
        var table = await tableRepo.GetByPublicIdAsync(tableId, ct);
        var repaired = await repair.RepairTableAsync(await fieldRepo.ListByTableAsync(table.Id, ct), ct);
        return Ok(new ApiResponse<int>(repaired));
    }

    /// <summary>Paginated audit/version history for a field, newest first.</summary>
    [HttpGet("tables/{tableId:guid}/fields/{publicId:guid}/versions")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiListResponse<FieldVersionListItemResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListVersions(
        Guid tableId, Guid publicId,
        [FromQuery] int pageNumber = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var result = await _listVersionsHandler.HandleAsync(new ListFieldVersionsQuery(tableId, publicId, pageNumber, pageSize), ct);
        var items = result.Items.Select(v => MapToVersionListItemResponse(v, result.CurrentVersion)).ToList();
        return Ok(new ApiListResponse<FieldVersionListItemResponse>(items, result.Total, result.Page, result.PageSize));
    }

    /// <summary>Full per-property before/after for one version (Audit History's "View Details").</summary>
    [HttpGet("tables/{tableId:guid}/fields/{publicId:guid}/versions/{version:int}")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<FieldVersionDetailResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetVersionDetail(Guid tableId, Guid publicId, int version, CancellationToken ct)
    {
        var result = await _getVersionDetailHandler.HandleAsync(new GetFieldVersionDetailQuery(tableId, publicId, version), ct);
        return Ok(new ApiResponse<FieldVersionDetailResponse>(MapToVersionDetailResponse(result)));
    }

    /// <summary>Restores a field's settings to a prior version. Creates a brand-new version
    /// recording the restore rather than modifying the version being restored from — see
    /// RestoreFieldVersionCommandHandler.</summary>
    [HttpPost("tables/{tableId:guid}/fields/{publicId:guid}/versions/{version:int}/restore")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RestoreVersion(Guid tableId, Guid publicId, int version, [FromBody] RestoreFieldVersionRequest request, CancellationToken ct)
    {
        await _restoreVersionHandler.HandleAsync(new RestoreFieldVersionCommand(tableId, publicId, version, request.CommitMessage), ct);
        return NoContent();
    }

    /// <summary>Soft-delete a field (does not run DROP COLUMN).</summary>
    [HttpDelete("tables/{tableId:guid}/fields/{publicId:guid}")]
    [RequireAppPermission(PermissionCodes.FieldsDelete, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid tableId, Guid publicId, [FromQuery] bool force, CancellationToken ct)
    {
        await _deleteHandler.HandleAsync(new DeleteFieldCommand(tableId, publicId, force), ct);
        return NoContent();
    }

    /// <summary>Soft-delete multiple fields.</summary>
    [HttpDelete("tables/{tableId:guid}/fields")]
    [RequireAppPermission(PermissionCodes.FieldsDelete, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> BulkDelete(
        [FromServices] PowerBase.Application.Fields.Commands.BulkDeleteFields.BulkDeleteFieldsCommandHandler bulkDeleteHandler,
        Guid tableId, [FromBody] BulkDeleteFieldsRequest request, [FromQuery] bool force, CancellationToken ct)
    {
        await bulkDeleteHandler.HandleAsync(new PowerBase.Application.Fields.Commands.BulkDeleteFields.BulkDeleteFieldsCommand(tableId, request.FieldIds, force), ct);
        return NoContent();
    }

    /// <summary>Set (or reset) a table's key field. fieldFid = 0 resets to the default Record ID#.
    /// The key field is a display/identity choice only — it never rewrites existing relationship
    /// data, since a reference always stores the parent's (immutable) internal row Id.</summary>
    [HttpPost("tables/{tableId:guid}/fields/{fieldFid:int}/set-key")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetKey(
        [FromServices] PowerBase.Application.Fields.Commands.SetKey.SetKeyCommandHandler setKeyHandler,
        Guid tableId, int fieldFid, CancellationToken ct)
    {
        await setKeyHandler.HandleAsync(new PowerBase.Application.Fields.Commands.SetKey.SetKeyCommand(
            tableId, fieldFid == 0 ? null : fieldFid), ct);
        return NoContent();
    }

    /// <summary>Which fields of the table carry unresolved import notes (stand-in fields, rewritten formulas, anything an import could not
    /// carry over exactly), with the worst severity — what the fields grid marks. Fields without notes are not listed.</summary>
    [HttpGet("tables/{tableId:guid}/fields/import-notes")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiListResponse<FieldImportNoteSummaryResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ImportNoteSummaries(
        [FromServices] PowerBase.Application.Fields.ImportNotes.FieldImportNotesHandler handler,
        Guid tableId, CancellationToken ct)
    {
        var items = (await handler.SummarizeTableAsync(tableId, ct)).Select(s => new FieldImportNoteSummaryResponse
        {
            FieldPublicId = s.FieldPublicId, ActiveCount = s.ActiveCount, WarningCount = s.WarningCount, ErrorCount = s.ErrorCount,
            HasPlaceholder = s.HasPlaceholder, Severity = s.Severity,
        }).ToList();
        return Ok(new ApiListResponse<FieldImportNoteSummaryResponse>(items, items.Count, 1, items.Count));
    }

    /// <summary>The import notes of one field — why it is a stand-in, the complete original formula/definition, what could not be carried
    /// over. Separate from the field's own description and help text.</summary>
    [HttpGet("tables/{tableId:guid}/fields/{publicId:guid}/import-notes")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiListResponse<FieldImportNoteResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ImportNotes(
        [FromServices] PowerBase.Application.Fields.ImportNotes.FieldImportNotesHandler handler,
        Guid tableId, Guid publicId, CancellationToken ct)
    {
        var items = (await handler.ListForFieldAsync(tableId, publicId, ct)).Select(n => new FieldImportNoteResponse
        {
            PublicId = n.PublicId, Severity = n.Severity, Code = n.Code, Message = n.Message, RecommendedAction = n.RecommendedAction,
            SourceType = n.SourceType, SourceFieldId = n.SourceFieldId, IsPlaceholder = n.IsPlaceholder, OriginalDefinition = n.OriginalDefinition,
            OriginalMetadata = n.OriginalMetadata, CreatedOn = n.CreatedOn, ResolvedOn = n.ResolvedOn,
        }).ToList();
        return Ok(new ApiListResponse<FieldImportNoteResponse>(items, items.Count, 1, items.Count));
    }

    /// <summary>Marks all of the field's unresolved import notes resolved (the field was repaired, or the warning accepted). The notes are kept
    /// as history; the warning indicator goes away.</summary>
    [HttpPost("tables/{tableId:guid}/fields/{publicId:guid}/import-notes/resolve")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResolveImportNotes(
        [FromServices] PowerBase.Application.Fields.ImportNotes.FieldImportNotesHandler handler,
        Guid tableId, Guid publicId, CancellationToken ct)
    {
        await handler.ResolveAsync(tableId, publicId, null, ct);
        return NoContent();
    }

    /// <summary>Marks one import note resolved.</summary>
    [HttpPost("tables/{tableId:guid}/fields/{publicId:guid}/import-notes/{noteId:guid}/resolve")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResolveImportNote(
        [FromServices] PowerBase.Application.Fields.ImportNotes.FieldImportNotesHandler handler,
        Guid tableId, Guid publicId, Guid noteId, CancellationToken ct)
    {
        await handler.ResolveAsync(tableId, publicId, noteId, ct);
        return NoContent();
    }

    /// <summary>Get field usage (where it is referenced in forms, reports, form rules, other fields' formulas and settings, and roles).</summary>
    [HttpGet("tables/{tableId:guid}/fields/{fieldId:guid}/usage")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<FieldUsageDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Usage(
        [FromServices] GetFieldUsageQueryHandler usageHandler,
        Guid tableId, Guid fieldId, [FromRoute(Name = "appId")] Guid? appId, CancellationToken ct)
    {
        var dto = await usageHandler.HandleAsync(new GetFieldUsageQuery(tableId, fieldId), ct);
        return Ok(new ApiResponse<FieldUsageDto>(dto));
    }

    /// <summary>Rebuilds the table's field-reference index (what the Usage tab reads) from its reports, forms, rules and fields.
    /// Backfills a table that predates the index and repairs drift; safe to run any time.</summary>
    [HttpPost("tables/{tableId:guid}/field-references/rebuild")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RebuildReferences(
        [FromServices] PowerBase.Application.FieldReferences.RebuildFieldReferencesCommandHandler rebuildHandler,
        Guid tableId, [FromRoute(Name = "appId")] Guid? appId, CancellationToken ct)
    {
        await rebuildHandler.HandleAsync(new PowerBase.Application.FieldReferences.RebuildFieldReferencesCommand(tableId), ct);
        return NoContent();
    }

    private static FieldSnapshotJobResponse MapToSnapshotJobResponse(FieldSnapshotJobStatusResult r) => new()
    {
        JobId = r.JobId,
        Status = r.Status,
        TotalCount = r.TotalCount,
        ProcessedCount = r.ProcessedCount,
        ChangedCount = r.ChangedCount,
        LastError = r.LastError,
        CreatedOn = r.CreatedOn,
        StartedOn = r.StartedOn,
        CompletedOn = r.CompletedOn,
    };

    private static FieldResponse MapToResponse(CreateFieldResult r) => new()
    {
        Id = r.Id,
        PublicId = r.PublicId,
        Name = r.Name,
        Label = r.Label,
        Description = r.Description,
        TypeCode = r.TypeCode,
        PhysicalColumnName = r.PhysicalColumnName,
        IsRequired = r.IsRequired,
        IsAuditable = r.IsAuditable,
        IsSystem = false,
        Fid = r.Fid,
        Settings = r.Settings,
        CreatedOn = r.CreatedOn,
        IsEncrypted = r.IsEncrypted,
        IsAutoFill = r.IsAutoFill,
    };

    private static FieldListItemResponse MapToListItemResponse(AppFieldListItemDto f, IReadOnlySet<long> runtimeFieldIds) => new()
    {
        Id = f.Id,
        PublicId = f.PublicId,
        Name = f.Name,
        Label = f.Label,
        Description = f.Description,
        TypeCode = f.TypeCode,
        ResultTypeCode = f.ResultTypeCode,
        CalculatedResultType = f.CalculatedResultType,
        IsRequired = f.IsRequired,
        IsSearchable = f.IsSearchable,
        IsSortable = f.IsSortable && !runtimeFieldIds.Contains(f.Id),
        IsFilterable = f.IsFilterable,
        IsReportable = f.IsReportable,
        IsAuditable = f.IsAuditable,
        IsUnique = f.IsUnique,
        IsSystem = f.IsSystem,
        IsAutoFill = f.IsAutoFill,
        SnapshotSourceFid = f.SnapshotSourceFid,
        SnapshotEditable = f.SnapshotEditable,
        IsSharedValues = f.IsSharedValues,
        Fid = f.Fid,
        CreatedOn = f.CreatedOn,
        IsKeyField = f.IsKeyField,
    };

    /// <summary>Formula fields only: the stored column is built and may be read now (switched on, Ready, compute on for the tenant), from the
    /// same live, seconds-fresh state the reports use — not from the field metadata cache, which the compute worker does not refresh.</summary>
    private async Task<bool?> StoredReadyAsync(AppField f, CancellationToken ct) =>
        !PowerBase.Application.Fields.Common.UniqueFormulaGuard.IsFormula(f.TypeCode) ? null
        : _materialized is not null && (await _materialized.ReadyFieldIdsAsync(ct)).Contains(f.Id);

    private static FieldDetailResponse MapToDetailResponse(AppField f, bool hasRecords, bool isKeyField, IReadOnlyList<string>? relationshipKeyUsages,
        bool? storedReady = null) => new()
    {
        Id = f.Id,
        PublicId = f.PublicId,
        Name = f.Name,
        Label = f.Label,
        Description = f.Description,
        TypeCode = f.TypeCode,
        DefaultValue = f.DefaultValue,
        IsRequired = f.IsRequired,
        IsSearchable = f.IsSearchable,
        IsSortable = f.IsSortable,
        IsFilterable = f.IsFilterable,
        IsReportable = f.IsReportable,
        IsAuditable = f.IsAuditable,
        IsUnique = f.IsUnique,
        IsSystem = f.IsSystem,
        IsEncrypted = f.IsEncrypted,
        IsAutoFill = f.IsAutoFill,
        SnapshotSourceFid = f.SnapshotSourceFid,
        SnapshotEditable = f.SnapshotEditable,
        IsSharedValues = f.IsSharedValues,
        Fid = f.Fid,
        Settings = f.Settings,
        CreatedOn = f.CreatedOn,
        HasRecords = hasRecords,
        IsKeyField = isKeyField,
        RelationshipKeyUsages = relationshipKeyUsages ?? [],
        StoredReady = storedReady,
    };

    private static FieldVersionListItemResponse MapToVersionListItemResponse(
        PowerBase.Application.Common.Interfaces.FieldVersionListItem v, int currentVersion) => new()
    {
        Version = v.Version,
        ChangeType = v.ChangeType.ToString(),
        RestoredFromVersion = v.RestoredFromVersion,
        CommitMessage = v.CommitMessage,
        ChangedByName = v.ChangedByName,
        ChangedOn = v.ChangedOn,
        ChangedPropertiesSummary = v.ChangedPropertiesSummary,
        IsCurrent = v.Version == currentVersion,
    };

    private static FieldVersionDetailResponse MapToVersionDetailResponse(FieldVersionDetailResult r) => new()
    {
        Version = r.Version,
        CommitMessage = r.CommitMessage,
        ChangedByName = r.ChangedByName,
        ChangedOn = r.ChangedOn,
        RestoredFromVersion = r.RestoredFromVersion,
        IsCurrent = r.IsCurrent,
        CurrentVersion = r.CurrentVersion,
        Changes = r.Changes.Select(c => new FieldChangeResponse
        {
            PropertyName = c.PropertyName,
            OldValue = c.OldValue,
            NewValue = c.NewValue,
        }).ToList(),
        ChangesFromCurrent = r.ChangesFromCurrent.Select(c => new FieldChangeResponse
        {
            PropertyName = c.PropertyName,
            OldValue = c.OldValue,
            NewValue = c.NewValue,
        }).ToList(),
    };

    private static FieldTypeResponse MapToResponse(FieldType ft) => new()
    {
        Code = ft.Code,
        DisplayName = ft.DisplayName,
        Category = ft.Category,
        SqlDataType = ft.SqlDataType,
        Icon = ft.Icon,
    };
}
