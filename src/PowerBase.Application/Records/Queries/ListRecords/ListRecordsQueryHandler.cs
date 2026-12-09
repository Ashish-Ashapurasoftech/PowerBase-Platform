using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport;

namespace PowerBase.Application.Records.Queries.ListRecords;

public class PagedRecordResult
{
    public IReadOnlyList<Records.RecordResult> Items { get; init; } = [];
    public int TotalCount { get; init; }
    /// <summary>True when <c>Reports:CountCap</c> is set and more records matched than it: <see cref="TotalCount"/> is then the cap,
    /// "at least this many". Always false with the default (exact) count.</summary>
    public bool TotalCountIsCapped { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
}

public class ListRecordsQueryHandler
{
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IRolePermissionEnforcer _enforcer;
    private readonly IUserRepository _userRepo;
    private readonly IFormulaProjector _formulaProjector;
    private readonly IRelationalProjector _relationalProjector;
    private readonly Compute.IMaterializedFieldState? _materialized;
    private readonly Microsoft.Extensions.Options.IOptions<Common.Configurations.ReportCountOptions>? _countOptions;
    private readonly IQueryPlanGuard? _queryGuard;

    public ListRecordsQueryHandler(
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IRolePermissionEnforcer enforcer,
        IUserRepository userRepo,
        IFormulaProjector formulaProjector,
        IRelationalProjector relationalProjector,
        Compute.IMaterializedFieldState? materialized = null,
        Microsoft.Extensions.Options.IOptions<Common.Configurations.ReportCountOptions>? countOptions = null,
        IQueryPlanGuard? queryGuard = null)
    {
        _queryGuard = queryGuard;
        _countOptions = countOptions;
        _materialized = materialized;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _enforcer = enforcer;
        _userRepo = userRepo;
        _formulaProjector = formulaProjector;
        _relationalProjector = relationalProjector;
    }

    public async Task<PagedRecordResult> HandleAsync(ListRecordsQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);

        var table = await _tableRepo.GetByPublicIdAsync(query.TablePublicId, ct);
        var fields = await _fieldRepo.ListByTableAsync(table.Id, ct);

        var access = await _enforcer.GetTableAccessAsync(table, fields, ct);
        if (!access.CanView)
            return new PagedRecordResult { Items = [], TotalCount = 0, Page = page, PageSize = pageSize };

        var visibleFields = access.VisibleFields;

        // Merge the permission view-filter with an optional Report Link ad-hoc filter.
        var effectiveFilter = BuildEffectiveFilter(access.ViewFilter, query.FilterFid, query.FilterValue, table, fields);

        // Conditions on Formula/Lookup/Summary fields have no column, so the SQL builder skips them: evaluate
        // them in memory over every physically matching row, then page (same approach as RunReportQueryHandler).
        // Without this a View Custom Rule on a formula field would not restrict this endpoint at all.
        var formulaFids = fields
            .Where(f => f.Fid.HasValue && FormulaTypeMap.IsComputedField(f.TypeCode, f.Settings))
            .Select(f => (long)f.Fid!.Value)
            .ToHashSet();

        // A Ready stored Lookup / Summary / Formula (c_{fid}) and a Number formula SQL computes exactly are SQL-readable: a condition on
        // them runs in the query (every record, the database's work) instead of the batched in-memory pass below.
        var ready = _materialized is null ? new HashSet<long>() : await _materialized.ReadyFieldIdsAsync(ct);
        var sqlFormulas = SqlFormulaFields.Build(fields, isAppEncrypted: false, ready);   // reads only never-encrypted number columns
        formulaFids.ExceptWith(Compute.MaterializedReadFields.ReadyFids(fields, ready));
        formulaFids.ExceptWith(SqlFormulaFields.Fids(sqlFormulas));
        IReadOnlyList<PowerBase.Domain.Entities.AppField> SqlFields(IReadOnlyList<PowerBase.Domain.Entities.AppField> fs) =>
            SqlFormulaFields.Substitute(Compute.MaterializedReadFields.Substitute(fs, ready), sqlFormulas);
        var sqlAllFields = SqlFields(fields);

        if (FormulaFilterSorter.TreeContainsFormulaField(effectiveFilter, formulaFids))
        {
            var (physicalFilter, formulaFilter) = FormulaFilterSorter.SplitFilterTree(effectiveFilter, formulaFids);
            // Every physically matching row, in Id batches (one batch in memory at a time, no row limit): the matches are counted
            // and only the requested page's rows are kept. Project every field: a rule's formula may itself be hidden from the
            // role, or depend on hidden fields.
            // About to stream every row of the table: the guard says whether it is too big for an interactive request
            // (Observe, the default, only records it; Enforce refuses).
            if (_queryGuard is not null) await _queryGuard.EnsureMayStreamAsync(table, QueryGuardEntry.ListRecords, ct: ct);

            // Every record streams past here, so a batch reads and works out only what the filter needs: the fields its conditions name,
            // what the formulas among them read in turn, and the reference column each lookup among them goes through. Not every column,
            // lookup, summary and formula of the table: on a 667-field table that is a handful of columns instead of all of them, and
            // the queries of 250 lookups per batch are not run at all. The requested page's rows alone are then read and worked out in
            // full (WidenPageAsync). Null when a formula's reads can't be listed up front: every record then gets everything, as before.
            var used = ReportFieldPruning.UsedFids(fields, [], null, [], effectiveFilter, _formulaProjector);
            var narrowRead = used is null ? sqlAllFields : SqlFields(ReportFieldPruning.FieldsToRead(fields, used));
            var narrow = used is not null && narrowRead.Count < sqlAllFields.Count;
            var matchReadFields = narrow ? narrowRead : sqlAllFields;
            var matchProjectFields = narrow ? ReportFieldPruning.FieldsToProject(fields, used) : fields;
            var matchFormulaFields = narrow ? ReportFieldPruning.FieldsForFormulas(fields, used) : fields;

            var skipCount = (page - 1) * pageSize;
            var matchCount = 0;
            var pagePairs = new List<(IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed)>();
            await foreach (var matches in MatchStream.MatchesAsync(_recordRepo, _relationalProjector, _formulaProjector, table, fields,
                               matchReadFields, matchProjectFields, matchFormulaFields, physicalFilter, formulaFilter, access.RestrictToCreatedBy, ct))
            {
                foreach (var pair in matches)
                {
                    if (matchCount >= skipCount && pagePairs.Count < pageSize) pagePairs.Add(pair);
                    matchCount++;
                }
            }
            if (narrow) pagePairs = await WidenPageAsync(table, fields, sqlAllFields, pagePairs, ct);

            var pageUserNames = await RunReportQueryHandler.ResolveUserNamesAsync(
                pagePairs.Select(p => p.Row), visibleFields, _userRepo, ct, pagePairs.Select(p => p.Computed));
            return new PagedRecordResult
            {
                Items = pagePairs.Select(p => Records.RecordResult.FromRow(p.Row, visibleFields, pageUserNames, p.Computed, tableFields: fields)).ToList(),
                TotalCount = matchCount,
                Page = page,
                PageSize = pageSize,
            };
        }

        // The columns read stay those the role may see; the SQL stand-ins of calculated fields the filter uses are added so their
        // conditions resolve (a stand-in whose column is an expression is never SELECTed).
        var standInsUsed = sqlAllFields.Where(f => f.IsSystem && f.Fid.HasValue && formulaFidsAll(f) && !visibleFields.Any(v => v.Id == f.Id)).ToList();
        bool formulaFidsAll(PowerBase.Domain.Entities.AppField f) => ready.Contains(f.Id) || sqlFormulas.ContainsKey(f.Id);
        var listFields = standInsUsed.Count == 0 ? SqlFields(visibleFields) : [.. SqlFields(visibleFields), .. standInsUsed];
        var rows = await _recordRepo.ListAsync(
            table, listFields, page, pageSize,
            filterTree: effectiveFilter, restrictToCreatedBy: access.RestrictToCreatedBy, ct: ct);
        // Exact unless Reports:CountCap is set; then at most cap + 1 rows are read and the total says "at least cap".
        var countCap = CountCap.From(_countOptions);
        var (total, totalIsCapped) = CountCap.Apply(await _recordRepo.CountAsync(
            table, sqlAllFields, filterTree: effectiveFilter, restrictToCreatedBy: access.RestrictToCreatedBy, ct: ct, cap: countCap), countCap);

        var relational = Relationships.ReferenceOriginalFallback.Apply(visibleFields, rows,
            await _relationalProjector.ProjectAsync(table, visibleFields, rows, ct));
        var computed = _formulaProjector.Project(visibleFields, rows, relational, table);
        var userNames = await RunReportQueryHandler.ResolveUserNamesAsync(rows, visibleFields, _userRepo, ct, computed);

        return new PagedRecordResult
        {
            Items = rows.Select((r, i) => Records.RecordResult.FromRow(r, visibleFields, userNames, computed[i], tableFields: fields)).ToList(),
            TotalCount = total,
            TotalCountIsCapped = totalIsCapped,
            Page = page,
            PageSize = pageSize,
        };
    }

    /// <summary>The page of a list answered by streaming every record with only the fields the filter needs: the page's rows are read again
    /// with every column, and their References / Lookups / Summaries and formulas are worked out for these rows alone — exactly as the
    /// whole stream did before it was narrowed (every field, hidden ones included: a rule's formula may depend on them), in the page's order.</summary>
    private async Task<List<(IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed)>> WidenPageAsync(
        PowerBase.Domain.Entities.AppTable table, IReadOnlyList<PowerBase.Domain.Entities.AppField> fields,
        IReadOnlyList<PowerBase.Domain.Entities.AppField> readFields,
        List<(IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed)> pagePairs, CancellationToken ct)
    {
        if (pagePairs.Count == 0) return pagePairs;

        var publicIds = pagePairs.Select(p => p.Row["PublicId"]).OfType<Guid>().ToList();
        var wideRows = await _recordRepo.ListByPublicIdsAsync(table, readFields, publicIds, ct);
        var relational = Relationships.ReferenceOriginalFallback.Apply(fields, wideRows,
            await _relationalProjector.ProjectAsync(table, fields, wideRows, ct));
        var computed = _formulaProjector.Project(fields, wideRows, relational, table);
        return wideRows.Select((row, i) => (row, computed[i])).ToList();
    }

    private static FilterGroup? BuildEffectiveFilter(FilterGroup? viewFilter, int? filterFid, string? filterValue, PowerBase.Domain.Entities.AppTable table, IReadOnlyList<PowerBase.Domain.Entities.AppField> fields)
    {
        if (filterFid is null || filterValue is null)
            return viewFilter;

        var effectiveFid = filterFid.Value;

        // If the query asks for Record ID# (3) but the table has a custom Key Field,
        // intercept it and search the custom Key Field instead to prevent SQL type errors
        // and return the correct lookup record.
        if (effectiveFid == 3 && table.KeyFieldId.HasValue)
        {
            var keyField = fields.FirstOrDefault(f => f.Id == table.KeyFieldId.Value);
            if (keyField?.Fid != null)
            {
                effectiveFid = keyField.Fid.Value;
            }
        }

        var adHoc = new FilterGroup
        {
            Logic = "and",
            Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = effectiveFid, Operator = "eq", Value = filterValue } }]
        };

        if (viewFilter is null)
            return adHoc;

        return new FilterGroup
        {
            Logic = "and",
            Nodes = [new FilterNode { Group = viewFilter }, new FilterNode { Group = adHoc }]
        };
    }
}
