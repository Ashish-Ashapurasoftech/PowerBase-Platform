using PowerBase.API.Models.Records;

namespace PowerBase.API.Models.Reports;

public class ReportRunResponse
{
    public IReadOnlyList<ReportColumnDto> Columns { get; init; } = [];
    public IReadOnlyList<RecordResponse> Rows { get; init; } = [];
    public int TotalCount { get; init; }
    /// <summary>True when TotalCount is a cap ("at least this many"): only with the Reports:CountCap option set, on a Table report
    /// whose total was counted in SQL. Always false by default (the total is exact).</summary>
    public bool TotalCountIsCapped { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public bool IsDataMasked { get; init; }
    /// <summary>Table reports: true when the report is on Custom columns and none of them can be shown (none picked, or every picked
    /// field is gone or hidden from the viewer). No rows are returned; the viewer shows "Report not available", as Quickbase does.</summary>
    public bool NoColumnsAvailable { get; init; }
    /// <summary>Gauge charts only, and only when Chart.GaugeGoalType is "DataValue" — the live
    /// aggregate (GaugeGoalFieldId summarized by GaugeGoalFunction) computed from this run's
    /// rows, resolving what the goal actually is right now. Null for every other chart type,
    /// for a Fixed-goal Gauge (use Chart.GoalValue directly), or when the goal field isn't
    /// visible/configured.</summary>
    public decimal? ResolvedGaugeGoalValue { get; init; }
    /// <summary>Table reports only: grand-total aggregates per column (keyed by field id) over EVERY
    /// record matching the report's filters — not just this page's rows. Only columns that opted
    /// into a total/average row are present; empty when the report hides totals.</summary>
    public IReadOnlyDictionary<string, ReportColumnTotalDto> Totals { get; init; } = new Dictionary<string, ReportColumnTotalDto>();
    /// <summary>Set (to 50,000) when the report sorts or filters by a calculated or encrypted field and more records matched
    /// than that: the order and TotalCount then cover only the first this-many records (by Record ID#). Null when they cover
    /// every matching record.</summary>
    public int? InMemoryRowLimit { get; init; }
    /// <summary>True when a column that opted into a total/average row is missing from Totals because its total couldn't be
    /// worked out exactly over every matching record — left out rather than shown covering only some.</summary>
    public bool TotalsIncomplete { get; init; }
    /// <summary>True when totals were intentionally skipped (RunReportRequest.SkipTotals) so the client keeps its existing totals.</summary>
    public bool TotalsSkipped { get; init; }
    /// <summary>Paged Summary reports only (RunReportRequest.PageSummary): the grand-totals row over every
    /// group, not just this page, keyed by column Key. Null value = no total for that column (Distinct
    /// Count, Std Dev, Median, summary formulas, % of total, non-numeric Min/Max). Null when not paged.</summary>
    public IReadOnlyDictionary<string, decimal?>? SummaryTotals { get; init; }
    /// <summary>Paged crosstab Summary only: every column value with its totals over all groups, and this page's
    /// pivot-row totals. SummaryTotals holds the grand totals. Null otherwise.</summary>
    public PowerBase.Application.Reports.Queries.RunReport.CrosstabSummaryResult? CrosstabSummary { get; init; }
}

public class ReportColumnTotalDto
{
    /// <summary>Plain sum (for a checkbox column: how many records are checked).</summary>
    public decimal Sum { get; init; }
    /// <summary>Records with a non-blank value — the average's denominator when blanks don't count as 0.</summary>
    public long NonBlankCount { get; init; }
    /// <summary>All records matching the report's filters — the average's denominator when blanks count as 0.</summary>
    public long RowCount { get; init; }
}

public class ReportColumnDto
{
    public long FieldId { get; init; }
    /// <summary>Unique per-column key for reading this column's value out of a row's fields —
    /// use this, not FieldId, to look up a row's value for this column (Summary/Chart reports
    /// can have several columns sharing the same FieldId, e.g. Sum and Avg of the same field).</summary>
    public string Key { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string TypeCode { get; init; } = string.Empty;
}
