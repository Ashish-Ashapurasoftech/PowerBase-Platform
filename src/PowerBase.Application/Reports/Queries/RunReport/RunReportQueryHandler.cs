using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.Formulas;
using PowerBase.Application.Pipelines;
using PowerBase.Application.Records;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Validation;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Reports.Queries.RunReport;

public class ReportColumnInfo
{
    public long FieldId { get; init; }
    /// <summary>Unique per-column key for reading this column's value out of a row's Fields
    /// dictionary — always use this, never FieldId, to look up a row's value for this column.
    /// For Table reports this is just FieldId.ToString() (one column per real field, naturally
    /// unique). Summary/Chart reports let a user aggregate the SAME field with several
    /// different functions (e.g. Sum and Avg of Amount) — those columns share FieldId, so Key
    /// disambiguates them (e.g. "agg0_5", "agg1_5").</summary>
    public string Key { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string TypeCode { get; init; } = string.Empty;
    /// <summary>Reference, Lookup and Summary columns only: the type the field is shown as (its settings' resultTypeCode),
    /// so a screen can name it "Currency (Lookup)". Null for other columns.</summary>
    public string? ResultTypeCode { get; init; }
}

public class PagedReportRunResult
{
    public IReadOnlyList<RecordResult> Items { get; init; } = [];
    public IReadOnlyList<ReportColumnInfo> Columns { get; init; } = [];
    public int TotalCount { get; init; }
    /// <summary>True when <c>Reports:CountCap</c> is set and a Table report's SQL count passed it: <see cref="TotalCount"/> is then the
    /// cap, "at least this many". Always false with the default (exact) count.</summary>
    public bool TotalCountIsCapped { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public bool IsDataMasked { get; init; }
    /// <summary>See ReportRunResponse.NoColumnsAvailable.</summary>
    public bool NoColumnsAvailable { get; init; }
    /// <summary>Gauge charts only, and only when Chart.GaugeGoalType is "DataValue" — see
    /// ReportRunResponse.ResolvedGaugeGoalValue for the full contract.</summary>
    public decimal? ResolvedGaugeGoalValue { get; init; }
    /// <summary>Table reports only: grand-total aggregates per column (keyed by field id) over EVERY
    /// record matching the report's filters, not just this page. Only columns that opted into a
    /// total/average row appear here; empty when the report hides totals.</summary>
    public IReadOnlyDictionary<string, ColumnTotal> Totals { get; init; } = new Dictionary<string, ColumnTotal>();
    /// <summary>Set (to <see cref="InMemoryReadLimit.Rows"/>) when the report sorts or filters by a calculated or encrypted
    /// field and more records matched than one in-memory read holds: the order and <see cref="TotalCount"/> then cover only
    /// the first this-many records (by Record ID#). Null when they cover every matching record.</summary>
    public int? InMemoryRowLimit { get; init; }
    /// <summary>Set when the report waits for its runtime field cache (P7): the percentage ready; nothing else is filled.</summary>
    public int? PreparingPercent { get; init; }
    /// <summary>True when a column that opted into a total/average row has none in <see cref="Totals"/> because it couldn't
    /// be worked out exactly over every matching record (too many to read into memory, or matched by a quick search /
    /// calculated filter SQL can't repeat). Left out rather than shown covering only some records.</summary>
    public bool TotalsIncomplete { get; init; }
    /// <summary>True when totals were skipped because the caller already has them (RunReportQuery.SkipTotals).</summary>
    public bool TotalsSkipped { get; init; }
    /// <summary>Paged Summary reports only (<see cref="RunReportQuery.PageSummary"/>): grand totals over every group,
    /// keyed by column Key — see ReportRunResponse.SummaryTotals. Null when the summary isn't paged.</summary>
    public IReadOnlyDictionary<string, decimal?>? SummaryTotals { get; init; }
    /// <summary>Paged crosstab Summary only (a Summary with "Group columns"): every column value and its totals over
    /// every group, plus each pivot row's totals on this page. SummaryTotals then holds the bottom-right grand totals.
    /// Null otherwise.</summary>
    public CrosstabSummaryResult? CrosstabSummary { get; init; }
    /// <summary>Doc 23 §5: this answer may be shared through the report result cache — a Summary / Chart report,
    /// or any Table report; never a masked preview. Never sent to the client (the response DTO does not carry it).</summary>
    public bool MayCacheResult { get; set; }
    /// <summary>True when this is a page of a Table or paged Summary report whose next page can be read ahead
    /// (<c>ResultCache:Prefetch</c>). Never sent to the client.</summary>
    public bool CanPrefetchPages { get; set; }
}

/// <summary>See <see cref="PagedReportRunResult.CrosstabSummary"/>. Values are the same (already resolved) values the
/// rows carry in their series / Rows-level fields, so the viewer can match them the way it reads the rows.</summary>
public sealed class CrosstabSummaryResult
{
    /// <summary>Every distinct crosstab column value across ALL groups (not just this page), each with its column's
    /// totals keyed by sub-column Key ("0" = Count, "agg{i}_{fid}"). Null total = can't be recombined.</summary>
    public List<CrosstabColumnTotals> Columns { get; init; } = [];
    /// <summary>One entry per pivot row on this page: its Rows-level values (in level order) and its totals across every
    /// crosstab column.</summary>
    public List<CrosstabRowTotals> Rows { get; init; } = [];
}

public sealed class CrosstabColumnTotals
{
    public object? Value { get; init; }
    public Dictionary<string, decimal?> Totals { get; init; } = new();
}

public sealed class CrosstabRowTotals
{
    public List<object?> Values { get; init; } = [];
    public Dictionary<string, decimal?> Totals { get; init; } = new();
}

/// <summary>See <see cref="RunReportQueryHandler.ResolveDeleteScopeAsync"/>.</summary>
public sealed record ReportDeleteScope(
    AppTable Table, IReadOnlyList<AppField> Fields, TableAccessContext Access, FilterGroup? FilterTree, long? RestrictToCreatedBy);

public class RunReportQueryHandler
{
    private readonly IReportRepository _reportRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    /// <summary>For filtering a Reference by the key its grid shows (see <see cref="ReferenceDisplayFilter"/>). Optional only so
    /// older test setups still build; the app always provides it.</summary>
    private readonly IRelationshipRepository? _relRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IRolePermissionEnforcer _enforcer;
    private readonly IUserRepository _userRepo;
    private readonly IFormulaProjector _formulaProjector;
    private readonly Relationships.IRelationalProjector _relationalProjector;
    private readonly IAzureSearchService _searchService;
    private readonly IAppUserRepository _appUserRepo;
    private readonly IQueryContext _queryContext;
    private readonly ILogger<RunReportQueryHandler> _logger;
    private readonly IAppRepository? _appRepo;

    // GAP #2: Max records returned from Azure AI Search to prevent SQL parameter explosion.
    // Azure AI Search returns GUIDs; injecting >2000 into SQL causes severe performance and
    // parameter-limit issues. A search with more matches than this is answered in SQL instead,
    // never cut to the first ones.
    // appsettings.json DataProviders:Limits:ReportMaxHandOver (default 2000; never above 2000, the SQL parameter budget).
    private int AiSearchMaxResults => Math.Min(_searchService.Limit(DataLimit.ReportMaxHandOver), 2000);

    /// <summary>At most this many records the index has not caught up with are re-checked in SQL next to the index's answer; with
    /// more, the whole question goes to SQL. While some are re-checked, the index hands over fewer ids (the SQL parameter budget above
    /// is shared with them and with the re-checked condition). appsettings.json DataProviders:Limits:ReportLagRecheckLimit (default 100).</summary>
    private int IndexLagRecheckLimit => _searchService.Limit(DataLimit.ReportLagRecheckLimit);

    /// <summary>Azure AI Search makes an indexed document findable shortly after the write is accepted (near-real-time refresh), so a
    /// record changed within this long is re-checked too, even once the outbox says the index has it.
    /// appsettings.json DataProviders:Limits:ReportIndexVisibilitySeconds (default 5).</summary>
    private TimeSpan IndexVisibilityDelay => TimeSpan.FromSeconds(_searchService.Limit(DataLimit.ReportIndexVisibilitySeconds));

    private readonly ISearchOutbox? _searchOutbox;

    /// <summary>How far the search index is behind one table, worked out once per run. <see cref="PendingIds"/>: the records (row ids)
    /// whose latest change the index may not show yet. <see cref="TooFarBehind"/>: more of them than can be re-checked, or no way to
    /// tell which, so nothing should be asked of the index.</summary>
    /// <see cref="FieldsBeingRewritten"/>: fields a field job has not finished writing into the index (switched on, converted, or the
    /// current owner of a column being emptied) — parked jobs included, their field is still incomplete; the index answers for them only
    /// once the job is done. Only those fields are kept off the index, never the whole table. <see cref="TextBeingRewritten"/>: a job
    /// that is still moving also rewrites the free-text field of the records it passes, so quick search waits for it (not for a parked one).
    /// <see cref="ParkedIds"/>: records among <see cref="PendingIds"/> whose change ran out of attempts. They are re-checked in SQL where
    /// a path re-checks, but they do not stop the index from paging: nothing is moving them, so waiting would keep the table off the
    /// index until the daily sweep.
    private sealed record IndexLag(bool TooFarBehind, IReadOnlyCollection<long> PendingIds, IReadOnlySet<long>? FieldsBeingRewritten = null,
        bool TextBeingRewritten = false, IReadOnlySet<long>? ParkedIds = null)
    {
        public static readonly IndexLag CaughtUp = new(false, Array.Empty<long>());
        public static readonly IndexLag Unknown = new(true, Array.Empty<long>());
        /// <summary>Records the index may not show yet that are still on their way (not parked).</summary>
        public int MovingCount => ParkedIds is { Count: > 0 } ? PendingIds.Count(id => !ParkedIds.Contains(id)) : PendingIds.Count;
        public bool Rewrites(FilterGroup? tree) =>
            FieldsBeingRewritten is { Count: > 0 } && Relationships.SummaryEncryptionGuard.ConditionFieldIds(tree).Any(FieldsBeingRewritten.Contains);
    }

    private readonly ISearchFieldJobs? _searchFieldJobs;
    /// <summary>Stored (c_{fid}) Lookup / Summary columns: which are Ready, and the AppField ids of those this run reads in SQL.</summary>
    private readonly Compute.IMaterializedFieldState? _materialized;
    private IReadOnlySet<long> _readyFieldIds = new HashSet<long>();
    private readonly RuntimeCache.IRuntimeFieldCacheStore? _runtimeCache;
    private readonly RuntimeCache.IRuntimeCacheQueue? _runtimeQueue;
    /// <summary>Runtime (never stored) fields this run reads from the background cache in SQL: Fid → CacheKey (runtime field cache, P5).</summary>
    private IReadOnlyDictionary<int, long> _runtimeReady = new Dictionary<int, long>();
    /// <summary>Number formulas SQL computes exactly (field Id → stand-in whose column is the SQL expression), see SqlFormulaFields.</summary>
    private IReadOnlyDictionary<long, AppField> _sqlFormulaFields = new Dictionary<long, AppField>();
    /// <summary>This run may skip the COUNT query (the caller has the count; only the page changed).</summary>
    private bool _skipCount;
    /// <summary>This run may skip column totals (the caller has them; only the page changed).</summary>
    private bool _skipTotals;
    private readonly IMetadataCache? _cache;
    private readonly IReportWorkerFactory? _summaryWorkers;
    private readonly ISummaryResourceMonitor? _summaryMonitor;
    private readonly Common.Configurations.ReportSummaryOptions? _summaryOptions;
    private readonly Common.Configurations.ReportCountOptions? _countOptions;
    private readonly IQueryPlanGuard? _queryGuard;
    /// <summary>What the run is for, in the guard's once-a-minute log: the report's public id.</summary>
    private string? _guardSubject;

    /// <summary>The fields as SQL is to read them: Ready stored fields as their c_{fid} stand-ins, translated formulas as their
    /// SQL-expression stand-ins. The projectors always get the original fields.</summary>
    private IReadOnlyList<AppField> SqlFields(IReadOnlyList<AppField> fields) =>
        RuntimeCache.RuntimeCacheValues.Substitute(SqlFormulaFields.Substitute(MaterializedReadFields.Substitute(fields, _readyFieldIds), _sqlFormulaFields), _runtimeReady);
    private readonly IServerTiming _timing;

    private static async Task<App?> WrapApp(Task<App> task) => await task;

    /// <summary>Awaits <paramref name="task"/> and records how long it took as a Server-Timing step.</summary>
    private async Task<T> Timed<T>(string step, Task<T> task)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return await task; }
        finally { _timing.Add(step, System.Diagnostics.Stopwatch.GetElapsedTime(start)); }
    }

    public RunReportQueryHandler(
        IReportRepository reportRepo,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IRolePermissionEnforcer enforcer,
        IUserRepository userRepo,
        IFormulaProjector formulaProjector,
        Relationships.IRelationalProjector relationalProjector,
        IAzureSearchService searchService,
        IAppUserRepository appUserRepo,
        IQueryContext queryContext,
        ILogger<RunReportQueryHandler> logger,
        IAppRepository? appRepo = null,
        ISearchOutbox? searchOutbox = null,
        ISearchFieldJobs? searchFieldJobs = null,
        IServerTiming? serverTiming = null,
        Compute.IMaterializedFieldState? materialized = null,
        IRelationshipRepository? relRepo = null,
        IMetadataCache? cache = null,
        IReportWorkerFactory? summaryWorkers = null,
        Microsoft.Extensions.Options.IOptions<Common.Configurations.ReportSummaryOptions>? summaryOptions = null,
        ISummaryResourceMonitor? summaryMonitor = null,
        RuntimeCache.IRuntimeFieldCacheStore? runtimeCache = null,
        RuntimeCache.IRuntimeCacheQueue? runtimeQueue = null,
        Microsoft.Extensions.Options.IOptions<Common.Configurations.ReportCountOptions>? countOptions = null,
        IQueryPlanGuard? queryGuard = null)
    {
        _queryGuard = queryGuard;
        _countOptions = countOptions?.Value;
        _summaryWorkers = summaryWorkers;
        _summaryOptions = summaryOptions?.Value;
        _summaryMonitor = summaryMonitor;
        _cache = cache;
        _materialized = materialized;
        _runtimeCache = runtimeCache;
        _runtimeQueue = runtimeQueue;
        _relRepo = relRepo;
        _timing = serverTiming ?? NoServerTiming.Instance;
        _searchOutbox = searchOutbox;
        _searchFieldJobs = searchFieldJobs;
        _reportRepo = reportRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _enforcer = enforcer;
        _userRepo = userRepo;
        _formulaProjector = formulaProjector;
        _relationalProjector = relationalProjector;
        _searchService = searchService;
        _appUserRepo = appUserRepo;
        _queryContext = queryContext;
        _logger = logger;
        _appRepo = appRepo;
    }

    public async Task<PagedReportRunResult> HandleAsync(RunReportQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);

        var report = await Timed("report", _reportRepo.GetVisibleReportAsync(query.ReportPublicId, ct))
            ?? throw new NotFoundException("Report", query.ReportPublicId);
        var table = await Timed("table", _tableRepo.GetByIdAsync(report.AppTableId, ct));

        // The app, the table's fields and the user's app permissions don't depend on each other, so they are fetched together;
        // the access rules need the fields and run as soon as those are in.
        var appTask = _appRepo != null ? Timed<App?>("app", WrapApp(_appRepo.GetByIdAsync(table.AppId, ct))) : Task.FromResult<App?>(null);
        var fieldsTask = Timed("fields", _fieldRepo.ListByTableAsync(table.Id, ct));
        var allFields = await fieldsTask;
        var accessTask = Timed("access", _enforcer.GetTableAccessAsync(table, allFields, ct));
        await Task.WhenAll(appTask, accessTask);
        var app = appTask.Result;

        // Runtime field cache (P7): a report whose filter / group fields are still being cached answers "preparing" at once (HTTP 202);
        // the client shows "please wait" and asks again. Never waits for a failed or never-started build (see RuntimeReportReadiness).
        if (_runtimeCache is not null && _runtimeQueue is not null && _materialized is not null
            && await RuntimeCache.RuntimeReportReadiness.PreparingPercentAsync(report, table, allFields, _queryContext.TenantId, _queryContext.UserId,
                   _materialized, _runtimeCache, _runtimeQueue, ct) is int preparing)
            return new PagedReportRunResult { PreparingPercent = preparing, Page = Math.Max(1, query.Page), PageSize = pageSize };
        var isAppEncrypted = app?.IsEncrypted ?? false;
        var access = accessTask.Result;
        // Doc 23 §3, measure only: how often the very same question (user, report definition, every run parameter) comes again within 60 s.
        // That rate decides whether a result cache is worth building; nothing is cached here.
        CacheMetrics.ReportRun(report.ReportType ?? "Table", isAppEncrypted, ReportRepeatProbe.IsRepeat(QuestionHash(query, report)));
        // Data Permissions alone decide what a report returns: with View records = None on the table the user gets nothing —
        // no rows, no counts, no totals — whatever builder permissions (Create / Update Reports) they hold. The former
        // "masked builder preview" exception (aggregates of records the user may not see) was removed on purpose.
        const bool isMaskedPreview = false;

        if (!access.CanView)
            return new PagedReportRunResult { Page = page, PageSize = pageSize };

        var definition = JsonSerializer.Deserialize<ReportDefinition>(report.Definition) ?? new ReportDefinition();
        // Totals/grouping that no longer fit a field whose type was changed are skipped (Change Type).
        PowerBase.Application.Fields.TypeConversion.ReportDefinitionTypeSanitizer.Apply(definition, allFields);

        // The report's own formulas become virtual (reserved-Fid) fields, visible to every viewer, so the columns / filter /
        // sort / group-by / aggregation code below treats them like any Formula field.
        var reportFormulaFields = ReportFormulaFields.Build(definition.ReportFormulas, table.Id);
        if (reportFormulaFields.Count > 0)
        {
            allFields = [.. allFields, .. reportFormulaFields];
            access = ReportFormulaFields.WithVisible(access, reportFormulaFields);
        }

        // Enforce the report's Dynamic Filter configuration server-side: when DynamicFilterType
        // is "Custom", only the fields the report designer picked may be used as a runtime
        // dynamic filter — previously this was a UI-only hint (any filterable field worked
        // regardless of the saved config). Silently drop disallowed params (same "silent
        // intersection" behavior the Columns restriction already uses below) rather than 400ing,
        // since a stale client could otherwise break entirely on a report whose Custom field set
        // was narrowed after the client loaded it.
        var effectiveRuntimeFilters = FilterRuntimeFiltersByDynamicFilterConfig(definition, query.RuntimeFilters);

        // The report's saved filter tree with the runtime (Advanced builder / per-column) filter tree AND'd on top,
        // every "ask the user" answer, User-field and relative-date value already resolved.
        var filterTree = await Timed("filter", BuildFilterTreeAsync(definition, query, table, allFields, ct));

        // Table reports: TableSortGroup (Phase 1's unified Sort+Group list) supersedes the legacy
        // single-field GroupByFieldId + SortFields when non-empty — derive both the sort order
        // and the effective group field from it. Reports saved before this existed have an empty
        // TableSortGroup and fall through to the legacy fields below unchanged.
        var tableSortGroupLevel = report.ReportType == "Table"
            ? definition.TableSortGroup.FirstOrDefault(l => l.IsGroup)
            : null;

        // Resolve sort fields — support legacy SortFieldId/SortDesc. A runtime sort (ad-hoc,
        // not persisted — the reference design's header-click sort) replaces the saved sort
        // outright rather than combining with it, matching single-column sort UX.
        IReadOnlyList<SortSpec> sortFields = query.RuntimeSortFieldId.HasValue
            ? [new SortSpec { FieldId = query.RuntimeSortFieldId.Value, Desc = query.RuntimeSortDesc }]
            : (report.ReportType == "Table" && definition.TableSortGroup.Count > 0
                ? definition.TableSortGroup.Select(l => new SortSpec { FieldId = l.FieldId, Desc = l.Desc }).ToList()
                : (definition.SortFields.Count > 0
                    ? definition.SortFields
                    : (definition.SortFieldId.HasValue
                        ? [new SortSpec { FieldId = definition.SortFieldId.Value, Desc = definition.SortDesc }]
                        : [])));

        // A runtime field (never stored) cannot be sorted on (runtime field cache plan, D2 / D6): its sort is dropped silently — a saved
        // one and a header click alike. Grouping on it is still allowed (added below).
        if (report.ReportType == "Table" && _materialized is not null && sortFields.Count > 0)
            sortFields = RuntimeCache.RuntimeSortRule.Without(sortFields,
                RuntimeCache.RuntimeSortRule.Keys(allFields, await _materialized.RuntimeFieldIdsAsync(ct)));

        // Runtime grouping (ad-hoc, not persisted — the per-column kebab menu) overrides both the
        // TableSortGroup-derived group level and the legacy saved GroupByFieldId; ClearGrouping
        // explicitly drops it even if the report has one saved.
        var effectiveGroupByFieldId = query.ClearGrouping ? null : (query.RuntimeGroupByFieldId ?? tableSortGroupLevel?.FieldId ?? definition.GroupByFieldId);
        var effectiveGroupByDesc = query.RuntimeGroupByFieldId.HasValue ? query.RuntimeGroupByDesc : (tableSortGroupLevel?.Desc ?? definition.GroupByDescending);

        // For grouped Table reports: prepend group field as primary sort key so records
        // of the same group are contiguous — the frontend groups the flat result visually.
        if (report.ReportType != "Summary" && effectiveGroupByFieldId.HasValue)
        {
            var gfId = effectiveGroupByFieldId.Value;
            var list = sortFields.ToList();
            if (list.Count == 0 || list[0].FieldId != gfId)
            {
                var without = list.Where(s => s.FieldId != gfId).ToList();
                sortFields = new[] { new SortSpec { FieldId = gfId, Desc = effectiveGroupByDesc } }
                    .Concat(without)
                    .ToArray();
            }
        }

        if (report.ReportType is "Summary" or "Chart")
        {
            // Summary and chart reports are heavy reads that may be a second behind: they may use the read replica (when it is on).
            using var replicaScope = Common.ReadReplicaScope.Begin(Common.ReadReplicaLane.Interactive);
            var summary = await RunSummaryAsync(table, allFields, access, definition, page, pageSize, query.QuickSearch, effectiveRuntimeFilters, filterTree, isMaskedPreview, ct,
                pageGroups: query.PageSummary && report.ReportType == "Summary",
                sortKey: query.SummarySortKey, sortDesc: query.SummarySortDesc);
            // Apply the same result cache eligibility as for Table reports.
            summary.MayCacheResult = !isMaskedPreview && !summary.IsDataMasked && summary.PreparingPercent is null;
            summary.CanPrefetchPages = query.PageSummary && report.ReportType == "Summary";
            return summary;
        }

        _skipCount = query.SkipCount;
        _skipTotals = query.SkipTotals;
        _guardSubject = report.PublicId.ToString();
        var tableResult = await RunTableAsync(table, allFields, access, definition, page, pageSize, filterTree, sortFields,
            effectiveRuntimeFilters, query.QuickSearch, query.QuickSearchFieldIds, query.QuickSearchExact, isMaskedPreview, isAppEncrypted, ct);
        // Every Table answer may be shared through the report result cache (Redis, ≤ 60 s) — product decision, no encryption guard.
        // The key (tenant, user, every permission/metadata version, the question) is built by the cache itself.
        tableResult.MayCacheResult = !isMaskedPreview && !tableResult.IsDataMasked && tableResult.PreparingPercent is null;
        tableResult.CanPrefetchPages = true;
        return tableResult;
    }

    /// <summary>Saved filter tree (legacy flat Filters list supported) with the runtime filter tree AND'd on top; the
    /// "ask the user" answers, User-field and relative-date values are resolved. Role ViewFilter, dynamic and quick-search
    /// filters are merged in by the caller.</summary>
    private async Task<FilterGroup?> BuildFilterTreeAsync(
        ReportDefinition definition, RunReportQuery query, AppTable table, IReadOnlyList<AppField> allFields, CancellationToken ct)
    {
        // Resolve filter tree — support legacy flat Filters list
        // A saved empty group (e.g. left behind after removing the last Static Filter) is "no filter", same as null.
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

        // "<ask the user>" answers are substituted directly into the saved tree's own leaf
        // positions FIRST — before the User/Date resolvers below, so an answer that's itself a
        // picked user's Guid or a relative date tier gets picked up by them exactly like any other
        // literal value. Preserves the saved tree's exact AND/OR structure (see
        // ResolveAskAnswers's doc comment for why this can't be a separate AND'd-on-top group).
        filterTree = ResolveAskAnswers(filterTree, query.AskAnswers, []);

        // "is the current user" AND literal User/MultiUser picker values both need resolving to
        // the plain long core.[User].Id the column actually stores before this tree reaches the
        // SQL builder — see ResolveUserFieldValuesAsync's doc comment for the full reasoning.
        var userFieldLookup = allFields.Where(f => f.Fid.HasValue).ToDictionary(f => (long)f.Fid!.Value);
        filterTree = await ResolveUserFieldValuesAsync(filterTree, userFieldLookup, _queryContext.UserId, new Dictionary<Guid, long>(), _userRepo, ct, _appUserRepo, table.AppId, _queryContext.UserEmail, _queryContext.UserName);

        // Date fields' relative value-mode tiers (today/yesterday/tomorrow/N days in the past or
        // future) must resolve to an actual date freshly EVERY time the report runs, not once at
        // save time — so this can't be done client-side when the filter is saved. See
        // ResolveDateValueModeConditions's doc comment for the "today" anchor caveat.
        // "Today" and "on this day" are the app's: its zone (UTC unless the app chose one) decides which day it is and where a day starts.
        var appZone = _appRepo is null
            ? TimeZoneInfo.Utc
            : PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc((await _appRepo.GetByIdAsync(table.AppId, ct)).TimeZoneId);
        filterTree = ResolveDateValueModeConditions(filterTree, appZone, userFieldLookup);

        // Runtime filter tree (Advanced builder / per-column filters / the "ask the user"
        // prompt's answers — see table-report-view.component.ts's buildRuntimeFilterTree()),
        // AND'd on top of the saved tree — role ViewFilter and dynamic/quick-search filters are
        // merged in further down (RunTableAsync) / below (RunSummaryAsync). Needs the SAME
        // User-field-Guid and Date-relative-tier resolution as the saved tree above, for the same
        // reason: an "ask the user" answer for a User field arrives here, not in `filterTree`.
        //
        // This was reverted once before, when it appeared to "break" a working ask-flow test —
        // that was because the underlying record data itself held the wrong (Guid) value at the
        // time (the write-path bug fixed in RecordWriteService/CreateRecordCommandHandler), so
        // the *unresolved* raw Guid from the picker was accidentally matching the *also-wrong*
        // stored Guid. Now that the write path stores the correct long id, leaving this
        // unresolved is what's actually broken (confirmed: identical saved-vs-ask-prompt filters
        // against the same now-correct data — saved matches, ask doesn't, until this runs).
        if (query.RuntimeFilterTree is { Nodes.Count: > 0 })
        {
            var resolvedRuntimeTree = await ResolveUserFieldValuesAsync(query.RuntimeFilterTree, userFieldLookup, _queryContext.UserId, new Dictionary<Guid, long>(), _userRepo, ct, _appUserRepo, table.AppId, _queryContext.UserEmail, _queryContext.UserName);
            resolvedRuntimeTree = ResolveDateValueModeConditions(resolvedRuntimeTree, appZone, userFieldLookup);
            filterTree = filterTree == null
                ? resolvedRuntimeTree
                : new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = filterTree }, new FilterNode { Group = resolvedRuntimeTree }] };
        }

        return filterTree;
    }

    /// <summary>What a background "Delete these records" job needs to walk the report's matches by Id with plain SQL:
    /// the report's filters plus the role's View and Modify rules as ONE SQL filter tree. Null when the report can't
    /// be answered that way (not a Table report, quick search, a filter on a computed/encrypted field, a role rule on a
    /// computed field) — the caller then falls back to running the report page by page.</summary>
    public async Task<ReportDeleteScope?> ResolveDeleteScopeAsync(RunReportQuery query, CancellationToken ct = default)
    {
        var report = await _reportRepo.GetVisibleReportAsync(query.ReportPublicId, ct)
            ?? throw new NotFoundException("Report", query.ReportPublicId);
        if (report.ReportType != "Table" || !string.IsNullOrWhiteSpace(query.QuickSearch)) return null;

        var table = await _tableRepo.GetByIdAsync(report.AppTableId, ct);
        var app = _appRepo != null ? await _appRepo.GetByIdAsync(table.AppId, ct) : null;
        var isAppEncrypted = app?.IsEncrypted ?? false;
        var allFields = await _fieldRepo.ListByTableAsync(table.Id, ct);
        var access = await _enforcer.GetTableAccessAsync(table, allFields, ct);
        if (!access.CanView) return null;

        var definition = JsonSerializer.Deserialize<ReportDefinition>(report.Definition) ?? new ReportDefinition();
        var reportFormulaFields = ReportFormulaFields.Build(definition.ReportFormulas, table.Id);
        if (reportFormulaFields.Count > 0) allFields = [.. allFields, .. reportFormulaFields];
        var runtimeFilters = FilterRuntimeFiltersByDynamicFilterConfig(definition, query.RuntimeFilters);
        var tree = await BuildFilterTreeAsync(definition, query, table, allFields, ct);
        tree = MergeRuntimeFilters(tree, allFields, runtimeFilters);

        FilterGroup? And(FilterGroup? left, FilterGroup? right) =>
            left == null ? right
            : right == null ? left
            : new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = left }, new FilterNode { Group = right }] };

        // Same rules RecordModifyGuard enforces on a delete: View rules AND Modify rules.
        tree = And(tree, access.ViewFilter);
        if (!access.Unrestricted) tree = And(tree, access.ModifyFilter);

        var formulaFids = allFields
            .Where(f => (f.Fid.HasValue && FormulaTypeMap.IsComputedField(f.TypeCode, f.Settings)) ||
                        (f.Fid.HasValue && Relationships.EncryptedRowFilter.IsEncrypted(f, isAppEncrypted)))
            .Select(f => (long)f.Fid!.Value)
            .ToHashSet();
        if (FormulaFilterSorter.TreeContainsFormulaField(tree, formulaFids)) return null;

        var restrictToCreatedBy = access.RestrictToCreatedBy
            ?? (!access.Unrestricted && access.ModifyScope == Domain.Constants.RecordScopes.OwnRecords ? _queryContext.UserId : null);
        return new ReportDeleteScope(table, allFields, access, tree, restrictToCreatedBy);
    }

    private async Task<PagedReportRunResult> RunTableAsync(
        AppTable table,
        IReadOnlyList<AppField> allFields,
        TableAccessContext access,
        ReportDefinition definition,
        int page, int pageSize,
        FilterGroup? filterTree,
        IReadOnlyList<SortSpec> sortFields,
        IReadOnlyList<(long FieldId, string Value, string? SubField)>? runtimeFilters,
        string? quickSearch,
        IReadOnlyList<long>? quickSearchFieldIds,
        bool quickSearchExact,
        bool isMaskedPreview,
        bool isAppEncrypted,
        CancellationToken ct)
    {
        // Intersect report columns with fields the role can see (drop None-access fields)
        var visibleFieldIds = access.VisibleFields.Where(f => f.Fid.HasValue).Select(f => (long)f.Fid!.Value).ToHashSet();
        var selectedFields = await Timed("columns", ReportColumnResolver.ResolveAsync(definition, allFields, visibleFieldIds, _reportRepo, table.PublicId, ct));
        // A field hidden by Data Permissions (Field access = None) is hidden from the DATA, not removed from the report: its column is
        // still listed (below), but only selectedFields are ever read, so it has no value in any row.
        var displayFields = access.Unrestricted ? selectedFields
            : await ReportColumnResolver.ResolveAsync(definition, allFields,
                allFields.Where(f => f.Fid.HasValue).Select(f => (long)f.Fid!.Value).ToHashSet(), _reportRepo, table.PublicId, ct);

        // Custom columns with nothing that can be shown: Quickbase's "Report not available" — no columns, no rows.
        if (selectedFields.Count == 0 && displayFields.Count == 0)
            return new PagedReportRunResult { Page = page, PageSize = pageSize, NoColumnsAvailable = true };

        // Merge role record filter into the report's filter tree.
        // NOTE: ViewFilter is intentionally merged BEFORE runtime filters but we must track it
        // separately so the AI Search path (OData filter below) only receives user-applied filters —
        // not role-enforcement conditions. Role filters always go through SQL to guarantee correctness
        // regardless of AI Search index freshness.
        // We keep the merged filterTree for OData path (user filters only) and merge ViewFilter into
        // the final SQL tree after AI Search resolves its ID set.
        var userFilterTree = filterTree; // filterTree at this point = report save + runtime, no ViewFilter yet

        // Merge runtime filters (dynamic/quick-search) into the user filter tree
        userFilterTree = MergeRuntimeFilters(userFilterTree, allFields, runtimeFilters);

        // A Reference is filtered by what its grid shows — its parent's key (Program ID), or the original text an unlinked
        // row kept — not by the Record ID# its column stores. The key is read through stand-in lookups the SQL layer compiles.
        if (_relRepo is not null && ReferenceKeys.AnyReference(allFields, SummaryEncryptionGuard.ConditionFieldIds(userFilterTree)))
        {
            var referenceKeys = await Timed("referencekeys", _cache is not null
                ? _cache.GetOrAddAsync<IReadOnlyDictionary<long, AppField>>(
                    _queryContext.TenantId, MetadataCacheGroups.Relationships, $"refkeys:{table.Id}",
                    () => ReferenceKeys.LoadAsync(table.Id, allFields, _relRepo, _tableRepo, _fieldRepo, ct))
                : ReferenceKeys.LoadAsync(table.Id, allFields, _relRepo, _tableRepo, _fieldRepo, ct));
            if (ReferenceDisplayFilter.Rewrite(userFilterTree, allFields, referenceKeys) is { } display)
            {
                userFilterTree = display.Tree;
                if (display.StandIns.Count > 0) allFields = [.. allFields, .. display.StandIns];
            }
        }

        // A condition on a formula whose value depends on the viewer only (UserToEmail(User())…) is answered once here and becomes
        // plain SQL (runtime field cache plan, P4): no in-memory read of every record for it. Role filters keep today's path.
        userFilterTree = FoldUserConstants(userFilterTree, allFields, table);

        var columns = displayFields.Select(f => new ReportColumnInfo
        {
            FieldId = f.Fid.HasValue ? (long)f.Fid.Value : f.Id,
            Key = (f.Fid.HasValue ? (long)f.Fid.Value : f.Id).ToString(),
            Name = string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label,
            TypeCode = f.TypeCode,
            ResultTypeCode = RelationshipTypeLabel.IsTagged(f.TypeCode) ? RelationshipTypeLabel.ValueType(f.TypeCode, f.Settings) : null,
        }).ToList();

        // Determine which field IDs are formula (compute-on-read, no physical column)
        // OR are encrypted, so we must filter/sort them in memory instead of SQL.
        var formulaFids = allFields
            .Where(f => (f.Fid.HasValue && FormulaTypeMap.IsComputedField(f.TypeCode, f.Settings)) || 
                        (f.Fid.HasValue && Relationships.EncryptedRowFilter.IsEncrypted(f, isAppEncrypted)))
            .Select(f => (long)f.Fid!.Value)
            .ToHashSet();

        // All computed fields; those indexed in AI Search (via SearchIndexedFieldsAsync or IsInSearchIndex) are subtracted below via notInSearchFids.
        var computedFids = allFields
            .Where(f => f.Fid.HasValue && FormulaTypeMap.IsComputedField(f.TypeCode, f.Settings))
            .Select(f => (long)f.Fid!.Value)
            .ToHashSet();

        // A Lookup of a stored, unencrypted parent field is read in SQL — the parent column, through the row's reference —
        // so filtering or sorting on it covers every record instead of the first InMemoryReadLimit.Rows read into memory.
        // Only the lookups this run filters or sorts on are checked. They stay in computedFids: the search index has none.
        var sqlLookupFids = await Timed("lookupfids", SqlReadableLookupFidsAsync(table, allFields, isAppEncrypted,
            SummaryEncryptionGuard.ConditionFieldIds(userFilterTree)
                .Concat(SummaryEncryptionGuard.ConditionFieldIds(access.ViewFilter))
                .Concat(sortFields.Select(s => s.FieldId)), ct));
        if (sqlLookupFids is not null) formulaFids.ExceptWith(sqlLookupFids);

        // A Lookup / Summary whose stored column c_{fid} is Ready (design section 7) is sorted, filtered, counted and totalled in SQL
        // through that column — every record, no InMemoryReadLimit — while the value shown is still worked out as before. Anything not
        // Ready (building, failed, never stored, compute switched off for the tenant) keeps today's path. They stay in computedFids:
        // the search index has no value for them (Phase 5).
        _readyFieldIds = _materialized is null ? new HashSet<long>() : await Timed("stored", _materialized.ReadyFieldIdsAsync(ct));
        var storedFids = MaterializedReadFields.ReadyFids(allFields, _readyFieldIds);
        formulaFids.ExceptWith(storedFids);

        // A runtime field (never stored) whose background cache is Ready for this viewer is filtered and counted in SQL through
        // rt.RuntimeFieldValue (runtime field cache plan, P5) instead of being worked out in memory for every record. Off unless
        // RuntimeCache:Enabled. The value shown is still worked out by the projectors.
        _runtimeReady = _runtimeCache is null ? new Dictionary<int, long>() : await Timed("runtimecache", _runtimeCache.ReadyFieldsAsync(table.Id, _queryContext.UserId, ct));
        formulaFids.ExceptWith(_runtimeReady.Keys.Select(fid => (long)fid));

        // A Number formula SQL computes exactly ([Amount] * 1.18, [Qty] * [Price] - [Discount], …) is filtered, sorted, counted and
        // totalled in SQL through its expression — every record, in the database — instead of being worked out in memory for every row.
        // A Ready stored one keeps its stored column (indexed). The shown value is still worked out by the projector.
        _sqlFormulaFields = SqlFormulaFields.Build(allFields, isAppEncrypted, _readyFieldIds);
        formulaFids.ExceptWith(SqlFormulaFields.Fids(_sqlFormulaFields));

        var hasFormulaFilters = FormulaFilterSorter.TreeContainsFormulaField(userFilterTree, formulaFids);
        var hasFormulaSorts   = sortFields.Any(s => formulaFids.Contains(s.FieldId));

        // Plan D3 ("use AI while AI can answer"): a stored Lookup / Summary / Formula whose values are fully in the search index (Ready,
        // and the index holds this very version) is filtered — and, when every value round-trips through a double (SearchExact), sorted —
        // in the index, through the same stand-in of its value type the indexer wrote. The search-side builders get these lists; SQL and
        // the projectors keep their own. Records the index is behind on are still re-checked in SQL (IndexLag), and a field job
        // rewriting the field stops it (FieldsBeingRewritten), exactly as for a plain field.
        // DataProviders:ComputedFields = Sql: none of them counts as being in the index. Their filters and sorts stay in SQL / memory, and their
        // values are read from SQL, while the report's own page, plain-field filters and quick search still use the index (ReportGrid etc.).
        var computedFromIndex = _searchService.UsesAzureAi(DataFeature.ComputedFields);
        IReadOnlyDictionary<long, bool> inSearch = !computedFromIndex
            ? new Dictionary<long, bool>()
            : _materialized is not null
                ? await Timed("insearch", _materialized.SearchIndexedFieldsAsync(ct))
                : allFields.Where(f => f.IsInSearchIndex).ToDictionary(f => f.Id, f => f.SearchExact);
        var searchFilterFields = PowerBase.Application.Search.SearchIndexedFields.For(allFields, inSearch);
        var searchSortFields = PowerBase.Application.Search.SearchIndexedFields.For(allFields, inSearch, forSort: true);
        // The computed fields the index has no value for: a condition on one keeps the whole question in SQL / memory.
        var notInSearchFids = computedFids.Except(PowerBase.Application.Search.SearchIndexedFields.Fids(allFields, inSearch)).ToHashSet();

        var searchOrderBy = BuildSearchOrderBy(sortFields, searchSortFields, computedFromIndex);
        var canSortInSearch = sortFields.Count == 0 || searchOrderBy != null;
        var hasSearchableFields = allFields.Any(f => f.IsSearchable || f.IsFilterable);

        // SOLUTION 1: Fast Azure AI Search paged execution for large tables.
        // If grid search is enabled and sorting or filtering involves encrypted fields (which are indexed as plaintext in AI Search)
        // or user filters / quick search, execute the paging and sorting directly in Azure AI Search.
        // Merge ViewFilter into effective filter for AI Search verification
        FilterGroup? effectiveFilterTree = userFilterTree;
        if (access.ViewFilter != null)
        {
            effectiveFilterTree = effectiveFilterTree == null
                ? access.ViewFilter
                : new FilterGroup
                {
                    Logic = "and",
                    Nodes = [new FilterNode { Group = effectiveFilterTree }, new FilterNode { Group = access.ViewFilter }]
                };
        }

        var canExpressEffectiveFilter = effectiveFilterTree == null || OData.ODataFilterBuilder.CanExpress(effectiveFilterTree, searchFilterFields);

        // Columns that opted into a Total/Average row — aggregated over ALL matching records, never just a page.
        var totalCols = definition.HideTotals || isMaskedPreview
            ? new List<AppField>()
            : selectedFields.Where(WantsTotals).ToList();

        // AI Search only hands back a page of matches, so the fast path works out totals in SQL over the same filter. A
        // quick search, or a filter on an encrypted / calculated field, can't be repeated in SQL: such a report with totals
        // takes the standard pipeline below instead, which totals exactly what it matched.
        var totalsExpressibleInSql = string.IsNullOrWhiteSpace(quickSearch)
            && !FormulaFilterSorter.TreeContainsFormulaField(effectiveFilterTree, formulaFids);

        // SOLUTION 1: Fast Azure AI Search paged execution for large tables.
        // If grid search is enabled and sorting or filtering involves encrypted fields (which are indexed as plaintext in AI Search)
        // or user filters / quick search, execute the paging and sorting directly in Azure AI Search.
        // Security requirement: Role ViewFilter must be fully expressible in AI Search, and RestrictToCreatedBy must not be present
        // (CreatedBy is not indexed in AI Search; queries with RestrictToCreatedBy execute via SQL).
        // The index answers a quick search from the free-text field of every searchable field: an exact match, or a search limited to
        // some fields (a dashboard Search widget), is a different question that only SQL answers.
        var quickSearchFitsIndex = string.IsNullOrWhiteSpace(quickSearch)
            || (!quickSearchExact && quickSearchFieldIds is not { Count: > 0 });

        // Field-level permissions: a quick search may only match in fields this role can see (a match in a hidden field would tell what it
        // holds). The index's free-text field holds every Searchable field, so for a role that cannot see one of them the index alone
        // cannot tell where a record matched: its matches are re-checked in SQL against the visible fields, and it never pages the report.
        var visibleKeys = (access.Unrestricted ? allFields : access.VisibleFields).Select(f => f.Fid.HasValue ? (long)f.Fid.Value : f.Id).ToHashSet();
        var roleHidesSearchableText = allFields.Any(f => f.IsSearchable && !visibleKeys.Contains(f.Fid.HasValue ? (long)f.Fid.Value : f.Id));

        var hasAiTrigger = effectiveFilterTree != null || !string.IsNullOrWhiteSpace(quickSearch) || hasFormulaSorts || hasFormulaFilters || isAppEncrypted;
        var shouldTryFastAiPaging = _searchService.UsesAzureAi(DataFeature.ReportGrid)
            && hasSearchableFields
            && canExpressEffectiveFilter
            && canSortInSearch
            && quickSearchFitsIndex
            // The page's quick search text goes to the index with the rest of the question, so DataProviders:QuickSearch = Sql keeps such a run in SQL.
            && (string.IsNullOrWhiteSpace(quickSearch) || _searchService.UsesAzureAi(DataFeature.QuickSearch))
            && (string.IsNullOrWhiteSpace(quickSearch) || !roleHidesSearchableText)
            && !access.RestrictToCreatedBy.HasValue
            && !FormulaFilterSorter.TreeContainsFormulaField(userFilterTree, notInSearchFids)
            // The role filter is re-checked on the page in memory, from the rows SQL read: no computed field there (as before).
            && !FormulaFilterSorter.TreeContainsFormulaField(access.ViewFilter, computedFids)
            && (totalCols.Count == 0 || totalsExpressibleInSql);

        // Issue 2: Newly created rows indexing latency check.
        // Which records the index may not show yet: every change whose outbox row the indexer has not confirmed (written in the same
        // transaction as the change, removed once the record is indexed, so this holds however far behind the indexer is), plus the
        // records changed within the index's refresh delay. Asked once, and used by every place below that would ask the index (the
        // fast path, the quick search and the filter pre-search alike). Without an outbox to ask, any change in the last 15 seconds
        // sends the whole question to SQL, as before.
        IndexLag? indexLag = null;
        // Set once an index call of this run itself failed (the service answered with an error, not SQL or the hydration after it): the quick
        // search and the filter pre-search below then go straight to SQL instead of sending the same failing question to the index again.
        var aiFailedThisRun = false;
        async Task<T> AiCallAsync<T>(Func<Task<T>> call)
        {
            try { return await call(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { aiFailedThisRun = true; throw; }
        }
        async Task<IndexLag> IndexLagAsync()
        {
            if (indexLag != null) return indexLag;
            var lag = await RecordLagAsync();
            var (rewriting, textRewriting) = await FieldsBeingRewrittenAsync();
            return indexLag = rewriting.Count == 0 ? lag : lag with { FieldsBeingRewritten = rewriting, TextBeingRewritten = textRewriting };
        }

        async Task<IndexLag> RecordLagAsync()
        {
            try
            {
                var pending = _searchOutbox == null ? null : await _searchOutbox.ListPendingRecordsAsync(table.Id, IndexLagRecheckLimit, ct);
                if (pending == null)
                {
                    var recentChanged = await _recordRepo.ListRecordsChangedSinceAsync(
                        table, DateTime.UtcNow.AddSeconds(-15), 0, long.MaxValue, 1, ct);
                    return recentChanged.Count > 0 ? IndexLag.Unknown : IndexLag.CaughtUp;
                }

                var justIndexed = await _recordRepo.ListRecordsChangedSinceAsync(
                    table, DateTime.UtcNow - IndexVisibilityDelay, 0, long.MaxValue, IndexLagRecheckLimit + 1, ct);
                if (pending.Count > IndexLagRecheckLimit || justIndexed.Count > IndexLagRecheckLimit)
                    return IndexLag.Unknown;

                var ids = justIndexed.Select(r => r.Id).ToHashSet();
                if (pending.Count > 0) ids.UnionWith(await _recordRepo.GetIdsByPublicIdsAsync(table, pending, ct));
                if (ids.Count > IndexLagRecheckLimit) return IndexLag.Unknown;

                // Parked changes (out of attempts): re-checked like pending ones while few fit next to them; with more, the index is used
                // as it is for those records (they wait for the daily sweep) rather than keeping the table off the index.
                var room = IndexLagRecheckLimit - ids.Count;
                var parked = await _searchOutbox!.ListParkedRecordsAsync(table.Id, room, ct);
                HashSet<long>? parkedIds = null;
                if (parked.Count > room)
                    _logger.LogWarning("[RunReport] Table {TableId} has more than {Room} search outbox records parked (out of attempts); the index is used as it is for them until the daily sweep re-drives them.",
                        table.Id, room);
                else if (parked.Count > 0)
                {
                    parkedIds = (await _recordRepo.GetIdsByPublicIdsAsync(table, parked, ct)).Where(id => !ids.Contains(id)).ToHashSet();
                    ids.UnionWith(parkedIds);
                }
                return new IndexLag(false, ids, ParkedIds: parkedIds);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Proceed if recent check is unavailable
                _logger.LogWarning(ex, "[RunReport] Could not tell how far the search index is behind table {TableId}; using it as is.", table.Id);
                return IndexLag.CaughtUp;
            }
        }

        // The fields a running field job is still writing into the index: the job's own field, and whoever owns a column it is emptying now.
        // A parked job (out of attempts) still counts for its own field — the index is incomplete for it — but not for quick search.
        async Task<(IReadOnlySet<long> Fids, bool TextRewriting)> FieldsBeingRewrittenAsync()
        {
            if (_searchFieldJobs == null) return (new HashSet<long>(), false);
            try
            {
                var jobs = await _searchFieldJobs.ListForTableAsync(table.Id, ct);
                var textRewriting = jobs.Any(j => !j.Parked);
                var fids = jobs.Select(j => j.FieldId).ToHashSet();
                foreach (var job in jobs.Where(j => !string.IsNullOrEmpty(j.Slot)))
                    foreach (var owner in allFields.Where(f => f.Fid.HasValue
                                 && (string.Equals(f.SearchSlot, job.Slot, StringComparison.OrdinalIgnoreCase)
                                     || string.Equals(f.SearchSlotEnd, job.Slot, StringComparison.OrdinalIgnoreCase))))
                        fids.Add(owner.Fid!.Value);
                return (fids, textRewriting);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[RunReport] Could not list the search field jobs of table {TableId}; using the index as is.", table.Id);
                return (new HashSet<long>(), false);
            }
        }

        // Why the fast path is off for this run, logged once (Information) so it shows in the deployed logs.
        string? fastPathBlocker = FastPathBlocker();
        string? FastPathBlocker()
        {
            if (!_searchService.UsesAzureAi(DataFeature.ReportGrid)) return "DataProviders:ReportGrid is Sql";
            if (!hasSearchableFields) return "no searchable/filterable field";
            if (!canExpressEffectiveFilter) return "filter cannot be expressed in the index";
            if (!canSortInSearch) return "sort field not sortable in the index";
            if (!quickSearchFitsIndex) return "exact or field-limited quick search";
            if (!string.IsNullOrWhiteSpace(quickSearch) && !_searchService.UsesAzureAi(DataFeature.QuickSearch)) return "DataProviders:QuickSearch is Sql";
            if (!string.IsNullOrWhiteSpace(quickSearch) && roleHidesSearchableText) return "quick search with a searchable field hidden from the role";
            if (access.RestrictToCreatedBy.HasValue) return "RestrictToCreatedBy (CreatedBy not in index)";
            if (FormulaFilterSorter.TreeContainsFormulaField(userFilterTree, notInSearchFids)) return "filter on a computed field not in the index";
            if (FormulaFilterSorter.TreeContainsFormulaField(access.ViewFilter, computedFids)) return "role filter on a computed field";
            if (totalCols.Count > 0 && !totalsExpressibleInSql) return "totals cannot be repeated in SQL";
            return null;
        }

        // The fast path pages and sorts in the index itself, so it can't take a SQL re-check of the records the index is behind on
        // (parked records excepted, see IndexLag.ParkedIds). A field job only stops it when the report filters, sorts or shows that field.
        if (shouldTryFastAiPaging)
        {
            var lag = await IndexLagAsync();
            if (lag.TooFarBehind) fastPathBlocker = "index too far behind (outbox pending or recent changes > " + IndexLagRecheckLimit + ")";
            else if (lag.MovingCount > 0) fastPathBlocker = $"{lag.MovingCount} record(s) not yet indexed";
            else if (!string.IsNullOrWhiteSpace(quickSearch) && lag.TextBeingRewritten) fastPathBlocker = "quick search while a field job is running";
            else if (lag.FieldsBeingRewritten is { Count: > 0 } rewriting)
            {
                var used = FieldsUsed(allFields, selectedFields, sortFields, userFilterTree, access.ViewFilter);
                var hit = allFields.Where(f => f.Fid.HasValue && (rewriting.Contains(f.Id) || rewriting.Contains(f.Fid.Value))
                                               && (used is null || used.Contains(f.Fid.Value)))
                                   .Select(f => (long)f.Fid!.Value).ToList();
                if (hit.Count > 0) fastPathBlocker = "field job not finished on used field(s) " + string.Join(",", hit);
            }
            if (fastPathBlocker == null && !await _searchService.IsHealthyAsync(ct)) fastPathBlocker = "search service unhealthy";
            if (fastPathBlocker != null) shouldTryFastAiPaging = false;
        }
        if (fastPathBlocker != null)
            _logger.LogInformation("[RunReport] Fast AI paging off for table {TableId}: {Blocker}", table.Id, fastPathBlocker);

        if (shouldTryFastAiPaging)
        {
            try
            {
                var odata = effectiveFilterTree != null ? OData.ODataFilterBuilder.Build(effectiveFilterTree, searchFilterFields) : null;
                var targetIndex = PowerBase.Application.Search.SearchSlotResolver.IsWideTable(allFields)
                    ? PowerBase.Application.Search.SearchSlotResolver.GetTableIndexName(table.Id)
                    : null;

                var fastUsed = FieldsUsed(allFields, selectedFields, sortFields, userFilterTree, access.ViewFilter);
                var fieldsToRead = FieldsToRead(allFields, fastUsed);
                var fieldsToProject = FieldsToProject(allFields, fastUsed);
                var fieldsForFormulas = FieldsForFormulas(allFields, fastUsed);
                var allFastTotalsInSql = totalCols.Count > 0 && !_skipTotals
                    && SqlFields(totalCols).All(c => c.Fid.HasValue && !PhysicalNaming.IsComputedTypeCode(c.TypeCode) && !c.IsEncrypted && !RuntimeCache.RuntimeCacheValues.IsStandIn(c));
                Task<(Dictionary<string, ColumnTotal> Totals, bool Incomplete)>? StartParallelTotals(long matches) =>
                    allFastTotalsInSql
                        ? Timed("totals", TotalsOverAllMatchesAsync(table, allFields, selectedFields, totalCols, effectiveFilterTree, null,
                            fitsInMemory: matches <= InMemoryReadLimit.Rows, sqlLookupFids, ct))
                        : null;

                // Hydrate as many fields as possible directly from Azure AI Search; only fetch missing fields dynamically from SQL.
                // Do not force unused system audit columns (CreatedOn/ModifiedOn/CreatedBy) into SQL when the report doesn't use them.
                var aiFieldsToRead = fastUsed == null
                    ? fieldsToRead
                    : fieldsToRead.Where(f => !f.IsSystem || (f.Fid.HasValue && fastUsed.Contains(f.Fid.Value))).ToList();
                var remainingProjectFieldsPreview = fieldsToProject
                    .Where(f => !(inSearch.TryGetValue(f.Id, out var ex) && ex && f.SearchExact))
                    .ToList();
                var needRecordId = remainingProjectFieldsPreview.Any(f => f.TypeCode is "Summary" or "Lookup" or "Reference" || PhysicalNaming.IsComputedTypeCode(f.TypeCode));
                var needAuditColumns = access.RestrictToCreatedBy.HasValue || aiFieldsToRead.Any(f => f.Fid is 1 or 2 or 4);
                var hydrationPlan = PowerBase.Application.Search.AiSearchRecordHydrator.Plan(
                    aiFieldsToRead, allFields, needRecordIdForRemainingProjections: needRecordId, needAuditColumns: needAuditColumns, inSearchComputed: inSearch);

                var aiDocResult = hydrationPlan.SelectSlots.Count > 0
                    ? await AiCallAsync(() => _searchService.SearchRecordsWithDocumentsPagedAsync(
                        _queryContext.TenantId, table.Id, quickSearch, odata, page, pageSize,
                        hydrationPlan.SelectSlots, searchOrderBy, targetIndex, ct))
                    : null;

                if (aiDocResult is null && !hasAiTrigger)
                {
                    // Plain unfiltered/unsorted report where doc hydration was unavailable: let standard SQL path run cleanly without id-only double-hop.
                }
                else
                {
                    long totalMatches;
                    Task<(Dictionary<string, ColumnTotal> Totals, bool Incomplete)>? parallelTotalsTask;
                    List<IReadOnlyDictionary<string, object?>> pagedRows;
                    List<Dictionary<long, object?>>? preHydratedSeeds = null;

                    if (aiDocResult is { } docRes)
                    {
                        if (docRes.TotalCount == 0 || docRes.Rows.Count == 0)
                            return new PagedReportRunResult { Page = page, PageSize = pageSize, Columns = columns, TotalCount = 0 };

                        totalMatches = docRes.TotalCount;
                        parallelTotalsTask = StartParallelTotals(totalMatches);
                        IReadOnlyList<IReadOnlyDictionary<string, object?>>? partialSqlRows = null;
                        if (hydrationPlan.NeedsSqlFetch)
                        {
                            var docIds = docRes.Rows.Select(r => r.PublicId).ToList();
                            partialSqlRows = await _recordRepo.ListColumnsByPublicIdsAsync(
                                table, hydrationPlan.MissingSqlFields, docIds,
                                hydrationPlan.NeedSqlRecordId, hydrationPlan.NeedSqlAuditColumns, ct);
                        }
                        (pagedRows, preHydratedSeeds) = PowerBase.Application.Search.AiSearchRecordHydrator.BuildRows(
                            hydrationPlan, docRes.Rows, partialSqlRows);
                    }
                    else
                    {
                        var (pagedIds, totalFromIds) = await AiCallAsync(() => _searchService.SearchRecordsPagedAsync(
                            _queryContext.TenantId, table.Id, quickSearch, odata, page, pageSize, searchOrderBy, targetIndex, ct));
                        totalMatches = totalFromIds;
                        if (totalMatches == 0 || pagedIds.Count == 0)
                            return new PagedReportRunResult { Page = page, PageSize = pageSize, Columns = columns, TotalCount = 0 };

                        parallelTotalsTask = StartParallelTotals(totalMatches);
                        pagedRows = (await _recordRepo.ListByPublicIdsAsync(table, fieldsToRead, pagedIds, ct)).ToList();
                    }

                    // If role ViewFilter or RestrictToCreatedBy applies, verify candidate page (defense in depth)
                    var keepIndices = Enumerable.Range(0, pagedRows.Count).ToList();
                    if (access.RestrictToCreatedBy.HasValue)
                    {
                        keepIndices = keepIndices.Where(idx => pagedRows[idx].TryGetValue("CreatedBy", out var cb) && cb != null && Convert.ToInt64(cb, CultureInfo.InvariantCulture) == access.RestrictToCreatedBy.Value).ToList();
                    }
                    if (access.ViewFilter != null)
                    {
                        keepIndices = keepIndices.Where(idx => PipelineFilterEvaluator.EvaluateFilterGroup(access.ViewFilter, ExtractFieldValuesByFid(pagedRows[idx], allFields), allFields)).ToList();
                    }
                    if (keepIndices.Count != pagedRows.Count)
                    {
                        pagedRows = keepIndices.Select(idx => pagedRows[idx]).ToList();
                        if (preHydratedSeeds != null) preHydratedSeeds = keepIndices.Select(idx => preHydratedSeeds[idx]).ToList();
                    }

                    if (pagedRows.Count == 0 && totalMatches > 0 && access.ViewFilter != null)
                    {
                        throw new InvalidOperationException("Fast AI Search returned candidates that failed post-retrieval role authorization; falling back to SQL.");
                    }

                    var preHydratedFids = preHydratedSeeds != null ? hydrationPlan.PreHydratedComputedFids : new HashSet<long>();
                    var remainingProjectFields = preHydratedFids.Count > 0
                        ? fieldsToProject.Where(f => !(f.Fid.HasValue && preHydratedFids.Contains(f.Fid.Value))).ToList()
                        : fieldsToProject;
                    var remainingFormulaFields = preHydratedFids.Count > 0
                        ? fieldsForFormulas.Where(f => !(f.Fid.HasValue && preHydratedFids.Contains(f.Fid.Value))).ToList()
                        : fieldsForFormulas;

                    var relationalRaw = remainingProjectFields.Any(f => f.TypeCode is "Reference" or "Lookup" or "Summary" || FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings))
                        ? await _relationalProjector.ProjectAsync(table, remainingProjectFields, pagedRows, ct)
                        : pagedRows.Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList();
                    var relational = Relationships.ReferenceOriginalFallback.Apply(allFields, pagedRows, relationalRaw);
                    if (preHydratedSeeds != null && preHydratedFids.Count > 0)
                    {
                        // Merge AI-hydrated Lookup/Summary/Formula values into relational map so any dependent unindexed formula can read them.
                        var mergedRelational = new List<IReadOnlyDictionary<long, object?>>(pagedRows.Count);
                        for (var i = 0; i < pagedRows.Count; i++)
                        {
                            var map = new Dictionary<long, object?>(relational[i]);
                            foreach (var kv in preHydratedSeeds[i]) map[kv.Key] = kv.Value;
                            mergedRelational.Add(map);
                        }
                        relational = mergedRelational;
                    }

                    var computedBase = remainingFormulaFields.Count > 0
                        ? _formulaProjector.Project(remainingFormulaFields, pagedRows, relational, table)
                        : pagedRows.Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList();
                    IReadOnlyList<IReadOnlyDictionary<long, object?>> computed;
                    if (preHydratedSeeds != null && preHydratedFids.Count > 0)
                    {
                        var mergedComputed = new List<IReadOnlyDictionary<long, object?>>(pagedRows.Count);
                        for (var i = 0; i < pagedRows.Count; i++)
                        {
                            var map = new Dictionary<long, object?>(computedBase[i]);
                            foreach (var kv in preHydratedSeeds[i]) map[kv.Key] = kv.Value;
                            mergedComputed.Add(map);
                        }
                        computed = mergedComputed;
                    }
                    else
                    {
                        computed = computedBase;
                    }
                    var userNames = await ResolveUserNamesAsync(pagedRows, allFields, _userRepo, ct, computed);
                    var itemsFast = pagedRows.Select((row, i) => RecordResult.FromRow(row, selectedFields, userNames, computed[i], tableFields: allFields)).ToList();
                    var totalFast = _skipCount ? -1 : (int)Math.Min(totalMatches, int.MaxValue);
                    if (!_skipCount && page == 1 && pagedRows.Count < pageSize && totalFast > pagedRows.Count)
                    {
                        totalFast = pagedRows.Count;
                    }

                    Dictionary<string, ColumnTotal> totalsFast;
                    bool totalsFastIncomplete;
                    if (_skipTotals && totalCols.Count > 0)
                    {
                        totalsFast = new Dictionary<string, ColumnTotal>();
                        totalsFastIncomplete = false;
                    }
                    else if (parallelTotalsTask != null)
                    {
                        (totalsFast, totalsFastIncomplete) = await parallelTotalsTask;
                    }
                    else if (totalCols.Count > 0)
                    {
                        (totalsFast, totalsFastIncomplete) = await TotalsOverAllMatchesAsync(table, allFields, selectedFields, totalCols, effectiveFilterTree, null,
                            fitsInMemory: totalMatches <= InMemoryReadLimit.Rows, sqlLookupFids, ct);
                    }
                    else
                    {
                        totalsFast = new Dictionary<string, ColumnTotal>();
                        totalsFastIncomplete = false;
                    }

                    return new PagedReportRunResult
                    {
                        Items = itemsFast,
                        Columns = columns,
                        TotalCount = totalFast,
                        Page = page,
                        PageSize = pageSize,
                        IsDataMasked = isMaskedPreview,
                        Totals = totalsFast,
                        TotalsIncomplete = totalsFastIncomplete,
                        TotalsSkipped = _skipTotals && totalCols.Count > 0,
                    };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[RunReport] Fast AI Search paged execution failed for table {TableId}. Falling back to standard pipeline.", table.Id);
            }
        }

        // Apply Quick Search across searchable text fields (OR) — restricted to
        // quickSearchFieldIds when given (a caller-specified subset, e.g. a dashboard Search
        // widget scoped to "Selected fields"), otherwise every IsSearchable text-ish field.
        // Whether the index may be asked a question whose answer is then completed in SQL: not when it is too far behind this table,
        // and, while it is behind on some records, only if SQL can re-check those records with <paramref name="recheck"/> (the same
        // condition, with nothing in it that has to be worked out in memory).
        async Task<bool> CanAskIndexAsync(FilterGroup? recheck)
        {
            var lag = await IndexLagAsync();
            if (lag.TooFarBehind) return false;
            return lag.PendingIds.Count == 0 || (recheck != null && !FormulaFilterSorter.TreeContainsFormulaField(recheck, formulaFids));
        }

        // How many ids the index may hand over: fewer while some records are re-checked, which share the SQL parameter budget.
        int IndexHandOverLimit(IndexLag lag) => lag.PendingIds.Count > 0 ? Math.Max(1, AiSearchMaxResults - 2 * IndexLagRecheckLimit) : AiSearchMaxResults;

        if (!string.IsNullOrWhiteSpace(quickSearch))
        {
            var hasSearchable = allFields.Any(f => f.IsSearchable);

            // The quick search as SQL asks it: the same fields the index searches (the Searchable ones, when the table has any), or the
            // caller's chosen fields, and only those this role can see. Used when the index is not, to re-check the records the index has
            // not caught up with, and to re-check the index's matches for a role that cannot see every Searchable field. A yes/no or
            // time-of-day field has no text either searches ("1" used to match every ticked box).
            var textFields = allFields
                .Where(f => (quickSearchFieldIds is { Count: > 0 } || !hasSearchable || f.IsSearchable) &&
                            visibleKeys.Contains(f.Fid.HasValue ? (long)f.Fid.Value : f.Id) &&
                            !f.IsHidden && !PhysicalNaming.IsComputedTypeCode(f.TypeCode) &&
                            !f.TypeCode.Equals("Boolean", StringComparison.OrdinalIgnoreCase) &&
                            !f.TypeCode.Equals("Time", StringComparison.OrdinalIgnoreCase) &&
                            !f.TypeCode.Equals("File", StringComparison.OrdinalIgnoreCase) &&
                            !f.TypeCode.Equals("Attachment", StringComparison.OrdinalIgnoreCase) &&
                            !f.TypeCode.Equals("Signature", StringComparison.OrdinalIgnoreCase) &&
                            !f.TypeCode.Equals("DateRange", StringComparison.OrdinalIgnoreCase) &&
                            !f.TypeCode.Equals("NumericRange", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (quickSearchFieldIds is { Count: > 0 })
            {
                var allowed = quickSearchFieldIds.ToHashSet();
                textFields = textFields.Where(f => allowed.Contains(f.Fid.HasValue ? (long)f.Fid.Value : f.Id)).ToList();
            }
            var searchOperator = quickSearchExact ? "eq" : "contains";
            FilterGroup? qsGroup = textFields.Count == 0 ? null : new FilterGroup
            {
                Logic = "or",
                Nodes = textFields.Select(f => new FilterNode
                {
                    Condition = new FilterCondition { FieldId = f.Fid.HasValue ? (long)f.Fid.Value : f.Id, Operator = searchOperator, Value = quickSearch }
                }).ToList()
            };

            // No field this role can see is searched: nothing can match (the search is not dropped, which would list every record).
            if (qsGroup == null)
                return new PagedReportRunResult { Page = page, PageSize = pageSize, Columns = columns };

            // Not while the index is too far behind this table (it would miss records it does not hold yet), nor for a question the
            // index cannot answer the same way SQL does (exact match, chosen fields).
            var useAiSearch = !aiFailedThisRun && _searchService.UsesAzureAi(DataFeature.QuickSearch) && hasSearchable && quickSearchFitsIndex
                && await CanAskIndexAsync(qsGroup) && !(await IndexLagAsync()).TextBeingRewritten && await _searchService.IsHealthyAsync(ct);
            var aiSearchSucceeded = false;

            if (useAiSearch)
            {
                try
                {
                    var lag = await IndexLagAsync();
                    var handOver = IndexHandOverLimit(lag);
                    var targetIndex = PowerBase.Application.Search.SearchSlotResolver.IsWideTable(allFields)
                        ? PowerBase.Application.Search.SearchSlotResolver.GetTableIndexName(table.Id)
                        : null;
                    var (aiMatches, aiTotal) = await AiCallAsync(() => _searchService.SearchRecordsPagedAsync(
                        _queryContext.TenantId, table.Id, quickSearch, null, 1, handOver, null, targetIndex, ct));
                    if (aiTotal > aiMatches.Count)
                    {
                        // More matches than one ID list can carry: using only the first ones would cut the report (and its count and
                        // totals) short without saying so. SQL below finds every match instead.
                        _logger.LogInformation("[QuickSearch] {Total} matches in table {TableId} exceed the {Max} the index hands over; searching in SQL.",
                            aiTotal, table.Id, handOver);
                    }
                    else if (aiMatches.Count == 0 && lag.PendingIds.Count == 0)
                    {
                        // Quick search matched nothing, and the index has every change of this table: this is the answer.
                        return new PagedReportRunResult { Page = page, PageSize = pageSize, Columns = columns };
                    }
                    else
                    {
                        // GAP #2: Use direct chunked IN query instead of OR FilterGroup nodes. The records the index is behind on are
                        // decided by SQL instead, whatever the index said about them. For a role that cannot see every Searchable field,
                        // every match must also match in a field it can see (the index may have matched it in a hidden one).
                        var matchBase = roleHidesSearchableText
                            ? (userFilterTree == null
                                ? qsGroup
                                : new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = userFilterTree }, new FilterNode { Group = qsGroup }] })
                            : userFilterTree;
                        userFilterTree = await BuildAiIdFilterAsync(table, aiMatches, matchBase, ct,
                            lag.PendingIds.Count > 0 ? (lag.PendingIds, qsGroup) : null);
                        aiSearchSucceeded = true;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "[QuickSearch] Azure AI Search unavailable for table {TableId}. Falling back to SQL LIKE.", table.Id);
                }
            }

            // Standard SQL LIKE fallback (used when AI Search is disabled, unhealthy, too far behind, or has more matches than it hands over).
            if (!aiSearchSucceeded)
            {
                userFilterTree = userFilterTree == null
                    ? qsGroup
                    : new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = userFilterTree }, new FilterNode { Group = qsGroup }] };
            }
        }

        // Fallback: If Fast AI Search could not be used (e.g. sorting by an in-memory formula),
        // but user filter can be expressed in AI search, pre-filter IDs (capped at AiSearchMaxResults)
        // so that SQL only pulls matching rows.
        // A computed field (Formula / Lookup / Summary) has no stored value, so the search index holds nothing for
        // it: routing a condition on one through AI Search matches no record at all. Such a tree runs through the
        // SQL + in-memory path below instead, which evaluates the formula.
        // Not while the index is too far behind this table: it would leave out records it does not hold yet. While it is behind on a
        // few, those are decided by the same filter in SQL.
        if (!aiFailedThisRun && _searchService.UsesAzureAi(DataFeature.ReportFilter) && userFilterTree != null && hasSearchableFields
            && OData.ODataFilterBuilder.CanExpress(userFilterTree, searchFilterFields)
            && !FormulaFilterSorter.TreeContainsFormulaField(userFilterTree, notInSearchFids)
            && await CanAskIndexAsync(userFilterTree) && !(await IndexLagAsync()).Rewrites(userFilterTree))
        {
            var odata = OData.ODataFilterBuilder.Build(userFilterTree, searchFilterFields);
            if (!string.IsNullOrWhiteSpace(odata))
            {
                try
                {
                    var lag = await IndexLagAsync();
                    var handOver = IndexHandOverLimit(lag);
                    // If wide table (> 150 search fields), query its dedicated index directly
                    var targetIndex = PowerBase.Application.Search.SearchSlotResolver.IsWideTable(allFields)
                        ? $"pb-tbl-{table.Id}"
                        : null;
                    var (aiMatches, aiTotal) = await _searchService.SearchRecordsByFilterPagedAsync(
                        _queryContext.TenantId, table.Id, odata, 1, handOver, targetIndex, ct);

                    if (aiTotal > aiMatches.Count && aiTotal <= InMemoryReadLimit.Rows)
                    {
                        // Stream remaining AI Search IDs via AiIdRangePager and hand them to SQL via single-parameter OPENJSON.
                        var streamedIds = new List<Guid>((int)aiTotal);
                        await foreach (var aiPage in _searchService.SearchRecordIdsByFilterPagedAsync(_queryContext.TenantId, table.Id, odata, null, targetIndex, ct))
                        {
                            streamedIds.AddRange(aiPage.Ids);
                            if (streamedIds.Count >= InMemoryReadLimit.Rows) break;
                        }
                        if (streamedIds.Count > 0 && streamedIds.Count >= aiTotal)
                        {
                            userFilterTree = await BuildAiIdFilterAsync(table, streamedIds, null, ct,
                                lag.PendingIds.Count > 0 ? (lag.PendingIds, userFilterTree) : null);
                        }
                        else
                        {
                            _logger.LogInformation("[ODataFilter] {Total} matches in table {TableId} exceed the {Max} the index hands over; filtering in SQL.",
                                aiTotal, table.Id, InMemoryReadLimit.Rows);
                        }
                    }
                    else if (aiTotal > aiMatches.Count)
                    {
                        _logger.LogInformation("[ODataFilter] {Total} matches in table {TableId} exceed the {Max} the index hands over; filtering in SQL.",
                            aiTotal, table.Id, InMemoryReadLimit.Rows);
                    }
                    else if (aiMatches.Count == 0 && lag.PendingIds.Count == 0)
                    {
                        return new PagedReportRunResult { Page = page, PageSize = pageSize, Columns = columns };
                    }
                    else
                    {
                        userFilterTree = await BuildAiIdFilterAsync(table, aiMatches, null, ct,
                            lag.PendingIds.Count > 0 ? (lag.PendingIds, userFilterTree) : null);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "[ODataFilter] Azure AI Search unavailable for table {TableId}. Executing filter via SQL.", table.Id);
                }
            }
        }

        // NOW merge role ViewFilter into the final SQL filter tree — always via SQL, never AI Search.
        filterTree = userFilterTree;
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

        hasFormulaFilters = FormulaFilterSorter.TreeContainsFormulaField(filterTree, formulaFids);
        hasFormulaSorts   = sortFields.Any(s => formulaFids.Contains(s.FieldId));
        var usedFields = FieldsUsed(allFields, selectedFields, sortFields, filterTree);
        var projectedFields = FieldsToProject(allFields, usedFields);
        // SQL gets the Ready Lookups / Summaries as stand-ins reading c_{fid}; the projectors keep the original fields.
        var readFields = SqlFields(FieldsToRead(allFields, usedFields));
        var sqlFields = SqlFields(allFields);

        IReadOnlyList<RecordResult> items;
        int total;
        var totalIsCapped = false;
        // Reports:CountCap: null (the default) keeps the exact count; otherwise the SQL count reads at most cap + 1 rows.
        var countCap = Records.CountCap.From(_countOptions);
        var totals = new Dictionary<string, ColumnTotal>();
        var totalsIncomplete = false;
        var totalsSkipped = false;
        int? inMemoryRowLimit = null;

        if (hasFormulaFilters || hasFormulaSorts)
        {
            // Strip formula conditions from the SQL filter tree; keep them for in-memory pass.
            var (physicalFilterTree, formulaConditions) = FormulaFilterSorter.SplitFilterTree(filterTree, formulaFids);

            // When sorts include formula fields, skip SQL ORDER BY (we'll re-sort everything in-memory).
            IReadOnlyList<SortSpec> sqlSorts = hasFormulaSorts ? [] : sortFields;

            // Every record read needs only what the filter, the sort and the totals use (plus what those formulas read in turn). The
            // columns the page shows are read, and its formulas worked out, for the page's rows alone (WidenPageAsync): a report with
            // no columns set shows every field of the table, and doing that for each of up to 50,000 records took minutes and gigabytes.
            // Null when a formula's reads can't be listed up front: every record then gets everything, as before.
            // Only worth the second, page-sized read when the page shows something costly the filter does not use: a calculated field,
            // or a long list of columns (a report with none set shows every field). A short list of plain columns is read as before.
            var everyRowUsed = FieldsUsed(allFields, totalCols, sortFields, filterTree);
            var pageOnlyFids = usedFields is null || everyRowUsed is null ? null : usedFields.Where(fid => !everyRowUsed.Contains(fid)).ToHashSet();
            var narrowEveryRow = everyRowUsed is not null
                && (pageOnlyFids is null
                    || pageOnlyFids.Count > WideReportFieldCount
                    || allFields.Any(f => f.Fid is int fid && pageOnlyFids.Contains(fid) && FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings)));
            var everyRowReadFields = narrowEveryRow
                ? SqlFields(FieldsToRead(allFields, everyRowUsed))
                : readFields;

            // Step timings of this path, in the log: where a slow report spends its time and memory (one line per step).
            var stepClock = System.Diagnostics.Stopwatch.StartNew();
            void Step(string step, int? rows = null) =>
                _logger.LogWarning("[ReportMemoryPath] table {TableId} {Step}: rows={Rows} {Ms} ms, managed {Mb} MB, narrow={Narrow}, usedKnown={UsedKnown}, everyRowUsedKnown={EveryRowKnown}, shown={Shown}, readFields={ReadFields}",
                    table.Id, step, rows, stepClock.ElapsedMilliseconds, GC.GetTotalMemory(false) / (1024 * 1024), narrowEveryRow,
                    usedFields is not null, everyRowUsed is not null, selectedFields.Count, everyRowReadFields.Count);
            Step("start");

            IReadOnlyList<IReadOnlyDictionary<string, object?>> allRows;
            // The in-memory report path reads up to 50,000 rows: a heavy read that may come from the read replica (when it is on).
            using (Common.ReadReplicaScope.Begin(Common.ReadReplicaLane.Interactive))
                allRows = await _recordRepo.ListAllMatchingAsync(table, everyRowReadFields,
                    physicalFilterTree, sqlSorts,
                    restrictToCreatedBy: access.RestrictToCreatedBy, ct: ct, sqlLookupFids: sqlLookupFids);
            // The read asks for one row more than InMemoryReadLimit.Rows, so a full read is told from a cut one. All matches fit:
            // worked on in memory below, as before. More match: the whole question is answered by streaming every match in Id
            // batches instead (count, totals and the page complete, one batch in memory at a time) — never from the first rows only.
            var readEveryMatch = InMemoryReadLimit.IsComplete(allRows.Count);
            Step("read", allRows.Count);
            if (!readEveryMatch)
            {
                // About to stream every match of the table: the guard says whether it is too big for an interactive request
                // (Observe, the default, only records it; Enforce refuses before the stream starts).
                if (_queryGuard is not null) await _queryGuard.EnsureMayStreamAsync(table, QueryGuardEntry.RunReport, _guardSubject, ct);
                allRows = [];   // let the cut read go before streaming
                // The same fields the single read used (narrowed or not, see narrowEveryRow above), plus what the totals need: they
                // are now worked out over every match.
                var streamReadFields = everyRowReadFields;
                var streamProjectFields = FieldsToProject(allFields, FieldsUsed(allFields, totalCols, sortFields, filterTree));
                var streamFormulaFields = FieldsForFormulas(allFields, narrowEveryRow ? everyRowUsed : usedFields);
                var keep = page * pageSize;
                var kept = new List<(IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed)>();
                var streamed = 0;
                var streamTotals = new Dictionary<string, ColumnTotal>();
                using (Common.ReadReplicaScope.Begin(Common.ReadReplicaLane.Interactive))
                {
                    await foreach (var matches in MatchStream.MatchesAsync(_recordRepo, _relationalProjector, _formulaProjector, table, allFields,
                                       streamReadFields, streamProjectFields, streamFormulaFields, physicalFilterTree, formulaConditions,
                                       access.RestrictToCreatedBy, ct, sqlLookupFids))
                    {
                        streamed += matches.Count;
                        if (totalCols.Count > 0 && matches.Count > 0)
                            foreach (var (key, t) in AggregateInMemory(matches.Select(p => RecordResult.FromRow(p.Row, selectedFields, null, p.Computed, tableFields: allFields)).ToList(), totalCols))
                                streamTotals[key] = streamTotals.TryGetValue(key, out var acc)
                                    ? new ColumnTotal { Sum = acc.Sum + t.Sum, NonBlankCount = acc.NonBlankCount + t.NonBlankCount, RowCount = acc.RowCount + t.RowCount }
                                    : t;
                        kept = MatchStream.KeepFirst(kept, matches, keep, sortFields, allFields);
                    }
                }
                Step("streamed", streamed);
                total = streamed;
                totals = streamTotals;
                var streamPage = kept.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                if (narrowEveryRow)
                    streamPage = await WidenPageAsync(table, allFields, readFields, projectedFields, usedFields, streamPage, ct);
                else
                {
                    // What the page shows was not narrowed: work its References / Lookups / Summaries out for its rows alone.
                    var pageRows = streamPage.Select(p => p.Row).ToList();
                    var pageRelational = await _relationalProjector.ProjectAsync(table, streamProjectFields, pageRows, ct);
                    streamPage = await ProjectPageOnlyFieldsAsync(table, allFields, projectedFields, streamProjectFields, pageRows, pageRelational, streamPage, usedFields, ct);
                }
                var streamUserNames = await ResolveUserNamesAsync(streamPage.Select(p => p.Row), allFields, _userRepo, ct, streamPage.Select(p => p.Computed));
                items = streamPage.Select(p => RecordResult.FromRow(p.Row, selectedFields, streamUserNames, p.Computed, tableFields: allFields)).ToList();
                Step("page", streamPage.Count);
            }
            else
            {

                // Over every record read, only the References / Lookups / Summaries the filter, the sort and (when every match
                // was read) the totals use: one the page only shows is worked out below, for the page's rows alone.
                var everyRowFields = FieldsToProject(allFields, FieldsUsed(allFields, readEveryMatch ? totalCols : [], sortFields, filterTree));
                var allRelationalRaw = await _relationalProjector.ProjectAsync(table, everyRowFields, allRows, ct);
                var allRelational = Relationships.ReferenceOriginalFallback.Apply(allFields, allRows, allRelationalRaw);
                Step("relational", allRows.Count);
                // Never every formula of the table: only those the report uses (a table can hold hundreds, some reading other tables per record).
                var formulaFieldsEveryRow = FieldsForFormulas(allFields, narrowEveryRow ? everyRowUsed : usedFields);
                var allComputed = _formulaProjector.Project(formulaFieldsEveryRow, allRows, allRelational, table);
                Step($"formulas({formulaFieldsEveryRow.Count(f => FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings))} of {allFields.Count(f => FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings))})", allRows.Count);
                var pairs = allRows.Zip(allComputed, (r, c) => (Row: r, Computed: c)).ToList();

                // Apply formula-field conditions in memory.
                if (formulaConditions != null)
                    pairs = FormulaFilterSorter.ApplyFormulaFilters(pairs, formulaConditions, allFields);
                Step("filtered", pairs.Count);

                // If any sort key is a formula field, re-sort all rows in memory (covers all sort keys).
                if (hasFormulaSorts)
                    pairs = FormulaFilterSorter.ApplySort(pairs, sortFields, allFields);

                total = pairs.Count;
                if (!readEveryMatch) inMemoryRowLimit = InMemoryReadLimit.Rows;

                if (totalCols.Count > 0)
                {
                    if (readEveryMatch)
                    {
                        // Every matching row is already in memory here, so aggregate them directly.
                        totals = AggregateInMemory(pairs.Select(p => RecordResult.FromRow(p.Row, selectedFields, null, p.Computed, tableFields: allFields)).ToList(), totalCols);
                    }
                    else if (formulaConditions == null)
                    {
                        // Only the order is calculated: which records match is plain SQL, so stored columns are still totalled
                        // over all of them; calculated ones would cover only the rows read, so they're left out.
                        (totals, totalsIncomplete) = await TotalsOverAllMatchesAsync(table, allFields, selectedFields, totalCols,
                            physicalFilterTree, access.RestrictToCreatedBy, fitsInMemory: false, sqlLookupFids, ct);
                    }
                    else
                    {
                        // Which records match is itself worked out in memory, over only the rows read: no total can be exact.
                        totalsIncomplete = true;
                    }
                }

                // Paginate in memory.
                var pagePairs = pairs.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                pagePairs = narrowEveryRow
                    ? await WidenPageAsync(table, allFields, readFields, projectedFields, usedFields, pagePairs, ct)
                    : await ProjectPageOnlyFieldsAsync(table, allFields, projectedFields, everyRowFields, allRows, allRelationalRaw, pagePairs, usedFields, ct);
                var userNames = await ResolveUserNamesAsync(pagePairs.Select(p => p.Row), allFields, _userRepo, ct, pagePairs.Select(p => p.Computed));
                items = pagePairs.Select(p => RecordResult.FromRow(p.Row, selectedFields, userNames, p.Computed, tableFields: allFields)).ToList();
                Step("page", pagePairs.Count);
            }
        }
        else
        {
            // Normal path — SQL handles pagination, sorting, and filtering entirely.
            var rowsTask = Timed("rows", _recordRepo.ListAsync(table, readFields, page, pageSize, filterTree, sortFields,
                restrictToCreatedBy: access.RestrictToCreatedBy, ct: ct, sqlLookupFids: sqlLookupFids));

            var skipTotalsHere = _skipTotals && totalCols.Count > 0;
            var allTotalsInSql = totalCols.Count > 0 && !skipTotalsHere
                && SqlFields(totalCols).All(c => c.Fid.HasValue && !PhysicalNaming.IsComputedTypeCode(c.TypeCode) && !c.IsEncrypted && !RuntimeCache.RuntimeCacheValues.IsStandIn(c));

            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows;
            IReadOnlyList<IReadOnlyDictionary<long, object?>> computed;
            IReadOnlyDictionary<long, string> userNames;

            if (skipTotalsHere && _skipCount)
            {
                total = -1;
                totalsSkipped = true;
                rows = await rowsTask;
                using (_timing.Measure("project"))
                {
                    var relational = Relationships.ReferenceOriginalFallback.Apply(allFields, rows,
                        await _relationalProjector.ProjectAsync(table, projectedFields, rows, ct));
                    computed = _formulaProjector.Project(FieldsForFormulas(allFields, usedFields), rows, relational, table);
                }
                using (_timing.Measure("names"))
                    userNames = await ResolveUserNamesAsync(rows, allFields, _userRepo, ct, computed);
            }
            else if (allTotalsInSql)
            {
                // AggregateColumnsAsync already returns COUNT_BIG(*) AS totalRows in the same scan — no duplicate CountAsync scan needed.
                // Start totals concurrently with rows + project (allTotalsInSql never touches _relationalProjector).
                var totalsTask = Timed("totals", TotalsOverAllMatchesAsync(table, allFields, selectedFields, totalCols, filterTree,
                    access.RestrictToCreatedBy, fitsInMemory: true, sqlLookupFids, ct));
                rows = await rowsTask;
                using (_timing.Measure("project"))
                {
                    var relational = Relationships.ReferenceOriginalFallback.Apply(allFields, rows,
                        await _relationalProjector.ProjectAsync(table, projectedFields, rows, ct));
                    computed = _formulaProjector.Project(FieldsForFormulas(allFields, usedFields), rows, relational, table);
                }
                using (_timing.Measure("names"))
                    userNames = await ResolveUserNamesAsync(rows, allFields, _userRepo, ct, computed);
                (totals, totalsIncomplete) = await totalsTask;
                if (_skipCount) total = -1;
                else if (totals.Count > 0) total = (int)Math.Min(totals.Values.First().RowCount, int.MaxValue);   // exact, from the totals' own scan
                else
                    (total, totalIsCapped) = Records.CountCap.Apply(await Timed("count", _recordRepo.CountAsync(table, sqlFields, filterTree,
                        restrictToCreatedBy: access.RestrictToCreatedBy, ct: ct, sqlLookupFids: sqlLookupFids, cap: countCap)), countCap);
            }
            else
            {
                var countTask = _skipCount && (totalCols.Count == 0 || skipTotalsHere)
                    ? Task.FromResult(-1)
                    : Timed("count", _recordRepo.CountAsync(table, sqlFields, filterTree,
                        restrictToCreatedBy: access.RestrictToCreatedBy, ct: ct, sqlLookupFids: sqlLookupFids, cap: countCap));
                (total, totalIsCapped) = Records.CountCap.Apply(await countTask, countCap);
                // A capped count says only "more than the cap": it cannot prove that every match fits one in-memory read.
                Task<(Dictionary<string, ColumnTotal> Totals, bool Incomplete)>? totalsTask = totalCols.Count > 0 && !skipTotalsHere
                    ? Timed("totals", TotalsOverAllMatchesAsync(table, allFields, selectedFields, totalCols, filterTree,
                        access.RestrictToCreatedBy, fitsInMemory: !totalIsCapped && total <= InMemoryReadLimit.Rows, sqlLookupFids, ct))
                    : null;
                if (skipTotalsHere) totalsSkipped = true;
                rows = await rowsTask;
                if (totalsTask != null)
                    (totals, totalsIncomplete) = await totalsTask;

                using (_timing.Measure("project"))
                {
                    var relational = Relationships.ReferenceOriginalFallback.Apply(allFields, rows,
                        await _relationalProjector.ProjectAsync(table, projectedFields, rows, ct));
                    computed = _formulaProjector.Project(FieldsForFormulas(allFields, usedFields), rows, relational, table);
                }
                using (_timing.Measure("names"))
                    userNames = await ResolveUserNamesAsync(rows, allFields, _userRepo, ct, computed);
            }
            items = rows.Select((row, i) => RecordResult.FromRow(row, selectedFields, userNames, computed[i], tableFields: allFields)).ToList();
        }

        if (isMaskedPreview)
        {
            // Table-type masked preview: expose ONLY row count + column structure.
            // Requirement [UPDATED]: "preview shows row counts and aggregate outputs only —
            // never raw record data." Individual rows are suppressed entirely — even replacing
            // values with placeholder dots would still reveal row count per page and data shape.
            // Summary/Chart reports already return only aggregates via RunSummaryAsync.
            items = [];
        }

        // columns variable is now defined at the top of RunTableAsync
        return new PagedReportRunResult
        {
            Items = items,
            Columns = columns,
            TotalCount = total,
            TotalCountIsCapped = totalIsCapped,
            Page = page,
            PageSize = pageSize,
            IsDataMasked = isMaskedPreview,
            Totals = totals,
            InMemoryRowLimit = inMemoryRowLimit,
            TotalsIncomplete = totalsIncomplete,
            TotalsSkipped = totalsSkipped,
        };
    }

    /// <summary>The Total/Average row over EVERY record matching <paramref name="filterTree"/>, which must be plain SQL (no
    /// condition on a calculated or encrypted field). Stored columns are one SQL aggregate with the same WHERE as the page
    /// query. Formula / encrypted columns have no SQL-aggregatable value, so they're evaluated over the matching records in
    /// memory — only when those all fit in one read (<paramref name="fitsInMemory"/>, see <see cref="InMemoryReadLimit"/>):
    /// otherwise their total would cover only some records, so it is left out and Incomplete is true.</summary>
    /// <param name="sqlLookupFids">The Lookups <paramref name="filterTree"/> reads in SQL (see SqlReadableLookupFidsAsync).</param>
    private async Task<(Dictionary<string, ColumnTotal> Totals, bool Incomplete)> TotalsOverAllMatchesAsync(
        AppTable table, IReadOnlyList<AppField> allFields, IReadOnlyList<AppField> selectedFields, IReadOnlyList<AppField> totalCols,
        FilterGroup? filterTree, long? restrictToCreatedBy, bool fitsInMemory, IReadOnlySet<long>? sqlLookupFids, CancellationToken ct)
    {
        var totals = new Dictionary<string, ColumnTotal>();
        // A Ready stored Lookup / Summary is totalled in SQL from its c_ column, over every match, like a stored field.
        var physicalCols = SqlFields(totalCols)
            .Where(c => !PhysicalNaming.IsComputedTypeCode(c.TypeCode) && !c.IsEncrypted && !RuntimeCache.RuntimeCacheValues.IsStandIn(c)).ToList();
        if (physicalCols.Count > 0)
        {
            // Report totals: a heavy read over every match that may come from the read replica (when it is on).
            using var totalsScope = Common.ReadReplicaScope.Begin(Common.ReadReplicaLane.Interactive);
            foreach (var kv in await _recordRepo.AggregateColumnsAsync(table, SqlFields(allFields), physicalCols, filterTree,
                         restrictToCreatedBy: restrictToCreatedBy, ct: ct, sqlLookupFids: sqlLookupFids))
                totals[kv.Key.ToString()] = kv.Value;
        }

        var physicalIds = physicalCols.Select(c => c.Id).ToHashSet();
        var memoryCols = totalCols.Where(c => !physicalIds.Contains(c.Id)).ToList();
        if (memoryCols.Count == 0) return (totals, false);
        if (!fitsInMemory) return (totals, true);

        // Only the columns the in-memory totals and the filter use (and what those read), and only the Lookups / Summaries and formulas
        // among them: a column the report only shows is worked out for the page's rows, never for every match (runtime field cache, P2).
        var used = FieldsUsed(allFields, memoryCols, [], filterTree);
        var everyRow = await _recordRepo.ListAllMatchingAsync(table, SqlFields(FieldsToRead(allFields, used)), filterTree, [], restrictToCreatedBy: restrictToCreatedBy, ct: ct,
            sqlLookupFids: sqlLookupFids);
        var everyRelational = await _relationalProjector.ProjectAsync(table, FieldsToProject(allFields, used), everyRow, ct);
        var everyComputed = _formulaProjector.Project(FieldsForFormulas(allFields, used), everyRow, everyRelational, table);
        var everyResult = everyRow.Select((r, i) => RecordResult.FromRow(r, selectedFields, null, everyComputed[i], tableFields: allFields)).ToList();
        foreach (var kv in AggregateInMemory(everyResult, memoryCols))
            totals[kv.Key] = kv.Value;
        return (totals, false);
    }

    /// <summary>Parent field types a Lookup of which SQL filters and sorts exactly as the field itself: one plain value per
    /// record. Not users (a picked user is resolved to its id only for the record's own User fields), multi-value, range,
    /// JSON (Address, File) or Reference types (shown as a key, stored as a Record ID#).</summary>
    private static readonly HashSet<string> SqlLookupSourceTypes = new(StringComparer.Ordinal)
    {
        "Text", "TextMultiLine", "Email", "Phone", "Url", "SingleSelect",
        "Number", "Currency", "Percent", "Rating", "Duration",
        "Date", "DateTime", "Time", "Boolean",
    };

    /// <summary>The Lookups among <paramref name="usedFids"/> SQL can read in place of the in-memory projection — the parent
    /// column through this table's own Reference: a stored (not calculated), unencrypted source of a
    /// <see cref="SqlLookupSourceTypes"/> type, still of the type the lookup was saved with. Null when there are none, and
    /// whenever the parent app's encryption can't be known.</summary>
    /// <remarks>Public for the Quickbase-compatible records query (QbRecordService), which reads Lookups in SQL the same way.</remarks>
    public async Task<IReadOnlySet<long>?> SqlReadableLookupFidsAsync(
        AppTable table, IReadOnlyList<AppField> allFields, bool isAppEncrypted, IEnumerable<long> usedFids, CancellationToken ct)
    {
        var used = usedFids.ToHashSet();
        var lookups = allFields.Where(f => f.Fid is int fid && used.Contains(fid) && SummaryLookupSources.IsLookup(f)).ToList();
        if (lookups.Count == 0 || _appRepo is null) return null;

        var sources = await SummaryLookupSources.LoadAsync(lookups, _fieldRepo, ct);
        var appEncryptedByTable = new Dictionary<long, bool?>();   // null: the parent table is gone
        var parentAccessByTable = new Dictionary<long, TableAccessContext?>();
        var result = new HashSet<long>();
        foreach (var lookup in lookups)
        {
            if (SummaryLookupSources.Settings(lookup) is not { SourceTableId: long sourceTableId, ReferenceFid: int refFid } settings
                || !sources.TryGetValue(lookup.Fid!.Value, out var source)
                || !allFields.Any(f => f.Fid == refFid && f.TypeCode == "Reference")
                || PhysicalNaming.IsComputedTypeCode(source.TypeCode)
                || !SqlLookupSourceTypes.Contains(source.TypeCode)
                || !string.Equals(settings.SourceTypeCode, source.TypeCode, StringComparison.Ordinal)
                || !string.IsNullOrWhiteSpace(settings.SourceSubField))
                continue;

            if (!appEncryptedByTable.TryGetValue(sourceTableId, out var sourceAppEncrypted))
            {
                try
                {
                    var sourceTable = await _tableRepo.GetByIdAsync(sourceTableId, ct);
                    sourceAppEncrypted = sourceTable.AppId == table.AppId
                        ? isAppEncrypted
                        : (await _appRepo.GetByIdAsync(sourceTable.AppId, ct)).IsEncrypted;
                }
                catch (NotFoundException)
                {
                    sourceAppEncrypted = null;
                }
                appEncryptedByTable[sourceTableId] = sourceAppEncrypted;
            }
            // Parent table gone: left to the in-memory projection, as before. Ciphertext can't be compared or ordered in SQL;
            // a field marked encrypted counts whatever its type (an exempt type encrypted before the exemption existed,
            // until the cleanup converts it).
            if (sourceAppEncrypted is not bool appEncrypted
                || (!source.IsSystem && (source.IsEncrypted || (appEncrypted && !PhysicalNaming.IsEncryptionExemptTypeCode(source.TypeCode)))))
                continue;

            // SQL reads the parent column straight through this row's reference, so the parent's permissions would never apply: a filter or sort on
            // the lookup could tell which parent records exist and what a hidden field holds. The shortcut is only for a user who sees every record of the
            // parent and that field; for anyone else the lookup stays on the projected values, where a restricted parent's value is already blank.
            if (!await SeesWholeParentFieldAsync(sourceTableId, source, parentAccessByTable, ct)) continue;

            result.Add(lookup.Fid!.Value);
        }
        return result.Count > 0 ? result : null;
    }

    /// <summary>The user may see every record of the parent table and the field the lookup pulls from it.</summary>
    private async Task<bool> SeesWholeParentFieldAsync(
        long parentTableId, AppField source, Dictionary<long, TableAccessContext?> cache, CancellationToken ct)
    {
        if (!cache.TryGetValue(parentTableId, out var access))
        {
            try
            {
                var parent = await _tableRepo.GetByIdAsync(parentTableId, ct);
                var parentFields = await _fieldRepo.ListByTableAsync(parentTableId, ct);
                access = await _enforcer.GetTableAccessAsync(parent, parentFields, ct);
            }
            catch (NotFoundException) { access = null; }
            cache[parentTableId] = access;
        }
        if (access is null) return false;
        if (access.Unrestricted) return true;
        return access.CanView && access.ViewFilter is null && access.RestrictToCreatedBy is null
            && (!source.Fid.HasValue || access.VisibleFields.Any(f => f.Fid == source.Fid));
    }

    /// <summary>True when this column opted into a Total/Average row (numeric family, Duration and
    /// their formula variants) or a checked-count row (checkbox) — the same opt-ins the grid reads.</summary>
    private static bool WantsTotals(AppField f)
    {
        // A Lookup / Summary totals the type of value it shows, and keeps its opt-ins in its "display" object.
        var isRelational = f.TypeCode is "Lookup" or "Summary";
        var valueType = isRelational ? Relationships.FieldValueTypes.Of(f) : f.TypeCode;
        var isBool = valueType is "Boolean" or "Formula_Bool";
        var isNumeric = valueType is "Number" or "Currency" or "Percent" or "Rating" or "Duration"
            or "Formula_Number" or "Formula_Duration";
        if ((!isBool && !isNumeric) || string.IsNullOrWhiteSpace(f.Settings)) return false;
        try
        {
            using var doc = JsonDocument.Parse(f.Settings);
            var settings = doc.RootElement;
            if (isRelational && settings.ValueKind == JsonValueKind.Object
                && !settings.TryGetProperty(PowerBase.Application.Fields.Settings.RelationshipDisplaySettingsPolicy.PropertyName, out settings))
                return false;
            if (settings.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in settings.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.True) continue;
                if (isBool
                        ? p.Name.Equals("showTotalsRow", StringComparison.OrdinalIgnoreCase)
                        : p.Name.Equals("showTotalInReports", StringComparison.OrdinalIgnoreCase)
                          || p.Name.Equals("showAverageInReports", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (JsonException) { }
        return false;
    }

    /// <summary>Same aggregates as <see cref="IRecordRepository.AggregateColumnsAsync"/>, computed over
    /// already-materialised rows — for formula / encrypted columns that SQL can't sum. Mirrors the
    /// grid's old per-page maths: a non-numeric value counts as 0, a checkbox counts when checked.</summary>
    private static Dictionary<string, ColumnTotal> AggregateInMemory(IReadOnlyList<RecordResult> rows, IReadOnlyList<AppField> columns)
    {
        var result = new Dictionary<string, ColumnTotal>();
        foreach (var col in columns)
        {
            var key = (col.Fid ?? col.Id).ToString();
            var isBool = col.TypeCode is "Boolean" or "Formula_Bool"
                || (col.TypeCode is "Lookup" or "Summary" && Relationships.FieldValueTypes.Of(col) == "Boolean");
            decimal sum = 0;
            long nonBlank = 0;
            foreach (var row in rows)
            {
                if (!row.Fields.TryGetValue(key, out var raw) || raw is null || (raw is string s && s.Length == 0)) continue;
                nonBlank++;
                if (isBool)
                {
                    var truthy = raw is bool b ? b
                        : raw is string str ? str.Equals("true", StringComparison.OrdinalIgnoreCase) || str == "1" || str.Equals("yes", StringComparison.OrdinalIgnoreCase)
                        : decimal.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var bn) && bn == 1;
                    if (truthy) sum += 1;
                }
                else if (decimal.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture),
                             System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var n))
                    sum += n;
            }
            result[key] = new ColumnTotal { Sum = sum, NonBlankCount = nonBlank, RowCount = rows.Count };
        }
        return result;
    }

    /// <param name="recheck">The records the index has not caught up with, and the condition SQL decides them by instead: they match
    /// when SQL says so, whether or not the index returned them (its copy of them may be missing or out of date).</param>
    private async Task<FilterGroup?> BuildAiIdFilterAsync(AppTable table, IReadOnlyList<Guid> aiMatches, FilterGroup? existingFilter, CancellationToken ct,
        (IReadOnlyCollection<long> Ids, FilterGroup Condition)? recheck = null)
    {
        var matchedIds = aiMatches.Count == 0 ? Array.Empty<long>() : await _recordRepo.GetIdsByPublicIdsAsync(table, aiMatches, ct);
        if (recheck is { } r && r.Ids.Count > 0)
        {
            static FilterGroup IdIn(IEnumerable<long> ids) => new()
            {
                Logic = "and",
                Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 3, Operator = "in", Value = JsonSerializer.Serialize(ids) } }]
            };

            var pending = r.Ids.ToHashSet();
            var settled = matchedIds.Where(id => !pending.Contains(id)).ToList();
            var nodes = new List<FilterNode>();
            if (settled.Count > 0) nodes.Add(new FilterNode { Group = IdIn(settled) });
            nodes.Add(new FilterNode { Group = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = IdIn(pending) }, new FilterNode { Group = r.Condition }] } });
            var withRecheck = new FilterGroup { Logic = "or", Nodes = nodes };
            return existingFilter == null
                ? withRecheck
                : new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = existingFilter }, new FilterNode { Group = withRecheck }] };
        }

        if (matchedIds.Count == 0)
        {
            // No matching records found in the database. Return a filter guaranteed to match nothing.
            var emptyGroup = new FilterGroup
            {
                Logic = "and",
                Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 3, Operator = "eq", Value = "-1" } }]
            };
            return existingFilter == null
                ? emptyGroup
                : new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = existingFilter }, new FilterNode { Group = emptyGroup }] };
        }

        // GAP #2: Use "in" operator with a serialized array instead of generating N "eq" OR conditions.
        // RecordRepository's BuildConditionClause parses this array into a single SQL IN (@p1, @p2, ...) clause.
        // Since we capped matches at 2000, we stay safely under SQL Server's 2100 parameter limit.
        var idJson = JsonSerializer.Serialize(matchedIds);
        var aiSearchGroup = new FilterGroup
        {
            Logic = "and",
            Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 3, Operator = "in", Value = idJson } }]
        };

        return existingFilter == null
            ? aiSearchGroup
            : new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = existingFilter }, new FilterNode { Group = aiSearchGroup }] };
    }

    /// <summary>The Fids of the fields a table report uses: the columns it shows, the fields its filters and sort read and,
    /// for the formulas among those, every field they read in turn. Null when a formula's reads can't be listed up front —
    /// the report then uses every field.</summary>
    private IReadOnlySet<long>? FieldsUsed(
        IReadOnlyList<AppField> allFields, IReadOnlyList<AppField> selectedFields, IReadOnlyList<SortSpec> sortFields, params FilterGroup?[] filters)
    {
        var ids = selectedFields.Where(f => f.Fid.HasValue).Select(f => (long)f.Fid!.Value)
            .Concat(sortFields.Select(s => s.FieldId))
            .Concat(filters.SelectMany(Relationships.SummaryEncryptionGuard.ConditionFieldIds))
            .ToHashSet();
        // A sort or condition may name its field by Id rather than Fid.
        var used = allFields.Where(f => f.Fid.HasValue && (ids.Contains(f.Fid.Value) || ids.Contains(f.Id)))
            .Select(f => (long)f.Fid!.Value)
            .ToHashSet();

        // A Ready formula whose stored value is exact is shown from c_ (RelationalProjector seeds it, FormulaProjector keeps it): what it
        // reads is not worked out for it. Any other formula still needs its inputs.
        var formulaFids = allFields
            .Where(f => f.Fid is int fid && used.Contains(fid) && FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings)
                        && !(_readyFieldIds.Contains(f.Id) && MaterializedReadFields.StoresExactValue(f)))
            .Select(f => (long)f.Fid!.Value)
            .ToList();
        if (formulaFids.Count > 0)
        {
            if (_formulaProjector.GetFormulaDependencies(allFields, formulaFids) is not { } dependencies) return null;
            used.UnionWith(dependencies);
        }
        return used;
    }

    /// <summary>The fields the relational projector is given — it works out each Reference, Lookup and Summary among them for
    /// the rows read, a query each: only those the report uses (<see cref="FieldsUsed"/>). A Summary the report doesn't
    /// show, filter, sort or compute with is then a query it doesn't run for every page.</summary>
    /// <summary>The fields the formula projector is given for a page: every non-formula field (what a formula reads) and only the formulas
    /// the report uses (<see cref="FieldsUsed"/>) — not every formula of the table, some of which read other tables per record.</summary>
    private static IReadOnlyList<AppField> FieldsForFormulas(IReadOnlyList<AppField> allFields, IReadOnlySet<long>? used) =>
        ReportFieldPruning.FieldsForFormulas(allFields, used);

    private static IReadOnlyList<AppField> FieldsToProject(IReadOnlyList<AppField> allFields, IReadOnlySet<long>? used) =>
        ReportFieldPruning.FieldsToProject(allFields, used);

    /// <summary>The fields whose columns a table report reads (and decrypts): the stored fields it uses, the reference column
    /// each Lookup it uses pulls its value through, and the "(original)" text a Reference it uses falls back to. Every column
    /// when it uses a field whose reads can't be listed — a formula's that can't be compiled, a Report Link, an Action Button.</summary>
    private static IReadOnlyList<AppField> FieldsToRead(IReadOnlyList<AppField> allFields, IReadOnlySet<long>? used) =>
        ReportFieldPruning.FieldsToRead(allFields, used);

    /// <summary>The tree with its conditions on viewer-only formulas answered for this viewer (<see cref="RuntimeCache.UserConstantFolder"/>).
    /// The formulas are worked out once, on an empty row (they read no record field). Any failure keeps the tree as it is: the
    /// dynamic path is always correct.</summary>
    private FilterGroup? FoldUserConstants(FilterGroup? tree, IReadOnlyList<AppField> allFields, AppTable table)
    {
        try
        {
            var targets = RuntimeCache.UserConstantFolder.Targets(tree, allFields, table.Id, table.AppId);
            if (targets.Count == 0) return tree;
            var needed = FieldsForFormulas(allFields, _formulaProjector.GetFormulaDependencies(allFields, targets));
            var values = _formulaProjector.Project(needed, [new Dictionary<string, object?> { ["Id"] = 0L }], null, table);
            return values.Count == 1 ? RuntimeCache.UserConstantFolder.Fold(tree, targets, values[0], allFields) : tree;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Viewer-only formula filter could not be answered up front for table {TableId}; it stays on the dynamic path.", table.Id);
            return tree;
        }
    }

    /// <summary>Columns the page shows beyond what the filter, sort and totals use, above which the in-memory report path reads the
    /// page's rows apart from the rest (<see cref="WidenPageAsync"/>).</summary>
    private const int WideReportFieldCount = 20;

    /// <summary>The page of a report filtered or sorted in memory when every record was read with only the columns the filter, sort and
    /// totals use: the page's rows are read again with every column the report shows, and their References / Lookups / Summaries and
    /// formulas are worked out for these rows alone — in the page's order.</summary>
    private async Task<List<(IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed)>> WidenPageAsync(
        AppTable table, IReadOnlyList<AppField> allFields, IReadOnlyList<AppField> readFields, IReadOnlyList<AppField> projectedFields,
        IReadOnlySet<long>? used,
        List<(IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed)> pagePairs, CancellationToken ct)
    {
        if (pagePairs.Count == 0) return pagePairs;

        var publicIds = pagePairs.Select(p => p.Row["PublicId"]).OfType<Guid>().ToList();
        var wideRows = await _recordRepo.ListByPublicIdsAsync(table, readFields, publicIds, ct);
        var relational = Relationships.ReferenceOriginalFallback.Apply(allFields, wideRows,
            await _relationalProjector.ProjectAsync(table, projectedFields, wideRows, ct));
        var computed = _formulaProjector.Project(FieldsForFormulas(allFields, used), wideRows, relational, table);
        return wideRows.Select((row, i) => (row, computed[i])).ToList();
    }

    /// <summary>The page of a report filtered or sorted in memory, with the References / Lookups / Summaries it shows but
    /// its filter, sort and totals don't use (<paramref name="everyRowFields"/> were worked out for every record read) worked
    /// out for the page's rows only — a Combined Text it shows reads the children of 20 parents, not of every record. The
    /// formulas the report uses (<paramref name="used"/>) are then worked out again over all of the row's values — never every formula
    /// of the table (runtime field cache plan, P2: a field only shown is worked out for the page's rows, and only when shown).</summary>
    private async Task<List<(IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed)>> ProjectPageOnlyFieldsAsync(
        AppTable table, IReadOnlyList<AppField> allFields, IReadOnlyList<AppField> projectedFields, IReadOnlyList<AppField> everyRowFields,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> allRows, IReadOnlyList<IReadOnlyDictionary<long, object?>> allRelational,
        List<(IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed)> pagePairs, IReadOnlySet<long>? used,
        CancellationToken ct)
    {
        var projectedForEveryRow = everyRowFields.Where(f => f.Fid.HasValue).Select(f => f.Fid!.Value).ToHashSet();
        var pageOnly = projectedFields
            .Where(f => f.TypeCode is "Reference" or "Lookup" or "Summary" && f.Fid is int fid && !projectedForEveryRow.Contains(fid))
            .ToList();
        if (pageOnly.Count == 0 || pagePairs.Count == 0) return pagePairs;

        var relationalByRow = new Dictionary<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<long, object?>>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < allRows.Count; i++) relationalByRow[allRows[i]] = allRelational[i];

        var pageRows = pagePairs.Select(p => p.Row).ToList();
        var pageRelational = await _relationalProjector.ProjectAsync(table, pageOnly, pageRows, ct);
        var merged = pageRows.Select((row, i) =>
        {
            var values = new Dictionary<long, object?>(relationalByRow[row]);
            foreach (var (fid, value) in pageRelational[i]) values[fid] = value;
            return (IReadOnlyDictionary<long, object?>)values;
        }).ToList();
        var computed = _formulaProjector.Project(FieldsForFormulas(allFields, used), pageRows,
            Relationships.ReferenceOriginalFallback.Apply(allFields, pageRows, merged), table);
        return pageRows.Select((row, i) => (row, computed[i])).ToList();
    }

    /// <summary>A hash of everything that shapes a report's answer for this user: tenant, user, the saved definition and every run
    /// parameter (runtime filters written out by hand: JSON skips tuple fields). For <see cref="ReportRepeatProbe"/> only.</summary>
    public string QuestionHash(RunReportQuery query, Report report)
    {
        var filters = query.RuntimeFilters is null ? "" : string.Join(";", query.RuntimeFilters.Select(f => $"{f.FieldId}|{f.Value}|{f.SubField}"));
        var text = string.Concat(_queryContext.TenantId.ToString(CultureInfo.InvariantCulture), "\u0001",
            _queryContext.UserId.ToString(CultureInfo.InvariantCulture), "\u0001", report.Id.ToString(CultureInfo.InvariantCulture), "\u0001",
            report.Definition ?? "", "\u0001", filters, "\u0001",
            System.Text.Json.JsonSerializer.Serialize(query with { RuntimeFilters = null }));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    private static List<string>? BuildSearchOrderBy(IReadOnlyList<SortSpec>? sortFields, IReadOnlyList<AppField> allFields, bool computedFromIndex = true)
    {
        if (sortFields == null || sortFields.Count == 0) return null;
        var isWide = PowerBase.Application.Search.SearchSlotResolver.IsWideTable(allFields);
        var list = new List<string>();
        foreach (var s in sortFields)
        {
            var f = allFields.FirstOrDefault(x => (x.Fid.HasValue && x.Fid.Value == s.FieldId) || x.Id == s.FieldId);
            if (f == null) return null; // unknown field -> cannot order in search
            if (PhysicalNaming.IsComputedTypeCode(f.TypeCode) && (!computedFromIndex || !f.IsInSearchIndex || !f.SearchExact)) return null; // switched off, or a dynamic / unindexed formula not in search slots
            if (!f.IsSearchable && !f.IsFilterable) return null;

            var slot = PowerBase.Application.Search.SearchSlotResolver.ResolveSlotName(f, allFields);
            if (!isWide && slot.StartsWith("f_")) return null; // Not present in shared typed index

            var dir = s.Desc ? "desc" : "asc";
            list.Add($"{slot} {dir}");
        }
        return list.Count > 0 ? list : null;
    }

    /// <summary>When definition.DynamicFilterType is "Custom", restricts runtimeFilters to only
    /// the FieldId (+ matching SubField, for Address sub-fields) combinations present in the
    /// report's CustomDynamicFilterItems/CustomDynamicFilterFields — everything else is silently
    /// dropped. For "Default"/"None" (or unrecognized) DynamicFilterType, runtimeFilters passes
    /// through unchanged (this call site does not restrict "Default" mode's own field set, which
    /// today is defined by the table's Default Report Settings, resolved elsewhere).</summary>
    internal static IReadOnlyList<(long FieldId, string Value, string? SubField)>? FilterRuntimeFiltersByDynamicFilterConfig(
        ReportDefinition definition,
        IReadOnlyList<(long FieldId, string Value, string? SubField)>? runtimeFilters)
    {
        if (runtimeFilters is not { Count: > 0 })
            return runtimeFilters;

        if (!string.Equals(definition.DynamicFilterType, "Custom", StringComparison.OrdinalIgnoreCase))
            return runtimeFilters;

        var allowedFieldIds = definition.CustomDynamicFilterFields.ToHashSet();
        // (FieldId, SubField) pairs — SubField normalized to "" so a plain-field allowance
        // (SubField == null) also matches a runtime filter whose SubField happens to be "".
        var allowedFieldSubFieldPairs = definition.CustomDynamicFilterItems
            .Select(i => (i.FieldId, SubField: i.SubField ?? string.Empty))
            .ToHashSet();

        return runtimeFilters
            .Where(rf =>
                allowedFieldIds.Contains(rf.FieldId) ||
                allowedFieldSubFieldPairs.Contains((rf.FieldId, rf.SubField ?? string.Empty)))
            .ToList();
    }

    /// <summary>Recursively resolves two kinds of User-field filter values that can't be
    /// evaluated as literal SQL text as-is:
    /// (1) "isCurrentUser" conditions rewrite to a literal "eq" against the caller's own user id.
    /// (2) Literal User/MultiUser condition VALUES arrive from the frontend's user picker as
    ///     userPublicId Guid string(s) (comma-joined for MultiUser) — AppUserPickerResponse's own
    ///     wire shape — but the column itself stores the plain long core.[User].Id (confirmed
    ///     against every other User-field read path — see ResolveUserNamesAsync below,
    ///     RecordResult.ResolveUserValue, GetDistinctFieldValuesQueryHandler, and
    ///     RecordRepository's filter-SQL builder, which compares the stored column verbatim with
    ///     no Guid conversion). Left unresolved, a picked user would never match. Each Guid part
    ///     is resolved via IUserRepository.GetByPublicIdAsync and cached per call so the same
    ///     picked user referenced by several conditions only costs one lookup; a part that isn't
    ///     a parseable Guid (already numeric, or free text) passes through unchanged.
    /// Do not copy RolePermissionEnforcer's appUser.UserPublicId.ToString() pattern for (1) — that
    /// path is unproven (mock-only unit test, its UI is disabled) and writes the wrong id space.
    /// Returns a new tree (never mutates the input) so callers holding onto the original
    /// `definition.FilterTree` reference elsewhere aren't affected.</summary>
    /// <summary>Substitutes each "&lt;ask the user&gt;" condition's value with the caller-supplied
    /// answer, keyed by the condition's tree-path (root-to-leaf node indices joined with "-" —
    /// must match table-report-view.component.ts's askConditionKey exactly). Preserves the tree's
    /// exact AND/OR structure — this is why ask-answers are resolved this way instead of merged
    /// as a separate flat group AND'd on top of everything else: a flat AND merge can't correctly
    /// represent an ask-condition that lives inside an OR group (confirmed by direct testing — it
    /// silently narrowed a saved "A or B" filter into "A and B"). An unanswered ask-condition (no
    /// matching key, or a blank answer — e.g. the report's saved definition was run directly,
    /// bypassing the prompt entirely) is left with ValueMode "ask" and an empty Value, which
    /// BuildConditionClause's existing empty-value guard already treats as a no-op.</summary>
    internal static FilterGroup? ResolveAskAnswers(FilterGroup? group, IReadOnlyDictionary<string, string>? answers, List<int> path)
    {
        if (group is null) return null;
        var nodes = new List<FilterNode>();
        for (var i = 0; i < group.Nodes.Count; i++)
        {
            var n = group.Nodes[i];
            var childPath = new List<int>(path) { i };
            FilterCondition? newCondition = n.Condition;
            if (n.Condition is { } cond && string.Equals(cond.ValueMode, "ask", StringComparison.OrdinalIgnoreCase))
            {
                var key = string.Join("-", childPath);
                if (answers != null && answers.TryGetValue(key, out var answer) && !string.IsNullOrEmpty(answer))
                {
                    newCondition = new FilterCondition
                    {
                        FieldId = cond.FieldId, Operator = cond.Operator, SubField = cond.SubField,
                        Value = answer, ValueMode = "literal", ValueFieldId = null,
                    };
                }
            }
            nodes.Add(new FilterNode
            {
                Condition = newCondition,
                Group = ResolveAskAnswers(n.Group, answers, childPath),
            });
        }
        return new FilterGroup { Logic = group.Logic, Nodes = nodes };
    }

    /// <summary>Resolves the Date-group's relative value-mode tiers (today/yesterday/tomorrow/
    /// pastDays/futureDays — the "day(s) in the past/future" tiers carry the day count in
    /// cond.Value) into a literal date string, matching the same "resolve one layer above the SQL
    /// builder" shape as the other resolvers in this file. "Today" is today in <paramref name="zone"/>, the
    /// app's time zone (UTC when none is given). With <paramref name="fieldsByFid"/> a whole-day condition on a
    /// Date &amp; Time field then becomes the exact instants that bound that day in the zone (<see cref="DateFilterZone"/>);
    /// without it, or for a UTC app, nothing else changes. Non-Date-group conditions and any other ValueMode pass through unchanged.
    ///
    /// during/notDuring conditions (duringCurrent/duringPrevious/duringNext, "count:unit" in
    /// Value — see the frontend's filter-condition-operators.ts) are a special case: unlike every
    /// other tier here, they don't resolve to a single literal — they resolve to a RANGE, so the
    /// condition NODE itself gets replaced with a small {gte,lte}/{lt,gt} GROUP instead (see
    /// ResolveDuringCondition). This is transparent to every downstream consumer of the resolved
    /// tree (the SQL builder, ODataFilterBuilder) since by the time they see it, "during"/
    /// "notDuring" no longer exist — only the gt/gte/lt/lte operators they already support.</summary>
    public static FilterGroup? ResolveDateValueModeConditions(FilterGroup? group, TimeZoneInfo? zone = null,
        IReadOnlyDictionary<long, AppField>? fieldsByFid = null)
    {
        if (group is null) return null;
        var today = zone is null ? DateTime.UtcNow.Date : PowerBase.Domain.ValueObjects.AppTimeZone.LocalToday(zone);
        var resolved = new FilterGroup
        {
            Logic = group.Logic,
            Nodes = group.Nodes.Select(n => ResolveDateNode(n, today, zone, fieldsByFid)).ToList(),
        };
        return DateFilterZone.ToInstants(resolved, fieldsByFid, zone);
    }

    private static FilterNode ResolveDateNode(FilterNode n, DateTime today, TimeZoneInfo? zone, IReadOnlyDictionary<long, AppField>? fieldsByFid)
    {
        if (n.Condition is { } cond)
        {
            var duringGroup = ResolveDuringCondition(cond, today);
            return duringGroup is not null
                ? new FilterNode { Group = duringGroup }
                : new FilterNode { Condition = ResolveDateCondition(cond, today) };
        }
        // The nested group is resolved against the same anchor; the instants for the whole tree are worked out once, by the outermost call.
        return new FilterNode { Group = ResolveDateValueModeConditions(n.Group, zone) };
    }

    private static FilterCondition ResolveDateCondition(FilterCondition cond, DateTime today)
    {
        const string isoFormat = "yyyy-MM-dd";
        string? resolved = cond.ValueMode switch
        {
            "today" => today.ToString(isoFormat),
            "yesterday" => today.AddDays(-1).ToString(isoFormat),
            "tomorrow" => today.AddDays(1).ToString(isoFormat),
            "pastDays" => int.TryParse(cond.Value, out var pd) ? today.AddDays(-pd).ToString(isoFormat) : null,
            "futureDays" => int.TryParse(cond.Value, out var fd) ? today.AddDays(fd).ToString(isoFormat) : null,
            _ => null,
        };
        if (resolved is null) return cond;
        // The answer now depends on today's date: the result cache keeps it only for its short time.
        ReportReadScope.MarkShortLived();
        return new FilterCondition
        {
            FieldId = cond.FieldId, Operator = cond.Operator, SubField = cond.SubField,
            Value = resolved, ValueMode = "literal", ValueFieldId = null, ValueType = cond.ValueType,
        };
    }

    private static readonly HashSet<string> DuringUnits = new(StringComparer.OrdinalIgnoreCase)
        { "day", "week", "month", "quarter", "year" };

    /// <summary>Expands a during/notDuring condition into a literal date-range group — "is during"
    /// becomes an AND of {gte start, lte end}, "is not during" an OR of {lt start, gt end}.
    /// Returns null for every other operator, so ResolveDateNode falls back to the normal
    /// single-literal ResolveDateCondition path unchanged.</summary>
    private static FilterGroup? ResolveDuringCondition(FilterCondition cond, DateTime today)
    {
        var isDuring = string.Equals(cond.Operator, "during", StringComparison.OrdinalIgnoreCase);
        var isNotDuring = string.Equals(cond.Operator, "notDuring", StringComparison.OrdinalIgnoreCase);
        if (!isDuring && !isNotDuring) return null;
        // A range around today's date: the result cache keeps the answer only for its short time.
        ReportReadScope.MarkShortLived();

        var (count, unit) = ParseDuringValue(cond.Value);
        var (start, end) = ComputeDuringRange(cond.ValueMode, count, unit, today);
        const string isoFormat = "yyyy-MM-dd";

        FilterCondition Cond(string op, DateTime value) => new()
        {
            FieldId = cond.FieldId, SubField = cond.SubField,
            Operator = op, Value = value.ToString(isoFormat), ValueMode = "literal", ValueType = cond.ValueType,
        };

        return isDuring
            ? new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = Cond("gte", start) }, new FilterNode { Condition = Cond("lte", end) }] }
            : new FilterGroup { Logic = "or", Nodes = [new FilterNode { Condition = Cond("lt", start) }, new FilterNode { Condition = Cond("gt", end) }] };
    }

    /// <summary>FilterCondition.Value for during/notDuring is "count:unit" (e.g. "2:month") — see
    /// DuringValue/parseDuringValue in the frontend's filter-condition-operators.ts. Malformed or
    /// missing input falls back to 1 week, the same permissive-default spirit as a blank
    /// pastDays/futureDays count elsewhere in this file.</summary>
    private static (int Count, string Unit) ParseDuringValue(string? value)
    {
        var parts = (value ?? "").Split(':');
        var unit = parts.Length == 2 && DuringUnits.Contains(parts[1]) ? parts[1] : "week";
        var count = parts.Length >= 1 && int.TryParse(parts[0], out var c) && c > 0 ? c : 1;
        return (count, unit);
    }

    /// <summary>Mirrors the frontend's pb-filter-value-control.component.ts duringRangePreview
    /// computation exactly (startOfPeriod/addUnits/endOfPeriod) — kept in lockstep so the preview
    /// shown at edit time matches what the report actually filters on at run time. "The previous/
    /// next N &lt;unit&gt;" excludes the current, still-in-progress period (e.g. today inside this
    /// week, "the previous 1 week" is the last full Mon-Sun week, not the 7 days ending today).</summary>
    private static (DateTime Start, DateTime End) ComputeDuringRange(string? valueMode, int count, string unit, DateTime today)
    {
        var curStart = StartOfDuringPeriod(today, unit);
        var curEnd = EndOfDuringPeriod(curStart, unit);

        if (string.Equals(valueMode, "duringPrevious", StringComparison.OrdinalIgnoreCase))
            return (AddDuringUnits(curStart, unit, -count), curStart.AddDays(-1));

        if (string.Equals(valueMode, "duringNext", StringComparison.OrdinalIgnoreCase))
            return (curEnd.AddDays(1), EndOfDuringPeriod(AddDuringUnits(curStart, unit, count), unit));

        // duringCurrent, and any unrecognized ValueMode (same permissive fallback as the rest of
        // this resolver: an unresolvable relative mode passes through as-is elsewhere; here there
        // is no "as-is" to fall back to, so "the current period" is the safest default).
        return (curStart, curEnd);
    }

    /// <summary>Monday-start week — matches RecordRepository.BuildGroupByExpr's existing "Week"
    /// grouping convention (DATEADD(WEEK, DATEDIFF(WEEK, 0, col), 0), which floors to Monday
    /// since SQL Server's day 0, 1900-01-01, was itself a Monday) — kept consistent with grouping
    /// elsewhere in the SAME report builder rather than, say, Quickbase's own Sunday-start weeks.</summary>
    private static DateTime StartOfDuringPeriod(DateTime d, string unit) => unit.ToLowerInvariant() switch
    {
        "day" => d.Date,
        "month" => new DateTime(d.Year, d.Month, 1),
        "quarter" => new DateTime(d.Year, ((d.Month - 1) / 3) * 3 + 1, 1),
        "year" => new DateTime(d.Year, 1, 1),
        _ => d.Date.AddDays(d.DayOfWeek == DayOfWeek.Sunday ? -6 : 1 - (int)d.DayOfWeek), // "week" + fallback
    };

    private static DateTime AddDuringUnits(DateTime d, string unit, int amount) => unit.ToLowerInvariant() switch
    {
        "day" => d.AddDays(amount),
        "month" => d.AddMonths(amount),
        "quarter" => d.AddMonths(amount * 3),
        "year" => d.AddYears(amount),
        _ => d.AddDays(amount * 7), // "week" + fallback
    };

    /// <summary>Last day of the SAME period that periodStart begins (periodStart must already be
    /// period-aligned — i.e. come from StartOfDuringPeriod/AddDuringUnits-on-a-period-start, not
    /// an arbitrary date).</summary>
    private static DateTime EndOfDuringPeriod(DateTime periodStart, string unit) => AddDuringUnits(periodStart, unit, 1).AddDays(-1);

    // Static (the user repository passed in) so a summary field's matching criteria resolve exactly
    // like a report's filter — see RelationalProjector.ResolveCriteriaValuesAsync.
    /// <param name="appUserRepo">When given (with <paramref name="appId"/>), contains / wildcard match on a user
    /// field search the app's users by name or email and become a filter on the matching users' ids — a user
    /// field stores an id, so the typed text could never be compared to it directly.</param>
    public static async Task<FilterGroup?> ResolveUserFieldValuesAsync(
        FilterGroup? group, IReadOnlyDictionary<long, AppField> fieldLookup, long currentUserId,
        IDictionary<Guid, long> guidCache, IUserRepository userRepo, CancellationToken ct,
        IAppUserRepository? appUserRepo = null, long appId = 0,
        string? currentUserEmail = null, string? currentUserName = null)
    {
        if (group is null) return null;
        var nodes = new List<FilterNode>();
        foreach (var n in group.Nodes)
        {
            FilterCondition? newCondition = n.Condition;
            if (n.Condition is { } cond)
            {
                var hasIdentity = !string.IsNullOrWhiteSpace(currentUserEmail) || !string.IsNullOrWhiteSpace(currentUserName);
                if (hasIdentity
                    && string.Equals(cond.Operator, "isCurrentUser", StringComparison.OrdinalIgnoreCase)
                    && fieldLookup.TryGetValue(cond.FieldId, out var formulaUserField)
                    && FormulaFilterSorter.EffectiveTypeCode(formulaUserField) is "Formula_User" or "Formula_ListUser")
                {
                    // A formula's user is whatever the formula builds: [Record Owner] gives the id, but ToUser([Name])
                    // or ToUser([Email]) gives the text itself as the user's identity. Match the current user by id,
                    // email or name so both kinds of formula work.
                    var listOfUsers = FormulaFilterSorter.EffectiveTypeCode(formulaUserField) == "Formula_ListUser";
                    var matchName = await IsNameUniqueInAppAsync(appUserRepo, appId, currentUserName, ct);
                    nodes.Add(new FilterNode { Group = CurrentUserIdentityGroup(cond.FieldId, listOfUsers, false, currentUserId, currentUserEmail, matchName ? currentUserName : null) });
                    continue;
                }
                else if (hasIdentity
                    && string.Equals(cond.Operator, "isNotCurrentUser", StringComparison.OrdinalIgnoreCase)
                    && fieldLookup.TryGetValue(cond.FieldId, out var formulaUserField2)
                    && FormulaFilterSorter.EffectiveTypeCode(formulaUserField2) is "Formula_User" or "Formula_ListUser")
                {
                    var listOfUsers2 = FormulaFilterSorter.EffectiveTypeCode(formulaUserField2) == "Formula_ListUser";
                    var matchName2 = await IsNameUniqueInAppAsync(appUserRepo, appId, currentUserName, ct);
                    nodes.Add(new FilterNode { Group = CurrentUserIdentityGroup(cond.FieldId, listOfUsers2, true, currentUserId, currentUserEmail, matchName2 ? currentUserName : null) });
                    continue;
                }
                else if (string.Equals(cond.Operator, "isCurrentUser", StringComparison.OrdinalIgnoreCase))
                {
                    // On a list of users (MultiUser, Formula_ListUser) "is the current user" means the list contains
                    // them — an exact match would only ever find lists holding nobody else.
                    var isUserList = fieldLookup.TryGetValue(cond.FieldId, out var userField) && userField.TypeCode is "MultiUser" or "Formula_ListUser";
                    newCondition = new FilterCondition { FieldId = cond.FieldId, Operator = isUserList ? "includes" : "eq", Value = currentUserId.ToString() };
                }
                else if (string.Equals(cond.Operator, "isNotCurrentUser", StringComparison.OrdinalIgnoreCase))
                {
                    var isUserList = fieldLookup.TryGetValue(cond.FieldId, out var userField) && userField.TypeCode is "MultiUser" or "Formula_ListUser";
                    nodes.Add(new FilterNode { Group = NotCurrentUserGroup(cond.FieldId, isUserList, currentUserId) });
                    continue;
                }
                else if (appUserRepo is not null
                    && UserTextOperators.Contains(cond.Operator)
                    && !string.IsNullOrWhiteSpace(cond.Value)
                    && (cond.ValueMode is null || string.Equals(cond.ValueMode, "literal", StringComparison.OrdinalIgnoreCase))
                    && fieldLookup.TryGetValue(cond.FieldId, out var textField)
                    && FormulaFilterSorter.EffectiveTypeCode(textField) is "User" or "MultiUser" or "Formula_User" or "Formula_ListUser")
                {
                    newCondition = await ResolveUserTextConditionAsync(
                        cond, FormulaFilterSorter.EffectiveTypeCode(textField)!, guidCache, userRepo, appUserRepo, appId, ct);
                }
                else if (!string.IsNullOrEmpty(cond.Value)
                    && (cond.ValueMode is null || string.Equals(cond.ValueMode, "literal", StringComparison.OrdinalIgnoreCase))
                    && fieldLookup.TryGetValue(cond.FieldId, out var field)
                    && (FormulaFilterSorter.EffectiveTypeCode(field) is "User" or "MultiUser" or "Formula_User" or "Formula_ListUser"))
                {
                    var parts = cond.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var resolvedParts = new List<string>(parts.Length);
                    foreach (var part in parts)
                    {
                        if (Guid.TryParse(part, out var guid))
                        {
                            var longId = await LookupUserIdAsync(guid, guidCache, userRepo, ct);
                            resolvedParts.Add(longId == -1 ? part : longId.ToString());
                        }
                        else
                        {
                            resolvedParts.Add(part);
                        }
                    }
                    newCondition = new FilterCondition
                    {
                        FieldId = cond.FieldId, Operator = cond.Operator, SubField = cond.SubField,
                        ValueMode = cond.ValueMode, ValueFieldId = cond.ValueFieldId,
                        Value = string.Join(",", resolvedParts),
                    };
                }
            }
            nodes.Add(new FilterNode
            {
                Condition = newCondition,
                Group = await ResolveUserFieldValuesAsync(n.Group, fieldLookup, currentUserId, guidCache, userRepo, ct, appUserRepo, appId, currentUserEmail, currentUserName),
            });
        }
        return new FilterGroup { Logic = group.Logic, Nodes = nodes };
    }

    /// <summary>A display name identifies a user only when nobody else in the app shares it - otherwise matching a
    /// formula's text against it would hand one user the records of another with the same name. Without the app's
    /// user list to check against, a name is never trusted.</summary>
    private static async Task<bool> IsNameUniqueInAppAsync(IAppUserRepository? appUserRepo, long appId, string? name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || appUserRepo is null || appId <= 0) return false;
        var users = await appUserRepo.ListByAppIdAsync(appId, ct);
        return users
            .Where(u => string.Equals(u.UserName?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(u => u.UserPublicId)
            .Distinct()
            .Count() <= 1;
    }

    /// <summary>"is the current user" (or, negated, "is not the current user") for a formula that yields a user. Its
    /// value may be the user's id, email or - when it is unique in the app - name, so the field matches when it equals
    /// ANY of those (a list of users: when it includes any of them). Negated: blank, or none of them.</summary>
    public static FilterGroup CurrentUserIdentityGroup(
        long fieldId, bool isUserList, bool negate, long currentUserId, string? email, string? name)
    {
        var identities = new[] { currentUserId.ToString(), email, name }
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var matches = identities.Select(v => new FilterNode
        {
            Condition = new FilterCondition { FieldId = fieldId, Operator = isUserList ? "includes" : "eq", Value = v },
        }).ToList();

        if (!negate) return new FilterGroup { Logic = "or", Nodes = matches };

        var none = identities.Select(v => new FilterNode
        {
            Condition = new FilterCondition { FieldId = fieldId, Operator = isUserList ? "notIncludes" : "ne", Value = v },
        }).ToList();
        return new FilterGroup
        {
            Logic = "or",
            Nodes =
            [
                new FilterNode { Condition = new FilterCondition { FieldId = fieldId, Operator = "isEmpty" } },
                new FilterNode { Group = new FilterGroup { Logic = "and", Nodes = none } },
            ],
        };
    }

    /// <summary>"is not the current user": the field is blank, or (for a list of users) holds nobody but others /
    /// (for a single user) is someone else. A blank user counts as "not the current user", so the records nobody
    /// is assigned to stay visible — a plain "ne" would drop them (NULL never compares as different).</summary>
    public static FilterGroup NotCurrentUserGroup(long fieldId, bool isUserList, long currentUserId) => new()
    {
        Logic = "or",
        Nodes =
        [
            new FilterNode { Condition = new FilterCondition { FieldId = fieldId, Operator = "isEmpty" } },
            new FilterNode { Condition = new FilterCondition { FieldId = fieldId, Operator = isUserList ? "notIncludes" : "ne", Value = currentUserId.ToString() } },
        ],
    };

    /// <summary>A user's public id → the numeric id a user column stores; -1 when the user can't be found
    /// (deleted/unknown) — callers then leave the value as-is, which simply matches nothing.</summary>
    private static async Task<long> LookupUserIdAsync(Guid publicId, IDictionary<Guid, long> guidCache, IUserRepository userRepo, CancellationToken ct)
    {
        if (guidCache.TryGetValue(publicId, out var cached)) return cached;
        long id;
        try { id = (await userRepo.GetByPublicIdAsync(publicId, ct)).Id; }
        catch (Exception) { id = -1; }
        guidCache[publicId] = id;
        return id;
    }

    private static readonly HashSet<string> UserTextOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "contains", "notContains", "wildcard", "notWildcard",
    };

    /// <summary>contains / wildcard match on a user field. The user types a name or email; this finds the
    /// app's users it matches and rewrites the condition onto their ids: a single user is "in" (or "not in") that
    /// set, a list of users "includes" (or "does not include") any of them. No match at all becomes a condition
    /// that matches nothing (or, for the negative operators, everything).</summary>
    private static async Task<FilterCondition> ResolveUserTextConditionAsync(
        FilterCondition cond, string userType, IDictionary<Guid, long> guidCache,
        IUserRepository userRepo, IAppUserRepository appUserRepo, long appId, CancellationToken ct)
    {
        var wildcard = cond.Operator.Contains("ildcard", StringComparison.OrdinalIgnoreCase);
        var negate = cond.Operator.StartsWith("not", StringComparison.OrdinalIgnoreCase);
        var needle = cond.Value!.Trim();

        bool Matches(string? text) => !string.IsNullOrEmpty(text)
            && (wildcard ? FormulaFilterSorter.WildcardMatches(text, needle) : text.Contains(needle, StringComparison.OrdinalIgnoreCase));

        var ids = new List<long>();
        var users = await appUserRepo.ListByAppIdAsync(appId, ct);
        foreach (var publicId in users.Where(u => Matches(u.UserName) || Matches(u.UserEmail)).Select(u => u.UserPublicId).Distinct())
        {
            var id = await LookupUserIdAsync(publicId, guidCache, userRepo, ct);
            if (id != -1) ids.Add(id);
        }
        var idTexts = ids.Count == 0 ? new List<string> { "-1" } : ids.Select(i => i.ToString()).ToList();   // -1: no such user

        var isList = userType is "MultiUser" or "Formula_ListUser";
        return new FilterCondition
        {
            FieldId = cond.FieldId,
            SubField = cond.SubField,
            Operator = isList ? (negate ? "notIncludes" : "includes") : (negate ? "notIn" : "in"),
            Value = isList ? string.Join(",", idTexts) : JsonSerializer.Serialize(idTexts),
        };
    }

    internal static FilterGroup? MergeRuntimeFilters(
        FilterGroup? filterTree,
        IReadOnlyList<AppField> allFields,
        IReadOnlyList<(long FieldId, string Value, string? SubField)>? runtimeFilters)
    {
        if (runtimeFilters is not { Count: > 0 }) return filterTree;

        var runtimeNodes = new List<FilterNode>();

        var fieldDict = new Dictionary<long, AppField>();
        foreach (var f in allFields)
        {
            if (f.Fid.HasValue) fieldDict[(long)f.Fid.Value] = f;
            fieldDict[f.Id] = f;
        }

        // Group by (FieldId, SubField) to support:
        //  - Same-field multi-select → OR'd together
        //  - Different sub-fields of the same Address field → AND'd together
        var groupedFilters = runtimeFilters.GroupBy(rf => (rf.FieldId, rf.SubField ?? string.Empty));

        foreach (var group in groupedFilters)
        {
            var field = fieldDict.GetValueOrDefault(group.Key.FieldId);

            // Use eq for SingleSelect/Boolean/User/numeric types, contains for everything else
            // (free text). For Address sub-fields (JSON path), use eq by default.
            // Numeric types (Number/Currency/Percent/Rating/Duration) must use eq, not contains —
            // "contains" compiles to a SQL LIKE, and LIKE against a numeric column either fails
            // outright or does an imprecise substring match (clicking "10" would also match "110",
            // "210", "1.10", …). This runtime-filter path is exactly what chart drilldown clicks go
            // through (an exact grouped category/series value, e.g. a Quantity value on a chart
            // segment), so an inexact/broken match here was silently breaking drilldown for any
            // numeric category field.
            var firstSubField = string.IsNullOrEmpty(group.Key.Item2) ? null : group.Key.Item2;

            // "fid__rid:value" — a parent's Record ID# scoping a Reference (Report Link, embedded child report): an exact
            // match on the stored column, never the display-key rewrite nor a "contains" (1 would also match 10, 11…).
            if (firstSubField == ReferenceDisplayFilter.RecordIdSubField && field is not null && !ReferenceLinkState.IsLinked(field))
            {
                // The field is no longer a Reference (converted to Text, ...): its column holds plain data, so no record is "of" that
                // parent — match none, without a condition on the column (a JSON read of "Acme" would fail in SQL).
                runtimeNodes.Add(new FilterNode { Condition = new FilterCondition { FieldId = 3, Operator = "eq", Value = "-1" } });
                continue;
            }
            if (firstSubField == ReferenceDisplayFilter.RecordIdSubField && field?.TypeCode == "Reference")
            {
                var ridNodes = group.Select(rf => rf.Value).Where(v => long.TryParse(v, out _))
                    .Select(v => new FilterNode { Condition = new FilterCondition { FieldId = group.Key.FieldId, Operator = "eq", Value = v, ByRecordId = true } })
                    .ToList();
                if (ridNodes.Count == 0) continue;
                runtimeNodes.Add(ridNodes.Count == 1 ? ridNodes[0] : new FilterNode { Group = new FilterGroup { Logic = "or", Nodes = ridNodes } });
                continue;
            }

            // A formula behaves like the stored type it returns (a number formula is matched exactly, a date
            // formula by day) — otherwise it would fall into "contains", an inexact substring match
            // (clicking 10 would also match 110).
            var filterType = FormulaFilterSorter.EffectiveTypeCode(field);
            var operatorName = filterType is "Date" or "DateTime" or "Formula_Date" or "Formula_DateTime"
                ? "date_eq"
                : filterType is "SingleSelect" or "Boolean" or "User" or "Address"
                    or "Number" or "Currency" or "Percent" or "Rating" or "Duration"
                    or "Formula_Number" or "Formula_Duration" or "Formula_Bool" or "Formula_User" ? "eq" : "contains";

            var values = group.Select(rf => rf.Value).ToList();

            // Dates: a value is one day ("2023-09-24") or, from a Summary group combined by Week/Month/Quarter/
            // Year/Decade, a whole bucket ("2023-09-24..2023-09-30", both days inclusive) — so the drilldown opens
            // every record in that period, not just its first day.
            if (operatorName == "date_eq")
            {
                var dateNodes = values
                    .Select(v => DateDrillNode(group.Key.FieldId, v, firstSubField))
                    .OfType<FilterNode>()
                    .ToList();
                if (dateNodes.Count == 0) continue;
                runtimeNodes.Add(dateNodes.Count == 1
                    ? dateNodes[0]
                    : new FilterNode { Group = new FilterGroup { Logic = "or", Nodes = dateNodes } });
                continue;
            }

            // Defensively filter out unparseable values for numeric/date fields to prevent SQL cast errors
            if (filterType is "Number" or "Currency" or "Percent" or "Formula_Number")
            {
                values = values.Where(v => double.TryParse(v, out _)).ToList();
            }
            else if (filterType is "Date" or "DateTime" or "Formula_Date" or "Formula_DateTime")
            {
                values = values.Where(v => DateTime.TryParse(v, out _)).ToList();
            }

            if (values.Count == 0) continue;

            if (values.Count == 1)
            {
                runtimeNodes.Add(new FilterNode
                {
                    Condition = new FilterCondition { FieldId = group.Key.FieldId, Operator = operatorName, Value = values[0], SubField = firstSubField }
                });
            }
            else
            {
                var orNodes = values.Select(v => new FilterNode
                {
                    Condition = new FilterCondition { FieldId = group.Key.FieldId, Operator = operatorName, Value = v, SubField = firstSubField }
                }).ToList();

                runtimeNodes.Add(new FilterNode
                {
                    Group = new FilterGroup { Logic = "or", Nodes = orNodes }
                });
            }
        }

        if (runtimeNodes.Count == 0) return filterTree;

        return MergeInto(filterTree, runtimeNodes);
    }

    /// <summary>One runtime date filter: "from..to" (inclusive days) → on-or-after AND on-or-before; a single date →
    /// that day; anything unparsable → null (dropped, as before, so a bad value can't break the SQL).</summary>
    private static FilterNode? DateDrillNode(long fieldId, string? value, string? subField)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var sep = value.IndexOf("..", StringComparison.Ordinal);
        if (sep > 0)
        {
            var from = value[..sep].Trim();
            var to = value[(sep + 2)..].Trim();
            if (!DateTime.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                || !DateTime.TryParse(to, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return null;
            return new FilterNode
            {
                Group = new FilterGroup
                {
                    Logic = "and",
                    Nodes =
                    [
                        new FilterNode { Condition = new FilterCondition { FieldId = fieldId, Operator = "date_gte", Value = from, SubField = subField } },
                        new FilterNode { Condition = new FilterCondition { FieldId = fieldId, Operator = "date_lte", Value = to, SubField = subField } },
                    ],
                },
            };
        }
        if (!DateTime.TryParse(value, out _)) return null;
        return new FilterNode { Condition = new FilterCondition { FieldId = fieldId, Operator = "date_eq", Value = value, SubField = subField } };
    }

    private static FilterGroup MergeInto(FilterGroup? filterTree, List<FilterNode> runtimeNodes)
    {
        return filterTree == null
            ? new FilterGroup { Logic = "and", Nodes = runtimeNodes }
            : new FilterGroup
            {
                Logic = "and",
                Nodes = [new FilterNode { Group = filterTree }, .. runtimeNodes]
            };
    }

    private async Task<PagedReportRunResult> RunSummaryAsync(
        AppTable table,
        IReadOnlyList<AppField> allFields,
        TableAccessContext access,
        ReportDefinition definition,
        int page, int pageSize,
        string? quickSearch,
        IReadOnlyList<(long FieldId, string Value, string? SubField)>? runtimeFilters,
        FilterGroup? savedAndRuntimeFilterTree,
        bool isMaskedPreview,
        CancellationToken ct,
        bool pageGroups = false,
        string? sortKey = null,
        bool sortDesc = false)
    {
        var visibleFieldIds = access.VisibleFields.Where(f => f.Fid.HasValue).Select(f => (long)f.Fid!.Value).ToHashSet();
        var fieldMap = allFields
            .Where(f => f.Fid.HasValue)
            .GroupBy(f => (long)f.Fid!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        // No group-by configured, or one of the Rows level fields is hidden/unknown — cannot
        // produce a meaningful summary.
        var rowGroupSpecs = ResolveRowGroupLevels(definition, fieldMap, visibleFieldIds);
        if (rowGroupSpecs is null)
        {
            return new PagedReportRunResult { Page = page, PageSize = pageSize };
        }

        // Only aggregate visible fields
        var visibleAggregations = definition.Aggregations
            .Where(a => visibleFieldIds.Contains(a.FieldId))
            .ToList();

        // Chart-only: an optional second grouping dimension ("Series / Group by") that splits each category
        // into multiple datasets. Ignored for plain Summary reports (definition.Chart is always null there).
        AppField? seriesField = null;
        if (definition.Chart?.SeriesFieldId is { } seriesFieldId
            && fieldMap.TryGetValue(seriesFieldId, out var resolvedSeriesField)
            && visibleFieldIds.Contains(seriesFieldId))
        {
            seriesField = resolvedSeriesField;
        }

        // Previously Summary/Chart reports ignored their own saved FilterTree entirely (only
        // role ViewFilter + dynamic/quick-search filters applied) — now AND everything together:
        // saved tree + ad-hoc runtime tree (already merged into savedAndRuntimeFilterTree by the
        // caller) + role ViewFilter + dynamic filters.
        var baseFilterTree = access.ViewFilter;
        if (savedAndRuntimeFilterTree is { Nodes.Count: > 0 })
        {
            baseFilterTree = baseFilterTree == null
                ? savedAndRuntimeFilterTree
                : new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = baseFilterTree }, new FilterNode { Group = savedAndRuntimeFilterTree }] };
        }
        var summaryFilterTree = MergeRuntimeFilters(baseFilterTree, allFields, runtimeFilters);

        // Gauge-only: when the goal is a live data value (not a fixed number), fold an extra
        // aggregation into the same grouped query so it comes back alongside the gauge's own
        // measure, then resolve one overall value from the per-group results below — summed
        // straight across groups for Sum, or count-weighted for Avg (Σ(avg_i × count_i) /
        // Σcount_i), since a plain average-of-per-group-averages would be wrong unless every
        // group happened to have the same size.
        SummaryAggregation? gaugeGoalAggregation = null;
        if (definition.Chart?.ChartType == "Gauge" && definition.Chart.GaugeGoalType == "DataValue"
            && definition.Chart.GaugeGoalFieldId is { } goalFieldId && visibleFieldIds.Contains(goalFieldId))
        {
            gaugeGoalAggregation = new SummaryAggregation { FieldId = goalFieldId, Function = definition.Chart.GaugeGoalFunction ?? "Sum" };
        }
        var aggregationsForQuery = gaugeGoalAggregation is null
            ? visibleAggregations
            : [.. visibleAggregations, gaugeGoalAggregation];

        // Summary formulas: the aggregates their variables read join the same grouped query (the formulas themselves are
        // calculated per output row afterwards). A summary formula can't be ordered by in SQL, see the sort below.
        var summaryFormulaPlan = SummaryFormulaEvaluator.CreatePlan(definition, allFields, table.Id, visibleFieldIds, aggregationsForQuery);
        List<SummaryAggregation> queryAggregations = [.. aggregationsForQuery, .. summaryFormulaPlan.ExtraAggregations];
        var displayAggregations = definition.Aggregations
            .Where(a => visibleFieldIds.Contains(a.FieldId) || summaryFormulaPlan.Has(a.FieldId))
            .ToList();

        var summarySort = ResolveSummarySort(definition, rowGroupSpecs, queryAggregations);
        var seriesMode = definition.Chart?.SeriesMode ?? "EqualValues";
        // A Formula/Lookup/Summary field has no column, so SQL can't group by or aggregate it (it fails with
        // "Invalid column name" and the report never loads) — those reports are summarized in memory instead.
        // A Ready stored Lookup / Summary / Formula (c_{fid}) is grouped, aggregated and filtered in SQL like a stored field, over every
        // record — handed to SQL as a stand-in of its value type. Not Ready (or compute off for the tenant): today's in-memory path.
        var ready = _materialized is null ? new HashSet<long>() : await _materialized.ReadyFieldIdsAsync(ct);
        var sql = SummarySqlFields.For(ready, allFields, rowGroupSpecs, seriesField);
        // Runtime field cache (P5b): a runtime field whose cache is Ready for this viewer is grouped, filtered and aggregated in SQL too.
        if (_runtimeCache is not null && await _runtimeCache.ReadyFieldsAsync(table.Id, _queryContext.UserId, ct) is { Count: > 0 } runtimeReady)
            sql = RuntimeCache.RuntimeCacheValues.ForSummary(sql, runtimeReady);
        // A Date & Time group (day, week, month ...) is bucketed in the app's zone, as the SQL path does; a summary formula reads "today" in it too.
        var summaryZone = _appRepo is null ? null : PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc((await _appRepo.GetByIdAsync(table.AppId, ct)).TimeZoneId);
        var rows = InMemorySummarizer.IsRequired(sql.RowGroups, queryAggregations, sql.Series, sql.Fields, summaryFilterTree)
            ? await InMemorySummarizer.SummarizeAsync(
                _recordRepo, _relationalProjector, _formulaProjector,
                table, rowGroupSpecs, queryAggregations, allFields,
                summaryFilterTree, access.RestrictToCreatedBy, seriesField, seriesMode, summarySort, ct,
                new InMemorySummarizer.SummaryRunSettings(_logger, _summaryWorkers, _summaryOptions, Kind: "summary", Monitor: _summaryMonitor, TenantId: _queryContext.TenantId),
                summaryZone)
            : await _recordRepo.SummarizeAsync(
                table, sql.RowGroups, queryAggregations, sql.Fields,
                filterTree: summaryFilterTree, restrictToCreatedBy: access.RestrictToCreatedBy,
                seriesField: sql.Series, seriesMode: seriesMode, sort: summarySort, ct: ct);
        rows = SummaryFormulaEvaluator.Apply(rows, summaryFormulaPlan, summaryZone);
        if (definition.SummarySortFields.Any(f => f.AggregationFieldId is { } id && SummaryFormulaFields.IsSummaryFormulaFid(id)))
            rows = SummaryFormulaEvaluator.Sort(rows, definition.SummarySortFields, rowGroupSpecs.Count, fieldMap);

        // SummarizeAsync groups by the raw stored value — for a User field that's the numeric
        // user ID, not a display name (unlike RunTableAsync's rows, which already go through
        // ResolveUserNamesAsync). Resolve here too so Summary/Chart categories and series show
        // "Jane Doe" instead of "4". One lookup map per Rows level (a report can have several
        // User-typed levels, or the same level's field could be User-typed at any position).
        var rowGroupUserNames = new List<IReadOnlyDictionary<long, string>?>();
        for (var i = 0; i < rowGroupSpecs.Count; i++)
        {
            if (rowGroupSpecs[i].Field.TypeCode is not ("User" or "MultiUser" or "Formula_User")) { rowGroupUserNames.Add(null); continue; }
            var levelKeyName = $"GroupValue{i}";
            var ids = rows
                .Select(r => r.TryGetValue(levelKeyName, out var v) ? v : null)
                .Where(v => v is not null && long.TryParse(v.ToString(), out _))
                .Select(v => long.Parse(v!.ToString()!))
                .ToHashSet();
            rowGroupUserNames.Add(ids.Count > 0 ? await _userRepo.GetNamesByIdsAsync(ids, ct) : new Dictionary<long, string>());
        }
        IReadOnlyDictionary<long, string>? seriesUserNames = null;
        if (seriesField?.TypeCode is "User" or "MultiUser" or "Formula_User")
        {
            var ids = rows
                .Select(r => r.TryGetValue("SeriesValue", out var v) ? v : null)
                .Where(v => v is not null && long.TryParse(v.ToString(), out _))
                .Select(v => long.Parse(v!.ToString()!))
                .ToHashSet();
            if (ids.Count > 0)
                seriesUserNames = await _userRepo.GetNamesByIdsAsync(ids, ct);
        }

        decimal? resolvedGaugeGoalValue = null;
        if (gaugeGoalAggregation is not null && fieldMap.TryGetValue(gaugeGoalAggregation.FieldId, out var goalField))
        {
            var goalAlias = $"{gaugeGoalAggregation.Function}_{goalField.Name.Replace(" ", "_")}";
            if (string.Equals(gaugeGoalAggregation.Function, "Avg", StringComparison.OrdinalIgnoreCase))
            {
                decimal weightedSum = 0;
                long totalCount = 0;
                foreach (var row in rows)
                {
                    var count = row.TryGetValue("Count", out var c) && c is not null ? Convert.ToInt64(c) : 0;
                    var val = row.TryGetValue(goalAlias, out var v) && v is not null ? Convert.ToDecimal(v) : 0m;
                    weightedSum += val * count;
                    totalCount += count;
                }
                resolvedGaugeGoalValue = totalCount > 0 ? weightedSum / totalCount : 0m;
            }
            else
            {
                resolvedGaugeGoalValue = rows.Sum(row => row.TryGetValue(goalAlias, out var v) && v is not null ? Convert.ToDecimal(v) : 0m);
            }
        }

        // Build alias→unique-key map — NOT alias→fieldId. A user can aggregate the SAME field
        // with several different functions (e.g. Sum and Avg of Amount), and those columns
        // share a FieldId — keying by FieldId alone collapses them onto the same row/column
        // slot, so every one of them silently displays whichever aggregation's value happened
        // to be written last. Key is a synthetic, always-unique-per-column identifier instead.
        // Identify columns displayed as percent-of-total and compute their totals.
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

        // Remap SQL alias keys to unique row keys; apply percent transform where configured.
        // Single-level reports (every Chart report, and every Summary report saved before
        // RowGroupLevels existed) keep the original bare-fieldId key — chart-config.util.ts's
        // buildChartJsConfig hardcodes `catKey = String(groupByFieldId)` rather than looking the
        // column up by its actual key, so changing this format for the single-level case breaks
        // every chart. Only 2+ levels switch to "row{i}_{fieldId}": Rows allows the SAME field to
        // appear at more than one level (e.g. "Category" as both level 2 and the last level),
        // which a plain fieldId key would collide on — the index makes each level's slot unique
        // (same convention as aggAliasToKey below), and is safe there since Chart/legacy-single
        // code never reaches the multi-level path (ChartReportConfigValidator forbids
        // RowGroupLevels outright).
        var rowGroupKeys = rowGroupSpecs.Count == 1
            ? [(rowGroupSpecs[0].Field.Fid ?? rowGroupSpecs[0].Field.Id).ToString()]
            : rowGroupSpecs.Select((g, i) => $"row{i}_{g.Field.Fid ?? g.Field.Id}").ToList();
        var seriesKey = seriesField is not null ? (seriesField.Fid ?? seriesField.Id).ToString() : null;
        var items = rows.Select(row =>
        {
            var fields = new Dictionary<string, object?>();
            for (var i = 0; i < rowGroupSpecs.Count; i++)
            {
                fields[rowGroupKeys[i]] = ResolveGroupOrSeriesValue(
                    row.TryGetValue($"GroupValue{i}", out var gv) ? gv : null, rowGroupUserNames[i]);
            }
            fields["0"] = row.TryGetValue("Count", out var cnt) ? cnt : null;
            if (seriesKey is not null)
                fields[seriesKey] = ResolveGroupOrSeriesValue(
                    row.TryGetValue("SeriesValue", out var sv) ? sv : null, seriesUserNames);
            foreach (var (alias, key) in aggAliasToKey)
            {
                if (!row.TryGetValue(alias, out var val)) continue;
                if (percentAliases.Contains(alias) && columnTotals.TryGetValue(alias, out var total) && total != 0)
                    fields[key] = Math.Round(Convert.ToDouble(val ?? 0) / total * 100, 2);
                else
                    fields[key] = val;
            }
            return new RecordResult { Id = Guid.Empty, CreatedOn = DateTime.UtcNow, Fields = fields };
        }).ToList();

        // Synthetic columns: one per Rows group level, then Count, then (optional) crosstab
        // series field, then one per visible aggregation. Key must match the keys used in
        // `fields` above, or the frontend can't look up the values by column — FieldId alone is
        // NOT sufficient here (see rowGroupKeys/aggAliasToKey above).
        var columns = new List<ReportColumnInfo>();
        for (var i = 0; i < rowGroupSpecs.Count; i++)
        {
            var f = rowGroupSpecs[i].Field;
            columns.Add(new ReportColumnInfo { FieldId = f.Fid ?? f.Id, Key = rowGroupKeys[i], Name = string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label, TypeCode = f.TypeCode, ResultTypeCode = RelationshipTypeLabel.ValueType(f.TypeCode, f.Settings) });
        }
        columns.Add(new() { FieldId = 0, Key = "0", Name = "Count", TypeCode = "Number" });
        if (seriesField is not null)
        {
            columns.Add(new ReportColumnInfo { FieldId = seriesField.Fid ?? seriesField.Id, Key = seriesKey!, Name = string.IsNullOrWhiteSpace(seriesField.Label) ? seriesField.Name : seriesField.Label, TypeCode = seriesField.TypeCode, ResultTypeCode = RelationshipTypeLabel.ValueType(seriesField.TypeCode, seriesField.Settings) });
        }
        for (var i = 0; i < displayAggregations.Count; i++)
        {
            var agg = displayAggregations[i];
            if (summaryFormulaPlan.Find(agg.FieldId) is { } summaryFormula)
            {
                columns.Add(new ReportColumnInfo
                {
                    FieldId = agg.FieldId, Key = $"agg{i}_{agg.FieldId}", Name = summaryFormula.Name,
                    TypeCode = SummaryFormulaFields.ColumnTypeCode(summaryFormula),
                });
                continue;
            }
            if (fieldMap.TryGetValue(agg.FieldId, out var aggField))
            {
                var fieldName = string.IsNullOrWhiteSpace(aggField.Label) ? aggField.Name : aggField.Label;
                var label = agg.DisplayAs == "PercentOfColumnTotal"
                    ? $"{agg.Function} of {fieldName} (%)"
                    : $"{agg.Function} of {fieldName}";
                // Max/Min return a value from the source field's own domain (e.g. Max of a Date
                // field is a date, not a count/sum) — the frontend needs the real TypeCode to
                // render it correctly (formatDate vs formatNumber), not the generic "Number"
                // every other aggregation function actually produces.
                var columnTypeCode = agg.Function is "Max" or "Min" ? aggField.TypeCode : "Number";
                columns.Add(new ReportColumnInfo { FieldId = aggField.Fid ?? aggField.Id, Key = $"agg{i}_{agg.FieldId}", Name = label, TypeCode = columnTypeCode });
            }
        }

        // Paged Summary (the report viewer, like a Table report): sort every group, work out the grand totals over every
        // group, then hand back just the requested page. Not for a crosstab ("Group columns"): its pivot rows are built from
        // several flat rows each, so a page of flat rows would split them.
        // Paged crosstab Summary: a pivot row is one combination of Rows-level values, built from several flat rows (one per
        // column value). Page by pivot row — every flat row of a pivot row on the page is returned, so no row is split —
        // and work out every column's totals, each pivot row's totals and the grand totals here, over ALL groups.
        if (pageGroups && seriesField is not null)
        {
            static string KeyOf(object? v) => v is null ? "\u0000" : v.ToString() ?? "\u0000";
            string RowKeyOf(RecordResult r) => string.Join("\u0001", rowGroupKeys.Select(k => KeyOf(r.Fields.GetValueOrDefault(k))));

            var pivotOrder = new List<string>();
            var pivotItems = new Dictionary<string, List<RecordResult>>();
            var columnItems = new Dictionary<string, (object? Value, List<RecordResult> Items)>();
            foreach (var item in items)
            {
                var rowKey = RowKeyOf(item);
                if (!pivotItems.TryGetValue(rowKey, out var list))
                {
                    pivotItems[rowKey] = list = [];
                    pivotOrder.Add(rowKey);
                }
                list.Add(item);

                var seriesValue = item.Fields.GetValueOrDefault(seriesKey!);
                var colKey = KeyOf(seriesValue);
                if (!columnItems.TryGetValue(colKey, out var col))
                    columnItems[colKey] = col = (seriesValue, []);
                col.Items.Add(item);
            }

            var pagePivotKeys = pivotOrder.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            CrosstabSummaryResult? crosstab = null;
            if (!definition.HideTotals)
            {
                crosstab = new CrosstabSummaryResult
                {
                    Columns = columnItems.Values
                        .Select(c => new CrosstabColumnTotals { Value = c.Value, Totals = SummaryGrandTotals(c.Items, displayAggregations, summaryFormulaPlan.Has) })
                        .ToList(),
                    Rows = pagePivotKeys
                        .Select(k => new CrosstabRowTotals
                        {
                            Values = rowGroupKeys.Select(rk => pivotItems[k][0].Fields.GetValueOrDefault(rk)).ToList(),
                            Totals = SummaryGrandTotals(pivotItems[k], displayAggregations, summaryFormulaPlan.Has),
                        })
                        .ToList(),
                };
            }
            else
            {
                // Totals hidden: the column list is still needed so every page shows the same column headers.
                crosstab = new CrosstabSummaryResult
                {
                    Columns = columnItems.Values.Select(c => new CrosstabColumnTotals { Value = c.Value }).ToList(),
                };
            }

            return new PagedReportRunResult
            {
                Items = pagePivotKeys.SelectMany(k => pivotItems[k]).ToList(),
                Columns = columns,
                TotalCount = pivotOrder.Count,
                Page = page,
                PageSize = pageSize,
                IsDataMasked = isMaskedPreview,
                SummaryTotals = definition.HideTotals ? new Dictionary<string, decimal?>() : SummaryGrandTotals(items, displayAggregations, summaryFormulaPlan.Has),
                CrosstabSummary = crosstab,
            };
        }

        if (pageGroups && seriesField is null)
        {
            if (!string.IsNullOrEmpty(sortKey))
                items = SortSummaryItems(items, sortKey, sortDesc);
            var summaryTotals = definition.HideTotals ? null : SummaryGrandTotals(items, displayAggregations, summaryFormulaPlan.Has);
            var pageItems = items.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            return new PagedReportRunResult
            {
                Items = pageItems,
                Columns = columns,
                TotalCount = items.Count,
                Page = page,
                PageSize = pageSize,
                IsDataMasked = isMaskedPreview,
                SummaryTotals = summaryTotals ?? new Dictionary<string, decimal?>(),
            };
        }

        return new PagedReportRunResult
        {
            Items = items,
            Columns = columns,
            TotalCount = rows.Count,
            Page = 1,
            PageSize = rows.Count > 0 ? rows.Count : pageSize,
            IsDataMasked = isMaskedPreview,
            ResolvedGaugeGoalValue = resolvedGaugeGoalValue,
        };
    }

    private static decimal? SummaryNumber(object? v)
    {
        if (v is null) return null;
        if (v is System.Text.Json.JsonElement je)
            return je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetDecimal(out var jd) ? jd : null;
        if (v is string s)
            return decimal.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var sd) ? sd : null;
        if (v is bool or DateTime or DateTimeOffset) return null;
        try { return Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture); }
        catch { return null; }
    }

    /// <summary>Sorts Summary groups by one column Key — numerically when both values are numbers (a blank counts as 0,
    /// like the viewer's own sort), otherwise as text.</summary>
    private static List<RecordResult> SortSummaryItems(List<RecordResult> items, string key, bool desc)
    {
        int Compare(RecordResult a, RecordResult b)
        {
            var av = a.Fields.TryGetValue(key, out var x) ? x : null;
            var bv = b.Fields.TryGetValue(key, out var y) ? y : null;
            var an = av is null ? 0m : SummaryNumber(av);
            var bn = bv is null ? 0m : SummaryNumber(bv);
            int result = an.HasValue && bn.HasValue
                ? an.Value.CompareTo(bn.Value)
                : string.Compare(av?.ToString(), bv?.ToString(), StringComparison.OrdinalIgnoreCase);
            return desc ? -result : result;
        }
        var sorted = items.ToList();
        // List.Sort isn't stable — keep equal groups in their original (Rows) order.
        var index = sorted.Select((r, i) => (r, i)).ToDictionary(t => t.r, t => t.i);
        sorted.Sort((a, b) => { var c = Compare(a, b); return c != 0 ? c : index[a].CompareTo(index[b]); });
        return sorted;
    }

    /// <summary>The paged Summary's grand-totals row over EVERY group, recombined per aggregate function the same way the
    /// viewer does it for an unpaged report: Count/Sum add up, Avg is weighted by each group's Count, Min/Max take the
    /// extreme. Distinct Count, Std Dev, Median, summary formulas and % of total can't be recombined from per-group
    /// values — those keys map to null (the viewer shows "100%" for % of total itself).</summary>
    private static Dictionary<string, decimal?> SummaryGrandTotals(
        List<RecordResult> items, List<SummaryAggregation> displayAggregations, Func<long, bool> isSummaryFormula)
    {
        var totals = new Dictionary<string, decimal?>
        {
            ["0"] = items.Sum(r => SummaryNumber(r.Fields.GetValueOrDefault("0")) ?? 0m),
        };
        for (var i = 0; i < displayAggregations.Count; i++)
        {
            var agg = displayAggregations[i];
            var key = $"agg{i}_{agg.FieldId}";
            if (isSummaryFormula(agg.FieldId) || agg.DisplayAs == "PercentOfColumnTotal") { totals[key] = null; continue; }
            var values = items.Select(r => SummaryNumber(r.Fields.GetValueOrDefault(key))).Where(v => v.HasValue).Select(v => v!.Value).ToList();
            switch (agg.Function)
            {
                case "Sum":
                case "Count":
                    totals[key] = values.Sum();
                    break;
                case "Avg":
                    decimal weighted = 0, count = 0;
                    foreach (var r in items)
                    {
                        if (SummaryNumber(r.Fields.GetValueOrDefault(key)) is not { } avg) continue;
                        var c = SummaryNumber(r.Fields.GetValueOrDefault("0")) ?? 0m;
                        weighted += avg * c;
                        count += c;
                    }
                    totals[key] = count > 0 ? weighted / count : null;
                    break;
                case "Min":
                    totals[key] = values.Count > 0 ? values.Min() : null;
                    break;
                case "Max":
                    totals[key] = values.Count > 0 ? values.Max() : null;
                    break;
                default:
                    totals[key] = null;
                    break;
            }
        }
        return totals;
    }

    /// <summary>Resolves Summary's "Rows" group levels — RowGroupLevels (the chained "Group by X,
    /// then by Y, ...") when non-empty, else the legacy single GroupByFieldId/GroupByMode as a
    /// 1-element list (same "empty means legacy fallback" convention TableSortGroup uses for
    /// Table reports). Returns null when there's no grouping configured at all, or when any
    /// level's field is unknown/hidden — RunSummaryAsync/ExportSummaryAsync treat null as "return
    /// an empty result", matching the pre-existing single-field behavior. Shared with
    /// ExportReportQueryHandler (same convention as ResolveUserNamesAsync below).</summary>
    /// <summary>A gauge on "Count" (Quickbase's "Count of records" gauge): it counts the matching records and has no measured field.</summary>
    internal static bool IsCountGauge(ChartConfig? chart) =>
        chart is not null && string.Equals(chart.ChartType, "Gauge", StringComparison.OrdinalIgnoreCase)
        && string.Equals(chart.GaugeFunction, "Count", StringComparison.OrdinalIgnoreCase)
        && chart.GaugeFieldId is null;

    internal static List<(AppField Field, string Mode)>? ResolveRowGroupLevels(
        ReportDefinition definition, Dictionary<long, AppField> fieldMap, HashSet<long> visibleFieldIds)
    {
        var rawLevels = new List<(long FieldId, string Mode)>();
        if (definition.RowGroupLevels.Count > 0)
        {
            foreach (var l in definition.RowGroupLevels)
                rawLevels.Add((l.FieldId, string.IsNullOrWhiteSpace(l.GroupByMode) ? "EqualValues" : l.GroupByMode));
        }
        else if (definition.GroupByFieldId.HasValue)
        {
            rawLevels.Add((definition.GroupByFieldId.Value, string.IsNullOrWhiteSpace(definition.GroupByMode) ? "EqualValues" : definition.GroupByMode));
        }
        else if (IsCountGauge(definition.Chart))
        {
            // A "Count of records" gauge measures no field: its needle is the number of records the filter matches, the sum of the
            // Count column over all groups. Any grouping gives that exact sum, so use one with few groups: Date Created (or Date
            // Modified) by year. Only when the viewer can see neither is it grouped by Record ID# (one group per record, still exact).
            // Records with an empty value fall in one more group, so they are still counted.
            foreach (var (fid, mode) in new[] { (1L, "Year"), (2L, "Year"), (3L, "EqualValues") })
                if (fieldMap.TryGetValue(fid, out var countGroupField) && visibleFieldIds.Contains(fid))
                {
                    var allowed = GroupByModeCategoryHelper.GetAllowedGroupByModesForSummaryOrChart(countGroupField);
                    rawLevels.Add((fid, allowed.Contains(mode, StringComparer.OrdinalIgnoreCase) ? mode : "EqualValues"));
                    break;
                }
        }
        if (rawLevels.Count == 0) return null;

        var resolved = new List<(AppField Field, string Mode)>();
        foreach (var (fieldId, mode) in rawLevels)
        {
            if (!fieldMap.TryGetValue(fieldId, out var field) || !visibleFieldIds.Contains(fieldId)) return null;
            resolved.Add((field, mode));
        }
        return resolved;
    }

    /// <summary>Resolves Summary's SummarySortFields (each identifying a Rows level by index, the
    /// locked Count column, or an aggregation by field+function) into the SQL-facing
    /// SummarizeSortSpec list SummarizeAsync actually understands (Rows level → position in
    /// rowGroupSpecs, aggregation → position in the exact aggregationsForQuery list being passed
    /// to that same call). An entry whose target no longer resolves (e.g. an aggregation that got
    /// removed, or a Rows level index now out of range) is silently dropped rather than failing
    /// the whole report — same "best effort, don't 500 over stale config" spirit as
    /// ResolveRowGroupLevels' sibling checks. Returns null when there's nothing to sort by,
    /// leaving SummarizeAsync's pre-existing default order (ascending by every Rows level)
    /// unchanged — this only ever runs for genuine Summary reports since Chart/Table are
    /// validator-forbidden from populating SummarySortFields at all. Shared with
    /// ExportReportQueryHandler (same convention as ResolveRowGroupLevels/ResolveUserNamesAsync
    /// above).</summary>
    internal static List<SummarizeSortSpec>? ResolveSummarySort(
        ReportDefinition definition, List<(AppField Field, string Mode)> rowGroupSpecs, List<SummaryAggregation> aggregationsForQuery)
    {
        if (definition.SummarySortFields.Count == 0) return null;

        var result = new List<SummarizeSortSpec>();
        foreach (var s in definition.SummarySortFields)
        {
            switch (s.Target)
            {
                case "RowLevel":
                    if (s.LevelIndex is { } levelIndex && levelIndex >= 0 && levelIndex < rowGroupSpecs.Count)
                        result.Add(new SummarizeSortSpec(SummarizeSortTarget.GroupLevel, levelIndex, s.Desc));
                    break;
                case "Count":
                    result.Add(new SummarizeSortSpec(SummarizeSortTarget.Count, 0, s.Desc));
                    break;
                case "Aggregation":
                    var aggIndex = aggregationsForQuery.FindIndex(a =>
                        a.FieldId == s.AggregationFieldId && string.Equals(a.Function, s.AggregationFunction, StringComparison.OrdinalIgnoreCase));
                    if (aggIndex >= 0)
                        result.Add(new SummarizeSortSpec(SummarizeSortTarget.Aggregation, aggIndex, s.Desc));
                    break;
            }
        }
        return result.Count > 0 ? result : null;
    }

    /// <summary>Swaps a raw grouped/series value for its resolved display name when one was
    /// looked up (User/MultiUser group-by or series fields in Summary/Chart reports) — returns
    /// the value unchanged for every other field type, or if the id wasn't in the lookup
    /// (e.g. a deleted user).</summary>
    /// <summary>
    /// Returns "{id}|{name}" for a resolved User/MultiUser group/series value — same composite
    /// convention GetDistinctFieldValuesQueryHandler already uses for the filter dropdown — so
    /// the frontend can display the name while still holding the raw id it needs to build a
    /// correct drilldown filter. The physical column stores the plain numeric core.[User].Id
    /// (see MergeRuntimeFilters/BuildConditionClause), not the display name; a drilldown click
    /// that submitted the display name back as the filter value always matched zero rows.
    /// </summary>
    private static object? ResolveGroupOrSeriesValue(object? rawValue, IReadOnlyDictionary<long, string>? names)
    {
        if (names is null || rawValue is null) return rawValue;
        var raw = rawValue.ToString()!;
        return long.TryParse(raw, out var id) && names.TryGetValue(id, out var name) ? $"{raw}|{name}" : rawValue;
    }

    /// <param name="computed">The rows' projected formula values. When supplied, the user ids a
    /// Formula_User field evaluated to join the same single batched lookup as the stored User
    /// columns, so a formula result (e.g. [Record Owner]) resolves to a name for free.</param>
    internal static async Task<IReadOnlyDictionary<long, string>> ResolveUserNamesAsync(
        IEnumerable<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<AppField> fields,
        IUserRepository userRepo,
        CancellationToken ct,
        IEnumerable<IReadOnlyDictionary<long, object?>>? computed = null)
    {
        // A Lookup of a parent User-typed field carries the parent's raw user id(s) as its
        // projected value — resolve it like the source field it pulls down.
        var userLookupTypes = fields
            .Where(f => f.Fid.HasValue && f.TypeCode == "Lookup")
            .Select(f => (Fid: (long)f.Fid!.Value, Type: RecordResult.UserLookupSourceType(f)))
            .Where(x => x.Type is not null)
            .ToList();

        var hasUserFields = userLookupTypes.Count > 0 || fields.Any(f =>
            f.TypeCode is "User" or "MultiUser" or "File" or "Formula_User" or "Formula_ListUser" ||
            (f.IsSystem && f.PhysicalColumnName is "CreatedBy" or "ModifiedBy"));

        if (!hasUserFields) return new Dictionary<long, string>();

        var ids = new HashSet<long>();
        if (computed is not null)
        {
            var formulaUserFids = fields.Where(f => f.TypeCode == "Formula_User" && f.Fid.HasValue)
                .Select(f => (long)f.Fid!.Value)
                .Concat(userLookupTypes.Where(x => x.Type is "User" or "Formula_User").Select(x => x.Fid))
                .ToList();
            var formulaUserListFids = fields.Where(f => f.TypeCode == "Formula_ListUser" && f.Fid.HasValue)
                .Select(f => (long)f.Fid!.Value)
                .Concat(userLookupTypes.Where(x => x.Type == "Formula_ListUser").Select(x => x.Fid))
                .ToList();
            // A looked-up MultiUser is the parent's stored JSON array of ids ("[12,15]").
            var multiUserLookupFids = userLookupTypes.Where(x => x.Type == "MultiUser").Select(x => x.Fid).ToList();
            foreach (var values in computed)
            {
                foreach (var fid in formulaUserFids)
                    if (values.TryGetValue(fid, out var v) && v is not null && long.TryParse(v.ToString(), out var uid))
                        ids.Add(uid);
                // A Formula_ListUser evaluates to a list of user ids (see FormulaRawValue.ToRaw).
                foreach (var fid in formulaUserListFids)
                    if (values.TryGetValue(fid, out var lv) && lv is IEnumerable<string> listIds)
                        foreach (var raw in listIds)
                            if (long.TryParse(raw, out var luid)) ids.Add(luid);
                foreach (var fid in multiUserLookupFids)
                {
                    if (!values.TryGetValue(fid, out var mv) || mv is null) continue;
                    var str = mv.ToString()!;
                    if (str.TrimStart().StartsWith('['))
                    {
                        try
                        {
                            var parsed = System.Text.Json.JsonSerializer.Deserialize<List<long>>(str);
                            if (parsed != null) foreach (var pid in parsed) ids.Add(pid);
                        }
                        catch { }
                    }
                    else if (long.TryParse(str, out var muid)) ids.Add(muid);
                }
            }
        }
        foreach (var row in rows)
        {
            // System user columns (stored as long)
            foreach (var col in new[] { "CreatedBy", "ModifiedBy" })
            {
                if (row.TryGetValue(col, out var v) && v is not null && long.TryParse(v.ToString(), out var id))
                    ids.Add(id);
            }
            // User/MultiUser field columns
            foreach (var f in fields.Where(f => f.TypeCode is "User" or "MultiUser" && f.Fid.HasValue))
            {
                var col = PowerBase.Domain.Constants.PhysicalNaming.ColumnName(f.Fid!.Value);
                if (!row.TryGetValue(col, out var val) || val is null) continue;
                var str = val.ToString()!;
                if (str.TrimStart().StartsWith('['))
                {
                    try
                    {
                        var parsed = System.Text.Json.JsonSerializer.Deserialize<List<long>>(str);
                        if (parsed != null) foreach (var pid in parsed) ids.Add(pid);
                    }
                    catch { }
                }
                else if (long.TryParse(str, out var uid)) ids.Add(uid);
            }
        }

        return await userRepo.GetNamesByIdsAsync(ids, ct);
    }

    /// <summary>Sibling of <see cref="ResolveUserNamesAsync"/>, but resolves each User/MultiUser
    /// field's internal long id to its public Guid instead of its display name. Used only by
    /// GetRecordQueryHandler (the single-record fetch backing the Add/Edit Record form) — every
    /// other read path (list/table, Summary/Chart, export) wants a ready-to-display name and keeps
    /// using ResolveUserNamesAsync. The Edit form's User/MultiUser picker is keyed by userPublicId
    /// (see AppUserPickerResponse / UserFieldValueResolver, which resolves the picker's submitted
    /// Guid back to this same long id on save) — handing it a display name instead of a Guid left
    /// the picker unable to match any option, showing empty ("Select User") no matter what was
    /// actually saved. The system User fields (Record Owner / Last Modified By) are covered via
    /// their own physical column; the CreatedByName/ModifiedBy name properties still come from
    /// ResolveUserNamesAsync regardless.</summary>
    internal static async Task<IReadOnlyDictionary<long, Guid>> ResolveUserPublicIdsAsync(
        IEnumerable<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<AppField> fields,
        IUserRepository userRepo,
        CancellationToken ct)
    {
        var hasUserFields = fields.Any(f => f.TypeCode is "User" or "MultiUser");
        if (!hasUserFields) return new Dictionary<long, Guid>();

        var ids = new HashSet<long>();
        foreach (var row in rows)
        {
            foreach (var f in fields.Where(f => f.TypeCode is "User" or "MultiUser" && f.Fid.HasValue))
            {
                // Record Owner / Last Modified By are User-typed but store under their own system
                // column; RecordResult.FromRow routes them through this map too, so without their
                // ids here they fell back to the raw numeric id.
                var col = f.IsSystem && !string.IsNullOrEmpty(f.PhysicalColumnName)
                    ? f.PhysicalColumnName!
                    : PowerBase.Domain.Constants.PhysicalNaming.ColumnName(f.Fid!.Value);
                if (!row.TryGetValue(col, out var val) || val is null) continue;
                var str = val.ToString()!;
                if (str.TrimStart().StartsWith('['))
                {
                    try
                    {
                        var parsed = System.Text.Json.JsonSerializer.Deserialize<List<long>>(str);
                        if (parsed != null) foreach (var pid in parsed) ids.Add(pid);
                    }
                    catch { }
                }
                else if (long.TryParse(str, out var uid)) ids.Add(uid);
            }
        }

        return await userRepo.GetPublicIdsByIdsAsync(ids, ct);
    }

    /// <summary>
    /// Extracts field values from a row dictionary where keys can be physical column names (e.g. "f_103", "Id", "CreatedBy"),
    /// numeric strings ("103"), or "fid_103", and maps them by both Fid (long) and Field Id (long) for PipelineFilterEvaluator.
    /// Handles null values, DBNull, dates, and unexpected formats safely.
    /// </summary>
    public static IReadOnlyDictionary<long, object?> ExtractFieldValuesByFid(
        IReadOnlyDictionary<string, object?> row,
        IReadOnlyList<AppField> fields)
    {
        var map = new Dictionary<long, object?>();
        if (row == null || row.Count == 0) return map;

        // 1. Map fields from the table's field list
        foreach (var field in fields)
        {
            var fid = field.Fid.HasValue ? (long)field.Fid.Value : (long?)null;
            var id = field.Id;

            object? val = null;
            bool found = false;

            // Physical column name: e.g. "f_103", "CreatedOn", "CreatedBy", "Id", etc.
            var colName = EncryptedRowFilter.Column(field);
            if (row.TryGetValue(colName, out val))
            {
                found = true;
            }
            else if (fid.HasValue && row.TryGetValue(PhysicalNaming.ColumnName((int)fid.Value), out val))
            {
                found = true;
            }
            else if (fid.HasValue && row.TryGetValue(fid.Value.ToString(CultureInfo.InvariantCulture), out val))
            {
                found = true;
            }
            else if (row.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out val))
            {
                found = true;
            }
            else if (!string.IsNullOrWhiteSpace(field.Name) && row.TryGetValue(field.Name, out val))
            {
                found = true;
            }
            else if (fid.HasValue && row.TryGetValue($"fid_{fid.Value}", out val))
            {
                found = true;
            }

            if (found)
            {
                if (val is DBNull) val = null;
                if (val is DateTime dt) val = dt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

                if (fid.HasValue) map[fid.Value] = val;
                map[id] = val;
            }
        }

        // 2. Map standard system fields if present in row
        if (row.TryGetValue("Id", out var idVal) && idVal is not DBNull)
        {
            map[3] = idVal; // FID 3 is Id / RecordId
        }
        if (row.TryGetValue("CreatedOn", out var createdOnVal) && createdOnVal is not DBNull)
        {
            map[1] = createdOnVal is DateTime dt ? dt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : createdOnVal;
        }
        if (row.TryGetValue("ModifiedOn", out var modOnVal) && modOnVal is not DBNull)
        {
            map[2] = modOnVal is DateTime dt ? dt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : modOnVal;
        }
        if (row.TryGetValue("CreatedBy", out var createdByVal) && createdByVal is not DBNull)
        {
            map[4] = createdByVal;
        }
        if (row.TryGetValue("ModifiedBy", out var modByVal) && modByVal is not DBNull)
        {
            map[5] = modByVal;
        }

        // 3. Scan row for any unmapped keys like "f_103", "fid_103", or numeric strings
        foreach (var kv in row)
        {
            var key = kv.Key;
            var val = kv.Value is DBNull ? null : kv.Value;
            if (val is DateTime dt) val = dt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

            if (key.StartsWith("f_", StringComparison.OrdinalIgnoreCase) && long.TryParse(key.AsSpan(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fNum))
            {
                map.TryAdd(fNum, val);
            }
            else if (key.StartsWith("fid_", StringComparison.OrdinalIgnoreCase) && long.TryParse(key.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fidNum))
            {
                map.TryAdd(fidNum, val);
            }
            else if (long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var directNum))
            {
                map.TryAdd(directNum, val);
            }
        }

        return map;
    }
}
