using Microsoft.AspNetCore.Mvc;
using PowerBase.API.Attributes;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Interfaces;
using PowerBase.API.Models;
using PowerBase.API.Models.Records;
using PowerBase.API.Models.Reports;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Commands.CreateReport;
using PowerBase.Application.Reports.Commands.DeleteReport;
using PowerBase.Application.Reports.Commands.SetDefaultReport;
using PowerBase.Application.Reports.Commands.UpdateDefaultReportSettings;
using PowerBase.Application.Reports.Commands.UpdateReport;
using PowerBase.Application.Reports.Queries.GetReport;
using PowerBase.Application.Reports.Queries.GetDefaultReportSettings;
using PowerBase.Application.Reports.Queries.GetOrCreateDefaultReportSettings;
using PowerBase.Application.Reports.Queries.ListReports;
using PowerBase.Application.Reports.Queries.ListReportsByTable;
using PowerBase.Application.Reports.Queries.ListReportsByTablePaged;
using PowerBase.Application.Reports.Queries.ExportReport;
using PowerBase.Application.Reports.Queries.ResolveDefaultReport;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Application.Reports.Commands.DeleteReportRecords;
using PowerBase.Application.Reports.Commands.UpdateReportFormOverrides;
using PowerBase.Application.Reports.Queries.GetReportGridEditRules;
using PowerBase.Application.Reports.Queries.GetGridEditFormRules;
using PowerBase.Application.Reports.Queries.GetReportGridEditRuntime;
using PowerBase.Application.Reports.Commands.UpdateReportGridEditRules;
using PowerBase.Application.Forms.Queries.ListForms;
using PowerBase.API.Models.Forms;
using PowerBase.Application.Reports.Queries.GetReportPreviewMetadata;
using PowerBase.Domain.Constants;

namespace PowerBase.API.Controllers;

[ApiController]
public class ReportsController : ControllerBase
{
    private readonly CreateReportCommandHandler _createHandler;
    private readonly UpdateReportCommandHandler _updateHandler;
    private readonly DeleteReportCommandHandler _deleteHandler;
    private readonly SetDefaultReportCommandHandler _setDefaultHandler;
    private readonly GetReportQueryHandler _getHandler;
    private readonly ListReportsQueryHandler _listHandler;
    private readonly ListReportsByTableQueryHandler _listByTableHandler;
    private readonly ListReportsByTablePagedQueryHandler _listByTablePagedHandler;
    private readonly PowerBase.Application.Reports.Queries.ListReportPicker.ListReportPickerQueryHandler _listPickerHandler;
    private readonly RunReportQueryHandler _runHandler;
    private readonly ExportReportQueryHandler _exportHandler;
    private readonly GetDefaultReportSettingsQueryHandler _getDefaultSettingsHandler;
    private readonly GetOrCreateDefaultReportSettingsQueryHandler _getOrCreateDefaultSettingsRecordHandler;
    private readonly UpdateDefaultReportSettingsCommandHandler _updateDefaultSettingsHandler;
    private readonly ResolveDefaultReportQueryHandler _resolveDefaultReportHandler;
    private readonly UpdateReportFormOverridesCommandHandler _updateReportFormOverridesHandler;
    private readonly ListFormsQueryHandler _listFormsHandler;
    private readonly GetReportPreviewMetadataQueryHandler _previewMetadataHandler;
    private readonly GetReportGridEditRulesQueryHandler _getGridEditRulesHandler;
    private readonly UpdateReportGridEditRulesCommandHandler _updateGridEditRulesHandler;
    private readonly GetGridEditFormRulesQueryHandler _getGridEditFormRulesHandler;
    private readonly GetReportGridEditRuntimeQueryHandler _getGridEditRuntimeHandler;
    private readonly DeleteReportRecordsCommandHandler _deleteReportRecordsHandler;

    public ReportsController(
        CreateReportCommandHandler createHandler,
        UpdateReportCommandHandler updateHandler,
        DeleteReportCommandHandler deleteHandler,
        SetDefaultReportCommandHandler setDefaultHandler,
        GetReportQueryHandler getHandler,
        ListReportsQueryHandler listHandler,
        ListReportsByTableQueryHandler listByTableHandler,
        ListReportsByTablePagedQueryHandler listByTablePagedHandler,
        PowerBase.Application.Reports.Queries.ListReportPicker.ListReportPickerQueryHandler listPickerHandler,
        RunReportQueryHandler runHandler,
        ExportReportQueryHandler exportHandler,
        GetDefaultReportSettingsQueryHandler getDefaultSettingsHandler,
        GetOrCreateDefaultReportSettingsQueryHandler getOrCreateDefaultSettingsRecordHandler,
        UpdateDefaultReportSettingsCommandHandler updateDefaultSettingsHandler,
        ResolveDefaultReportQueryHandler resolveDefaultReportHandler,
        UpdateReportFormOverridesCommandHandler updateReportFormOverridesHandler,
        ListFormsQueryHandler listFormsHandler,
        GetReportPreviewMetadataQueryHandler previewMetadataHandler,
        GetReportGridEditRulesQueryHandler getGridEditRulesHandler,
        UpdateReportGridEditRulesCommandHandler updateGridEditRulesHandler,
        GetGridEditFormRulesQueryHandler getGridEditFormRulesHandler,
        GetReportGridEditRuntimeQueryHandler getGridEditRuntimeHandler,
        DeleteReportRecordsCommandHandler deleteReportRecordsHandler)
    {
        _deleteReportRecordsHandler = deleteReportRecordsHandler;
        _createHandler = createHandler;
        _updateHandler = updateHandler;
        _deleteHandler = deleteHandler;
        _setDefaultHandler = setDefaultHandler;
        _getHandler = getHandler;
        _listHandler = listHandler;
        _listByTableHandler = listByTableHandler;
        _listByTablePagedHandler = listByTablePagedHandler;
        _listPickerHandler = listPickerHandler;
        _runHandler = runHandler;
        _exportHandler = exportHandler;
        _getDefaultSettingsHandler = getDefaultSettingsHandler;
        _getOrCreateDefaultSettingsRecordHandler = getOrCreateDefaultSettingsRecordHandler;
        _updateDefaultSettingsHandler = updateDefaultSettingsHandler;
        _resolveDefaultReportHandler = resolveDefaultReportHandler;
        _updateReportFormOverridesHandler = updateReportFormOverridesHandler;
        _listFormsHandler = listFormsHandler;
        _previewMetadataHandler = previewMetadataHandler;
        _getGridEditRulesHandler = getGridEditRulesHandler;
        _updateGridEditRulesHandler = updateGridEditRulesHandler;
        _getGridEditFormRulesHandler = getGridEditFormRulesHandler;
        _getGridEditRuntimeHandler = getGridEditRuntimeHandler;
    }

    /// <summary>Save a report definition for a table.</summary>
    [HttpPost("tables/{tableId:guid}/reports")]
    [RequireAppPermission(PermissionCodes.ReportsCreate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<ReportResponse>), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Create(Guid tableId, [FromBody] CreateReportRequest request, CancellationToken ct)
    {
        var command = new CreateReportCommand(
            tableId,
            request.Name,
            request.Description,
            request.Visibility,
            request.ReportType,
            request.Columns,
            request.SortFields.Select(s => new SortSpec { FieldId = s.FieldId, Desc = s.Desc }).ToList(),
            MapFilterGroup(request.FilterTree),
            request.GroupByFieldId,
            request.GroupByMode,
            request.HideTotals,
            request.GroupDefaultCollapsed,
            request.GroupByDescending,
            request.Aggregations.Select(a => new SummaryAggregationCommand(a.FieldId, a.Function, a.DisplayAs)).ToList(),
            request.DynamicFilterType,
            request.CustomDynamicFilterFields,
            request.CustomDynamicFilterItems?.Select(i => new CustomDynamicFilterItem { FieldId = i.FieldId, SubField = i.SubField }).ToList(),
            request.AllowQuickSearch,
            request.VisibleToRoleIds ?? [],
            MapChartConfig(request.Chart),
            request.ColumnsMode,
            request.TableSortGroup.Select(l => new SortGroupLevelCommand(l.FieldId, l.Desc, l.IsGroup, l.GroupByMode)).ToList(),
            MapOptions(request.Options),
            request.RowGroupLevels.Select(l => new RowGroupLevelCommand(l.FieldId, l.GroupByMode)).ToList(),
            request.SummarySortFields.Select(s => new SummarySortFieldCommand(s.Target, s.LevelIndex, s.AggregationFieldId, s.AggregationFunction, s.Desc)).ToList(),
            request.RelationshipId,
            request.ReportFormulas.Select(f => new ReportFormulaCommand(f.Id, f.Name, f.TypeCode, f.DisplayAs, f.Expression)).ToList(),
            request.SummaryVariables.Select(v => new SummaryVariableCommand(v.FieldId, v.Function, v.Name)).ToList(),
            request.SummaryFormulas.Select(f => new SummaryFormulaCommand(f.Id, f.Name, f.TypeCode, f.DisplayAs, f.DecimalPlaces, f.Expression)).ToList());
        var result = await _createHandler.HandleAsync(command, ct);
        return StatusCode(StatusCodes.Status201Created, new ApiResponse<ReportResponse>(MapToResponse(result)));
    }

    /// <summary>List reports for a table. Supports paging, search (by name), and sorting (name,
    /// reportType, visibility, isDefault, createdOn). Same role-based visibility rules as before —
    /// a user only sees Shared reports, their own Personal reports, and role-scoped reports their
    /// role grants.</summary>
    [HttpGet("tables/{tableId:guid}/reports")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiListResponse<ReportListItemResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListByTable(
        Guid tableId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string sortBy = "name",
        [FromQuery] string sortDirection = "asc",
        [FromQuery] bool includeHidden = false,
        CancellationToken ct = default)
    {
        var sortDesc = string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase);
        var result = await _listByTablePagedHandler.HandleAsync(new ListReportsByTablePagedQuery(tableId, page, pageSize, search, sortBy, sortDesc, includeHidden), ct);
        var items = result.Items.Select(MapToListItemResponse).ToList();
        return Ok(new ApiListResponse<ReportListItemResponse>(items, result.Total, result.Page, result.PageSize));
    }

    /// <summary>Every report on the table the caller may embed, INCLUDING Hidden ones — feeds the form
    /// designer's "Choose a report" dropdown for an embedded report. Not used by end-user lists.</summary>
    [HttpGet("tables/{tableId:guid}/reports/picker")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<ReportPickerItemResponse>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListPicker(Guid tableId, CancellationToken ct)
    {
        var rows = await _listPickerHandler.HandleAsync(new PowerBase.Application.Reports.Queries.ListReportPicker.ListReportPickerQuery(tableId), ct);
        IReadOnlyList<ReportPickerItemResponse> items = rows.Select(r => new ReportPickerItemResponse
        {
            Id = r.Id, Name = r.Name, ReportType = r.ReportType, Visibility = r.Visibility, RelationshipId = r.RelationshipId,
        }).ToList();
        return Ok(new ApiResponse<IReadOnlyList<ReportPickerItemResponse>>(items));
    }

    /// <summary>Reports (visible to the caller) on this table that pin one of the given forms as
    /// their Quick Peek form. Used to warn before a form is un-flagged or deleted, since those
    /// reports would fall back to the table's default Quick Peek form.</summary>
    [HttpGet("tables/{tableId:guid}/reports/quick-peek-usage")]
    [RequireAppMember(AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<QuickPeekFormUsageResponse>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetQuickPeekFormUsage(Guid tableId, [FromQuery] Guid[] formIds, CancellationToken ct)
    {
        var wanted = formIds.ToHashSet();
        var reports = await _listByTableHandler.HandleAsync(new ListReportsByTableQuery(tableId), ct);
        IReadOnlyList<QuickPeekFormUsageResponse> usage = reports
            // A report with its Quick Peek icon turned off never opens a Quick Peek form, so its
            // (still-stored) pinned form isn't affected by the form being removed.
            .Where(r => r.Definition.Options is { ShowQuickPeekIcon: true, QuickPeekFormId: Guid id } && wanted.Contains(id))
            .Select(r => new QuickPeekFormUsageResponse
            {
                ReportId = r.Id,
                ReportName = r.Name,
                FormId = r.Definition.Options!.QuickPeekFormId!.Value,
            })
            .ToList();
        return Ok(new ApiResponse<IReadOnlyList<QuickPeekFormUsageResponse>>(usage));
    }

    /// <summary>Get report form settings.</summary>
    [HttpGet("tables/{tableId:guid}/reports/form-settings")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<ReportFormSettingsResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetReportFormSettings(Guid tableId, CancellationToken ct)
    {
        var reports = await _listByTableHandler.HandleAsync(new ListReportsByTableQuery(tableId), ct);
        var forms = await _listFormsHandler.HandleAsync(new ListFormsQuery(tableId), ct);

        var response = new ReportFormSettingsResponse
        {
            Reports = reports.Select(r => new ReportFormOverrideResponse
            {
                ReportId = r.Id,
                ReportName = r.Name,
                FormId = r.ViewEditFormId
            }).ToList(),
            Forms = forms.Select(f => new FormListItemResponse
            {
                Id = f.Id,
                Name = f.Name,
                IsDefault = f.IsDefault
            }).ToList()
        };

        return Ok(new ApiResponse<ReportFormSettingsResponse>(response));
    }

    /// <summary>Update report form settings.</summary>
    [HttpPut("tables/{tableId:guid}/reports/form-settings")]
    [RequireAppPermission(PermissionCodes.ReportsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> UpdateReportFormSettings(Guid tableId, [FromBody] UpdateReportFormSettingsRequest request, CancellationToken ct)
    {
        var overrides = request.ReportOverrides.Select(o => new ReportFormOverrideCommandDto(o.ReportId, o.FormId)).ToList();
        await _updateReportFormOverridesHandler.HandleAsync(new UpdateReportFormOverridesCommand(tableId, overrides), ct);
        return NoContent();
    }

    /// <summary>Backs the "Grid Edit &amp; Form Rules" picker: every form on the table with its applicable
    /// rule count, the forms this report selected, and the rules of THOSE forms only (applied in
    /// priority order, plus the ones moved aside). Client-side pre-check config only; server-side write
    /// enforcement (FormRuleServerValidator) is unaffected.</summary>
    [HttpGet("tables/{tableId:guid}/reports/{reportId:guid}/grid-edit-rules")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<ReportGridEditRulesResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetGridEditRules(Guid tableId, Guid reportId, CancellationToken ct)
    {
        var result = await _getGridEditRulesHandler.HandleAsync(new GetReportGridEditRulesQuery(tableId, reportId), ct);
        static GridEditRuleResponse Map(GridEditRuleState r) => new()
        {
            Id = r.Id, RuleName = r.RuleName, FormId = r.FormId, FormName = r.FormName,
        };
        var response = new ReportGridEditRulesResponse
        {
            Forms = result.Forms.Select(f => new GridEditFormOptionResponse { Id = f.Id, Name = f.Name, RuleCount = f.RuleCount }).ToList(),
            SelectedFormIds = result.SelectedFormIds.ToList(),
            Applied = result.Applied.Select(Map).ToList(),
            Available = result.Available.Select(Map).ToList(),
        };
        return Ok(new ApiResponse<ReportGridEditRulesResponse>(response));
    }

    /// <summary>The applicable rules of one form — fetched when that form is selected in the picker.</summary>
    [HttpGet("tables/{tableId:guid}/forms/{formId:guid}/grid-edit-rules")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<List<GridEditRuleResponse>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetGridEditFormRules(Guid tableId, Guid formId, CancellationToken ct)
    {
        var rules = await _getGridEditFormRulesHandler.HandleAsync(new GetGridEditFormRulesQuery(tableId, formId), ct);
        var response = rules.Select(r => new GridEditRuleResponse { Id = r.Id, RuleName = r.RuleName, FormId = r.FormId, FormName = r.FormName }).ToList();
        return Ok(new ApiResponse<List<GridEditRuleResponse>>(response));
    }

    /// <summary>Replaces this report's Grid Edit config: selected forms, applied rules (priority order),
    /// and the rules of those forms moved aside.</summary>
    [HttpPut("tables/{tableId:guid}/reports/{reportId:guid}/grid-edit-rules")]
    [RequireAppPermission(PermissionCodes.ReportsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> UpdateGridEditRules(Guid tableId, Guid reportId, [FromBody] UpdateReportGridEditRulesRequest request, CancellationToken ct)
    {
        await _updateGridEditRulesHandler.HandleAsync(
            new UpdateReportGridEditRulesCommand(reportId, request.FormIds, request.AppliedRuleIds, request.ExcludedRuleIds), ct);
        return NoContent();
    }

    /// <summary>Everything the report grid needs to enforce the applied rules, in ONE request: each rule with
    /// its conditions, actions and element->field map, in priority order. Called when Grid Edit is turned on.</summary>
    [HttpGet("tables/{tableId:guid}/reports/{reportId:guid}/grid-edit-rules/runtime")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<List<GridEditRuntimeRuleResponse>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetGridEditRuntime(Guid tableId, Guid reportId, CancellationToken ct)
    {
        var rules = await _getGridEditRuntimeHandler.HandleAsync(new GetReportGridEditRuntimeQuery(reportId), ct);
        var response = rules.Select(r => new GridEditRuntimeRuleResponse
        {
            Id = r.Id,
            Name = r.Name,
            FormId = r.FormId,
            IsExpressionMode = r.IsExpressionMode,
            ExpressionText = r.ExpressionText,
            ConditionLogic = r.ConditionLogic,
            ConditionGroups = r.ConditionGroups,
            Conditions = r.Conditions.Select(c => new FormRuleConditionResponse
            {
                ConditionKind = c.ConditionKind, AppFieldId = c.AppFieldId, Operator = c.Operator,
                Value = c.Value, ValueType = c.ValueType, ValueFieldId = c.ValueFieldId, DisplayOrder = c.DisplayOrder, GroupKey = c.GroupKey,
            }).ToList(),
            Actions = r.Actions.Select(a => new FormRuleActionResponse
            {
                ActionType = a.ActionType, TargetType = a.TargetType, TargetElementId = a.TargetElementId,
                TargetSectionId = a.TargetSectionId, TargetBlockId = a.TargetBlockId, ActionValue = a.ActionValue,
                RunOnceOnActivation = a.RunOnceOnActivation, IsExpressionValue = a.IsExpressionValue, DisplayOrder = a.DisplayOrder,
            }).ToList(),
            ElementFieldMap = r.ElementFieldMap,
        }).ToList();
        return Ok(new ApiResponse<List<GridEditRuntimeRuleResponse>>(response));
    }

    /// <summary>List all reports for an app. <c>includeHidden=true</c> also lists Hidden reports (the dashboard designer's report picker).</summary>
    [HttpGet("apps/{appId:guid}/reports")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByAppId)]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<ReportResponse>>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(Guid appId, [FromQuery] bool includeHidden = false, CancellationToken ct = default)
    {
        var results = await _listHandler.HandleAsync(new ListReportsQuery(appId, includeHidden), ct);
        var items = results.Select(MapToResponse).ToList();
        return Ok(new ApiResponse<IReadOnlyList<ReportResponse>>(items));
    }

    /// <summary>Update a report's definition (name, description, columns, filters, sort, grouping, aggregations).</summary>
    [HttpPatch("reports/{publicId:guid}")]
    [RequireAppPermission(PermissionCodes.ReportsUpdate, AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Update(Guid publicId, [FromBody] UpdateReportRequest request, CancellationToken ct)
    {
        var command = new UpdateReportCommand(
            publicId,
            request.Name,
            request.Description,
            request.Visibility,
            request.Columns,
            request.SortFields.Select(s => new SortSpec { FieldId = s.FieldId, Desc = s.Desc }).ToList(),
            MapFilterGroup(request.FilterTree),
            request.GroupByFieldId,
            request.GroupByMode,
            request.HideTotals,
            request.GroupDefaultCollapsed,
            request.GroupByDescending,
            request.Aggregations.Select(a => new SummaryAggregationCommand(a.FieldId, a.Function, a.DisplayAs)).ToList(),
            request.DynamicFilterType,
            request.CustomDynamicFilterFields,
            request.CustomDynamicFilterItems?.Select(i => new CustomDynamicFilterItem { FieldId = i.FieldId, SubField = i.SubField }).ToList(),
            request.AllowQuickSearch,
            request.VisibleToRoleIds ?? [],
            MapChartConfig(request.Chart),
            request.ColumnsMode,
            request.TableSortGroup.Select(l => new SortGroupLevelCommand(l.FieldId, l.Desc, l.IsGroup, l.GroupByMode)).ToList(),
            MapOptions(request.Options),
            request.RowGroupLevels.Select(l => new RowGroupLevelCommand(l.FieldId, l.GroupByMode)).ToList(),
            request.SummarySortFields.Select(s => new SummarySortFieldCommand(s.Target, s.LevelIndex, s.AggregationFieldId, s.AggregationFunction, s.Desc)).ToList(),
            request.ReportFormulas.Select(f => new ReportFormulaCommand(f.Id, f.Name, f.TypeCode, f.DisplayAs, f.Expression)).ToList(),
            request.SummaryVariables.Select(v => new SummaryVariableCommand(v.FieldId, v.Function, v.Name)).ToList(),
            request.SummaryFormulas.Select(f => new SummaryFormulaCommand(f.Id, f.Name, f.TypeCode, f.DisplayAs, f.DecimalPlaces, f.Expression)).ToList());
        await _updateHandler.HandleAsync(command, ct);
        return NoContent();
    }

    /// <summary>Set a report as the default for its table. Clears any previously set default.</summary>
    [HttpPatch("tables/{tableId:guid}/reports/{reportId:guid}/set-default")]
    [RequireAppPermission(PermissionCodes.ReportsUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetDefault(Guid tableId, Guid reportId, CancellationToken ct)
    {
        await _setDefaultHandler.HandleAsync(new SetDefaultReportCommand(tableId, reportId), ct);
        return NoContent();
    }

    /// <summary>Get default report settings for a table, including app roles and selectable reports.</summary>
    [HttpGet("tables/{tableId:guid}/default-report-settings")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<DefaultReportSettingsResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDefaultReportSettings(Guid tableId, CancellationToken ct)
    {
        var result = await _getDefaultSettingsHandler.HandleAsync(new GetDefaultReportSettingsQuery(tableId), ct);
        return Ok(new ApiResponse<DefaultReportSettingsResponse>(MapToDefaultSettingsResponse(result)));
    }

    /// <summary>Update default report settings for a table.</summary>
    [HttpPut("tables/{tableId:guid}/default-report-settings")]
    [RequireAppPermission(PermissionCodes.TablesUpdate, AppAccessResolver.ByTableId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateDefaultReportSettings(Guid tableId, [FromBody] UpdateDefaultReportSettingsRequest request, CancellationToken ct)
    {
        await _updateDefaultSettingsHandler.HandleAsync(new UpdateDefaultReportSettingsCommand(
            tableId,
            request.Mode,
            request.EveryoneReportId,
            request.RoleDefaults), ct);
        return NoContent();
    }

    /// <summary>Resolve the effective default report for the current user and table.</summary>
    [HttpGet("tables/{tableId:guid}/default-report")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<ReportResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDefaultReport(Guid tableId, CancellationToken ct)
    {
        var result = await _resolveDefaultReportHandler.HandleAsync(new ResolveDefaultReportQuery(tableId), ct);
        return Ok(new ApiResponse<ReportResponse>(MapToResponse(result)));
    }

    /// <summary>The table's hidden Default Report Settings record — the actual saved config that
    /// other reports' "Default columns"/"Default dynamic filters" mode inherits (see
    /// Report.IsDefaultSettingsRecord). Distinct from GET default-report above, which resolves
    /// whichever report a *viewer* sees by default and never returns this hidden row. Created on
    /// first call for a table that doesn't have one yet (pre-dates this endpoint). Editing it goes
    /// through the normal PATCH /reports/{publicId} using the id returned here.</summary>
    [HttpGet("tables/{tableId:guid}/default-report-settings-record")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<ReportResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrCreateDefaultReportSettingsRecord(Guid tableId, CancellationToken ct)
    {
        var result = await _getOrCreateDefaultSettingsRecordHandler.HandleAsync(new GetOrCreateDefaultReportSettingsQuery(tableId), ct);
        return Ok(new ApiResponse<ReportResponse>(MapToResponse(result)));
    }

    /// <summary>Soft-delete a report.</summary>
    [HttpDelete("reports/{publicId:guid}")]
    [RequireAppPermission(PermissionCodes.ReportsDelete, AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid publicId, CancellationToken ct)
    {
        await _deleteHandler.HandleAsync(new DeleteReportCommand(publicId), ct);
        return NoContent();
    }

    /// <summary>Get a single report definition.</summary>
    [HttpGet("reports/{publicId:guid}")]
    [RequireAppPermission(PermissionCodes.ReportsRead, AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(typeof(ApiResponse<ReportResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid publicId, CancellationToken ct)
    {
        var result = await _getHandler.HandleAsync(new GetReportQuery(publicId), ct);
        return Ok(new ApiResponse<ReportResponse>(MapToResponse(result)));
    }

    /// <summary>API 1.4: Report Preview (Aggregate Only) — Return only row counts and summary totals for report builders, never raw record data.</summary>
    [HttpGet("reports/{publicId:guid}/preview-metadata")]
    [HttpGet("api/v1/reports/{publicId:guid}/preview-metadata")]
    [RequireAppMember(AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(typeof(ApiResponse<ReportPreviewMetadataDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPreviewMetadata(Guid publicId, CancellationToken ct)
    {
        var result = await _previewMetadataHandler.HandleAsync(new GetReportPreviewMetadataQuery(publicId), ct);
        return Ok(new ApiResponse<ReportPreviewMetadataDto>(result));
    }

    /// <summary>Execute a report and return paged results. Pass dynamic filter values as dynamicFilters=fieldId:value (repeatable).</summary>
    [HttpGet("reports/{publicId:guid}/run")]
    [RequireAppMember(AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(typeof(ApiResponse<ReportRunResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Run(
        Guid publicId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] List<string>? dynamicFilters = null,
        [FromQuery] string? quickSearch = null,
        [FromQuery] List<long>? searchFieldIds = null,
        [FromQuery] bool exactMatch = false,
        [FromQuery] bool pageSummary = false,
        CancellationToken ct = default)
    {
        var runtimeFilters = ParseDynamicFilters(dynamicFilters);
        // pageSummary: a Summary report returns just this page of groups (opt-in, see RunReportQuery.PageSummary).
        return await RunWithResultCacheAsync(
            new RunReportQuery(publicId, page, pageSize, runtimeFilters, quickSearch, searchFieldIds, exactMatch, PageSummary: pageSummary), ct);
    }

    /// <summary>
    /// Runs the report, through the shared result cache when it is on (doc 23 §5 / doc 34): a Summary, Chart, or Table answer (the handler sets MayCacheResult), asked again by the same user with
    /// nothing changed (no data write in the tenant database, no metadata or permission change),
    /// is sent back as the exact bytes sent the first time, for at most 60 s. Membership is checked by the attribute before this; the
    /// key holds the user and every permission version, so another user or a changed permission never gets this answer.
    /// </summary>
    private async Task<IActionResult> RunWithResultCacheAsync(RunReportQuery query, CancellationToken ct)
    {
        var cache = HttpContext?.RequestServices.GetService(typeof(IReportResultCache)) as IReportResultCache;
        // Next-page prefetch (ResultCache:Prefetch, off by default): resolved like the cache, so it costs nothing when it is off.
        var prefetcher = cache is null ? null : HttpContext?.RequestServices.GetService(typeof(IReportPagePrefetcher)) as IReportPagePrefetcher;
        var lookup = cache is null ? ReportResultLookup.None : await cache.LookupAsync(query.ReportPublicId, ResultQuestion(query), ResultShape(query), ct);
        if (lookup.Body is not null)
        {
            // Answering a page that was read ahead keeps the pages after it ready.
            prefetcher?.QueueAfterHit(query, lookup.Body);
            return new FileContentResult(lookup.Body, "application/json; charset=utf-8");
        }

        // This very page is being read ahead right now (same key = same data version): wait for it instead of reading it a second time.
        if (prefetcher is not null && lookup.Key is not null && prefetcher.InFlight(lookup.Key) is { } reading)
        {
            var answer = await WaitForAsync(reading, ct);
            if (answer is not null)
            {
                CacheMetrics.ResultCache("prefetch-joined");
                prefetcher.QueueAfterHit(query, answer);
                return new FileContentResult(answer, "application/json; charset=utf-8");
            }
        }

        // The run is made inside a read scope: with ResultCache:Scope = Table the cache learns from it which tables the answer depends on.
        using var reads = lookup.DependencyKey is null ? null : ReportReadScope.Begin();
        var result = await _runHandler.HandleAsync(query, ct);
        // Runtime field cache (P7): the report's cached fields are still being built — "please wait", ask again (never cached).
        if (result.PreparingPercent is int preparing)
            return StatusCode(StatusCodes.Status202Accepted, new ApiResponse<object>(new { status = "preparing", progressPercent = preparing }));
        var response = new ApiResponse<ReportRunResponse>(ToRunResponse(result));
        if (cache is not null && (lookup.Key is not null || lookup.DependencyKey is not null))
        {
            if (result.MayCacheResult)
            {
                // The same serializer settings MVC writes the response with, so a cached answer is byte-for-byte what it sent.
                var json = (HttpContext!.RequestServices.GetService(typeof(Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>))
                    as Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>)?.Value.JsonSerializerOptions;
                if (json is not null)
                {
                    var body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(response, json);
                    cache.Store(lookup, body);
                    if (result.CanPrefetchPages)
                        prefetcher?.QueueAfterRun(query, result.Items.Count, result.TotalCount, result.TotalCountIsCapped, body.Length);
                }
            }
            else cache.MarkNotCacheable(query.ReportPublicId);
        }
        return Ok(response);
    }

    /// <summary>The answer of a read-ahead this request joined; null when it failed, had none, or took longer than the wait allows
    /// (the caller then reads the page itself).</summary>
    private static async Task<byte[]?> WaitForAsync(Task<byte[]?> reading, CancellationToken ct)
    {
        try { return await reading.WaitAsync(TimeSpan.FromSeconds(30), ct); }
        catch (TimeoutException) { return null; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>Every run parameter of the question, written out (JSON skips the runtime-filter tuples' fields).</summary>
    public static string ResultQuestion(RunReportQuery query)
    {
        var filters = query.RuntimeFilters is null ? "" : string.Join(";", query.RuntimeFilters.Select(f => $"{f.FieldId}|{f.Value}|{f.SubField}"));
        return string.Concat(filters, "\u0001", System.Text.Json.JsonSerializer.Serialize(query with { RuntimeFilters = null }));
    }

    /// <summary>The question without its page and "paging only" flags: every page of one list reads the same tables, so they share one
    /// learned table list (<c>ResultCache:Scope = Table</c>).</summary>
    public static string ResultShape(RunReportQuery query) =>
        ResultQuestion(query with { Page = 1, SkipCount = false, SkipTotals = false });

    /// <summary>
    /// Execute a report with ad-hoc (not persisted) filtering/sorting/grouping — the Advanced
    /// filter builder, per-column filters, header-click sort, and the per-column grouping menu
    /// all go through this instead of GET run, since a nested FilterTree can be arbitrarily deep
    /// and would risk hitting URL length limits as a query string.
    /// </summary>
    [HttpPost("reports/{publicId:guid}/run")]
    [RequireAppMember(AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(typeof(ApiResponse<ReportRunResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RunPost(Guid publicId, [FromBody] RunReportRequest request, CancellationToken ct = default)
    {
        var runtimeFilters = ParseDynamicFilters(request.DynamicFilters);
        return await RunWithResultCacheAsync(new RunReportQuery(
            publicId,
            request.Page,
            request.PageSize,
            runtimeFilters,
            request.QuickSearch,
            request.SearchFieldIds,
            request.ExactMatch,
            MapFilterGroup(request.FilterTree),
            request.SortFieldId,
            request.SortDesc,
            request.GroupByFieldId,
            request.GroupByDesc,
            request.ClearGrouping,
            request.AskAnswers,
            request.PageSummary,
            request.SummarySortKey,
            request.SummarySortDesc,
            request.SkipCount,
            request.SkipTotals), ct);
    }

    /// <summary>
    /// "Delete these records": deletes every record the report matches for the given runtime filters
    /// (not just one page). Two-step — call with Confirm=false to get the live matching count (nothing
    /// is deleted), then with Confirm=true and ExpectedCount=that count. If the count changed in
    /// between, no job is created (409). There is no record limit: Confirm=true only queues a background job
    /// (JobId in the response); the worker deletes in chunks and the client polls delete-jobs/{jobId}.
    /// </summary>
    [HttpPost("reports/{publicId:guid}/records/delete-matching")]
    [RequireAppMember(AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(typeof(ApiResponse<DeleteReportRecordsResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteMatchingRecords(Guid publicId, [FromBody] DeleteReportRecordsRequest request, CancellationToken ct = default)
    {
        var run = request.Run ?? new RunReportRequest();
        var query = new RunReportQuery(
            publicId,
            1,
            200,
            ParseDynamicFilters(run.DynamicFilters),
            run.QuickSearch,
            run.SearchFieldIds,
            run.ExactMatch,
            MapFilterGroup(run.FilterTree),
            null,
            false,
            null,
            false,
            true,
            run.AskAnswers);
        var result = await _deleteReportRecordsHandler.HandleAsync(new DeleteReportRecordsCommand(query, request.Confirm, request.ExpectedCount), ct);
        return Ok(new ApiResponse<DeleteReportRecordsResponse>(new DeleteReportRecordsResponse
        {
            MatchingCount = result.MatchingCount,
            JobId = result.JobId,
        }));
    }

    /// <summary>Progress of a "Delete these records" background job.</summary>
    [HttpGet("reports/{publicId:guid}/records/delete-jobs/{jobId:guid}")]
    [RequireAppMember(AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(typeof(ApiResponse<DeleteReportJobResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDeleteJob(Guid publicId, Guid jobId, CancellationToken ct = default)
        => Ok(new ApiResponse<DeleteReportJobResponse>(ToJobResponse(await _deleteReportRecordsHandler.GetJobAsync(publicId, jobId, ct))));

    /// <summary>Stops a delete job after its current chunk. Records already deleted stay deleted.</summary>
    [HttpPost("reports/{publicId:guid}/records/delete-jobs/{jobId:guid}/cancel")]
    [RequireAppMember(AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(typeof(ApiResponse<DeleteReportJobResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelDeleteJob(Guid publicId, Guid jobId, CancellationToken ct = default)
        => Ok(new ApiResponse<DeleteReportJobResponse>(ToJobResponse(await _deleteReportRecordsHandler.CancelJobAsync(publicId, jobId, ct))));

    private static DeleteReportJobResponse ToJobResponse(DeleteJobStatusResult r) => new()
    {
        JobId = r.JobId,
        Status = r.Status,
        Total = r.Total,
        Deleted = r.Deleted,
        Error = r.Error,
        CreatedOn = r.CreatedOn,
        StartedOn = r.StartedOn,
        CompletedOn = r.CompletedOn,
    };

    internal static ReportRunResponse ToRunResponse(PagedReportRunResult result) => new()
    {
        Columns = result.Columns.Select(c => new ReportColumnDto
        {
            FieldId = c.FieldId,
            Key = c.Key,
            Name = c.Name,
            TypeCode = c.TypeCode,
        }).ToList(),
        Rows = result.Items.Select(r => new RecordResponse
        {
            Id = r.Id,
            CreatedOn = r.CreatedOn,
            ModifiedOn = r.ModifiedOn,
            CreatedBy = r.CreatedBy,
            CreatedByName = r.CreatedByName,
            Fields = r.Fields,
        }).ToList(),
        TotalCount = result.TotalCount,
        TotalCountIsCapped = result.TotalCountIsCapped,
        Page = result.Page,
        PageSize = result.PageSize,
        IsDataMasked = result.IsDataMasked,
        NoColumnsAvailable = result.NoColumnsAvailable,
        ResolvedGaugeGoalValue = result.ResolvedGaugeGoalValue,
        Totals = result.Totals.ToDictionary(
            kv => kv.Key,
            kv => new ReportColumnTotalDto { Sum = kv.Value.Sum, NonBlankCount = kv.Value.NonBlankCount, RowCount = kv.Value.RowCount }),
        InMemoryRowLimit = result.InMemoryRowLimit,
        TotalsIncomplete = result.TotalsIncomplete,
        TotalsSkipped = result.TotalsSkipped,
        SummaryTotals = result.SummaryTotals,
        CrosstabSummary = result.CrosstabSummary,
    };

    /// <summary>Export report results as CSV. Optional dynamicFilters=fieldId:value (repeatable), same as run.</summary>
    [HttpGet("reports/{publicId:guid}/export/csv")]
    [RequireAppMember(AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ExportCsv(Guid publicId, [FromQuery] List<string>? dynamicFilters = null, CancellationToken ct = default)
    {
        var result = await _exportHandler.HandleAsync(new ExportReportQuery(publicId, "csv", ParseDynamicFilters(dynamicFilters)), ct);
        return File(result.Content, result.ContentType, result.FileName);
    }

    /// <summary>Export report results as Excel (.xlsx). Optional dynamicFilters=fieldId:value (repeatable), same as run.</summary>
    [HttpGet("reports/{publicId:guid}/export/xlsx")]
    [RequireAppMember(AppAccessResolver.ByReportPublicId)]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ExportXlsx(Guid publicId, [FromQuery] List<string>? dynamicFilters = null, CancellationToken ct = default)
    {
        var result = await _exportHandler.HandleAsync(new ExportReportQuery(publicId, "xlsx", ParseDynamicFilters(dynamicFilters)), ct);
        return File(result.Content, result.ContentType, result.FileName);
    }

    private static IReadOnlyList<(long FieldId, string Value, string? SubField)>? ParseDynamicFilters(List<string>? raw)
    {
        if (raw is null or { Count: 0 }) return null;
        var result = new List<(long, string, string?)>();
        foreach (var item in raw)
        {
            // Format: "fieldId:value" OR "fieldId__subfield:value" (for address sub-fields)
            var idx = item.IndexOf(':');
            if (idx > 0 && long.TryParse(item[..idx].Split("__")[0], out var fid))
            {
                var fieldPart = item[..idx];
                var value = item[(idx + 1)..];
                string? subField = null;
                var dunderIdx = fieldPart.IndexOf("__");
                if (dunderIdx > 0)
                    subField = fieldPart[(dunderIdx + 2)..];
                result.Add((fid, value, subField));
            }
        }
        return result.Count > 0 ? result : null;
    }

    private static ReportListItemResponse MapToListItemResponse(PowerBase.Application.Common.Models.ReportListItemDto r) => new()
    {
        Id = r.Id,
        Name = r.Name,
        Description = r.Description,
        ReportType = r.ReportType,
        Visibility = r.Visibility,
        IsDefault = r.IsDefault,
        CreatedOn = r.CreatedOn,
    };

    private static ReportResponse MapToResponse(ReportDetailResult r) => new()
    {
        Id = r.Id,
        Name = r.Name,
        Description = r.Description,
        ReportType = r.ReportType,
        Visibility = r.Visibility,
        Definition = new ReportDefinitionDto
        {
            Columns = r.Definition.Columns,
            ColumnsMode = r.Definition.ColumnsMode,
            SortFields = r.Definition.SortFields.Select(s => new SortSpecDto { FieldId = s.FieldId, Desc = s.Desc }).ToList(),
            TableSortGroup = r.Definition.TableSortGroup.Select(l => new SortGroupLevelDto
            {
                FieldId = l.FieldId,
                Desc = l.Desc,
                IsGroup = l.IsGroup,
                GroupByMode = l.GroupByMode,
            }).ToList(),
            FilterTree = MapFilterGroupDto(r.Definition.FilterTree),
            // Legacy compat fields
            SortFieldId = r.Definition.SortFieldId,
            SortDesc = r.Definition.SortDesc,
            Filters = r.Definition.Filters.Select(f => new ReportFilterDto
            {
                FieldId = f.FieldId,
                Operator = f.Operator,
                Value = f.Value,
            }).ToList(),
            GroupByFieldId = r.Definition.GroupByFieldId,
            GroupByMode = r.Definition.GroupByMode,
            RowGroupLevels = r.Definition.RowGroupLevels.Select(l => new RowGroupLevelDto
            {
                FieldId = l.FieldId,
                GroupByMode = l.GroupByMode,
            }).ToList(),
            ReportFormulas = r.Definition.ReportFormulas.Select(f => new ReportFormulaDto
            {
                Id = f.Id, Name = f.Name, TypeCode = f.TypeCode, DisplayAs = f.DisplayAs, Expression = f.Expression,
            }).ToList(),
            SummaryVariables = r.Definition.SummaryVariables.Select(v => new SummaryVariableDto
            {
                FieldId = v.FieldId, Function = v.Function, Name = v.Name,
            }).ToList(),
            SummaryFormulas = r.Definition.SummaryFormulas.Select(f => new SummaryFormulaDto
            {
                Id = f.Id, Name = f.Name, TypeCode = f.TypeCode, DisplayAs = f.DisplayAs, DecimalPlaces = f.DecimalPlaces, Expression = f.Expression,
            }).ToList(),
            SummarySortFields = r.Definition.SummarySortFields.Select(s => new SummarySortFieldDto
            {
                Target = s.Target,
                LevelIndex = s.LevelIndex,
                AggregationFieldId = s.AggregationFieldId,
                AggregationFunction = s.AggregationFunction,
                Desc = s.Desc,
            }).ToList(),
            HideTotals = r.Definition.HideTotals,
            GroupDefaultCollapsed = r.Definition.GroupDefaultCollapsed,
            GroupByDescending = r.Definition.GroupByDescending,
            Aggregations = r.Definition.Aggregations.Select(a => new SummaryAggregationDto
            {
                FieldId = a.FieldId,
                Function = a.Function,
                DisplayAs = a.DisplayAs,
            }).ToList(),
            DynamicFilterType = r.Definition.DynamicFilterType,
            CustomDynamicFilterFields = r.Definition.CustomDynamicFilterFields,
            CustomDynamicFilterItems = r.Definition.CustomDynamicFilterItems?.Select(i => new CustomDynamicFilterItemDto
            {
                FieldId = i.FieldId,
                SubField = i.SubField
            }).ToList() ?? [],
            AllowQuickSearch = r.Definition.AllowQuickSearch,
            Chart = MapChartConfigDto(r.Definition.Chart),
            Options = r.Definition.Options is null ? null : new ReportOptionsDto
            {
                ColumnHeaderText = r.Definition.Options.ColumnHeaderText,
                ShowEditIcon = r.Definition.Options.ShowEditIcon,
                ShowViewIcon = r.Definition.Options.ShowViewIcon,
                ShowQuickPeekIcon = r.Definition.Options.ShowQuickPeekIcon,
                QuickPeekFormId = r.Definition.Options.QuickPeekFormId,
                DisableBulkDelete = r.Definition.Options.DisableBulkDelete,
                DisableBulkUpdate = r.Definition.Options.DisableBulkUpdate,
                DisableGridEdit = r.Definition.Options.DisableGridEdit,
                ShowDescriptionOnReportPage = r.Definition.Options.ShowDescriptionOnReportPage,
                RowColorJson = r.Definition.Options.RowColorJson,
            },
        },
        IsDefault = r.IsDefault,
        DisplayOrder = r.DisplayOrder,
        ViewEditFormId = r.ViewEditFormId,
        TableId = r.TableId,
        TableName = r.TableName,
        CreatedOn = r.CreatedOn,
        VisibleToRoleIds = r.VisibleToRoleIds,
    };

    private static DefaultReportSettingsResponse MapToDefaultSettingsResponse(DefaultReportSettingsResult r) => new()
    {
        Mode = r.Mode,
        EveryoneReportId = r.EveryoneReportId,
        Roles = r.Roles.Select(role => new RoleDefaultResponse
        {
            RoleId = role.RoleId,
            RoleName = role.RoleName,
            ReportId = role.ReportId,
        }).ToList(),
        Reports = r.Reports.Select(report => new DefaultReportListItemResponse
        {
            Id = report.Id,
            Name = report.Name,
            IsDefault = report.IsDefault,
        }).ToList(),
    };

    // ── Filter group mapping helpers ──────────────────────────────────────────

    private static FilterGroup? MapFilterGroup(FilterGroupRequest? req)
    {
        if (req is null) return null;
        return new FilterGroup
        {
            Logic = req.Logic,
            Nodes = req.Nodes.Select(n => new FilterNode
            {
                Condition = n.Condition is null ? null : new FilterCondition
                {
                    FieldId = n.Condition.FieldId,
                    Operator = n.Condition.Operator,
                    Value = n.Condition.Value,
                    SubField = n.Condition.SubField,
                    ValueMode = n.Condition.ValueMode,
                    ValueFieldId = n.Condition.ValueFieldId,
                },
                Group = MapFilterGroup(n.Group),
            }).ToList(),
        };
    }

    private static FilterGroupDto? MapFilterGroupDto(FilterGroup? group)
    {
        if (group is null) return null;
        return new FilterGroupDto
        {
            Logic = group.Logic,
            Nodes = group.Nodes.Select(n => new FilterNodeDto
            {
                Condition = n.Condition is null ? null : new FilterConditionDto
                {
                    FieldId = n.Condition.FieldId,
                    Operator = n.Condition.Operator,
                    Value = n.Condition.Value,
                    SubField = n.Condition.SubField,
                    ValueMode = n.Condition.ValueMode,
                    ValueFieldId = n.Condition.ValueFieldId,
                },
                Group = MapFilterGroupDto(n.Group),
            }).ToList(),
        };
    }

    // ── Table Options mapping helper ──────────────────────────────────────────

    private static ReportOptionsCommand? MapOptions(ReportOptionsRequest? req) =>
        req is null ? null : new ReportOptionsCommand(
            req.ColumnHeaderText, req.ShowEditIcon, req.ShowViewIcon, req.ShowQuickPeekIcon, req.DisableBulkDelete,
            req.DisableBulkUpdate, req.DisableGridEdit, req.ShowDescriptionOnReportPage, req.QuickPeekFormId, req.RowColorJson);

    // ── Chart config mapping helpers ──────────────────────────────────────────

    private static ChartConfigCommand? MapChartConfig(ChartConfigRequest? req)
    {
        if (req is null) return null;
        return new ChartConfigCommand(
            req.ChartType,
            req.SeriesFieldId,
            req.SeriesMode,
            req.AxisLabelX,
            req.AxisLabelY,
            req.YMin,
            req.YMax,
            req.LogScale,
            req.SortBy,
            req.SortDirection,
            req.GoalValue,
            req.GoalLabel,
            req.DataLabelsVisible,
            req.HideMissingCategories,
            req.DrilldownReportId,
            req.SecondaryAxisAggregationFieldIds,
            req.AxisLabelY2,
            req.YMin2,
            req.YMax2,
            req.LogScale2,
            req.GaugeFieldId,
            req.GaugeLowMaxPercent,
            req.GaugeMediumMaxPercent,
            req.DataLabelDisplayAs,
            req.GaugeGoalType,
            req.GaugeGoalFieldId,
            req.GaugeGoalFunction,
            req.GaugeFunction,
            req.GaugeLowColor,
            req.GaugeMediumColor,
            req.GaugeHighColor);
    }

    private static ChartConfigDto? MapChartConfigDto(ChartConfig? chart)
    {
        if (chart is null) return null;
        return new ChartConfigDto
        {
            ChartType = chart.ChartType,
            SeriesFieldId = chart.SeriesFieldId,
            SeriesMode = chart.SeriesMode,
            AxisLabelX = chart.AxisLabelX,
            AxisLabelY = chart.AxisLabelY,
            YMin = chart.YMin,
            YMax = chart.YMax,
            LogScale = chart.LogScale,
            SortBy = chart.SortBy,
            SortDirection = chart.SortDirection,
            GoalValue = chart.GoalValue,
            GoalLabel = chart.GoalLabel,
            DataLabelsVisible = chart.DataLabelsVisible,
            HideMissingCategories = chart.HideMissingCategories,
            DrilldownReportId = chart.DrilldownReportId,
            SecondaryAxisAggregationFieldIds = chart.SecondaryAxisAggregationFieldIds,
            AxisLabelY2 = chart.AxisLabelY2,
            YMin2 = chart.YMin2,
            YMax2 = chart.YMax2,
            LogScale2 = chart.LogScale2,
            GaugeFieldId = chart.GaugeFieldId,
            GaugeFunction = chart.GaugeFunction,
            GaugeLowMaxPercent = chart.GaugeLowMaxPercent,
            GaugeMediumMaxPercent = chart.GaugeMediumMaxPercent,
            DataLabelDisplayAs = chart.DataLabelDisplayAs,
            GaugeGoalType = chart.GaugeGoalType,
            GaugeGoalFieldId = chart.GaugeGoalFieldId,
            GaugeGoalFunction = chart.GaugeGoalFunction,
            GaugeLowColor = chart.GaugeLowColor,
            GaugeMediumColor = chart.GaugeMediumColor,
            GaugeHighColor = chart.GaugeHighColor,
        };
    }
}
