using PowerBase.Application.Reports.Commands.CreateReport;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Reports.Validation;

/// <summary>
/// Chart reports use: FilterTree, GroupByFieldId/GroupByMode (category/X-axis — required;
/// for Gauge the wizard sends GaugeFieldId's value here too, since Gauge has no real category
/// axis but RunSummaryAsync still needs a GroupByFieldId to group by), Aggregations (Y-values),
/// Chart (required, chart-type-specific settings), dynamic-filter fields. They do NOT use
/// Columns or SortFields (RunSummaryAsync ignores both for every report type it handles;
/// Chart's own SortBy/SortDirection live inside Chart, not the top-level SortFields list) or
/// HideTotals/GroupDefaultCollapsed/GroupByDescending (Table/Summary grouping-DISPLAY concepts
/// that don't apply to chart rendering).
/// </summary>
public sealed class ChartReportConfigValidator : IReportConfigValidator
{
    private static readonly HashSet<string> AllowedChartTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Bar", "StackedBar", "HorizontalBar", "HorizontalStackedBar",
        "Line", "LineBarCombo", "Pie", "Donut", "Gauge", "Waterfall", "Radial",
    };

    /// <summary>Chart types with no "Series / Group by" crosstab dimension — mirrors the
    /// frontend's chartSupportsSeries getter (pb-report-wizard-dialog.component.ts).</summary>
    private static readonly HashSet<string> NoSeriesChartTypes = new(StringComparer.OrdinalIgnoreCase)
        { "Pie", "Donut", "Gauge", "Waterfall" };

    private static readonly HashSet<string> AllowedSortBy = new(StringComparer.OrdinalIgnoreCase) { "Labels", "Values" };
    private static readonly HashSet<string> AllowedDirection = new(StringComparer.OrdinalIgnoreCase) { "Asc", "Desc" };
    private static readonly HashSet<string> AllowedDataLabelDisplayAs = new(StringComparer.OrdinalIgnoreCase)
        { "Value", "PercentOfSeries" };
    private static readonly HashSet<string> AllowedGaugeGoalType = new(StringComparer.OrdinalIgnoreCase) { "Fixed", "DataValue" };
    private static readonly HashSet<string> AllowedGaugeGoalFunction = new(StringComparer.OrdinalIgnoreCase) { "Sum", "Avg" };
    private static readonly HashSet<string> AllowedGaugeFunction = new(StringComparer.OrdinalIgnoreCase) { "Sum", "Avg", "Max", "Min", "Count" };
    private static readonly System.Text.RegularExpressions.Regex HexColor = new("^#[0-9a-fA-F]{6}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public string ReportType => "Chart";

    public IDictionary<string, string[]> Validate(ReportConfigValidationInput input, IReadOnlyList<AppField> tableFields)
    {
        var errors = new Dictionary<string, string[]>();
        var validFieldIds = CommonReportValidationHelpers.GetValidFieldIds(tableFields);
        var fieldMap = tableFields.Where(f => f.Fid.HasValue).ToDictionary(f => (long)f.Fid!.Value, f => f);

        CommonReportValidationHelpers.ValidateFilterGroup(input.FilterTree, validFieldIds, errors);
        CommonReportValidationHelpers.ValidateDynamicFilterFields(input, validFieldIds, errors);
        CommonReportValidationHelpers.ValidateAggregations(input.Aggregations, validFieldIds, errors);

        // A "Count of records" gauge measures no field and has no category: it is the only chart that runs without a group-by field.
        if (!IsCountGauge(input.Chart))
            CommonReportValidationHelpers.RequirePopulated(input.GroupByFieldId.HasValue, "groupByFieldId", "Chart", errors);
        if (input.GroupByFieldId.HasValue && !validFieldIds.Contains(input.GroupByFieldId.Value))
            CommonReportValidationHelpers.AddError(errors, "groupByFieldId", $"Unknown field ID: {input.GroupByFieldId.Value}");
        if (!string.IsNullOrWhiteSpace(input.GroupByMode) && input.GroupByFieldId.HasValue
            && fieldMap.TryGetValue(input.GroupByFieldId.Value, out var groupByField))
        {
            var allowed = GroupByModeCategoryHelper.GetAllowedGroupByModesForSummaryOrChart(groupByField);
            if (!allowed.Contains(input.GroupByMode, StringComparer.OrdinalIgnoreCase))
                CommonReportValidationHelpers.AddError(errors, "groupByMode",
                    $"groupByMode must be one of: {string.Join(", ", allowed)} for field type '{PowerBase.Application.Relationships.RelationshipTypeLabel.Of(groupByField)}'.");
        }

        CommonReportValidationHelpers.ForbidIfPopulated(input.Columns.Count > 0, "columns", "Chart", errors);
        CommonReportValidationHelpers.ForbidIfPopulated(input.SortFields.Count > 0, "sortFields", "Chart", errors);
        CommonReportValidationHelpers.ForbidIfPopulated(input.TableSortGroup.Count > 0, "tableSortGroup", "Chart", errors);
        CommonReportValidationHelpers.ForbidIfPopulated(input.Options is not null, "options", "Chart", errors);
        CommonReportValidationHelpers.ForbidIfPopulated(input.RowGroupLevels.Count > 0, "rowGroupLevels", "Chart", errors);
        CommonReportValidationHelpers.ForbidIfPopulated(input.SummarySortFields.Count > 0, "summarySortFields", "Chart", errors);

        CommonReportValidationHelpers.RequirePopulated(input.Chart is not null, "chart", "Chart", errors);
        if (input.Chart is not null)
            ValidateChart(input.Chart, validFieldIds, fieldMap, errors);

        // Series/Group by and multiple data values are mutually exclusive — buildChartJsConfig
        // (frontend) only ever plots the FIRST aggregation once a series is set, silently
        // dropping the rest. The report-builder UI already prevents configuring both together
        // (hides the Series section once 2+ data values exist), but that's a client-side
        // convenience only — reject it here too so a direct API call, another future UI surface,
        // or a still-conflicting old saved report can't produce a config part of which is
        // silently ignored at render time.
        if (input.Chart?.SeriesFieldId is not null && input.Aggregations.Count > 1)
            CommonReportValidationHelpers.AddError(errors, "chart.seriesFieldId",
                "A chart with Series / Group by configured can only have one data value — remove the extra data values, or remove the series field.");

        return errors;
    }

    /// <summary>A gauge on "Count" counts the records the report's filter matches; it needs no measured field.</summary>
    internal static bool IsCountGauge(ChartConfigCommand? chart) =>
        chart is not null && string.Equals(chart.ChartType, "Gauge", StringComparison.OrdinalIgnoreCase)
        && string.Equals(chart.GaugeFunction, "Count", StringComparison.OrdinalIgnoreCase);

    private static void ValidateChart(
        ChartConfigCommand chart, HashSet<long> validFieldIds, Dictionary<long, AppField> fieldMap, IDictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(chart.ChartType) || !AllowedChartTypes.Contains(chart.ChartType))
        {
            CommonReportValidationHelpers.AddError(errors, "chart.chartType",
                $"Chart type must be one of: {string.Join(", ", AllowedChartTypes)}");
            return; // per-type rules below all key off a valid ChartType
        }

        if (chart.SeriesFieldId is { } seriesFieldId)
        {
            if (!validFieldIds.Contains(seriesFieldId))
                CommonReportValidationHelpers.AddError(errors, "chart.seriesFieldId", $"Unknown field ID: {seriesFieldId}");
            if (NoSeriesChartTypes.Contains(chart.ChartType))
                CommonReportValidationHelpers.AddError(errors, "chart.seriesFieldId", $"Series is not applicable to {chart.ChartType} charts.");
        }
        if (!string.IsNullOrWhiteSpace(chart.SeriesMode) && chart.SeriesFieldId is { } seriesModeFieldId
            && fieldMap.TryGetValue(seriesModeFieldId, out var seriesField))
        {
            var allowed = GroupByModeCategoryHelper.GetAllowedGroupByModesForSummaryOrChart(seriesField);
            if (!allowed.Contains(chart.SeriesMode, StringComparer.OrdinalIgnoreCase))
                CommonReportValidationHelpers.AddError(errors, "chart.seriesMode",
                    $"seriesMode must be one of: {string.Join(", ", allowed)} for field type '{PowerBase.Application.Relationships.RelationshipTypeLabel.Of(seriesField)}'.");
        }

        if (!string.IsNullOrWhiteSpace(chart.SortBy) && !AllowedSortBy.Contains(chart.SortBy))
            CommonReportValidationHelpers.AddError(errors, "chart.sortBy", $"sortBy must be one of: {string.Join(", ", AllowedSortBy)}");
        if (!string.IsNullOrWhiteSpace(chart.SortDirection) && !AllowedDirection.Contains(chart.SortDirection))
            CommonReportValidationHelpers.AddError(errors, "chart.sortDirection", $"sortDirection must be one of: {string.Join(", ", AllowedDirection)}");

        if (!string.IsNullOrWhiteSpace(chart.DataLabelDisplayAs) && !AllowedDataLabelDisplayAs.Contains(chart.DataLabelDisplayAs))
            CommonReportValidationHelpers.AddError(errors, "chart.dataLabelDisplayAs",
                $"dataLabelDisplayAs must be one of: {string.Join(", ", AllowedDataLabelDisplayAs)}");

        foreach (var secondaryId in chart.SecondaryAxisAggregationFieldIds ?? [])
        {
            if (!validFieldIds.Contains(secondaryId))
                CommonReportValidationHelpers.AddError(errors, "chart.secondaryAxisAggregationFieldIds", $"Unknown field ID: {secondaryId}");
        }

        var isGauge = string.Equals(chart.ChartType, "Gauge", StringComparison.OrdinalIgnoreCase);
        if (isGauge)
        {
            if (!IsCountGauge(chart))
                CommonReportValidationHelpers.RequirePopulated(chart.GaugeFieldId.HasValue, "chart.gaugeFieldId", "Gauge", errors);
            if (chart.GaugeFieldId.HasValue && !validFieldIds.Contains(chart.GaugeFieldId.Value))
                CommonReportValidationHelpers.AddError(errors, "chart.gaugeFieldId", $"Unknown field ID: {chart.GaugeFieldId.Value}");

            if (!string.IsNullOrWhiteSpace(chart.GaugeFunction) && !AllowedGaugeFunction.Contains(chart.GaugeFunction))
                CommonReportValidationHelpers.AddError(errors, "chart.gaugeFunction",
                    $"gaugeFunction must be one of: {string.Join(", ", AllowedGaugeFunction)}");

            foreach (var (key, color) in new[] { ("chart.gaugeLowColor", chart.GaugeLowColor), ("chart.gaugeMediumColor", chart.GaugeMediumColor), ("chart.gaugeHighColor", chart.GaugeHighColor) })
                if (!string.IsNullOrWhiteSpace(color) && !HexColor.IsMatch(color))
                    CommonReportValidationHelpers.AddError(errors, key, "A gauge band colour must be a #rrggbb colour.");

            var goalType = string.IsNullOrWhiteSpace(chart.GaugeGoalType) ? "Fixed" : chart.GaugeGoalType;
            if (!AllowedGaugeGoalType.Contains(goalType))
                CommonReportValidationHelpers.AddError(errors, "chart.gaugeGoalType", $"gaugeGoalType must be one of: {string.Join(", ", AllowedGaugeGoalType)}");

            if (string.Equals(goalType, "DataValue", StringComparison.OrdinalIgnoreCase))
            {
                CommonReportValidationHelpers.RequirePopulated(chart.GaugeGoalFieldId.HasValue, "chart.gaugeGoalFieldId",
                    "Gauge with a Data Value goal", errors);
                if (chart.GaugeGoalFieldId.HasValue && !validFieldIds.Contains(chart.GaugeGoalFieldId.Value))
                    CommonReportValidationHelpers.AddError(errors, "chart.gaugeGoalFieldId", $"Unknown field ID: {chart.GaugeGoalFieldId.Value}");
                if (string.IsNullOrWhiteSpace(chart.GaugeGoalFunction) || !AllowedGaugeGoalFunction.Contains(chart.GaugeGoalFunction))
                    CommonReportValidationHelpers.AddError(errors, "chart.gaugeGoalFunction",
                        $"gaugeGoalFunction must be one of: {string.Join(", ", AllowedGaugeGoalFunction)} when gaugeGoalType is DataValue.");
            }
        }
        else
        {
            CommonReportValidationHelpers.ForbidIfPopulated(chart.GaugeFieldId.HasValue, "chart.gaugeFieldId", "non-Gauge charts", errors);
            CommonReportValidationHelpers.ForbidIfPopulated(chart.GaugeGoalFieldId.HasValue, "chart.gaugeGoalFieldId", "non-Gauge charts", errors);
        }
    }
}
