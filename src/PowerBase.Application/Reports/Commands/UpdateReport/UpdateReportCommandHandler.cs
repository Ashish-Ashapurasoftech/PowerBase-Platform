using System.Text.Json;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Validation;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Reports.Commands.UpdateReport;

public class UpdateReportCommandHandler
{
    private readonly IReportRepository _reportRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IAppAccessService _appAccessService;
    private readonly IAppUserRepository _appUserRepo;
    private readonly IAppRoleRepository _appRoleRepo;
    private readonly IQueryContext _queryContext;
    private readonly IAuditRepository _auditRepo;
    private readonly ReportConfigValidatorRegistry _configValidatorRegistry;
    private readonly IFieldReferenceIndexer _refIndexer;
    private readonly PowerBase.Application.Formulas.IFormulaExpressionValidator? _exprValidator;
    private readonly PowerBase.Application.Compute.IMaterializedFieldState? _materialized;

    private static readonly HashSet<string> AllowedVisibilities = ["Personal", "Shared", "MyRole", "SpecificRoles", "RoleScoped", Domain.Enums.ReportVisibility.Hidden];

    public UpdateReportCommandHandler(
        IReportRepository reportRepo,
        IAppFieldRepository fieldRepo,
        IAppAccessService appAccessService,
        IAppUserRepository appUserRepo,
        IAppRoleRepository appRoleRepo,
        IQueryContext queryContext,
        IAuditRepository auditRepo,
        ReportConfigValidatorRegistry configValidatorRegistry,
        IFieldReferenceIndexer? refIndexer = null,
        PowerBase.Application.Formulas.IFormulaExpressionValidator? exprValidator = null,
        PowerBase.Application.Compute.IMaterializedFieldState? materialized = null)
    {
        _exprValidator = exprValidator;
        _materialized = materialized;
        _refIndexer = refIndexer ?? NullFieldReferenceIndexer.Instance;
        _reportRepo = reportRepo;
        _fieldRepo = fieldRepo;
        _appAccessService = appAccessService;
        _appUserRepo = appUserRepo;
        _appRoleRepo = appRoleRepo;
        _queryContext = queryContext;
        _auditRepo = auditRepo;
        _configValidatorRegistry = configValidatorRegistry;
    }

    public async Task HandleAsync(UpdateReportCommand command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
            throw new ValidationException(new Dictionary<string, string[]> { ["Name"] = ["Name is required."] });
        if (command.Name.Length > 200)
            throw new ValidationException(new Dictionary<string, string[]> { ["Name"] = ["Name must be 200 characters or fewer."] });
        if (!AllowedVisibilities.Contains(command.Visibility))
            throw new ValidationException(new Dictionary<string, string[]>
                { ["Visibility"] = [$"Visibility must be one of: {string.Join(", ", AllowedVisibilities)}"] });

        // Fetched up front (throws NotFoundException if missing) — ReportType is immutable after
        // creation (not part of UpdateReportCommand), but the per-type validator still needs to
        // know it, and AppTableId is needed to load the table's real fields for field-ID/type
        // validation. Fixes a pre-existing gap: Update never validated column/filter field IDs
        // against the table the way Create did.
        var existingReport = await _reportRepo.GetByPublicIdAsync(command.ReportPublicId, ct);
        var tableFields = await _fieldRepo.ListByTableAsync(existingReport.AppTableId, ct);

        // A sort on a runtime field (never stored) is dropped silently (runtime field cache plan, D2 / D6): an old report keeps saving.
        if (_materialized is not null)
            PowerBase.Application.RuntimeCache.RuntimeSortRule.StripFromSave(command.SortFields, command.TableSortGroup,
                PowerBase.Application.RuntimeCache.RuntimeSortRule.Keys(tableFields, await _materialized.RuntimeFieldIdsAsync(ct)));

        var reportFormulas = (command.ReportFormulas ?? []).Select(f => new ReportFormula
        {
            Id = f.Id, Name = f.Name?.Trim() ?? string.Empty, TypeCode = f.TypeCode, DisplayAs = f.DisplayAs, Expression = f.Expression ?? string.Empty,
        }).ToList();
        var summaryVariables = (command.SummaryVariables ?? []).Select(v => new SummaryVariable
        {
            FieldId = v.FieldId, Function = v.Function, Name = v.Name?.Trim() ?? string.Empty,
        }).ToList();
        var summaryFormulas = (command.SummaryFormulas ?? []).Select(f => new SummaryFormula
        {
            Id = f.Id, Name = f.Name?.Trim() ?? string.Empty, TypeCode = f.TypeCode, DisplayAs = f.DisplayAs,
            DecimalPlaces = f.DecimalPlaces, Expression = f.Expression ?? string.Empty,
        }).ToList();
        // The report's own formulas count as fields for the checks below (a column/filter/sort/aggregation may use one).
        var reportTableId = tableFields.FirstOrDefault()?.AppTableId ?? 0;
        IReadOnlyList<AppField> fieldsWithReportFormulas =
            [.. tableFields, .. ReportFormulaFields.Build(reportFormulas, reportTableId), .. SummaryFormulaFields.BuildFormulaFields(summaryFormulas, reportTableId)];
        var configErrors = _configValidatorRegistry.Validate(existingReport.ReportType, ReportConfigValidationInput.FromUpdate(command), fieldsWithReportFormulas);
        ReportFormulaValidator.Validate(existingReport.ReportType, command.ColumnsMode, reportFormulas, tableFields, _exprValidator, configErrors);
        SummaryFormulaValidator.Validate(existingReport.ReportType, summaryVariables, summaryFormulas,
            [.. tableFields, .. ReportFormulaFields.Build(reportFormulas, reportTableId)], _exprValidator, configErrors); // a variable may summarize a report formula
        if (configErrors.Count > 0)
            throw new ValidationException(new Dictionary<string, string[]>(configErrors));

        var definition = new ReportDefinition
        {
            Columns = command.Columns,
            ColumnsMode = string.IsNullOrWhiteSpace(command.ColumnsMode) ? "Custom" : command.ColumnsMode,
            SortFields = command.SortFields ?? [],
            TableSortGroup = (command.TableSortGroup ?? []).Select(l => new SortGroupLevel
            {
                FieldId = l.FieldId,
                Desc = l.Desc,
                IsGroup = l.IsGroup,
                GroupByMode = string.IsNullOrWhiteSpace(l.GroupByMode) ? "EqualValues" : l.GroupByMode,
            }).ToList(),
            ReportFormulas = reportFormulas,
            SummaryVariables = summaryVariables,
            SummaryFormulas = summaryFormulas,
            RowGroupLevels = (command.RowGroupLevels ?? []).Select(l => new RowGroupLevel
            {
                FieldId = l.FieldId,
                GroupByMode = string.IsNullOrWhiteSpace(l.GroupByMode) ? "EqualValues" : l.GroupByMode,
            }).ToList(),
            SummarySortFields = (command.SummarySortFields ?? []).Select(s => new SummarySortField
            {
                Target = string.IsNullOrWhiteSpace(s.Target) ? "RowLevel" : s.Target,
                LevelIndex = s.LevelIndex,
                AggregationFieldId = s.AggregationFieldId,
                AggregationFunction = s.AggregationFunction,
                Desc = s.Desc,
            }).ToList(),
            FilterTree = FilterGroup.NullIfEmpty(command.FilterTree),
            GroupByFieldId = command.GroupByFieldId,
            GroupByMode = string.IsNullOrWhiteSpace(command.GroupByMode) ? "EqualValues" : command.GroupByMode,
            HideTotals = command.HideTotals,
            GroupDefaultCollapsed = command.GroupDefaultCollapsed,
            GroupByDescending = command.GroupByDescending,
            Options = command.Options is null ? null : new ReportOptions
            {
                ColumnHeaderText = string.IsNullOrWhiteSpace(command.Options.ColumnHeaderText) ? "Default" : command.Options.ColumnHeaderText,
                ShowEditIcon = command.Options.ShowEditIcon,
                ShowViewIcon = command.Options.ShowViewIcon,
                ShowQuickPeekIcon = command.Options.ShowQuickPeekIcon,
                QuickPeekFormId = command.Options.QuickPeekFormId,
                DisableBulkDelete = command.Options.DisableBulkDelete,
                DisableBulkUpdate = command.Options.DisableBulkUpdate,
                DisableGridEdit = command.Options.DisableGridEdit,
                ShowDescriptionOnReportPage = command.Options.ShowDescriptionOnReportPage,
                RowColorJson = ReportRowColors.Normalize(command.Options.RowColorJson),
            },
            Aggregations = command.Aggregations.Select(a => new SummaryAggregation
            {
                FieldId = a.FieldId,
                Function = a.Function,
                DisplayAs = string.IsNullOrWhiteSpace(a.DisplayAs) ? "Normal" : a.DisplayAs,
            }).ToList(),
            DynamicFilterType = string.IsNullOrWhiteSpace(command.DynamicFilterType) ? "Default" : command.DynamicFilterType,
            CustomDynamicFilterFields = command.CustomDynamicFilterFields ?? [],
            CustomDynamicFilterItems = command.CustomDynamicFilterItems ?? [],
            AllowQuickSearch = command.AllowQuickSearch,
            Chart = command.Chart is null ? null : new ChartConfig
            {
                ChartType = string.IsNullOrWhiteSpace(command.Chart.ChartType) ? "Bar" : command.Chart.ChartType,
                SeriesFieldId = command.Chart.SeriesFieldId,
                SeriesMode = string.IsNullOrWhiteSpace(command.Chart.SeriesMode) ? "EqualValues" : command.Chart.SeriesMode,
                AxisLabelX = command.Chart.AxisLabelX,
                AxisLabelY = command.Chart.AxisLabelY,
                YMin = command.Chart.YMin,
                YMax = command.Chart.YMax,
                LogScale = command.Chart.LogScale,
                SortBy = string.IsNullOrWhiteSpace(command.Chart.SortBy) ? "Labels" : command.Chart.SortBy,
                SortDirection = string.IsNullOrWhiteSpace(command.Chart.SortDirection) ? "Asc" : command.Chart.SortDirection,
                GoalValue = command.Chart.GoalValue,
                GoalLabel = command.Chart.GoalLabel,
                DataLabelsVisible = command.Chart.DataLabelsVisible,
                HideMissingCategories = command.Chart.HideMissingCategories,
                DrilldownReportId = command.Chart.DrilldownReportId,
                SecondaryAxisAggregationFieldIds = command.Chart.SecondaryAxisAggregationFieldIds ?? [],
                AxisLabelY2 = command.Chart.AxisLabelY2,
                YMin2 = command.Chart.YMin2,
                YMax2 = command.Chart.YMax2,
                LogScale2 = command.Chart.LogScale2,
                GaugeFieldId = command.Chart.GaugeFieldId,
                GaugeFunction = command.Chart.GaugeFunction,
                GaugeLowMaxPercent = command.Chart.GaugeLowMaxPercent,
                GaugeMediumMaxPercent = command.Chart.GaugeMediumMaxPercent,
                DataLabelDisplayAs = string.IsNullOrWhiteSpace(command.Chart.DataLabelDisplayAs) ? "Value" : command.Chart.DataLabelDisplayAs,
                GaugeGoalType = string.IsNullOrWhiteSpace(command.Chart.GaugeGoalType) ? "Fixed" : command.Chart.GaugeGoalType,
                GaugeGoalFieldId = command.Chart.GaugeGoalFieldId,
                GaugeGoalFunction = command.Chart.GaugeGoalFunction,
                GaugeLowColor = command.Chart.GaugeLowColor,
                GaugeMediumColor = command.Chart.GaugeMediumColor,
                GaugeHighColor = command.Chart.GaugeHighColor,
            },
        };

        var definitionJson = JsonSerializer.Serialize(definition);

        var affected = await _reportRepo.UpdateAsync(
            command.ReportPublicId, command.Name, command.Description,
            command.Visibility, definitionJson, ct);

        if (affected == 0)
            throw new NotFoundException("Report", command.ReportPublicId);

        var appId = await _reportRepo.GetAppIdByPublicIdAsync(command.ReportPublicId, ct);

        var reportRolesToSave = new List<long>();
        if (command.Visibility == Domain.Enums.Visibility.MyRole.ToString())
        {
            var appUser = await _appUserRepo.GetByAppAndUserAsync(appId, _queryContext.UserId, ct);
            if (appUser?.AppRoleId is not null)
            {
                reportRolesToSave.Add(appUser.AppRoleId);
            }
        }
        else if (command.Visibility == Domain.Enums.Visibility.SpecificRoles.ToString() && command.VisibleToRoleIds?.Count > 0)
        {
            foreach (var rolePubId in command.VisibleToRoleIds)
            {
                var role = await _appRoleRepo.GetByPublicIdAsync(rolePubId, ct);
                if (role is not null)
                {
                    reportRolesToSave.Add(role.Id);
                }
            }
        }

        if (command.Visibility == Domain.Enums.Visibility.MyRole.ToString() || command.Visibility == Domain.Enums.Visibility.SpecificRoles.ToString())
        {
            await _reportRepo.SetReportRolesAsync(existingReport.Id, reportRolesToSave, ct);
        }
        else
        {
            // Clear mappings if visibility changed to something else
            await _reportRepo.SetReportRolesAsync(existingReport.Id, [], ct);
        }

        await _auditRepo.LogActivityAsync(
            AuditActions.Updated, AuditEntityTypes.Report, command.ReportPublicId.ToString(), $"Report name changed to {command.Name}", appId: appId, ct: ct, tableId: existingReport.AppTableId);
        await _refIndexer.ReindexReportAsync(command.ReportPublicId, ct);
    }
}
