namespace PowerBase.API.Models.Reports;

public class CreateReportRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Visibility { get; set; } = "Personal";
    public string ReportType { get; set; } = "Table";
    public List<long> Columns { get; set; } = [];
    /// <summary>Table-only. "Default" (Columns empty — all reportable fields) or "Custom".</summary>
    public string ColumnsMode { get; set; } = "Custom";
    public List<Guid>? VisibleToRoleIds { get; set; }

    /// <summary>Set by the relationship wizard when creating the hidden "Embedded for {Parent}" report,
    /// so the report is removed together with the relationship.</summary>
    public Guid? RelationshipId { get; set; }

    /// <summary>Up to 3 report-only calculated columns (see ReportFormulaFields). Table reports: custom columns only.</summary>
    public List<ReportFormulaRequest> ReportFormulas { get; set; } = [];

    /// <summary>Summary/Chart only: the named aggregates (field + Summarize-by + name) that summary formulas read.</summary>
    public List<SummaryVariableRequest> SummaryVariables { get; set; } = [];

    /// <summary>Summary/Chart only: up to 3 virtual columns calculated per group from the summary variables.</summary>
    public List<SummaryFormulaRequest> SummaryFormulas { get; set; } = [];

    /// <summary>Legacy — never actually applied to Summary/Chart reports (RunSummaryAsync never
    /// receives it). Kept only so old JSON deserializes without data loss; Summary's real sort is
    /// SummarySortFields below.</summary>
    public List<SortSpecRequest> SortFields { get; set; } = [];

    /// <summary>Table-only unified Sort + Group list.</summary>
    public List<SortGroupLevelRequest> TableSortGroup { get; set; } = [];

    // New filter tree
    public FilterGroupRequest? FilterTree { get; set; }

    // Table (Group panel) / Summary (Rows)
    public long? GroupByFieldId { get; set; }
    public string GroupByMode { get; set; } = "EqualValues";
    /// <summary>Summary-only: ordered "Rows" group levels — supersedes GroupByFieldId/GroupByMode
    /// when non-empty.</summary>
    public List<RowGroupLevelRequest> RowGroupLevels { get; set; } = [];
    /// <summary>Summary-only, and only when no crosstab column is configured — the report's
    /// default row order, referencing its own output columns (a Rows level, Count, or an
    /// aggregation) rather than a raw table field.</summary>
    public List<SummarySortFieldRequest> SummarySortFields { get; set; } = [];
    public bool HideTotals { get; set; }
    /// <summary>null = "Default report setting", true = Collapsed by default, false = Expanded by default.</summary>
    public bool? GroupDefaultCollapsed { get; set; }
    public bool GroupByDescending { get; set; }
    public List<SummaryAggregationRequest> Aggregations { get; set; } = [];
    public string DynamicFilterType { get; set; } = "Default";
    public List<long> CustomDynamicFilterFields { get; set; } = [];
    public List<CustomDynamicFilterItemRequest> CustomDynamicFilterItems { get; set; } = [];
    public bool AllowQuickSearch { get; set; } = true;

    // Chart-only
    public ChartConfigRequest? Chart { get; set; }

    /// <summary>Table-only.</summary>
    public ReportOptionsRequest? Options { get; set; }
}

public class SortGroupLevelRequest
{
    public long FieldId { get; set; }
    public bool Desc { get; set; }
    public bool IsGroup { get; set; }
    public string GroupByMode { get; set; } = "EqualValues";
}

public class ReportFormulaRequest
{
    /// <summary>Reserved id (2000000001 up to 2000000010, see ReportFormulaFields.MaxFormulas) that columns, filters, sorts, group-bys and aggregations use to refer to this formula.</summary>
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TypeCode { get; set; } = "Formula_Text";
    public string? DisplayAs { get; set; }
    public string Expression { get; set; } = string.Empty;
}

public class SummaryVariableRequest
{
    public long FieldId { get; set; }
    public string Function { get; set; } = "Sum";
    public string Name { get; set; } = string.Empty;
}

public class SummaryFormulaRequest
{
    /// <summary>Reserved id (2000000101 to 2000000103) that aggregations and sorts use to refer to this formula.</summary>
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TypeCode { get; set; } = "Formula_Number";
    public string? DisplayAs { get; set; }
    public int? DecimalPlaces { get; set; }
    public string Expression { get; set; } = string.Empty;
}

public class RowGroupLevelRequest
{
    public long FieldId { get; set; }
    public string GroupByMode { get; set; } = "EqualValues";
}

public class SummarySortFieldRequest
{
    /// <summary>"RowLevel", "Count", or "Aggregation".</summary>
    public string Target { get; set; } = "RowLevel";
    public int? LevelIndex { get; set; }
    public long? AggregationFieldId { get; set; }
    public string? AggregationFunction { get; set; }
    public bool Desc { get; set; }
}

public class ReportOptionsRequest
{
    public string ColumnHeaderText { get; set; } = "Default";
    public bool ShowEditIcon { get; set; } = true;
    public bool ShowViewIcon { get; set; } = true;
    public bool ShowQuickPeekIcon { get; set; } = true;
    /// <summary>This report's own Quick Peek form, overriding the table's default (Form.
    /// IsQuickPeekForm) for THIS report only. null means "use the table default".</summary>
    public Guid? QuickPeekFormId { get; set; }
    public bool DisableBulkDelete { get; set; }
    public bool DisableBulkUpdate { get; set; }
    public bool DisableGridEdit { get; set; }
    public bool ShowDescriptionOnReportPage { get; set; }
    /// <summary>Row colouring (see ReportOptions.RowColorJson). Null = none.</summary>
    public string? RowColorJson { get; set; }
}

public class CustomDynamicFilterItemRequest
{
    public long FieldId { get; set; }
    public string? SubField { get; set; }
}

// ── Chart config request model ────────────────────────────────────────────────

public class ChartConfigRequest
{
    public string ChartType { get; set; } = "Bar";
    public long? SeriesFieldId { get; set; }
    public string SeriesMode { get; set; } = "EqualValues";
    public string? AxisLabelX { get; set; }
    public string? AxisLabelY { get; set; }
    public decimal? YMin { get; set; }
    public decimal? YMax { get; set; }
    public bool LogScale { get; set; }
    public string SortBy { get; set; } = "Labels";
    public string SortDirection { get; set; } = "Asc";
    public decimal? GoalValue { get; set; }
    public string? GoalLabel { get; set; }
    public bool DataLabelsVisible { get; set; }
    public bool HideMissingCategories { get; set; }
    public Guid? DrilldownReportId { get; set; }
    public List<long> SecondaryAxisAggregationFieldIds { get; set; } = [];
    public string? AxisLabelY2 { get; set; }
    public decimal? YMin2 { get; set; }
    public decimal? YMax2 { get; set; }
    public bool LogScale2 { get; set; }
    public long? GaugeFieldId { get; set; }
    public string? GaugeFunction { get; set; }
    public decimal GaugeLowMaxPercent { get; set; } = 30;
    public decimal GaugeMediumMaxPercent { get; set; } = 70;
    public string DataLabelDisplayAs { get; set; } = "Value";
    public string GaugeGoalType { get; set; } = "Fixed";
    public long? GaugeGoalFieldId { get; set; }
    public string? GaugeGoalFunction { get; set; }
    public string? GaugeLowColor { get; set; }
    public string? GaugeMediumColor { get; set; }
    public string? GaugeHighColor { get; set; }
}

// ── Filter tree request models ────────────────────────────────────────────────

public class FilterGroupRequest
{
    public string Logic { get; set; } = "and";
    public List<FilterNodeRequest> Nodes { get; set; } = [];
}

public class FilterNodeRequest
{
    public FilterConditionRequest? Condition { get; set; }
    public FilterGroupRequest? Group { get; set; }
}

public class FilterConditionRequest
{
    public long FieldId { get; set; }
    public string Operator { get; set; } = "eq";
    public string? Value { get; set; }
    /// <summary>Optional JSON sub-field for complex types (e.g. Address street/city, DateRange start/end).</summary>
    public string? SubField { get; set; }
    /// <summary>"literal" (default/null), "field", or "ask".</summary>
    public string? ValueMode { get; set; }
    /// <summary>Only meaningful when ValueMode == "field".</summary>
    public long? ValueFieldId { get; set; }
}

// ── Sort request model ────────────────────────────────────────────────────────

public class SortSpecRequest
{
    public long FieldId { get; set; }
    public bool Desc { get; set; }
}

// ── Aggregation request model ─────────────────────────────────────────────────

public class SummaryAggregationRequest
{
    public long FieldId { get; set; }
    public string Function { get; set; } = "Sum";
    public string DisplayAs { get; set; } = "Normal";
}
