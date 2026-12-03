using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Formula.Evaluation;
using PowerBase.Formula.Querying;

namespace PowerBase.Application.Formulas;

/// <summary>
/// DB-backed implementation of the cross-table record operations used by the Tier-2
/// formula functions (GetRecords/GetFieldValues/…). Shared across all rows of one
/// projection/evaluation batch so table/field metadata is resolved once and a query
/// budget caps the worst-case fan-out. Cross-table reads are NOT re-filtered by role
/// (consistent with the Lookup/Summary relational projector — computed values are
/// server-authoritative).
///
/// The repository calls are async; these are invoked from the synchronous evaluator,
/// so they block. Like QuickBase formula-queries, this path is comparatively
/// expensive — the budget keeps a runaway formula from issuing unbounded queries.
///
/// The budget and the row cap are limits, not answers: past them a call still returns what it always did (empty / null / false, or
/// the first <see cref="MaxRowsPerQuery"/> ids), but the context now records that it happened (<see cref="BudgetExhausted"/>,
/// <see cref="RowCapHit"/>, and the counts) and logs one warning per kind, so a value computed from a truncated read is observable
/// instead of silently wrong.
///
/// <b>Batched mode</b> (<c>batched: true</c>, used by <see cref="FormulaProjector.Project"/> for a batch of rows): the rows of a batch
/// are evaluated first in a "recording" pass that answers each call it has no result for with an empty placeholder and notes the
/// request; <see cref="ExecutePending"/> then runs every noted request at once — identical requests once, lookups by record id as one
/// query per table, the rest side by side — and the batch is evaluated again with the answers in hand. A formula that feeds one call's
/// result into another takes one more round. So a batch costs a handful of waits for the database, not one per row, the 500-query
/// budget is never what decides a row's value, and each query reads only the columns it filters on or returns instead of every column
/// of the other table. A request no round answered still falls back to its own query, exactly as before.
/// </summary>
public sealed class CrossTableQueryContext
{
    public const int DefaultQueryBudget = 500;
    public const int MaxRowsPerQuery = 1000;

    /// <summary>Most statements one context prefetches. Past it the rest of the batch is answered by single queries under the old
    /// budget (and flagged when that runs out), so a pathological formula still cannot flood the database.</summary>
    public const int MaxPrefetchStatements = 20_000;

    private const int PrefetchParallelism = 8;

    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly AppTable? _currentTable;
    private readonly Dictionary<string, Resolved?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _nameCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger? _logger;
    private readonly int _queryBudget;
    private readonly bool _batched;
    private int _budget;
    private int _budgetRefusals;
    private int _rowCapHits;
    private int _budgetWarned;
    private int _rowCapWarned;

    // Batched mode only: every answer already known (a request is made once per batch), the requests a recording pass noted, and the
    // state of that pass.
    private readonly Dictionary<string, IReadOnlyList<long>> _queryCache = new();
    private readonly Dictionary<string, long?> _findCache = new();
    private readonly Dictionary<string, bool> _existsCache = new();
    private readonly Dictionary<string, IReadOnlyList<object?>> _valuesCache = new();
    private readonly Dictionary<string, (string TableId, FilterGroup Filter)> _pendingQueries = new();
    private readonly Dictionary<string, (string TableId, long Fid, string Value)> _pendingFinds = new();
    private readonly Dictionary<string, (string TableId, long Id)> _pendingExists = new();
    private readonly Dictionary<string, (string TableId, IReadOnlyList<long> Ids, long Fid)> _pendingValues = new();
    private bool _recording;
    private bool _prefetchOff;
    private int _prefetchStatements;

    private sealed record Resolved(AppTable Table, IReadOnlyList<AppField> Fields);

    public CrossTableQueryContext(
        IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IRecordRepository recordRepo,
        AppTable? currentTable, int queryBudget = DefaultQueryBudget, ILogger? logger = null, bool batched = false)
    {
        _logger = logger;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _currentTable = currentTable;
        _queryBudget = queryBudget;
        _batched = batched;
        _budget = queryBudget;
    }

    /// <summary>True once a call was refused (answered empty / null / false) because the query budget was spent: every value computed
    /// after that point from a cross-table read may be wrong.</summary>
    public bool BudgetExhausted => Volatile.Read(ref _budgetRefusals) > 0;

    /// <summary>How many calls were refused because the query budget was spent.</summary>
    public int BudgetRefusals => Volatile.Read(ref _budgetRefusals);

    /// <summary>True once a <see cref="QueryRecords"/> matched more than <see cref="MaxRowsPerQuery"/> records, so the ids returned
    /// are only the first <see cref="MaxRowsPerQuery"/> (a count, sum or list over them is partial).</summary>
    public bool RowCapHit => Volatile.Read(ref _rowCapHits) > 0;

    /// <summary>How many <see cref="QueryRecords"/> calls were cut at <see cref="MaxRowsPerQuery"/>.</summary>
    public int RowCapHits => Volatile.Read(ref _rowCapHits);

    /// <summary>Either limit was hit: some cross-table value computed through this context is incomplete.</summary>
    public bool Incomplete => BudgetExhausted || RowCapHit;

    // ── batched mode: the recording pass ─────────────────────────────────────

    /// <summary>True while a recording pass may answer a call it has no result for with a placeholder (batched mode only).</summary>
    public bool Recording => _recording && !_prefetchOff;

    /// <summary>True when a call since the last <see cref="ResetPlaceholderFlag"/> was answered with a placeholder: the values
    /// computed from it are not real, and an error raised while computing them is not either.</summary>
    public bool PlaceholderServed { get; private set; }

    /// <summary>True when the pass just made noted requests it could not answer: its values are placeholders, not results.</summary>
    public bool HasPending => _pendingQueries.Count + _pendingFinds.Count + _pendingExists.Count + _pendingValues.Count > 0;

    public void BeginRecording()
    {
        _recording = _batched && !_prefetchOff;
        PlaceholderServed = false;
    }

    public void EndRecording()
    {
        _recording = false;
        PlaceholderServed = false;
    }

    public void ResetPlaceholderFlag() => PlaceholderServed = false;

    // ── the five operations ──────────────────────────────────────────────────

    public IReadOnlyList<long> QueryRecords(string tableId, RecordQuery query)
    {
        if (_batched) return QueryRecordsBatched(tableId, ToFilterGroup(query));

        if (!TakeBudget("QueryRecords", tableId) || Resolve(tableId) is not { } r) return Array.Empty<long>();
        return Block(QueryRecordsAsync(r, ToFilterGroup(query), tableId, r.Fields, CancellationToken.None));
    }

    public long? FindRecordByField(string tableId, long fid, string value)
    {
        if (_batched) return FindBatched(tableId, fid, value);

        if (!TakeBudget("FindRecordByField", tableId) || Resolve(tableId) is not { } r) return null;
        return Block(FindAsync(r, fid, value, r.Fields, CancellationToken.None));
    }

    public bool RecordExists(string tableId, long recordId)
    {
        if (_batched) return ExistsBatched(tableId, recordId);

        if (!TakeBudget("RecordExists", tableId) || Resolve(tableId) is not { } r) return false;
        return Block(_recordRepo.ExistsAsync(r.Table, recordId));
    }

    public IReadOnlyList<object?> GetFieldValues(string tableId, IReadOnlyList<long> recordIds, long fid)
    {
        if (recordIds.Count == 0) return Array.Empty<object?>();
        if (_batched) return ValuesBatched(tableId, recordIds, fid);

        if (!TakeBudget("GetFieldValues", tableId) || Resolve(tableId) is not { } r) return Array.Empty<object?>();
        var byId = Block(_recordRepo.GetRowsByIdsAsync(r.Table, r.Fields, recordIds));
        return ExtractValues(r, byId, recordIds, fid);
    }

    /// <summary>The PublicId (as text) of the table named <paramref name="tableName"/> within the
    /// current table's app, or "" when there is no current table or no name match.</summary>
    public string ResolveTableId(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName) || _currentTable is null) return string.Empty;

        if (_nameCache.TryGetValue(tableName, out var cached)) return cached ?? string.Empty;
        if (!TakeBudget("ResolveTableId", tableName)) return string.Empty;

        var tables = Block(_tableRepo.ListByAppAsync(_currentTable.AppId));
        var match = tables.FirstOrDefault(t => string.Equals(t.Name, tableName, StringComparison.OrdinalIgnoreCase));
        var id = match?.PublicId.ToString();
        _nameCache[tableName] = id;
        return id ?? string.Empty;
    }

    // ── the reads themselves (one implementation, for the single call and the prefetch) ──

    private async Task<IReadOnlyList<long>> QueryRecordsAsync(
        Resolved r, FilterGroup filter, string tableId, IReadOnlyList<AppField> readFields, CancellationToken ct)
    {
        // One row more than the cap is asked for only to tell "exactly the cap" from "cut": the caller still gets at most the cap.
        var rows = await _recordRepo.ListAsync(r.Table, readFields, 1, MaxRowsPerQuery + 1, filter, ct: ct);
        var truncated = rows.Count > MaxRowsPerQuery;
        if (truncated) NoteRowCapHit(tableId);
        var ids = new List<long>(Math.Min(rows.Count, MaxRowsPerQuery));
        foreach (var row in rows)
        {
            if (ids.Count == MaxRowsPerQuery) break;
            if (TryGetLong(row, "Id", out var id)) ids.Add(id);
        }
        return ids;
    }

    private async Task<long?> FindAsync(Resolved r, long fid, string value, IReadOnlyList<AppField> readFields, CancellationToken ct)
    {
        var filter = new FilterGroup { Logic = "and", Nodes = { Node(fid, "eq", value) } };
        var rows = await _recordRepo.ListAsync(r.Table, readFields, 1, 1, filter, ct: ct);
        return rows.Count > 0 && TryGetLong(rows[0], "Id", out var id) ? id : null;
    }

    private static IReadOnlyList<object?> ExtractValues(
        Resolved r, IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>> byId, IReadOnlyList<long> recordIds, long fid)
    {
        var field = r.Fields.FirstOrDefault(f => f.Fid == (int)fid);
        var col = field?.PhysicalColumnName ?? PhysicalNaming.ColumnName((int)fid);
        var values = new List<object?>(recordIds.Count);
        foreach (var id in recordIds)
            values.Add(byId.TryGetValue(id, out var row) && row.TryGetValue(col, out var v) ? v : null);
        return values;
    }

    // ── batched mode: answer from what is known, note what is not, or ask on the spot ──

    private IReadOnlyList<long> QueryRecordsBatched(string tableId, FilterGroup filter)
    {
        var key = $"Q|{TableKey(tableId)}|{FilterKey(filter)}";
        if (_queryCache.TryGetValue(key, out var hit)) return hit;
        if (Recording)
        {
            _pendingQueries.TryAdd(key, (tableId, filter));
            PlaceholderServed = true;
            return Array.Empty<long>();
        }

        if (!TakeBudget("QueryRecords", tableId) || Resolve(tableId) is not { } r) return Array.Empty<long>();
        var ids = Block(QueryRecordsAsync(r, filter, tableId, FieldsForFilter(r, filter), CancellationToken.None));
        _queryCache[key] = ids;
        return ids;
    }

    private long? FindBatched(string tableId, long fid, string value)
    {
        var key = $"F|{TableKey(tableId)}|{fid}|{value.Length}:{value}";
        if (_findCache.TryGetValue(key, out var hit)) return hit;
        if (Recording)
        {
            _pendingFinds.TryAdd(key, (tableId, fid, value));
            PlaceholderServed = true;
            return null;
        }

        if (!TakeBudget("FindRecordByField", tableId) || Resolve(tableId) is not { } r) return null;
        var id = Block(FindAsync(r, fid, value, FieldsForFilter(r, EqFilter(fid, value)), CancellationToken.None));
        _findCache[key] = id;
        return id;
    }

    private bool ExistsBatched(string tableId, long recordId)
    {
        var key = $"E|{TableKey(tableId)}|{recordId}";
        if (_existsCache.TryGetValue(key, out var hit)) return hit;
        if (Recording)
        {
            _pendingExists.TryAdd(key, (tableId, recordId));
            PlaceholderServed = true;
            return false;
        }

        if (!TakeBudget("RecordExists", tableId) || Resolve(tableId) is not { } r) return false;
        var exists = Block(_recordRepo.ExistsAsync(r.Table, recordId));
        _existsCache[key] = exists;
        return exists;
    }

    private IReadOnlyList<object?> ValuesBatched(string tableId, IReadOnlyList<long> recordIds, long fid)
    {
        var key = $"V|{TableKey(tableId)}|{fid}|{IdsKey(recordIds)}";
        if (_valuesCache.TryGetValue(key, out var hit)) return hit;
        if (Recording)
        {
            _pendingValues.TryAdd(key, (tableId, recordIds, fid));
            PlaceholderServed = true;
            return Array.Empty<object?>();
        }

        if (!TakeBudget("GetFieldValues", tableId) || Resolve(tableId) is not { } r) return Array.Empty<object?>();
        var byId = Block(_recordRepo.GetRowsByIdsAsync(r.Table, FieldsForFids(r, [fid]), recordIds));
        var values = ExtractValues(r, byId, recordIds, fid);
        _valuesCache[key] = values;
        return values;
    }

    // ── batched mode: run every noted request at once ────────────────────────

    /// <summary>
    /// Runs every request the last recording pass noted, and remembers the answers: identical requests once, the reads by record id
    /// (<see cref="RecordExists"/>, <see cref="GetFieldValues"/>) as one query per table over every id asked for, and the queries by
    /// value (<see cref="QueryRecords"/>, <see cref="FindRecordByField"/>) side by side — each exactly the query it always was, but
    /// reading only the columns it filters on. Returns false when it ran nothing (the statement cap was reached: the rest of the batch
    /// is answered by single queries, as before).
    /// </summary>
    public bool ExecutePending()
    {
        if (!HasPending) return false;
        var queries = _pendingQueries.ToList();
        var finds = _pendingFinds.ToList();
        var exists = _pendingExists.ToList();
        var values = _pendingValues.ToList();
        _pendingQueries.Clear();
        _pendingFinds.Clear();
        _pendingExists.Clear();
        _pendingValues.Clear();

        // Table metadata is resolved here, on the evaluating thread (the cache is not thread-safe); the reads then run side by side.
        var queryJobs = new List<(string Key, Resolved R, string TableId, FilterGroup Filter)>();
        foreach (var (key, (tableId, filter)) in queries)
        {
            if (Resolve(tableId) is { } r) queryJobs.Add((key, r, tableId, filter));
            else _queryCache[key] = Array.Empty<long>();
        }
        var findJobs = new List<(string Key, Resolved R, long Fid, string Value)>();
        foreach (var (key, (tableId, fid, value)) in finds)
        {
            if (Resolve(tableId) is { } r) findJobs.Add((key, r, fid, value));
            else _findCache[key] = null;
        }
        var existsGroups = new Dictionary<long, IdGroup>();
        foreach (var (key, (tableId, id)) in exists)
        {
            if (Resolve(tableId) is not { } r) { _existsCache[key] = false; continue; }
            if (!existsGroups.TryGetValue(r.Table.Id, out var g)) existsGroups[r.Table.Id] = g = new IdGroup(r);
            g.Ids.Add(id);
            g.Exists.Add((key, id));
        }
        var valuesGroups = new Dictionary<long, IdGroup>();
        foreach (var (key, (tableId, ids, fid)) in values)
        {
            if (Resolve(tableId) is not { } r) { _valuesCache[key] = Array.Empty<object?>(); continue; }
            if (!valuesGroups.TryGetValue(r.Table.Id, out var g)) valuesGroups[r.Table.Id] = g = new IdGroup(r);
            g.Ids.UnionWith(ids);
            g.Fids.Add(fid);
            g.Values.Add((key, ids, fid));
        }

        var statements = queryJobs.Count + findJobs.Count + existsGroups.Count + valuesGroups.Count;
        if (_prefetchStatements + statements > MaxPrefetchStatements)
        {
            _prefetchOff = true;
            _logger?.LogWarning(
                "[CrossTable] a batch needs {Statements} cross-table statements and the limit is {Limit}: the rest of the batch is answered one call at a time under the {Budget}-query budget, so formula values that read other tables may be incomplete.",
                _prefetchStatements + statements, MaxPrefetchStatements, _queryBudget);
            return false;
        }
        _prefetchStatements += statements;

        var queryResults = new IReadOnlyList<long>[queryJobs.Count];
        var findResults = new long?[findJobs.Count];
        var work = new List<Func<CancellationToken, Task>>(statements);
        for (var i = 0; i < queryJobs.Count; i++)
        {
            var (_, r, tableId, filter) = queryJobs[i];
            var slot = i;
            work.Add(async ct => queryResults[slot] = await QueryRecordsAsync(r, filter, tableId, FieldsForFilter(r, filter), ct));
        }
        for (var i = 0; i < findJobs.Count; i++)
        {
            var (_, r, fid, value) = findJobs[i];
            var slot = i;
            work.Add(async ct => findResults[slot] = await FindAsync(r, fid, value, FieldsForFilter(r, EqFilter(fid, value)), ct));
        }
        foreach (var g in existsGroups.Values)
        {
            var group = g;
            // The same rule ExistsAsync applies (a live row of the table), over every id of the batch at once.
            work.Add(async ct => group.Rows = await _recordRepo.GetRowsByIdsAsync(group.R.Table, Array.Empty<AppField>(), group.Ids, ct));
        }
        foreach (var g in valuesGroups.Values)
        {
            var group = g;
            work.Add(async ct => group.Rows = await _recordRepo.GetRowsByIdsAsync(group.R.Table, FieldsForFids(group.R, group.Fids), group.Ids, ct));
        }

        Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = PrefetchParallelism },
            async (job, ct) => await job(ct)).GetAwaiter().GetResult();

        for (var i = 0; i < queryJobs.Count; i++) _queryCache[queryJobs[i].Key] = queryResults[i];
        for (var i = 0; i < findJobs.Count; i++) _findCache[findJobs[i].Key] = findResults[i];
        foreach (var g in existsGroups.Values)
            foreach (var (key, id) in g.Exists)
                _existsCache[key] = g.Rows!.ContainsKey(id);
        foreach (var g in valuesGroups.Values)
            foreach (var (key, ids, fid) in g.Values)
                _valuesCache[key] = ExtractValues(g.R, g.Rows!, ids, fid);
        return true;
    }

    /// <summary>The requests of one table that are answered by one read over every id they name.</summary>
    private sealed class IdGroup(Resolved r)
    {
        public Resolved R { get; } = r;
        public HashSet<long> Ids { get; } = [];
        public HashSet<long> Fids { get; } = [];
        public List<(string Key, long Id)> Exists { get; } = [];
        public List<(string Key, IReadOnlyList<long> Ids, long Fid)> Values { get; } = [];
        public IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>? Rows { get; set; }
    }

    // ── the columns a read needs ─────────────────────────────────────────────

    /// <summary>The columns of the other table a query by <paramref name="filter"/> has to read: the ones it filters on (and what
    /// those need, the same rule a report's read uses) — the ids it returns are always read. Not every column of the table.</summary>
    private static IReadOnlyList<AppField> FieldsForFilter(Resolved r, FilterGroup filter)
    {
        var named = SummaryEncryptionGuard.ConditionFieldIds(filter).ToHashSet();
        var used = r.Fields
            .Where(f => f.Fid.HasValue && (named.Contains(f.Fid.Value) || named.Contains(f.Id)))
            .Select(f => (long)f.Fid!.Value)
            .ToHashSet();
        return ReportFieldPruning.FieldsToRead(r.Fields, used);
    }

    private static IReadOnlyList<AppField> FieldsForFids(Resolved r, IReadOnlyCollection<long> fids) =>
        ReportFieldPruning.FieldsToRead(r.Fields, fids.ToHashSet());

    // ── keys ─────────────────────────────────────────────────────────────────

    private static string TableKey(string tableId) => string.IsNullOrEmpty(tableId) ? "_current" : tableId.ToLowerInvariant();

    private static string FilterKey(FilterGroup filter)
    {
        var sb = new System.Text.StringBuilder(filter.Logic).Append('|');
        foreach (var node in filter.Nodes)
        {
            var c = node.Condition;
            if (c is null) continue;
            var value = c.Value ?? string.Empty;
            sb.Append(c.FieldId).Append(',').Append(c.Operator).Append(',').Append(value.Length).Append(':').Append(value).Append(';');
        }
        return sb.ToString();
    }

    private static string IdsKey(IReadOnlyList<long> ids)
    {
        var bytes = new byte[ids.Count * sizeof(long)];
        for (var i = 0; i < ids.Count; i++) BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * sizeof(long)), ids[i]);
        return $"{ids.Count}:{Convert.ToHexString(SHA256.HashData(bytes))}";
    }

    private static FilterGroup EqFilter(long fid, string value) => new() { Logic = "and", Nodes = { Node(fid, "eq", value) } };

    // ── Resolution + translation ─────────────────────────────────────────────

    private Resolved? Resolve(string tableId)
    {
        var key = string.IsNullOrEmpty(tableId) ? "_current" : tableId;
        if (_cache.TryGetValue(key, out var cached)) return cached;

        Resolved? resolved = null;
        if (string.IsNullOrEmpty(tableId))
        {
            if (_currentTable is not null)
                resolved = new Resolved(_currentTable, Block(_fieldRepo.ListByTableAsync(_currentTable.Id)));
        }
        else if (Guid.TryParse(tableId, out var guid))
        {
            try
            {
                var table = Block(_tableRepo.GetByPublicIdAsync(guid));
                if (table is not null)
                    resolved = new Resolved(table, Block(_fieldRepo.ListByTableAsync(table.Id)));
            }
            catch { resolved = null; }
        }

        _cache[key] = resolved;
        return resolved;
    }

    private static FilterGroup ToFilterGroup(RecordQuery query)
    {
        // QuickBase joins clauses left-to-right; FilterGroup carries a single logic.
        // Use the connector when uniform, else default to AND (the common case).
        var logic = query.Connectors.Count > 0 && query.Connectors.All(c => c == QueryConnector.Or) ? "or" : "and";
        var group = new FilterGroup { Logic = logic };
        foreach (var c in query.Clauses)
        {
            var op = MapOp(c.Op);
            if (op is null) continue; // unsupported operator → drop the clause
            group.Nodes.Add(Node(c.Fid, op, c.Value));
        }
        return group;
    }

    private static FilterNode Node(long fid, string op, string value) =>
        new() { Condition = new FilterCondition { FieldId = fid, Operator = op, Value = value } };

    private static string? MapOp(string qbOp) => qbOp switch
    {
        "EX" => "eq",
        "XEX" => "ne",
        "CT" => "contains",
        "SW" => "startsWith",
        "GT" => "gt",
        "GTE" => "gte",
        "LT" => "lt",
        "LTE" => "lte",
        "BF" => "lt",
        "AF" => "gt",
        "OBF" => "lte",
        "OAF" => "gte",
        _ => null,
    };

    private bool TakeBudget(string operation, string? target)
    {
        // The same arithmetic as ever (a call is served while the budget before it was above zero); only the refusal is now noted.
        if (Interlocked.Decrement(ref _budget) >= 0) return true;

        Interlocked.Increment(ref _budgetRefusals);
        if (Interlocked.Exchange(ref _budgetWarned, 1) == 0)
            _logger?.LogWarning(
                "[CrossTable] query budget of {Budget} spent: {Operation} on table {Table} was answered empty, and so will every later cross-table call of this evaluation. Formula values that read other tables may be incomplete.",
                _queryBudget, operation, string.IsNullOrEmpty(target) ? "(current)" : target);
        return false;
    }

    private void NoteRowCapHit(string tableId)
    {
        Interlocked.Increment(ref _rowCapHits);
        if (Interlocked.Exchange(ref _rowCapWarned, 1) == 0)
            _logger?.LogWarning(
                "[CrossTable] a query on table {Table} matched more than {MaxRows} records and was cut at that limit: a formula that counts, sums or lists them is incomplete.",
                string.IsNullOrEmpty(tableId) ? "(current)" : tableId, MaxRowsPerQuery);
    }

    private static T Block<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static bool TryGetLong(IReadOnlyDictionary<string, object?> row, string key, out long value)
    {
        value = 0;
        if (!row.TryGetValue(key, out var raw) || raw is null) return false;
        try { value = Convert.ToInt64(raw, CultureInfo.InvariantCulture); return true; }
        catch { return long.TryParse(raw.ToString(), out value); }
    }
}

/// <summary>
/// Per-row record context that adds cross-table support: field reads delegate to the
/// inner single-record context; the record-set operations delegate to a shared
/// <see cref="CrossTableQueryContext"/>.
/// </summary>
public sealed class CrossTableRecordContext : IRecordContext
{
    private readonly IRecordContext _inner;
    private readonly CrossTableQueryContext _x;

    public CrossTableRecordContext(IRecordContext inner, CrossTableQueryContext x)
    {
        _inner = inner;
        _x = x;
    }

    public object? GetValue(long fid) => _inner.GetValue(fid);
    public IReadOnlyList<long> QueryRecords(string tableId, RecordQuery query) => _x.QueryRecords(tableId, query);
    public long? FindRecordByField(string tableId, long fid, string value) => _x.FindRecordByField(tableId, fid, value);
    public bool RecordExists(string tableId, long recordId) => _x.RecordExists(tableId, recordId);
    public IReadOnlyList<object?> GetFieldValues(string tableId, IReadOnlyList<long> recordIds, long fid)
        => _x.GetFieldValues(tableId, recordIds, fid);
    public string ResolveTableId(string tableName) => _x.ResolveTableId(tableName);
}
