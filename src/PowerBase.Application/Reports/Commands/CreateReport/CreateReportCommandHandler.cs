using System.Text.Json;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Records;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Validation;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Reports.Commands.CreateReport;

public class CreateReportCommandHandler
{
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IReportRepository _reportRepo;
    private readonly IAppUserRepository _appUserRepo;
    private readonly IAppRoleRepository _appRoleRepo;
    private readonly IQueryContext _queryContext;
    private readonly IAuditRepository _auditRepo;
    private readonly ReportConfigValidatorRegistry _configValidatorRegistry;
    private readonly CreateReportCommandValidator _validator;
    private readonly IFieldReferenceIndexer _refIndexer;
    private readonly PowerBase.Application.Formulas.IFormulaExpressionValidator? _exprValidator;
    private readonly PowerBase.Application.Compute.IMaterializedFieldState? _materialized;

    public CreateReportCommandHandler(
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IReportRepository reportRepo,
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
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _reportRepo = reportRepo;
        _appUserRepo = appUserRepo;
        _appRoleRepo = appRoleRepo;
        _queryContext = queryContext;
        _auditRepo = auditRepo;
        _configValidatorRegistry = configValidatorRegistry;
        _validator = new CreateReportCommandValidator();
    }

    public async Task<ReportDetailResult> HandleAsync(CreateReportCommand command, CancellationToken ct = default)
    {
        var validation = await _validator.ValidateAsync(command, ct);
        if (!validation.IsValid)
            throw new ValidationException(
                validation.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()));

        // Fail fast on a nonsense ReportType before any repo call (matches the original
        // AllowedReportTypes check's fail-fast position — the field-aware per-type checks below
        // still need the table/fields loaded, but "is this even a real report type" doesn't).
        if (!_configValidatorRegistry.IsSupported(command.ReportType))
            throw new ValidationException(new Dictionary<string, string[]>
                { ["ReportType"] = [$"Report type must be one of: {string.Join(", ", _configValidatorRegistry.SupportedReportTypes.OrderBy(t => t))}"] });

        var table = await _tableRepo.GetByPublicIdAsync(command.TablePublicId, ct);

        // Report columns/filters/aggregations carry per-table field IDs (AppField.Fid), matching
        // what the client sends and how RunReport/ExportReport resolve them — not the global
        // AppField.Id. Always loaded (not just when some field looks populated) because the
        // per-type validator below independently re-derives which fields are/aren't applicable —
        // it needs the full field list regardless of what the client happened to send.
        var tableFields = await _fieldRepo.ListByTableAsync(table.Id, ct);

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
        var configErrors = _configValidatorRegistry.Validate(command.ReportType, ReportConfigValidationInput.FromCreate(command), fieldsWithReportFormulas);
        ReportFormulaValidator.Validate(command.ReportType, command.ColumnsMode, reportFormulas, tableFields, _exprValidator, configErrors);
        SummaryFormulaValidator.Validate(command.ReportType, summaryVariables, summaryFormulas,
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

        var report = new Report
        {
            AppTableId = table.Id,
            OwnerId = _queryContext.UserId,
            Name = command.Name,
            Description = command.Description,
            ReportType = command.ReportType,
            Visibility = command.Visibility,
            Definition = JsonSerializer.Serialize(definition),
            IsDefault = false,
            DisplayOrder = 0,
            RelationshipPublicId = command.RelationshipPublicId,
        };

        var (reportId, publicId) = await _reportRepo.CreateAsync(report, ct);

        var reportRolesToSave = new List<long>();
        if (command.Visibility == Domain.Enums.Visibility.MyRole.ToString())
        {
            var appUser = await _appUserRepo.GetByAppAndUserAsync(table.AppId, _queryContext.UserId, ct);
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

        if (reportRolesToSave.Count > 0)
        {
            await _reportRepo.SetReportRolesAsync(reportId, reportRolesToSave, ct);
        }

        await _auditRepo.LogActivityAsync(
            AuditActions.Created, AuditEntityTypes.Report, publicId.ToString(), $"Report added: {command.Name}", appId: table.AppId, ct: ct, tableId: table.Id);
        await _refIndexer.ReindexReportAsync(publicId, ct);

        return new ReportDetailResult
        {
            Id = publicId,
            Name = report.Name,
            Description = report.Description,
            ReportType = report.ReportType,
            Visibility = report.Visibility,
            Definition = definition,
            IsDefault = report.IsDefault,
            DisplayOrder = report.DisplayOrder,
            ViewEditFormId = report.ViewEditFormPublicId,
            CreatedOn = DateTime.UtcNow,
        };
    }

}
