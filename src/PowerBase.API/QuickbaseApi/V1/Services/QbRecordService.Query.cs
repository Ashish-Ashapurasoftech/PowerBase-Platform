using PowerBase.Application.Common.Interfaces;
using System.Globalization;
using System.Text.Json;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.API.QuickbaseApi.V1.Models;
using PowerBase.Application.Formulas;
using PowerBase.Application.Records;
using PowerBase.Application.Records.Queries.GetRecord;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.API.QuickbaseApi.V1.Services;

/// <summary>
/// Quickbase "Query for data" (POST /v1/records/query): <c>{from, select, where, sortBy, groupBy, options{skip, top}}</c> →
/// <c>{data, fields, metadata}</c>. Reads go through the role's view scope / view filter and hidden fields like a report run;
/// a filter or sort on an encrypted or calculated field is judged on the decrypted / computed values in memory.
/// </summary>
public sealed partial class QbRecordService
{
    /// <summary>Rows read per SQL page on the fast path.</summary>
    public const int QUERY_PAGE_SIZE = 500;

    public Task<QbRunReportResponse> QueryAsync(QbQueryRequest request, CancellationToken ct) => QueryAsync(request, ct, null);

    /// <param name="onRecord">Called with each returned record as our record handler read it (XML API_DoQuery needs its
    /// update_id and raw stored values).</param>
    public async Task<QbRunReportResponse> QueryAsync(QbQueryRequest request, CancellationToken ct,
        Action<long, Application.Records.RecordResult>? onRecord)
    {
        if (string.IsNullOrWhiteSpace(request.From)) throw QbApiException.BadRequest("Required key 'from' not found");
        var tableId = await TableOrInvalidRequestAsync(request.From, "from", ct);
        await _access.RequireMembershipByTablePublicIdAsync(tableId, ct);
        var table = await _tables.GetByPublicIdAsync(tableId, ct);
        var fields = await _fields.ListByTableAsync(table.Id, ct);
        var access = await _enforcer.GetTableAccessAsync(table, fields, ct);
        if (!access.CanView) throw QbApiException.AccessDenied("You do not have permission to view records in this table.");
        var byFid = fields.Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
        var visible = (access.Unrestricted ? fields : access.VisibleFields).Where(f => f.Fid.HasValue && !f.IsDeleted)
            .Select(f => (long)f.Fid!.Value).ToHashSet();
        visible.Add(QbIds.RECORD_ID_FID);

        // Live realm (2026-12-04): a negative skip reads from the first row (metadata still echoes it) and top <= 0 means no top.
        var askedSkip = request.Options?.Skip ?? 0;
        var skip = Math.Max(0, askedSkip);
        var take = Math.Min(request.Options?.Top is > 0 and var t ? t : QbReportService.DEFAULT_TOP, QbReportService.MAX_TOP);

        // select: the fields to return. Quickbase returns the table's default columns when it is left out; here that is
        // every field the caller may see.
        var asked = (request.Select ?? new()).SelectMany(SelectFids)
            .Where(fid => byFid.ContainsKey(fid) || fid == QbIds.RECORD_ID_FID).ToList();
        // Live realm: a select id the table does not have is skipped (200), not an error — unless none is left.
        if (request.Select is { Count: > 0 } && asked.Count == 0)
            throw new QbApiException(400, "Report contains a restricted field",
                "The report is unavailable, because none of the fields used as columns can be shown.<br/><br/>Try customizing the report.");
        var select = asked.Distinct().ToList();
        if (select.Count == 0 && (request.Select is null || request.Select.Count == 0))
            // Live realm: no select = the table's default columns (fields shown by default; the built-in fields 1-5 are not).
            select = fields.Where(f => f.Fid.HasValue && !f.IsDeleted && visible.Contains(f.Fid.Value) && !QbFieldShape.IsSystem(f)
                    && QbFieldShape.AppearsByDefault(f)).Select(f => (long)f.Fid!.Value)
                .Distinct().OrderBy(f => f).ToList();
        var returned = select.Where(visible.Contains).ToList(); // a hidden field is left out, as in Quickbase
        // Live realm 2026-12-04: a field asked for twice is listed twice in "fields" (and counted in numFields).
        var listed = asked.Count > 0 ? asked.Where(visible.Contains).ToList() : returned;

        var sort = SortOf(request, byFid);
        // Live realm 2026-12-04: a sort field the table does not have is ignored; sortBy [] (or only unknown fields) uses the
        // table's default sort.
        sort.RemoveAll(s => !byFid.ContainsKey(s.FieldId) && s.FieldId != QbIds.RECORD_ID_FID);
        // 2026-12-08 (user decision): the table's default report sort is NOT applied on its own — not when sortBy is left
        // out or empty, and not as a tie-breaker. Only the sort the caller asked for is used; ties fall back to Record ID#.
        // (The default sort pulled formula/large-table sorts into every query and hung 1M-row tables.)
        if (sort.Count > 0 && sort.All(s => s.FieldId != QbIds.RECORD_ID_FID)) sort.Add(new SortSpec { FieldId = QbIds.RECORD_ID_FID });

        var knownFids = fields.Where(f => f.Fid.HasValue).Select(f => f.Fid!.Value).ToHashSet();
        var appRow = await _apps.GetByIdAsync(table.AppId, ct);
        string? QbType(long fid) => byFid.TryGetValue(fid, out var tf) ? QbFieldPropertiesBuilder.TypeOf(tf).FieldType : null;
        FilterGroup? where;
        try
        {
            where = string.IsNullOrWhiteSpace(request.Where) ? null
                : QbWhereParser.Parse(request.Where, knownFids, QbType, QbTimeZone.ForApp(appRow));
        }
        catch (QbApiException e) when (e.StatusCode == 400 && e.Description.StartsWith("Invalid query", StringComparison.Ordinal))
        {
            throw new QbApiException(400, "Invalid request", "Criteria is invalid.");   // live realm wording for a query it cannot read
        }
        var filter = new FilterGroup { Logic = "AND" };
        if (where is not null) filter.Nodes.Add(new FilterNode { Group = where });
        if (access.ViewFilter is { } vf) filter.Nodes.Add(new FilterNode { Group = vf });
        var filterTree = filter.Nodes.Count > 0 ? filter : null;

        if (!_appEncrypted.TryGetValue(table.AppId, out var appEncrypted))
            _appEncrypted[table.AppId] = appEncrypted = (await _apps.GetByIdAsync(table.AppId, ct)).IsEncrypted;
        // 2026-12-08: a Ready stored Lookup / Summary / Formula (c_{fid}) and a Number formula SQL computes exactly are SQL-readable,
        // as in the app's own record list (ListRecordsQueryHandler): a condition or sort on them runs in the query instead of
        // reading every row of the table into memory.
        var materialized = _services?.GetService(typeof(Application.Compute.IMaterializedFieldState)) as Application.Compute.IMaterializedFieldState;
        IReadOnlySet<long> ready = materialized is null ? new HashSet<long>() : await materialized.ReadyFieldIdsAsync(ct);
        var sqlFormulas = Application.Formulas.SqlFormulaFields.Build(fields, isAppEncrypted: false, ready);   // never-encrypted number columns only
        var sqlReadable = new HashSet<long>(Application.Compute.MaterializedReadFields.ReadyFids(fields, ready));
        sqlReadable.UnionWith(Application.Formulas.SqlFormulaFields.Fids(sqlFormulas));
        var sqlFields = sqlReadable.Count == 0 ? fields
            : Application.Formulas.SqlFormulaFields.Substitute(Application.Compute.MaterializedReadFields.Substitute(fields, ready), sqlFormulas);
        // A Lookup of a plain parent column the caller may fully see is filtered / sorted in SQL through its reference, as the app's
        // own reports do (RunReportQueryHandler.SqlReadableLookupFidsAsync) — 2026-12-08: sorting 1.14M rows on a Lookup read them all.
        IReadOnlySet<long> sqlLookups = new HashSet<long>();
        if (_services?.GetService(typeof(Application.Reports.Queries.RunReport.RunReportQueryHandler)) is Application.Reports.Queries.RunReport.RunReportQueryHandler reportHandler)
            sqlLookups = await reportHandler.SqlReadableLookupFidsAsync(table, fields, appEncrypted,
                FilterFids(filterTree).Concat(sort.Select(s => s.FieldId)).Where(f => !sqlReadable.Contains(f)), ct) ?? sqlLookups;
        bool Computed(long fid) => byFid.TryGetValue(fid, out var f) && PhysicalNaming.IsComputedTypeCode(f.TypeCode) && !sqlReadable.Contains(fid)
            && !sqlLookups.Contains(fid);
        // Rows judged in memory (the in-memory pass) still need a SQL Lookup's value worked out: its SQL form is only in the SQL path.
        bool NeedsMemoryValue(long fid) => Computed(fid) || sqlLookups.Contains(fid);
        bool Encrypted(long fid) => byFid.TryGetValue(fid, out var f) && EncryptedRowFilter.IsEncrypted(f, appEncrypted);
        var filterFids = FilterFids(filterTree).ToList();
        // A phone condition compares digits only (Quickbase), which SQL cannot do on the stored text: judged in memory.
        var phoneFids = (where is null ? Enumerable.Empty<long>() : FilterFids(where)).Where(f => QbType(f) == "phone").Distinct().ToList();
        var inMemory = EncryptedRowFilter.TouchesEncrypted(filterTree, fields, appEncrypted)
                       || phoneFids.Count > 0
                       || filterFids.Any(Computed) || sort.Any(s => Computed(s.FieldId) || Encrypted(s.FieldId));
        // Quickbase orders a choice field by its choice list and a blank number just above 0. SQL cannot, so such a sort is done
        // in memory — for tables up to QB_ORDER_MAX_ROWS rows (bigger ones keep the plain SQL order).
        // Counted only when a sort field really needs Quickbase order (choice / blank-number / checkbox), and counted once.
        // The SQL path only needs each match's Id / PublicId (values are read per returned record below), so its COUNT and
        // page queries carry just the filter and sort fields: every other column — above all a SQL formula expression —
        // would otherwise be computed for every row before sorting (2026-12-08: Date Modified sort on 1.14M rows timed out).
        var scanFids = filterFids.Concat(sort.Select(s => s.FieldId)).ToHashSet();
        var scanFields = ScanFields(sqlFields, scanFids);
        int? counted = null;
        if (!inMemory && sort.Any(s => byFid.TryGetValue(s.FieldId, out var sf) && QbOrderKind(sf) != 0))
        {
            counted = await _records.CountAsync(table, scanFields, filterTree, access.RestrictToCreatedBy, ct, sqlLookupFids: sqlLookups.Count > 0 ? sqlLookups : null);
            if (counted <= QB_ORDER_MAX_ROWS) inMemory = true;
        }

        int total;
        List<(long Rid, Guid PublicId)> page;
        if (!inMemory)
        {
            total = counted ?? await _records.CountAsync(table, scanFields, filterTree, access.RestrictToCreatedBy, ct, sqlLookupFids: sqlLookups.Count > 0 ? sqlLookups : null);
            page = new();
            var sqlPage = skip / QUERY_PAGE_SIZE + 1;
            var offset = skip % QUERY_PAGE_SIZE;
            while (page.Count < take && (sqlPage - 1) * QUERY_PAGE_SIZE < total)
            {
                var rows = await _records.ListAsync(table, scanFields, sqlPage, QUERY_PAGE_SIZE, filterTree, sort.Count > 0 ? sort : null,
                    access.RestrictToCreatedBy, ct, sqlLookupFids: sqlLookups.Count > 0 ? sqlLookups : null);
                page.AddRange(rows.Skip(offset).Select(RowKey).Take(take - page.Count));
                offset = 0;
                if (rows.Count < QUERY_PAGE_SIZE) break;
                sqlPage++;
            }
        }
        else
        {
            // Every row is read (in pages, decrypted) and judged in memory, as deleteRecords does for encrypted conditions; only
            // the matching rows' ids and sort values are kept.
            var readFids = filterFids.Concat(sort.Select(s => s.FieldId)).Where(NeedsMemoryValue).Distinct().ToList();
            var kept = new List<(IReadOnlyDictionary<string, object?> Row, Dictionary<long, object?> Values)>();
            // The conditions SQL can judge itself (top-level AND, no encrypted / computed / phone field) narrow the rows read
            // here, so e.g. {3.EX.'1140320'} reads one row instead of the whole table. The full tree is still judged below.
            var sqlPrefilter = SqlSafePrefilter(filterTree, fid => NeedsMemoryValue(fid) || Encrypted(fid) || phoneFids.Contains(fid));
            // 2026-12-08: rows come in Id batches and their computed values are worked out per batch, for only the fields the filter and
            // sort use (and what those formulas read) — not one full record read per row, which projected every Lookup / Summary of
            // the table for each row. When a formula's reads cannot be listed, every field is projected, as before.
            var relational = _services?.GetService(typeof(IRelationalProjector)) as IRelationalProjector;
            var formulas = _services?.GetService(typeof(IFormulaProjector)) as IFormulaProjector;
            await foreach (var batch in MemoryBatchesAsync(table, fields, sqlFields, readFids, filterTree, sort, sqlPrefilter,
                               access.RestrictToCreatedBy, relational, formulas, tableId, ct))
            {
                var rows = batch.Select(p => p.Row).ToList();
                var computed = new List<IReadOnlyDictionary<long, object?>>(rows.Count);
                foreach (var (row, projected) in batch)
                {
                    var values = new Dictionary<long, object?>();
                    foreach (var fid in readFids) values[fid] = projected.GetValueOrDefault(fid);
                    if (phoneFids.Count > 0)
                    {
                        var stored = EncryptedRowFilter.ValuesByFid(row, sqlFields);
                        foreach (var fid in phoneFids)
                            if (!NeedsMemoryValue(fid)) values[fid] = stored.GetValueOrDefault(fid) is { } pv && QbWhereParser.PhoneDigits(pv.ToString()) is { Length: > 0 } d ? d : null;
                            else if (values.GetValueOrDefault(fid) is { } cv) values[fid] = QbWhereParser.PhoneDigits(cv.ToString());
                    }
                    computed.Add(values);
                }
                var matches = filterTree is null ? null : EncryptedRowFilter.MatchingIds(rows, sqlFields, filterTree, computed, QbTimeZone.ForApp(appRow)).ToHashSet();
                for (var i = 0; i < rows.Count; i++)
                {
                    var key = RowKey(rows[i]);
                    if (matches is not null && !matches.Contains(key.Rid)) continue;
                    var slim = new Dictionary<string, object?> { ["Id"] = key.Rid, ["PublicId"] = key.PublicId };
                    var all = Merge(EncryptedRowFilter.ValuesByFid(rows[i], sqlFields), computed[i], rows[i]);
                    kept.Add((slim, sort.Count == 0 ? new Dictionary<long, object?>() : sort.ToDictionary(s => s.FieldId,
                        s => byFid.TryGetValue(s.FieldId, out var sf) ? QbOrderValue(sf, all.GetValueOrDefault(s.FieldId)) : all.GetValueOrDefault(s.FieldId))));
                }
                // Rows arrive in Record ID# order, so without a sort the first skip + top matches are the answer: when the caller
                // does not need the total, the rest of the table is not read (2026-12-08: a formula-only filter on 1.14M rows).
                if (request.TotalNotNeeded && sort.Count == 0 && kept.Count >= skip + take) break;
            }
            IEnumerable<(IReadOnlyDictionary<string, object?> Row, Dictionary<long, object?> Values)> ordered = kept;
            if (sort.Count > 0)
            {
                IOrderedEnumerable<(IReadOnlyDictionary<string, object?> Row, Dictionary<long, object?> Values)>? o = null;
                foreach (var s in sort)
                {
                    object? Key((IReadOnlyDictionary<string, object?> Row, Dictionary<long, object?> Values) x) => x.Values.GetValueOrDefault(s.FieldId);
                    o = o is null ? (s.Desc ? kept.OrderByDescending(Key, SortComparer.Instance) : kept.OrderBy(Key, SortComparer.Instance))
                                  : (s.Desc ? o.ThenByDescending(Key, SortComparer.Instance) : o.ThenBy(Key, SortComparer.Instance));
                }
                ordered = o!.ThenBy(x => Convert.ToInt64(x.Row["Id"], CultureInfo.InvariantCulture));
            }
            total = kept.Count;
            page = ordered.Skip(skip).Take(take).Select(x => RowKey(x.Row)).ToList();
        }

        var refTypes = await _referenceTypes.ForAsync(fields, ct);
        var qbFields = listed.Select(fid => fid == QbIds.RECORD_ID_FID && !byFid.ContainsKey(fid)
            ? new QbReportField(fid, "Record ID#", "recordid", null)
            : new QbReportField(fid, byFid[fid].Label ?? byFid[fid].Name, QbFieldPropertiesBuilder.TypeOf(byFid[fid], refTypes).FieldType, null)).ToList();
        var userFields = returned.Where(f => byFid.TryGetValue(f, out var x) && QbUserValueResolver.IsStoredUserField(x)).Select(f => byFid[f]).ToList();
        var users = await _userValues.ResolveAsync(table, userFields, page.Select(p => p.PublicId).ToList(), ct);
        var appPublicId = await _apps.GetPublicIdByIdAsync(table.AppId, ct);
        var fileBase = $"/apps/{appPublicId}/files/download";
        var fids = returned.Select(f => (int)f).ToList();
        var data = new List<IDictionary<string, QbCell>>(page.Count);
        foreach (var (rid, publicId) in page)
            data.Add(await ReadFieldsAsync(tableId, rid, publicId, fids, byFid, users.GetValueOrDefault(publicId), fileBase, refTypes, ct, onRecord));
        await _userValues.EnrichNamedUsersAsync(appPublicId, data, NamedUserKeys(returned, byFid, refTypes), ct);

        return new QbRunReportResponse
        {
            Data = data,
            Fields = qbFields,
            Metadata = new QbRunMetadata
            {
                TotalRecords = total,
                NumRecords = data.Count,
                NumFields = qbFields.Count,
                Skip = askedSkip,
                Top = request.Options?.Top is > 0 ? request.Options.Top : null,   // live: no "top" when it is 0 or negative
            },
        };
    }

    /// <summary>The fields a SQL count / id-page query reads: only those its filter or sort names (built-ins are columns).</summary>
    public static IReadOnlyList<AppField> ScanFields(IReadOnlyList<AppField> sqlFields, IReadOnlySet<long> fids) =>
        sqlFields.Where(f => f.Fid is { } fid && fids.Contains(fid)).ToList();

    private static (long Rid, Guid PublicId) RowKey(IReadOnlyDictionary<string, object?> row) =>
        (Convert.ToInt64(row["Id"], CultureInfo.InvariantCulture), row["PublicId"] is Guid g ? g : Guid.Parse(row["PublicId"]!.ToString()!));

    private static Dictionary<long, object?> Merge(IReadOnlyDictionary<long, object?> stored, IReadOnlyDictionary<long, object?> computed,
        IReadOnlyDictionary<string, object?> row)
    {
        var all = new Dictionary<long, object?>(stored);
        foreach (var (k, v) in computed) all[k] = v;
        all[QbIds.RECORD_ID_FID] = row.GetValueOrDefault("Id");
        return all;
    }

    /// <summary>
    /// One select entry (live realm 2026-12-04): an integer is a fid; a negative number names no field (skipped); a decimal such
    /// as 3.5 is read as the fids on each side of the point (3 and 5). Text must be digits.
    /// </summary>
    private static IEnumerable<long> SelectFids(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Number)
        {
            var raw = e.GetRawText();
            if (raw.StartsWith('-')) return Array.Empty<long>();
            if (raw.Contains('.') && !raw.Contains('e') && !raw.Contains('E'))
                return raw.Split('.').Where(p => p.Length > 0 && long.TryParse(p, out var x) && x > 0).Select(long.Parse);
        }
        return new[] { (long)QbIds.ParseFid(e.ValueKind == JsonValueKind.Number ? e.GetRawText() : e.GetString(), "select") };
    }

    /// <summary>sortBy: <c>[{fieldId, order: ASC|DESC|equal-values}]</c>, or <c>false</c> for no sort. groupBy fields sort first,
    /// ascending, as Quickbase groups them.</summary>
    public static List<SortSpec> SortOf(QbQueryRequest request, IReadOnlyDictionary<long, AppField> byFid)
    {
        var sort = new List<SortSpec>();
        for (var i = 0; i < (request.GroupBy?.Count ?? 0); i++)
            if (request.GroupBy![i].Grouping is { } gv && gv is not ("ASC" or "DESC" or "equal-values"))
                throw QbApiException.BadRequest($"'groupBy[{i}].grouping' must be equal to one of the allowed values: ASC, DESC, equal-values");
        var index = -1;
        if (request.SortBy is { ValueKind: JsonValueKind.Array } list)
            foreach (var item in list.EnumerateArray())
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("fieldId", out var idEl))
                    throw QbApiException.BadRequest("'sortBy' items must have a 'fieldId'");
                var fid = QbIds.ParseFid(idEl.ValueKind == JsonValueKind.Number ? idEl.GetRawText() : idEl.GetString(), "sortBy.fieldId");
                var order = item.TryGetProperty("order", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : "ASC";
                if (order is not ("ASC" or "DESC" or "equal-values"))
                    throw new QbApiException(400, "Bad Request", "Multiple errors found")
                    {
                        Details = new List<string>
                        {
                            $"'sortBy[{index}].order' must be equal to one of the allowed values: ASC, DESC, equal-values",
                            "'sortBy' must be boolean", "'sortBy' must be equal to one of the allowed values: false",
                            "'sortBy' must match exactly one schema in oneOf",
                        },
                    };
                if (sort.All(s => s.FieldId != fid))
                    sort.Add(new SortSpec { FieldId = fid, Desc = string.Equals(order, "DESC", StringComparison.OrdinalIgnoreCase) });
            }
        else if (request.SortBy is { } other && other.ValueKind is not (JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined))
            throw QbApiException.BadRequest("'sortBy' must be an array or false");
        // Live realm (2026-12-04): any groupBy entry makes runQuery return rows in Record ID# order; sortBy is then ignored.
        if (request.GroupBy is { Count: > 0 }) return new List<SortSpec> { new() { FieldId = QbIds.RECORD_ID_FID } };
        return sort;
    }

    /// <summary>
    /// The in-memory pass's rows, in Id batches of <see cref="MatchStream.BatchSize"/>, each with the computed values of the fields
    /// <paramref name="readFids"/> needs. Fallback without the projectors (unit-test wiring): the old one-record-at-a-time read.
    /// </summary>
    private async IAsyncEnumerable<List<(IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed)>> MemoryBatchesAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<AppField> sqlFields, IReadOnlyList<long> readFids, FilterGroup? filterTree,
        IReadOnlyList<SortSpec> sort, FilterGroup? sqlPrefilter, long? restrictToCreatedBy, IRelationalProjector? relational, IFormulaProjector? formulas,
        Guid tableId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (readFids.Count == 0 || relational is null || formulas is null)
        {
            const int memoryPage = 5000;
            for (var memPage = 1; ; memPage++)
            {
                var rows = await _records.ListAsync(table, sqlFields, memPage, memoryPage, filterTree: sqlPrefilter,
                    restrictToCreatedBy: restrictToCreatedBy, ct: ct);
                var batch = new List<(IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<long, object?>)>(rows.Count);
                foreach (var row in rows)
                {
                    IReadOnlyDictionary<long, object?> values = new Dictionary<long, object?>();
                    if (readFids.Count > 0)
                    {
                        var record = await _get.HandleAsync(new GetRecordQuery(tableId, RowKey(row).PublicId, readFids), ct);
                        values = readFids.ToDictionary(f => f, f => record.Fields.GetValueOrDefault(f.ToString()));
                    }
                    batch.Add((row, values));
                }
                yield return batch;
                if (rows.Count < memoryPage) yield break;
            }
        }

        var sortFields = sort.Select(s => fields.FirstOrDefault(f => f.Fid == s.FieldId)).OfType<AppField>().ToList();
        var used = ReportFieldPruning.UsedFids(fields, sortFields, null, Array.Empty<SummaryAggregation>(), filterTree, formulas);
        var projectFields = ReportFieldPruning.FieldsToProject(fields, used);
        var formulaFields = ReportFieldPruning.FieldsForFormulas(fields, used);
        await foreach (var batch in MatchStream.MatchesAsync(_records, relational, formulas, table, fields, sqlFields, projectFields, formulaFields,
                           sqlPrefilter, formulaFilter: null, restrictToCreatedBy, ct))
            yield return batch;
    }

    /// <summary>
    /// The part of an AND filter SQL can run on its own: the top-level AND nodes whose every field is SQL-judgeable. Each kept
    /// node is a necessary condition, so it only narrows what the in-memory pass reads. An OR tree (or none safe) gives null.
    /// </summary>
    public static FilterGroup? SqlSafePrefilter(FilterGroup? tree, Func<long, bool> notSqlJudgeable)
    {
        if (tree is null || !string.Equals(tree.Logic, "and", StringComparison.OrdinalIgnoreCase)) return null;
        var safe = new FilterGroup { Logic = "AND" };
        foreach (var node in tree.Nodes)
        {
            if (node.Condition is { } c)
            {
                if (!notSqlJudgeable(c.FieldId) && !(c.ValueFieldId is long o && notSqlJudgeable(o))) safe.Nodes.Add(node);
            }
            else if (node.Group is { } g)
            {
                if (!FilterFids(g).Any(notSqlJudgeable)) safe.Nodes.Add(node);
                // An inner AND group can be narrowed too: it is itself a necessary condition.
                else if (SqlSafePrefilter(g, notSqlJudgeable) is { } inner) safe.Nodes.Add(new FilterNode { Group = inner });
            }
        }
        return FilterGroup.NullIfEmpty(safe);
    }

    private static IEnumerable<long> FilterFids(FilterGroup? tree)
    {
        if (tree is null) yield break;
        foreach (var node in tree.Nodes)
        {
            if (node.Condition is { } c)
            {
                yield return c.FieldId;
                if (c.ValueFieldId is long other) yield return other;
            }
            foreach (var fid in FilterFids(node.Group)) yield return fid;
        }
    }

    /// <summary>Blank first (ascending), then numbers numerically, dates by time, text case-insensitively.</summary>
    /// <summary>Rows considered by one in-memory Quickbase-order sort at most.</summary>
    public const int QB_ORDER_MAX_ROWS = 20000;

    /// <summary>1 = choice field (ordered by its choice list), 2 = number whose blank counts just above 0; 0 = plain order.</summary>
    public static int QbOrderKind(AppField f)
    {
        var t = QbFieldPropertiesBuilder.TypeOf(f);
        if (t.Mode != "") return 0;
        // Live realm 2026-12-04: a multi-select sorts by its first value's place in the choice list too (Red;Blue before Green).
        if (t.FieldType is "text-multiple-choice" or "multitext" && QbFieldPropertiesBuilder.BuildProperties(f).GetValueOrDefault("choices") is IEnumerable<string>) return 1;
        if (t.FieldType is "numeric" or "currency" or "percent" && QbFieldShape.Properties(f, t).GetValueOrDefault("blankIsZero") is true) return 2;
        if (t.FieldType == "checkbox") return 3;
        return 0;
    }

    /// <summary>The sort value Quickbase uses (live realm): a choice's position in its list (blank first), a blank number = 0 + ε.</summary>
    public static object? QbOrderValue(AppField f, object? value)
    {
        switch (QbOrderKind(f))
        {
            case 1:
            {
                var text = value is IEnumerable<string> items ? items.FirstOrDefault() : value?.ToString();
                if (text is not null && text.StartsWith('['))
                {
                    try { text = System.Text.Json.JsonSerializer.Deserialize<List<string>>(text)?.FirstOrDefault(); }
                    catch (System.Text.Json.JsonException) { }
                }
                if (string.IsNullOrEmpty(text)) return -1m;
                var choices = ((IEnumerable<string>)QbFieldPropertiesBuilder.BuildProperties(f)["choices"]!).ToList();
                var i = choices.FindIndex(c => string.Equals(c, text, StringComparison.Ordinal));
                return i >= 0 ? (decimal)i : choices.Count + 0.5m;   // a value outside the list: after the listed ones
            }
            case 2:
                return value is null || value is string { Length: 0 } ? 0.0000000001m : value;
            case 3:
                return value switch                                            // a blank box sorts as unchecked
                {
                    bool b => b ? 1m : 0m,
                    string sv => sv.Trim() is "1" or "true" or "True" ? 1m : 0m,
                    IConvertible c => Convert.ToDecimal(c, CultureInfo.InvariantCulture) != 0 ? 1m : 0m,
                    _ => 0m,
                };
            default:
                return value;
        }
    }

    private sealed class SortComparer : IComparer<object?>
    {
        public static readonly SortComparer Instance = new();
        public int Compare(object? x, object? y)
        {
            var a = Norm(x);
            var b = Norm(y);
            if (a is null) return b is null ? 0 : -1;
            if (b is null) return 1;
            if (a is decimal da && b is decimal db) return da.CompareTo(db);
            if (a is DateTime ta && b is DateTime tb) return ta.CompareTo(tb);
            // Live realm: text sorts by letters, accents with their base letter (Ü with U), case ignored.
            return string.Compare(a.ToString(), b.ToString(), CultureInfo.InvariantCulture, CompareOptions.IgnoreCase);
        }

        private static object? Norm(object? v) => v switch
        {
            null => null,
            string s when s.Length == 0 => null,
            bool bo => bo ? 1m : 0m,
            DateTime d => d,
            DateTimeOffset o => o.UtcDateTime,
            IConvertible c when v is not string && decimal.TryParse(Convert.ToString(c, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) => n,
            string s when decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) => n,
            string s when s.Length >= 10 && char.IsDigit(s[0]) && s[4] == '-' && DateTime.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var p) => p,
            JsonElement j => j.ToString(),
            _ => v,
        };
    }
}
