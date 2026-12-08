using System.Text.RegularExpressions;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.API.QuickbaseApi.V1.Models;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.GetReport;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.API.QuickbaseApi.V1.Services;

/// <summary>Quickbase getReport / runReport on top of our existing report handlers (called, never modified).</summary>
public sealed class QbReportService
{
    /// <summary>Our run handler pages by at most 200 rows; larger Quickbase "top" values are served by several calls.</summary>
    public const int HANDLER_PAGE_SIZE = 200;
    /// <summary>Rows returned when the caller sends no "top" (Quickbase: "intelligent pagination").</summary>
    public const int DEFAULT_TOP = 1000;
    /// <summary>Hard ceiling per request so a response stays well under the 10 MB PowerFlows limit.</summary>
    public const int MAX_TOP = 10000;

    private readonly IReportRepository _reports;
    private readonly IAppTableRepository _tables;
    private readonly IAppFieldRepository _fields;
    private readonly IUserRepository _users;
    private readonly IAppAccessService _access;
    private readonly GetReportQueryHandler _getReport;
    private readonly RunReportQueryHandler _runReport;
    private readonly QbUserValueResolver _userValues;
    private readonly IAppRepository _apps;
    private readonly QbReferenceTypes _referenceTypes;

    private readonly IServiceProvider? _services;
    public QbReportService(IReportRepository reports, IAppTableRepository tables, IAppFieldRepository fields, IUserRepository users,
        IAppAccessService access, GetReportQueryHandler getReport, RunReportQueryHandler runReport, QbUserValueResolver userValues, IAppRepository apps, QbReferenceTypes referenceTypes, IServiceProvider? services = null)
    {
        _services = services;
        _referenceTypes = referenceTypes;
        _apps = apps;
        _userValues = userValues;
        _reports = reports;
        _tables = tables;
        _fields = fields;
        _users = users;
        _access = access;
        _getReport = getReport;
        _runReport = runReport;
    }

    private async Task<(Report Report, AppTable Table)> LoadAsync(Guid reportId, Guid tableId, string permission, CancellationToken ct)
    {
        if (permission == PermissionCodes.ReportsRead)
            await _access.RequirePermissionByReportPublicIdAsync(reportId, permission, ct);
        else
            await _access.RequireMembershipByReportPublicIdAsync(reportId, ct);
        var report = await _reports.GetVisibleReportAsync(reportId, ct)
            ?? throw QbApiException.NotFound($"Report with Id \"{reportId}\" not found.");
        var table = await _tables.GetByIdAsync(report.AppTableId, ct);
        if (table.PublicId != tableId)
            throw QbApiException.NotFound($"Report with Id \"{reportId}\" not found.");
        return (report, table);
    }

    /// <summary>
    /// getTableReports: every report of the table the caller can see, oldest first (Quickbase lists by report id), each
    /// in the getReport shape. The table's hidden "Default Report Settings" record is not a report and is left out.
    /// </summary>
    public async Task<IReadOnlyList<QbReportResponse>> GetTableReportsAsync(Guid tableId, CancellationToken ct)
    {
        var settings = await _reports.GetDefaultSettingsRecordAsync(tableId, ct);
        var list = new List<QbReportResponse>();
        foreach (var r in (await _reports.ListByTableAsync(tableId, ct)).OrderBy(r => r.Id))
        {
            if (settings is not null && r.Id == settings.Id) continue;
            try { list.Add(await GetReportAsync(r.PublicId, tableId, ct)); }
            catch (QbApiException e) when (e.StatusCode is 403 or 404) { } // not visible to this caller
        }
        return list;
    }

    /// <summary>
    /// Quickbase writes the unfiltered List All / List Changes of a table made today as <c>{0.CT.''}</c> (live realm 2026-12-04:
    /// every new table); tables from older Quickbase apps show "". A table of ours imported from Quickbase (it keeps its Quickbase
    /// table id) keeps "".
    /// </summary>
    public static string DefaultFilter(string filter, string? reportName, AppTable table) =>
        filter.Length == 0 && string.IsNullOrWhiteSpace(table.QBTableID)
            && reportName?.Trim() is { } n && (n.Equals("List All", StringComparison.OrdinalIgnoreCase) || n.Equals("List Changes", StringComparison.OrdinalIgnoreCase))
            ? "{0.CT.''}" : filter;

    private readonly Dictionary<long, IReadOnlyList<Domain.Entities.AppField>> _fieldsByTable = new();
    private readonly Dictionary<long, Dictionary<Guid, long>> _numbersByTable = new();

    public async Task<QbReportResponse> GetReportAsync(Guid reportId, Guid tableId, CancellationToken ct)
    {
        var (report, table) = await LoadAsync(reportId, tableId, PermissionCodes.ReportsRead, ct);
        var detail = await _getReport.HandleAsync(new GetReportQuery(reportId), ct);
        var def = detail.Definition;
        // Per-request caches (this service is scoped): API_DoQuery fmt=structured reads every report of the table, and each
        // read used to load the table's fields and all its reports again (154 reports → hundreds of round trips, 2026-12-08).
        if (!_fieldsByTable.TryGetValue(table.Id, out var fields))
            _fieldsByTable[table.Id] = fields = await _fields.ListByTableAsync(table.Id, ct);
        var byFid = fields.Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());

        string? ownerId = null;
        if (string.Equals(report.Visibility, "Personal", StringComparison.OrdinalIgnoreCase) && report.OwnerId > 0)
        {
            var ids = await _users.GetPublicIdsByIdsAsync(new[] { report.OwnerId }, ct);
            ownerId = ids.TryGetValue(report.OwnerId, out var g) ? QbIds.Format(g) : null;
        }

        var type = QbReportType(report.ReportType, def);
        // Quickbase report ids are the table's query numbers ("1" List All, "2" List Changes, then 5, 6, ...); every report id
        // input takes them too. A report without a number (the default-settings record) keeps its Guid.
        if (!_numbersByTable.TryGetValue(table.Id, out var numbers))
            _numbersByTable[table.Id] = numbers = Xml.QbXmlQueryActions.QueryNumbers(await _reports.ListByTableIncludingDeletedAsync(table.Id, ct));
        return new QbReportResponse
        {
            Id = numbers.TryGetValue(report.PublicId, out var number) ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : QbIds.Format(report.PublicId),
            Name = report.Name,
            Type = type,
            Description = report.Description ?? "",
            Incomplete = false,
            OwnerId = ownerId,
            Query = new QbReportQuery
            {
                TableId = QbIds.Format(table.PublicId),
                Filter = DefaultFilter(QbQuerySerializer.Serialize(def.FilterTree,
                    fid => byFid.TryGetValue(fid, out var f) && QbFieldPropertiesBuilder.TypeOf(f).FieldType is "date" or "timestamp",
                    QbTimeZone.ForApp(await _apps.GetByIdAsync(table.AppId, ct))) ?? "", report.Name, table),
                FormulaFields = def.ReportFormulas.Select(f => new QbFormulaField(
                    f.Id, f.Name, QbFieldTypeMap.Map(f.TypeCode).FieldType, QbFieldPropertiesBuilder.QbFormula(f.Expression) ?? "", null)).ToList(),
                Fields = type != "table" ? null
                    // "Default" columns: Quickbase answers an empty list (live realm, List All: "fields": []).
                    : def.Columns.ToList(),
                SortBy = type != "table" ? null : SortBy(report.ReportType, def),
                GroupBy = type == "chart" ? null : GroupBy(report.ReportType, def),
            },
            Properties = Properties(type, def, type == "table" ? SortBy(report.ReportType, def) : null),
            ReportCaching = new Dictionary<string, object?> { ["behavior"] = "table" },
            UsedLast = null,
            UsedCount = 0,
        };
    }

    public static string QbReportType(string reportType, ReportDefinition def) => reportType switch
    {
        "Table" => "table",
        "Summary" => "summary",
        "Chart" => "chart", // Quickbase report types: table, summary, chart, calendar, timeline, map, gedit
        var other => Kebab(other),
    };

    private static IReadOnlyList<QbSortBy> SortBy(string reportType, ReportDefinition def)
    {
        if (reportType == "Table" && def.TableSortGroup.Count > 0)
            return def.TableSortGroup.Select(l => new QbSortBy(l.FieldId, l.Desc ? "DESC" : "ASC")).ToList();
        if (def.SortFields.Count > 0)
            return def.SortFields.Select(s => new QbSortBy(s.FieldId, s.Desc ? "DESC" : "ASC")).ToList();
        if (def.SortFieldId is { } sid)
            return new[] { new QbSortBy(sid, def.SortDesc ? "DESC" : "ASC") };
        return Array.Empty<QbSortBy>();
    }

    private static IReadOnlyList<QbGroupBy> GroupBy(string reportType, ReportDefinition def)
    {
        if (reportType == "Table" && def.TableSortGroup.Any(l => l.IsGroup))
            return def.TableSortGroup.Where(l => l.IsGroup).Select(l => new QbGroupBy(l.FieldId, Grouping(l.GroupByMode))).ToList();
        if (def.RowGroupLevels.Count > 0)
            return def.RowGroupLevels.Select(l => new QbGroupBy(l.FieldId, Grouping(l.GroupByMode))).ToList();
        if (def.GroupByFieldId is { } gid)
            return new[] { new QbGroupBy(gid, Grouping(def.GroupByMode)) };
        return Array.Empty<QbGroupBy>();
    }

    /// <summary>Quickbase groupBy "grouping" values: equal-values, first-word, first-letter, day, week, month, quarter, year,
    /// decade, hour, minute, and numeric ranges written as the range size ("1", "10", "100", "1000", ...).</summary>
    public static string Grouping(string? mode) => mode switch
    {
        null or "" => "equal-values",
        var m when m.StartsWith("Increment", StringComparison.OrdinalIgnoreCase) => m["Increment".Length..],
        var m => Kebab(m),
    };

    /// <summary>A report whose first sort is Date Modified newest first is Quickbase's "only new or changed records" report
    /// (its List Changes); API_DoQuery treats it the same way (QbXmlQueryActions.Qyopts).</summary>
    public static bool OnlyNewOrChanged(IReadOnlyList<QbSortBy>? sort) =>
        sort is { Count: > 0 } && sort[0].FieldId == QbIds.DATE_MODIFIED_FID && sort[0].Order == "DESC";

    /// <summary>The first sort of a stored report definition (getAppTables default sort), or null.</summary>
    public static QbSortBy? FirstSort(Report report)
    {
        try
        {
            var def = System.Text.Json.JsonSerializer.Deserialize<ReportDefinition>(report.Definition) ?? new ReportDefinition();
            return SortBy(report.ReportType, def).FirstOrDefault();
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static IDictionary<string, object?> Properties(string type, ReportDefinition def, IReadOnlyList<QbSortBy>? sort = null)
    {
        if (type == "table")
            return new Dictionary<string, object?>
            {
                ["displayOnlyNewOrChangedRecords"] = OnlyNewOrChanged(sort),
                ["showRowNumbers"] = true,
            };
        if (type == "summary")
        {
            var summary = new Dictionary<string, object?>
            {
                ["summarize"] = def.Aggregations.Select(a => (object)(a.Function.Equals("Count", StringComparison.OrdinalIgnoreCase) && a.FieldId == 0
                    ? new Dictionary<string, object?> { ["type"] = "number-of-records", ["showAs"] = 0 }
                    : new Dictionary<string, object?> { ["type"] = "field-value", ["fieldId"] = a.FieldId, ["showAs"] = 0,
                        ["aggregation"] = QbFieldPropertiesBuilder.SummaryFunction(a.Function) })).ToList(),
                ["summaryVariables"] = def.SummaryVariables.Select(v => new Dictionary<string, object?>
                    { ["fieldId"] = v.FieldId, ["label"] = v.Name, ["aggregation"] = QbFieldPropertiesBuilder.SummaryFunction(v.Function) }).ToList(),
                ["summaryFormulas"] = def.SummaryFormulas.Select(f => new Dictionary<string, object?>
                    { ["id"] = f.Id, ["label"] = f.Name, ["fieldType"] = QbFieldTypeMap.Map(f.TypeCode).FieldType, ["formula"] = QbFieldPropertiesBuilder.QbFormula(f.Expression) }).ToList(),

            };
            // Quickbase lists the summary sort only when the report has one; crosstabs only when one is set (we have none).
            if (def.SummarySortFields.Count > 0)
                summary["sortBy"] = def.SummarySortFields.Select(s => new Dictionary<string, object?>
                {
                    ["order"] = s.Desc ? "DESC" : "ASC",
                    ["summarizationElementIndex"] = s.LevelIndex,
                    ["by"] = s.Target.Equals("RowLevel", StringComparison.OrdinalIgnoreCase) ? "groups" : "summarization",
                }).ToList();
            return summary;
        }
        if (type == "chart") return ChartProperties(def);
        return new Dictionary<string, object?>();
    }

    /// <summary>Chart report properties in Quickbase's shape: chartType, categories, dataLabel, dataSources, sortBy.</summary>
    private static IDictionary<string, object?> ChartProperties(ReportDefinition def)
    {
        var category = def.RowGroupLevels.Count > 0 ? def.RowGroupLevels[0].FieldId : def.GroupByFieldId;
        var mode = def.RowGroupLevels.Count > 0 ? def.RowGroupLevels[0].GroupByMode : def.GroupByMode;
        var p = new Dictionary<string, object?>
        {
            ["chartType"] = Kebab(def.Chart?.ChartType ?? "bar"),
            ["dataLabel"] = "",
            ["dataSources"] = def.Aggregations.Select(a => (object)(a.FieldId == 0 && a.Function.Equals("Count", StringComparison.OrdinalIgnoreCase)
                ? new Dictionary<string, object?> { ["type"] = "number-of-records" }
                : new Dictionary<string, object?> { ["aggregation"] = QbFieldPropertiesBuilder.SummaryFunction(a.Function), ["fieldId"] = a.FieldId, ["type"] = "field-value" })).ToList(),
            ["sortBy"] = new List<object> { new Dictionary<string, object?> {
                ["by"] = (def.Chart?.SortBy ?? "Labels").Equals("Values", StringComparison.OrdinalIgnoreCase) ? "values" : "categories",
                ["order"] = (def.Chart?.SortDirection ?? "Asc").Equals("Desc", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC" } },
        };
        if (category is { } cat)
            p["categories"] = new Dictionary<string, object?> { ["fieldId"] = cat, ["grouping"] = Grouping(mode), ["label"] = def.Chart?.AxisLabelX ?? "" };
        return p;
    }

    /// <summary>runReport. Quickbase skip/top are mapped onto our page-based handler.</summary>
    public async Task<QbRunReportResponse> RunReportAsync(Guid reportId, Guid tableId, int? skip, int? top, CancellationToken ct)
    {
        var (report, table) = await LoadAsync(reportId, tableId, "member", ct);
        var start = skip ?? 0;
        var take = Math.Min(top ?? DEFAULT_TOP, MAX_TOP);

        // A plain table report runs as the same query API_DoQuery qid= runs (filter, columns, sort), so its rows come back in
        // Quickbase's order: choice lists, blank numbers / boxes, ties by the table's default sort then Record ID#.
        if (report.ReportType == "Table" && _services?.GetService(typeof(QbRecordService)) is QbRecordService records)
        {
            var shape = await GetReportAsync(reportId, tableId, ct);
            if (shape.Query.FormulaFields.Count == 0 && shape.Query.GroupBy is not { Count: > 0 })
            {
                var request = new QbQueryRequest
                {
                    From = QbIds.Format(tableId),
                    Select = (shape.Query.Fields ?? Array.Empty<long>()).Select(f => System.Text.Json.JsonSerializer.SerializeToElement(f)).ToList(),
                    Where = string.IsNullOrWhiteSpace(shape.Query.Filter) ? null : shape.Query.Filter,
                    SortBy = shape.Query.SortBy is { Count: > 0 } sb
                        ? System.Text.Json.JsonSerializer.SerializeToElement(sb.Select(s => new { fieldId = s.FieldId, order = s.Order }))
                        : System.Text.Json.JsonSerializer.SerializeToElement(false),
                    Options = new QbQueryOptions { Skip = start, Top = take },
                };
                var run = await records.QueryAsync(request, ct);
                return new QbRunReportResponse
                {
                    Data = run.Data,
                    Fields = run.Fields,
                    Metadata = new QbRunMetadata
                    {
                        TotalRecords = run.Metadata.TotalRecords, NumRecords = run.Metadata.NumRecords, NumFields = run.Metadata.NumFields,
                        Skip = start, Top = top,
                    },
                };
            }
        }

        var fields = await _fields.ListByTableAsync(table.Id, ct);
        var byFid = fields.Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());

        var page = start / HANDLER_PAGE_SIZE + 1;
        var offset = start % HANDLER_PAGE_SIZE;
        PagedReportRunResult? first = null;
        var rows = new List<Application.Records.RecordResult>();
        while (rows.Count < take)
        {
            var result = await _runReport.HandleAsync(new RunReportQuery(reportId, page, HANDLER_PAGE_SIZE), ct);
            first ??= result;
            var items = result.Items.Skip(offset).ToList();
            offset = 0;
            rows.AddRange(items.Take(take - rows.Count));
            if (result.Items.Count < HANDLER_PAGE_SIZE || page * HANDLER_PAGE_SIZE >= result.TotalCount) break;
            page++;
        }
        first ??= await _runReport.HandleAsync(new RunReportQuery(reportId, 1, 1), ct);

        var isTable = report.ReportType == "Table";
        var columns = first.Columns;
        if (isTable && (await _getReport.HandleAsync(new GetReportQuery(reportId), ct)).Definition.Columns.Count == 0)
        {
            // A report on the table's default columns shows the fields that appear by default — not the built-in fields 1-5 —
            // in field id order (live realm: List All).
            columns = columns.Where(c => byFid.TryGetValue(c.FieldId, out var f) && QbFieldShape.AppearsByDefault(f))
                .OrderBy(c => c.FieldId).ToList();
        }
        if (!isTable)
        {
            // The automatic record-count column is only shown when the report asks for it (as in Quickbase).
            var definition = (await _getReport.HandleAsync(new GetReportQuery(reportId), ct)).Definition;
            var wantsCount = definition.Aggregations.Any(a => a.FieldId == 0 && a.Function.Equals("Count", StringComparison.OrdinalIgnoreCase));
            columns = columns.Where(c => c.FieldId != 0 || wantsCount).ToList();
        }
        var refTypes = await _referenceTypes.ForAsync(fields, ct);
        var qbFields = columns.Select((c, i) =>
        {
            if (!isTable) return SummaryField(c.Name, i, c.FieldId);
            var type = byFid.TryGetValue(c.FieldId, out var f) ? QbFieldPropertiesBuilder.TypeOf(f, refTypes).FieldType : SummaryColumnType(c.TypeCode);
            return new QbReportField(c.FieldId, c.Name, type, null);
        }).ToList();

        // Full user objects (email / id / name) for stored user columns — the run handler only gives display names.
        var userFields = isTable
            ? columns.Select(c => byFid.TryGetValue(c.FieldId, out var f) ? f : null)
                .Where(f => f is not null && QbUserValueResolver.IsStoredUserField(f)).Select(f => f!).DistinctBy(f => f.Id).ToList()
            : new List<AppField>();
        var users = await _userValues.ResolveAsync(table, userFields, rows.Select(r => r.Id).ToList(), ct);
        var userFids = userFields.Select(f => (long)f.Fid!.Value).ToHashSet();

        var uniqueFieldIds = columns.GroupBy(c => c.FieldId).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet();
        var data = rows.Select(r =>
        {
            IDictionary<string, QbCell> cells = new Dictionary<string, QbCell>();
            users.TryGetValue(r.Id, out var rowUsers);
            for (var i = 0; i < columns.Count; i++)
            {
                var col = columns[i];
                // Quickbase keys each cell by the column's field id (= fields[].id). A summary can show the same field twice
                // (e.g. Sum and Average of one field); only then is our unique column key used for the second column.
                var key = isTable ? col.FieldId.ToString() : qbFields[i].Id.ToString();
                if (isTable && userFids.Contains(col.FieldId) && rowUsers is not null && rowUsers.TryGetValue(col.FieldId, out var user))
                {
                    cells[key] = new QbCell(user);
                    continue;
                }
                r.Fields.TryGetValue(col.Key, out var raw);
                // Quickbase's Date Modified is never empty: a record never edited was last modified when it was created.
                if (raw is null && isTable && col.FieldId == QbIds.DATE_MODIFIED_FID) raw = r.CreatedOn;
                cells[key] = new QbCell(isTable ? QbValueFormatter.Format(raw, qbFields[i].Type, $"/files/{tableId}/{r.Id}/{col.FieldId}")
                    : qbFields[i].Type == "numeric" ? QbValueFormatter.Format(raw, "numeric") : GroupText(raw));
            }
            return cells;
        }).ToList();
        if (isTable)
            await _userValues.EnrichNamedUsersAsync(await _apps.GetPublicIdByIdAsync(table.AppId, ct), data,
                QbRecordService.NamedUserKeys(columns.Select(c => c.FieldId).Distinct(), byFid, refTypes), ct);

        return new QbRunReportResponse
        {
            Data = data,
            Fields = qbFields,
            Metadata = new QbRunMetadata
            {
                TotalRecords = first.TotalCount,
                NumRecords = data.Count,
                NumFields = qbFields.Count,
                Skip = start,
                Top = top,
            },
        };
    }

    private static string SummaryColumnType(string? typeCode) => QbFieldTypeMap.Map(typeCode).FieldType;

    private static readonly System.Text.RegularExpressions.Regex AGG_LABEL =
        new(@"^(Sum|Avg|Average|Max|Min|Count|DistinctCount|StdDev) of (.+)$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>A summary / chart output column the way Quickbase lists it: id = position + 2, aggregates "Label (tot)" numeric,
    /// group columns text (measured on a live realm).</summary>
    public static QbReportField SummaryField(string name, int index, long fieldId = 0)
    {
        var m = AGG_LABEL.Match(name);
        // Summary formulas (ids 2000000101+) are numbers; any other plain column is a group (text).
        if (!m.Success) return new QbReportField(index + 2, name, fieldId >= 2000000101 ? "numeric" : "text", null);
        var abbr = m.Groups[1].Value switch
        {
            "Sum" => "tot", "Avg" or "Average" => "avg", "Max" => "max", "Min" => "min", "Count" => "count",
            "DistinctCount" => "distinct count", "StdDev" => "std dev", var other => other.ToLowerInvariant(),
        };
        return new QbReportField(index + 2, $"{m.Groups[2].Value} ({abbr})", "numeric", null);
    }

    /// <summary>A summary group value as Quickbase shows it: text, "" when empty.</summary>
    private static string GroupText(object? raw) => raw switch
    {
        null or DBNull => "",
        bool b => b ? "yes" : "no",                 // live Quickbase writes checkbox groups in lower case
        System.Text.Json.JsonElement je => je.ValueKind is System.Text.Json.JsonValueKind.Null ? "" : je.ToString(),
        DateTime d => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => raw.ToString() ?? "",
    };

    public static string Kebab(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return Regex.Replace(value.Trim(), "(?<=[a-z0-9])([A-Z])", "-$1").Replace('_', '-').Replace(' ', '-').ToLowerInvariant();
    }
}
