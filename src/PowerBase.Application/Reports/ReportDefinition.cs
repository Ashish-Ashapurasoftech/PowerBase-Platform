namespace PowerBase.Application.Reports;

public class ReportDefinition
{
    public List<long> Columns { get; set; } = [];

    /// <summary>Table-only: 'Default' (show the table's Default Report Settings columns) or 'Custom' (exactly the
    /// fields in Columns; when none of them can be shown the report has no columns and the viewer shows
    /// "Report not available", as Quickbase does). See ReportColumnResolver.</summary>
    public string ColumnsMode { get; set; } = "Custom";

    // Legacy field — SortFields/SortFieldId/SortDesc were never actually wired up for Summary/
    // Chart reports (RunReportQueryHandler's RunSummaryAsync call never receives the computed
    // sortFields at all — see its dispatch around "report.ReportType is Summary or Chart"), so
    // whatever a report saved here has always been silently ignored. Kept only so old JSON
    // deserializes without data loss; Summary's real (working) sort is SummarySortFields below.
    public List<SortSpec> SortFields { get; set; } = [];

    /// <summary>Table-only: one ordered list unifying sort + group (each level is either a plain
    /// sort, or a sort-and-group with a combine mode), replacing the separate GroupByFieldId +
    /// SortFields mechanism for Table reports specifically. Empty = fall back to
    /// GroupByFieldId/SortFields below (legacy-compat, same convention as SortFieldId/SortDesc).
    /// Summary/Chart reports do not use this — they keep GroupByFieldId/SortFields directly.</summary>
    public List<SortGroupLevel> TableSortGroup { get; set; } = [];

    // New filter tree (supersedes Filters when set)
    public FilterGroup? FilterTree { get; set; }

    // Used by Table (single-field Group panel — legacy fallback once TableSortGroup is set) and
    // Summary (Rows — legacy fallback once RowGroupLevels is set, same convention).
    public long? GroupByFieldId { get; set; }
    /// <summary>EqualValues (default), FirstWord, FirstLetter</summary>
    public string GroupByMode { get; set; } = "EqualValues";
    /// <summary>Summary-only: ordered "Rows" group levels ("Group by X, then by Y, then by Z,
    /// ...") — supersedes GroupByFieldId/GroupByMode above when non-empty, same "empty means
    /// legacy fallback" convention Table's TableSortGroup uses. Independent of, and combines
    /// with, Chart's SeriesFieldId (the crosstab "Columns" dimension) — RunSummaryAsync groups
    /// by every level here plus the crosstab field together in one query.</summary>
    public List<RowGroupLevel> RowGroupLevels { get; set; } = [];
    /// <summary>Summary-only: the report's default row order, referencing its own OUTPUT columns
    /// (a Rows level, Count, or an aggregation) rather than raw table fields — unlike the dead
    /// SortFields above, RunSummaryAsync actually applies this to the SQL ORDER BY. Empty means
    /// the pre-existing default (ascending by the Rows group levels, SummarizeAsync's own
    /// baseline ORDER BY). Forbidden (and the builder UI hides the whole Sorting section)
    /// whenever a crosstab column is configured — one pivoted row spans several underlying cells
    /// once "Group columns" is on, so "sort by Sum of X" has no single well-defined value to sort
    /// by; only sorting by the Rows levels themselves would be unambiguous there, and this was
    /// scoped down to flat (non-crosstab) reports only rather than half-supporting that case.</summary>
    public List<SummarySortField> SummarySortFields { get; set; } = [];
    public bool HideTotals { get; set; }
    /// <summary>null = "Default report setting" (renders the same as false/Expanded, but keeps
    /// that choice distinguishable from an explicit "Expanded by default" pick), true = Collapsed
    /// by default, false = Expanded by default.</summary>
    public bool? GroupDefaultCollapsed { get; set; }
    public bool GroupByDescending { get; set; }
    public List<SummaryAggregation> Aggregations { get; set; } = [];

    /// <summary>Up to <see cref="ReportFormulaFields.MaxFormulas"/> report-only calculated columns. Each is exposed to the
    /// run/export code as a virtual field (reserved Fid) — see <see cref="ReportFormulaFields"/> — so it can be a column,
    /// a filter, a sort, a group-by level or an aggregation like any Formula field, without ever being stored.</summary>
    public List<ReportFormula> ReportFormulas { get; set; } = [];

    /// <summary>Summary/Chart only: the named aggregates ("Revenue (tot)") that <see cref="SummaryFormulas"/> read. See <see cref="SummaryFormulaFields"/>.</summary>
    public List<SummaryVariable> SummaryVariables { get; set; } = [];

    /// <summary>Summary/Chart only: up to <see cref="SummaryFormulaFields.MaxFormulas"/> virtual columns calculated per output row from
    /// <see cref="SummaryVariables"/>. An aggregation whose FieldId is a formula's Id (Function "Formula") shows it as a Summarize value / chart Y value.</summary>
    public List<SummaryFormula> SummaryFormulas { get; set; } = [];

    /// <summary>Table-only. Null when not a Table report or when nothing has been customized.</summary>
    public ReportOptions? Options { get; set; }

    // Dynamic Filters
    public string DynamicFilterType { get; set; } = "Default"; // Default, Custom, None
    public List<long> CustomDynamicFilterFields { get; set; } = [];
    /// <summary>New: structured filter items with optional SubField for Address fields.</summary>
    public List<CustomDynamicFilterItem> CustomDynamicFilterItems { get; set; } = [];
    public bool AllowQuickSearch { get; set; } = true;

    // Chart-only
    public ChartConfig? Chart { get; set; }

    // Legacy compat — kept so old JSON deserializes without data loss
    public long? SortFieldId { get; set; }
    public bool SortDesc { get; set; }
    public List<ReportFilter> Filters { get; set; } = [];
}

// ── Report formulas ────────────────────────────────────────────────────────────

public class ReportFormula
{
    /// <summary>Reserved id (<see cref="ReportFormulaFields.FirstId"/> + 0..<see cref="ReportFormulaFields.MaxFormulas"/> - 1) other parts of the definition (columns, filters, sorts, group-by, aggregations)
    /// use to refer to this formula; it can never collide with a real field's Fid.</summary>
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>One of <see cref="ReportFormulaFields.AllowedTypeCodes"/>.</summary>
    public string TypeCode { get; set; } = "Formula_Text";
    /// <summary>Formula_Number only: Number, Currency, Percent or Rating (the dropdown's "Numeric - Currency" etc.).</summary>
    public string? DisplayAs { get; set; }
    public string Expression { get; set; } = string.Empty;
}

/// <summary>One aggregate a summary formula can read: <see cref="Function"/> of <see cref="FieldId"/>, referred to in formulas as [Name].</summary>
public class SummaryVariable
{
    public long FieldId { get; set; }
    /// <summary>Sum, Avg, Min, Max, StdDev, Median or DistinctCount — whichever the field's type allows.</summary>
    public string Function { get; set; } = "Sum";
    public string Name { get; set; } = string.Empty;
}

public class SummaryFormula
{
    /// <summary>Reserved id (<see cref="SummaryFormulaFields.FirstId"/> + 0..2) that Aggregations and SummarySortFields use to refer to this formula.</summary>
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>One of <see cref="SummaryFormulaFields.AllowedTypeCodes"/> (Chart reports: <see cref="SummaryFormulaFields.ChartTypeCodes"/>).</summary>
    public string TypeCode { get; set; } = "Formula_Number";
    /// <summary>Formula_Number only: Number, Currency, Percent or Rating.</summary>
    public string? DisplayAs { get; set; }
    /// <summary>Formula_Number only: the result is rounded to this many places. Null = unrounded.</summary>
    public int? DecimalPlaces { get; set; }
    public string Expression { get; set; } = string.Empty;
}

// ── Table: unified Sort + Group ────────────────────────────────────────────────

public class SortGroupLevel
{
    public long FieldId { get; set; }
    public bool Desc { get; set; }
    /// <summary>False = plain sort. True = sort-and-group — GroupByMode applies, and the first
    /// level with IsGroup=true becomes the effective grouping field (matching today's single
    /// GroupByFieldId's role: records of the same group must be contiguous).</summary>
    public bool IsGroup { get; set; }
    /// <summary>Only meaningful when IsGroup is true. EqualValues (default), FirstWord, FirstLetter.</summary>
    public string GroupByMode { get; set; } = "EqualValues";
}

// ── Table: Options ──────────────────────────────────────────────────────────────

public class ReportOptions
{
    /// <summary>Default (no truncation/clamp — today's unstated baseline behavior), Truncate
    /// (single line, ellipsis), Wrap (up to 3 lines).</summary>
    public string ColumnHeaderText { get; set; } = "Default";
    public bool ShowEditIcon { get; set; } = true;
    public bool ShowViewIcon { get; set; } = true;
    /// <summary>Only meaningful when the table has a Quick Peek form configured (Form.
    /// IsQuickPeekForm) — otherwise the icon never shows regardless of this flag.</summary>
    public bool ShowQuickPeekIcon { get; set; } = true;
    /// <summary>This report's own Quick Peek form, overriding the table's default (Form.
    /// IsQuickPeekForm) for THIS report only. null means "use the table default" — see
    /// GetQuickPeekFormQueryHandler / the frontend's loadQuickPeekFormDefinition().</summary>
    public Guid? QuickPeekFormId { get; set; }
    public bool DisableBulkDelete { get; set; }
    /// <summary>Hides the "Mass Update" bulk-edit action from the selection toolbar.</summary>
    public bool DisableBulkUpdate { get; set; }
    /// <summary>Hides the Grid Edit toggle (inline cell editing + bulk update) from the report
    /// header entirely, regardless of the viewer's modify permission.</summary>
    public bool DisableGridEdit { get; set; }
    /// <summary>Whether the report's Description (Basics tab) renders on the report view page,
    /// above the toolbar. A long description is clamped with a Show more/Show less toggle there —
    /// this flag only controls whether the block appears at all. Defaults to false (opt-in).</summary>
    public bool ShowDescriptionOnReportPage { get; set; }
    /// <summary>How the report page tints its rows (a Table report): JSON <c>{"mode":"none|choice|column","fieldId":n,"colors":{"Choice":"#rrggbb"}}</c>.
    /// "choice" colours a row by its single-choice field's value; "column" takes the colour from a report column's value. null / "none" = no colouring.
    /// Kept as text so the shape can grow without a schema change; <see cref="ReportRowColors"/> checks it on save.</summary>
    public string? RowColorJson { get; set; }
}

// ── Filter tree ──────────────────────────────────────────────────────────────

public class FilterGroup
{
    /// <summary>"and" or "or"</summary>
    public string Logic { get; set; } = "and";
    public List<FilterNode> Nodes { get; set; } = [];

    /// <summary>Null when the group holds no condition anywhere in it (no nodes, or only empty sub-groups) — such a group
    /// filters nothing, so callers must see it as "no filter" (a non-null tree makes a report take the search-index path).</summary>
    public static FilterGroup? NullIfEmpty(FilterGroup? group) => HasCondition(group) ? group : null;

    private static bool HasCondition(FilterGroup? group) =>
        group is not null && group.Nodes.Any(n => n.Condition is not null || HasCondition(n.Group));
}

/// <summary>Either Condition or Group is set — never both.</summary>
public class FilterNode
{
    public FilterCondition? Condition { get; set; }
    public FilterGroup? Group { get; set; }
}

public class FilterCondition
{
    public long FieldId { get; set; }
    /// <summary>eq, ne, contains, startsWith, gt, gte, lt, lte, wildcard, notWildcard, isCurrentUser, ...</summary>
    public string Operator { get; set; } = "eq";
    public string? Value { get; set; }
    /// <summary>Optional JSON sub-field for complex types (e.g. Address). When set, SQL uses JSON_VALUE(col,'$.subfield').</summary>
    public string? SubField { get; set; }
    /// <summary>"literal" (default/null), "field" (compare to ValueFieldId on the same record), "ask"
    /// (unresolved until the report is run — the viewer is prompted; a condition left unresolved is a no-op),
    /// or "parentField" (Summary matching criteria only — compare to ValueFieldId on the child's parent
    /// record; see Relationships.ParentFieldScope).</summary>
    public string? ValueMode { get; set; }
    /// <summary>Only meaningful when ValueMode == "field" (the other field on this table to compare
    /// against) or "parentField" (the field on the parent table).</summary>
    public long? ValueFieldId { get; set; }

    /// <summary>A Reference condition whose value is the parent's Record ID#, compared with the stored column as it is — not
    /// rewritten to the parent's display key (<c>ReferenceDisplayFilter</c>). Set only for a parent-scoping runtime filter
    /// ("fid__rid:value": a relationship's Report Link, an embedded child report, its Full Report and export).</summary>
    public bool ByRecordId { get; set; }

    /// <summary>What the left side is, for the import filter only (a report never sets it): null or "field" is the field in <see cref="FieldId"/>;
    /// "variable" is the import variable named in <see cref="LeftValue"/>; "formula" is the formula in <see cref="LeftValue"/>. A variable or a formula
    /// that uses no field of the row is the same for every row, so an import works it out once, before it runs, and the condition then reads as an
    /// ordinary one (see <c>ImportFilterOperands</c>).</summary>
    public string? LeftKind { get; set; }
    public string? LeftValue { get; set; }

    /// <summary>For an import's filter on a file column only (a report never sets it): the type the operator reads the column's text as, one of "number",
    /// "date" or "checkbox". A file's columns are all text, so "is before", "is greater than" or "is equal to checked" has to say what to read the cell as; a cell that
    /// cannot be read that way does not match. Null or missing is plain text, as for every other field.</summary>
    public string? ValueType { get; set; }
}

// ── Summary: chained Rows group levels ────────────────────────────────────────

public class RowGroupLevel
{
    public long FieldId { get; set; }
    /// <summary>EqualValues (default), FirstWord, FirstLetter, ... same semantics as GroupByMode.</summary>
    public string GroupByMode { get; set; } = "EqualValues";
}

/// <summary>One entry in Summary's SummarySortFields — references a report OUTPUT column, not a
/// raw table field, since a raw fieldId alone can't identify e.g. "the Avg of Resolution Hours"
/// aggregation specifically (a field can appear in more than one aggregation, e.g. Sum AND Avg of
/// the same field) or which Rows level a repeated field belongs to.</summary>
public class SummarySortField
{
    /// <summary>"RowLevel", "Count", or "Aggregation".</summary>
    public string Target { get; set; } = "RowLevel";
    /// <summary>RowLevel only — index into RowGroupLevels (0 for the legacy single GroupByFieldId,
    /// same convention used everywhere else this session for a single-level fallback).</summary>
    public int? LevelIndex { get; set; }
    /// <summary>Aggregation only — identifies which configured aggregation by field + function
    /// (not by list position, which can shift once hidden fields are filtered out server-side).</summary>
    public long? AggregationFieldId { get; set; }
    public string? AggregationFunction { get; set; }
    public bool Desc { get; set; }
}

// ── Sort ─────────────────────────────────────────────────────────────────────

public class SortSpec
{
    public long FieldId { get; set; }
    public bool Desc { get; set; }
}

// ── Legacy flat filter (kept for backward-compat deserialization) ─────────────

public class ReportFilter
{
    public long FieldId { get; set; }
    /// <summary>eq, ne, contains, startsWith, gt, gte, lt, lte</summary>
    public string Operator { get; set; } = "eq";
    public string? Value { get; set; }
}

// ── Aggregations ─────────────────────────────────────────────────────────────

public class SummaryAggregation
{
    public long FieldId { get; set; }
    /// <summary>Sum, Avg, Min, Max</summary>
    public string Function { get; set; } = "Sum";
    /// <summary>Normal (default) or PercentOfColumnTotal</summary>
    public string DisplayAs { get; set; } = "Normal";
}

/// <summary>SQL-facing sort instruction for IRecordRepository.SummarizeAsync — deliberately
/// simpler/more mechanical than SummarySortField above (that one identifies an aggregation by
/// field+function since a field can be aggregated more than once; by the time RunSummaryAsync
/// resolves it down to this type, it has already found that aggregation's position in the exact
/// aggregations list being passed to SummarizeAsync, so a plain 0-based Index is unambiguous
/// here).</summary>
public record SummarizeSortSpec(SummarizeSortTarget Target, int Index, bool Desc);

public enum SummarizeSortTarget { GroupLevel, Count, Aggregation }

// ── Custom Dynamic Filter Item ────────────────────────────────────────────────

/// <summary>
/// A single dynamic filter slot. For Address fields, SubField specifies
/// which JSON property to filter by (city, country, state, zip, street1, street2).
/// </summary>
public class CustomDynamicFilterItem
{
    public long FieldId { get; set; }
    /// <summary>Optional JSON sub-field for Address types (e.g. "city", "country", "zip").</summary>
    public string? SubField { get; set; }
}

// ── Chart config ─────────────────────────────────────────────────────────────

/// <summary>
/// Chart-report-only config. X-axis/category is GroupByFieldId/GroupByMode, and Y-values are
/// Aggregations (both shared with Summary reports) — this class only holds what's unique to charts.
/// </summary>
public class ChartConfig
{
    /// <summary>Bar, StackedBar, HorizontalBar, HorizontalStackedBar, Line, LineBarCombo, Pie, Donut, Gauge, Waterfall, Radial</summary>
    public string ChartType { get; set; } = "Bar";

    /// <summary>Optional second grouping dimension ("Series / Group by") — splits each category into multiple datasets.</summary>
    public long? SeriesFieldId { get; set; }
    /// <summary>EqualValues (default), FirstWord, FirstLetter — same semantics as GroupByMode.</summary>
    public string SeriesMode { get; set; } = "EqualValues";

    public string? AxisLabelX { get; set; }
    public string? AxisLabelY { get; set; }
    public decimal? YMin { get; set; }
    public decimal? YMax { get; set; }
    public bool LogScale { get; set; }

    /// <summary>Labels or Values</summary>
    public string SortBy { get; set; } = "Labels";
    /// <summary>Asc or Desc</summary>
    public string SortDirection { get; set; } = "Asc";

    public decimal? GoalValue { get; set; }
    public string? GoalLabel { get; set; }

    public bool DataLabelsVisible { get; set; }
    /// <summary>Only meaningful when DataLabelsVisible is true. "Value" (default) or "PercentOfSeries"
    /// (each label shows its share of that dataset's own total). Not applicable to Gauge, which has
    /// no data-labels toggle at all.</summary>
    public string DataLabelDisplayAs { get; set; } = "Value";
    public bool HideMissingCategories { get; set; }

    /// <summary>Report opened when a chart segment is clicked, filtered by the clicked category value. Null = use the table's default report.</summary>
    public Guid? DrilldownReportId { get; set; }

    // ── Line / LineBarCombo dual y-axis ──
    /// <summary>Which of the Aggregations field IDs render on the secondary axis (Line) / as bars (LineBarCombo). Everything else renders on the primary axis / as lines.</summary>
    public List<long> SecondaryAxisAggregationFieldIds { get; set; } = [];
    public string? AxisLabelY2 { get; set; }
    public decimal? YMin2 { get; set; }
    public decimal? YMax2 { get; set; }
    public bool LogScale2 { get; set; }

    // ── Gauge ──
    /// <summary>The field the gauge measures. The wizard also uses this as GroupByFieldId under the hood (Gauge has no category axis).</summary>
    public long? GaugeFieldId { get; set; }
    /// <summary>How GaugeFieldId is summarized: Sum, Avg, Max, or Min. Null/blank defaults to Sum. "Count" counts the records the
    /// report's filter matches (Quickbase's "Count of records" gauge) and needs no GaugeFieldId.</summary>
    public string? GaugeFunction { get; set; }
    /// <summary>Upper bound (%) of the "Low" color band.</summary>
    public decimal GaugeLowMaxPercent { get; set; } = 30;
    /// <summary>Upper bound (%) of the "Medium" color band; above this is "High".</summary>
    public decimal GaugeMediumMaxPercent { get; set; } = 70;
    /// <summary>Colour (#rrggbb) of the Low / Medium / High band. Null = the default red / amber / green.</summary>
    public string? GaugeLowColor { get; set; }
    public string? GaugeMediumColor { get; set; }
    public string? GaugeHighColor { get; set; }
    /// <summary>"Fixed" (default — GoalValue is a literal number) or "DataValue" (the goal is a
    /// live aggregate — GaugeGoalFieldId summarized by GaugeGoalFunction — resolved at query time).</summary>
    public string GaugeGoalType { get; set; } = "Fixed";
    /// <summary>Only meaningful when GaugeGoalType is "DataValue".</summary>
    public long? GaugeGoalFieldId { get; set; }
    /// <summary>Sum or Avg. Only meaningful when GaugeGoalType is "DataValue".</summary>
    public string? GaugeGoalFunction { get; set; }
}
