using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.RuntimeCache;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Repositories;

namespace PowerBase.Infrastructure.RuntimeCache;

/// <summary>Dapper store of the runtime field cache (tenant migration 105). Per-tenant database, so no TenantId column.</summary>
public sealed class RuntimeFieldCacheStore : TenantRepositoryBase, IRuntimeFieldCacheStore
{
    private const int InvalidObjectName = 208;
    private const int CommandTimeoutSeconds = 600;

    private readonly IOptions<RuntimeCacheOptions> _options;
    private readonly ILogger<RuntimeFieldCacheStore>? _logger;

    public RuntimeFieldCacheStore(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IOptions<RuntimeCacheOptions> options,
        ILogger<RuntimeFieldCacheStore>? logger = null)
        : base(connectionFactory, queryContext)
    {
        _options = options;
        _logger = logger;
    }

    // Ready, its read tables known, and no change waiting on any table it reads (D1: a report never reads a value that may be old).
    private const string ReadySql = """
        SELECT s.Fid, s.CacheKey FROM rt.RuntimeFieldCacheState s
        WHERE s.TableId = @tableId AND s.Status = @ready AND s.CacheKey IN (0, @userId)
          AND EXISTS (SELECT 1 FROM rt.RuntimeFieldCacheRead r WHERE r.CacheKey = s.CacheKey AND r.TableId = s.TableId AND r.Fid = s.Fid)
          AND NOT EXISTS (
              SELECT 1 FROM rt.RuntimeFieldCacheRead r
              JOIN rt.RuntimeCacheOutbox o ON o.TableId = r.ReadTableId OR r.ReadTableId = 0
              WHERE r.CacheKey = s.CacheKey AND r.TableId = s.TableId AND r.Fid = s.Fid)
        """;

    private const string StatesSql = """
        SELECT CacheKey, Fid, Status FROM rt.RuntimeFieldCacheState
        WHERE TableId = @tableId AND CacheKey IN @cacheKeys
        """;

    // Claims the row when it is new, not Building, or Building with no progress for StaleBuildMinutes (a stopped builder).
    private const string StartSql = """
        MERGE rt.RuntimeFieldCacheState WITH (HOLDLOCK) AS s
        USING (SELECT @cacheKey AS CacheKey, @tableId AS TableId, @fid AS Fid) AS k
            ON s.CacheKey = k.CacheKey AND s.TableId = k.TableId AND s.Fid = k.Fid
        WHEN MATCHED AND (s.Status <> @building OR s.ModifiedOn < DATEADD(MINUTE, -@staleMinutes, SYSUTCDATETIME())) THEN
            UPDATE SET Status = @building, FieldId = @fieldId, Done = 0, Error = NULL, ModifiedOn = SYSUTCDATETIME()
        WHEN NOT MATCHED THEN
            INSERT (CacheKey, TableId, Fid, FieldId, Status, Done, ModifiedOn)
            VALUES (@cacheKey, @tableId, @fid, @fieldId, @building, 0, SYSUTCDATETIME())
        OUTPUT $action;
        """;

    private const string ClearSql = """
        WHILE 1 = 1
        BEGIN
            DELETE TOP (50000) FROM rt.RuntimeFieldValue WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid = @fid;
            IF @@ROWCOUNT = 0 BREAK;
        END
        """;

    // Done only grows: several workers of one build report their running total in whatever order their writes finish.
    private const string ProgressSql = """
        UPDATE rt.RuntimeFieldCacheState SET Done = CASE WHEN @done > Done THEN @done ELSE Done END, ModifiedOn = SYSUTCDATETIME()
        WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid = @fid
        """;

    private const string FinishSql = """
        UPDATE rt.RuntimeFieldCacheState
        SET Status = @status, Error = @error, BuiltOn = CASE WHEN @status = @ready THEN SYSUTCDATETIME() ELSE BuiltOn END, ModifiedOn = SYSUTCDATETIME()
        WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid = @fid
          AND (@status <> @ready OR Status = @building)   -- marked stale while building (P6): stays Queued, rebuilt again
        """;

    public bool IsEnabled => _options.Value.Enabled;

    public async Task<IReadOnlyDictionary<int, long>> ReadyFieldsAsync(long tableId, long userId, CancellationToken ct = default)
    {
        var result = new Dictionary<int, long>();
        if (!_options.Value.Enabled) return result;
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            foreach (var (fid, cacheKey) in await connection.QueryAsync<(int Fid, long CacheKey)>(new CommandDefinition(ReadySql,
                         new { tableId, userId, ready = (byte)RuntimeCacheStatus.Ready }, cancellationToken: ct)))
                if (!result.TryGetValue(fid, out var existing) || existing == 0) result[fid] = cacheKey;   // the user's own entry wins
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName) { }   // migration 105 not applied: nothing cached
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Cannot tell: read the dynamic way, which is always correct.
            _logger?.LogWarning(ex, "Runtime cache: could not read Ready fields of table {TableId}; reports use the dynamic path.", tableId);
            result.Clear();
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<(long CacheKey, int Fid), RuntimeCacheStatus>> StatesAsync(long tableId, IReadOnlyCollection<long> cacheKeys,
        CancellationToken ct = default)
    {
        var result = new Dictionary<(long, int), RuntimeCacheStatus>();
        if (cacheKeys.Count == 0) return result;
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            foreach (var (cacheKey, fid, status) in await connection.QueryAsync<(long CacheKey, int Fid, byte Status)>(new CommandDefinition(StatesSql,
                         new { tableId, cacheKeys }, cancellationToken: ct)))
                result[(cacheKey, fid)] = (RuntimeCacheStatus)status;
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName) { }
        return result;
    }

    public async Task<bool> TryStartAsync(long cacheKey, long tableId, int fid, long fieldId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        var action = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(StartSql, new
        {
            cacheKey, tableId, fid, fieldId, building = (byte)RuntimeCacheStatus.Building, staleMinutes = Math.Max(1, _options.Value.StaleBuildMinutes)
        }, cancellationToken: ct));
        if (action is null) return false;   // another live builder has it
        await connection.ExecuteAsync(new CommandDefinition(ClearSql, new { cacheKey, tableId, fid }, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct));
        return true;
    }

    public async Task WriteAsync(long cacheKey, long tableId, int fid, IReadOnlyList<RuntimeCacheValue> values, int done, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        if (values.Count > 0)
        {
            using var data = new DataTable();
            data.Columns.Add("CacheKey", typeof(long));
            data.Columns.Add("TableId", typeof(long));
            data.Columns.Add("Fid", typeof(int));
            data.Columns.Add("RecordId", typeof(long));
            data.Columns.Add("ValueText", typeof(string));
            data.Columns.Add("ValueNum", typeof(decimal));
            data.Columns.Add("ValueDate", typeof(DateTime));
            foreach (var v in values)
                data.Rows.Add(cacheKey, tableId, fid, v.RecordId, (object?)v.Text ?? DBNull.Value, (object?)v.Num ?? DBNull.Value, (object?)v.Date ?? DBNull.Value);

            using var bulk = new SqlBulkCopy((SqlConnection)connection) { DestinationTableName = "rt.RuntimeFieldValue", BulkCopyTimeout = CommandTimeoutSeconds };
            foreach (DataColumn c in data.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
            await bulk.WriteToServerAsync(data, ct);
        }
        await connection.ExecuteAsync(new CommandDefinition(ProgressSql, new { cacheKey, tableId, fid, done }, cancellationToken: ct));
    }

    public async Task FinishAsync(long cacheKey, long tableId, int fid, bool ok, string? error, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(FinishSql, new
        {
            cacheKey, tableId, fid, error, status = (byte)(ok ? RuntimeCacheStatus.Ready : RuntimeCacheStatus.Failed), ready = (byte)RuntimeCacheStatus.Ready,
            building = (byte)RuntimeCacheStatus.Building
        }, cancellationToken: ct));
    }

    // ── P6 ───────────────────────────────────────────────────────────────────────────────────────────────

    private const string AddChangeSql = """
        INSERT rt.RuntimeCacheOutbox (TableId, RecordId, RecordPublicId, OldRefs) VALUES (@TableId, @RecordId, @RecordPublicId, @OldRefs)
        """;

    public async Task AddChangesAsync(IReadOnlyCollection<PowerBase.Application.Compute.ComputeChange> changes, IDbTransaction? transaction,
        CancellationToken ct = default)
    {
        if (!_options.Value.Enabled || changes.Count == 0) return;
        var rows = changes.Select(c => new
        {
            c.TableId,
            RecordId = c.Reason == PowerBase.Application.Compute.ComputeChangeReason.TableWide ? null : c.RecordId,
            RecordPublicId = c.Reason == PowerBase.Application.Compute.ComputeChangeReason.TableWide ? null : c.RecordPublicId,
            OldRefs = c.OldRefs is { Count: > 0 } o ? System.Text.Json.JsonSerializer.Serialize(o) : null
        }).ToList();
        try
        {
            if (transaction?.Connection != null)
            {
                // Same transaction as the data write: both commit or neither does.
                await transaction.Connection.ExecuteAsync(new CommandDefinition(AddChangeSql, rows, transaction, cancellationToken: ct));
                return;
            }
            await using var connection = await OpenConnectionAsync(ct);
            await connection.ExecuteAsync(new CommandDefinition(AddChangeSql, rows, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName) { }   // migration 106 not applied: nothing is cached yet either
    }

    public async Task SetReadsAsync(long cacheKey, long tableId, int fid, IReadOnlyCollection<long> readTableIds, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE rt.RuntimeFieldCacheRead WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid = @fid", new { cacheKey, tableId, fid }, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT rt.RuntimeFieldCacheRead (CacheKey, TableId, Fid, ReadTableId) VALUES (@cacheKey, @tableId, @fid, @readTableId)",
            readTableIds.Distinct().Select(readTableId => new { cacheKey, tableId, fid, readTableId }).ToList(), cancellationToken: ct));
    }

    public async Task<IReadOnlyList<RuntimeCacheChange>> PendingChangesAsync(int max, CancellationToken ct = default)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            var rows = (await connection.QueryAsync<(long Id, long TableId, long? RecordId, Guid? RecordPublicId, string? OldRefs)>(new CommandDefinition(
                "SELECT TOP (@max) Id, TableId, RecordId, RecordPublicId, OldRefs FROM rt.RuntimeCacheOutbox ORDER BY Id", new { max }, cancellationToken: ct))).ToList();
            // A delete is recorded by PublicId: resolve it (the soft-deleted row is still there).
            var ids = new Dictionary<Guid, long>();
            foreach (var g in rows.Where(r => r.RecordId is null && r.RecordPublicId is not null).GroupBy(r => r.TableId))
                foreach (var (publicId, id) in await connection.QueryAsync<(Guid PublicId, long Id)>(new CommandDefinition(
                             $"SELECT PublicId, Id FROM {PowerBase.Domain.Constants.PhysicalNaming.FullTableName(g.Key)} WHERE PublicId IN @publicIds",
                             new { publicIds = g.Select(r => r.RecordPublicId!.Value).Distinct().ToList() }, cancellationToken: ct)))
                    ids[publicId] = id;
            return rows.Select(r => new RuntimeCacheChange(r.Id, r.TableId,
                    r.RecordId ?? (r.RecordPublicId is { } p ? ids.GetValueOrDefault(p) is var id and > 0 ? id : null : null),
                    r.OldRefs is null ? null : System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, long?>>(r.OldRefs)))
                // A PublicId that no longer resolves is treated as a whole-table change (safe: full rebuild).
                .ToList();
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName) { return []; }
    }

    public async Task DeleteChangesAsync(IReadOnlyCollection<long> changeIds, CancellationToken ct = default)
    {
        if (changeIds.Count == 0) return;
        await using var connection = await OpenConnectionAsync(ct);
        foreach (var chunk in changeIds.Chunk(2000))
            await connection.ExecuteAsync(new CommandDefinition("DELETE rt.RuntimeCacheOutbox WHERE Id IN @ids", new { ids = chunk }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<RuntimeCachedField>> FieldsReadingAsync(IReadOnlyCollection<long> tableIds, CancellationToken ct = default)
    {
        if (tableIds.Count == 0) return [];
        await using var connection = await OpenConnectionAsync(ct);
        return (await connection.QueryAsync<(long CacheKey, long TableId, int Fid, long FieldId, byte Status)>(new CommandDefinition("""
                SELECT DISTINCT s.CacheKey, s.TableId, s.Fid, s.FieldId, s.Status
                FROM rt.RuntimeFieldCacheState s
                JOIN rt.RuntimeFieldCacheRead r ON r.CacheKey = s.CacheKey AND r.TableId = s.TableId AND r.Fid = s.Fid
                WHERE s.Status IN (@building, @ready) AND (r.ReadTableId IN @tableIds OR r.ReadTableId = 0)
                """, new { tableIds, building = (byte)RuntimeCacheStatus.Building, ready = (byte)RuntimeCacheStatus.Ready }, cancellationToken: ct)))
            .Select(r => new RuntimeCachedField(r.CacheKey, r.TableId, r.Fid, r.FieldId, (RuntimeCacheStatus)r.Status)).ToList();
    }

    public async Task ReplaceAsync(long cacheKey, long tableId, int fid, IReadOnlyCollection<long> recordIds, IReadOnlyList<RuntimeCacheValue> values,
        CancellationToken ct = default)
    {
        if (recordIds.Count == 0) return;
        await using var connection = await OpenConnectionAsync(ct);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var chunk in recordIds.Chunk(2000))
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE rt.RuntimeFieldValue WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid = @fid AND RecordId IN @ids",
                new { cacheKey, tableId, fid, ids = chunk }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT rt.RuntimeFieldValue (CacheKey, TableId, Fid, RecordId, ValueText, ValueNum, ValueDate)
            VALUES (@cacheKey, @tableId, @fid, @RecordId, @Text, @Num, @Date)
            """, values.Select(v => new { cacheKey, tableId, fid, v.RecordId, v.Text, v.Num, v.Date }).ToList(), tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public async Task MarkStaleAsync(long cacheKey, long tableId, int fid, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE rt.RuntimeFieldCacheState SET Status = @queued, ModifiedOn = SYSUTCDATETIME() WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid = @fid",
            new { cacheKey, tableId, fid, queued = (byte)RuntimeCacheStatus.Queued }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<long>> IdsWhereAsync(long tableId, int column, IReadOnlyCollection<long> values, CancellationToken ct = default)
    {
        if (values.Count == 0) return [];
        await using var connection = await OpenConnectionAsync(ct);
        var result = new List<long>();
        foreach (var chunk in values.Chunk(2000))
            result.AddRange(await connection.QueryAsync<long>(new CommandDefinition(
                $"SELECT Id FROM {PowerBase.Domain.Constants.PhysicalNaming.FullTableName(tableId)} WHERE {PowerBase.Domain.Constants.PhysicalNaming.ColumnName(column)} IN @values",
                new { values = chunk }, cancellationToken: ct)));
        return result;
    }

    public async Task<IReadOnlyList<long>> ColumnValuesAsync(long tableId, int column, IReadOnlyCollection<long> recordIds, CancellationToken ct = default)
    {
        if (recordIds.Count == 0) return [];
        await using var connection = await OpenConnectionAsync(ct);
        var col = PowerBase.Domain.Constants.PhysicalNaming.ColumnName(column);
        var result = new List<long>();
        foreach (var chunk in recordIds.Chunk(2000))
            result.AddRange(await connection.QueryAsync<long>(new CommandDefinition(
                $"SELECT {col} FROM {PowerBase.Domain.Constants.PhysicalNaming.FullTableName(tableId)} WHERE Id IN @ids AND {col} IS NOT NULL",
                new { ids = chunk }, cancellationToken: ct)));
        return result;
    }

    // ── P8 ───────────────────────────────────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<long>> UserKeysAsync(CancellationToken ct = default)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            return (await connection.QueryAsync<long>(new CommandDefinition(
                "SELECT DISTINCT CacheKey FROM rt.RuntimeFieldCacheState WHERE CacheKey > 0", cancellationToken: ct))).ToList();
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName) { return []; }
    }

    // States go first: a report stops reading the user's values at once; the values follow in batches (a large table holds many).
    private const string DeleteUserSql = """
        DELETE rt.RuntimeFieldCacheState WHERE CacheKey = @userId;
        DELETE rt.RuntimeFieldCacheRead WHERE CacheKey = @userId;
        WHILE 1 = 1
        BEGIN
            DELETE TOP (50000) FROM rt.RuntimeFieldValue WHERE CacheKey = @userId;
            IF @@ROWCOUNT = 0 BREAK;
        END
        """;

    public async Task DeleteUserAsync(long userId, CancellationToken ct = default)
    {
        if (userId <= 0) return;   // never the shared cache
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            await connection.ExecuteAsync(new CommandDefinition(DeleteUserSql, new { userId }, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName) { }
    }
}
