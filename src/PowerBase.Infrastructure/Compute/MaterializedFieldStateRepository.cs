using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Repositories;

namespace PowerBase.Infrastructure.Compute;

/// <summary>See <see cref="IMaterializedFieldState"/>. Reads the PRIMARY (metadata never comes from a replica).</summary>
public sealed class MaterializedFieldStateRepository : TenantRepositoryBase, IMaterializedFieldState
{
    private const int InvalidColumnName = 207, InvalidObjectName = 208;
    internal static readonly TimeSpan ReadyCacheTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PendingCacheTtl = TimeSpan.FromSeconds(5);

    private readonly IComputeSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaterializedFieldStateRepository>? _logger;

    public MaterializedFieldStateRepository(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IComputeSettings settings,
        IMemoryCache cache, ILogger<MaterializedFieldStateRepository>? logger = null)
        : base(connectionFactory, queryContext)
    {
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    private string ReadyKey => $"materialized_ready_{QueryContext.TenantId}";

    private string RuntimeKey => $"materialized_runtime_{QueryContext.TenantId}";

    public async Task<IReadOnlySet<long>> RuntimeFieldIdsAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue(RuntimeKey, out IReadOnlySet<long>? cached)) return cached!;
        IReadOnlySet<long> runtime;
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            runtime = (await connection.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM meta.AppField WHERE MaterializeMode = @notAllowed AND IsDeleted = 0",
                new { notAllowed = MaterializeModes.NotAllowed }, cancellationToken: ct))).ToHashSet();
        }
        catch (SqlException ex) when (ex.Number == InvalidColumnName)
        {
            runtime = new HashSet<long>();   // migration 097 not applied yet: no field has been decided
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Cannot tell: every field stays sortable. Not cached, so the next read asks again.
            _logger?.LogWarning(ex, "Runtime fields: could not read which fields are never stored; every field stays sortable.");
            return new HashSet<long>();
        }
        _cache.Set(RuntimeKey, runtime, ReadyCacheTtl);
        return runtime;
    }

    public async Task<IReadOnlySet<long>> ReadyFieldIdsAsync(CancellationToken ct = default)
    {
        if (!await _settings.IsComputeEnabledAsync(QueryContext.TenantId, ct)) return new HashSet<long>();
        if (_cache.TryGetValue(ReadyKey, out IReadOnlySet<long>? cached)) return cached!;

        IReadOnlySet<long> ready;
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            ready = (await connection.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM meta.AppField WHERE MaterializeMode = @on AND MaterializeState = @ready AND IsDeleted = 0",
                new { on = MaterializeModes.On, ready = MaterializeStates.Ready }, cancellationToken: ct))).ToHashSet();
        }
        catch (SqlException ex) when (ex.Number == InvalidColumnName)
        {
            ready = new HashSet<long>();   // migration 097 not applied yet: nothing is stored
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Cannot tell: read the dynamic way, which is always correct. Not cached, so the next read asks again.
            _logger?.LogWarning(ex, "Stored columns: could not read which fields are ready; reads use the dynamic path.");
            return new HashSet<long>();
        }
        _cache.Set(ReadyKey, ready, ReadyCacheTtl);
        return ready;
    }

    private string InSearchKey => $"materialized_insearch_{QueryContext.TenantId}";

    public async Task<IReadOnlyDictionary<long, bool>> SearchIndexedFieldsAsync(CancellationToken ct = default)
    {
        var none = new Dictionary<long, bool>();
        if (!await _settings.IsComputeEnabledAsync(QueryContext.TenantId, ct)) return none;
        if (_cache.TryGetValue(InSearchKey, out IReadOnlyDictionary<long, bool>? cached)) return cached!;

        IReadOnlyDictionary<long, bool> inSearch;
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            // The same rule as AppField.IsInSearchIndex: a rebuild bumps MaterializeVersion, so an older indexed version never counts.
            inSearch = (await connection.QueryAsync<(long Id, bool SearchExact)>(new CommandDefinition("""
                    SELECT Id, SearchExact FROM meta.AppField
                    WHERE MaterializeMode = @on AND MaterializeState = @ready AND SearchIndexState = @indexed
                      AND SearchIndexVersion = MaterializeVersion AND IsDeleted = 0
                    """,
                new { on = MaterializeModes.On, ready = MaterializeStates.Ready, indexed = SearchIndexStates.Indexed }, cancellationToken: ct)))
                .ToDictionary(r => r.Id, r => r.SearchExact);
        }
        catch (SqlException ex) when (ex.Number == InvalidColumnName)
        {
            inSearch = none;   // migrations 101/103 not applied yet: nothing is known to be in the index
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Cannot tell: nothing is read from the index for a stored field (SQL c_ is always correct). Not cached.
            _logger?.LogWarning(ex, "Stored columns: could not read which fields are in the search index; reads use SQL.");
            return none;
        }
        _cache.Set(InSearchKey, inSearch, ReadyCacheTtl);
        return inSearch;
    }

    public async Task<bool> HasPendingWorkAsync(IReadOnlyCollection<long> tableIds, CancellationToken ct = default)
    {
        if (tableIds.Count == 0) return false;
        var key = $"materialized_pending_{QueryContext.TenantId}_{string.Join(",", tableIds.Distinct().Order())}";
        if (_cache.TryGetValue(key, out bool cached)) return cached;
        bool pending;
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            // IX_ComputeOutbox_Table (TableId, Id): one seek per table.
            pending = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT CASE WHEN EXISTS (SELECT 1 FROM meta.ComputeOutbox WHERE TableId IN @tableIds) THEN 1 ELSE 0 END",
                new { tableIds = tableIds.Distinct().ToList() }, cancellationToken: ct)) == 1;
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName)
        {
            pending = false;
        }
        _cache.Set(key, pending, PendingCacheTtl);
        return pending;
    }

    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<int, object?>>> ReadStoredValuesAsync(long tableId, IReadOnlyCollection<int> fids,
        IReadOnlyCollection<long> rowIds, CancellationToken ct = default)
    {
        var result = new Dictionary<long, IReadOnlyDictionary<int, object?>>();
        if (fids.Count == 0 || rowIds.Count == 0) return result;
        // Column names come from integer Fids only; the row ids are parsed once into a keyed table (an index seek per id).
        var columns = string.Join(", ", fids.Distinct().Select(f => $"{PhysicalNaming.MaterializedColumnName(f)} AS [{f}]"));
        var sql = $"""
            DECLARE @k TABLE (k BIGINT NOT NULL PRIMARY KEY);
            INSERT INTO @k (k) SELECT DISTINCT k FROM OPENJSON(@ids) WITH (k BIGINT '$');
            SELECT x.Id, {columns}
            FROM {PhysicalNaming.FullTableName(tableId)} x JOIN @k k ON k.k = x.Id;
            """;
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            foreach (IDictionary<string, object?> row in await connection.QueryAsync(new CommandDefinition(sql,
                         new { ids = System.Text.Json.JsonSerializer.Serialize(rowIds) }, cancellationToken: ct)))
            {
                var values = new Dictionary<int, object?>();
                foreach (var f in fids) values[f] = row.TryGetValue(f.ToString(), out var v) && v is not DBNull ? v : null;
                result[Convert.ToInt64(row["Id"])] = values;
            }
        }
        catch (SqlException ex) when (ex.Number is InvalidColumnName or InvalidObjectName)
        {
            // A column was dropped between "Ready" and this read (a definition change): the caller works the values out instead.
            return new Dictionary<long, IReadOnlyDictionary<int, object?>>();
        }
        return result;
    }

    public async Task<StoredColumnStatus?> GetStatusAsync(AppField field, CancellationToken ct = default)
    {
        if (field.IsSystem || !PhysicalNaming.IsMaterializableTypeCode(field.TypeCode)) return null;
        var enabled = await _settings.IsComputeEnabledAsync(QueryContext.TenantId, ct);
        if (!enabled) return new StoredColumnStatus(StoredColumnStatuses.Disabled, null, false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            // Fresh from the table, not the field cache: the worker changes these columns.
            var row = await connection.QuerySingleOrDefaultAsync<(byte Mode, byte State, DateTime? BuiltOn)>(new CommandDefinition(
                "SELECT MaterializeMode, MaterializeState, MaterializedOn FROM meta.AppField WHERE Id = @id AND IsDeleted = 0",
                new { id = field.Id }, cancellationToken: ct));
            var status = StoredColumnStatuses.From(true, row.Mode, row.State, _settings.StoreAllCalculatedFields);
            var updating = status == StoredColumnStatuses.Ready && await HasPendingWorkAsync(MaterializedReadFields.InputTables(field).Distinct().ToList(), ct);
            return new StoredColumnStatus(status, status == StoredColumnStatuses.Ready ? row.BuiltOn : null, updating);
        }
        catch (SqlException ex) when (ex.Number == InvalidColumnName)
        {
            return new StoredColumnStatus(StoredColumnStatuses.Disabled, null, false);   // migration 097 not applied yet
        }
    }

    private const string CandidatesSql = """
        SELECT af.Id, af.AppTableId, af.Fid, ft.Code AS TypeCode, af.Settings
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.MaterializeMode = 1 AND af.MaterializeState IN (1, 2, 3) AND af.IsDeleted = 0
        """;
    // Failed (3) is a candidate too: a field whose build failed (e.g. a unique formula over repeated values, on a worker before repeats
    // were kept) must be tried again when its definition or an input changes — otherwise re-saving it in the UI never rebuilds it.

    private const string RefusedSql = """
        SELECT af.Id, af.AppTableId, af.Fid, ft.Code AS TypeCode, af.Settings
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.MaterializeMode = 2 AND af.IsDeleted = 0
        """;

    // Every field of the tables whose formulas are checked: what a formula compiles against (name, label, type) to list its reads.
    private const string TableFieldsSql = """
        SELECT af.Id, af.AppTableId, af.Fid, af.Name, af.Label, ft.Code AS TypeCode, af.Settings
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId IN @tableIds AND af.IsDeleted = 0
        """;

    public async Task SwitchOnForUniqueAsync(long fieldId, IDbTransaction? transaction, CancellationToken ct = default)
    {
        SqlConnection? owned = null;
        try
        {
            var connection = transaction?.Connection ?? (owned = await OpenConnectionAsync(ct));
            // Off (not decided, e.g. a table below MinRecordsForStoredColumns) or Not allowed -> On, to be built. On stays as it is (the
            // Unique change already sent it back to "not built"); Excluded is an admin's choice and is not overridden.
            var changed = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE meta.AppField SET MaterializeMode = @on, MaterializeState = @none, MaterializeVersion = MaterializeVersion + 1
                WHERE Id = @fieldId AND IsDeleted = 0 AND MaterializeMode IN (@off, @notAllowed)
                """, new { fieldId, on = MaterializeModes.On, none = MaterializeStates.None, off = MaterializeModes.Off, notAllowed = MaterializeModes.NotAllowed },
                transaction, cancellationToken: ct));
            if (changed > 0)
            {
                _cache.Remove(ReadyKey);
                _logger?.LogInformation("Stored columns: unique formula field {FieldId} switched on to be built.", fieldId);
            }
        }
        catch (SqlException ex) when (ex.Number == InvalidColumnName)
        {
            // migration 097 not applied yet: nothing is stored
        }
        finally
        {
            if (owned is not null) await owned.DisposeAsync();
        }
    }

    public async Task InvalidateAsync(IReadOnlyCollection<long> fieldIds, IDbTransaction? transaction, CancellationToken ct = default)
    {
        if (fieldIds.Count == 0) return;
        SqlConnection? owned = null;
        try
        {
            var connection = transaction?.Connection ?? (owned = await OpenConnectionAsync(ct));
            var changed = (await connection.QueryAsync<(long Id, long AppTableId, int? Fid)>(new CommandDefinition(
                "SELECT Id, AppTableId, Fid FROM meta.AppField WHERE Id IN @fieldIds", new { fieldIds }, transaction, cancellationToken: ct))).AsList();
            if (changed.Count == 0) return;

            var changedKeys = changed.Where(c => c.Fid.HasValue).Select(c => new FieldKey(c.AppTableId, c.Fid!.Value)).ToHashSet();
            var candidates = (await connection.QueryAsync<AppField>(new CommandDefinition(CandidatesSql, transaction: transaction, cancellationToken: ct))).AsList();
            var refused = (await connection.QueryAsync<AppField>(new CommandDefinition(RefusedSql, transaction: transaction, cancellationToken: ct))).AsList();

            // A formula is stale only when it really reads the changed field (or a field that becomes stale): its reads come from compiling
            // it against its table. Seen on UAT: saving one formula of Sessions sent all 159 stored fields of that table back to be rebuilt
            // (0 values changed) when formulas were taken to read "anything on their table".
            var formulaTables = candidates.Concat(refused).Where(c => DependencyGraph.InputKeysOf(c) is null).Select(c => c.AppTableId).Distinct().ToList();
            var tableFields = formulaTables.Count == 0 ? [] : (await connection.QueryAsync<AppField>(new CommandDefinition(
                TableFieldsSql, new { tableIds = formulaTables }, transaction, cancellationToken: ct))).AsList();
            var formulaReads = FormulaReadsFrom(tableFields);

            var stale = StaleClosure(candidates, changedKeys, fieldIds.ToHashSet(), formulaReads);
            var staleKeys = changedKeys.Concat(candidates.Where(c => stale.Contains(c.Id) && c.Fid.HasValue)
                .Select(c => new FieldKey(c.AppTableId, c.Fid!.Value))).ToHashSet();

            // A field the rules refused (Not allowed) may be storable after this change — a formula saved empty and filled in later, an
            // input that stopped being encrypted, a summary whose target formula became storable. It and the refused fields that read the
            // changed one are switched back on to be decided again by the next build (refused again at once if the rules still say no),
            // instead of waiting for the nightly re-check.
            var reopen = AffectedBy(refused, staleKeys, fieldIds.ToHashSet(), formulaReads);
            if (stale.Count == 0 && reopen.Count == 0) return;

            if (stale.Count > 0)
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE meta.AppField SET MaterializeState = 0, MaterializeVersion = MaterializeVersion + 1
                    WHERE Id IN @stale AND MaterializeMode = 1
                    """, new { stale }, transaction, cancellationToken: ct));
            if (reopen.Count > 0)
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE meta.AppField SET MaterializeMode = 1, MaterializeState = 0, MaterializeVersion = MaterializeVersion + 1
                    WHERE Id IN @reopen AND MaterializeMode = 2
                    """, new { reopen }, transaction, cancellationToken: ct));
            _cache.Remove(ReadyKey);
            _cache.Remove(InSearchKey);
            _logger?.LogInformation("Stored columns: {Stale} field(s) stop using their stored column until rebuilt and {Reopened} refused field(s) are decided again (a field they read changed).",
                stale.Count, reopen.Count);
        }
        catch (SqlException ex) when (ex.Number is InvalidColumnName or InvalidObjectName)
        {
            // Migration 097 not applied yet: nothing is stored, nothing to invalidate.
        }
        finally
        {
            if (owned is not null) await owned.DisposeAsync();
        }
    }

    /// <summary>The candidates that are one of <paramref name="changedIds"/> or read one of <paramref name="changedKeys"/> (one step). A
    /// formula's reads come from <paramref name="formulaReads"/> (its Fids on its own table); when that is null or cannot tell (does not
    /// compile, dynamic field reference, app variable) the formula is invalidated by any change on its own table.</summary>
    internal static IReadOnlyList<long> AffectedBy(IReadOnlyList<AppField> candidates, IReadOnlySet<FieldKey> changedKeys, IReadOnlySet<long> changedIds,
        Func<AppField, IReadOnlyCollection<long>?>? formulaReads = null) =>
        candidates.Where(c =>
                changedIds.Contains(c.Id)
                || (DependencyGraph.InputKeysOf(c) is { } inputs
                    ? inputs.Any(changedKeys.Contains)
                    : formulaReads?.Invoke(c) is { } reads
                        ? reads.Any(fid => changedKeys.Contains(new FieldKey(c.AppTableId, (int)fid)))
                        : changedKeys.Any(k => k.TableId == c.AppTableId)))
            .Select(c => c.Id).Distinct().ToList();

    /// <summary>
    /// Every candidate whose stored value can change: <see cref="AffectedBy"/> followed through chains, so a formula reading a formula that
    /// reads the changed field, or a lookup of a parent formula that does, is caught too (each newly stale field counts as changed).
    /// </summary>
    internal static IReadOnlyList<long> StaleClosure(IReadOnlyList<AppField> candidates, IReadOnlySet<FieldKey> changedKeys, IReadOnlySet<long> changedIds,
        Func<AppField, IReadOnlyCollection<long>?>? formulaReads = null)
    {
        var keys = new HashSet<FieldKey>(changedKeys);
        var stale = new HashSet<long>();
        var remaining = candidates.ToList();
        while (true)
        {
            var added = AffectedBy(remaining, keys, changedIds, formulaReads).ToHashSet();
            if (added.Count == 0) return stale.ToList();
            foreach (var c in remaining.Where(c => added.Contains(c.Id)))
            {
                stale.Add(c.Id);
                if (c.Fid is int fid) keys.Add(new FieldKey(c.AppTableId, fid));
            }
            remaining = remaining.Where(c => !added.Contains(c.Id)).ToList();
        }
    }

    /// <summary>A formula's reads (Fids of its own table) from compiling it against its table — the same rule the worker's graph uses
    /// (<see cref="ComputeModel"/>); null when they cannot be told.</summary>
    internal static Func<AppField, IReadOnlyCollection<long>?> FormulaReadsFrom(IReadOnlyList<AppField> fields)
    {
        var byTable = fields.GroupBy(f => f.AppTableId).ToDictionary(g => g.Key, g => (IReadOnlyList<AppField>)g.ToList());
        var memo = new Dictionary<long, IReadOnlyCollection<long>?>();
        return f =>
        {
            if (memo.TryGetValue(f.Id, out var known)) return known;
            IReadOnlyCollection<long>? reads = null;
            try
            {
                if (byTable.TryGetValue(f.AppTableId, out var tableFields)
                    && FormulaAnalysis.Analyze(f, tableFields) is { UsesDynamicFieldReference: false, HasErrors: false, UsesVariables: false } info)
                    reads = info.Reads;
            }
            catch (Exception)
            {
                reads = null;   // cannot tell: whole table, as before
            }
            return memo[f.Id] = reads;
        };
    }
}
