using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Records;
using PowerBase.Application.Reports;
using RunReport = PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Application.Common.Formatting;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.Application.Reports.Queries.ExportReport;

public class ExportReportQueryHandler
{
    private readonly IReportRepository _reportRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IRolePermissionEnforcer _enforcer;
    private readonly IUserRepository _userRepo;
    private readonly IFormulaProjector _formulaProjector;
    private readonly Relationships.IRelationalProjector _relationalProjector;
    private readonly IAzureSearchService _searchService;
    private readonly IQueryContext _queryContext;
    private readonly Compute.IMaterializedFieldState? _materialized;
    private readonly IReportWorkerFactory? _summaryWorkers;
    private readonly ISummaryResourceMonitor? _summaryMonitor;
    private readonly Common.Configurations.ReportSummaryOptions? _summaryOptions;
    private readonly Microsoft.Extensions.Logging.ILogger<ExportReportQueryHandler>? _logger;
    private readonly IQueryPlanGuard? _queryGuard;
    private readonly IAppRepository? _appRepo;
    private readonly IAppUserRepository? _appUserRepo;

    /// <summary>Rows per page when the whole export is plain SQL (no calculated filter or sort left): paged, never capped.</summary>
    public const int SqlExportPageSize = 5000;

    public ExportReportQueryHandler(
        IReportRepository reportRepo,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IRolePermissionEnforcer enforcer,
        IUserRepository userRepo,
        IFormulaProjector formulaProjector,
        Relationships.IRelationalProjector relationalProjector,
        IAzureSearchService searchService,
        IQueryContext queryContext,
        Compute.IMaterializedFieldState? materialized = null,
        IReportWorkerFactory? summaryWorkers = null,
        Microsoft.Extensions.Options.IOptions<Common.Configurations.ReportSummaryOptions>? summaryOptions = null,
        ISummaryResourceMonitor? summaryMonitor = null,
        Microsoft.Extensions.Logging.ILogger<ExportReportQueryHandler>? logger = null,
        IQueryPlanGuard? queryGuard = null,
        IAppRepository? appRepo = null,
        IAppUserRepository? appUserRepo = null)
    {
        _appUserRepo = appUserRepo;
        _appRepo = appRepo;
        _queryGuard = queryGuard;
        _summaryWorkers = summaryWorkers;
        _summaryOptions = summaryOptions?.Value;
        _summaryMonitor = summaryMonitor;
        _logger = logger;
        _materialized = materialized;
        _reportRepo = reportRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _enforcer = enforcer;
        _userRepo = userRepo;
        _formulaProjector = formulaProjector;
        _relationalProjector = relationalProjector;
        _searchService = searchService;
        _queryContext = queryContext;
    }

    public async Task<ExportResult> HandleAsync(ExportReportQuery query, CancellationToken ct = default)
    {
        // An export reads every matching record: the heaviest read there is, and a second of delay does not matter. It may use the read
        // replica (when it is on and fresh enough); metadata, access checks and everything else here still read the primary.
        using var replicaScope = Common.ReadReplicaScope.Begin(Common.ReadReplicaLane.Interactive);
        var report = await _reportRepo.GetByPublicIdAsync(query.ReportPublicId, ct);
        var table = await _tableRepo.GetByIdAsync(report.AppTableId, ct);
        var allFields = await _fieldRepo.ListByTableAsync(table.Id, ct);

        var access = await _enforcer.GetTableAccessAsync(table, allFields, ct);
        if (!access.CanView)
            return BuildExport([], [], "export", query.Format);

        var definition = JsonSerializer.Deserialize<ReportDefinition>(report.Definition) ?? new ReportDefinition();
        // Totals/grouping that no longer fit a field whose type was changed are skipped (Change Type).
        PowerBase.Application.Fields.TypeConversion.ReportDefinitionTypeSanitizer.Apply(definition, allFields);

        // The report's own formulas become virtual fields (see ReportFormulaFields), visible to every viewer.
        var reportFormulaFields = ReportFormulaFields.Build(definition.ReportFormulas, table.Id);
        if (reportFormulaFields.Count > 0)
        {
            allFields = [.. allFields, .. reportFormulaFields];
            access = ReportFormulaFields.WithVisible(access, reportFormulaFields);
        }

        // A saved empty group (left behind after removing the last Static Filter) is "no filter", same as null.
        var filterTree = FilterGroup.NullIfEmpty(definition.FilterTree);
        if (filterTree == null && definition.Filters.Count > 0)
        {
            filterTree = new FilterGroup
            {
                Logic = "and",
                Nodes = definition.Filters.Select(f => new FilterNode
                {
                    Condition = new FilterCondition { FieldId = f.FieldId, Operator = f.Operator, Value = f.Value }
                }).ToList()
            };
        }

        // The same resolution a report run applies to the saved tree (RunReportQueryHandler.BuildFilterTreeAsync), so the file holds
        // exactly the rows the report shows: "is the current user" and picked User values become the stored user ids, and relative dates
        // ("today", "past 7 days", "during this month") become real dates / instants in the app's time zone, freshly now.
        if (filterTree != null)
        {
            var fieldsByFid = allFields.Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
            filterTree = await RunReport.RunReportQueryHandler.ResolveUserFieldValuesAsync(filterTree, fieldsByFid, _queryContext.UserId,
                new Dictionary<Guid, long>(), _userRepo, ct, _appUserRepo, table.AppId, _queryContext.UserEmail, _queryContext.UserName);
            var appZone = _appRepo is null
                ? TimeZoneInfo.Utc
                : AppTimeZone.ResolveOrUtc((await _appRepo.GetByIdAsync(table.AppId, ct)).TimeZoneId);
            filterTree = RunReport.RunReportQueryHandler.ResolveDateValueModeConditions(filterTree, appZone, fieldsByFid);
        }

        // Caller's extra "fieldId:value" filters (e.g. an embedded child grid's parent scope),
        // ANDed on with the same merge the run endpoint uses for its dynamicFilters.
        filterTree = RunReport.RunReportQueryHandler.MergeRuntimeFilters(filterTree, allFields, query.RuntimeFilters);

        IReadOnlyList<SortSpec> sortFields = definition.SortFields.Count > 0
            ? definition.SortFields
            : (definition.SortFieldId.HasValue
                ? [new SortSpec { FieldId = definition.SortFieldId.Value, Desc = definition.SortDesc }]
                : []);

        if (report.ReportType != "Summary" && definition.GroupByFieldId.HasValue)
        {
            var gfId = definition.GroupByFieldId.Value;
            var list = sortFields.ToList();
            if (list.Count == 0 || list[0].FieldId != gfId)
            {
                var without = list.Where(s => s.FieldId != gfId).ToList();
                sortFields = new[] { new SortSpec { FieldId = gfId, Desc = definition.GroupByDescending } }
                    .Concat(without)
                    .ToArray();
            }
        }

        var safeName = string.Concat(report.Name.Split(Path.GetInvalidFileNameChars()));

        if (report.ReportType is "Summary" or "Chart")
            return await ExportSummaryAsync(table, allFields, access, definition, safeName, query.Format, filterTree, ct);

        return await ExportTableAsync(table, allFields, access, definition, safeName, query.Format, filterTree, sortFields, ct);
    }

    private async Task<ExportResult> ExportTableAsync(
        AppTable table,
        IReadOnlyList<AppField> allFields,
        TableAccessContext access,
        ReportDefinition definition,
        string safeName,
        string format,
        FilterGroup? filterTree,
        IReadOnlyList<SortSpec> sortFields,
        CancellationToken ct)
    {
        var visibleFieldIds = access.VisibleFields.Where(f => f.Fid.HasValue).Select(f => (long)f.Fid!.Value).ToHashSet();
        IReadOnlyList<AppField> selectedFields;
        if (definition.Columns.Count > 0)
        {
            var fieldMap = allFields
                .Where(f => f.Fid.HasValue)
                .GroupBy(f => (long)f.Fid!.Value)
                .ToDictionary(g => g.Key, g => g.First());
            selectedFields = definition.Columns
                .Where(id => fieldMap.ContainsKey(id) && visibleFieldIds.Contains(id))
                .Select(id => fieldMap[id])
                .ToList();
        }
        else
        {
            selectedFields = allFields.Where(f => f.Fid.HasValue && f.IsReportable && visibleFieldIds.Contains((long)f.Fid!.Value)).ToList();
        }

        // Merge role record filter into the report's filter tree
        if (access.ViewFilter != null)
        {
            filterTree = filterTree == null
                ? access.ViewFilter
                : new FilterGroup
                {
                    Logic = "and",
                    Nodes = [new FilterNode { Group = filterTree }, new FilterNode { Group = access.ViewFilter }]
                };
        }



        // Formula fields have no physical column — strip them from the SQL filter/sort and
        // apply them in-memory after projection (same approach as RunReportQueryHandler).
        var formulaFids = allFields
            .Where(f => (f.Fid.HasValue && FormulaTypeMap.IsComputedField(f.TypeCode, f.Settings)) || 
                        (f.IsEncrypted && f.Fid.HasValue))
            .Select(f => (long)f.Fid!.Value)
            .ToHashSet();

        // A Ready stored Lookup / Summary (c_{fid}) is ordered and filtered in SQL like a stored field (design 7).
        var ready = _materialized is null ? new HashSet<long>() : await _materialized.ReadyFieldIdsAsync(ct);
        formulaFids.ExceptWith(Compute.MaterializedReadFields.ReadyFids(allFields, ready));
        // A Number formula SQL computes exactly is filtered and sorted in SQL through its expression too (as in RunReport). The
        // translation reads only Number / Currency / Percent / Rating columns, which are never encrypted, so the app's encryption
        // flag does not change what translates.
        var sqlFormulas = SqlFormulaFields.Build(allFields, isAppEncrypted: false, ready);
        formulaFids.ExceptWith(SqlFormulaFields.Fids(sqlFormulas));
        var sqlFields = SqlFormulaFields.Substitute(Compute.MaterializedReadFields.Substitute(allFields, ready), sqlFormulas);

        var (physicalFilterTree, formulaConditions) = FormulaFilterSorter.SplitFilterTree(filterTree, formulaFids);
        var hasFormulaSorts = sortFields.Any(s => formulaFids.Contains(s.FieldId));
        IReadOnlyList<SortSpec> sqlSorts = hasFormulaSorts ? [] : sortFields;

        // The file holds the selected columns only, so every record read needs just those, what the filter and sort read, and what their
        // formulas read in turn — not every column, lookup, summary and formula of the table (the queries of 250 lookups per page the
        // file never shows are then not run at all). A report with no columns set shows every reportable field and narrows nothing.
        // Null when a formula's reads can't be listed up front: every field is read and worked out, as before.
        var sortIds = sortFields.Select(s => s.FieldId).ToHashSet();
        var exportUsed = ReportFieldPruning.UsedFids(allFields,
            selectedFields.Concat(allFields.Where(f => f.Fid.HasValue && (sortIds.Contains(f.Fid.Value) || sortIds.Contains(f.Id)))),
            null, [], filterTree, _formulaProjector);
        var readFields = exportUsed is null
            ? sqlFields
            : SqlFormulaFields.Substitute(Compute.MaterializedReadFields.Substitute(ReportFieldPruning.FieldsToRead(allFields, exportUsed), ready), sqlFormulas);
        var projectFields = ReportFieldPruning.FieldsToProject(allFields, exportUsed);
        var formulaFields = ReportFieldPruning.FieldsForFormulas(allFields, exportUsed);

        List<(IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed)> pairs;
        if (formulaConditions == null && !hasFormulaSorts)
        {
            // Everything is plain SQL: page through every match in the report's order — no 50,000 cap. Record ID# breaks ties so a
            // page boundary never repeats or skips a row; each page is projected on its own.
            pairs = [];
            var pagedSorts = WithIdTiebreak(sqlSorts);
            var pagedFields = WithRecordIdField(readFields);
            for (var page = 1; ; page++)
            {
                var rows = await _recordRepo.ListAsync(table, pagedFields, page, SqlExportPageSize, physicalFilterTree, pagedSorts,
                    restrictToCreatedBy: access.RestrictToCreatedBy, ct: ct);
                if (rows.Count == 0) break;
                var relational = Relationships.ReferenceOriginalFallback.Apply(allFields, rows,
                    await _relationalProjector.ProjectAsync(table, projectFields, rows, ct));
                var computedPage = _formulaProjector.Project(formulaFields, rows, relational, table);
                pairs.AddRange(rows.Zip(computedPage, (r, c) => (Row: r, Computed: c)));
                if (rows.Count < SqlExportPageSize) break;
            }
        }
        else
        {
            // A calculated filter or sort SQL can't evaluate: every physically matching row is streamed in Id batches, projected
            // and filtered batch by batch (no row limit — the file holds every match), then put in the report's order.
            pairs = [];
            // About to stream every match of the table: the guard says whether it is too big for an interactive request.
            if (_queryGuard is not null) await _queryGuard.EnsureMayStreamAsync(table, QueryGuardEntry.Export, ct: ct);
            await foreach (var matches in MatchStream.MatchesAsync(_recordRepo, _relationalProjector, _formulaProjector, table, allFields,
                               readFields, projectFields, formulaFields, physicalFilterTree, formulaConditions, access.RestrictToCreatedBy, ct))
                pairs.AddRange(matches);
            if (sortFields.Count > 0)
                pairs = FormulaFilterSorter.ApplySort(pairs, sortFields, allFields);
        }

        var userNames = await RunReport.RunReportQueryHandler.ResolveUserNamesAsync(pairs.Select(p => p.Row), allFields, _userRepo, ct, pairs.Select(p => p.Computed));
        var items = pairs.Select(p => RecordResult.FromRow(p.Row, selectedFields, userNames, p.Computed, tableFields: allFields)).ToList();

        var columns = selectedFields.Select(f => new ColumnInfo((f.Fid ?? f.Id).ToString(), string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label, f.TypeCode, f.Settings)).ToList();
        return BuildExport(columns, items.Select(r => r.Fields).ToList(), safeName, format, await ExportDisplayAsync(table.AppId, ct));
    }

    /// <summary>The sorts with Record ID# (Fid 3) appended when it isn't already a sort key: a total order, so OFFSET pages are stable.</summary>
    public static IReadOnlyList<SortSpec> WithIdTiebreak(IReadOnlyList<SortSpec> sorts) =>
        sorts.Any(s => s.FieldId == 3) ? sorts : [.. sorts, new SortSpec { FieldId = 3, Desc = false }];

    /// <summary>Makes sure the field list resolves Fid 3 to the Id column (the repository's ORDER BY looks sort keys up by Fid).</summary>
    public static IReadOnlyList<AppField> WithRecordIdField(IReadOnlyList<AppField> fields) =>
        fields.Any(f => f.Fid == 3)
            ? fields
            : [.. fields, new AppField { Id = -3, Fid = 3, TypeCode = "Number", IsSystem = true, PhysicalColumnName = "Id", Name = "Record ID#" }];

    private async Task<ExportResult> ExportSummaryAsync(
        AppTable table,
        IReadOnlyList<AppField> allFields,
        TableAccessContext access,
        ReportDefinition definition,
        string safeName,
        string format,
        FilterGroup? filterTree,
        CancellationToken ct)
    {
        var visibleFieldIds = access.VisibleFields.Where(f => f.Fid.HasValue).Select(f => (long)f.Fid!.Value).ToHashSet();
        var fieldMap = allFields
            .Where(f => f.Fid.HasValue)
            .GroupBy(f => (long)f.Fid!.Value)
            .ToDictionary(g => g.Key, g => g.First());
        var rowGroupSpecs = RunReport.RunReportQueryHandler.ResolveRowGroupLevels(definition, fieldMap, visibleFieldIds);
        if (rowGroupSpecs is null)
            return BuildExport([], [], safeName, format);

        var visibleAggregations = definition.Aggregations
            .Where(a => visibleFieldIds.Contains(a.FieldId))
            .ToList();

        AppField? seriesField = null;
        if (definition.Chart?.SeriesFieldId is { } seriesFieldId
            && fieldMap.TryGetValue(seriesFieldId, out var resolvedSeriesField)
            && visibleFieldIds.Contains(seriesFieldId))
        {
            seriesField = resolvedSeriesField;
        }

        // Summary formulas (see RunSummaryAsync): their variables' aggregates join the grouped query, the formulas are calculated per row after.
        var summaryFormulaPlan = SummaryFormulaEvaluator.CreatePlan(definition, allFields, table.Id, visibleFieldIds, visibleAggregations);
        List<SummaryAggregation> queryAggregations = [.. visibleAggregations, .. summaryFormulaPlan.ExtraAggregations];
        var displayAggregations = definition.Aggregations
            .Where(a => visibleFieldIds.Contains(a.FieldId) || summaryFormulaPlan.Has(a.FieldId))
            .ToList();

        var summarySort = RunReport.RunReportQueryHandler.ResolveSummarySort(definition, rowGroupSpecs, queryAggregations);
        var seriesMode = definition.Chart?.SeriesMode ?? "EqualValues";

        // The exported summary honours the report's own saved filter (as the on-screen report and the Table
        // export do) AND the role's record filter — it used to apply only the latter.
        var summaryFilterTree = filterTree;
        if (access.ViewFilter != null)
        {
            summaryFilterTree = filterTree == null
                ? access.ViewFilter
                : new FilterGroup
                {
                    Logic = "and",
                    Nodes = [new FilterNode { Group = filterTree }, new FilterNode { Group = access.ViewFilter }]
                };
        }

        // Formula/Lookup/Summary fields have no column to group or aggregate in SQL — summarize those in memory
        // (see RunReportQueryHandler.RunSummaryAsync).
        // Ready stored Lookup / Summary / Formula fields are grouped and aggregated in SQL through c_ (see RunReportQueryHandler).
        var ready = _materialized is null ? new HashSet<long>() : await _materialized.ReadyFieldIdsAsync(ct);
        var sql = Compute.SummarySqlFields.For(ready, allFields, rowGroupSpecs, seriesField);
        var summaryZone = (await ExportDisplayAsync(table.AppId, ct))?.Zone;
        var rows = InMemorySummarizer.IsRequired(sql.RowGroups, queryAggregations, sql.Series, sql.Fields, summaryFilterTree)
            ? await InMemorySummarizer.SummarizeAsync(
                _recordRepo, _relationalProjector, _formulaProjector,
                table, rowGroupSpecs, queryAggregations, allFields,
                summaryFilterTree, access.RestrictToCreatedBy, seriesField, seriesMode, summarySort, ct,
                new InMemorySummarizer.SummaryRunSettings(_logger, _summaryWorkers, _summaryOptions, Kind: "export", Monitor: _summaryMonitor, TenantId: _queryContext.TenantId),
                summaryZone)
            : await _recordRepo.SummarizeAsync(
                table, sql.RowGroups, queryAggregations, sql.Fields,
                filterTree: summaryFilterTree, restrictToCreatedBy: access.RestrictToCreatedBy,
                seriesField: sql.Series, seriesMode: seriesMode, sort: summarySort, ct: ct);
        rows = SummaryFormulaEvaluator.Apply(rows, summaryFormulaPlan, summaryZone);
        if (definition.SummarySortFields.Any(f => f.AggregationFieldId is { } id && SummaryFormulaFields.IsSummaryFormulaFid(id)))
            rows = SummaryFormulaEvaluator.Sort(rows, definition.SummarySortFields, rowGroupSpecs.Count, fieldMap);

        // Build alias→unique-key map and percent set (same logic as RunSummaryAsync — see its
        // comment: a user can aggregate the SAME field with several different functions, e.g.
        // Sum and Avg of Amount, so keying by FieldId alone collapses those columns together).
        var aggAliasToKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var percentAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columnTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < displayAggregations.Count; i++)
        {
            var agg = displayAggregations[i];
            if (summaryFormulaPlan.Has(agg.FieldId))
            {
                aggAliasToKey[SummaryFormulaFields.RowKey(agg.FieldId)] = $"agg{i}_{agg.FieldId}";
                continue;
            }
            if (!fieldMap.TryGetValue(agg.FieldId, out var aggField)) continue;
            var alias = $"{agg.Function}_{aggField.Name.Replace(" ", "_")}";
            aggAliasToKey[alias] = $"agg{i}_{agg.FieldId}";
            if (agg.DisplayAs == "PercentOfColumnTotal")
            {
                percentAliases.Add(alias);
                columnTotals[alias] = rows.Sum(row =>
                    row.TryGetValue(alias, out var v) ? Convert.ToDouble(v ?? 0) : 0.0);
            }
        }

        // Same bare-fieldId-for-single-level convention as RunSummaryAsync — see its comment.
        var rowGroupKeys = rowGroupSpecs.Count == 1
            ? [(rowGroupSpecs[0].Field.Fid ?? rowGroupSpecs[0].Field.Id).ToString()]
            : rowGroupSpecs.Select((g, i) => $"row{i}_{g.Field.Fid ?? g.Field.Id}").ToList();
        var seriesKey = seriesField is not null ? (seriesField.Fid ?? seriesField.Id).ToString() : null;
        var columns = new List<ColumnInfo>();
        for (var i = 0; i < rowGroupSpecs.Count; i++)
        {
            var f = rowGroupSpecs[i].Field;
            columns.Add(new ColumnInfo(rowGroupKeys[i], string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label));
        }
        columns.Add(new ColumnInfo("0", "Count"));
        if (seriesKey is not null)
        {
            columns.Add(new ColumnInfo(seriesKey, string.IsNullOrWhiteSpace(seriesField!.Label) ? seriesField.Name : seriesField.Label));
        }
        for (var i = 0; i < displayAggregations.Count; i++)
        {
            var agg = displayAggregations[i];
            if (summaryFormulaPlan.Find(agg.FieldId) is { } summaryFormula)
            {
                columns.Add(new ColumnInfo($"agg{i}_{agg.FieldId}", summaryFormula.Name));
                continue;
            }
            if (fieldMap.TryGetValue(agg.FieldId, out var aggField))
            {
                var fieldName = string.IsNullOrWhiteSpace(aggField.Label) ? aggField.Name : aggField.Label;
                var label = agg.DisplayAs == "PercentOfColumnTotal"
                    ? $"{agg.Function} of {fieldName} (%)"
                    : $"{agg.Function} of {fieldName}";
                columns.Add(new ColumnInfo($"agg{i}_{agg.FieldId}", label));
            }
        }

        var dataRows = rows.Select(row =>
        {
            var fields = new Dictionary<string, object?>();
            for (var i = 0; i < rowGroupSpecs.Count; i++)
                fields[rowGroupKeys[i]] = row.TryGetValue($"GroupValue{i}", out var gv) ? gv : null;
            fields["0"] = row.TryGetValue("Count", out var cnt) ? cnt : null;
            if (seriesKey is not null)
                fields[seriesKey] = row.TryGetValue("SeriesValue", out var sv) ? sv : null;
            foreach (var (alias, key) in aggAliasToKey)
            {
                if (!row.TryGetValue(alias, out var val)) continue;
                if (percentAliases.Contains(alias) && columnTotals.TryGetValue(alias, out var total) && total != 0)
                    fields[key] = Math.Round(Convert.ToDouble(val ?? 0) / total * 100, 2);
                else
                    fields[key] = val;
            }
            return fields;
        }).ToList();

        return BuildExport(columns, dataRows, safeName, format, await ExportDisplayAsync(table.AppId, ct));
    }

    /// <summary>How the file shows a value: a Date &amp; Time is an instant, written as the wall clock of the app's zone in the app's date
    /// format (what the grid shows); a Date and a Time of Day are written as they are.</summary>
    private sealed record ExportDisplay(TimeZoneInfo Zone, AppFormattingSettings Formatting);

    private async Task<ExportDisplay?> ExportDisplayAsync(long appId, CancellationToken ct)
    {
        if (_appRepo is null) return null;
        var app = await _appRepo.GetByIdAsync(appId, ct);
        return new ExportDisplay(AppTimeZone.ResolveOrUtc(app.TimeZoneId), DisplayValueFormatter.ParseAppFormatting(app.Formatting));
    }

    private static ExportResult BuildExport(
        List<ColumnInfo> columns,
        List<Dictionary<string, object?>> rows,
        string safeName,
        string format,
        ExportDisplay? display = null)
    {
        return format == "xlsx"
            ? BuildXlsx(columns, rows, safeName, display)
            : BuildCsv(columns, rows, safeName, display);
    }

    private static ExportResult BuildCsv(
        List<ColumnInfo> columns,
        List<Dictionary<string, object?>> rows,
        string safeName,
        ExportDisplay? display)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", columns.Select(c => EscapeCsvField(c.Name))));
        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(",", columns.Select(c =>
                EscapeCsvField(FormatFieldValue(row.TryGetValue(c.Key, out var v) ? v : null, c, display)))));
        }
        return new ExportResult
        {
            Content = Encoding.UTF8.GetBytes(sb.ToString()),
            ContentType = "text/csv",
            FileName = $"{safeName}.csv",
        };
    }

    private static ExportResult BuildXlsx(
        List<ColumnInfo> columns,
        List<Dictionary<string, object?>> rows,
        string safeName,
        ExportDisplay? display)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Report");

        for (var ci = 0; ci < columns.Count; ci++)
        {
            var cell = ws.Cell(1, ci + 1);
            cell.Value = columns[ci].Name;
            cell.Style.Font.Bold = true;
        }

        for (var ri = 0; ri < rows.Count; ri++)
        {
            for (var ci = 0; ci < columns.Count; ci++)
            {
                var raw = rows[ri].TryGetValue(columns[ci].Key, out var v) ? v : null;
                var formatted = FormatFieldValue(raw, columns[ci], display);
                ws.Cell(ri + 2, ci + 1).Value = formatted is null ? XLCellValue.FromObject(string.Empty) : XLCellValue.FromObject(formatted);
            }
        }

        ws.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return new ExportResult
        {
            Content = ms.ToArray(),
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            FileName = $"{safeName}.xlsx",
        };
    }

    private static string EscapeCsvField(string? value)
    {
        if (value is null) return string.Empty;
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }

    private static string? FormatFieldValue(object? value, ColumnInfo column, ExportDisplay? display)
    {
        var typeCode = column.TypeCode;
        if (value is null) return null;

        if (display is not null && typeCode is "DateTime" or "Formula_DateTime")
            return DisplayValueFormatter.Format(value, "DateTime", column.Settings, display.Formatting, zone: display.Zone);

        if (typeCode is "DateRange" or "NumericRange")
        {
            string? start = null, end = null;
            if (value is System.Collections.IDictionary dict)
            {
                start = dict["start"]?.ToString();
                end   = dict["end"]?.ToString();
            }
            else if (value is string s)
            {
                try
                {
                    var je = JsonSerializer.Deserialize<JsonElement>(s);
                    start = je.TryGetProperty("start", out var sv) ? sv.GetString() : null;
                    end   = je.TryGetProperty("end",   out var ev) ? ev.GetString() : null;
                }
                catch { }
            }
            if (string.IsNullOrEmpty(start) && string.IsNullOrEmpty(end)) return null;
            // Strip time component from date strings
            if (typeCode == "DateRange")
            {
                start = start?.Split('T')[0];
                end   = end?.Split('T')[0];
            }
            return $"{start ?? "…"} – {end ?? "…"}";
        }

        // Multi-value fields (MultiUser, Formula_ListUser, Formula_MultiSelect) arrive as a list of items.
        if (value is System.Collections.IEnumerable items and not string)
            return string.Join(", ", items.Cast<object?>().Select(i => i?.ToString()));

        return value.ToString();
    }

    private record ColumnInfo(string Key, string Name, string TypeCode = "", string? Settings = null);
}
