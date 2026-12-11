using System.Collections.Concurrent;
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
    // One row per ready field and table it reads (the join is the "read tables known" test): the report result cache needs those tables.
    private const string ReadySql = """
        SELECT s.Fid, s.CacheKey, r.ReadTableId
        FROM rt.RuntimeFieldCacheState s
        JOIN rt.RuntimeFieldCacheRead r ON r.CacheKey = s.CacheKey AND r.TableId = s.TableId AND r.Fid = s.Fid
        WHERE s.TableId = @tableId AND s.Status = @ready AND s.CacheKey IN (0, @userId)
          AND NOT EXISTS (
              SELECT 1 FROM rt.RuntimeFieldCacheRead r2
              JOIN rt.RuntimeCacheOutbox o ON o.TableId = r2.ReadTableId OR r2.ReadTableId = 0
              WHERE r2.CacheKey = s.CacheKey AND r2.TableId = s.TableId AND r2.Fid = s.Fid)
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
            var reads = new Dictionary<(int Fid, long CacheKey), List<long>>();
            foreach (var (fid, cacheKey, readTableId) in await connection.QueryAsync<(int Fid, long CacheKey, long ReadTableId)>(new CommandDefinition(ReadySql,
                         new { tableId, userId, ready = (byte)RuntimeCacheStatus.Ready }, cancellationToken: ct)))
            {
                if (!result.TryGetValue(fid, out var existing) || existing == 0) result[fid] = cacheKey;   // the user's own entry wins
                if (!reads.TryGetValue((fid, cacheKey), out var tables)) reads[(fid, cacheKey)] = tables = [];
                tables.Add(readTableId);
            }
            // An answer built from these cached values depends on the tables they were worked out from, not on the cache's own
            // bookkeeping tables (see SqlReadTracker): tell the report result cache (ResultCache:Scope = Table).
            NoteReadTables(result.SelectMany(r => reads.GetValueOrDefault((r.Key, r.Value)) ?? []));
            await TouchReadAsync(connection, tableId, result, ct);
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

    /// <summary>Adds the physical tables the ready fields read to the open report read scope. 0 means "any table": the answer cannot be tied
    /// to tables, so the scope is marked incomplete and the answer is not cached per table.</summary>
    internal static void NoteReadTables(IEnumerable<long> readTableIds)
    {
        foreach (var id in readTableIds.Distinct())
        {
            if (id == 0) PowerBase.Application.Common.Caching.ReportReadScope.Current?.MarkIncomplete("runtime-field-reads-any-table");
            else PowerBase.Application.Common.Caching.ReportReadScope.Note(PowerBase.Domain.Constants.PhysicalNaming.FullTableName(id));
        }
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
        // An empty value is not stored: reports read a missing row as NULL (subquery on the record's Id), the same as a row of NULLs, and
        // most records of most cached fields are empty. The progress below still counts them: `done` is records worked out, not rows.
        var stored = values.Where(RuntimeCacheValues.HasValue).ToList();
        if (stored.Count > 0)
        {
            using var data = new DataTable();
            data.Columns.Add("CacheKey", typeof(long));
            data.Columns.Add("TableId", typeof(long));
            data.Columns.Add("Fid", typeof(int));
            data.Columns.Add("RecordId", typeof(long));
            data.Columns.Add("ValueText", typeof(string));
            data.Columns.Add("ValueNum", typeof(decimal));
            data.Columns.Add("ValueDate", typeof(DateTime));
            foreach (var v in stored)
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
        // The old rows are gone; only a record that now has a value gets a new one (an empty value reads as a missing row).
        var stored = values.Where(RuntimeCacheValues.HasValue).Select(v => new { cacheKey, tableId, fid, v.RecordId, v.Text, v.Num, v.Date }).ToList();
        if (stored.Count > 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT rt.RuntimeFieldValue (CacheKey, TableId, Fid, RecordId, ValueText, ValueNum, ValueDate)
                VALUES (@cacheKey, @tableId, @fid, @RecordId, @Text, @Num, @Date)
                """, stored, tx, cancellationToken: ct));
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
        DELETE rt.RuntimeFieldBuildRange WHERE CacheKey = @userId;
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

    // ── Shared build: the id ranges of a build live in the database (tenant migration 107) ─────────────────────────────────

    private const string PlanDeleteSql =
        "DELETE rt.RuntimeFieldBuildRange WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid = @fid";

    private const string PlanInsertSql = """
        INSERT rt.RuntimeFieldBuildRange (CacheKey, TableId, Fid, RangeStart, RangeEnd, UserId, Status)
        VALUES (@cacheKey, @tableId, @fid, @after, @upTo, @userId, 0)
        """;

    // The next range that is pending or whose lease ran out, of a field that is still Building. READPAST: instances claiming at the same
    // moment each get a different row instead of waiting for each other.
    private const string ClaimSql = """
        ;WITH next AS (
            SELECT TOP (1) r.*
            FROM rt.RuntimeFieldBuildRange r WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE (r.Status = 0 OR (r.Status = 1 AND r.LeaseUntil < SYSUTCDATETIME() AND r.Attempts < @maxAttempts))
              AND (@filtered = 0 OR (r.CacheKey = @cacheKey AND r.TableId = @tableId AND r.Fid = @fid))
              AND EXISTS (SELECT 1 FROM rt.RuntimeFieldCacheState s
                          WHERE s.CacheKey = r.CacheKey AND s.TableId = r.TableId AND s.Fid = r.Fid AND s.Status = @building)
            ORDER BY r.CacheKey, r.TableId, r.Fid, r.RangeStart)
        UPDATE next
        SET Status = 1, ClaimedBy = @owner, LeaseUntil = DATEADD(SECOND, @leaseSeconds, SYSUTCDATETIME()), Attempts = Attempts + 1,
            ModifiedOn = SYSUTCDATETIME()
        OUTPUT inserted.CacheKey, inserted.TableId, inserted.Fid, inserted.UserId, inserted.RangeStart, inserted.RangeEnd, inserted.Attempts;
        """;

    private const string ClearRangeSql = """
        DELETE rt.RuntimeFieldValue
        WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid = @fid AND RecordId > @after AND RecordId <= @upTo
        """;

    // Where the build stands: a range claimed with its lease run out and no attempts left counts as failed.
    private const string ProgressSelectSql = """
        SELECT
            ISNULL(SUM(CASE WHEN r.Status = 0 THEN 1 ELSE 0 END), 0) AS Pending,
            ISNULL(SUM(CASE WHEN r.Status = 1 AND NOT (r.LeaseUntil < SYSUTCDATETIME() AND r.Attempts >= @maxAttempts) THEN 1 ELSE 0 END), 0) AS Claimed,
            ISNULL(SUM(CASE WHEN r.Status = 2 THEN 1 ELSE 0 END), 0) AS Done,
            ISNULL(SUM(CASE WHEN r.Status = 3 OR (r.Status = 1 AND r.LeaseUntil < SYSUTCDATETIME() AND r.Attempts >= @maxAttempts) THEN 1 ELSE 0 END), 0) AS Failed,
            ISNULL(SUM(CASE WHEN r.Status = 2 THEN CAST(r.Records AS BIGINT) ELSE CAST(0 AS BIGINT) END), 0) AS Records,
            MAX(r.Error) AS Error,
            (SELECT TOP (1) s.Status FROM rt.RuntimeFieldCacheState s WHERE s.CacheKey = @cacheKey AND s.TableId = @tableId AND s.Fid = @fid) AS StateStatus
        FROM rt.RuntimeFieldBuildRange r
        WHERE r.CacheKey = @cacheKey AND r.TableId = @tableId AND r.Fid = @fid
        """;

    // The field's Done is the number of records of the ranges that are done (it only grows), and the row stays fresh: a Building row with no
    // progress for StaleBuildMinutes is taken over by the next builder.
    private const string CompleteSql = """
        UPDATE rt.RuntimeFieldBuildRange
        SET Status = 2, Records = @records, LeaseUntil = NULL, Error = NULL, ModifiedOn = SYSUTCDATETIME()
        WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid = @fid AND RangeStart = @after AND ClaimedBy = @owner AND Status = 1;
        UPDATE s
        SET Done = CASE WHEN d.Records > s.Done THEN d.Records ELSE s.Done END, ModifiedOn = SYSUTCDATETIME()
        FROM rt.RuntimeFieldCacheState s
        CROSS APPLY (SELECT CAST(ISNULL(SUM(CAST(r.Records AS BIGINT)), 0) AS INT) AS Records
                     FROM rt.RuntimeFieldBuildRange r
                     WHERE r.CacheKey = s.CacheKey AND r.TableId = s.TableId AND r.Fid = s.Fid AND r.Status = 2) d
        WHERE s.CacheKey = @cacheKey AND s.TableId = @tableId AND s.Fid = @fid;
        """;

    private const string FailRangeSql = """
        UPDATE rt.RuntimeFieldBuildRange
        SET Status = CASE WHEN Attempts >= @maxAttempts THEN 3 ELSE 0 END, ClaimedBy = NULL, LeaseUntil = NULL, Error = @error, ModifiedOn = SYSUTCDATETIME()
        WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid = @fid AND RangeStart = @after AND ClaimedBy = @owner AND Status = 1;
        """;

    internal sealed class ClaimRow
    {
        public long CacheKey { get; set; }
        public long TableId { get; set; }
        public int Fid { get; set; }
        public long UserId { get; set; }
        public long RangeStart { get; set; }
        public long RangeEnd { get; set; }
        public int Attempts { get; set; }
    }

    internal sealed class ProgressRow
    {
        public int Pending { get; set; }
        public int Claimed { get; set; }
        public int Done { get; set; }
        public int Failed { get; set; }
        public long Records { get; set; }
        public string? Error { get; set; }
        public byte? StateStatus { get; set; }
    }

    private static RuntimeBuildProgress ToProgress(ProgressRow r) =>
        new(r.Pending, r.Claimed, r.Done, r.Failed, r.Records, r.Error, r.StateStatus is { } status ? (RuntimeCacheStatus)status : null);

    public bool SharesRanges => _options.Value.Enabled && _options.Value.ShareRanges;

    public async Task<bool> PlanRangesAsync(long cacheKey, long tableId, int fid, long userId, IReadOnlyList<(long After, long UpTo)> ranges, CancellationToken ct = default)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await connection.ExecuteAsync(new CommandDefinition(PlanDeleteSql, new { cacheKey, tableId, fid }, tx, cancellationToken: ct));
            foreach (var chunk in ranges.Chunk(500))
                await connection.ExecuteAsync(new CommandDefinition(PlanInsertSql,
                    chunk.Select(r => new { cacheKey, tableId, fid, after = r.After, upTo = r.UpTo, userId }).ToList(), tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
            return true;
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName)
        {
            return false;   // migration 107 not applied: the build is worked out by one process
        }
    }

    public async Task<RuntimeBuildRange?> ClaimRangeAsync(string owner, TimeSpan lease, int maxAttempts, (long CacheKey, long TableId, int Fid)? only, CancellationToken ct = default)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            var rows = await connection.QueryAsync<ClaimRow>(new CommandDefinition(ClaimSql, new
            {
                owner, leaseSeconds = (int)Math.Max(10, lease.TotalSeconds), maxAttempts = Math.Max(1, maxAttempts), building = (byte)RuntimeCacheStatus.Building,
                filtered = only is null ? 0 : 1, cacheKey = only?.CacheKey ?? 0L, tableId = only?.TableId ?? 0L, fid = only?.Fid ?? 0
            }, cancellationToken: ct));
            var row = rows.FirstOrDefault();
            return row is null ? null : new RuntimeBuildRange(row.CacheKey, row.TableId, row.Fid, row.UserId, row.RangeStart, row.RangeEnd, row.Attempts);
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName)
        {
            return null;
        }
    }

    public async Task ClearRangeAsync(RuntimeBuildRange range, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(ClearRangeSql,
            new { cacheKey = range.CacheKey, tableId = range.TableId, fid = range.Fid, after = range.After, upTo = range.UpTo },
            commandTimeout: CommandTimeoutSeconds, cancellationToken: ct));
    }

    public async Task<RuntimeBuildProgress> CompleteRangeAsync(RuntimeBuildRange range, string owner, int records, int maxAttempts, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        return ToProgress(await connection.QueryFirstAsync<ProgressRow>(new CommandDefinition(CompleteSql + ProgressSelectSql, new
        {
            cacheKey = range.CacheKey, tableId = range.TableId, fid = range.Fid, after = range.After, owner, records, maxAttempts = Math.Max(1, maxAttempts)
        }, cancellationToken: ct)));
    }

    public async Task<RuntimeBuildProgress> FailRangeAsync(RuntimeBuildRange range, string owner, string error, int maxAttempts, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        return ToProgress(await connection.QueryFirstAsync<ProgressRow>(new CommandDefinition(FailRangeSql + ProgressSelectSql, new
        {
            cacheKey = range.CacheKey, tableId = range.TableId, fid = range.Fid, after = range.After, owner,
            error = error.Length > 400 ? error[..400] : error, maxAttempts = Math.Max(1, maxAttempts)
        }, cancellationToken: ct)));
    }

    public async Task<RuntimeBuildProgress> RangeProgressAsync(long cacheKey, long tableId, int fid, int maxAttempts, CancellationToken ct = default)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            return ToProgress(await connection.QueryFirstAsync<ProgressRow>(new CommandDefinition(ProgressSelectSql,
                new { cacheKey, tableId, fid, maxAttempts = Math.Max(1, maxAttempts) }, cancellationToken: ct)));
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName)
        {
            return new RuntimeBuildProgress(0, 0, 0, 0, 0, null, null);
        }
    }

    // ── Jobs handed from the API to the ComputeWorker (tenant migration 108) ────────────────────────────────────────────────────

    // New, or a running job whose lease ran out (its replica died): queued again. A queued or live running job is left alone.
    private const string EnqueueJobSql = """
        MERGE rt.RuntimeCacheJob WITH (HOLDLOCK) AS j
        USING (SELECT @userId AS UserId, @appId AS AppId, @reportId AS ReportId) AS k
            ON j.UserId = k.UserId AND j.AppId = k.AppId AND j.ReportId = k.ReportId
        WHEN NOT MATCHED THEN
            INSERT (UserId, AppId, ReportId, Status) VALUES (@userId, @appId, @reportId, 0)
        WHEN MATCHED AND j.Status = 1 AND j.LeaseUntil < SYSUTCDATETIME() THEN
            UPDATE SET Status = 0, ClaimedBy = NULL, LeaseUntil = NULL, RequestedOn = SYSUTCDATETIME();
        """;

    private const string ClaimJobSql = """
        ;WITH next AS (
            SELECT TOP (1) *
            FROM rt.RuntimeCacheJob WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE (Status = 0 OR (Status = 1 AND LeaseUntil < SYSUTCDATETIME()))
              AND ((@priority = 1 AND ReportId <> 0) OR (@priority = 0 AND ReportId = 0))
            ORDER BY RequestedOn)
        UPDATE next SET Status = 1, ClaimedBy = @owner, LeaseUntil = DATEADD(SECOND, @leaseSeconds, SYSUTCDATETIME())
        OUTPUT inserted.UserId, inserted.AppId, inserted.ReportId;
        """;

    internal sealed class JobRow
    {
        public long UserId { get; set; }
        public long AppId { get; set; }
        public long ReportId { get; set; }
    }

    public async Task<bool> EnqueueJobAsync(RuntimeCacheJob job, CancellationToken ct = default)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            await connection.ExecuteAsync(new CommandDefinition(EnqueueJobSql, new { userId = job.UserId, appId = job.AppId, reportId = job.ReportId ?? 0L }, cancellationToken: ct));
            return true;
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName)
        {
            return false;   // migration 108 not applied
        }
    }

    public async Task<RuntimeCacheJob?> ClaimJobAsync(string owner, TimeSpan lease, bool priority, CancellationToken ct = default)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            var row = (await connection.QueryAsync<JobRow>(new CommandDefinition(ClaimJobSql,
                new { owner, leaseSeconds = (int)Math.Max(30, lease.TotalSeconds), priority = priority ? 1 : 0 }, cancellationToken: ct))).FirstOrDefault();
            return row is null ? null : new RuntimeCacheJob(QueryContext.TenantId, row.UserId, row.AppId, row.ReportId == 0 ? null : row.ReportId);
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName)
        {
            return null;
        }
    }

    public async Task RenewJobAsync(RuntimeCacheJob job, string owner, TimeSpan lease, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE rt.RuntimeCacheJob SET LeaseUntil = DATEADD(SECOND, @leaseSeconds, SYSUTCDATETIME())
            WHERE UserId = @userId AND AppId = @appId AND ReportId = @reportId AND ClaimedBy = @owner AND Status = 1
            """, new { owner, leaseSeconds = (int)Math.Max(30, lease.TotalSeconds), userId = job.UserId, appId = job.AppId, reportId = job.ReportId ?? 0L }, cancellationToken: ct));
    }

    public async Task CompleteJobAsync(RuntimeCacheJob job, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE rt.RuntimeCacheJob WHERE UserId = @userId AND AppId = @appId AND ReportId = @reportId",
            new { userId = job.UserId, appId = job.AppId, reportId = job.ReportId ?? 0L }, cancellationToken: ct));
    }

    public async Task<RuntimeJobState> JobStateAsync(RuntimeCacheJob job, CancellationToken ct = default)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(ct);
            var row = (await connection.QueryAsync<(byte Status, DateTime RequestedOn)>(new CommandDefinition(
                "SELECT Status, RequestedOn FROM rt.RuntimeCacheJob WHERE UserId = @userId AND AppId = @appId AND ReportId = @reportId",
                new { userId = job.UserId, appId = job.AppId, reportId = job.ReportId ?? 0L }, cancellationToken: ct))).ToList();
            if (row.Count == 0) return new RuntimeJobState(RuntimeJobStatus.None, null);
            return new RuntimeJobState(row[0].Status == 1 ? RuntimeJobStatus.Running : RuntimeJobStatus.Queued, DateTime.SpecifyKind(row[0].RequestedOn, DateTimeKind.Utc));
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectName)
        {
            return new RuntimeJobState(RuntimeJobStatus.None, null);
        }
    }

    // ── Phase 2: automatic cleanup ───────────────────────────────────────────────────────────────────────

    private static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(55);
    private static readonly ConcurrentDictionary<(long Tenant, long CacheKey, long TableId, int Fid), DateTime> Touched = new();
    private static readonly ConcurrentDictionary<long, DateTime> TouchOffUntil = new();   // per tenant: its database may not have migration 117 yet

    /// <summary>Notes that reports read these cached fields (LastReadOn, tenant migration 117), at most once an hour per field and process,
    /// so the cleanup can tell a field nobody reads from one that is used. Never fails a report: without the column it stays quiet for 10 minutes.</summary>
    private async Task TouchReadAsync(SqlConnection connection, long tableId, IReadOnlyDictionary<int, long> read, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var tenant = QueryContext.TenantId;
        if (read.Count == 0 || (TouchOffUntil.TryGetValue(tenant, out var off) && now < off)) return;
        var due = read.Where(r => !Touched.TryGetValue((tenant, r.Value, tableId, r.Key), out var at) || now - at > TouchEvery).ToList();
        if (due.Count == 0) return;
        try
        {
            foreach (var group in due.GroupBy(d => d.Value))
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE rt.RuntimeFieldCacheState SET LastReadOn = SYSUTCDATETIME()
                    WHERE CacheKey = @cacheKey AND TableId = @tableId AND Fid IN @fids
                      AND (LastReadOn IS NULL OR LastReadOn < DATEADD(MINUTE, -50, SYSUTCDATETIME()))
                    """, new { cacheKey = group.Key, tableId, fids = group.Select(g => g.Key).ToArray() }, cancellationToken: ct));
            foreach (var d in due) Touched[(tenant, d.Value, tableId, d.Key)] = now;
        }
        catch (SqlException ex) when (ex.Number is 207 or InvalidObjectName) { TouchOffUntil[tenant] = now.AddMinutes(10); }   // migration 117 not applied yet
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger?.LogDebug(ex, "Runtime cache: could not note the read of table {TableId}.", tableId); }
    }

    private sealed record FieldKey(long CacheKey, long TableId, int Fid);

    /// <summary>A SQL Server application lock held by the sweeping connection (released on dispose, or when the connection dies).</summary>
    private sealed class SweepLock : IAsyncDisposable
    {
        private const string Resource = "rt.RuntimeCacheCleanup";
        private readonly SqlConnection _connection;
        private SweepLock(SqlConnection connection) => _connection = connection;

        public static async Task<SweepLock?> TryAcquireAsync(SqlConnection connection, CancellationToken ct)
        {
            var result = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 0; SELECT @r;",
                new { resource = Resource }, cancellationToken: ct));
            return result >= 0 ? new SweepLock(connection) : null;
        }

        public async ValueTask DisposeAsync()
        {
            try { await _connection.ExecuteAsync("EXEC sp_releaseapplock @Resource = @resource, @LockOwner = N'Session';", new { resource = Resource }); }
            catch { /* the lock goes with the connection anyway */ }
        }
    }

    // A field's state row is the "live" marker: reports read only Ready ones, a build claims its row. The state is therefore deleted FIRST,
    // and the values and bookkeeping go only while no state row exists again (a build that started meanwhile keeps what it writes).
    private const string OrphanPredicate = """
        (NOT EXISTS (SELECT 1 FROM meta.AppTable t JOIN meta.App a ON a.Id = t.AppId WHERE t.Id = s.TableId AND t.IsDeleted = 0 AND a.IsDeleted = 0)
         OR NOT EXISTS (SELECT 1 FROM meta.AppField f WHERE f.Id = s.FieldId AND f.IsDeleted = 0))
        """;

    public async Task<RuntimeCacheSweepResult> SweepAsync(RuntimeCacheSweepSettings settings, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        var shape = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT CASE WHEN OBJECT_ID('rt.RuntimeFieldCacheState') IS NULL OR OBJECT_ID('rt.RuntimeFieldValue') IS NULL THEN 0
                        WHEN COL_LENGTH('rt.RuntimeFieldCacheState', 'LastReadOn') IS NULL THEN 1 ELSE 2 END
            """, cancellationToken: ct));
        if (shape == 0) return RuntimeCacheSweepResult.Nothing(settings.DryRun);
        // One sweep per tenant database at a time, whichever replica or API instance it runs in (the others skip this round).
        await using var sweepLock = await SweepLock.TryAcquireAsync(connection, ct);
        if (sweepLock is null) return RuntimeCacheSweepResult.Nothing(settings.DryRun);
        var hasLastRead = shape == 2;
        var hasMeta = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT CASE WHEN OBJECT_ID('meta.AppTable') IS NOT NULL AND OBJECT_ID('meta.App') IS NOT NULL AND OBJECT_ID('meta.AppField') IS NOT NULL THEN 1 ELSE 0 END",
            cancellationToken: ct)) == 1;

        var size = await connection.QuerySingleAsync<(long Rows, double Gib)>(new CommandDefinition("""
            SELECT ISNULL(SUM(CASE WHEN index_id IN (0, 1) THEN row_count ELSE 0 END), 0) AS Rows,
                   CAST(ISNULL(SUM(used_page_count), 0) * 8.0 / 1048576 AS float) AS Gib
            FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID('rt.RuntimeFieldValue')
            """, cancellationToken: ct));

        // Without LastReadOn the age of a field is not known (BuiltOn would call a heavily read field old): the rules that need it stay off.
        var lastUse = hasLastRead ? "COALESCE(s.LastReadOn, s.BuiltOn, s.ModifiedOn)" : "COALESCE(s.BuiltOn, s.ModifiedOn)";
        var building = (byte)RuntimeCacheStatus.Building;
        var parameters = new DynamicParameters(new
        {
            building, queued = (byte)RuntimeCacheStatus.Queued, failed = (byte)RuntimeCacheStatus.Failed,
            staleHours = Math.Max(1, settings.StaleRowsHours), unusedDays = Math.Max(1, settings.UnusedDays), idleHours = Math.Max(1, settings.UserIdleHours)
        });

        var handled = new HashSet<FieldKey>();
        var rules = new List<RuntimeCacheSweepRule>();

        if (settings.Orphans && hasMeta)
            rules.Add(await RetireRuleAsync(connection, "orphans",
                $"SELECT s.CacheKey, s.TableId, s.Fid FROM rt.RuntimeFieldCacheState s WHERE s.Status <> @building AND {OrphanPredicate}",
                OrphanPredicate, parameters, handled, settings, ct));

        if (settings.StaleRowsHours > 0)
            rules.Add(await EmptyStaleRuleAsync(connection, parameters, handled, settings, ct));

        if (hasLastRead && settings.UnusedDays > 0)
            rules.Add(await RetireRuleAsync(connection, "unused",
                $"SELECT s.CacheKey, s.TableId, s.Fid FROM rt.RuntimeFieldCacheState s WHERE s.Status <> @building AND s.CacheKey = 0 AND {lastUse} < DATEADD(DAY, -@unusedDays, SYSUTCDATETIME())",
                $"s.CacheKey = 0 AND {lastUse} < DATEADD(DAY, -@unusedDays, SYSUTCDATETIME())", parameters, handled, settings, ct));

        if (hasLastRead && settings.UserIdleHours > 0)
            rules.Add(await RetireRuleAsync(connection, "idle-users",
                $"SELECT s.CacheKey, s.TableId, s.Fid FROM rt.RuntimeFieldCacheState s WHERE s.Status <> @building AND s.CacheKey > 0 AND {lastUse} < DATEADD(HOUR, -@idleHours, SYSUTCDATETIME())",
                $"s.CacheKey > 0 AND {lastUse} < DATEADD(HOUR, -@idleHours, SYSUTCDATETIME())", parameters, handled, settings, ct));

        var overBudget = false;
        if (settings.MaxGiB > 0 && size.Gib > settings.MaxGiB)
        {
            var avgBytes = size.Rows > 0 ? size.Gib * 1073741824.0 / size.Rows : 0;
            var needBytes = (size.Gib - settings.MaxGiB) * 1073741824.0 - rules.Sum(r => r.Rows) * avgBytes;   // what the rules above already free
            rules.Add(needBytes > 0 && avgBytes > 0
                ? await RetireRuleAsync(connection, "budget",
                    $"SELECT s.CacheKey, s.TableId, s.Fid FROM rt.RuntimeFieldCacheState s WHERE s.Status <> @building AND EXISTS (SELECT 1 FROM rt.RuntimeFieldValue v WHERE v.CacheKey = s.CacheKey AND v.TableId = s.TableId AND v.Fid = s.Fid) ORDER BY CASE WHEN s.Status IN (@queued, @failed) THEN 0 ELSE 1 END, {lastUse}",
                    "1 = 1", parameters, handled, settings, ct, stopAfterBytes: needBytes, avgBytes: avgBytes)
                : new RuntimeCacheSweepRule("budget", 0, 0));
            overBudget = size.Gib * 1073741824.0 - rules.Sum(r => r.Rows) * avgBytes > settings.MaxGiB * 1073741824.0;
        }
        return new RuntimeCacheSweepResult(settings.DryRun, rules, size.Gib, size.Rows, overBudget);
    }

    /// <summary>Rule "stale": a Queued or Failed field loses its values after a while but keeps its state (it rebuilds on demand).</summary>
    private async Task<RuntimeCacheSweepRule> EmptyStaleRuleAsync(SqlConnection connection, DynamicParameters parameters, HashSet<FieldKey> handled,
        RuntimeCacheSweepSettings settings, CancellationToken ct)
    {
        const string stillStale = "s.Status IN (@queued, @failed) AND s.ModifiedOn < DATEADD(HOUR, -@staleHours, SYSUTCDATETIME())";
        var candidates = (await connection.QueryAsync<FieldKey>(new CommandDefinition($"""
            SELECT s.CacheKey, s.TableId, s.Fid FROM rt.RuntimeFieldCacheState s
            WHERE {stillStale}
              AND EXISTS (SELECT 1 FROM rt.RuntimeFieldValue v WHERE v.CacheKey = s.CacheKey AND v.TableId = s.TableId AND v.Fid = s.Fid)
            """, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct))).ToList();
        int fields = 0; long rows = 0;
        foreach (var key in candidates)
        {
            if (!handled.Add(key)) continue;
            var keyed = Keyed(parameters, key);
            if (settings.DryRun) { rows += await CountValuesAsync(connection, keyed, ct); fields++; continue; }
            var removed = await DeleteValuesAsync(connection, keyed,
                $"EXISTS (SELECT 1 FROM rt.RuntimeFieldCacheState s WHERE s.CacheKey = @k AND s.TableId = @t AND s.Fid = @f AND {stillStale})", settings, ct);
            if (removed > 0)
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE s SET Done = 0 FROM rt.RuntimeFieldCacheState s WHERE s.CacheKey = @k AND s.TableId = @t AND s.Fid = @f AND s.Status IN (@queued, @failed)",
                    keyed, cancellationToken: ct));
            rows += removed; fields++;
        }
        return new RuntimeCacheSweepRule("stale", fields, rows);
    }

    /// <summary>A rule that retires whole fields (state, values, read tables and build ranges): orphans, unused, idle users and the budget.
    /// The state row goes first (guarded: not Building and the rule's condition still holds), so reports stop reading it at once.</summary>
    private async Task<RuntimeCacheSweepRule> RetireRuleAsync(SqlConnection connection, string rule, string candidateSql, string statePredicate,
        DynamicParameters parameters, HashSet<FieldKey> handled, RuntimeCacheSweepSettings settings, CancellationToken ct,
        double stopAfterBytes = 0, double avgBytes = 0)
    {
        var candidates = (await connection.QueryAsync<FieldKey>(new CommandDefinition(candidateSql, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct))).ToList();
        int fields = 0; long rows = 0;
        foreach (var key in candidates)
        {
            if (stopAfterBytes > 0 && rows * avgBytes >= stopAfterBytes) break;
            if (!handled.Add(key)) continue;
            var keyed = Keyed(parameters, key);
            if (settings.DryRun) { rows += await CountValuesAsync(connection, keyed, ct); fields++; continue; }

            var gone = await connection.ExecuteAsync(new CommandDefinition($"""
                DELETE s FROM rt.RuntimeFieldCacheState s
                WHERE s.CacheKey = @k AND s.TableId = @t AND s.Fid = @f AND s.Status <> @building AND ({statePredicate})
                """, keyed, cancellationToken: ct));
            if (gone == 0) { handled.Remove(key); continue; }   // started building, or no longer matches: leave it alone
            const string noLiveState = "NOT EXISTS (SELECT 1 FROM rt.RuntimeFieldCacheState x WHERE x.CacheKey = @k AND x.TableId = @t AND x.Fid = @f)";
            rows += await DeleteValuesAsync(connection, keyed, noLiveState, settings, ct);
            await connection.ExecuteAsync(new CommandDefinition($"""
                DELETE r FROM rt.RuntimeFieldCacheRead r WHERE r.CacheKey = @k AND r.TableId = @t AND r.Fid = @f AND {noLiveState};
                DELETE b FROM rt.RuntimeFieldBuildRange b WHERE b.CacheKey = @k AND b.TableId = @t AND b.Fid = @f AND {noLiveState};
                """, keyed, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct));
            fields++;
        }
        return new RuntimeCacheSweepRule(rule, fields, rows);
    }

    private static DynamicParameters Keyed(DynamicParameters shared, FieldKey key)
    {
        var p = new DynamicParameters();
        p.AddDynamicParams(shared);
        p.Add("k", key.CacheKey); p.Add("t", key.TableId); p.Add("f", key.Fid);
        return p;
    }

    private static async Task<long> CountValuesAsync(SqlConnection connection, DynamicParameters keyed, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT_BIG(*) FROM rt.RuntimeFieldValue WHERE CacheKey = @k AND TableId = @t AND Fid = @f", keyed, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct));

    /// <summary>Deletes a field's values in small batches while <paramref name="guard"/> holds (re-checked by every statement).</summary>
    private static async Task<long> DeleteValuesAsync(SqlConnection connection, DynamicParameters keyed, string guard, RuntimeCacheSweepSettings settings, CancellationToken ct)
    {
        var sql = $"DELETE TOP ({settings.BatchSize}) v FROM rt.RuntimeFieldValue v WHERE v.CacheKey = @k AND v.TableId = @t AND v.Fid = @f AND {guard}";
        long total = 0;
        while (true)
        {
            var n = await connection.ExecuteAsync(new CommandDefinition(sql, keyed, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct));
            if (n <= 0) return total;
            total += n;
            if (settings.PauseMs > 0) await Task.Delay(settings.PauseMs, ct);
        }
    }
}
