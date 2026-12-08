using Microsoft.AspNetCore.Mvc;
using PowerBase.API.Attributes;
using PowerBase.API.Models;
using PowerBase.API.Models.Records;
using PowerBase.API.Models.Relationships;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Commands.AddFormSection;
using PowerBase.Application.Relationships.Commands.AddLookupFields;
using PowerBase.Application.Relationships.Commands.AddSummaryField;
using PowerBase.Application.Relationships.Commands.CreateRelationship;
using PowerBase.Application.Relationships.Commands.DeleteRelationship;
using PowerBase.Application.Relationships.Commands.RemoveRelationshipField;
using PowerBase.Application.Relationships.Commands.UpdateDisplayKey;
using PowerBase.Application.Relationships.Commands.UpdateLookupSource;
using PowerBase.Application.Relationships.Commands.UpdateParentLink;
using PowerBase.Application.Relationships.Commands.UpdateProxyField;
using PowerBase.Application.Relationships.Commands.UpdateReferenceFilter;
using PowerBase.Application.Relationships.Commands.UpdateReferenceFormula;
using PowerBase.Application.Relationships.Commands.UpdateSummaryField;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Application.Records.Queries.ListRecords;
using PowerBase.Domain.Constants;
using PowerBase.Domain.FieldSettings;

namespace PowerBase.API.Controllers;

[ApiController]
public class RelationshipsController : ControllerBase
{
    private readonly CreateRelationshipCommandHandler _createHandler;
    private readonly DeleteRelationshipCommandHandler _deleteHandler;
    private readonly RelationshipQueriesHandler _queries;
    private readonly GetParentOptionsQueryHandler _parentOptions;
    private readonly IsParentAllowedQueryHandler _parentAllowed;
    private readonly GetChildRecordsForParentQueryHandler _childRecords;
    private readonly GetParentRecordQueryHandler _parentRecord;
    private readonly AddLookupFieldsCommandHandler _addLookups;
    private readonly AddSummaryFieldCommandHandler _addSummary;
    private readonly UpdateSummaryFieldCommandHandler _updateSummary;
    private readonly RemoveRelationshipFieldCommandHandler _removeField;
    private readonly UpdateDisplayKeyCommandHandler _updateDisplayKey;
    private readonly UpdateReferenceFilterCommandHandler _updateReferenceFilter;
    private readonly UpdateProxyFieldCommandHandler _updateProxyField;
    private readonly UpdateParentLinkCommandHandler _updateParentLink;
    private readonly AddRelationshipFormSectionCommandHandler _addFormSection;
    private readonly UpdateLookupSourceCommandHandler _updateLookupSource;
    private readonly GetLookupSourceOptionsQueryHandler _lookupSourceOptions;
    private readonly UpdateReferenceFormulaCommandHandler _updateReferenceFormula;

    /// <summary>Per-table Fields / Forms checks for relationship actions (Roles > Advanced Permissions).</summary>
    private RelationshipTableAccess TableAccess => HttpContext.RequestServices.GetRequiredService<RelationshipTableAccess>();

    public RelationshipsController(
        CreateRelationshipCommandHandler createHandler,
        DeleteRelationshipCommandHandler deleteHandler,
        RelationshipQueriesHandler queries,
        GetParentOptionsQueryHandler parentOptions,
        IsParentAllowedQueryHandler parentAllowed,
        GetChildRecordsForParentQueryHandler childRecords,
        GetParentRecordQueryHandler parentRecord,
        AddLookupFieldsCommandHandler addLookups,
        AddSummaryFieldCommandHandler addSummary,
        UpdateSummaryFieldCommandHandler updateSummary,
        RemoveRelationshipFieldCommandHandler removeField,
        UpdateDisplayKeyCommandHandler updateDisplayKey,
        UpdateReferenceFilterCommandHandler updateReferenceFilter,
        UpdateProxyFieldCommandHandler updateProxyField,
        UpdateParentLinkCommandHandler updateParentLink,
        AddRelationshipFormSectionCommandHandler addFormSection,
        UpdateLookupSourceCommandHandler updateLookupSource,
        GetLookupSourceOptionsQueryHandler lookupSourceOptions,
        UpdateReferenceFormulaCommandHandler updateReferenceFormula)
    {
        _updateReferenceFormula = updateReferenceFormula;
        _createHandler = createHandler;
        _deleteHandler = deleteHandler;
        _queries = queries;
        _parentOptions = parentOptions;
        _parentAllowed = parentAllowed;
        _childRecords = childRecords;
        _parentRecord = parentRecord;
        _addLookups = addLookups;
        _addSummary = addSummary;
        _updateSummary = updateSummary;
        _removeField = removeField;
        _updateDisplayKey = updateDisplayKey;
        _updateReferenceFilter = updateReferenceFilter;
        _updateProxyField = updateProxyField;
        _updateParentLink = updateParentLink;
        _addFormSection = addFormSection;
        _updateLookupSource = updateLookupSource;
        _lookupSourceOptions = lookupSourceOptions;
    }

    /// <summary>Create a one-to-many relationship (provisions the reference, lookup and summary fields).</summary>
    [HttpPost("apps/{appId:guid}/relationships")]
    [RequireAppPermission(PermissionCodes.FieldsCreate, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create(Guid appId, [FromBody] CreateRelationshipRequest request, CancellationToken ct)
    {
        // Creating a relationship is one action that changes both tables, so every part needs its permission there:
        // reference field + lookups on the child and Report Link / "Add …" fields on the parent (Create Fields on both),
        // the child's "Embedded for {parent}" report (Create Reports on the child) and the "{child} details" section
        // on the parent's forms (Update Forms on the parent). Roles > Advanced Permissions.
        await TableAccess.RequireOnTablesAsync(request.ParentTablePublicId, request.ChildTablePublicId, PermissionCodes.FieldsCreate, ct);
        await TableAccess.RequireOnTablesAsync(request.ChildTablePublicId, request.ChildTablePublicId, PermissionCodes.ReportsCreate, ct);
        await TableAccess.RequireOnTablesAsync(request.ParentTablePublicId, request.ParentTablePublicId, PermissionCodes.FormsUpdate, ct);
        var command = new CreateRelationshipCommand(
            appId,
            request.ParentTablePublicId,
            request.ChildTablePublicId,
            request.ReferenceFieldLabel,
            request.IsReferenceRequired,
            request.Lookups.Select(l => new CreateLookupSpec(l.SourceFid, l.Label)).ToList(),
            request.Summaries.Select(s => new CreateSummarySpec(s.Label, s.Function, s.TargetFid)).ToList(),
            request.ReferenceFieldFid,
            request.DisplayKeyFieldFid);
        var result = await _createHandler.HandleAsync(command, ct);
        return StatusCode(StatusCodes.Status201Created, new ApiResponse<RelationshipDto>(result));
    }

    /// <summary>List all relationships in an app.</summary>
    [HttpGet("apps/{appId:guid}/relationships")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiListResponse<RelationshipDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListByApp(Guid appId, CancellationToken ct)
    {
        var items = await _queries.ByAppAsync(appId, ct);
        return Ok(new ApiListResponse<RelationshipDto>(items, items.Count, 1, items.Count));
    }

    /// <summary>List relationships where the table is the parent or the child.</summary>
    [HttpGet("tables/{tableId:guid}/relationships")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiListResponse<RelationshipDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListByTable(Guid tableId, [FromServices] EmbeddedReportIdsFiller embeddedReports, CancellationToken ct)
    {
        var items = await _queries.ByTableAsync(tableId, ct);
        await embeddedReports.FillAsync(tableId, items, ct);
        return Ok(new ApiListResponse<RelationshipDto>(items, items.Count, 1, items.Count));
    }

    /// <summary>Get one relationship with its participating fields (drives the relationship detail page).</summary>
    [HttpGet("apps/{appId:guid}/relationships/{id:guid}")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid appId, Guid id, CancellationToken ct)
    {
        var dto = await _queries.GetAsync(id, ct);
        return Ok(new ApiResponse<RelationshipDto>(dto));
    }

    /// <summary>Get one relationship by its public id (does not require appId in route).</summary>
    [HttpGet("relationships/{relId:guid}")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByRelationshipId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid relId, CancellationToken ct)
    {
        var dto = await _queries.GetAsync(relId, ct);
        return Ok(new ApiResponse<RelationshipDto>(dto));
    }

    /// <summary>Add lookup fields to an existing relationship's child table.</summary>
    [HttpPost("apps/{appId:guid}/relationships/{id:guid}/lookups")]
    [RequireAppPermission(PermissionCodes.FieldsCreate, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AddLookups(Guid appId, Guid id, [FromBody] AddLookupFieldsRequest request, CancellationToken ct)
    {
        await TableAccess.RequireAsync(id, PermissionCodes.FieldsCreate, RelationshipTableAccess.Side.Child, ct); // lookups live on the child
        var command = new AddLookupFieldsCommand(id,
            request.Lookups.Select(l => new AddLookupSpec(l.SourceFid, l.Label)).ToList());
        var result = await _addLookups.HandleAsync(command, ct);
        return Ok(new ApiResponse<RelationshipDto>(result));
    }

    /// <summary>Add a summary field to an existing relationship's parent table.</summary>
    [HttpPost("apps/{appId:guid}/relationships/{id:guid}/summaries")]
    [RequireAppPermission(PermissionCodes.FieldsCreate, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AddSummary(Guid appId, Guid id, [FromBody] AddSummaryFieldRequest request, CancellationToken ct)
    {
        await TableAccess.RequireAsync(id, PermissionCodes.FieldsCreate, RelationshipTableAccess.Side.Parent, ct); // summaries live on the parent
        var command = new AddSummaryFieldCommand(id, request.Label, request.Function, request.TargetFid, request.MatchingCriteria,
            new CombinedTextOptions(request.Delimiter ?? SummaryFunctions.DefaultCombinedTextDelimiter,
                request.SortFid, request.SortDescending, request.DistinctValues));
        var result = await _addSummary.HandleAsync(command, ct);
        return Ok(new ApiResponse<RelationshipDto>(result));
    }

    /// <summary>Edit a summary field of a relationship: label, calculation, matching criteria and Combined Text options.
    /// A change of result type (e.g. Count → Combined Text) is refused with 409 while formulas, lookups or report
    /// filters depend on the field.</summary>
    [HttpPut("apps/{appId:guid}/relationships/{id:guid}/summaries/{fieldId:guid}")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateSummary(Guid appId, Guid id, Guid fieldId, [FromBody] UpdateSummaryFieldRequest request, CancellationToken ct)
    {
        await TableAccess.RequireOnFieldTableAsync(fieldId, PermissionCodes.FieldsUpdate, ct);
        var command = new UpdateSummaryFieldCommand(id, fieldId, request.Label, request.Function, request.TargetFid, request.MatchingCriteria,
            new CombinedTextOptions(request.Delimiter ?? SummaryFunctions.DefaultCombinedTextDelimiter,
                request.SortFid, request.SortDescending, request.DistinctValues),
            request.CommitMessage);
        var result = await _updateSummary.HandleAsync(command, ct);
        return Ok(new ApiResponse<RelationshipDto>(result));
    }

    /// <summary>Change an existing relationship's display key override (scoped to this relationship only).</summary>
    [HttpPatch("apps/{appId:guid}/relationships/{id:guid}/display-key")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateDisplayKey(Guid appId, Guid id, [FromBody] UpdateDisplayKeyRequest request, CancellationToken ct)
    {
        await TableAccess.RequireAsync(id, PermissionCodes.FieldsUpdate, RelationshipTableAccess.Side.Child, ct); // the reference field (child)
        var result = await _updateDisplayKey.HandleAsync(new UpdateDisplayKeyCommand(id, request.DisplayKeyFieldFid), ct);
        return Ok(new ApiResponse<RelationshipDto>(result));
    }

    /// <summary>Choose the relationship's reference proxy: a lookup of this relationship or a formula field on the
    /// child table that stands in for the Reference on forms and reports. Null clears it.</summary>
    [HttpPatch("apps/{appId:guid}/relationships/{id:guid}/proxy")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateProxyField(Guid appId, Guid id, [FromBody] UpdateProxyFieldRequest request, CancellationToken ct)
    {
        await TableAccess.RequireAsync(id, PermissionCodes.FieldsUpdate, RelationshipTableAccess.Side.Child, ct); // the reference field (child)
        var result = await _updateProxyField.HandleAsync(new UpdateProxyFieldCommand(id, request.ProxyFid), ct);
        return Ok(new ApiResponse<RelationshipDto>(result));
    }

    /// <summary>Turn "Display as a link to the parent record" on or off for the relationship's reference field or one
    /// of its lookup fields.</summary>
    [HttpPatch("apps/{appId:guid}/relationships/{id:guid}/fields/{fieldId:guid}/parent-link")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateParentLink(Guid appId, Guid id, Guid fieldId, [FromBody] UpdateParentLinkRequest request, CancellationToken ct)
    {
        await TableAccess.RequireOnFieldTableAsync(fieldId, PermissionCodes.FieldsUpdate, ct);
        var result = await _updateParentLink.HandleAsync(new UpdateParentLinkCommand(id, fieldId, request.DisplayAsLinkToParent), ct);
        return Ok(new ApiResponse<RelationshipDto>(result));
    }

    /// <summary>Lookup field options: the table's Reference fields (one per relationship it is the child of) and, for each,
    /// the parent fields compatible with the type of value the lookup shows — plus the current choice.</summary>
    [HttpGet("tables/{tableId:guid}/fields/{fieldId:guid}/lookup-source-options")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<LookupSourceOptionsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> LookupSourceOptions(Guid tableId, Guid fieldId, CancellationToken ct)
    {
        var result = await _lookupSourceOptions.HandleAsync(tableId, fieldId, ct);
        return Ok(new ApiResponse<LookupSourceOptionsDto>(result));
    }

    /// <summary>Lookup field options: point a Lookup at another Reference field (an existing relationship — none is
    /// created) and/or another compatible Value field on that relationship's parent table.</summary>
    [HttpPut("tables/{tableId:guid}/fields/{fieldId:guid}/lookup-source")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<LookupSourceOptionsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateLookupSource(Guid tableId, Guid fieldId, [FromBody] UpdateLookupSourceRequest request, CancellationToken ct)
    {
        await _updateLookupSource.HandleAsync(
            new UpdateLookupSourceCommand(tableId, fieldId, request.RelationshipId, request.SourceFid, request.CommitMessage), ct);
        var result = await _lookupSourceOptions.HandleAsync(tableId, fieldId, ct);
        return Ok(new ApiResponse<LookupSourceOptionsDto>(result));
    }

    /// <summary>Make a Reference calculated by a formula (of the chosen formula type): gives every record the parent the
    /// formula points at, replacing what was picked. A blank expression is rejected; going back to a normal Reference is
    /// Change Type to a regular type.</summary>
    [HttpPut("tables/{tableId:guid}/fields/{fieldId:guid}/reference-formula")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<UpdateReferenceFormulaResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateReferenceFormula(Guid tableId, Guid fieldId, [FromBody] UpdateReferenceFormulaRequest request, CancellationToken ct)
    {
        var result = await _updateReferenceFormula.HandleAsync(
            new UpdateReferenceFormulaCommand(tableId, fieldId, request.Expression, request.CommitMessage, request.TargetTypeCode), ct);
        return Ok(new ApiResponse<UpdateReferenceFormulaResult>(result));
    }

    /// <summary>Set the dependent-dropdown conditions of the relationship's Reference field (empty clears them).</summary>
    [HttpPut("apps/{appId:guid}/relationships/{id:guid}/reference-filter")]
    [RequireAppPermission(PermissionCodes.FieldsUpdate, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateReferenceFilter(Guid appId, Guid id, [FromBody] UpdateReferenceFilterRequest request, CancellationToken ct)
    {
        await TableAccess.RequireAsync(id, PermissionCodes.FieldsUpdate, RelationshipTableAccess.Side.Child, ct); // the reference field (child)
        var conditions = request.Conditions
            .Select(c => new ReferenceFilterConditionInput(c.FormFid, c.ParentFid, c.JunctionTableId, c.JunctionParentFid, c.JunctionValueFid))
            .ToList();
        var result = await _updateReferenceFilter.HandleAsync(new UpdateReferenceFilterCommand(id, conditions, request.FilterTree, request.FilterDisabled, request.ShowAllWhenBlank), ct);
        return Ok(new ApiResponse<RelationshipDto>(result));
    }

    /// <summary>Remove a single lookup or summary field from a relationship.</summary>
    [HttpDelete("apps/{appId:guid}/relationships/{id:guid}/fields/{fieldId:guid}")]
    [RequireAppPermission(PermissionCodes.FieldsDelete, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<RelationshipDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveField(Guid appId, Guid id, Guid fieldId, CancellationToken ct)
    {
        await TableAccess.RequireOnFieldTableAsync(fieldId, PermissionCodes.FieldsDelete, ct);
        var result = await _removeField.HandleAsync(new RemoveRelationshipFieldCommand(id, fieldId), ct);
        return Ok(new ApiResponse<RelationshipDto>(result));
    }

    /// <summary>Adds a "{Child} details" section (embedded report + "Add {Child}" link) to the parent table's forms that
    /// auto-add new fields. Called by the relationship wizard once it has created the relationship's embedded report.</summary>
    [HttpPost("relationships/{relId:guid}/form-sections")]
    [RequireAppPermission(PermissionCodes.FormsUpdate, AppAccessResolver.ByRelationshipId)]
    [ProducesResponseType(typeof(ApiResponse<int>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AddFormSection(Guid relId, [FromBody] AddRelationshipFormSectionRequest request, CancellationToken ct)
    {
        await TableAccess.RequireAsync(relId, PermissionCodes.FormsUpdate, RelationshipTableAccess.Side.Parent, ct); // adds a section to the parent's forms
        var added = await _addFormSection.HandleAsync(new AddRelationshipFormSectionCommand(relId, request.ReportPublicId, request.ReportName), ct);
        return Ok(new ApiResponse<int>(added));
    }

    /// <summary>Delete a relationship and its lookup/summary fields. The reference field is kept as a real field of the
    /// parent key's type (or its original type, when it was converted from an existing field).</summary>
    [HttpDelete("apps/{appId:guid}/relationships/{id:guid}")]
    [RequireAppPermission(PermissionCodes.FieldsDelete, AppAccessResolver.ByAppId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid appId, Guid id, [FromQuery] bool force, CancellationToken ct)
    {
        // Removes the reference field (child) and the link / summary fields (parent).
        await TableAccess.RequireAsync(id, PermissionCodes.FieldsDelete, RelationshipTableAccess.Side.Both, ct);
        await _deleteHandler.HandleAsync(new DeleteRelationshipCommand(id, force), ct);
        return NoContent();
    }

    /// <summary>List selectable parent records for a Reference field picker.</summary>
    [HttpGet("tables/{tableId:guid}/relationships/{relId:guid}/parent-options")]
    [RequireAppPermission(PermissionCodes.RecordsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<ParentOptionsResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ParentOptions(
        Guid tableId, Guid relId, [FromQuery] string? search, [FromQuery] int take,
        [FromQuery] string? filterValues, [FromQuery] string? selectedRecordId, [FromQuery] Guid? elementId,
        CancellationToken ct, [FromQuery] int skip = 0)
    {
        if (!TryParseFilterValues(filterValues, out var values))
            return InvalidFilterValues();
        async Task<object> Run()
        {
            var result = await _parentOptions.HandleAsync(relId, search, take, values, selectedRecordId, elementId, ct, skip);
            return new ApiResponse<ParentOptionsResponse>(new ParentOptionsResponse(result.Headers, result.Options, result.HasMore));
        }

        // Only the list as it opens (no text typed yet) is kept: every typed search is a different question and would fill the cache
        // with answers nobody asks twice. Pickers on a report or a lookup choice keep out of it themselves (see the handler).
        if (!string.IsNullOrWhiteSpace(search)) return Ok(await Run());
        var question = System.Text.Json.JsonSerializer.Serialize(new object?[]
        {
            relId, elementId, take, skip, selectedRecordId, search ?? "",
            values?.OrderBy(kv => kv.Key).Select(kv => new object?[] { kv.Key, kv.Value }),
        });
        // Without the page, the selected record and the form's values: every call for this list reads the same tables.
        return await PowerBase.API.Services.DataAnswerCaching.OkAsync(this, "parent-options", relId, question, $"{relId:N}|{elementId:N}", Run, ct);
    }

    /// <summary>Whether one parent record passes the Reference field's dropdown filter (i.e. the picker
    /// would offer it). A single exists-check, for callers that only need yes/no — e.g. deciding whether
    /// an "Add child" action may link a new child to this parent — instead of loading picker options.</summary>
    [HttpGet("tables/{tableId:guid}/relationships/{relId:guid}/parent-allowed/{recordId}")]
    [RequireAppPermission(PermissionCodes.RecordsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<ParentAllowedResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ParentAllowed(
        Guid tableId, Guid relId, string recordId, [FromQuery] string? filterValues, CancellationToken ct)
    {
        if (!TryParseFilterValues(filterValues, out var values))
            return InvalidFilterValues();
        var allowed = await _parentAllowed.HandleAsync(relId, recordId, values, ct);
        return Ok(new ApiResponse<ParentAllowedResponse>(new ParentAllowedResponse(allowed)));
    }

    /// <summary>Values the picked parent record fills into the form fields this Reference's dropdown depends on: with "show
    /// all until chosen" an Activity can be picked first, and fills the Task Type. Fid → value; empty when "show all" is
    /// off. The client fills only fields that are still blank.</summary>
    [HttpGet("tables/{tableId:guid}/relationships/{relId:guid}/controlling-fill/{recordId}")]
    [RequireAppPermission(PermissionCodes.RecordsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<ControllingFillResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ControllingFill(
        Guid tableId, Guid relId, string recordId, [FromServices] GetControllingFillQueryHandler controllingFill, CancellationToken ct)
    {
        var values = await controllingFill.HandleAsync(relId, recordId, ct);
        return Ok(new ApiResponse<ControllingFillResponse>(
            new ControllingFillResponse(values.ToDictionary(kv => kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), kv => kv.Value))));
    }

    /// <summary>The parent record a child record's Reference points at, so a field set to link to its parent can open it. Data is null
    /// when the record has no parent or the user can't open it; 404 when the child record isn't one the user can open.</summary>
    [HttpGet("tables/{tableId:guid}/relationships/{relId:guid}/parent-record/{recordId:guid}")]
    [RequireAppPermission(PermissionCodes.RecordsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<ParentRecordLink>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ParentRecord(Guid tableId, Guid relId, Guid recordId, CancellationToken ct)
    {
        var link = await _parentRecord.HandleAsync(tableId, relId, recordId, ct);
        return Ok(new ApiResponse<ParentRecordLink?>(link));
    }

    /// <summary>filterValues: JSON object {"&lt;fid&gt;": "&lt;current form value&gt;"} for a dependent dropdown.</summary>
    private static bool TryParseFilterValues(string? filterValues, out Dictionary<int, string?>? values)
    {
        values = null;
        if (string.IsNullOrWhiteSpace(filterValues)) return true;
        try
        {
            values = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string?>>(filterValues)?
                .Where(kv => int.TryParse(kv.Key, out _))
                .ToDictionary(kv => int.Parse(kv.Key), kv => kv.Value);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private IActionResult InvalidFilterValues() =>
        BadRequest(new { error = new { code = "INVALID_FILTER_VALUES", message = "filterValues must be a JSON object of fid → value." } });

    /// <summary>
    /// Fetch child records already linked to a specific parent record, for rendering the
    /// embedded "ChildRecords" element inside the parent table's Add / Edit / View form.
    /// Returns the same paged record list you would get from the child table's own list
    /// endpoint, filtered to only the rows whose reference field points at
    /// <paramref name="parentRecordId"/>.
    /// </summary>
    [HttpGet("relationships/{relId:guid}/child-records/{parentRecordId}")]
    [RequireAppPermission(PermissionCodes.RecordsRead, AppAccessResolver.ByRelationshipId)]
    [ProducesResponseType(typeof(ApiListResponse<RecordResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetChildRecordsForParent(
        Guid relId,
        string parentRecordId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var result = await _childRecords.HandleAsync(relId, parentRecordId, page, pageSize, ct);
        var items = result.Items.Select(MapToRecordResponse).ToList();
        return Ok(new ApiListResponse<RecordResponse>(items, result.TotalCount, result.Page, result.PageSize));
    }

    private static RecordResponse MapToRecordResponse(PowerBase.Application.Records.RecordResult r) => new()
    {
        Id = r.Id,
        CreatedOn = r.CreatedOn,
        ModifiedOn = r.ModifiedOn,
        CreatedBy = r.CreatedBy,
        Fields = r.Fields,
    };
}
