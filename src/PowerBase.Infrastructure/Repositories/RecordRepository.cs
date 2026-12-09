using System.Data;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.SqlClient;
using PowerBase.Application.Common.Diagnostics;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Validation;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.FieldSettings;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

public class RecordRepository : TenantRepositoryBase, IRecordRepository
{
    private readonly IMessagePublisher _messagePublisher;
    private readonly IEncryptionService _encryptionService;
    private readonly IControlConnectionFactory _controlConnectionFactory;
    /// <summary>Durable record of index changes, written in the record's own transaction (null where the repository is built by hand).</summary>
    private readonly ISearchOutbox? _outbox;
    /// <summary>Durable record of stored-column (c_{fid}) work, written in the same transaction as the data change. Null where the
    /// repository is built by hand; also writes nothing while the feature is off for the tenant.</summary>
    private readonly IComputeOutbox? _computeOutbox;
    private readonly IComputeQueuePublisher? _computePublisher;
    /// <summary>Which stored columns are Ready: a Ready unique formula is computed inside the save (design section 5).</summary>
    private readonly IMaterializedFieldState? _materialized;
    private static readonly StoredFormulaEvaluator UniqueFormulaEvaluator = new();

    /// <summary>
    /// The unique formula fields of the table whose stored column is Ready (built, with its UNIQUE index). Only same-record formulas get
    /// there (the rules refuse others), so each is computed from the saved row alone. Empty when stored columns are off for the tenant.
    /// </summary>
    private async Task<IReadOnlyList<(AppField Field, FormulaPlan Plan)>> UniqueFormulasAsync(IReadOnlyList<AppField> fields, CancellationToken ct)
    {
        if (_materialized is null) return [];
        var candidates = fields.Where(f => f.IsUnique && f.Fid.HasValue && PhysicalNaming.IsMaterializableTypeCode(f.TypeCode)
            && f.TypeCode is not ("Lookup" or "Summary")).ToList();
        if (candidates.Count == 0) return [];
        var ready = await _materialized.ReadyFieldIdsAsync(ct);
        var plans = new List<(AppField, FormulaPlan)>();
        foreach (var f in candidates.Where(c => ready.Contains(c.Id)))
        {
            if (FormulaAnalysis.Analyze(f, fields) is not { HasErrors: false, UsesDynamicFieldReference: false, UsesVariables: false } info) continue;
            if (FormulaAnalysis.StoredSqlType(info.ResultType) is null) continue;
            var reads = info.Reads.Where(r => r != f.Fid).Select(r => (int)r).ToList();
            plans.Add((f, new FormulaPlan(f.AppTableId, f.Fid!.Value, f.Id, info.Expression, info.ResultType, reads, [], IsUnique: true)));
        }
        return plans;
    }

    /// <summary>
    /// Computes the Ready unique formulas for the rows <paramref name="predicate"/> selects and writes them to c_{fid} in the save's own
    /// transaction. The filtered UNIQUE index is the final authority: two users saving the same value at the same moment — one save fails
    /// with a validation message, and nothing of it is kept.
    /// </summary>
    private async Task ApplyUniqueFormulasAsync(AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<(AppField Field, FormulaPlan Plan)> plans,
        string predicate, object predicateArgs, IDbTransaction transaction, CancellationToken ct)
    {
        if (plans.Count == 0) return;
        var connection = transaction.Connection!;
        // READPAST: the rows asked for were written by THIS transaction a moment ago, so a row another save has locked cannot be one of
        // them. Without it, two saves at once (each holding a new row) scan past each other's uncommitted row and deadlock (SQL 1205)
        // on a server where READ_COMMITTED_SNAPSHOT is off; the loser must get the "must be unique" message, not a deadlock error.
        // The stored values as they are before this save: a value the save leaves unchanged is not checked again (a unique formula kept for
        // new entries only may still hold an older repeat, and editing another field of that record must still save).
        var storedColumns = string.Concat(plans.Select(p => ", " + PhysicalNaming.MaterializedColumnName(p.Plan.Fid)));
        var stored = (await connection.QueryAsync(new CommandDefinition(
                $"SELECT Id, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{BuildFieldColumnList(fields)}{storedColumns} FROM {PhysicalNaming.FullTableName(table.Id)} WITH (READPAST) WHERE {predicate}",
                predicateArgs, transaction, cancellationToken: ct)))
            .Select(r => (IDictionary<string, object?>)((IDictionary<string, object?>)r).ToDictionary(kv => kv.Key, kv => kv.Value is DBNull ? null : kv.Value))
            .ToList();
        if (stored.Count == 0) return;
        // In an encrypted app the row holds ciphertext: the formula is worked out from the plain values (decision Q6), and kept plain in c_.
        var enc = await GetEncryptionContextAsync(connection, table.AppId, transaction, ct);
        await enc.DecryptRowsAsync(stored, fields, ct);
        // A Reference whose parent has a custom key is seen as that key (ParentKeyValues), as the report shows it. Applied once for all the
        // plans: a second pass would read a numeric key as a parent Id.
        var parentKeys = new List<PowerBase.Application.Compute.ParentKeyRead>();
        foreach (var (_, plan) in plans)
            parentKeys.AddRange(await Compute.ParentKeyValues.ResolveAsync(connection, transaction, fields, plan.PhysicalReads, ct));
        await Compute.ParentKeyValues.ApplyAsync(connection, transaction, parentKeys.DistinctBy(k => k.ReferenceColumn).ToList(), stored,
            DecryptParentKeys(connection, transaction), ct);
        var rows = stored.Select(r => (IReadOnlyDictionary<string, object?>)(Dictionary<string, object?>)r).ToList();
        var rowIds = JsonSerializer.Serialize(rows.Select(r => Convert.ToInt64(r["Id"], System.Globalization.CultureInfo.InvariantCulture)));

        foreach (var (field, plan) in plans)
        {
            var values = UniqueFormulaEvaluator.Evaluate(plan, fields, rows, enc.TimeZone);
            var column = PhysicalNaming.MaterializedColumnName(plan.Fid);
            var label = string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label;
            await EnsureUniqueFormulaValuesFreeAsync(table, column, plan, values, rows, rowIds, label, transaction, ct);
            foreach (var chunk in values.Chunk(900))
            {
                var parameters = new DynamicParameters();
                var tuples = new List<string>(chunk.Length);
                for (var i = 0; i < chunk.Length; i++)
                {
                    tuples.Add($"(@i{i}, @v{i})");
                    parameters.Add($"i{i}", chunk[i].Id);
                    parameters.Add($"v{i}", StoredFormulaEvaluator.Normalize(StoredFormulaEvaluator.ToStored(chunk[i].Value, plan.ResultType)));
                }
                var sql = $"""
                    UPDATE x SET x.{column} = v.v
                    FROM {PhysicalNaming.FullTableName(table.Id)} x
                    JOIN (VALUES {string.Join(", ", tuples)}) v (Id, v) ON v.Id = x.Id
                    """;
                try
                {
                    await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
                }
                catch (SqlException ex) when (ex.Number is 2601 or 2627)
                {
                    throw UniqueFormulaConflict(label);
                }
            }
        }
    }

    /// <summary>Decrypts a parent key column with the parent app's key (a no-op when that app or field is not encrypted).</summary>
    private Compute.ParentKeyValues.DecryptKeys DecryptParentKeys(System.Data.IDbConnection connection, IDbTransaction? transaction) =>
        async (read, parentRows, c) =>
        {
            var parentEnc = await GetEncryptionContextAsync(connection, read.DecryptAppId!.Value, transaction, c);
            await parentEnc.DecryptRowsAsync(parentRows, [read.KeyField], c);
        };

    private static ConflictException UniqueFormulaConflict(string label, long? duplicateRecordId = null) =>
        new(duplicateRecordId is long id
            ? $"'{label}' must be unique — Record ID# {id} already has the same value."
            : $"'{label}' must be unique — another record already has the same value.");

    /// <summary>
    /// Refuses a unique formula value this save gives that another record already has, or that two rows of this save share. The filtered
    /// UNIQUE index (when the column has it) is still the final authority for two saves at the same moment; this check is what enforces
    /// uniqueness for a formula kept unique for new entries only (older repeats, so no index). A row whose value does not change is skipped.
    /// </summary>
    private static async Task EnsureUniqueFormulaValuesFreeAsync(AppTable table, string column, FormulaPlan plan,
        IReadOnlyList<(long Id, object? Value)> values, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, string rowIds, string label,
        IDbTransaction transaction, CancellationToken ct)
    {
        var before = rows.ToDictionary(r => Convert.ToInt64(r["Id"], System.Globalization.CultureInfo.InvariantCulture),
            r => StoredFormulaEvaluator.Normalize(r.TryGetValue(column, out var v) ? v : null));
        var changed = new List<object>();
        var inThisSave = new HashSet<object>(PowerBase.Application.Fields.Common.UniqueFormulaGuard.UniqueValueComparer.Instance);
        foreach (var (id, raw) in values)
        {
            if (StoredFormulaEvaluator.Normalize(StoredFormulaEvaluator.ToStored(raw, plan.ResultType)) is not { } value) continue;
            if (!inThisSave.Add(value)) throw UniqueFormulaConflict(label);
            var old = before.GetValueOrDefault(id);
            if (old is null || !PowerBase.Application.Fields.Common.UniqueFormulaGuard.UniqueValueComparer.Instance.Equals(old, value))
                changed.Add(value);
        }

        foreach (var chunk in changed.Chunk(900))
        {
            // READPAST, as for the rows above: a row another save holds locked is skipped instead of waited on (no deadlock); the index
            // settles that race where it exists.
            var taken = await transaction.Connection!.ExecuteScalarAsync<long?>(new CommandDefinition($"""
                SELECT MIN(Id) FROM {PhysicalNaming.FullTableName(table.Id)} WITH (READPAST)
                WHERE IsDeleted = 0 AND {column} IN @chunk
                  AND Id NOT IN (SELECT k FROM OPENJSON(@rowIds) WITH (k BIGINT '$'))
                """, new { chunk, rowIds }, transaction, cancellationToken: ct));
            if (taken is not null) throw UniqueFormulaConflict(label, taken);
        }
    }

    /// <summary>A save that has no transaction but must compute a unique formula runs in one of its own, so the value and the record are saved
    /// together or not at all. The index message is sent after the commit, as before.</summary>
    private async Task<T> InOwnTransactionAsync<T>(Func<IDbTransaction, Action<PowerBase.Application.Common.Models.SearchIndexMessage>, Task<T>> save,
        Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated, CancellationToken ct)
    {
        var messages = new List<PowerBase.Application.Common.Models.SearchIndexMessage>();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        var result = await save(tx, onIndexMessageCreated ?? messages.Add);
        await tx.CommitAsync(ct);
        foreach (var message in messages) Send(() => _messagePublisher.PublishAsync(message, default));
        return result;
    }
    /// <summary>Resolves the projectors lazily (they depend on this repository, so they can't be constructor-injected).</summary>
    private readonly IServiceProvider? _services;

    public RecordRepository(
        ITenantConnectionFactory connectionFactory, 
        IQueryContext queryContext,
        IMessagePublisher messagePublisher,
        IEncryptionService encryptionService,
        IControlConnectionFactory controlConnectionFactory,
        IServiceProvider? services = null,
        ISearchOutbox? outbox = null,
        IComputeOutbox? computeOutbox = null,
        IComputeQueuePublisher? computePublisher = null,
        IMaterializedFieldState? materialized = null,
        Services.HeavyReadGovernor? heavyReads = null)
        : base(connectionFactory, queryContext)
    {
        _heavyReads = heavyReads;
        _outbox = outbox;
        _computeOutbox = computeOutbox;
        _computePublisher = computePublisher;
        _materialized = materialized;
        _services = services;
        _messagePublisher = messagePublisher;
        _encryptionService = encryptionService;
        _controlConnectionFactory = controlConnectionFactory;
    }

    private readonly Services.HeavyReadGovernor? _heavyReads;

    /// <summary>A slot for one heavy read batch of this tenant's database (doc 21): a limited number at once per instance, and a short wait
    /// first under high Azure SQL load. No governor (tests, the pipeline projector): no limit.</summary>
    private Task<IDisposable?> HeavyReadSlotAsync(CancellationToken ct) =>
        _heavyReads is null
            ? Task.FromResult<IDisposable?>(null)
            : EnterAsync(ct);

    private async Task<IDisposable?> EnterAsync(CancellationToken ct = default) =>
        await _heavyReads!.EnterAsync(QueryContext.TenantId, async c =>
        {
            await using var probe = await ConnectionFactory.CreateAsync(c);
            var row = await probe.QueryFirstOrDefaultAsync<(double? Cpu, double? Io, double? Log)>(new CommandDefinition(
                "SELECT TOP (1) CAST(avg_cpu_percent AS FLOAT), CAST(avg_data_io_percent AS FLOAT), CAST(avg_log_write_percent AS FLOAT) FROM sys.dm_db_resource_stats ORDER BY end_time DESC",
                cancellationToken: c));
            return new[] { row.Cpu, row.Io, row.Log }.Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty(0).Max();
        }, ct);

    private Task<Services.FieldEncryptionContext> GetEncryptionContextAsync(
        System.Data.IDbConnection connection, long appId, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default)
        => Services.FieldEncryptionContext.ResolveAsync(connection, appId, QueryContext.TenantId, _encryptionService, transaction, ct);

    // ---- reading records for the search index
    // One reader for every path that indexes from the database (payload-less messages, the stale-message check, a table
    // reindex, a field backfill), so they all produce the same values.

    // TypeCode is not a column of meta.AppField (the type is a join to core.FieldType). The previous query selected it directly and
    // would have failed on every call.
    private const string IndexFieldsSql = """
        SELECT af.Id, af.AppTableId, af.Name, ft.Code AS TypeCode, af.PhysicalColumnName, af.Fid, af.IsSystem, af.IsSearchable, af.IsFilterable, af.IsEncrypted, af.Settings
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId AND af.IsDeleted = 0 AND af.Fid IS NOT NULL
        """;

    private static bool IsIndexedField(AppField f) =>
        (f.IsSearchable || f.IsFilterable)
        && PowerBase.Application.Search.SearchSlotResolver.IsIndexableType(f.TypeCode)
        && !PhysicalNaming.IsComputedTypeCode(f.TypeCode);

    private static string IndexColumn(AppField f) =>
        f.IsSystem && !string.IsNullOrWhiteSpace(f.PhysicalColumnName) ? f.PhysicalColumnName! : PhysicalNaming.ColumnName(f.Fid!.Value);

    private async Task<(long AppId, List<AppField> Fields)?> LoadIndexTableAsync(System.Data.IDbConnection connection, long tableId)
    {
        var appId = await connection.QueryFirstOrDefaultAsync<long?>("SELECT AppId FROM meta.AppTable WHERE Id = @tableId AND IsDeleted = 0", new { tableId });
        if (appId == null) return null;
        var all = (await connection.QueryAsync<AppField>(IndexFieldsSql, new { tableId })).ToList();
        // Decision Q7: a Ready stored Lookup / Summary / Formula is indexed from its c_ column (as a stand-in of its value type), so global
        // search finds records by those values too. Nothing changes while stored columns are off for the tenant.
        var ready = _materialized is null ? new HashSet<long>() : await _materialized.ReadyFieldIdsAsync();
        var fields = MaterializedReadFields.Substitute(all, ready).Where(IsIndexedField).ToList();
        return (appId.Value, fields);
    }

    /// <summary>Reads <paramref name="fields"/> of the rows selected by <paramref name="tail"/> (a WHERE/ORDER clause on alias t). A range
    /// comes back as {start,end}. Encrypted values are decrypted; a value that cannot be decrypted is left out, never indexed as ciphertext.</summary>
    private async Task<List<(long Id, Guid PublicId, Dictionary<long, object?> Values)>> ReadIndexRowsAsync(
        System.Data.IDbConnection connection, long tableId, long appId, IReadOnlyList<AppField> fields, string tail, object parameters, CancellationToken ct,
        System.Data.IDbConnection? dataConnection = null)
    {
        // dataConnection (a replica) serves only the row query; the app's encryption metadata always comes from `connection` (the primary).
        var cols = new List<string>();
        foreach (var f in fields)
        {
            cols.Add($"t.{IndexColumn(f)}");
            if (PhysicalNaming.IsRangeTypeCode(f.TypeCode)) cols.Add($"t.{PhysicalNaming.EndColumnName(f.Fid!.Value)}");
        }
        // The row's id (to page after) comes back as RowId, so it never collides with Record ID#, which reads the same column.
        var sql = $"SELECT t.Id AS RowId, t.PublicId{(cols.Count > 0 ? ", " + string.Join(", ", cols) : "")} FROM {PhysicalNaming.FullTableName(tableId)} t {tail}";
        var rows = (await (dataConnection ?? connection).QueryAsync<dynamic>(new CommandDefinition(sql, parameters, cancellationToken: ct))).ToList();

        var result = new List<(long, Guid, Dictionary<long, object?>)>(rows.Count);
        if (rows.Count == 0) return result;

        var enc = await GetEncryptionContextAsync(connection, appId, null, ct);
        foreach (var raw in rows)
        {
            var row = (IDictionary<string, object?>)raw;
            var values = new Dictionary<long, object?>();
            foreach (var f in fields)
            {
                if (!row.TryGetValue(IndexColumn(f), out var v)) continue;
                var fid = (long)f.Fid!.Value;
                if (PhysicalNaming.IsRangeTypeCode(f.TypeCode))
                {
                    row.TryGetValue(PhysicalNaming.EndColumnName(f.Fid!.Value), out var end);
                    values[fid] = new Dictionary<string, object?> { ["start"] = v, ["end"] = end };
                }
                else if (Services.FieldEncryptionContext.StoresCiphertext(f, enc.IsAppEncrypted) && v is string cipher)
                {
                    try { values[fid] = await enc.DecryptValueAsync(cipher, ct); }
                    catch { /* not decryptable: leave the field out rather than index ciphertext */ }
                }
                else
                {
                    values[fid] = v;
                }
            }
            result.Add((Convert.ToInt64(row["RowId"]), (Guid)row["PublicId"]!, values));
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<long, object?>> GetSearchableFieldsAsync(long tableId, Guid recordPublicId, CancellationToken ct = default)
    {
        var batch = await GetSearchableFieldsBatchAsync(tableId, [recordPublicId], ct);
        return batch.TryGetValue(recordPublicId, out var values) ? values : new Dictionary<long, object?>();
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<long, object?>>> GetSearchableFieldsBatchAsync(
        long tableId, IReadOnlyList<Guid> recordPublicIds, CancellationToken ct = default)
    {
        var result = new Dictionary<Guid, IReadOnlyDictionary<long, object?>>();
        if (recordPublicIds.Count == 0) return result;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var table = await LoadIndexTableAsync(connection, tableId);
        if (table == null) return result;

        foreach (var chunk in recordPublicIds.Distinct().Chunk(1000))
            foreach (var (_, publicId, values) in await ReadIndexRowsAsync(connection, tableId, table.Value.AppId, table.Value.Fields,
                         "WHERE t.IsDeleted = 0 AND t.PublicId IN @ids", new { ids = chunk }, ct))
                result[publicId] = values;
        return result;
    }

    public async Task<IReadOnlyDictionary<Guid, long>> GetRowVersionsAsync(long tableId, IReadOnlyList<Guid> recordPublicIds, CancellationToken ct = default)
    {
        var result = new Dictionary<Guid, long>();
        if (recordPublicIds.Count == 0) return result;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        if (await connection.QueryFirstOrDefaultAsync<long?>(new CommandDefinition(
                "SELECT Id FROM meta.AppTable WHERE Id = @tableId AND IsDeleted = 0", new { tableId }, cancellationToken: ct)) == null)
            return result;

        foreach (var chunk in recordPublicIds.Distinct().Chunk(1000))
        {
            var sql = $"SELECT PublicId, CAST(RowVersion AS BIGINT) AS Version FROM {PhysicalNaming.FullTableName(tableId)} WHERE PublicId IN @ids";
            foreach (var (publicId, version) in await connection.QueryAsync<(Guid, long)>(new CommandDefinition(sql, new { ids = chunk }, cancellationToken: ct)))
                result[publicId] = version;
        }
        return result;
    }

    public async Task<(IReadOnlyList<PowerBase.Application.Common.Interfaces.SearchIndexDocument> Documents, long LastId)> GetTableIndexPageAsync(
        long tenantId, long tableId, long afterId, int pageSize, CancellationToken ct = default, int skip = 0)
    {
        if (tenantId > 0) QueryContext.SetTenantId(tenantId);
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var table = await LoadIndexTableAsync(connection, tableId);
        if (table == null) return ([], afterId);

        const string pageTail = "WHERE t.IsDeleted = 0 AND t.Id > @afterId ORDER BY t.Id OFFSET @skip ROWS FETCH NEXT @pageSize ROWS ONLY";
        var pageParameters = new { afterId, skip = Math.Max(0, skip), pageSize };
        // Metadata (the table and its fields, the encryption key) is read from the primary above; only the page of rows may come from
        // the read replica, and only inside a ReadReplicaScope (the search re-index jobs). Not for live single-record index events.
        var rows = ReplicaIntentOfScope() is null
            ? await ReadIndexRowsAsync(connection, tableId, table.Value.AppId, table.Value.Fields, pageTail, pageParameters, ct)
            : await ReadDataAsync(replica => ReadIndexRowsAsync(connection, tableId, table.Value.AppId, table.Value.Fields, pageTail, pageParameters, ct, replica), ct);
        var docs = rows.Select(r => new PowerBase.Application.Common.Interfaces.SearchIndexDocument(tenantId, table.Value.AppId, tableId, r.PublicId, r.Values)).ToList();
        return (docs, rows.Count > 0 ? rows[^1].Id : afterId);
    }

    public async Task<IReadOnlyDictionary<long, object?>> GetSearchableFieldsAsync(Guid recordPublicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var tablesSql = "SELECT Id FROM meta.AppTable WHERE IsDeleted = 0";
        var tableIds = (await connection.QueryAsync<long>(tablesSql)).ToList();

        foreach (var tableId in tableIds)
        {
            var res = await GetSearchableFieldsAsync(tableId, recordPublicId, ct);
            if (res.Count > 0) return res;
        }

        return new Dictionary<long, object?>();
    }

    /// <summary>The replica intent of the surrounding <see cref="Application.Common.ReadReplicaScope"/>; null = no scope, read the primary.</summary>
    private static ReadReplicaIntent? ReplicaIntentOfScope() =>
        Application.Common.ReadReplicaScope.Current is { } lane
            ? (lane == Application.Common.ReadReplicaLane.Background ? ReadReplicaIntent.Background : ReadReplicaIntent.Interactive)
            : null;

    /// <summary>
    /// Runs a heavy DATA read. Inside a <see cref="Application.Common.ReadReplicaScope"/> it may be served by the tenant's read replica
    /// (only when ReadReplica is switched on and fresh enough; a replica that does not know a column yet is retried on the primary).
    /// Outside a scope it is the plain primary connection, exactly as before. Never use it for anything that must be current
    /// (saves, metadata, permission or unique checks).
    /// </summary>
    private async Task<T> ReadDataAsync<T>(Func<SqlConnection, Task<T>> read, CancellationToken ct)
    {
        if (ReplicaIntentOfScope() is not { } intent)
        {
            await using var primary = await ConnectionFactory.CreateAsync(ct);
            return await read(primary);
        }
        return await ReadReplicaFallback.RunAsync(ConnectionFactory, intent, read, ct);
    }

    /// <summary>First row offset from which <see cref="ListAsync"/> reads a page's Ids first (a page that deep walks tens of thousands of rows).</summary>
    internal const int IdsFirstMinOffset = 10_000;
    /// <summary>The second read lists the Ids as parameters; keep well under SQL Server's 2,100.</summary>
    internal const int IdsFirstMaxPageSize = 1_000;

    internal static bool UseIdsFirstPaging(int offset, int pageSize) =>
        offset >= IdsFirstMinOffset && pageSize is > 0 and <= IdsFirstMaxPageSize;

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListAsync(
        AppTable table, IReadOnlyList<AppField> fields, int page, int pageSize,
        FilterGroup? filterTree = null,
        IReadOnlyList<SortSpec>? sortFields = null,
        long? restrictToCreatedBy = null,
        CancellationToken ct = default,
        IReadOnlySet<long>? sqlLookupFids = null)
    {
        var fieldCols = BuildFieldColumnList(fields);
        var parameters = new DynamicParameters();
        parameters.Add("offset", (page - 1) * pageSize);
        parameters.Add("pageSize", pageSize);

        var fieldLookup = BuildFieldLookup(fields);
        var filterWhere = BuildReportFilterWhere(filterTree, parameters, fieldLookup, sqlLookupFids) + BuildOwnerWhere(restrictToCreatedBy, parameters);
        var orderBy = BuildReportOrderBy(sortFields, fieldLookup, sqlLookupFids);

        var fromAlias = ReportFromAlias(sqlLookupFids);
        var tableName = PhysicalNaming.FullTableName(table.Id);
        var sql = $"""
            SELECT Id, PublicId, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{fieldCols}
            FROM {tableName}{fromAlias}
            WHERE IsDeleted = 0{filterWhere}
            ORDER BY {orderBy}
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
            """;

        // Deep pages (offset in the tens of thousands): SQL still walks every skipped row, and with the wide select list each one is a
        // lookup into the table. Pick the page's Ids from the narrow sort / filter index first, then read the wide rows for just those Ids.
        var idsFirst = UseIdsFirstPaging((page - 1) * pageSize, pageSize);
        var idsSql = idsFirst
            ? $"""
                SELECT Id
                FROM {tableName}{fromAlias}
                WHERE IsDeleted = 0{filterWhere}
                ORDER BY {orderBy}
                OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
                """
            : null;
        var rowsByIdsSql = idsFirst
            ? $"""
                SELECT Id, PublicId, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{fieldCols}
                FROM {tableName}
                WHERE IsDeleted = 0 AND Id IN @ids
                """
            : null;

        async Task<IEnumerable<dynamic>> ReadPageAsync(SqlConnection c)
        {
            if (idsSql is null) return await c.QueryAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));
            var ids = (await c.QueryAsync<long>(new CommandDefinition(idsSql, parameters, cancellationToken: ct))).ToList();
            if (ids.Count == 0) return [];
            var wide = await c.QueryAsync(new CommandDefinition(rowsByIdsSql!, new { ids }, cancellationToken: ct));
            var position = new Dictionary<long, int>(ids.Count);
            for (var i = 0; i < ids.Count; i++) position[ids[i]] = i;
            // The second read has no ORDER BY: put the rows back in the order the first one chose.
            return wide.OrderBy(r => position[(long)((IDictionary<string, object?>)r)["Id"]!]).ToList();
        }

        // The primary connection also serves the app's encryption metadata below; the rows themselves may come from the replica
        // when a ReadReplicaScope is open (exports, report totals).
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = ReplicaIntentOfScope() is null
            ? await ReadPageAsync(connection)
            : await ReadDataAsync<IEnumerable<dynamic>>(ReadPageAsync, ct);

        // Use mutable Dictionary so DecryptRowsAsync can mutate values in-place
        var mutableRows = rows.Select(r => (IDictionary<string, object?>)ToDictionary(r)).ToList();

        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        await enc.DecryptRowsAsync(mutableRows, fields, ct);

        return mutableRows.Cast<IReadOnlyDictionary<string, object?>>().ToList();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListByPublicIdsAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<Guid> publicIds, CancellationToken ct = default)
        => ListColumnsByPublicIdsAsync(table, fields, publicIds, includeRecordId: true, includeAuditColumns: true, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListColumnsByPublicIdsAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<Guid> publicIds,
        bool includeRecordId = true, bool includeAuditColumns = true, CancellationToken ct = default)
    {
        if (publicIds.Count == 0) return [];

        var fieldCols = BuildFieldColumnList(fields);
        var idCol = includeRecordId ? "Id, " : string.Empty;
        var auditCols = includeAuditColumns ? ", CreatedOn, CreatedBy, ModifiedOn, ModifiedBy" : string.Empty;
        var parameters = new DynamicParameters();
        string publicIdWhere;
        if (publicIds.Count > SqlInList.MaxParameters)
        {
            parameters.Add("publicIds", JsonSerializer.Serialize(publicIds));
            publicIdWhere = "PublicId IN (SELECT CAST([value] AS UNIQUEIDENTIFIER) FROM OPENJSON(@publicIds))";
        }
        else
        {
            parameters.Add("publicIds", publicIds);
            publicIdWhere = "PublicId IN @publicIds";
        }

        var sql = $"""
            SELECT {idCol}PublicId{auditCols}{fieldCols}
            FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE IsDeleted = 0 AND {publicIdWhere}
            """;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = (await connection.QueryAsync(new CommandDefinition(sql, parameters, cancellationToken: ct))).ToList();

        var mutableRows = rows.Select(r => (IDictionary<string, object?>)ToDictionary(r)).ToList();

        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        await enc.DecryptRowsAsync(mutableRows, fields, ct);

        // Preserve the exact order of the requested publicIds (as returned by Azure AI Search)
        var rowMap = mutableRows.Where(r => r.ContainsKey("PublicId") && r["PublicId"] is Guid).ToDictionary(r => (Guid)r["PublicId"]!);
        var orderedRows = new List<IReadOnlyDictionary<string, object?>>(publicIds.Count);
        foreach (var pid in publicIds)
        {
            if (rowMap.TryGetValue(pid, out var row))
                orderedRows.Add((IReadOnlyDictionary<string, object?>)row);
        }

        return orderedRows;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListAllMatchingAsync(
        AppTable table, IReadOnlyList<AppField> fields,
        FilterGroup? filterTree = null,
        IReadOnlyList<SortSpec>? sortFields = null,
        long? restrictToCreatedBy = null,
        CancellationToken ct = default,
        IReadOnlySet<long>? sqlLookupFids = null)
    {
        var parameters = new DynamicParameters();
        var fieldLookup = BuildFieldLookup(fields);
        var filterWhere = BuildReportFilterWhere(filterTree, parameters, fieldLookup, sqlLookupFids) + BuildOwnerWhere(restrictToCreatedBy, parameters);
        // Same ORDER BY rules as ListAsync: computed fields have no column and are skipped; Id when nothing sortable remains.
        var orderBy = BuildReportOrderBy(sortFields, fieldLookup, sqlLookupFids);

        // Guardrail: an in-memory pass on a massive table must not pull millions of rows. TOP ReadRows is one more than the budget
        // (InMemoryReadLimit.Rows), so the caller can tell a complete read from a cut one and never passes a cut one off as complete:
        // a report flags it, every other caller refuses (InMemoryReadLimit.EnsureComplete).
        var sql = $"""
            SELECT TOP {Application.Records.InMemoryReadLimit.ReadRows} Id, PublicId, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{BuildFieldColumnList(fields)}
            FROM {PhysicalNaming.FullTableName(table.Id)}{ReportFromAlias(sqlLookupFids)}
            WHERE IsDeleted = 0{filterWhere}
            ORDER BY {orderBy}
            """;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        // commandTimeout 0 = no timeout: a report over every record can legitimately take longer than
        // SqlClient's 30 s default. The request's cancellation token still aborts it.
        using var heavySlot = await HeavyReadSlotAsync(ct);
        var allCommand = new CommandDefinition(sql, parameters, commandTimeout: 0, cancellationToken: ct);
        var rows = ReplicaIntentOfScope() is null
            ? await connection.QueryAsync(allCommand)
            : await ReadDataAsync<IEnumerable<dynamic>>(c => c.QueryAsync(allCommand), ct);
        var mutableRows = rows.Select(r => (IDictionary<string, object?>)ToDictionary(r)).ToList();

        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        await enc.DecryptRowsAsync(mutableRows, fields, ct);

        return mutableRows.Cast<IReadOnlyDictionary<string, object?>>().ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListBatchAfterIdAsync(
        AppTable table, IReadOnlyList<AppField> fields, long afterId, int batchSize,
        FilterGroup? filterTree = null,
        long? restrictToCreatedBy = null,
        CancellationToken ct = default,
        IReadOnlySet<long>? sqlLookupFids = null,
        long? upToId = null)
    {
        var parameters = new DynamicParameters();
        parameters.Add("afterId", afterId);
        parameters.Add("batchSize", batchSize);
        var fieldLookup = BuildFieldLookup(fields);
        // With sqlLookupFids the report's filter builder (conditions on those Lookups read the parent column through the alias);
        // without, exactly the SQL this method always ran.
        var filterWhere = (sqlLookupFids is { Count: > 0 }
                ? BuildReportFilterWhere(filterTree, parameters, fieldLookup, sqlLookupFids)
                : BuildFilterTreeWhere(filterTree, parameters, fieldLookup))
            + BuildOwnerWhere(restrictToCreatedBy, parameters);

        // An id range for a worker that reads only its own slice of the table (a number, never user text).
        var rangeWhere = "";
        if (upToId is { } upTo)
        {
            parameters.Add("upToId", upTo);
            rangeWhere = " AND Id <= @upToId";
        }

        // Keyset paging (Id > @afterId) rather than OFFSET: every batch costs the same however deep into
        // the table it is, so a summary over millions of records doesn't slow down as it goes.
        var sql = $"""
            SELECT TOP (@batchSize) Id, PublicId, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{BuildFieldColumnList(fields)}
            FROM {PhysicalNaming.FullTableName(table.Id)}{ReportFromAlias(sqlLookupFids)}
            WHERE IsDeleted = 0 AND Id > @afterId{rangeWhere}{filterWhere}
            ORDER BY Id
            """;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        using var heavySlot = await StageProfile.TimeAsync("repo.1 heavy-read gate wait", () => HeavyReadSlotAsync(ct));
        var batchCommand = new CommandDefinition(sql, parameters, commandTimeout: 0, cancellationToken: ct);
        var rows = await StageProfile.TimeAsync<IEnumerable<dynamic>>("repo.2 batch SQL query + fetch", async () =>
            ReplicaIntentOfScope() is null
                ? await connection.QueryAsync(batchCommand)
                : await ReadDataAsync<IEnumerable<dynamic>>(c => c.QueryAsync(batchCommand), ct));
        var mutableRows = StageProfile.Time("repo.3 rows to dictionaries", () => rows.Select(r => (IDictionary<string, object?>)ToDictionary(r)).ToList());

        var enc = await StageProfile.TimeAsync("repo.4 encryption context (SQL: meta.App)", () => GetEncryptionContextAsync(connection, table.AppId, null, ct));
        using (StageProfile.Begin("repo.5 decrypt rows"))
            await enc.DecryptRowsAsync(mutableRows, fields, ct);

        return mutableRows.Cast<IReadOnlyDictionary<string, object?>>().ToList();
    }

    public async Task<(long Min, long Max)?> GetIdBoundsAsync(AppTable table, CancellationToken ct = default)
    {
        // MIN/MAX of the clustered key: one seek at each end of the index, however many rows the table holds.
        var sql = $"SELECT MIN(Id) AS MinId, MAX(Id) AS MaxId FROM {PhysicalNaming.FullTableName(table.Id)}";
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var row = await connection.QuerySingleAsync<(long? MinId, long? MaxId)>(new CommandDefinition(sql, cancellationToken: ct));
        return row.MinId is { } min && row.MaxId is { } max ? (min, max) : null;
    }

    public async Task<IReadOnlyList<(long Id, Guid PublicId)>> ListIdsAfterIdAsync(
        AppTable table, IReadOnlyList<AppField> fields, long afterId, int batchSize,
        FilterGroup? filterTree = null,
        long? restrictToCreatedBy = null,
        CancellationToken ct = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("afterId", afterId);
        parameters.Add("batchSize", batchSize);
        var fieldLookup = BuildFieldLookup(fields);
        var filterWhere = BuildFilterTreeWhere(filterTree, parameters, fieldLookup) + BuildOwnerWhere(restrictToCreatedBy, parameters);

        var sql = $"""
            SELECT TOP (@batchSize) Id, PublicId
            FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE IsDeleted = 0 AND Id > @afterId{filterWhere}
            ORDER BY Id
            """;

        using var heavySlot = await HeavyReadSlotAsync(ct);
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<(long Id, Guid PublicId)>(
            new CommandDefinition(sql, parameters, commandTimeout: 0, cancellationToken: ct));
        return rows.AsList();
    }

    /// <summary>The count query: <c>COUNT(*)</c> over every match, or, with a cap, over at most <c>@cap + 1</c> matches (the extra row
    /// tells "exactly the cap" from "more"), so a table of millions never reads more than cap + 1 index entries for a page's total.</summary>
    internal static string BuildCountSql(string tableName, string fromAlias, string filterWhere, bool capped) => capped
        ? $"SELECT COUNT(*) FROM (SELECT TOP (@cap + 1) 1 AS x FROM {tableName}{fromAlias} WHERE IsDeleted = 0{filterWhere}) counted"
        : $"SELECT COUNT(*) FROM {tableName}{fromAlias} WHERE IsDeleted = 0{filterWhere}";

    /// <inheritdoc />
    public async Task<int> CountAsync(AppTable table, IReadOnlyList<AppField> fields, FilterGroup? filterTree = null, long? restrictToCreatedBy = null, CancellationToken ct = default,
        IReadOnlySet<long>? sqlLookupFids = null, int? cap = null)
    {
        // No cap (the default) is today's exact count, byte for byte. A cap of zero or less means no cap too.
        var limit = cap is > 0 ? Math.Min(cap.Value, int.MaxValue - 1) : (int?)null;
        var parameters = new DynamicParameters();
        var fieldLookup = BuildFieldLookup(fields);
        var filterWhere = BuildReportFilterWhere(filterTree, parameters, fieldLookup, sqlLookupFids) + BuildOwnerWhere(restrictToCreatedBy, parameters);

        if (string.IsNullOrWhiteSpace(filterWhere))
        {
            try
            {
                // Soft delete only sets IsDeleted = 1, so the heap/clustered row_count still includes deleted
                // rows. The PublicId index is filtered to IsDeleted = 0 (SchemaEngineService), so its row_count is
                // the live-row count; if the index doesn't exist this returns 0 and we fall through to COUNT(*).
                var fastSql = $@"
                    SELECT COALESCE(SUM(st.row_count), 0)
                    FROM sys.dm_db_partition_stats st
                    JOIN sys.indexes i ON i.object_id = st.object_id AND i.index_id = st.index_id
                    WHERE st.object_id = OBJECT_ID('{PhysicalNaming.FullTableName(table.Id)}')
                      AND i.name = 'UX_{PhysicalNaming.TableName(table.Id)}_PublicId'
                      AND i.has_filter = 1;";
                var fastCount = await ReadDataAsync(c => c.ExecuteScalarAsync<long>(new CommandDefinition(fastSql, cancellationToken: ct)), ct);
                if (fastCount > 0)
                {
                    return (int)Math.Min(fastCount, limit is { } l ? l + 1L : int.MaxValue);
                }
            }
            catch
            {
                // Fallback to exact count on any error
            }
        }

        var sql = BuildCountSql(PhysicalNaming.FullTableName(table.Id), ReportFromAlias(sqlLookupFids), filterWhere, limit.HasValue);
        if (limit.HasValue) parameters.Add("cap", limit.Value);
        return await ReadDataAsync(c => c.ExecuteScalarAsync<int>(new CommandDefinition(sql, parameters, commandTimeout: 0, cancellationToken: ct)), ct);
    }

    public async Task<IReadOnlyDictionary<long, Application.Records.ColumnTotal>> AggregateColumnsAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<AppField> columns,
        FilterGroup? filterTree = null, long? restrictToCreatedBy = null, CancellationToken ct = default,
        IReadOnlySet<long>? sqlLookupFids = null)
    {
        var result = new Dictionary<long, Application.Records.ColumnTotal>();
        var targets = columns.Where(c => c.Fid.HasValue).ToList();
        if (targets.Count == 0) return result;

        var parameters = new DynamicParameters();
        var fieldLookup = BuildFieldLookup(fields);
        var filterWhere = BuildReportFilterWhere(filterTree, parameters, fieldLookup, sqlLookupFids) + BuildOwnerWhere(restrictToCreatedBy, parameters);

        // SUM ignores NULLs, so it already equals "blank counts as 0"; COUNT(col) is the non-blank
        // count, and COUNT(*) the row count — together they let the caller pick either average.
        var selects = new List<string> { "COUNT_BIG(*) AS totalRows" };
        foreach (var f in targets)
        {
            var fid = (long)f.Fid!.Value;
            var col = ResolveColumnName(f, fid);
            selects.Add($"SUM(CAST({col} AS DECIMAL(38,4))) AS s{fid}");
            selects.Add($"COUNT_BIG({col}) AS n{fid}");
        }

        var sql = $"SELECT {string.Join(", ", selects)} FROM {PhysicalNaming.FullTableName(table.Id)}{ReportFromAlias(sqlLookupFids)} WHERE IsDeleted = 0{filterWhere}";
        var row = (IDictionary<string, object?>)(await ReadDataAsync<dynamic>(c => c.QuerySingleAsync<dynamic>(new CommandDefinition(sql, parameters, commandTimeout: 0, cancellationToken: ct)), ct));

        var rowCount = Convert.ToInt64(row["totalRows"] ?? 0L);
        foreach (var f in targets)
        {
            var fid = (long)f.Fid!.Value;
            result[fid] = new Application.Records.ColumnTotal
            {
                Sum = row[$"s{fid}"] is { } s ? Convert.ToDecimal(s) : 0m,
                NonBlankCount = Convert.ToInt64(row[$"n{fid}"] ?? 0L),
                RowCount = rowCount,
            };
        }
        return result;
    }

    public async Task<bool> ExistsAsync(AppTable table, long recordId, CancellationToken ct = default)
    {
        var sql = $"""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM {PhysicalNaming.FullTableName(table.Id)} WHERE Id = @recordId AND IsDeleted = 0
            ) THEN 1 ELSE 0 END AS BIT)
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(sql, new { recordId }, cancellationToken: ct));
    }

    /// <inheritdoc />
    public async Task<bool> ExistsWithViewFilterAsync(
        AppTable table,
        IReadOnlyList<AppField> fields,
        Guid publicId,
        FilterGroup? viewFilter,
        long? restrictToCreatedBy = null,
        CancellationToken ct = default)
    {
        // Encrypted columns hold ciphertext, so a ViewFilter condition on one (e.g. "Assigned User is the
        // current user" in an encrypted app) can never match in SQL — the record would look hidden to
        // the very user the rule is meant to show it to. Judge such a filter in memory against the
        // decrypted row instead, the same way RunReport does for lists. Filters that touch no
        // encrypted field keep the SQL path below.
        bool appEncrypted;
        TimeZoneInfo appZone;
        await using (var encConnection = await ConnectionFactory.CreateAsync(ct))
        {
            var encContext = await GetEncryptionContextAsync(encConnection, table.AppId, null, ct);
            appEncrypted = encContext.IsAppEncrypted;
            appZone = encContext.TimeZone;
        }

        if (EncryptedRowFilter.TouchesEncrypted(viewFilter, fields, appEncrypted))
        {
            IReadOnlyDictionary<string, object?> row;
            try { row = await GetByPublicIdAsync(table, fields, publicId, ct: ct); }
            catch (NotFoundException) { return false; }

            if (restrictToCreatedBy.HasValue
                && !(row.TryGetValue("CreatedBy", out var createdBy) && createdBy is not null
                     && Convert.ToInt64(createdBy, System.Globalization.CultureInfo.InvariantCulture) == restrictToCreatedBy.Value))
                return false;

            // The SQL path skips a condition on a computed (Formula/Lookup/Summary) field — it has no column —
            // so drop those here too, otherwise they'd read as "no value" and wrongly reject the record.
            var inMemoryFilter = PruneComputedConditions(viewFilter, fields);
            return inMemoryFilter is null || EncryptedRowFilter.MatchingIds([row], fields, inMemoryFilter, zone: appZone).Count > 0;
        }

        var parameters = new DynamicParameters();
        parameters.Add("publicId", publicId);

        // Build the same WHERE fragments used by CountAsync/ListAsync so ViewFilter
        // conditions are always resolved identically (field Fid mapping, operators, etc.).
        // Both helpers return strings that start with " AND ..." (or empty string),
        // so they can be appended directly after "IsDeleted = 0".
        var fieldLookup = fields
            .Where(f => f.Fid.HasValue)
            .GroupBy(f => (long)f.Fid!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var filterWhere = BuildFilterTreeWhere(viewFilter, parameters, fieldLookup)
                        + BuildOwnerWhere(restrictToCreatedBy, parameters);

        var sql = $"""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1
                FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE PublicId = @publicId
                  AND IsDeleted = 0{filterWhere}
            ) THEN 1 ELSE 0 END AS BIT)
            """;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    /// <summary>The tree without conditions on computed fields (and without groups left empty by that);
    /// null when nothing remains. Mirrors BuildConditionClause, which emits no SQL for such a condition.</summary>
    private static FilterGroup? PruneComputedConditions(FilterGroup? group, IReadOnlyList<AppField> fields)
    {
        if (group is null) return null;
        var nodes = new List<FilterNode>();
        foreach (var node in group.Nodes)
        {
            if (node.Condition is { } c)
            {
                var field = fields.FirstOrDefault(f => f.Fid == c.FieldId);
                if (field is not null && PhysicalNaming.IsComputedTypeCode(field.TypeCode)) continue;
                nodes.Add(node);
            }
            else if (PruneComputedConditions(node.Group, fields) is { } sub)
            {
                nodes.Add(new FilterNode { Group = sub });
            }
        }
        return nodes.Count == 0 ? null : new FilterGroup { Logic = group.Logic, Nodes = nodes };
    }

    public async Task<IReadOnlyList<long>> GetIdsByPublicIdsAsync(AppTable table, IReadOnlyCollection<Guid> publicIds, CancellationToken ct = default)
    {
        if (publicIds.Count == 0) return [];
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        if (publicIds.Count > SqlInList.MaxParameters)
        {
            var jsonSql = $"SELECT Id FROM {PhysicalNaming.FullTableName(table.Id)} WHERE PublicId IN (SELECT CAST([value] AS UNIQUEIDENTIFIER) FROM OPENJSON(@publicIds)) AND IsDeleted = 0";
            var jsonIds = await connection.QueryAsync<long>(new CommandDefinition(jsonSql, new { publicIds = JsonSerializer.Serialize(publicIds) }, cancellationToken: ct));
            return jsonIds.AsList();
        }
        var sql = $"SELECT Id FROM {PhysicalNaming.FullTableName(table.Id)} WHERE PublicId IN @publicIds AND IsDeleted = 0";
        var ids = await connection.QueryAsync<long>(new CommandDefinition(sql, new { publicIds }, cancellationToken: ct));
        return ids.AsList();
    }

    public async Task<IReadOnlyDictionary<Guid, long>> GetIdsByPublicIdsMapAsync(AppTable table, IReadOnlyCollection<Guid> publicIds, CancellationToken ct = default)
    {
        if (publicIds.Count == 0) return new Dictionary<Guid, long>();
        var sql = $"SELECT PublicId, Id FROM {PhysicalNaming.FullTableName(table.Id)} WHERE PublicId IN @publicIds AND IsDeleted = 0";
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<(Guid PublicId, long Id)>(new CommandDefinition(sql, new { publicIds }, cancellationToken: ct));
        return rows.ToDictionary(r => r.PublicId, r => r.Id);
    }

    public async Task<IReadOnlyList<(long Id, DateTime ChangedOn)>> ListRecordsChangedSinceAsync(
        AppTable table, DateTime sinceUtc, long afterId, long maxRecordId, int take, CancellationToken ct = default)
    {
        var physicalTable = PhysicalNaming.FullTableName(table.Id);
        // Two seeks instead of one scan: records modified since (IX_t_X_ModifiedOn), and records created since — the rows above the
        // newest row created before it. CreatedOn is set by the database at insert, so it grows with Id: the backward scan for that row
        // stops after the recent rows.
        var sql = $"""
            DECLARE @createdAbove BIGINT = ISNULL((SELECT TOP (1) Id FROM {physicalTable} WHERE CreatedOn < @sinceUtc ORDER BY Id DESC), 0);
            SELECT TOP (@take) Id, ChangedOn FROM (
                SELECT Id, ISNULL(ModifiedOn, CreatedOn) AS ChangedOn FROM {physicalTable}
                WHERE IsDeleted = 0 AND ModifiedOn >= @sinceUtc AND Id > @afterId AND Id <= @maxRecordId
                UNION
                SELECT Id, ISNULL(ModifiedOn, CreatedOn) AS ChangedOn FROM {physicalTable}
                WHERE IsDeleted = 0 AND Id > @createdAbove AND Id > @afterId AND Id <= @maxRecordId
            ) changed
            ORDER BY Id;
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<(long Id, DateTime ChangedOn)>(new CommandDefinition(sql,
            new { sinceUtc, afterId, maxRecordId, take }, commandTimeout: 600, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<IReadOnlySet<long>> GetRecordIdsChangedSinceAsync(
        AppTable table, IReadOnlyCollection<long> recordIds, DateTime sinceUtc, CancellationToken ct = default)
    {
        var changed = new HashSet<long>();
        if (recordIds.Count == 0) return changed;
        var sql = $"""
            SELECT Id FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE Id IN @ids AND IsDeleted = 0 AND ISNULL(ModifiedOn, CreatedOn) >= @sinceUtc
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        foreach (var ids in recordIds.Chunk(2000))
            changed.UnionWith(await connection.QueryAsync<long>(new CommandDefinition(sql, new { ids, sinceUtc }, cancellationToken: ct)));
        return changed;
    }

    public async Task<int> CountReferencingAsync(AppTable childTable, int referenceFid, long parentRecordId, CancellationToken ct = default)
    {
        var col = PhysicalNaming.ColumnName(referenceFid);
        await using var connection = await ConnectionFactory.CreateAsync(ct);

        // An encrypted reference column holds ciphertext, so "= @parentRecordId" can never match: count the
        // children by decrypting the column instead (otherwise a parent with children looks deletable).
        var enc = await GetEncryptionContextAsync(connection, childTable.AppId, null, ct);
        var fieldEncrypted = await connection.ExecuteScalarAsync<bool?>(new CommandDefinition(
            "SELECT TOP 1 IsEncrypted FROM meta.AppField WHERE AppTableId = @tableId AND Fid = @fid",
            new { tableId = childTable.Id, fid = referenceFid }, cancellationToken: ct)) ?? false;
        if (enc.IsActive && (enc.IsAppEncrypted || fieldEncrypted))
        {
            var stored = await connection.QueryAsync<object>(new CommandDefinition(
                $"SELECT {col} FROM {PhysicalNaming.FullTableName(childTable.Id)} WHERE IsDeleted = 0 AND {col} IS NOT NULL",
                cancellationToken: ct));
            var count = 0;
            foreach (var raw in stored)
            {
                var text = await enc.DecryptValueAsync(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture) ?? "", ct);
                if (decimal.TryParse(text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var id) && id == parentRecordId)
                    count++;
            }
            return count;
        }

        var sql = $"SELECT COUNT(*) FROM {PhysicalNaming.FullTableName(childTable.Id)} WHERE IsDeleted = 0 AND {col} = @parentRecordId";
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(sql, new { parentRecordId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<ReferenceOption>> SearchForReferenceAsync(
        AppTable parentTable, IReadOnlyList<AppField> labelFields, string? search, int take,
        AppField? primaryLabelField = null, CancellationToken ct = default,
        IReadOnlyList<ReferenceFilterClause>? filters = null,
        IReadOnlyCollection<long>? onlyRowIds = null,
        FilterGroup? roleFilter = null,
        long? restrictToCreatedBy = null,
        int timeoutSeconds = 30,
        IReadOnlyList<AppField>? allParentFields = null,
        FilterGroup? extraFilter = null,
        IReadOnlyList<SortSpec>? orderBy = null,
        AppField? keyField = null,
        IReadOnlyList<AppField>? filterFields = null,
        int skip = 0,
        bool unsorted = false)
    {
        // 201: a page of up to 200 plus one row that tells the caller more follow.
        take = Math.Clamp(take, 1, 201);
        skip = Math.Max(0, skip);
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var enc = await GetEncryptionContextAsync(connection, parentTable.AppId, null, ct);

        var parameters = new DynamicParameters();
        var where = "IsDeleted = 0";
        var parentFieldLookup = BuildFieldLookup(allParentFields ?? labelFields);

        // A role rule on an encrypted field (e.g. Region contains East in an encrypted app) can't be a WHERE clause — the column holds
        // ciphertext, so it would match nothing and the picker would list no record at all. Judged in memory over the decrypted rows
        // instead, as a record read does; the matching Ids then narrow the SQL like any other id list.
        if (roleFilter is not null
            && await MatchingIdsWhenEncryptedAsync(parentTable, allParentFields ?? labelFields, roleFilter, restrictToCreatedBy, ct) is { } roleIds)
        {
            onlyRowIds = onlyRowIds is null ? roleIds : onlyRowIds.Intersect(roleIds).ToList();
            roleFilter = null;
            restrictToCreatedBy = null;
        }

        if (roleFilter is not null || extraFilter is not null || restrictToCreatedBy.HasValue)
        {
            // One tree, one builder call: two calls on the same parameter bag would reuse the same parameter names.
            var tree = roleFilter is not null && extraFilter is not null
                ? new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = roleFilter }, new FilterNode { Group = extraFilter }] }
                : roleFilter ?? extraFilter;
            // filterFields carry the stand-ins of Ready stored columns, so a rule on a stored Formula / Lookup / Summary runs here too.
            var filterLookup = filterFields is null ? parentFieldLookup : BuildFieldLookup(filterFields);
            var roleWhere = BuildFilterTreeWhere(tree, parameters, filterLookup) + BuildOwnerWhere(restrictToCreatedBy, parameters);
            where += roleWhere;
        }

        if (onlyRowIds is not null)
        {
            parameters.Add("onlyRowIds", System.Text.Json.JsonSerializer.Serialize(onlyRowIds));
            where += " AND p.Id IN (SELECT CAST([value] AS BIGINT) FROM OPENJSON(@onlyRowIds))";
        }
        if (filters is { Count: > 0 })
            where += $" AND {BuildReferenceFilterSql(filters, parameters, await MatchEncryptedTreesAsync(parentTable, filters, ct))}";

        // Computed label fields (Formula/Lookup/Summary) have no SQL column: they are selected as NULL
        // placeholders and filled in by the caller after projection (see GetParentOptionsQueryHandler).
        // They can't be searched or ordered by in SQL, so those fall to the first physical label
        // field, or the row Id when there is none.
        var physicalLabelFields = labelFields.Where(f => !IsComputedLabel(f)).ToList();
        var searchColExpr = physicalLabelFields.Count > 0 ? LabelColumnExpr(physicalLabelFields[0]) : "CAST(Id AS NVARCHAR(400))";
        // A label column that holds ciphertext can't be searched with LIKE (it never matched): such a search reads the rows in Id
        // batches, decrypts them and matches the plaintext — every row if needed, one batch in memory at a time.
        var searchesCiphertext = !string.IsNullOrWhiteSpace(search) && enc.IsActive
            && physicalLabelFields.Any(f => Services.FieldEncryptionContext.StoresCiphertext(f, enc.IsAppEncrypted));
        if (!string.IsNullOrWhiteSpace(search) && !searchesCiphertext)
        {
            parameters.Add("search", $"%{search}%");
            if (physicalLabelFields.Count > 0)
            {
                var searchConditions = physicalLabelFields.Select(f => $"{LabelColumnExpr(f)} LIKE @search");
                where += $" AND ({string.Join(" OR ", searchConditions)})";
            }
            else
            {
                where += $" AND {searchColExpr} LIKE @search";
            }
        }
        parameters.Add("take", take);
        parameters.Add("skip", skip);

        // Id is returned as text: the row Id by default, or (translated by the caller) the parent
        // table's Set-Key key-field value — either way, exactly what the reference column stores.
        // PublicId rides along from the same row purely so a picker-driven fetch (the Reference
        // dropdown's own "selection changed" moment) can hit GetById directly — it plays no part
        // in what gets submitted/stored.
        var selectCols = new List<string> { "CAST(Id AS NVARCHAR(400)) AS Id", "PublicId" };
        if (labelFields.Count > 0) selectCols.Add($"{SelectLabelExpr(labelFields[0])} AS Value1");
        if (labelFields.Count > 1) selectCols.Add($"{SelectLabelExpr(labelFields[1])} AS Value2");
        if (labelFields.Count > 2) selectCols.Add($"{SelectLabelExpr(labelFields[2])} AS Value3");
        
        if (labelFields.Count == 0) selectCols.Add($"{searchColExpr} AS Value1");
        // The Set Key's text (never a column): what a record read back from the API shows in the Reference field.
        if (keyField is not null) selectCols.Add($"{SelectLabelExpr(keyField)} AS KeyValue");

        var labelExpr = primaryLabelField is not null ? SelectLabelExpr(primaryLabelField) : searchColExpr;
        selectCols.Add($"{labelExpr} AS Label");

        // A report-based picker's own sort; levels on computed fields have no column and are skipped — except a Ready stored one,
        // which sorts by its c_{fid} column through its stand-in.
        var sortLookup = parentFieldLookup;
        if (orderBy is { Count: > 0 } && _materialized is not null && allParentFields is { Count: > 0 })
        {
            var ready = await _materialized.ReadyFieldIdsAsync(ct);
            var swapped = MaterializedReadFields.Substitute(allParentFields, ready);
            if (!ReferenceEquals(swapped, allParentFields)) sortLookup = BuildFieldLookup(swapped);
        }
        var physicalSort = orderBy?
            .Where(s => !sortLookup.TryGetValue(s.FieldId, out var sf) || !PhysicalNaming.IsComputedTypeCode(sf.TypeCode))
            .ToList();
        var reportOrderBy = physicalSort is { Count: > 0 } ? BuildReportOrderBy(physicalSort, sortLookup, null, idTiebreak: false) : "Id";
        var hasReportSort = physicalSort is { Count: > 0 } && reportOrderBy != "Id";
        var orderByExpr = hasReportSort ? reportOrderBy : searchColExpr;

        if (searchesCiphertext)
        {
            const int batchSize = 500;
            var matches = new List<ReferenceOption>();
            var toSkip = skip;
            parameters.Add("batch", batchSize);
            long afterId = 0;
            var batchSql = $"""
                SELECT TOP (@batch) {string.Join(", ", selectCols)}
                FROM {PhysicalNaming.FullTableName(parentTable.Id)} AS p
                WHERE {where} AND p.Id > @afterId
                ORDER BY p.Id
                """;
            while (true)
            {
                parameters.Add("afterId", afterId);
                var batch = (await connection.QueryAsync<ReferenceOption>(new CommandDefinition(batchSql, parameters,
                    commandTimeout: timeoutSeconds, cancellationToken: ct))).AsList();
                if (batch.Count == 0) break;
                afterId = long.Parse(batch[^1].Id, System.Globalization.CultureInfo.InvariantCulture);
                await DecryptOptionsAsync(batch);
                foreach (var o in batch.Where(o => new[] { o.Value1, o.Value2, o.Value3, o.Label }
                             .Any(v => v is not null && v.Contains(search!, StringComparison.OrdinalIgnoreCase))))
                {
                    if (toSkip > 0) { toSkip--; continue; }
                    matches.Add(o);
                }
                if (matches.Count >= take || batch.Count < batchSize) break;
            }
            return matches.Take(take).ToList();
        }

        // Paged: a total order (Id breaks ties) so OFFSET pages neither repeat nor skip a row.
        var pageOrderBy = System.Text.RegularExpressions.Regex.IsMatch(orderByExpr, @"\bId\b") ? orderByExpr : $"{orderByExpr}, p.Id";
        // A big parent table: no A–Z sort (it reads and sorts every row to hand back 50). The first rows by record number come straight
        // off the clustered Id order and the read stops once the page is full — with a search too, which then filters in that order.
        // A report-based picker's own sort is the admin's choice and stays.
        if (unsorted && !hasReportSort) pageOrderBy = "p.Id";
        var sql = $"""
            SELECT {string.Join(", ", selectCols)}
            FROM {PhysicalNaming.FullTableName(parentTable.Id)} AS p
            WHERE {where}
            ORDER BY {pageOrderBy}
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY
            """;
        var rows = await connection.QueryAsync<ReferenceOption>(new CommandDefinition(sql, parameters, commandTimeout: timeoutSeconds, cancellationToken: ct));
        var list = rows.AsList();
        await DecryptOptionsAsync(list);
        return list;

        // Decrypt label-field values in place when the parent app has field encryption active.
        // Id is the parent's internal BIGINT row Id (a system column) — it is never encrypted.
        async Task DecryptOptionsAsync(List<ReferenceOption> list)
        {
        if (list.Count > 0 && (enc.IsAppEncrypted || labelFields.Any(f => f.IsEncrypted) || keyField?.IsEncrypted == true))
        {
            var decryptCols = new[]
            {
                (labelFields.Count > 0 ? labelFields[0] : null, (Action<ReferenceOption, string?>)((o, v) => o.Value1 = v)),
                (labelFields.Count > 1 ? labelFields[1] : null, (Action<ReferenceOption, string?>)((o, v) => o.Value2 = v)),
                (labelFields.Count > 2 ? labelFields[2] : null, (Action<ReferenceOption, string?>)((o, v) => o.Value3 = v)),
                // Without a primary label field, Label was selected from the first physical label column (searchColExpr above).
                (primaryLabelField ?? physicalLabelFields.FirstOrDefault(), (Action<ReferenceOption, string?>)((o, v) => o.Label = v)),
                (keyField, (Action<ReferenceOption, string?>)((o, v) => o.KeyValue = v)),
            };
            foreach (var (field, assign) in decryptCols)
            {
                if (field is null || !Services.FieldEncryptionContext.StoresCiphertext(field, enc.IsAppEncrypted)) continue;
                foreach (var opt in list)
                {
                    var raw = assign == decryptCols[0].Item2 ? opt.Value1 :
                              assign == decryptCols[1].Item2 ? opt.Value2 :
                              assign == decryptCols[2].Item2 ? opt.Value3 :
                              assign == decryptCols[3].Item2 ? opt.Label : opt.KeyValue;
                    if (raw is not null)
                    {
                        try { assign(opt, await enc.DecryptValueAsync(raw, ct)); }
                        catch { /* not a valid ciphertext - keep raw */ }
                    }
                }
            }
        }
        }
    }

    /// <summary>The Ids of the rows matching <paramref name="filter"/> (and, with <paramref name="restrictToCreatedBy"/>, created by that
    /// user) when the filter reads an encrypted field — judged in memory over the decrypted rows, since SQL only sees ciphertext. Null
    /// when the filter reads none: the caller keeps its SQL path. Calculated (Formula / Lookup / Summary) conditions have no column and are left out,
    /// as in <see cref="ExistsWithViewFilterAsync"/>.</summary>
    private async Task<IReadOnlyList<long>?> MatchingIdsWhenEncryptedAsync(
        AppTable table, IReadOnlyList<AppField> fields, FilterGroup? filter, long? restrictToCreatedBy, CancellationToken ct)
    {
        if (filter is null) return null;
        bool appEncrypted;
        TimeZoneInfo appZone;
        await using (var encConnection = await ConnectionFactory.CreateAsync(ct))
        {
            var encContext = await GetEncryptionContextAsync(encConnection, table.AppId, null, ct);
            appEncrypted = encContext.IsAppEncrypted;
            appZone = encContext.TimeZone;
        }
        if (!EncryptedRowFilter.TouchesEncrypted(filter, fields, appEncrypted)) return null;

        // Read and judged in keyset batches of decrypted rows (no row cap, one batch in memory at a time); only the matching Ids are kept.
        var inMemoryFilter = PruneComputedConditions(filter, fields);
        var matching = new List<long>();
        long afterId = 0;
        const int batchSize = 5000;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var rows = await ListBatchAfterIdAsync(table, fields, afterId, batchSize, null, restrictToCreatedBy, ct);
            if (rows.Count == 0) break;
            afterId = Convert.ToInt64(rows[^1]["Id"], System.Globalization.CultureInfo.InvariantCulture);

            if (inMemoryFilter is null)
                matching.AddRange(rows.Where(r => r.TryGetValue("Id", out var id) && id is not null)
                    .Select(r => Convert.ToInt64(r["Id"], System.Globalization.CultureInfo.InvariantCulture)));
            else
                matching.AddRange(EncryptedRowFilter.MatchingIds(rows, fields, inMemoryFilter, zone: appZone));

            if (rows.Count < batchSize) break;
        }
        return matching;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> ListMatchingRowIdsAsync(
        AppTable table, IReadOnlyList<AppField> fields,
        FilterGroup? filterTree = null,
        long? restrictToCreatedBy = null,
        int maxRows = int.MaxValue,
        int timeoutSeconds = 30,
        CancellationToken ct = default)
    {
        // A filter on an encrypted field can't run in SQL (ciphertext): judged in memory over the decrypted rows.
        if (await MatchingIdsWhenEncryptedAsync(table, fields, filterTree, restrictToCreatedBy, ct) is { } inMemoryIds)
            return inMemoryIds.Take(maxRows).ToList();

        var parameters = new DynamicParameters();
        var fieldLookup = BuildFieldLookup(fields);
        var filterWhere = BuildFilterTreeWhere(filterTree, parameters, fieldLookup) + BuildOwnerWhere(restrictToCreatedBy, parameters);
        parameters.Add("maxRows", maxRows);

        var sql = $"""
            SELECT TOP (@maxRows) Id
            FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE IsDeleted = 0{filterWhere}
            ORDER BY Id
            """;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var ids = await connection.QueryAsync<long>(new CommandDefinition(sql, parameters, commandTimeout: timeoutSeconds, cancellationToken: ct));
        return ids.AsList();
    }


    public async Task<bool> MatchesReferenceFilterAsync(
        AppTable parentTable, long parentRowId, IReadOnlyList<ReferenceFilterClause> filters, CancellationToken ct = default)
    {
        if (filters.Count == 0) return true;
        var parameters = new DynamicParameters();
        parameters.Add("parentRowId", parentRowId);
        var sql = $"""
            SELECT COUNT(1)
            FROM {PhysicalNaming.FullTableName(parentTable.Id)} AS p
            WHERE p.IsDeleted = 0 AND p.Id = @parentRowId AND {BuildReferenceFilterSql(filters, parameters, await MatchEncryptedTreesAsync(parentTable, filters, ct))}
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(sql, parameters, cancellationToken: ct)) > 0;
    }

    /// <summary>A filter tree that reads an encrypted parent field can't be a WHERE clause (the column holds
    /// ciphertext). Such a tree is judged in memory over the decrypted parent rows instead; this returns,
    /// by clause index, the Ids of the parent rows each one matches — which <see cref="BuildReferenceFilterSql"/>
    /// then uses in place of the tree. Trees that read no encrypted field stay SQL.</summary>
    private async Task<IReadOnlyDictionary<int, IReadOnlyList<long>>> MatchEncryptedTreesAsync(
        AppTable parentTable, IReadOnlyList<ReferenceFilterClause> filters, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyList<long>>();
        if (!filters.Any(f => f.Tree is not null)) return result;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var parentEncContext = await GetEncryptionContextAsync(connection, parentTable.AppId, null, ct);
        var appEncrypted = parentEncContext.IsAppEncrypted;

        for (var i = 0; i < filters.Count; i++)
        {
            if (filters[i] is not { Tree: { } tree, TreeFields: { } treeFields }) continue;

            // The parent Lookups the tree reads: each is judged by its source field on another table, which
            // may be encrypted too — either way it has no column of its own to compare in SQL.
            var lookups = new List<(AppField Lookup, LookupSettings Settings, AppField Source, AppTable SourceTable, List<AppField> SourceFields)>();
            var sourceEncrypted = false;
            foreach (var lookup in treeFields.Where(f => f.Fid.HasValue && SummaryLookupSources.IsLookup(f) && ReadsField(tree, f.Fid.Value)))
            {
                if (SummaryLookupSources.Settings(lookup) is not { SourceTableId: long sourceTableId, SourceFid: int sourceFid, ReferenceFid: int } settings) continue;
                var sourceTable = await connection.QueryFirstOrDefaultAsync<AppTable>(new CommandDefinition(
                    "SELECT Id, AppId FROM meta.AppTable WHERE Id = @id", new { id = sourceTableId }, cancellationToken: ct));
                if (sourceTable is null) continue;
                var sourceFields = (await connection.QueryAsync<AppField>(new CommandDefinition(
                    "SELECT Id, AppTableId, Name, TypeCode, Settings, PhysicalColumnName, Fid, IsSystem, IsSearchable, IsFilterable, IsEncrypted FROM meta.AppField WHERE AppTableId = @id",
                    new { id = sourceTableId }, cancellationToken: ct))).ToList();
                if (sourceFields.FirstOrDefault(f => f.Fid == sourceFid) is not { } source) continue;
                var sourceAppEncrypted = (await GetEncryptionContextAsync(connection, sourceTable.AppId, null, ct)).IsAppEncrypted;
                sourceEncrypted |= EncryptedRowFilter.IsEncrypted(source, sourceAppEncrypted);
                lookups.Add((lookup, settings, source, sourceTable, sourceFields));
            }

            // A Formula/Summary has no column either: its value is computed per record, as a record read does.
            var readsComputed = treeFields.Any(f => f.Fid.HasValue && SummaryComputedTargets.ResultKind(f) is not null && ReadsField(tree, f.Fid.Value));
            if (!sourceEncrypted && !readsComputed && !EncryptedRowFilter.TouchesEncrypted(tree, treeFields, appEncrypted)) continue;

            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows = await ListAllRowsDecryptedAsync(parentTable, treeFields, ct);
            IReadOnlyList<IReadOnlyDictionary<long, object?>>? computed = null;
            if (readsComputed && _services is not null)
            {
                // The table's own fields only: a Reference's stand-in key lookup (negative Fid, see ReferenceKeys) is
                // filled in below like any other lookup.
                var tableFields = treeFields.Where(f => f.Fid > 0).ToList();
                var relational = await _services.GetRequiredService<PowerBase.Application.Relationships.IRelationalProjector>().ProjectAsync(parentTable, tableFields, rows, ct);
                computed = _services.GetRequiredService<PowerBase.Application.Formulas.IFormulaProjector>().Project(tableFields, rows, relational, parentTable);
            }
            IReadOnlyList<AppField> fields = treeFields;
            foreach (var (lookup, settings, source, sourceTable, sourceFields) in lookups)
            {
                var sourceRows = await ListAllRowsDecryptedAsync(sourceTable, sourceFields, ct);
                (rows, fields) = EncryptedRowFilter.WithLookupValue(rows, fields, lookup, settings, source, sourceRows);
            }
            result[i] = EncryptedRowFilter.MatchingIds(rows, fields, tree, computed, parentEncContext.TimeZone);
        }
        return result;
    }

    /// <summary>True when a condition filters on <paramref name="fid"/> or compares to it ("the value in the field").</summary>
    private static bool ReadsField(FilterGroup group, int fid) =>
        group.Nodes.Any(n => n.Condition is { } c && (c.FieldId == fid
                || (string.Equals(c.ValueMode, "field", StringComparison.OrdinalIgnoreCase) && c.ValueFieldId == fid))
            || (n.Group is { } sub && ReadsField(sub, fid)));

    /// <summary>Dependent-dropdown predicate over the parent table aliased <c>p</c>. Values are always
    /// bound as parameters; column names come from field metadata (integers), never user text.</summary>
    private static string BuildReferenceFilterSql(
        IReadOnlyList<ReferenceFilterClause> filters, DynamicParameters parameters,
        IReadOnlyDictionary<int, IReadOnlyList<long>>? memoryMatches = null)
    {
        static string Col(AppField f) => f.IsSystem && !string.IsNullOrEmpty(f.PhysicalColumnName)
            ? f.PhysicalColumnName!
            : PhysicalNaming.ColumnName(f.Fid!.Value);

        var parts = new List<string>();
        for (var i = 0; i < filters.Count; i++)
        {
            var f = filters[i];
            if (memoryMatches is not null && memoryMatches.TryGetValue(i, out var matchedIds))
            {
                if (matchedIds.Count == 0) { parts.Add("1 = 0"); continue; }
                parameters.Add($"encIds{i}", JsonSerializer.Serialize(matchedIds));
                parts.Add($"p.Id IN (SELECT CAST([value] AS BIGINT) FROM OPENJSON(@encIds{i}))");
                continue;
            }
            if (f.Tree is not null)
            {
                // Its own parameter range, clear of the fv{i} names the other clauses use.
                var treeIdx = 1000 * (i + 1);
                var fragment = BuildTreeFragment(f.Tree, parameters, ref treeIdx, BuildFieldLookup(f.TreeFields ?? []), lookupAlias: "p");
                if (!string.IsNullOrEmpty(fragment)) parts.Add($"({fragment})");
                continue;
            }
            if (string.IsNullOrWhiteSpace(f.Value)) { parts.Add("1 = 0"); continue; }
            var name = $"fv{i}";
            parameters.Add(name, f.Value);

            if (f.ParentField is not null)
                parts.Add($"CAST(p.{Col(f.ParentField)} AS NVARCHAR(400)) = @{name}");
            else if (f.JunctionTable is not null && f.JunctionParentField is not null && f.JunctionValueField is not null)
                parts.Add($"EXISTS (SELECT 1 FROM {PhysicalNaming.FullTableName(f.JunctionTable.Id)} AS j " +
                          $"WHERE j.IsDeleted = 0 AND j.{Col(f.JunctionParentField)} = p.Id " +
                          $"AND CAST(j.{Col(f.JunctionValueField)} AS NVARCHAR(400)) = @{name})");
        }
        return parts.Count == 0 ? "1 = 1" : string.Join(" AND ", parts);
    }

    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>> GetRowsByIdsAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var result = new Dictionary<long, IReadOnlyDictionary<string, object?>>();
        if (ids.Count == 0) return result;

        var fieldCols = BuildFieldColumnList(fields);
        var parameters = new DynamicParameters();
        var sql = $"""
            SELECT Id, PublicId, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{fieldCols}
            FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE IsDeleted = 0 AND {SqlInList.Predicate("Id", "ids", ids, parameters)}
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));

        var enc = await StageProfile.TimeAsync("repo.p1 encryption context (parent rows)", () => GetEncryptionContextAsync(connection, table.AppId, null, ct));

        using var parentConvertScope = StageProfile.Begin("repo.p2 parent rows convert + decrypt");
        foreach (var row in rows)
        {
            IReadOnlyDictionary<string, object?> dict = ToDictionary(row);
            await enc.DecryptRowAsync((System.Collections.Generic.IDictionary<string, object?>)dict, fields, ct);

            if (dict.TryGetValue("Id", out var idVal) && idVal is not null)
                result[Convert.ToInt64(idVal)] = dict;
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>> GetBulkUpsertRowsByIdsAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyCollection<long> ids, IDbTransaction transaction, CancellationToken ct = default)
    {
        var rows = await GetBulkUpsertRowsByColumnValuesAsync(table, fields, "Id", ids.Cast<object>().ToArray(), transaction, ct);
        return rows.Values.Distinct().ToDictionary(row => Convert.ToInt64(row["Id"]), row => row);
    }

    public async Task<IReadOnlyDictionary<object, IReadOnlyDictionary<string, object?>>> GetBulkUpsertRowsByColumnValuesAsync(
        AppTable table, IReadOnlyList<AppField> fields, string columnName, IReadOnlyCollection<object> values, IDbTransaction transaction, CancellationToken ct = default)
    {
        var result = new Dictionary<object, IReadOnlyDictionary<string, object?>>();
        if (values.Count == 0) return result;
        var mergeField = columnName == "Id" ? null : fields.FirstOrDefault(f => PhysicalNaming.GetPhysicalColumnName(f) == columnName);
        if (columnName != "Id" && mergeField == null)
            throw new ArgumentException("The merge column must belong to the target table.", nameof(columnName));

        var connection = transaction.Connection ?? throw new InvalidOperationException("Bulk upsert requires an active transaction.");
        var enc = await GetEncryptionContextAsync(connection, table.AppId, transaction, ct);
        var fieldCols = BuildFieldColumnList(fields);
        var escapedColumnName = columnName.Replace("]", string.Concat(']', ']'));

        if (mergeField != null && mergeField.IsEncrypted)
        {
            // The merge column stores ciphertext, so "[col] IN @chunk" against the caller's
            // plaintext values can never match — every bulk-upsert row would be misread as new
            // and inserted as a duplicate instead of being matched for update. Lock and decrypt
            // every candidate row instead, then match in memory (mirrors CopyRecordsExecutor's
            // encrypted merge-key index). This locks the whole table for the transaction's
            // duration rather than just the candidate rows — an unavoidable trade-off of an
            // exact-match lookup against ciphertext, not a partial fix.
            var wanted = new HashSet<string>(
                values.Select(v => v?.ToString()?.Trim()).Where(s => !string.IsNullOrEmpty(s))!,
                StringComparer.OrdinalIgnoreCase);
            var sql = $"""
                SELECT Id, PublicId, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{fieldCols}
                FROM {PhysicalNaming.FullTableName(table.Id)} WITH (UPDLOCK, HOLDLOCK)
                WHERE IsDeleted = 0
                """;
            var allRows = await connection.QueryAsync(new CommandDefinition(sql, transaction: transaction, cancellationToken: ct));
            foreach (var row in allRows)
            {
                IReadOnlyDictionary<string, object?> dict = ToDictionary(row);
                await enc.DecryptRowAsync((IDictionary<string, object?>)dict, fields, ct);
                if (dict.TryGetValue(columnName, out var value) && value is string sval && wanted.Contains(sval.Trim()))
                    result[sval] = dict;
            }
            return result;
        }

        foreach (var chunk in values.Distinct().Chunk(500))
        {
            var sql = $"""
                SELECT Id, PublicId, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{fieldCols}
                FROM {PhysicalNaming.FullTableName(table.Id)} WITH (UPDLOCK, HOLDLOCK)
                WHERE IsDeleted = 0 AND [{escapedColumnName}] IN @chunk
                """;
            var rows = await connection.QueryAsync(new CommandDefinition(sql, new { chunk }, transaction, cancellationToken: ct));
            foreach (var row in rows)
            {
                IReadOnlyDictionary<string, object?> dict = ToDictionary(row);
                await enc.DecryptRowAsync((IDictionary<string, object?>)dict, fields, ct);
                if (dict.TryGetValue(columnName, out var value) && value is not null && value != DBNull.Value)
                    result[value] = dict;
            }
        }
        return result;
    }

    /// <summary>The column of the inner summary query that holds each child's target value.</summary>
    internal const string SummaryTargetAlias = "TargetValue";

    /// <summary>
    /// The aggregate a summary function runs over <see cref="SummaryTargetAlias"/>. Shared by the dynamic read
    /// (<see cref="AggregateByReferenceAsync"/>) and the stored-column writer (MaterializedColumnWriter), so a stored c_ value is
    /// produced by exactly the SQL that produces the value shown.
    /// </summary>
    internal static string SummaryAggregateExpr(string function, bool hasTarget)
    {
        const string target = SummaryTargetAlias;
        return function switch
        {
            "Count" => "COUNT(*)",
            "Exists" => "CAST(CASE WHEN COUNT(*) > 0 THEN 1 ELSE 0 END AS BIT)",
            "Sum" when hasTarget => $"SUM(CAST({target} AS DECIMAL(18,4)))",
            "Avg" when hasTarget => $"AVG(CAST({target} AS DECIMAL(18,4)))",
            "Min" when hasTarget => $"MIN({target})",
            "Max" when hasTarget => $"MAX({target})",
            // Any column type: cast to text so NULLIF can also drop blank strings (a cleared text
            // field) alongside the NULLs COUNT already skips — NULLIF(decimalCol, '') would throw.
            "DistinctCount" when hasTarget => $"COUNT(DISTINCT NULLIF(CAST({target} AS NVARCHAR(MAX)), N''))",
            _ => "COUNT(*)",
        };
    }

    /// <summary>
    /// The parent keys in sorted chunks of at most <see cref="SqlInList.MaxParameters"/>. A longer list used to go to SQL as one OPENJSON
    /// array, and on UAT SQL Server answered "children of 3,000 parents" with a scan of the whole 1.1 M-row child table that parsed the
    /// JSON for every row (ten minutes, nothing returned); a plain IN list of up to 1,000 keys seeks the reference index. The chunks are
    /// sorted, so results concatenated chunk by chunk keep the "by parent key" order of one query.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyCollection<object>> ParentKeyChunks(IReadOnlyCollection<object> keys)
    {
        if (keys.Count <= SqlInList.MaxParameters) return [keys];
        List<object> sorted;
        try { sorted = keys.OrderBy(k => k, Comparer<object>.Default).ToList(); }
        catch (ArgumentException) { sorted = keys.ToList(); }   // keys of mixed types: no order to keep
        return sorted.Chunk(SqlInList.MaxParameters).Select(c => (IReadOnlyCollection<object>)c).ToList();
    }

    public async Task<IReadOnlyDictionary<object, object?>> AggregateByReferenceAsync(
        AppTable childTable, int referenceFid, string function, int? targetFid,
        IReadOnlyCollection<object> parentKeyValues, FilterGroup? filterTree, string? targetSubField = null,
        IReadOnlyDictionary<long, AppField>? fieldLookup = null, ParentFieldScope? parentScope = null,
        CancellationToken ct = default)
    {
        if (parentKeyValues.Count > SqlInList.MaxParameters)
        {
            var merged = new Dictionary<object, object?>();
            foreach (var chunk in ParentKeyChunks(parentKeyValues))
                foreach (var (key, value) in await AggregateByReferenceAsync(childTable, referenceFid, function, targetFid, chunk, filterTree,
                             targetSubField, fieldLookup, parentScope, ct))
                    merged[key] = value;
            return merged;
        }
        var result = new Dictionary<object, object?>();
        // An unlinked reference column holds plain data, not parent row Ids: no child references any parent.
        if (parentKeyValues.Count == 0 || IsUnlinkedReference(fieldLookup, referenceFid)) return result;

        var refCol = PhysicalNaming.ColumnName(referenceFid);
        // Aggregated over the inner query's TargetValue column: a lookup target is a subquery on
        // the parent table, and SQL Server can't aggregate an expression containing a subquery.
        const string target = SummaryTargetAlias;
        var aggExpr = SummaryAggregateExpr(function, targetFid.HasValue);
        var targetSelect = targetFid.HasValue ? $", {TargetColumnExpr(targetFid.Value, targetSubField, fieldLookup)} AS {target}" : "";

        var parameters = new DynamicParameters();
        var parentKeyIn = SqlInList.Predicate(refCol, "parentKeyValues", parentKeyValues, parameters);
        var filterWhere = BuildFilterTreeWhere(filterTree, parameters, fieldLookup, parentScope);

        // Aliased so a "parentField" condition's subquery can name this row's reference column
        // (c.f_X) without colliding with the parent table's own same-named columns.
        var sql = $"""
            SELECT ParentKey, {aggExpr} AS Value
            FROM (
                SELECT {refCol} AS ParentKey{targetSelect}
                FROM {PhysicalNaming.FullTableName(childTable.Id)} {ChildAlias}
                WHERE IsDeleted = 0 AND {parentKeyIn}{filterWhere}
            ) matched
            GROUP BY ParentKey
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));
        var enc = await GetEncryptionContextAsync(connection, childTable.AppId, null, ct);
        foreach (var row in rows)
        {
            var dict = (IDictionary<string, object>)row;
            if (dict.TryGetValue("ParentKey", out var pk) && pk is not null && pk != DBNull.Value)
            {
                var val = dict.TryGetValue("Value", out var v) && v != DBNull.Value ? v : null;
                if (val is string str && enc.IsActive && str.Length >= 40 && !str.Contains(' '))
                {
                    try { val = await enc.DecryptValueAsync(str, ct); } catch { }
                }
                result[pk] = val;
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<(object ParentKey, object Value)>> ListValuesByReferenceAsync(
        AppTable childTable, int referenceFid, int targetFid, string? targetSubField,
        IReadOnlyCollection<object> parentKeyValues, FilterGroup? filterTree,
        int? sortFid, bool sortDescending, IReadOnlyDictionary<long, AppField>? fieldLookup = null,
        ParentFieldScope? parentScope = null, CancellationToken ct = default)
    {
        if (parentKeyValues.Count > SqlInList.MaxParameters)
        {
            // Sorted chunks, concatenated: still ordered by parent key, then by the sort within each parent, as one query was.
            var merged = new List<(object, object)>();
            foreach (var chunk in ParentKeyChunks(parentKeyValues))
                merged.AddRange(await ListValuesByReferenceAsync(childTable, referenceFid, targetFid, targetSubField, chunk, filterTree,
                    sortFid, sortDescending, fieldLookup, parentScope, ct));
            return merged;
        }
        var result = new List<(object, object)>();
        if (parentKeyValues.Count == 0 || IsUnlinkedReference(fieldLookup, referenceFid)) return result;

        var refCol = PhysicalNaming.ColumnName(referenceFid);
        // A range shows both its ends — the end is a second column — as {"start","end"} JSON; anything else its one value.
        var (targetExpr, hasValue) = RangeValueExpr(targetFid, targetSubField, fieldLookup) is { } range
            ? range
            : (TargetColumnExpr(targetFid, targetSubField, fieldLookup), $"{TargetColumnExpr(targetFid, targetSubField, fieldLookup)} IS NOT NULL");
        var dir = sortDescending ? "DESC" : "ASC";
        // A sort on a lookup through an unlinked reference is all NULL (and a constant is not allowed in an ORDER BY): no key.
        var sortThroughUnlinked = sortFid.HasValue && fieldLookup is not null && fieldLookup.TryGetValue(sortFid.Value, out var sortField)
            && IsLookupThroughUnlinkedReference(sortField, fieldLookup);
        var order = sortFid.HasValue && !sortThroughUnlinked ? $"{TargetColumnExpr(sortFid.Value, null, fieldLookup)} {dir}, Id {dir}" : $"Id {dir}";

        var parameters = new DynamicParameters();
        var parentKeyIn = SqlInList.Predicate(refCol, "parentKeyValues", parentKeyValues, parameters);
        var filterWhere = BuildFilterTreeWhere(filterTree, parameters, fieldLookup, parentScope);

        var sql = $"""
            SELECT {refCol} AS ParentKey, {targetExpr} AS Value
            FROM {PhysicalNaming.FullTableName(childTable.Id)} {ChildAlias}
            WHERE IsDeleted = 0 AND {parentKeyIn} AND {hasValue}{filterWhere}
            ORDER BY {refCol}, {order}
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));
        foreach (var row in rows)
        {
            var dict = (IDictionary<string, object>)row;
            if (dict.TryGetValue("ParentKey", out var pk) && pk is not null && pk != DBNull.Value
                && dict.TryGetValue("Value", out var v) && v is not null && v != DBNull.Value)
                result.Add((pk, v));
        }
        return result;
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListRowsByReferenceAsync(
        AppTable childTable, IReadOnlyList<AppField> fields, int referenceFid,
        IReadOnlyCollection<object> parentKeyValues, FilterGroup? filterTree,
        IReadOnlyDictionary<long, AppField>? fieldLookup = null, ParentFieldScope? parentScope = null,
        CancellationToken ct = default)
    {
        if (parentKeyValues.Count == 0 || IsUnlinkedReference(fieldLookup, referenceFid)) return [];
        if (parentKeyValues.Count > SqlInList.MaxParameters)
        {
            // Chunks, then one Id order across them, as the single query returned.
            var all = new List<IReadOnlyDictionary<string, object?>>();
            foreach (var chunk in ParentKeyChunks(parentKeyValues))
                all.AddRange(await ListRowsByReferenceAsync(childTable, fields, referenceFid, chunk, filterTree, fieldLookup, parentScope, ct));
            return all.OrderBy(r => r.TryGetValue("Id", out var id) && id is not null ? Convert.ToInt64(id) : long.MaxValue).ToList();
        }

        var refCol = PhysicalNaming.ColumnName(referenceFid);
        var parameters = new DynamicParameters();
        var parentKeyIn = SqlInList.Predicate(refCol, "parentKeyValues", parentKeyValues, parameters);
        var filterWhere = BuildFilterTreeWhere(filterTree, parameters, fieldLookup, parentScope);

        var sql = $"""
            SELECT Id, PublicId, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{BuildFieldColumnList(fields)}
            FROM {PhysicalNaming.FullTableName(childTable.Id)} {ChildAlias}
            WHERE IsDeleted = 0 AND {parentKeyIn}{filterWhere}
            ORDER BY Id
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));
        var mutableRows = rows.Select(r => (IDictionary<string, object?>)ToDictionary(r)).ToList();

        var enc = await GetEncryptionContextAsync(connection, childTable.AppId, null, ct);
        await enc.DecryptRowsAsync(mutableRows, fields, ct);
        return mutableRows.Cast<IReadOnlyDictionary<string, object?>>().ToList();
    }

    public async Task<IReadOnlyDictionary<long, string>> EncryptColumnTextsAsync(
        AppTable table, AppField field, IReadOnlyDictionary<long, string> plainByRowId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        if (!enc.IsActive || PhysicalNaming.IsEncryptionExemptTypeCode(field.TypeCode) || !(enc.IsAppEncrypted || field.IsEncrypted))
            return plainByRowId;

        var result = new Dictionary<long, string>(plainByRowId.Count);
        foreach (var (rowId, text) in plainByRowId)
            result[rowId] = await enc.EncryptValueAsync(field, text, ct);
        return result;
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListAllRowsDecryptedAsync(
        AppTable table, IReadOnlyList<AppField> fields, CancellationToken ct = default)
    {
        var sql = $"""
            SELECT Id, PublicId, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{BuildFieldColumnList(fields)}
            FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE IsDeleted = 0
            ORDER BY Id
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync(new CommandDefinition(sql, cancellationToken: ct));
        var mutableRows = rows.Select(r => (IDictionary<string, object?>)ToDictionary(r)).ToList();

        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        await enc.DecryptRowsAsync(mutableRows, fields, ct);
        return mutableRows.Cast<IReadOnlyDictionary<string, object?>>().ToList();
    }

    /// <summary>Rows read or linked per statement when re-linking unmatched references: an UPDATE of more than 5,000 rows
    /// would have SQL Server escalate its row locks to a lock on the whole child table.</summary>
    private const int RelinkBatchSize = 2000;

    /// <summary>Seconds a re-link statement may run. These run in a background job, where a large child table without its reference
    /// index (a column converted before conversions got one) must not time out at the default 30 seconds.</summary>
    private const int RelinkCommandTimeoutSeconds = 300;

    public async Task<IReadOnlyList<(long Id, string Text)>> ListUnlinkedOriginalsAsync(
        AppTable child, AppField reference, AppField original, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var physicalTable = PhysicalNaming.FullTableName(child.Id);
        var referenceColumn = PhysicalNaming.GetPhysicalColumnName(reference);
        var originalColumn = PhysicalNaming.GetPhysicalColumnName(original);

        await using var ownedConnection = transaction == null ? await ConnectionFactory.CreateAsync(ct) : null;
        var connection = transaction?.Connection ?? ownedConnection
            ?? throw new InvalidOperationException("The transaction has no active connection.");

        // Two steps on purpose. The Ids alone are covered by the reference column's filtered index (IX_t_X_f_N ... WHERE IsDeleted = 0),
        // so finding them is a seek however large the table is; asked for together with the text, SQL Server may choose to scan the
        // whole table instead. The text is then read by primary key, for those rows only.
        var ids = (await connection.QueryAsync<long>(new CommandDefinition($"""
            SELECT Id FROM {physicalTable}
            WHERE {referenceColumn} IS NULL AND IsDeleted = 0
            """, transaction: transaction, commandTimeout: RelinkCommandTimeoutSeconds, cancellationToken: ct))).ToList();
        if (ids.Count == 0) return [];

        var textSql = $"""
            SELECT t.Id, t.{originalColumn} AS Text
            FROM {physicalTable} t
            JOIN OPENJSON(@ids) WITH (id BIGINT '$') m ON t.Id = m.id
            WHERE t.{originalColumn} IS NOT NULL
            """;
        var stored = new List<(long Id, string Text)>();
        foreach (var batch in ids.Chunk(RelinkBatchSize))
            stored.AddRange(await connection.QueryAsync<(long, string)>(new CommandDefinition(
                textSql, new { ids = JsonSerializer.Serialize(batch) }, transaction, RelinkCommandTimeoutSeconds, cancellationToken: ct)));
        if (stored.Count == 0) return [];

        var enc = await GetEncryptionContextAsync(connection, child.AppId, transaction, ct);
        var encrypted = enc.IsActive && (enc.IsAppEncrypted || original.IsEncrypted);
        var result = new List<(long Id, string Text)>(stored.Count);
        foreach (var (id, text) in stored)
        {
            var plain = encrypted ? await enc.DecryptValueAsync(text, ct) : text;
            if (!string.IsNullOrWhiteSpace(plain)) result.Add((id, plain));
        }
        return result;
    }

    public async Task<int> SetReferenceColumnAsync(
        AppTable child, AppField reference, IReadOnlyDictionary<long, long?> parentIdByRowId, CancellationToken ct = default)
    {
        if (parentIdByRowId.Count == 0) return 0;
        var physicalTable = PhysicalNaming.FullTableName(child.Id);
        var referenceColumn = PhysicalNaming.GetPhysicalColumnName(reference);

        await using var connection = await ConnectionFactory.CreateAsync(ct);

        // Only rows whose parent really changes are written (NULL-safe comparison), so a recalculation that finds nothing
        // new leaves the table alone. Date Modified / Last Modified By are not touched: this is a schema change, not an edit.
        var sql = $"""
            UPDATE t
            SET {referenceColumn} = m.parentId
            FROM {physicalTable} t
            JOIN OPENJSON(@links) WITH (id BIGINT '$.id', parentId BIGINT '$.parentId') m ON t.Id = m.id
            WHERE t.IsDeleted = 0
              AND ((t.{referenceColumn} IS NULL AND m.parentId IS NOT NULL)
                OR (t.{referenceColumn} IS NOT NULL AND m.parentId IS NULL)
                OR t.{referenceColumn} <> m.parentId)
            """;
        var changed = 0;
        foreach (var batch in parentIdByRowId.Chunk(RelinkBatchSize))
        {
            var links = JsonSerializer.Serialize(batch.Select(p => new { id = p.Key, parentId = p.Value }));
            changed += await connection.ExecuteAsync(new CommandDefinition(
                sql, new { links }, commandTimeout: RelinkCommandTimeoutSeconds, cancellationToken: ct));
        }
        return changed;
    }

    public async Task<int> SetTextColumnAsync(
        AppTable table, AppField field, IReadOnlyDictionary<long, string?> storedTextByRowId, CancellationToken ct = default)
    {
        if (storedTextByRowId.Count == 0) return 0;
        var physicalTable = PhysicalNaming.FullTableName(table.Id);
        var column = PhysicalNaming.GetPhysicalColumnName(field);

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var sql = $"""
            UPDATE t
            SET {column} = m.v
            FROM {physicalTable} t
            JOIN OPENJSON(@values) WITH (id BIGINT '$.id', v NVARCHAR(MAX) '$.v') m ON t.Id = m.id
            WHERE t.IsDeleted = 0
              AND ((t.{column} IS NULL AND m.v IS NOT NULL)
                OR (t.{column} IS NOT NULL AND m.v IS NULL)
                OR t.{column} <> m.v)
            """;
        var changed = 0;
        foreach (var batch in storedTextByRowId.Chunk(RelinkBatchSize))
        {
            var values = JsonSerializer.Serialize(batch.Select(p => new { id = p.Key, v = p.Value }));
            changed += await connection.ExecuteAsync(new CommandDefinition(
                sql, new { values }, commandTimeout: RelinkCommandTimeoutSeconds, cancellationToken: ct));
        }
        return changed;
    }

    public async Task<IReadOnlyList<(Guid PublicId, long ParentId)>> LinkUnlinkedReferencesAsync(
        AppTable child, AppField reference, AppField original, IReadOnlyDictionary<long, long> parentIdByRowId,
        IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        if (parentIdByRowId.Count == 0) return [];
        var physicalTable = PhysicalNaming.FullTableName(child.Id);
        var referenceColumn = PhysicalNaming.GetPhysicalColumnName(reference);
        var originalColumn = PhysicalNaming.GetPhysicalColumnName(original);

        await using var ownedConnection = transaction == null ? await ConnectionFactory.CreateAsync(ct) : null;
        var connection = transaction?.Connection ?? ownedConnection
            ?? throw new InvalidOperationException("The transaction has no active connection.");

        // "IS NULL" again here: a row linked (by hand, or by another write) since it was read keeps its link.
        var sql = $"""
            UPDATE t
            SET {referenceColumn} = m.parentId, {originalColumn} = NULL, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
            OUTPUT inserted.PublicId, inserted.{referenceColumn}
            FROM {physicalTable} t
            JOIN OPENJSON(@links) WITH (id BIGINT '$.id', parentId BIGINT '$.parentId') m ON t.Id = m.id
            WHERE t.{referenceColumn} IS NULL AND t.IsDeleted = 0
            """;
        var linked = new List<(Guid PublicId, long ParentId)>();
        foreach (var batch in parentIdByRowId.Chunk(RelinkBatchSize))
        {
            var links = JsonSerializer.Serialize(batch.Select(p => new { id = p.Key, parentId = p.Value }));
            linked.AddRange(await connection.QueryAsync<(Guid, long)>(new CommandDefinition(
                sql, new { links, modifiedBy = QueryContext.UserId }, transaction, RelinkCommandTimeoutSeconds, cancellationToken: ct)));
        }

        // Children were linked to parents: each parent's Summary changes, each child's Lookup gets a value. Only rows that had NO parent
        // are linked here, so the old parent is always null.
        if (linked.Count > 0 && reference.Fid.HasValue && await ComputeEnabledAsync(ct))
        {
            var refFid = reference.Fid.Value;
            await RecordComputeChangesAsync(
                linked.Select(l => new ComputeChange(child.Id, ComputeChangeReason.Relink, RecordPublicId: l.PublicId,
                    ChangedFids: [refFid], OldRefs: new Dictionary<int, long?> { [refFid] = null })).ToList(),
                transaction, ct);
        }
        return linked;
    }

    /// <summary>The SQL expression for a summary's target (or Combined Text sort): its f_{fid}
    /// column, a system field's own column (Id, CreatedOn, …), a Lookup's parent column (see
    /// <see cref="LookupColumnExpr"/>), or — for a composite Address field's sub-key — the
    /// JSON_VALUE-extracted part (same pattern as Address report filters).</summary>
    internal static string TargetColumnExpr(int targetFid, string? targetSubField, IReadOnlyDictionary<long, AppField>? fieldLookup)
    {
        if (fieldLookup is not null && fieldLookup.TryGetValue(targetFid, out var field))
        {
            if (SummaryLookupSources.IsLookup(field)) return LookupColumnExpr(field, ChildAlias, fieldLookup) ?? "NULL";
            if (field.IsSystem) return ResolveColumnName(field, targetFid);
        }
        return string.IsNullOrWhiteSpace(targetSubField)
            ? PhysicalNaming.ColumnName(targetFid)
            : $"JSON_VALUE({PhysicalNaming.ColumnName(targetFid)}, '$.{SafeJsonKey(targetSubField)}')";
    }

    /// <summary>For a range target — a DateRange / NumericRange field, or a lookup of one — the value as {"start","end"}
    /// JSON (its end is a second column) and the condition that it has either end; null for any other target.</summary>
    internal static (string Value, string HasValue)? RangeValueExpr(int targetFid, string? targetSubField,
        IReadOnlyDictionary<long, AppField>? fieldLookup)
    {
        if (!string.IsNullOrWhiteSpace(targetSubField) || fieldLookup?.GetValueOrDefault(targetFid) is not { } field) return null;
        if (PhysicalNaming.IsRangeTypeCode(field.TypeCode))
        {
            var start = $"{ChildAlias}.{PhysicalNaming.ColumnName(targetFid)}";
            var end = $"{ChildAlias}.{PhysicalNaming.EndColumnName(targetFid)}";
            return ($"(SELECT {start} AS [start], {end} AS [end] FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)",
                $"({start} IS NOT NULL OR {end} IS NOT NULL)");
        }
        if (SummaryLookupSources.Settings(field) is { SourceTableId: long sourceTableId, ReferenceFid: int refFid, SourceFid: int sourceFid } s
            && string.IsNullOrWhiteSpace(s.SourceSubField) && PhysicalNaming.IsRangeTypeCode(s.SourceTypeCode ?? string.Empty))
        {
            if (IsUnlinkedReference(fieldLookup, refFid)) return ("NULL", "1 = 0");   // no parent to read from
            var from = $"FROM {PhysicalNaming.FullTableName(sourceTableId)} lk WHERE lk.Id = {ChildAlias}.{PhysicalNaming.ColumnName(refFid)} AND lk.IsDeleted = 0";
            var start = $"lk.{PhysicalNaming.ColumnName(sourceFid)}";
            var end = $"lk.{PhysicalNaming.EndColumnName(sourceFid)}";
            return ($"(SELECT {start} AS [start], {end} AS [end] {from} FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)",
                $"EXISTS (SELECT 1 {from} AND ({start} IS NOT NULL OR {end} IS NOT NULL))");
        }
        return null;
    }

    /// <summary>A summary query's value for a child Lookup field: the parent column it pulls down,
    /// read with a correlated subquery through the child's reference column (the child is aliased
    /// <see cref="ChildAlias"/>) — the same value the record read projects, a deleted parent giving
    /// NULL. Null when the lookup's settings are incomplete.</summary>
    internal static string? LookupColumnExpr(AppField lookup, string rowAlias, IReadOnlyDictionary<long, AppField> fieldLookup)
    {
        var s = SummaryLookupSources.Settings(lookup);
        if (s is not { SourceTableId: long sourceTableId, ReferenceFid: int refFid, SourceFid: int sourceFid }) return null;
        // An unlinked reference column is plain data, not a parent row Id: the lookup has no value (and comparing it to
        // lk.Id would fail on a text column), typed as the lookup so a sort or comparison on it still compiles.
        if (IsUnlinkedReference(fieldLookup, refFid))
            return $"CAST(NULL AS {MaterializeRules.ProjectedSqlType(lookup) ?? "NVARCHAR(MAX)"})";
        var sourceCol = sourceFid switch
        {
            1 => "CreatedOn", 2 => "ModifiedOn", 3 => "Id", 4 => "CreatedBy", 5 => "ModifiedBy",
            _ => PhysicalNaming.ColumnName(sourceFid),
        };
        var value = string.IsNullOrWhiteSpace(s.SourceSubField)
            ? $"lk.{sourceCol}"
            : $"JSON_VALUE(lk.{sourceCol}, '$.{SafeJsonKey(s.SourceSubField)}')";
        return $"(SELECT {value} FROM {PhysicalNaming.FullTableName(sourceTableId)} lk "
             + $"WHERE lk.Id = {rowAlias}.{PhysicalNaming.ColumnName(refFid)} AND lk.IsDeleted = 0)";
    }

    private static bool IsLookupThroughUnlinkedReference(AppField field, IReadOnlyDictionary<long, AppField> fieldLookup) =>
        SummaryLookupSources.Settings(field) is { ReferenceFid: int refFid } && IsUnlinkedReference(fieldLookup, refFid);

    /// <summary>True when the reference field is known (in <paramref name="fieldLookup"/>) and no longer a linked Reference.
    /// Without a lookup, or without that field in it, the caller has said nothing about the type: assume linked. The lookup is keyed
    /// by row Id as well as Fid, so the hit must really be the field with that Fid (another field's Id can equal it).</summary>
    private static bool IsUnlinkedReference(IReadOnlyDictionary<long, AppField>? fieldLookup, int referenceFid) =>
        fieldLookup is not null && fieldLookup.TryGetValue(referenceFid, out var field) && field.Fid == referenceFid
        && !ReferenceLinkState.IsLinked(field);

    private static string SafeJsonKey(string key) => System.Text.RegularExpressions.Regex.Replace(key, "[^a-zA-Z0-9_]", "");

    public async Task<IReadOnlyDictionary<long, object?>> GetColumnValuesByIdsAsync(
        AppTable table, string columnName, IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var result = new Dictionary<long, object?>();
        if (ids.Count == 0) return result;

        var sql = $"""
            SELECT Id, {columnName} AS KeyColumnValue
            FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE IsDeleted = 0 AND Id IN @ids
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync(new CommandDefinition(sql, new { ids }, cancellationToken: ct));
        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        foreach (var row in rows)
        {
            var dict = (IDictionary<string, object>)row;
            if (dict.TryGetValue("Id", out var idVal) && idVal is not null)
            {
                var val = dict.TryGetValue("KeyColumnValue", out var v) && v != DBNull.Value ? v : null;
                if (val is string str && enc.IsActive)
                {
                    val = await enc.DecryptValueAsync(str, ct);
                }
                result[Convert.ToInt64(idVal)] = val;
            }
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<object, long>> GetIdsByColumnValuesAsync(
        AppTable table, string columnName, IReadOnlyCollection<object> values, CancellationToken ct = default)
    {
        var result = new Dictionary<object, long>();
        if (values.Count == 0) return result;

        // Compare native-typed values directly (no string cast) to avoid any SQL-vs-.NET formatting
        // mismatch for DECIMAL/DATE columns.
        var sql = $"""
            SELECT Id, {columnName} AS KeyColumnValue
            FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE IsDeleted = 0 AND {columnName} IN @values
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync(new CommandDefinition(sql, new { values }, cancellationToken: ct));
        foreach (var row in rows)
        {
            var dict = (IDictionary<string, object>)row;
            if (dict.TryGetValue("KeyColumnValue", out var kv) && kv is not null && kv != DBNull.Value
                && dict.TryGetValue("Id", out var idVal) && idVal is not null)
                result[kv] = Convert.ToInt64(idVal);
        }

        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        if (enc.IsActive && result.Count < values.Count)
        {
            var valueSet = new HashSet<string>(values.Select(v => v?.ToString()?.Trim()).Where(s => !string.IsNullOrEmpty(s))!, StringComparer.OrdinalIgnoreCase);
            var scanSql = $"""
                SELECT Id, {columnName} AS KeyColumnValue
                FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0 AND {columnName} IS NOT NULL
                """;
            var scanRows = await connection.QueryAsync(new CommandDefinition(scanSql, cancellationToken: ct));
            foreach (var r in scanRows)
            {
                var d = (IDictionary<string, object>)r;
                if (d.TryGetValue("KeyColumnValue", out var cv) && cv is string cipherStr && cipherStr.Length >= 40 && !cipherStr.Contains(' ')
                    && d.TryGetValue("Id", out var idV) && idV is not null)
                {
                    try
                    {
                        var decrypted = await enc.DecryptValueAsync(cipherStr, ct);
                        if (!string.IsNullOrEmpty(decrypted) && valueSet.Contains(decrypted.Trim()))
                        {
                            result[decrypted] = Convert.ToInt64(idV);
                            result[decrypted.Trim()] = Convert.ToInt64(idV);
                        }
                    }
                    catch { }
                }
            }
        }

        return result;
    }

    private static bool IsComputedLabel(AppField field)
        => field.Fid.HasValue && PhysicalNaming.IsComputedTypeCode(field.TypeCode);

    /// <summary>SELECT-list expression for a picker label: the field's column, or a NULL
    /// placeholder for a computed field the caller fills in after projection.</summary>
    private static string SelectLabelExpr(AppField field)
        => IsComputedLabel(field) ? "CAST(NULL AS NVARCHAR(400))" : LabelColumnExpr(field);

    private static string LabelColumnExpr(AppField? labelField)
    {
        if (labelField is null) return "CAST(Id AS NVARCHAR(400))";

        // Computed fields (Formula/Lookup/Summary/ReportLink) have no physical SQL column.
        // If one somehow reaches here, fall back to the record Id rather than generating an
        // invalid column reference that would crash the query with "Invalid column name 'f_N'".
        if (!labelField.Fid.HasValue || PhysicalNaming.IsComputedTypeCode(labelField.TypeCode))
            return "CAST(Id AS NVARCHAR(400))";

        var col = labelField.IsSystem && !string.IsNullOrEmpty(labelField.PhysicalColumnName)
            ? labelField.PhysicalColumnName!
            : PhysicalNaming.ColumnName(labelField.Fid.Value);
        return $"CAST({col} AS NVARCHAR(400))";
    }

    /// <summary>True when <paramref name="field"/>'s physical column was encrypted at write time
    /// and therefore must be decrypted before surfacing its value to the caller. Mirrors the
    /// <c>FieldsToEncrypt</c> predicate inside <see cref="Services.FieldEncryptionContext"/>.</summary>
    private static bool NeedsDecrypt(Services.FieldEncryptionContext enc, AppField? field)
        => field is not null && field.Fid.HasValue && !field.IsSystem
           && !PhysicalNaming.IsEncryptionExemptTypeCode(field.TypeCode)
           && (enc.IsAppEncrypted || field.IsEncrypted);

    public async Task<IReadOnlyDictionary<string, object?>> GetByPublicIdAsync(
        AppTable table, IReadOnlyList<AppField> fields, Guid publicId, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var fieldCols = BuildFieldColumnList(fields);
        var sql = $"""
            SELECT Id, PublicId, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{fieldCols}
            FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE PublicId = @publicId AND IsDeleted = 0
            """;

        // Same self-deadlock risk as HasValueDuplicateAsync: a pipeline action step running mid-
        // transaction (e.g. Update Record / File Upload steps in PipelineEngine) calls this as
        // ApplyAsync's "load current row" fallback. A second connection here would block on locks
        // the caller's own still-open transaction already holds on this table.
        if (transaction is not null)
        {
            var txRow = await transaction.Connection!.QuerySingleOrDefaultAsync(
                new CommandDefinition(sql, new { publicId }, transaction, cancellationToken: ct));
            if (txRow is null) throw new NotFoundException("Record", publicId);

            var txDict = ToDictionary(txRow);
            var txEnc = await GetEncryptionContextAsync(transaction.Connection!, table.AppId, transaction, ct);
            await txEnc.DecryptRowAsync((System.Collections.Generic.IDictionary<string, object?>)txDict, fields, ct);
            return txDict;
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync(
            new CommandDefinition(sql, new { publicId }, cancellationToken: ct));

        if (row is null) throw new NotFoundException("Record", publicId);

        var dict = ToDictionary(row);
        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        await enc.DecryptRowAsync((System.Collections.Generic.IDictionary<string, object?>)dict, fields, ct);

        return dict;
    }

    public async Task<long> GetNextRecordIdAsync(AppTable table, CancellationToken ct = default)
    {
        // sys.identity_columns.last_value is the last id ever handed out (NULL before the first insert).
        const string sql = "SELECT ISNULL(CAST(ic.last_value AS BIGINT), 0) + 1 FROM sys.identity_columns ic WHERE ic.object_id = OBJECT_ID(@name)";
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(sql, new { name = PhysicalNaming.FullTableName(table.Id) }, cancellationToken: ct)) ?? 1;
    }

    public async Task<DateTime?> GetLastRecordChangeAsync(AppTable table, CancellationToken ct = default)
    {
        var name = PhysicalNaming.FullTableName(table.Id);
        var sql = $@"
            SELECT MAX(v) FROM (VALUES
                ((SELECT MAX(ModifiedOn) FROM {name} WHERE IsDeleted = 0 AND ModifiedOn IS NOT NULL)),
                ((SELECT MAX(CreatedOn) FROM {name} WHERE IsDeleted = 0))) AS x(v)";
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<DateTime?>(new CommandDefinition(sql, cancellationToken: ct));
    }

    public async Task<long> GetRecordIdByPublicIdAsync(AppTable table, Guid publicId, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var sql = $"SELECT Id FROM {PhysicalNaming.FullTableName(table.Id)} WHERE PublicId = @publicId";
        if (transaction is not null)
        {
            return await transaction.Connection!.QuerySingleAsync<long>(new CommandDefinition(sql, new { publicId }, transaction, cancellationToken: ct));
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleAsync<long>(new CommandDefinition(sql, new { publicId }, cancellationToken: ct));
    }

    public async Task<Guid?> FindPublicIdByRecordIdAsync(AppTable table, long recordId, CancellationToken ct = default)
    {
        var sql = $"SELECT PublicId FROM {PhysicalNaming.FullTableName(table.Id)} WHERE Id = @recordId AND IsDeleted = 0";
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(sql, new { recordId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyDictionary<Guid, long>> GetRecordIdsByPublicIdsAsync(AppTable table,IReadOnlyCollection<Guid> publicIds, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var sql = $"SELECT PublicId, Id FROM {PhysicalNaming.FullTableName(table.Id)} WHERE PublicId IN @publicIds";
        if (transaction is not null)
        {
            var rows = await transaction.Connection!.QueryAsync<(Guid PublicId, long Id)>(new CommandDefinition(sql, new { publicIds }, transaction, cancellationToken: ct));
            return rows.ToDictionary(x => x.PublicId, x => x.Id);
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var resRows = await connection.QueryAsync<(Guid PublicId, long Id)>(new CommandDefinition(sql, new { publicIds }, cancellationToken: ct));
        return resRows.ToDictionary(x => x.PublicId, x => x.Id);
    }

    /// <summary>Runs a single INSERT/UPDATE, translating a unique-index violation into a clean
    /// <see cref="ConflictException"/> instead of letting the raw SqlException reach
    /// ExceptionHandlingMiddleware's generic 500 fallback. This is a backstop for the rare race
    /// where two concurrent writes slip past RecordConstraintValidator's SELECT-then-write
    /// uniqueness pre-check (not atomic with the following INSERT/UPDATE) and both hit the
    /// physical filtered unique index (see SchemaEngineService.SetUniqueAsync) at once — the
    /// normal case (a single write colliding with existing data) is already caught earlier and
    /// reported with a specific field name by RecordConstraintValidator, so this message stays
    /// generic rather than trying to parse the field back out of SQL Server's (locale-dependent)
    /// error text.</summary>
    private static async Task<T> ExecuteTranslatingUniqueViolationsAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new ConflictException(
                "This value conflicts with an existing record — a unique field's value is already in use. Please try again.");
        }
    }

    public async Task<long> GetActiveRecordIdByPublicIdAsync(AppTable table, Guid publicId, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var sql = $"SELECT Id FROM {PhysicalNaming.FullTableName(table.Id)} WHERE PublicId = @publicId AND IsDeleted = 0";
        if (transaction is not null)
        {
            return await transaction.Connection!.QuerySingleAsync<long>(new CommandDefinition(sql, new { publicId }, transaction, cancellationToken: ct));
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleAsync<long>(new CommandDefinition(sql, new { publicId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyDictionary<Guid, long>> GetActiveRecordIdsByPublicIdsAsync(AppTable table, IReadOnlyCollection<Guid> publicIds, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var sql = $"SELECT PublicId, Id FROM {PhysicalNaming.FullTableName(table.Id)} WHERE PublicId IN @publicIds AND IsDeleted = 0";
        if (transaction is not null)
        {
            var rows = await transaction.Connection!.QueryAsync<(Guid PublicId, long Id)>(new CommandDefinition(sql, new { publicIds }, transaction, cancellationToken: ct));
            return rows.ToDictionary(x => x.PublicId, x => x.Id);
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var resRows = await connection.QueryAsync<(Guid PublicId, long Id)>(new CommandDefinition(sql, new { publicIds }, cancellationToken: ct));
        return resRows.ToDictionary(x => x.PublicId, x => x.Id);
    }

    /// <summary>
    /// Records the index changes durably. With the record write's transaction the rows commit or roll back together with it, so a change
    /// can never be saved without its row; the relay and the indexer's acknowledgement take it from there.
    /// </summary>
    private Task RecordSearchChangesAsync(IReadOnlyCollection<PowerBase.Application.Common.Models.SearchIndexMessage> changes, IDbTransaction? transaction, CancellationToken ct) =>
        _outbox == null ? Task.CompletedTask : _outbox.AddAsync(changes, transaction, ct);

    /// <summary>
    /// Records the stored-column work durably, in the record write's own transaction, then tells the compute queue once that write has
    /// committed. One row per changed record; a write that touches more than <see cref="ComputeOutboxPlanner.TableWideThreshold"/>
    /// records becomes ONE table-wide row. The API never computes anything here: the worker does. A no-op while the feature is off for
    /// the tenant, so a switched-off tenant behaves (and writes SQL) exactly as before.
    /// </summary>
    private async Task RecordComputeChangesAsync(IReadOnlyCollection<ComputeChange> changes, IDbTransaction? transaction, CancellationToken ct)
    {
        if (_computeOutbox == null || changes.Count == 0) return;
        var planned = ComputeOutboxPlanner.CollapseLargeBatch(changes);
        if (!await _computeOutbox.AddAsync(planned, transaction, ct) || _computePublisher == null) return;

        var messages = ComputeOutboxPlanner.ToMessages(QueryContext.TenantId, planned.Select(c => new ComputeOutboxEntry(0, c.TableId, 0)));
        var publisher = _computePublisher;
        // The outbox row is the durable record, so (as for search) a write in someone else's transaction publishes nothing here: the
        // relay does once the row is due.
        SendWhenCommitted(transaction, hasOutbox: true, _services?.GetService<ITenantUnitOfWork>(), () => publisher.PublishBatchAsync(messages, default));
    }

    private Task<bool> ComputeEnabledAsync(CancellationToken ct) =>
        _computeOutbox == null ? Task.FromResult(false) : _computeOutbox.IsEnabledAsync(ct);

    /// <summary>
    /// Sends a write's index message(s) once the write is committed, for a caller that did not take them to send itself. The indexer
    /// reads the record from the database, so a message sent while the caller's transaction is still open would find the record as it
    /// was (or not at all), and a rolled-back write must not reach the index. Without a transaction the write has committed already:
    /// sent now. In the request's unit of work: sent right after it commits, and not at all if it rolls back. In any other transaction
    /// there is no telling when it commits: nothing is sent here, and the outbox row written in that same transaction is re-published by
    /// the relay once it is due (only without an outbox, which has nothing to re-publish, is it sent now, as it always was).
    /// </summary>
    private void SendWhenCommitted(IDbTransaction? transaction, Func<Task> send) =>
        SendWhenCommitted(transaction, _outbox != null, _services?.GetService<ITenantUnitOfWork>(), send);

    internal static void SendWhenCommitted(IDbTransaction? transaction, bool hasOutbox, ITenantUnitOfWork? requestUnitOfWork, Func<Task> send)
    {
        if (transaction == null || !hasOutbox)
        {
            Send(send);
            return;
        }
        if (requestUnitOfWork is UOW.TriggerPublishingTenantUnitOfWork uow && ReferenceEquals(uow.Transaction, transaction))
            uow.RegisterPostCommitAction(() => { Send(send); return Task.CompletedTask; });
    }

    /// <summary>Fire and forget, as every write path sends: indexing is not a condition of the save. A failed send is logged by the
    /// publisher, and the outbox row brings the change in later.</summary>
    private static void Send(Func<Task> send)
    {
        try
        {
            _ = send().ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch
        {
            // A publisher that fails before returning its task: same as a failed send.
        }
    }

    public async Task<Guid> CreateAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyDictionary<long, object?> values, IDbTransaction? transaction = null, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null)
    {
        var uniqueFormulas = await UniqueFormulasAsync(fields, ct);
        if (uniqueFormulas.Count > 0 && transaction is null)
            return await InOwnTransactionAsync((tx, onMessage) => CreateAsync(table, fields, values, tx, ct, onMessage), onIndexMessageCreated, ct);

        var relevantFields = fields.Where(f => f.Fid.HasValue && values.ContainsKey((long)f.Fid.Value) && !PhysicalNaming.IsComputedTypeCode(f.TypeCode)).ToList();

        // Build the SQL shape first (column names only, no values yet)
        string sql;
        var colParts = new List<string>();
        var paramParts = new List<string>();
        if (relevantFields.Count > 0)
        {
            foreach (var f in relevantFields)
            {
                var col = PhysicalNaming.ColumnName(f.Fid!.Value);
                if (PhysicalNaming.IsRangeTypeCode(f.TypeCode))
                {
                    var endCol = PhysicalNaming.EndColumnName(f.Fid!.Value);
                    colParts.Add(col);    paramParts.Add($"@{col}");
                    colParts.Add(endCol); paramParts.Add($"@{endCol}");
                }
                else
                {
                    colParts.Add(col); paramParts.Add($"@{col}");
                }
            }
            sql = $"""
                INSERT INTO {PhysicalNaming.FullTableName(table.Id)} (CreatedBy, {string.Join(", ", colParts)})
                OUTPUT INSERTED.PublicId
                VALUES (@createdBy, {string.Join(", ", paramParts)})
                """;
        }
        else
        {
            sql = $"""
                INSERT INTO {PhysicalNaming.FullTableName(table.Id)} (CreatedBy)
                OUTPUT INSERTED.PublicId
                VALUES (@createdBy)
                """;
        }


        // Encrypt flagged field values (no-op if app is not encrypted)
        Services.FieldEncryptionContext enc;
        IReadOnlyDictionary<long, object?> encryptedValues;
        if (transaction is not null)
        {
            enc = await GetEncryptionContextAsync(transaction.Connection!, table.AppId, transaction, ct);
            if (!enc.IsActive && (enc.IsAppEncrypted || relevantFields.Any(f => f.IsEncrypted)))
            {
                await enc.EnsureDekAsync(transaction.Connection!, transaction, ct);
            }
            values = enc.ToInstants(fields, values);
            encryptedValues = await enc.EncryptValuesAsync(fields, values, ct);
        }
        else
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
            if (!enc.IsActive && (enc.IsAppEncrypted || relevantFields.Any(f => f.IsEncrypted)))
            {
                await using var tenantConn = await ConnectionFactory.CreateAsync(ct);
                await enc.EnsureDekAsync(tenantConn, null, ct);
            }
            values = enc.ToInstants(fields, values);
            encryptedValues = await enc.EncryptValuesAsync(fields, values, ct);
        }

        // Build parameters using encrypted values
        var parameters = new DynamicParameters();
        parameters.Add("createdBy", QueryContext.UserId);
        foreach (var f in relevantFields)
        {
            var col = PhysicalNaming.ColumnName(f.Fid!.Value);
            if (PhysicalNaming.IsRangeTypeCode(f.TypeCode))
            {
                var endCol = PhysicalNaming.EndColumnName(f.Fid!.Value);
                var (startVal, endVal) = SplitRangeValue(encryptedValues.TryGetValue((long)f.Fid.Value, out var rv) ? rv : values[(long)f.Fid.Value]);
                parameters.Add(col, startVal);
                parameters.Add(endCol, endVal);
            }
            else
            {
                var raw = values.TryGetValue((long)f.Fid.Value, out var rv2) ? rv2 : null;
                parameters.Add(col, IsBlankForNonTextField(f, raw)
                    ? null
                    : (encryptedValues.TryGetValue((long)f.Fid.Value, out var ev) ? ev : raw));
            }
        }

        Guid insertedPublicId;
        if (transaction is not null)
        {
            insertedPublicId = await ExecuteTranslatingUniqueViolationsAsync(() =>
                transaction.Connection!.ExecuteScalarAsync<Guid>(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct)));
        }
        else
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            insertedPublicId = await ExecuteTranslatingUniqueViolationsAsync(() =>
                connection.ExecuteScalarAsync<Guid>(new CommandDefinition(sql, parameters, cancellationToken: ct)));
        }
        if (uniqueFormulas.Count > 0)
            await ApplyUniqueFormulasAsync(table, fields, uniqueFormulas, "PublicId = @pid", new { pid = insertedPublicId }, transaction!, ct);

        // Push searchable/filterable fields to Azure AI Search (using ORIGINAL plaintext values)
        var searchableValues = fields
            .Where(f => (f.IsSearchable || f.IsFilterable) && f.Fid.HasValue && values.ContainsKey((long)f.Fid.Value))
            .ToDictionary(f => f.Fid!.Value.ToString(), f => values[(long)f.Fid.Value]);

        var msg = new PowerBase.Application.Common.Models.SearchIndexMessage
        {
            Action = PowerBase.Application.Common.Models.IndexAction.Upsert,
            TenantId = QueryContext.TenantId,
            AppId = table.AppId,
            TableId = table.Id,
            RecordPublicId = insertedPublicId,
            Payload = searchableValues.Count > 0 ? searchableValues : null
        };

        await RecordSearchChangesAsync([msg], transaction, ct);
        if (onIndexMessageCreated != null)
        {
            onIndexMessageCreated(msg);
        }
        else
        {
            SendWhenCommitted(transaction, () => _messagePublisher.PublishPriorityAsync(msg, default));
        }

        await RecordComputeChangesAsync(
            [new ComputeChange(table.Id, ComputeChangeReason.Create, RecordPublicId: insertedPublicId,
                ChangedFids: relevantFields.Select(f => f.Fid!.Value).ToList())],
            transaction, ct);

        return insertedPublicId;
    }

    public async Task<IReadOnlyList<Guid>> CreateManyAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<IReadOnlyDictionary<long, object?>> rows,
        IDbTransaction transaction, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null,
        bool isPriority = false)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var publicIds = new Guid[rows.Count];
        if (rows.Count == 0) return publicIds;
        var connection = transaction.Connection!;

        // One encryption context (and one key lookup) for the whole batch, instead of one per record.
        var enc = await GetEncryptionContextAsync(connection, table.AppId, transaction, ct);
        if (!enc.IsActive && (enc.IsAppEncrypted || fields.Any(f => f.IsEncrypted)))
            await enc.EnsureDekAsync(connection, transaction, ct);
        // Date & Time values read as UTC instants in the app's zone, once for every row (search payloads below use these too).
        rows = rows.Select(r => enc.ToInstants(fields, r)).ToList();

        // Rows that write the same columns share one INSERT shape; a row that writes a different set of columns goes in another group.
        var groups = new Dictionary<string, (List<AppField> Fields, List<int> Rows)>(StringComparer.Ordinal);
        for (var r = 0; r < rows.Count; r++)
        {
            var relevant = fields.Where(f => f.Fid.HasValue && rows[r].ContainsKey((long)f.Fid.Value) && !PhysicalNaming.IsComputedTypeCode(f.TypeCode)).ToList();
            var key = string.Join(",", relevant.Select(f => f.Fid!.Value));
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = (relevant, new List<int>());
            group.Rows.Add(r);
            publicIds[r] = Guid.NewGuid();
        }

        const int maxParameters = 2000;
        foreach (var (relevant, rowIndexes) in groups.Values)
        {
            var columns = new List<string>();
            foreach (var f in relevant)
            {
                columns.Add(PhysicalNaming.ColumnName(f.Fid!.Value));
                if (PhysicalNaming.IsRangeTypeCode(f.TypeCode)) columns.Add(PhysicalNaming.EndColumnName(f.Fid!.Value));
            }
            var perRow = columns.Count + 1;                    // the columns + PublicId
            var rowsPerStatement = Math.Max(1, Math.Min(1000, (maxParameters - 1) / perRow));
            foreach (var chunk in rowIndexes.Chunk(rowsPerStatement))
            {
                var parameters = new BulkParameters();
                parameters.Add("createdBy", QueryContext.UserId);
                var tuples = new List<string>(chunk.Length);
                for (var n = 0; n < chunk.Length; n++)
                {
                    var r = chunk[n];
                    var values = rows[r];
                    var encryptedValues = await enc.EncryptValuesAsync(fields, values, ct);
                    var names = new List<string> { $"@id{n}", "@createdBy" };
                    parameters.Add($"id{n}", publicIds[r]);
                    foreach (var f in relevant)
                    {
                        var fid = (long)f.Fid!.Value;
                        var col = PhysicalNaming.ColumnName(f.Fid!.Value);
                        if (PhysicalNaming.IsRangeTypeCode(f.TypeCode))
                        {
                            var endCol = PhysicalNaming.EndColumnName(f.Fid!.Value);
                            var (startVal, endVal) = SplitRangeValue(encryptedValues.TryGetValue(fid, out var rv) ? rv : values[fid]);
                            parameters.Add($"{col}_{n}", startVal);
                            parameters.Add($"{endCol}_{n}", endVal);
                            names.Add($"@{col}_{n}");
                            names.Add($"@{endCol}_{n}");
                        }
                        else
                        {
                            var raw = values.TryGetValue(fid, out var rv2) ? rv2 : null;
                            parameters.Add($"{col}_{n}", IsBlankForNonTextField(f, raw)
                                ? null
                                : (encryptedValues.TryGetValue(fid, out var ev) ? ev : raw));
                            names.Add($"@{col}_{n}");
                        }
                    }
                    tuples.Add("(" + string.Join(", ", names) + ")");
                }
                var sql = $"INSERT INTO {PhysicalNaming.FullTableName(table.Id)} (PublicId, CreatedBy{string.Concat(columns.Select(c => ", " + c))}) VALUES {string.Join(", ", tuples)}";
                await ExecuteTranslatingUniqueViolationsAsync(() =>
                    connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct)));
            }
        }

        var uniqueFormulas = await UniqueFormulasAsync(fields, ct);
        if (uniqueFormulas.Count > 0)
            await ApplyUniqueFormulasAsync(table, fields, uniqueFormulas, "PublicId IN (SELECT CAST(k AS UNIQUEIDENTIFIER) FROM OPENJSON(@ids) WITH (k NVARCHAR(36) '$'))",
                new { ids = JsonSerializer.Serialize(publicIds) }, transaction, ct);

        // Search-index messages carry the ORIGINAL plaintext values, like CreateAsync.
        var messages = new List<PowerBase.Application.Common.Models.SearchIndexMessage>(rows.Count);
        var searchable = fields.Where(f => (f.IsSearchable || f.IsFilterable) && f.Fid.HasValue).ToList();
        for (var r = 0; r < rows.Count; r++)
        {
            var payload = searchable
                .Where(f => rows[r].ContainsKey((long)f.Fid!.Value))
                .ToDictionary(f => f.Fid!.Value.ToString(), f => rows[r][(long)f.Fid!.Value]);
            messages.Add(new PowerBase.Application.Common.Models.SearchIndexMessage
            {
                Action = PowerBase.Application.Common.Models.IndexAction.Upsert,
                TenantId = QueryContext.TenantId,
                AppId = table.AppId,
                TableId = table.Id,
                RecordPublicId = publicIds[r],
                Payload = payload.Count > 0 ? payload : null
            });
        }
        await RecordSearchChangesAsync(messages, transaction, ct);
        if (onIndexMessageCreated != null)
            foreach (var msg in messages) onIndexMessageCreated(msg);
        else if (isPriority || messages.Count <= 100)
            SendWhenCommitted(transaction, () => _messagePublisher.PublishPriorityBatchAsync(messages, default));
        else
            SendWhenCommitted(transaction, () => _messagePublisher.PublishBatchAsync(messages, default));

        if (await ComputeEnabledAsync(ct))
        {
            var computeChanges = new List<ComputeChange>(rows.Count);
            for (var r = 0; r < rows.Count; r++)
            {
                var rowValues = rows[r];
                computeChanges.Add(new ComputeChange(table.Id, ComputeChangeReason.Create, RecordPublicId: publicIds[r],
                    ChangedFids: fields.Where(f => f.Fid.HasValue && rowValues.ContainsKey((long)f.Fid.Value) && !PhysicalNaming.IsComputedTypeCode(f.TypeCode))
                        .Select(f => f.Fid!.Value).ToList()));
            }
            await RecordComputeChangesAsync(computeChanges, transaction, ct);
        }

        return publicIds;
    }

    public async Task<IReadOnlyList<(object? Value, Guid PublicId)>> FindRecordsByFieldValuesAsync(
        AppTable table, AppField field, IReadOnlyCollection<object> keys, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var found = new List<(object? Value, Guid PublicId)>();
        if (keys.Count == 0) return found;
        var col = field.IsSystem && !string.IsNullOrEmpty(field.PhysicalColumnName) ? field.PhysicalColumnName! : PhysicalNaming.ColumnName(field.Fid!.Value);
        IDbConnection? own = null;
        try
        {
            var connection = transaction?.Connection ?? (own = await ConnectionFactory.CreateAsync(ct));
            foreach (var chunk in keys.Chunk(1000))
            {
                var parameters = new DynamicParameters();
                var names = new string[chunk.Length];
                for (var i = 0; i < chunk.Length; i++) { names[i] = "@k" + i; parameters.Add("k" + i, chunk[i]); }
                var sql = $"SELECT {col} AS [Value], PublicId FROM {PhysicalNaming.FullTableName(table.Id)} WHERE IsDeleted = 0 AND {col} IN ({string.Join(",", names)})";
                var rows = await connection.QueryAsync<(object? Value, Guid PublicId)>(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
                found.AddRange(rows);
            }
        }
        finally { own?.Dispose(); }
        return found;
    }

    public async Task UpdateAsync(
        AppTable table, IReadOnlyList<AppField> fields, Guid publicId,
        IReadOnlyDictionary<long, object?> values, IDbTransaction? transaction = null, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null)
    {
        var uniqueFormulas = await UniqueFormulasAsync(fields, ct);
        if (uniqueFormulas.Count > 0 && transaction is null)
        {
            await InOwnTransactionAsync<bool>(async (tx, onMessage) => { await UpdateAsync(table, fields, publicId, values, tx, ct, onMessage); return true; }, onIndexMessageCreated, ct);
            return;
        }

        var relevantFields = fields.Where(f => f.Fid.HasValue && values.ContainsKey((long)f.Fid.Value) && !PhysicalNaming.IsComputedTypeCode(f.TypeCode)).ToList();
        if (relevantFields.Count == 0) return;

        Services.FieldEncryptionContext enc;
        IReadOnlyDictionary<long, object?> encryptedValues;
        
        if (transaction is not null)
        {
            enc = await GetEncryptionContextAsync(transaction.Connection!, table.AppId, transaction, ct);
            if (!enc.IsActive && (enc.IsAppEncrypted || relevantFields.Any(f => f.IsEncrypted)))
            {
                await enc.EnsureDekAsync(transaction.Connection!, transaction, ct);
            }
            values = enc.ToInstants(fields, values);
            encryptedValues = await enc.EncryptValuesAsync(fields, values, ct);
        }
        else
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
            if (!enc.IsActive && (enc.IsAppEncrypted || relevantFields.Any(f => f.IsEncrypted)))
            {
                await using var tenantConn = await ConnectionFactory.CreateAsync(ct);
                await enc.EnsureDekAsync(tenantConn, null, ct);
            }
            values = enc.ToInstants(fields, values);
            encryptedValues = await enc.EncryptValuesAsync(fields, values, ct);
        }

        // Build set-clause parameters with potentially-encrypted values
        var parameters = new DynamicParameters();
        parameters.Add("publicId", publicId);
        parameters.Add("modifiedBy", QueryContext.UserId);
        var setClauses = new List<string>();
        
        foreach (var f in relevantFields)
        {
            var col = PhysicalNaming.ColumnName(f.Fid!.Value);
            var valToBind = encryptedValues.TryGetValue((long)f.Fid.Value, out var ev) ? ev : values[(long)f.Fid.Value];
            
            if (PhysicalNaming.IsRangeTypeCode(f.TypeCode))
            {
                var endCol = PhysicalNaming.EndColumnName(f.Fid!.Value);
                var (startVal, endVal) = SplitRangeValue(valToBind);
                setClauses.Add($"{col} = @{col}"); parameters.Add(col, startVal);
                setClauses.Add($"{endCol} = @{endCol}"); parameters.Add(endCol, endVal);
            }
            else
            {
                setClauses.Add($"{col} = @{col}");
                parameters.Add(col, IsBlankForNonTextField(f, values[(long)f.Fid.Value]) ? null : valToBind);
            }
        }

        // Stored-column capture only: when a Reference field is written, the row's OLD parent comes back from the UPDATE itself
        // (OUTPUT deleted.f_ref, no extra read) so the old parent's Summary can be recomputed too. Untouched while the feature is off.
        var refFids = await ComputeEnabledAsync(ct)
            ? relevantFields.Where(f => f.TypeCode == "Reference").Select(f => f.Fid!.Value).ToList()
            : new List<int>();
        var updateSql = BuildUpdateByPublicIdSql(PhysicalNaming.FullTableName(table.Id), setClauses, refFids);
        IReadOnlyDictionary<int, long?>? oldRefs = null;

        async Task<int> RunUpdateAsync(IDbConnection conn, IDbTransaction? tx)
        {
            if (refFids.Count == 0)
                return await ExecuteTranslatingUniqueViolationsAsync(() =>
                    conn.ExecuteAsync(new CommandDefinition(updateSql, parameters, tx, cancellationToken: ct)));

            var changed = (await ExecuteTranslatingUniqueViolationsAsync(() =>
                conn.QueryAsync(new CommandDefinition(updateSql, parameters, tx, cancellationToken: ct)))).ToList();
            if (changed.Count > 0) oldRefs = ReadOldRefs(changed[0], refFids);
            return changed.Count;
        }

        if (transaction is not null)
        {
            var affectedTx = await RunUpdateAsync(transaction.Connection!, transaction);
            if (affectedTx == 0) throw new NotFoundException("Record", publicId);
        }
        else
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var affected = await RunUpdateAsync(connection, null);
            if (affected == 0) throw new NotFoundException("Record", publicId);
        }
        if (uniqueFormulas.Count > 0)
            await ApplyUniqueFormulasAsync(table, fields, uniqueFormulas, "PublicId = @pid", new { pid = publicId }, transaction!, ct);


        // Update Azure AI Search with searchable/filterable fields (using ORIGINAL plaintext values)
        var searchableValues = fields
            .Where(f => (f.IsSearchable || f.IsFilterable) && f.Fid.HasValue && values.ContainsKey((long)f.Fid.Value))
            .ToDictionary(f => f.Fid!.Value.ToString(), f => values[(long)f.Fid.Value]);

        var msg = new PowerBase.Application.Common.Models.SearchIndexMessage
        {
            Action = PowerBase.Application.Common.Models.IndexAction.Upsert,
            TenantId = QueryContext.TenantId,
            AppId = table.AppId,
            TableId = table.Id,
            RecordPublicId = publicId,
            Payload = searchableValues.Count > 0 ? searchableValues : null
        };

        await RecordSearchChangesAsync([msg], transaction, ct);
        if (onIndexMessageCreated != null)
        {
            onIndexMessageCreated(msg);
        }
        else
        {
            SendWhenCommitted(transaction, () => _messagePublisher.PublishAsync(msg, default));
        }

        await RecordComputeChangesAsync(
            [new ComputeChange(table.Id, ComputeChangeReason.Update, RecordPublicId: publicId,
                ChangedFids: relevantFields.Select(f => f.Fid!.Value).ToList(), OldRefs: oldRefs)],
            transaction, ct);
    }

    /// <summary>
    /// The single-record UPDATE of <see cref="UpdateAsync"/>. With <paramref name="oldRefFids"/> it also returns the row's old Reference
    /// values (<c>OUTPUT deleted.f_N AS f_N</c>), which is how the OLD parent is captured without an extra read. Internal so the unit
    /// tests can check the SQL text.
    /// </summary>
    internal static string BuildUpdateByPublicIdSql(string fullTableName, IReadOnlyCollection<string> setClauses, IReadOnlyCollection<int> oldRefFids)
    {
        var output = oldRefFids.Count == 0
            ? ""
            : "OUTPUT " + string.Join(", ", oldRefFids.Select(fid => $"deleted.{PhysicalNaming.ColumnName(fid)} AS {PhysicalNaming.ColumnName(fid)}")) + Environment.NewLine;
        return $"""
            UPDATE {fullTableName}
            SET {string.Join(", ", setClauses)}, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
            {output}WHERE PublicId = @publicId AND IsDeleted = 0
            """;
    }

    /// <summary>The old parent of each Reference field, from the row an <c>OUTPUT deleted.f_N</c> returned (null = it had no parent).</summary>
    internal static IReadOnlyDictionary<int, long?> ReadOldRefs(object outputRow, IReadOnlyCollection<int> refFids)
    {
        var row = (IDictionary<string, object?>)outputRow;
        var result = new Dictionary<int, long?>(refFids.Count);
        foreach (var fid in refFids)
        {
            row.TryGetValue(PhysicalNaming.ColumnName(fid), out var raw);
            result[fid] = raw is null or DBNull ? null : Convert.ToInt64(raw);
        }
        return result;
    }

    public async Task<int> MassUpdateAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyCollection<long> recordIds,
        IReadOnlyDictionary<long, object?> values, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null, IDbTransaction? transaction = null)
    {
        var relevantFields = fields.Where(f => f.Fid.HasValue && values.ContainsKey((long)f.Fid.Value) && !PhysicalNaming.IsComputedTypeCode(f.TypeCode)).ToList();
        if (relevantFields.Count == 0 || recordIds.Count == 0) return 0;
        var uniqueFormulas = await UniqueFormulasAsync(fields, ct);
        if (uniqueFormulas.Count > 0 && transaction is null)
            return await InOwnTransactionAsync((tx, onMessage) => MassUpdateAsync(table, fields, recordIds, values, ct, onIndexMessageCreated ?? onMessage, tx), onIndexMessageCreated, ct);

        Services.FieldEncryptionContext enc;
        IReadOnlyDictionary<long, object?> encryptedValues;

        await using var ownedConnection = transaction == null ? await ConnectionFactory.CreateAsync(ct) : null;
        var connection = transaction?.Connection ?? ownedConnection
            ?? throw new InvalidOperationException("The mass update transaction has no active connection.");
        enc = await GetEncryptionContextAsync(connection, table.AppId, transaction, ct);
        if (!enc.IsActive && (enc.IsAppEncrypted || relevantFields.Any(f => f.IsEncrypted)))
            await enc.EnsureDekAsync(connection, transaction, ct);
        values = enc.ToInstants(fields, values);
        encryptedValues = await enc.EncryptValuesAsync(fields, values, ct);

        var parameters = new DynamicParameters();
        parameters.Add("ids", recordIds);
        parameters.Add("modifiedBy", QueryContext.UserId);

        var setClauses = new List<string>();
        foreach (var f in relevantFields)
        {
            var col = PhysicalNaming.ColumnName(f.Fid!.Value);
            var valToBind = encryptedValues.TryGetValue((long)f.Fid.Value, out var ev) ? ev : values[(long)f.Fid.Value];
            if (PhysicalNaming.IsRangeTypeCode(f.TypeCode))
            {
                var endCol = PhysicalNaming.EndColumnName(f.Fid!.Value);
                var (startVal, endVal) = SplitRangeValue(valToBind);
                setClauses.Add($"{col} = @{col}"); parameters.Add(col, startVal);
                setClauses.Add($"{endCol} = @{endCol}"); parameters.Add(endCol, endVal);
            }
            else
            {
                setClauses.Add($"{col} = @{col}");
                parameters.Add(col, IsBlankForNonTextField(f, values[(long)f.Fid.Value]) ? null : valToBind);
            }
        }

        // Stored-column capture only (see UpdateAsync): each row's OLD parent comes back from the UPDATE when a Reference field is written.
        var refFids = await ComputeEnabledAsync(ct)
            ? relevantFields.Where(f => f.TypeCode == "Reference").Select(f => f.Fid!.Value).ToList()
            : new List<int>();
        var outputClause = refFids.Count == 0
            ? ""
            : "OUTPUT deleted.Id AS Id, " + string.Join(", ", refFids.Select(fid => $"deleted.{PhysicalNaming.ColumnName(fid)} AS {PhysicalNaming.ColumnName(fid)}")) + Environment.NewLine;

        // Enlist the mutation in the same transaction as its pipeline outbox entries.
        var sql = $"""
            UPDATE {PhysicalNaming.FullTableName(table.Id)}
            SET {string.Join(", ", setClauses)}, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
            {outputClause}WHERE Id IN @ids AND IsDeleted = 0
            """;

        Dictionary<long, IReadOnlyDictionary<int, long?>>? oldRefsById = null;
        int affected;
        if (refFids.Count == 0)
        {
            affected = await ExecuteTranslatingUniqueViolationsAsync(() =>
                connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct)));
        }
        else
        {
            var changedRows = (await ExecuteTranslatingUniqueViolationsAsync(() =>
                connection.QueryAsync(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct)))).Cast<object>().ToList();
            affected = changedRows.Count;
            oldRefsById = new Dictionary<long, IReadOnlyDictionary<int, long?>>(changedRows.Count);
            foreach (object r in changedRows)
                oldRefsById[Convert.ToInt64(((IDictionary<string, object?>)r)["Id"])] = ReadOldRefs(r, refFids);
        }

        if (uniqueFormulas.Count > 0 && affected > 0)
            await ApplyUniqueFormulasAsync(table, fields, uniqueFormulas, "Id IN (SELECT k FROM OPENJSON(@ids) WITH (k BIGINT '$'))",
                new { ids = JsonSerializer.Serialize(recordIds) }, transaction!, ct);

        // GAP #5: Re-index in Azure AI Search after Mass Update
        if (affected > 0 && fields.Any(f => f.IsSearchable || f.IsFilterable))
        {
            var publicIdsSql = $"SELECT PublicId FROM {PhysicalNaming.FullTableName(table.Id)} WHERE Id IN @ids";
            var publicIds = await connection.QueryAsync<Guid>(new CommandDefinition(publicIdsSql, new { ids = recordIds }, transaction, cancellationToken: ct));

            var searchableValues = fields
                .Where(f => (f.IsSearchable || f.IsFilterable) && f.Fid.HasValue && values.ContainsKey((long)f.Fid.Value))
                .ToDictionary(f => f.Fid!.Value.ToString(), f => values[(long)f.Fid.Value]);

            var outboxChanges = new List<PowerBase.Application.Common.Models.SearchIndexMessage>();
            foreach (var pubId in publicIds)
            {
                var msg = new PowerBase.Application.Common.Models.SearchIndexMessage
                {
                    Action = PowerBase.Application.Common.Models.IndexAction.Upsert,
                    TenantId = QueryContext.TenantId,
                    AppId = table.AppId,
                    TableId = table.Id,
                    RecordPublicId = pubId,
                    Payload = searchableValues.Count > 0 ? searchableValues : null
                };

                outboxChanges.Add(msg);

                if (onIndexMessageCreated != null)
                {
                    onIndexMessageCreated(msg);
                }
                else
                {
                    SendWhenCommitted(transaction, () => _messagePublisher.PublishAsync(msg, default));
                }
            }

            await RecordSearchChangesAsync(outboxChanges, transaction, ct);
        }

        if (affected > 0 && await ComputeEnabledAsync(ct))
        {
            var changedFids = relevantFields.Select(f => f.Fid!.Value).ToList();
            var touched = oldRefsById?.Keys.ToList() ?? recordIds.ToList();
            await RecordComputeChangesAsync(
                touched.Select(id => new ComputeChange(table.Id, ComputeChangeReason.MassUpdate, RecordId: id, ChangedFids: changedFids,
                    OldRefs: oldRefsById != null && oldRefsById.TryGetValue(id, out var old) ? old : null)).ToList(),
                transaction, ct);
        }

        return affected;
    }

    public async Task DeleteAsync(AppTable table, Guid publicId, IDbTransaction? transaction = null, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null)
    {
        var sql = $"""
            UPDATE {PhysicalNaming.FullTableName(table.Id)}
            SET IsDeleted = 1, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
            WHERE PublicId = @publicId AND IsDeleted = 0
            """;

        if (transaction is not null)
        {
            var affectedTx = await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(sql, new { publicId, modifiedBy = QueryContext.UserId }, transaction, cancellationToken: ct));
            if (affectedTx == 0) throw new NotFoundException("Record", publicId);
        }
        else
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var affected = await connection.ExecuteAsync(
                new CommandDefinition(sql, new { publicId, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
            if (affected == 0) throw new NotFoundException("Record", publicId);
        }

        // Remove from Azure AI Search
        var msg = new PowerBase.Application.Common.Models.SearchIndexMessage
        {
            Action = PowerBase.Application.Common.Models.IndexAction.Delete,
            TenantId = QueryContext.TenantId,
            AppId = table.AppId,
            TableId = table.Id,
            RecordPublicId = publicId
        };

        await RecordSearchChangesAsync([msg], transaction, ct);
        if (onIndexMessageCreated != null)
        {
            onIndexMessageCreated(msg);
        }
        else
        {
            SendWhenCommitted(transaction, () => _messagePublisher.PublishAsync(msg, default));
        }

        // The row stays (soft delete), so the worker reads its parents from it: no old value needs capturing here.
        await RecordComputeChangesAsync([new ComputeChange(table.Id, ComputeChangeReason.Delete, RecordPublicId: publicId)], transaction, ct);
    }

    public async Task BulkDeleteAsync(AppTable table, IReadOnlyList<Guid> publicIds, IDbTransaction? transaction = null, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null)
    {
        var sql = $"""
            UPDATE {PhysicalNaming.FullTableName(table.Id)}
            SET IsDeleted = 1, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
            WHERE PublicId IN @publicIds AND IsDeleted = 0
            """;

        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(sql, new { publicIds, modifiedBy = QueryContext.UserId }, transaction, cancellationToken: ct));
        }
        else
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            await connection.ExecuteAsync(
                new CommandDefinition(sql, new { publicIds, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
        }

        // Remove from Azure AI Search
        var deleteMessages = publicIds.Select(id => new PowerBase.Application.Common.Models.SearchIndexMessage
        {
            Action = PowerBase.Application.Common.Models.IndexAction.Delete,
            TenantId = QueryContext.TenantId,
            AppId = table.AppId,
            TableId = table.Id,
            RecordPublicId = id
        }).ToList();
        await RecordSearchChangesAsync(deleteMessages, transaction, ct);
        if (onIndexMessageCreated != null)
        {
            foreach (var msg in deleteMessages)
            {
                onIndexMessageCreated(msg);
            }
        }
        else
        {
            SendWhenCommitted(transaction, () => _messagePublisher.PublishBatchAsync(deleteMessages, default));
        }

        if (publicIds.Count > 0 && await ComputeEnabledAsync(ct))
            await RecordComputeChangesAsync(
                publicIds.Select(id => new ComputeChange(table.Id, ComputeChangeReason.Delete, RecordPublicId: id)).ToList(), transaction, ct);
    }

    public async Task BulkDeleteByIdsAsync(AppTable table, IReadOnlyList<(long Id, Guid PublicId)> rows, IDbTransaction? transaction = null, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null)
    {
        if (rows.Count == 0) return;

        // The ids go in as ONE JSON parameter and the UPDATE joins on the clustered Id, so a chunk of thousands of
        // records is a single statement (an IN @list would be capped at 2,100 parameters and be re-planned each time).
        var sql = $"""
            UPDATE t
            SET t.IsDeleted = 1, t.ModifiedOn = SYSUTCDATETIME(), t.ModifiedBy = @modifiedBy
            FROM {PhysicalNaming.FullTableName(table.Id)} t
            JOIN OPENJSON(@idsJson) WITH (Id bigint '$') j ON j.Id = t.Id
            WHERE t.IsDeleted = 0
            """;
        var idsJson = System.Text.Json.JsonSerializer.Serialize(rows.Select(r => r.Id));
        var args = new { idsJson, modifiedBy = QueryContext.UserId };

        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(sql, args, transaction, commandTimeout: 0, cancellationToken: ct));
        }
        else
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            await connection.ExecuteAsync(new CommandDefinition(sql, args, commandTimeout: 0, cancellationToken: ct));
        }

        // Remove from Azure AI Search
        var deleteMessages = rows.Select(r => new PowerBase.Application.Common.Models.SearchIndexMessage
        {
            Action = PowerBase.Application.Common.Models.IndexAction.Delete,
            TenantId = QueryContext.TenantId,
            AppId = table.AppId,
            TableId = table.Id,
            RecordPublicId = r.PublicId
        }).ToList();
        await RecordSearchChangesAsync(deleteMessages, transaction, ct);
        if (onIndexMessageCreated != null)
        {
            foreach (var msg in deleteMessages) onIndexMessageCreated(msg);
        }
        else
        {
            SendWhenCommitted(transaction, () => _messagePublisher.PublishBatchAsync(deleteMessages, default));
        }

        if (await ComputeEnabledAsync(ct))
            await RecordComputeChangesAsync(
                rows.Select(r => new ComputeChange(table.Id, ComputeChangeReason.Delete, RecordId: r.Id, RecordPublicId: null)).ToList(), transaction, ct);
    }

    public async Task<int> BackfillDefaultAsync(AppTable table, AppField field, string defaultValue, CancellationToken ct = default)
    {
        var col = field.IsSystem && !string.IsNullOrEmpty(field.PhysicalColumnName)
            ? field.PhysicalColumnName!
            : PhysicalNaming.ColumnName(field.Fid!.Value);

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        var valueToSet = defaultValue;
        if (enc.IsActive && NeedsDecrypt(enc, field) && !string.IsNullOrEmpty(defaultValue))
        {
            valueToSet = await enc.EncryptValueAsync(field, defaultValue, ct) ?? defaultValue;
        }

        var sql = $"""
            UPDATE {PhysicalNaming.FullTableName(table.Id)}
            SET {col} = @valueToSet
            OUTPUT INSERTED.PublicId
            WHERE IsDeleted = 0 AND ({col} IS NULL OR {col} = '')
            """;

        var updatedPublicIds = (await connection.QueryAsync<Guid>(
            new CommandDefinition(sql, new { valueToSet }, cancellationToken: ct))).ToList();

        if (updatedPublicIds.Count > 0 && field.Fid.HasValue && (field.IsSearchable || field.IsFilterable))
        {
            var fidStr = field.Fid.Value.ToString();
            var messages = updatedPublicIds.Select(pid => new PowerBase.Application.Common.Models.SearchIndexMessage
            {
                Action = PowerBase.Application.Common.Models.IndexAction.Upsert,
                TenantId = QueryContext.TenantId,
                AppId = table.AppId,
                TableId = table.Id,
                RecordPublicId = pid,
                Payload = new Dictionary<string, object?> { { fidStr, defaultValue } }
            }).ToList();

            await RecordSearchChangesAsync(messages, null, ct);
            _ = _messagePublisher.PublishBatchAsync(messages, default);
        }

        // A default written into every empty cell changes values that lookups, summaries and formulas read: recompute the table.
        // Not one of the design's 12A paths; added on the user's approval (2026-11-19).
        if (updatedPublicIds.Count > 0 && field.Fid.HasValue)
            await RecordComputeChangesAsync(
                [new ComputeChange(table.Id, ComputeChangeReason.TableWide, ChangedFids: [field.Fid.Value])], null, ct);

        return updatedPublicIds.Count;
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> SummarizeAsync(
        AppTable table, IReadOnlyList<(AppField Field, string Mode)> groupByFields,
        IReadOnlyList<SummaryAggregation> aggregations,
        IReadOnlyList<AppField> allFields,
        FilterGroup? filterTree = null,
        long? restrictToCreatedBy = null,
        AppField? seriesField = null,
        string seriesMode = "EqualValues",
        IReadOnlyList<SummarizeSortSpec>? sort = null,
        CancellationToken ct = default)
    {
        if (groupByFields.Count == 0) return [];

        // Runtime field cache (P5b): a cached runtime field reaches SQL as a scalar subquery, which SQL Server cannot GROUP BY or SUM. The
        // table is then read through a derived table that carries each one as a plain column (rc_{fid}), and every use points at that.
        var cachedColumns = new Dictionary<int, string>();
        AppField AsCachedColumn(AppField f)
        {
            if (!PowerBase.Application.RuntimeCache.RuntimeCacheValues.IsStandIn(f) || f.Fid is not int fid) return f;
            cachedColumns.TryAdd(fid, f.PhysicalColumnName!);
            var column = f.Clone();
            column.PhysicalColumnName = $"rc_{fid}";
            return column;
        }
        if (allFields.Any(PowerBase.Application.RuntimeCache.RuntimeCacheValues.IsStandIn) || groupByFields.Any(g => PowerBase.Application.RuntimeCache.RuntimeCacheValues.IsStandIn(g.Field))
            || (seriesField is not null && PowerBase.Application.RuntimeCache.RuntimeCacheValues.IsStandIn(seriesField)))
        {
            allFields = allFields.Select(AsCachedColumn).ToList();
            groupByFields = groupByFields.Select(g => (AsCachedColumn(g.Field), g.Mode)).ToList();
            if (seriesField is not null) seriesField = AsCachedColumn(seriesField);
        }

        static string ColumnOf(AppField f) => f.IsSystem && !string.IsNullOrEmpty(f.PhysicalColumnName)
            ? f.PhysicalColumnName!
            : PhysicalNaming.ColumnName(f.Fid!.Value);

        // Ordered "Rows" group levels (Summary's chained "Group by X, then by Y, ..." — Chart/
        // legacy single-level Summary always pass a 1-element list here). Each level gets its own
        // GroupValue{i} SELECT/GROUP BY/ORDER BY slot, all evaluated together with the optional
        // crosstab/series dimension in one query.
        // A Date & Time is an instant: its day / week / month ... bucket is the one in the app's zone (SQL Server's AT TIME ZONE, by the zone's
        // Windows name). UTC (the default) and every other field type keep the plain expression.
        string? sqlZone;
        await using (var zoneConnection = await ConnectionFactory.CreateAsync(ct))
            sqlZone = PowerBase.Domain.ValueObjects.AppTimeZone.SqlZoneName((await GetEncryptionContextAsync(zoneConnection, table.AppId, null, ct)).TimeZone);
        string? ZoneOf(AppField f) => PowerBase.Application.Reports.DateFilterZone.IsInstantField(f) ? sqlZone : null;
        var groupCols = groupByFields.Select(g => ColumnOf(g.Field)).ToList();
        var groupExprs = groupByFields.Select((g, i) => BuildGroupByExpr(groupCols[i], g.Mode, g.Field.TypeCode, ZoneOf(g.Field))).ToList();
        var fieldMap = allFields.GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());

        string? seriesExpr = null;
        string? seriesCol = null;
        if (seriesField is not null)
        {
            seriesCol = ColumnOf(seriesField);
            seriesExpr = BuildGroupByExpr(seriesCol, seriesMode, seriesField.TypeCode, ZoneOf(seriesField));
        }

        var parameters = new DynamicParameters();
        var ownerWhere = BuildOwnerWhere(restrictToCreatedBy, parameters);
        // fieldMap guards against computed/Formula-type conditions reaching SQL as a reference
        // to a nonexistent f_{fid} column — see BuildConditionClause's IsComputedTypeCode check.
        var filterWhere = BuildFilterTreeWhere(filterTree, parameters, fieldMap);

        // Median needs a table alias to correlate a per-group scalar subquery back to this
        // outer query's row (PERCENTILE_CONT is a T-SQL window function — it always requires
        // OVER, and can't sit directly in a GROUP BY select list alongside SUM/COUNT/etc.).
        // Only reached (aliased) when at least one aggregation actually uses Median.
        const string outerAlias = "rpt_o";
        const string medianAlias = "rpt_m";
        var tableName = cachedColumns.Count == 0
            ? PhysicalNaming.FullTableName(table.Id)
            : $"(SELECT rc_base.*, {string.Join(", ", cachedColumns.Select(c => $"{c.Value} AS rc_{c.Key}"))} FROM {PhysicalNaming.FullTableName(table.Id)} rc_base)";

        var aggClauses = new List<string> { "COUNT(*) AS [Count]" };
        // Parallel to `aggregations`, not `aggClauses` (which is one longer, for the locked Count
        // column, and can be shorter overall when an aggregation references an unknown field) —
        // lets a SummarizeSortSpec.Aggregation.Index (assigned by RunSummaryAsync against this
        // exact `aggregations` list) find its SQL alias for ORDER BY below; null marks a skipped
        // (unknown-field) aggregation, which a sort request against it simply falls through on.
        var aggAliasesInOrder = new List<string?>();
        foreach (var agg in aggregations)
        {
            if (!fieldMap.TryGetValue(agg.FieldId, out var aggField)) { aggAliasesInOrder.Add(null); continue; }
            // Mirror groupCol/seriesCol above — a system field (e.g. Record ID#) stores its
            // value under PhysicalColumnName, not the generic f_{fid} slot; aggregating it via
            // ColumnName() alone referenced a column that never existed (SQL error 207).
            var col = aggField.IsSystem && !string.IsNullOrEmpty(aggField.PhysicalColumnName)
                ? aggField.PhysicalColumnName!
                : PhysicalNaming.ColumnName((int)agg.FieldId);
            var alias = $"[{agg.Function}_{aggField.Name.Replace(" ", "_")}]";
            // Number/Currency/Percent/Rating's "Treat blank values as 0 in calculations" Behavior
            // Setting (defaults to true when unset — see NumericSettings.Validation) — SQL Server's
            // SUM/AVG silently skip NULL rows by default, which is the opposite of "checked": that
            // setting means a blank should count as 0 in both the sum and the average's denominator,
            // not be excluded. ISNULL(...,0) makes that explicit; unchecked leaves the plain column
            // so SUM/AVG's native NULL-skipping applies (blank genuinely excluded), matching the
            // Table report's client-side footer (table-report-view.component.ts's
            // formatAggregateForField, same setting, same semantics).
            var sumAvgExpr = TreatBlankAsZero(aggField)
                ? $"ISNULL(CAST({col} AS DECIMAL(18,4)), 0)"
                : $"CAST({col} AS DECIMAL(18,4))";
            var clause = agg.Function switch
            {
                "Sum" => $"SUM({sumAvgExpr}) AS {alias}",
                "Avg" => $"AVG({sumAvgExpr}) AS {alias}",
                "Min" => $"MIN({col}) AS {alias}",
                "Max" => $"MAX({col}) AS {alias}",
                "DistinctCount" => $"COUNT(DISTINCT {col}) AS {alias}",
                "StdDev" => $"STDEV(CAST({col} AS DECIMAL(18,4))) AS {alias}",
                "Median" => BuildMedianClause(tableName, outerAlias, medianAlias, col, alias, ownerWhere, filterWhere,
                    groupCols.Select((c, i) => (c, groupByFields[i].Mode, groupByFields[i].Field.TypeCode, ZoneOf(groupByFields[i].Field))).ToList(),
                    seriesCol, seriesMode, seriesField?.TypeCode, seriesField is null ? null : ZoneOf(seriesField)),
                _ => null,
            };
            if (clause is not null) aggClauses.Add(clause);
            aggAliasesInOrder.Add(clause is not null ? alias : null);
        }

        var groupSelectParts = groupExprs.Select((e, i) => $"{e} AS GroupValue{i}").ToList();
        var selectParts = new List<string>(groupSelectParts);
        if (seriesExpr is not null) selectParts.Add($"{seriesExpr} AS SeriesValue");
        selectParts.AddRange(aggClauses);
        var selectList = string.Join(", ", selectParts);

        var groupByParts = new List<string>(groupExprs);
        if (seriesExpr is not null) groupByParts.Add(seriesExpr);
        var groupByList = string.Join(", ", groupByParts);

        // Default (unchanged pre-existing behavior): ascending by every group level. A caller-
        // supplied `sort` (Summary reports only — see RunSummaryAsync) overrides this by ORDER-
        // BY-ing SQL aliases already in the SELECT list instead; any entry whose index doesn't
        // resolve (out of range, or an Aggregation index pointing at a skipped/unknown field)
        // is simply dropped rather than failing the whole query.
        var orderByClause = groupByList;
        if (sort is { Count: > 0 })
        {
            var orderParts = new List<string>();
            foreach (var s in sort)
            {
                string? expr = s.Target switch
                {
                    SummarizeSortTarget.GroupLevel when s.Index >= 0 && s.Index < groupExprs.Count => $"GroupValue{s.Index}",
                    SummarizeSortTarget.Count => "[Count]",
                    SummarizeSortTarget.Aggregation when s.Index >= 0 && s.Index < aggAliasesInOrder.Count => aggAliasesInOrder[s.Index],
                    _ => null,
                };
                if (expr is not null) orderParts.Add($"{expr} {(s.Desc ? "DESC" : "ASC")}");
            }
            if (orderParts.Count > 0) orderByClause = string.Join(", ", orderParts);
        }

        var sql = $"""
            SELECT {selectList}
            FROM {tableName} AS {outerAlias}
            WHERE {outerAlias}.IsDeleted = 0{ownerWhere}{filterWhere}
            GROUP BY {groupByList}
            ORDER BY {orderByClause}
            """;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        // commandTimeout 0 = no timeout: grouping a large table (Median re-scans it per group) can outlast
        // SqlClient's 30 s default. The request's cancellation token still aborts it.
        var summarizeCommand = new CommandDefinition(sql, parameters, commandTimeout: 0, cancellationToken: ct);
        var rows = ReplicaIntentOfScope() is null
            ? await connection.QueryAsync(summarizeCommand)
            : await ReadDataAsync<IEnumerable<dynamic>>(c => c.QueryAsync(summarizeCommand), ct);
        var rawRows = rows.Select(ToDictionary).ToList();
        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        if (!enc.IsActive) return rawRows;

        var decryptedRows = new List<IReadOnlyDictionary<string, object?>>(rawRows.Count);
        foreach (var row in rawRows)
        {
            var dict = new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in dict.ToList())
            {
                if (v is string s && s.Length >= 40 && !s.Contains(' '))
                {
                    try
                    {
                        var decrypted = await enc.DecryptValueAsync(s, ct);
                        if (!string.IsNullOrEmpty(decrypted))
                        {
                            dict[k] = decrypted;
                        }
                    }
                    catch
                    {
                        // Not ciphertext or decrypt failed, leave as-is
                    }
                }
            }
            decryptedRows.Add(dict);
        }

        bool hasEncryptedGroup = groupByFields.Any(g => g.Field.IsEncrypted) || (seriesField?.IsEncrypted ?? false);
        if (hasEncryptedGroup && decryptedRows.Count > 1)
        {
            decryptedRows = ConsolidateSummarizedRows(decryptedRows, groupByFields.Count, seriesField is not null, aggregations, fieldMap);
        }

        return decryptedRows;
    }

    private static List<IReadOnlyDictionary<string, object?>> ConsolidateSummarizedRows(
        List<IReadOnlyDictionary<string, object?>> rows,
        int groupLevelCount,
        bool hasSeries,
        IReadOnlyList<SummaryAggregation> aggregations,
        IReadOnlyDictionary<long, AppField> fieldMap)
    {
        var groups = new Dictionary<string, (Dictionary<string, object?> Row, long TotalCount, Dictionary<string, (decimal WeightedSum, long Count)> AvgTracker)>();

        foreach (var row in rows)
        {
            var keyParts = new List<string?>();
            for (var i = 0; i < groupLevelCount; i++)
            {
                keyParts.Add(row.TryGetValue($"GroupValue{i}", out var gv) ? gv?.ToString() : "");
            }
            if (hasSeries)
            {
                keyParts.Add(row.TryGetValue("SeriesValue", out var sv) ? sv?.ToString() : "");
            }
            var groupKey = string.Join("\u001f", keyParts);

            long rowCount = row.TryGetValue("Count", out var cVal) && cVal is not null ? Convert.ToInt64(cVal) : 0;

            if (!groups.TryGetValue(groupKey, out var entry))
            {
                var copy = new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase);
                var avgTracker = new Dictionary<string, (decimal WeightedSum, long Count)>(StringComparer.OrdinalIgnoreCase);

                foreach (var agg in aggregations)
                {
                    if (!fieldMap.TryGetValue(agg.FieldId, out var aggField)) continue;
                    var alias = $"[{agg.Function}_{aggField.Name.Replace(" ", "_")}]";
                    if (agg.Function == "Avg" && row.TryGetValue(alias, out var avgVal) && avgVal is not null)
                    {
                        if (decimal.TryParse(avgVal.ToString(), out var d))
                            avgTracker[alias] = (d * rowCount, rowCount);
                    }
                }

                groups[groupKey] = (copy, rowCount, avgTracker);
            }
            else
            {
                entry.TotalCount += rowCount;
                entry.Row["Count"] = entry.TotalCount;

                foreach (var agg in aggregations)
                {
                    if (!fieldMap.TryGetValue(agg.FieldId, out var aggField)) continue;
                    var alias = $"[{agg.Function}_{aggField.Name.Replace(" ", "_")}]";
                    if (!row.TryGetValue(alias, out var curVal) || curVal is null) continue;

                    if (!entry.Row.TryGetValue(alias, out var existingVal) || existingVal is null)
                    {
                        entry.Row[alias] = curVal;
                        continue;
                    }

                    switch (agg.Function)
                    {
                        case "Sum":
                        case "DistinctCount":
                            if (decimal.TryParse(curVal.ToString(), out var curDec) && decimal.TryParse(existingVal.ToString(), out var exDec))
                                entry.Row[alias] = exDec + curDec;
                            break;
                        case "Min":
                            if (curVal is IComparable compCur && existingVal is IComparable compExist)
                                entry.Row[alias] = compCur.CompareTo(compExist) < 0 ? curVal : existingVal;
                            break;
                        case "Max":
                            if (curVal is IComparable compCur2 && existingVal is IComparable compExist2)
                                entry.Row[alias] = compCur2.CompareTo(compExist2) > 0 ? curVal : existingVal;
                            break;
                        case "Avg":
                            if (decimal.TryParse(curVal.ToString(), out var avgDec))
                            {
                                var (prevSum, prevCount) = entry.AvgTracker.TryGetValue(alias, out var at) ? at : (0m, 0L);
                                var newWeightedSum = prevSum + (avgDec * rowCount);
                                var newCount = prevCount + rowCount;
                                entry.AvgTracker[alias] = (newWeightedSum, newCount);
                                entry.Row[alias] = newCount > 0 ? Math.Round(newWeightedSum / newCount, 4) : 0m;
                            }
                            break;
                    }
                }
            }
        }

        return groups.Values.Select(g => (IReadOnlyDictionary<string, object?>)g.Row).ToList();
    }

    /// <summary>Number/Currency/Percent/Rating's "Treat blank values as 0 in calculations" Behavior
    /// Setting — defaults to true (matching <see cref="NumericSettings.TreatBlankAsZero"/>'s own
    /// doc comment) when the field has no Settings JSON, no Validation block, or a malformed one.</summary>
    private static bool TreatBlankAsZero(AppField field)
    {
        if (string.IsNullOrWhiteSpace(field.Settings)) return true;
        try
        {
            var settings = JsonSerializer.Deserialize<NumericSettings>(
                field.Settings, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return settings?.TreatBlankAsZero ?? true;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    /// <summary>
    /// Median for a summarized aggregation column. SQL Server's PERCENTILE_CONT is an ordered-
    /// set window function — it always requires OVER, and (unlike SUM/AVG/COUNT) can't sit
    /// directly in the same GROUP BY select list as the rest of <see cref="SummarizeAsync"/>'s
    /// aggregates. Instead this builds a correlated scalar subquery: it re-scans the same table
    /// under a second alias, re-applies the exact same owner/filter restrictions plus a
    /// correlation predicate that recomputes the group (and series, if any) bucket expression
    /// and matches it back to the outer query's row, then takes PERCENTILE_CONT(0.5) OVER() —
    /// which returns the same median value for every row in that bucket — via TOP(1).
    /// NULL-vs-NULL is matched explicitly since `NULL = NULL` is unknown, not true, in SQL.
    /// </summary>
    private static string BuildMedianClause(
        string tableName, string outerAlias, string medianAlias,
        string col, string alias, string ownerWhere, string filterWhere,
        IReadOnlyList<(string Col, string Mode, string TypeCode, string? SqlZone)> groupLevels,
        string? seriesCol, string? seriesMode, string? seriesTypeCode, string? seriesSqlZone = null)
    {
        var correlationParts = new List<string>();
        foreach (var (groupCol, groupByMode, groupTypeCode, groupZone) in groupLevels)
        {
            var groupOuter = BuildGroupByExpr($"{outerAlias}.{groupCol}", groupByMode, groupTypeCode, groupZone);
            var groupInner = BuildGroupByExpr($"{medianAlias}.{groupCol}", groupByMode, groupTypeCode, groupZone);
            correlationParts.Add($"(({groupInner} = {groupOuter}) OR ({groupInner} IS NULL AND {groupOuter} IS NULL))");
        }

        if (seriesCol is not null)
        {
            var seriesOuter = BuildGroupByExpr($"{outerAlias}.{seriesCol}", seriesMode ?? "EqualValues", seriesTypeCode ?? "Text", seriesSqlZone);
            var seriesInner = BuildGroupByExpr($"{medianAlias}.{seriesCol}", seriesMode ?? "EqualValues", seriesTypeCode ?? "Text", seriesSqlZone);
            correlationParts.Add($"(({seriesInner} = {seriesOuter}) OR ({seriesInner} IS NULL AND {seriesOuter} IS NULL))");
        }

        var correlation = string.Join(" AND ", correlationParts);

        return $"""
            (SELECT TOP (1) PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY CAST({medianAlias}.{col} AS DECIMAL(18,4))) OVER ()
             FROM {tableName} AS {medianAlias}
             WHERE {medianAlias}.IsDeleted = 0{ownerWhere}{filterWhere}
               AND {correlation}) AS {alias}
            """;
    }

    /// <summary>Builds the GROUP BY / SELECT expression for a group-by or series field,
    /// branching by the field's type family (<see cref="GroupByModeCategoryHelper"/>) before
    /// interpreting <paramref name="mode"/> — the same mode string means something different
    /// per family (e.g. "Day" buckets a Date column to its calendar day, but buckets a
    /// Duration column, stored in whole minutes, to a day-sized chunk of minutes). Unmatched
    /// mode/family combinations (including every family's "EqualValues") fall through to the
    /// raw column — this must stay exactly `col` for EqualValues so existing saved reports'
    /// grouping behavior never changes.</summary>
    private static string BuildGroupByExpr(string col, string mode, string typeCode, string? sqlZone = null)
    {
        var family = GroupByModeCategoryHelper.GetFamily(typeCode);

        if (family is GroupByModeCategoryHelper.GroupByFamily.TextRich or GroupByModeCategoryHelper.GroupByFamily.User)
        {
            return mode switch
            {
                "FirstWord" => $"LEFT({col}, CASE WHEN CHARINDEX(' ', {col}) > 0 THEN CHARINDEX(' ', {col}) - 1 ELSE LEN({col}) END)",
                "FirstLetter" => $"LEFT({col}, 1)",
                _ => col,
            };
        }

        if (family == GroupByModeCategoryHelper.GroupByFamily.DateFamily)
        {
            // The instant as the app zone's wall clock (a DATETIME2 again, so the bucket arithmetic below is unchanged). sqlZone is one of
            // AppTimeZone.SqlZoneName's names — letters, digits and a few marks, never user text.
            var local = sqlZone is null ? col : $"CAST(({col} AT TIME ZONE 'UTC' AT TIME ZONE '{sqlZone}') AS DATETIME2)";
            return mode switch
            {
                "Day" => $"CAST({local} AS DATE)",
                // DATEDIFF(WEEK) counts Sunday boundaries, so the bucket is Sunday–Saturday; DATEADD(WEEK, n, 0) lands on
                // the Monday after (day 0, 1900-01-01, is a Monday), so step back a day to name it by its Sunday —
                // Quickbase's "Week of {Sunday}". Membership is unchanged.
                "Week" => $"DATEADD(DAY, -1, DATEADD(WEEK, DATEDIFF(WEEK, 0, {local}), 0))",
                "Month" => $"DATEADD(MONTH, DATEDIFF(MONTH, 0, {local}), 0)",
                "Quarter" => $"DATEADD(QUARTER, DATEDIFF(QUARTER, 0, {local}), 0)",
                "Year" => $"DATEADD(YEAR, DATEDIFF(YEAR, 0, {local}), 0)",
                "Decade" => $"DATEFROMPARTS((YEAR({local}) / 10) * 10, 1, 1)",
                _ => col,
            };
        }

        if (family == GroupByModeCategoryHelper.GroupByFamily.DurationFamily)
        {
            // Duration's physical value is stored in whole minutes (see
            // pb-duration-input.component.ts's parseDuration on the frontend), so "Minute" is
            // just the raw column — same as EqualValues.
            return mode switch
            {
                "Hour" => $"(({col} / 60) * 60)",
                "Day" => $"(({col} / 1440) * 1440)",
                "Week" => $"(({col} / 10080) * 10080)",
                _ => col,
            };
        }

        if (family == GroupByModeCategoryHelper.GroupByFamily.Numeric)
        {
            return mode switch
            {
                "Increment1" => $"(FLOOR({col} / 1) * 1)",
                "Increment10" => $"(FLOOR({col} / 10) * 10)",
                "Increment100" => $"(FLOOR({col} / 100) * 100)",
                "Increment1000" => $"(FLOOR({col} / 1000) * 1000)",
                "Increment10000" => $"(FLOOR({col} / 10000) * 10000)",
                _ => col,
            };
        }

        // TextSimple, Boolean, MultiUser, Time, Unclassified, NoGrouping — none of these
        // families have a mode beyond "EqualValues" (validators reject anything else for
        // them), so grouping by the raw column is always correct here.
        return col;
    }

    internal static string BuildFieldColumnList(IReadOnlyList<AppField> fields)
    {
        var cols = new List<string>();
        // A Ready stored Lookup / Summary / Formula handed in as a stand-in reads its c_ column (global search re-checks a match against
        // it); the value shown is still projected from the original field.
        foreach (var f in fields.Where(f => f.IsSystem && f.PhysicalColumnName is { } c && c.StartsWith("c_", StringComparison.Ordinal)))
            cols.Add(f.PhysicalColumnName!);
        // Computed (Formula) fields have no physical column — they are projected in at read time.
        foreach (var f in fields.Where(f => !f.IsSystem && f.Fid.HasValue && !PhysicalNaming.IsComputedTypeCode(f.TypeCode)))
        {
            cols.Add(PhysicalNaming.ColumnName(f.Fid!.Value));
            if (PhysicalNaming.IsRangeTypeCode(f.TypeCode))
                cols.Add(PhysicalNaming.EndColumnName(f.Fid!.Value));
        }
        return cols.Count > 0 ? ", " + string.Join(", ", cols) : string.Empty;
    }

    internal static string BuildOwnerWhere(long? restrictToCreatedBy, DynamicParameters parameters)
    {
        if (restrictToCreatedBy is null) return string.Empty;
        parameters.Add("ownerUserId", restrictToCreatedBy.Value);
        return " AND CreatedBy = @ownerUserId";
    }

    /// <summary>The alias the summary queries (AggregateByReferenceAsync / ListValuesByReferenceAsync)
    /// give the child table, which a "parentField" condition's correlated subquery refers back to.</summary>
    internal const string ChildAlias = "c";

    /// <param name="parentScope">Only for a query whose FROM aliases the child table as
    /// <see cref="ChildAlias"/> — "parentField" conditions are no-ops without it.</param>
    internal static string BuildFilterTreeWhere(FilterGroup? group, DynamicParameters parameters,
        IReadOnlyDictionary<long, AppField>? fieldLookup = null, ParentFieldScope? parentScope = null)
    {
        if (group is null || group.Nodes.Count == 0) return string.Empty;
        var paramIdx = 0;
        var fragment = BuildTreeFragment(group, parameters, ref paramIdx, fieldLookup, parentScope);
        return string.IsNullOrEmpty(fragment) ? string.Empty : $" AND ({fragment})";
    }

    /// <summary>The alias a report read (ListAsync / CountAsync / AggregateColumnsAsync / ListAllMatchingAsync) gives its table
    /// when it reads Lookups in SQL: a lookup is a subquery on the parent table, correlated on this row's reference column.</summary>
    private const string ReportRowAlias = "t";

    /// <summary>The table's FROM alias for a report read: <see cref="ReportRowAlias"/> when it reads Lookups in SQL, none
    /// otherwise (the SQL is then exactly what it always was).</summary>
    private static string ReportFromAlias(IReadOnlySet<long>? sqlLookupFids) => sqlLookupFids is { Count: > 0 } ? $" {ReportRowAlias}" : "";

    /// <summary><see cref="BuildFilterTreeWhere"/> for a report read: conditions on the Lookups in <paramref name="sqlLookupFids"/>
    /// compare the parent column they pull down (the caller checked it's stored and plain); any other calculated field is
    /// skipped, as always — the caller judges it in memory. The FROM must use <see cref="ReportFromAlias"/>.</summary>
    internal static string BuildReportFilterWhere(FilterGroup? group, DynamicParameters parameters,
        IReadOnlyDictionary<long, AppField>? fieldLookup, IReadOnlySet<long>? sqlLookupFids)
    {
        if (sqlLookupFids is not { Count: > 0 }) return BuildFilterTreeWhere(group, parameters, fieldLookup);
        if (group is null || group.Nodes.Count == 0) return string.Empty;
        var paramIdx = 0;
        var fragment = BuildTreeFragment(group, parameters, ref paramIdx, fieldLookup, null, ReportRowAlias, sqlLookupFids);
        return string.IsNullOrEmpty(fragment) ? string.Empty : $" AND ({fragment})";
    }

    /// <summary>ORDER BY for a report read: stored columns, and the Lookups in <paramref name="sqlLookupFids"/> as the parent
    /// column they pull down. Other calculated fields have no column and are skipped (the caller sorts them in memory); Id
    /// when nothing sortable remains.
    /// <para>With <paramref name="idTiebreak"/> (the default) the key list always ends in <c>Id</c> — in the direction of the last sort,
    /// ascending when there is none — so the order is total: rows whose sort values tie never repeat or vanish between OFFSET pages
    /// (an index on (column, Id) can still serve it as a forward or a backward scan). Nothing is added when Id is already a key.
    /// A caller that adds its own tiebreak (the reference picker) passes false.</para></summary>
    internal static string BuildReportOrderBy(IReadOnlyList<SortSpec>? sortFields, IReadOnlyDictionary<long, AppField> fieldLookup,
        IReadOnlySet<long>? sqlLookupFids, bool idTiebreak = true)
    {
        if (sortFields is not { Count: > 0 }) return "Id";

        var keys = sortFields
            .Select(s => (Sort: s, Column: fieldLookup.TryGetValue(s.FieldId, out var sf)
                ? (sqlLookupFids?.Contains(s.FieldId) == true && SummaryLookupSources.IsLookup(sf)
                    // Through an unlinked reference every value is NULL: no key (a constant is not allowed in an ORDER BY).
                    ? (IsLookupThroughUnlinkedReference(sf, fieldLookup) ? null : LookupColumnExpr(sf, ReportRowAlias, fieldLookup))
                    : PhysicalNaming.IsComputedTypeCode(sf.TypeCode) ? null : ResolveColumnName(sf, s.FieldId))
                : PhysicalNaming.ColumnName((int)s.FieldId)))
            .Where(x => x.Column is not null)
            .ToList();
        if (keys.Count == 0) return "Id";

        var terms = keys.Select(x => $"{x.Column} {(x.Sort.Desc ? "DESC" : "ASC")}").ToList();
        if (idTiebreak && !keys.Any(x => string.Equals(x.Column, "Id", StringComparison.OrdinalIgnoreCase)))
            terms.Add($"Id {(keys[^1].Sort.Desc ? "DESC" : "ASC")}");
        return string.Join(", ", terms);
    }

    /// <summary>Whether a Lookup condition is compiled to its parent column: always in a summary query (parentScope), and in
    /// a query that aliases the row holding the reference (lookupAlias) — for a report read, only the Lookups it was given.</summary>
    private static bool ReadsLookupInSql(long fid, ParentFieldScope? parentScope, string? lookupAlias, IReadOnlySet<long>? sqlLookupFids) =>
        parentScope is not null || (lookupAlias is not null && (sqlLookupFids is null || sqlLookupFids.Contains(fid)));

    /// <param name="lookupAlias">For a query that isn't a summary (no <paramref name="parentScope"/>) but filters a
    /// table's own Lookup fields — the reference dropdown filters the parent table aliased <c>p</c>: the alias
    /// of the row that holds the lookup's reference column.</param>
    /// <param name="sqlLookupFids">With <paramref name="lookupAlias"/>: the only Lookups compiled to SQL (a report read's);
    /// null compiles every one (the reference dropdown).</param>
    private static string BuildTreeFragment(FilterGroup group, DynamicParameters parameters, ref int paramIdx,
        IReadOnlyDictionary<long, AppField>? fieldLookup = null, ParentFieldScope? parentScope = null, string? lookupAlias = null,
        IReadOnlySet<long>? sqlLookupFids = null)
    {
        var parts = new List<string>();
        foreach (var node in group.Nodes)
        {
            if (node.Condition is { } cond)
            {
                var clause = BuildConditionClause(cond, parameters, ref paramIdx, fieldLookup, parentScope, lookupAlias, sqlLookupFids);
                if (clause is not null) parts.Add(clause);
            }
            else if (node.Group is { } sub && sub.Nodes.Count > 0)
            {
                var subSql = BuildTreeFragment(sub, parameters, ref paramIdx, fieldLookup, parentScope, lookupAlias, sqlLookupFids);
                if (!string.IsNullOrEmpty(subSql)) parts.Add($"({subSql})");
            }
        }
        if (parts.Count == 0) return string.Empty;
        var joiner = group.Logic?.ToLowerInvariant() == "or" ? " OR " : " AND ";
        return string.Join(joiner, parts);
    }

    /// <summary>
    /// True when `rawValue` is a blank string being written to a field whose physical column
    /// genuinely doesn't store text (numeric/date/bit/bigint) — SQL Server can't implicitly
    /// convert an empty string to those types and throws ("Error converting data type nvarchar to
    /// ..."), so this must resolve to a real NULL write instead of being handed to Dapper's
    /// parameter binder as-is (which infers an NVARCHAR parameter from the C# string). Checked
    /// against the RAW (pre-encryption) value — encrypting a blank string for e.g. a Number field
    /// would otherwise produce non-empty ciphertext for what should just be a NULL column. Mirrors
    /// SplitRangeValue's own "normalise empty strings to null" handling below, just for the plain
    /// (non-range) field case that was missing it.
    /// </summary>
    private static bool IsBlankForNonTextField(AppField field, object? rawValue) =>
        rawValue is string s && string.IsNullOrWhiteSpace(s) && !PhysicalNaming.IsTextStoringTypeCode(field.TypeCode);

    /// <summary>
    /// Splits a range field value (sent as JSON object or IDictionary) into start and end SQL parameters.
    /// Accepts: JsonElement {"start":x,"end":y}, Dictionary, or null.
    /// </summary>
    private static (object? start, object? end) SplitRangeValue(object? value)
    {
        if (value is null) return (null, null);
        // A '{"start":..,"end":..}' JSON string (e.g. a client that submitted the field's raw default)
        // must be split like the object form — never bound whole into a single DATE/DECIMAL column.
        if (value is string js && js.TrimStart().StartsWith('{'))
        {
            try { using var doc = JsonDocument.Parse(js); value = doc.RootElement.Clone(); }
            catch (JsonException) { /* not JSON — falls through to the scalar fallback */ }
        }
        if (value is JsonElement je)
        {
            var startVal = je.TryGetProperty("start", out var s) ? (object?)s.ToString() : null;
            var endVal   = je.TryGetProperty("end",   out var e) ? (object?)e.ToString() : null;
            // Normalise empty strings to null
            if (startVal is string ss && string.IsNullOrEmpty(ss)) startVal = null;
            if (endVal   is string es && string.IsNullOrEmpty(es)) endVal   = null;
            return (startVal, endVal);
        }
        if (value is System.Collections.IDictionary dict)
        {
            return (dict.Contains("start") ? dict["start"] : null,
                    dict.Contains("end")   ? dict["end"]   : null);
        }
        // Scalar fallback — treat as start only
        return (value, null);
    }

    private static Dictionary<long, AppField> BuildFieldLookup(IEnumerable<AppField> fields)
    {
        var lookup = new Dictionary<long, AppField>();
        foreach (var f in fields)
        {
            lookup[f.Id] = f;
        }
        foreach (var f in fields)
        {
            if (f.Fid.HasValue) lookup[(long)f.Fid.Value] = f;
        }
        return lookup;
    }

    private static string ResolveColumnName(AppField f, long fallbackFieldId)
    {
        if (!string.IsNullOrWhiteSpace(f.PhysicalColumnName))
            return f.PhysicalColumnName;

        if (f.IsSystem || (f.Fid.HasValue && f.Fid.Value is >= 1 and <= 5) || fallbackFieldId is >= 1 and <= 5)
        {
            var fid = f.Fid ?? fallbackFieldId;
            return fid switch
            {
                1 => "CreatedOn",
                2 => "ModifiedOn",
                3 => "Id",
                4 => "CreatedBy",
                5 => "ModifiedBy",
                _ => f.Fid.HasValue ? PhysicalNaming.ColumnName(f.Fid.Value) : PhysicalNaming.ColumnName((int)fallbackFieldId)
            };
        }

        if (f.Fid.HasValue)
            return PhysicalNaming.ColumnName(f.Fid.Value);

        return PhysicalNaming.ColumnName((int)fallbackFieldId);
    }

    /// <summary>Translates a user-facing wildcard pattern (* = any run of characters, ? = any
    /// single character — the Quickbase-style convention this report filter's "wildcard match"
    /// operator uses) into a SQL Server LIKE pattern. Literal '%'/'_'/'[' the user typed are
    /// bracket-escaped first (native T-SQL, no ESCAPE clause needed) so they're never misread as
    /// SQL wildcards, only THEN are '*'/'?' substituted for '%'/'_'.</summary>
    private static string TranslateWildcardPattern(string raw)
    {
        // '*' = any run of characters, '?' = one character; "\*" and "\?" are the characters themselves (Quickbase's grammar, as the
        // in-memory filters read it). LIKE's own wildcards typed by the user are text.
        var like = new System.Text.StringBuilder(raw.Length + 8);
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '\\' && i + 1 < raw.Length && raw[i + 1] is '*' or '?') { like.Append(raw[++i]); continue; }
            like.Append(c switch { '*' => "%", '?' => "_", '[' => "[[]", '%' => "[%]", '_' => "[_]", _ => c.ToString() });
        }
        return like.ToString();
    }

    /// <summary>A numeric column as text the way it reads on screen — "42500", "5.5", not the
    /// DECIMAL(18,4) storage form "42500.0000" — so text-style operators (contains, starts with,
    /// wildcard …) match what the user sees: "*5" finds 5 and 15, "contains 0" doesn't find every
    /// number. Trailing zeros after the decimal point go, then a trailing point; integer columns
    /// (Record ID#, user ids) have no point and pass through unchanged.</summary>
    private static string NumberAsShownExpr(string colExpr)
    {
        var text = $"CAST({colExpr} AS NVARCHAR(50))";
        var noTrailingZeros = $"REPLACE(RTRIM(REPLACE({text}, '0', ' ')), ' ', '0')";
        return $"(CASE WHEN CHARINDEX('.', {text}) = 0 THEN {text} "
             + $"WHEN RIGHT({noTrailingZeros}, 1) = '.' THEN LEFT({noTrailingZeros}, LEN({noTrailingZeros}) - 1) "
             + $"ELSE {noTrailingZeros} END)";
    }

    /// <summary>A parent Lookup / Summary / Formula value for "the value in the parent's field": the values worked out
    /// for the parents being summarized, as an inline (parent Id, value) list in which each child row finds its own
    /// parent's. A parent whose value is blank is left out, so its children match nothing — like a blank stored
    /// parent value. Null when every parent's value is blank.</summary>
    private static string? ComputedParentValueExpr(IReadOnlyDictionary<long, object?> values, int referenceFid,
        DynamicParameters p, ref int i)
    {
        var rows = new List<string>();
        foreach (var (parentId, value) in values)
        {
            object? param = value switch
            {
                null or DBNull => null,
                string s when string.IsNullOrWhiteSpace(s) => null,
                DateOnly d => d.ToDateTime(TimeOnly.MinValue),
                string or bool or DateTime or DateTimeOffset or decimal or double or float or long or int or short or byte => value,
                _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
            };
            if (param is null) continue;
            var pname = $"fv{i++}";
            p.Add(pname, param);
            rows.Add($"({parentId}, @{pname})");   // parentId is a row Id (long) — safe to inline
        }
        return rows.Count == 0
            ? null
            : $"(SELECT pv.v FROM (VALUES {string.Join(", ", rows)}) pv(k, v) "
              + $"WHERE pv.k = {ChildAlias}.{PhysicalNaming.ColumnName(referenceFid)})";
    }

    /// <summary>True for a Date &amp; Time column (a DateTime field, or the system Date Created /
    /// Date Modified), whose values carry a time of day.</summary>
    /// <summary>A column holding a date or date-and-time value: the system dates, a Date / DateTime field, or a Lookup / Summary that shows one.</summary>
    private static bool IsDateValueColumn(string col, AppField? field) =>
        col is "CreatedOn" or "ModifiedOn"
        || (field is not null && (PowerBase.Application.Relationships.FieldValueTypes.Of(field) ?? field.TypeCode) is "Date" or "DateTime");

    private static bool IsDateTimeColumn(string col, AppField? field) =>
        col is "CreatedOn" or "ModifiedOn"
        || (field is not null && field.TypeCode.Equals("DateTime", StringComparison.OrdinalIgnoreCase));

    /// <summary>How a filter operator compares a File's names: the comparison ("eq", "contains", "startsWith", "endsWith",
    /// "wildcard") and whether no name may pass it. Null for an operator that looks at the value itself (is blank…).</summary>
    private static (string Kind, bool Negated)? FileNameComparison(string op) => op switch
    {
        "eq" => ("eq", false), "ne" => ("eq", true),
        "contains" => ("contains", false), "notContains" => ("contains", true),
        "startsWith" => ("startsWith", false), "notStartsWith" => ("startsWith", true),
        "endsWith" => ("endsWith", false), "notEndsWith" => ("endsWith", true),
        "wildcard" => ("wildcard", false), "notWildcard" => ("wildcard", true),
        _ => null,
    };

    private static string? BuildConditionClause(FilterCondition cond, DynamicParameters p, ref int i,
        IReadOnlyDictionary<long, AppField>? fieldLookup = null, ParentFieldScope? parentScope = null, string? lookupAlias = null,
        IReadOnlySet<long>? sqlLookupFids = null)
    {
        // "the value in the field" / "the value in the parent's field" conditions legitimately
        // carry no Value at all (ValueFieldId is the comparison target instead) — don't let the
        // empty-value skip below drop them. "ask the user" conditions DO still fall through this
        // skip when left unresolved (no Value AND no ValueFieldId) — that's the intended no-op
        // behavior documented at the call site in RunReportQueryHandler.
        var isParentFieldComparison = ParentFieldScope.IsParentFieldMode(cond.ValueMode) && cond.ValueFieldId.HasValue;
        var isFieldToFieldComparison = isParentFieldComparison
            || (string.Equals(cond.ValueMode, "field", StringComparison.OrdinalIgnoreCase) && cond.ValueFieldId.HasValue);

        // Skip empty filter values for operators that require a value
        if (cond.Operator is not ("isEmpty" or "isNotEmpty") && string.IsNullOrEmpty(cond.Value) && !isFieldToFieldComparison)
            return null;

        // In a summary query (parentScope set) a Lookup is filtered on the parent column it pulls
        // down, typed as that field — see LookupColumnExpr.
        AppField? lookupAsSource = null;
        string? lookupCol = null;
        var rowAlias = lookupAlias ?? ChildAlias;
        if (ReadsLookupInSql(cond.FieldId, parentScope, lookupAlias, sqlLookupFids) && fieldLookup != null && fieldLookup.TryGetValue(cond.FieldId, out var lookupField)
            && SummaryLookupSources.IsLookup(lookupField) && LookupColumnExpr(lookupField, rowAlias, fieldLookup) is { } lookupExpr)
        {
            lookupCol = lookupExpr;
            lookupAsSource = new AppField
            {
                Fid = lookupField.Fid,
                TypeCode = SummaryLookupSources.Settings(lookupField)?.SourceTypeCode ?? "Text",
            };
        }

        // Skip formula/computed fields — they have no physical column; filtered in-memory instead.
        if (lookupCol is null && fieldLookup != null && fieldLookup.TryGetValue(cond.FieldId, out var checkField)
            && PhysicalNaming.IsComputedTypeCode(checkField.TypeCode))
            return null;

        // Use physical column name or resolved Fid/Id column name
        AppField? resolvedField = null;
        string col;
        if (lookupCol is not null)
        {
            resolvedField = lookupAsSource;
            col = lookupCol;
        }
        else if (cond.FieldId == -1)
        {
            col = "PublicId";
        }
        else if (fieldLookup != null && fieldLookup.TryGetValue(cond.FieldId, out var f))
        {
            resolvedField = f;
            col = ResolveColumnName(f, cond.FieldId);
        }
        else
        {
            col = cond.FieldId switch
            {
                1 => "CreatedOn",
                2 => "ModifiedOn",
                3 => "Id",
                4 => "CreatedBy",
                5 => "ModifiedBy",
                _ => PhysicalNaming.ColumnName((int)cond.FieldId)
            };
        }

        // Range field: SubField "start" targets f_{fid}, "end" targets f_{fid}_e (never a lookup —
        // summaries refuse range lookups in criteria)
        if (lookupCol is null && resolvedField != null && PhysicalNaming.IsRangeTypeCode(resolvedField.TypeCode) && !string.IsNullOrWhiteSpace(cond.SubField))
        {
            col = cond.SubField == "end"
                ? PhysicalNaming.EndColumnName((int)cond.FieldId)
                : PhysicalNaming.ColumnName((int)cond.FieldId);
        }
        var pname = $"fv{i++}";

        // For Address JSON sub-fields use JSON_VALUE; range fields already have the correct column resolved above
        string colExpr;
        var isRangeSubField = resolvedField != null && PhysicalNaming.IsRangeTypeCode(resolvedField.TypeCode);
        if (!string.IsNullOrWhiteSpace(cond.SubField) && !isRangeSubField)
        {
            var safeSubField = System.Text.RegularExpressions.Regex.Replace(cond.SubField, "[^a-zA-Z0-9_]", "");
            colExpr = $"JSON_VALUE({col}, '$.{safeSubField}')";
        }
        else
        {
            colExpr = col;
        }

        // "the value in the field" — compare this field's column to another field's column on
        // the same row instead of a literal. Only eq/ne/gt/gte/lt/lte/date_eq are meaningful here
        // (enforced at save time by CommonReportValidationHelpers.FieldComparableOperators; an
        // operator outside that set just falls through to "not supported" below, same handling
        // as an unrecognized operator elsewhere in this method). No SubField-on-target support
        // (Address-subfield-vs-Address-subfield is out of scope) — the target always resolves to
        // its own plain column. Native SQL NULL semantics apply with no special-casing: a NULL on
        // either side makes the comparison false, same as every other operator in this method.
        //
        // "the value in the parent's field" is the same comparison, with the target read from the
        // parent record this child references: a correlated subquery on the parent's primary key,
        // so one query still covers every parent on the page. A blank parent value matches no
        // children. Without a parentScope (i.e. outside a summary query) it's a no-op.
        if (isFieldToFieldComparison)
        {
            i--; // no @pname needed for a column-vs-column comparison — release the reserved slot
            string colExpr2;
            if (isParentFieldComparison)
            {
                if (parentScope is null
                    || !parentScope.ParentFieldsByFid.TryGetValue(cond.ValueFieldId!.Value, out var parentField))
                    return null;
                if (PhysicalNaming.IsComputedTypeCode(parentField.TypeCode) || parentScope.ComputedValues?.ContainsKey(cond.ValueFieldId.Value) == true)
                {
                    // A parent Lookup / Summary / Formula has no column — and a parent Reference compared as the key it
                    // shows holds a Record ID# instead: their values, worked out for the parents being summarized, are
                    // compared instead. None known (or all blank) matches nothing, never everything.
                    var values = parentScope.ComputedValues?.GetValueOrDefault(cond.ValueFieldId.Value);
                    if (values is null || ComputedParentValueExpr(values, parentScope.ReferenceFid, p, ref i) is not { } computedExpr)
                        return "1 = 0";
                    colExpr2 = computedExpr;
                }
                else
                {
                    var parentCol = ResolveColumnName(parentField, cond.ValueFieldId.Value);
                    colExpr2 = $"(SELECT p.{parentCol} FROM {PhysicalNaming.FullTableName(parentScope.ParentTableId)} p "
                             + $"WHERE p.Id = {ChildAlias}.{PhysicalNaming.ColumnName(parentScope.ReferenceFid)})";
                }
            }
            else
            {
                if (fieldLookup == null || !fieldLookup.TryGetValue(cond.ValueFieldId!.Value, out var targetField))
                    return null;
                if (ReadsLookupInSql(cond.ValueFieldId!.Value, parentScope, lookupAlias, sqlLookupFids)
                    && SummaryLookupSources.IsLookup(targetField) && LookupColumnExpr(targetField, rowAlias, fieldLookup) is { } otherLookup)
                    colExpr2 = otherLookup;
                else if (PhysicalNaming.IsComputedTypeCode(targetField.TypeCode))
                    return null;
                else
                    colExpr2 = ResolveColumnName(targetField, cond.ValueFieldId.Value);
            }
            if (cond.Operator == "date_eq")
                return $"CAST({colExpr} AS DATE) = CAST({colExpr2} AS DATE)";
            // contains / does not contain on a user field: the stored ids (a single id or a JSON/comma list) of this
            // field hold any id of the other field. Comma-wrapped so id 1 never matches inside 12.
            // wildcard match against another user field has no pattern to expand — a user is its stored id — so it
            // means the same as contains: the two fields hold a user in common.
            if (cond.Operator is "contains" or "notContains" or "wildcard" or "notWildcard")
            {
                static string Normalized(string expr) =>
                    $"(',' + REPLACE(REPLACE(REPLACE(CAST({expr} AS NVARCHAR(MAX)), '[', ','), ']', ','), '\"', ',') + ',')";
                var holds = $"EXISTS (SELECT 1 FROM STRING_SPLIT({Normalized(colExpr2)}, ',') s "
                          + $"WHERE LTRIM(RTRIM(s.value)) <> '' AND {Normalized(colExpr)} LIKE '%,' + LTRIM(RTRIM(s.value)) + ',%')";
                return cond.Operator is "contains" or "wildcard" ? holds : $"NOT {holds}";
            }
            var sqlOp = cond.Operator switch
            {
                "eq" => "=", "ne" => "<>", "gt" => ">", "gte" => ">=", "lt" => "<", "lte" => "<=",
                _ => null,
            };
            return sqlOp is null ? null : $"{colExpr} {sqlOp} {colExpr2}";
        }

        var isNumericCol = col.Equals("Id", StringComparison.OrdinalIgnoreCase) ||
                           col.Equals("CreatedBy", StringComparison.OrdinalIgnoreCase) ||
                           col.Equals("ModifiedBy", StringComparison.OrdinalIgnoreCase) ||
                           (resolvedField != null && (
                               resolvedField.TypeCode.Equals("Number", StringComparison.OrdinalIgnoreCase) ||
                               resolvedField.TypeCode.Equals("Numeric", StringComparison.OrdinalIgnoreCase) ||
                               resolvedField.TypeCode.Equals("Currency", StringComparison.OrdinalIgnoreCase) ||
                               resolvedField.TypeCode.Equals("Percent", StringComparison.OrdinalIgnoreCase) ||
                               resolvedField.TypeCode.Equals("Rating", StringComparison.OrdinalIgnoreCase) ||
                               resolvedField.TypeCode.Equals("Duration", StringComparison.OrdinalIgnoreCase) ||
                               resolvedField.TypeCode.Equals("RecordId", StringComparison.OrdinalIgnoreCase) ||
                               resolvedField.TypeCode.Equals("Integer", StringComparison.OrdinalIgnoreCase) ||
                               resolvedField.TypeCode.Equals("Float", StringComparison.OrdinalIgnoreCase) ||
                               resolvedField.TypeCode.Equals("NumericRange", StringComparison.OrdinalIgnoreCase) ||
                               (resolvedField.IsSystem && resolvedField.PhysicalColumnName is "Id" or "CreatedBy" or "ModifiedBy")
                            ));

        var isBooleanCol = resolvedField != null && (
            resolvedField.TypeCode.Equals("Boolean", StringComparison.OrdinalIgnoreCase) ||
            resolvedField.TypeCode.Equals("Checkbox", StringComparison.OrdinalIgnoreCase));

        var isDateCol = resolvedField != null && (
            resolvedField.TypeCode.Equals("Date", StringComparison.OrdinalIgnoreCase) ||
            resolvedField.TypeCode.Equals("DateTime", StringComparison.OrdinalIgnoreCase) ||
            resolvedField.TypeCode.Equals("Date_Time", StringComparison.OrdinalIgnoreCase) ||
            resolvedField.TypeCode.Equals("Timestamp", StringComparison.OrdinalIgnoreCase) ||
            // One end of a Date Range (a DATE column) against an instant — the start of a picked day (PipelineEngine's range rules).
            (isRangeSubField && !string.IsNullOrWhiteSpace(cond.SubField) && resolvedField.TypeCode.Equals("DateRange", StringComparison.OrdinalIgnoreCase)));

        // A TIME column: its value is a time of day ("10:30", "10:30:00").
        var isTimeCol = resolvedField != null && resolvedField.TypeCode.Equals("Time", StringComparison.OrdinalIgnoreCase);

        Func<string?, object?> formatVal = rawVal =>
        {
            if (rawVal == null) return null;
            if (isNumericCol)
            {
                if (long.TryParse(rawVal, out var l)) return l;
                if (decimal.TryParse(rawVal, out var d)) return d;
            }
            if (isBooleanCol)
            {
                if (bool.TryParse(rawVal, out var b)) return b;
                if (rawVal == "1") return true;
                if (rawVal == "0") return false;
            }
            if (isDateCol && DateTime.TryParse(rawVal, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var date))
                return date;
            if (isTimeCol && PowerBase.Application.Pipelines.PipelineFilterEvaluator.TryParseTimeOfDay(rawVal, out var time))
                return time;
            return rawVal;
        };

        var isStringCol = resolvedField != null && (
            resolvedField.TypeCode.Equals("Text", StringComparison.OrdinalIgnoreCase) ||
            resolvedField.TypeCode.Equals("MultiLineText", StringComparison.OrdinalIgnoreCase) ||
            resolvedField.TypeCode.Equals("Email", StringComparison.OrdinalIgnoreCase) ||
            resolvedField.TypeCode.Equals("Phone", StringComparison.OrdinalIgnoreCase) ||
            resolvedField.TypeCode.Equals("SingleSelect", StringComparison.OrdinalIgnoreCase) ||
            resolvedField.TypeCode.Equals("MultiSelect", StringComparison.OrdinalIgnoreCase) ||
            resolvedField.TypeCode.Equals("Address", StringComparison.OrdinalIgnoreCase)
        );

        var stringColExpr = isStringCol ? colExpr
            : isNumericCol ? NumberAsShownExpr(colExpr)
            : $"CAST({colExpr} AS NVARCHAR(MAX))";

        // A File column holds its files as JSON ([{"name":"a.pdf","path":…}]): "filename is / contains / starts with / ends with"
        // compare each file's name, never the JSON text — whose path and type "contains" also matched, and which "starts with" /
        // "ends with" could never match. A positive operator holds when any file's name matches, a negated one when none does (a blank
        // value matches neither, as in every other column). Text that is not JSON (an old value holding a link) is compared whole.
        // The trigger filters and the in-memory search read the names the same way (PipelineFilterEvaluator.FileNames).
        if (resolvedField is { TypeCode: "File" } && string.IsNullOrWhiteSpace(cond.SubField) && FileNameComparison(cond.Operator) is { } fileCheck)
        {
            var needle = (cond.Value ?? string.Empty).ToLower();
            p.Add(pname, fileCheck.Kind switch
            {
                "eq" => needle,
                "contains" => $"%{needle}%",
                "startsWith" => $"{needle}%",
                "endsWith" => $"%{needle}",
                _ => TranslateWildcardPattern(cond.Value ?? string.Empty).ToLower(),   // wildcard
            });
            var compare = fileCheck.Kind == "eq" ? $"= @{pname}" : $"LIKE @{pname}";
            var anyName = $"(EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON({colExpr}) = 1 THEN {colExpr} END) WITH (name NVARCHAR(MAX) '$.name') fn "
                        + $"WHERE LOWER(fn.name) {compare}) OR (ISJSON({colExpr}) = 0 AND LOWER({colExpr}) {compare}))";
            return fileCheck.Negated ? $"({colExpr} IS NOT NULL AND NOT {anyName})" : anyName;
        }

        // A date column against a value that is not a date at all (a bare "30" left by a relative date that lost its mode, "true"…):
        // SQL Server would fail the WHOLE query converting it — taking down every record view and report that runs it. No row can
        // equal or be before/after such a value, so the condition simply matches nothing ("is not equal to" matches every row).
        if (IsDateValueColumn(col, resolvedField) && string.IsNullOrWhiteSpace(cond.SubField)
            && cond.Operator is "eq" or "ne" or "gt" or "gte" or "lt" or "lte"
            && !string.IsNullOrWhiteSpace(cond.Value)
            && !DateTime.TryParse(cond.Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AllowWhiteSpaces, out _))
        {
            return cond.Operator == "ne" ? "1 = 1" : "1 = 0";
        }

        // A Date & Time column against a plain date ("is after 09-28-2026", "today", "during the
        // current day" — which arrives here as gte/lte of dates) compares whole days: the date
        // means that day, not its midnight. Otherwise "is on or before today" would drop today's
        // records and "is after today" keep them. Kept sargable: ranges on the column itself.
        if (IsDateTimeColumn(col, resolvedField) && string.IsNullOrWhiteSpace(cond.SubField)
            && cond.Operator is "eq" or "ne" or "gt" or "gte" or "lt" or "lte"
            && DateTime.TryParseExact(cond.Value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var day))
        {
            var nextDay = $"{pname}next";
            p.Add(pname, day);
            p.Add(nextDay, day.AddDays(1));
            return cond.Operator switch
            {
                "eq" => $"({colExpr} >= @{pname} AND {colExpr} < @{nextDay})",
                "ne" => $"({colExpr} < @{pname} OR {colExpr} >= @{nextDay})",
                "gt" => $"{colExpr} >= @{nextDay}",
                "gte" => $"{colExpr} >= @{pname}",
                "lt" => $"{colExpr} < @{pname}",
                _ => $"{colExpr} < @{nextDay}",   // lte
            };
        }

        // "is equal to" / "is not equal to" on a multi-value field compares the SET of values. The stored text is a
        // JSON array or a comma list, so comparing the column to the comma-joined picks only ever matched a list
        // stored exactly that way; here it is: every picked value is in the list, and the list holds no others.
        if ((cond.Operator is "eq" or "ne") && lookupCol is null && string.IsNullOrWhiteSpace(cond.SubField)
            && resolvedField is { TypeCode: "MultiSelect" or "MultiUser" })
        {
            var wanted = (cond.Value ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(v => v.ToLowerInvariant()).Distinct().ToList();
            if (wanted.Count > 0)
            {
                var split = $"STRING_SPLIT(REPLACE(REPLACE(REPLACE({stringColExpr}, '[', ','), ']', ','), '\"', ','), ',')";
                var checks = new List<string>(wanted.Count + 1);
                for (var k = 0; k < wanted.Count; k++)
                {
                    var tokenParam = $"{pname}_{k}";
                    p.Add(tokenParam, wanted[k]);
                    checks.Add($"EXISTS (SELECT 1 FROM {split} s WHERE LOWER(LTRIM(RTRIM(s.value))) = @{tokenParam})");
                }
                checks.Add($"(SELECT COUNT(DISTINCT LOWER(LTRIM(RTRIM(s.value)))) FROM {split} s WHERE LTRIM(RTRIM(s.value)) <> '') = {wanted.Count}");
                var sameSet = $"({string.Join(" AND ", checks)})";
                return cond.Operator == "eq" ? sameSet : $"NOT {sameSet}";
            }
        }

        // A checkbox never set is empty (NULL), and Quickbase reads it as not checked: "= false" / "≠ true" match it too
        // (Quickbase's "is false", e.g. an imported connected-table filter "DuplicateBSQ is false"); "= true" / "≠ false"
        // stay checked only. Plain SQL "= 0" / "<> 1" would skip every empty checkbox.
        if (isBooleanCol && string.IsNullOrWhiteSpace(cond.SubField) && cond.Operator is "eq" or "ne"
            && formatVal(cond.Value) is bool checkedValue)
        {
            var wantsChecked = cond.Operator == "eq" ? checkedValue : !checkedValue;
            p.Add(pname, true);
            return wantsChecked ? $"{colExpr} = @{pname}" : $"({colExpr} IS NULL OR {colExpr} <> @{pname})";
        }

        switch (cond.Operator)
        {
            case "eq":
            {
                var val = formatVal(cond.Value);
                p.Add(pname, val);
                var targetExpr = (isNumericCol && val is string) ? stringColExpr : colExpr;
                return $"{targetExpr} = @{pname}";
            }
            case "ne":
            {
                var val = formatVal(cond.Value);
                p.Add(pname, val);
                var targetExpr = (isNumericCol && val is string) ? stringColExpr : colExpr;
                return $"{targetExpr} <> @{pname}";
            }
            case "gt":
            {
                var val = formatVal(cond.Value);
                p.Add(pname, val);
                var targetExpr = (isNumericCol && val is string) ? stringColExpr : colExpr;
                return $"{targetExpr} > @{pname}";
            }
            case "gte":
            {
                var val = formatVal(cond.Value);
                p.Add(pname, val);
                var targetExpr = (isNumericCol && val is string) ? stringColExpr : colExpr;
                return $"{targetExpr} >= @{pname}";
            }
            case "lt":
            {
                var val = formatVal(cond.Value);
                p.Add(pname, val);
                var targetExpr = (isNumericCol && val is string) ? stringColExpr : colExpr;
                return $"{targetExpr} < @{pname}";
            }
            case "lte":
            {
                var val = formatVal(cond.Value);
                p.Add(pname, val);
                var targetExpr = (isNumericCol && val is string) ? stringColExpr : colExpr;
                return $"{targetExpr} <= @{pname}";
            }
            //case "date_eq": p.Add(pname, formatVal(cond.Value)); return $"CAST({colExpr} AS DATE) = CAST(@{pname} AS DATE)";
            //case "date_ne": p.Add(pname, formatVal(cond.Value)); return $"CAST({colExpr} AS DATE) <> CAST(@{pname} AS DATE)";

            // date_* operators compare a calendar day, not an instant. The column stores a UTC
            // instant (Date Created/Modified are timestamps, not dates), and the picker value is
            // the exact UTC instant of the picked day's local midnight — so CAST(col AS DATE) =
            // CAST(@val AS DATE) truncates the column to its own UTC calendar day, which is not
            // necessarily the local day the user picked (two records "the same local day" can sit
            // on different UTC calendar days depending on time-of-day). A day-window comparison
            // anchored on that local-midnight instant matches the day the user actually picked,
            // regardless of which UTC day each row's timestamp happens to fall on.
            case "date_eq":  p.Add(pname, formatVal(cond.Value)); return $"({colExpr} >= @{pname} AND {colExpr} < DATEADD(day, 1, @{pname}))";
            case "date_ne":  p.Add(pname, formatVal(cond.Value)); return $"NOT ({colExpr} >= @{pname} AND {colExpr} < DATEADD(day, 1, @{pname}))";
            case "date_gt":  p.Add(pname, formatVal(cond.Value)); return $"{colExpr} >= DATEADD(day, 1, @{pname})";
            case "date_gte": p.Add(pname, formatVal(cond.Value)); return $"{colExpr} >= @{pname}";
            case "date_lt":  p.Add(pname, formatVal(cond.Value)); return $"{colExpr} < @{pname}";
            case "date_lte": p.Add(pname, formatVal(cond.Value)); return $"{colExpr} < DATEADD(day, 1, @{pname})";
            case "contains":       p.Add(pname, $"%{cond.Value?.ToLower()}%"); return $"LOWER({stringColExpr}) LIKE @{pname}";
            case "notContains":    p.Add(pname, $"%{cond.Value?.ToLower()}%"); return $"LOWER({stringColExpr}) NOT LIKE @{pname}";
            case "startsWith":     p.Add(pname, $"{cond.Value?.ToLower()}%");  return $"LOWER({stringColExpr}) LIKE @{pname}";
            case "notStartsWith":  p.Add(pname, $"{cond.Value?.ToLower()}%");  return $"LOWER({stringColExpr}) NOT LIKE @{pname}";
            case "endsWith":       p.Add(pname, $"%{cond.Value?.ToLower()}");  return $"LOWER({stringColExpr}) LIKE @{pname}";
            case "notEndsWith":    p.Add(pname, $"%{cond.Value?.ToLower()}");  return $"LOWER({stringColExpr}) NOT LIKE @{pname}";
            case "wildcard":
            {
                p.Add(pname, TranslateWildcardPattern(cond.Value ?? "").ToLower());
                return $"LOWER({stringColExpr}) LIKE @{pname}";
            }
            case "notWildcard":
            {
                p.Add(pname, TranslateWildcardPattern(cond.Value ?? "").ToLower());
                return $"LOWER({stringColExpr}) NOT LIKE @{pname}";
            }
            case "includes":
            case "notIncludes":
            {
                // MultiSelect/MultiUser columns store either a JSON array ("["Red","Blue"]") or a
                // comma list ("Red,Blue") — normalize both into one comma-delimited, comma-wrapped
                // form so a boundary-anchored LIKE can't false-positive-match a substring of a
                // different element (e.g. "includes Red" must not match a stored "Bred").
                var normalizedExpr = $"(',' + REPLACE(REPLACE(REPLACE({stringColExpr}, '[', ','), ']', ','), '\"', ',') + ',')";
                var op = cond.Operator == "includes" ? "LIKE" : "NOT LIKE";
                // The filter builder joins several picked users/choices with commas. "includes" then means the
                // list holds ANY of them, "does not include" that it holds NONE — matching the comma-joined text
                // as one sequence would only ever find lists holding them side by side, in that order.
                var tokens = (cond.Value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (tokens.Length <= 1)
                {
                    p.Add(pname, $"%,{(tokens.Length == 1 ? tokens[0] : cond.Value)?.ToLower()},%");
                    return $"LOWER({normalizedExpr}) {op} @{pname}";
                }
                var parts = new List<string>(tokens.Length);
                for (var t = 0; t < tokens.Length; t++)
                {
                    var tokenParam = t == 0 ? pname : $"{pname}_{t}";
                    p.Add(tokenParam, $"%,{tokens[t].ToLower()},%");
                    parts.Add($"LOWER({normalizedExpr}) {op} @{tokenParam}");
                }
                return $"({string.Join(cond.Operator == "includes" ? " OR " : " AND ", parts)})";
            }
            // '' only means blank in a column that stores text. Anywhere else SQL Server converts
            // it instead: a DECIMAL column throws ("Error converting data type varchar to
            // numeric"), an INT column matches 0 and a DATE column 1900-01-01 — so those check
            // NULL alone. The system columns (Fid 1-5) never store text; any other column whose
            // field isn't known here keeps both checks.
            case "isEmpty":
            case "isNotEmpty":
            {
                i--;
                var storesText = resolvedField is not null
                    ? PhysicalNaming.IsTextStoringTypeCode(resolvedField.TypeCode)
                    : cond.FieldId > 5;
                var isEmpty = cond.Operator == "isEmpty";
                if (!storesText) return isEmpty ? $"{colExpr} IS NULL" : $"{colExpr} IS NOT NULL";
                return isEmpty ? $"({colExpr} IS NULL OR {colExpr} = '')" : $"({colExpr} IS NOT NULL AND {colExpr} <> '')";
            }
            case "in":
            case "notIn":
            {
                var values = ParseValueList(cond.Value);
                if (values.Count == 0) { i--; return null; }
                var op = cond.Operator == "in" ? "IN" : "NOT IN";
                if (isNumericCol && values.Count > SqlInList.MaxParameters)
                {
                    var wholeIds = new List<long>(values.Count);
                    var allLong = true;
                    foreach (var v in values)
                    {
                        if (long.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var lid))
                            wholeIds.Add(lid);
                        else { allLong = false; break; }
                    }
                    if (allLong)
                    {
                        p.Add(pname, JsonSerializer.Serialize(wholeIds));
                        return $"{colExpr} {op} (SELECT k FROM OPENJSON(@{pname}) WITH (k BIGINT '$'))";
                    }
                }
                var names = new List<string>(values.Count);
                var hasNonNumeric = false;
                var formattedValues = new List<object?>(values.Count);
                foreach (var v in values)
                {
                    var fv = formatVal(v);
                    if (fv is string) hasNonNumeric = true;
                    formattedValues.Add(fv);
                }

                for (var idx = 0; idx < formattedValues.Count; idx++)
                {
                    var pn = $"fv{i++}";
                    p.Add(pn, formattedValues[idx]);
                    names.Add($"@{pn}");
                }
                var targetExpr = (isNumericCol && hasNonNumeric) ? stringColExpr : colExpr;
                return $"{targetExpr} {op} ({string.Join(",", names)})";
            }
            default: i--; return null;
        }
    }

    /// <summary>
    /// Parses a filter condition's Value as a list for the "in"/"notIn" operators. The wire
    /// format is a JSON string array (e.g. ["a","b"]) so FilterCondition.Value stays a single
    /// string end to end, no model/schema change needed. Falls back to a comma split for any
    /// caller that sends a plain delimited string instead of JSON.
    /// </summary>
    private static List<string> ParseValueList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    var str = el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText();
                    if (!string.IsNullOrWhiteSpace(str)) list.Add(str.Trim('"'));
                }
                return list;
            }
        }
        catch (JsonException) { /* not JSON — fall through to comma split */ }
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    public async Task<(IReadOnlyList<string> Values, bool ExceedsLimit)> GetDistinctFieldValuesAsync(
        AppTable table, AppField field, int limit, string? subField = null, CancellationToken ct = default,
        IReadOnlyCollection<long>? onlyRowIds = null,
        bool dropUndecryptable = false,
        FilterGroup? scopeFilter = null, IReadOnlyList<AppField>? scopeFields = null, long? scopeRestrictToCreatedBy = null)
    {
        var col = field.IsSystem && !string.IsNullOrEmpty(field.PhysicalColumnName)
            ? field.PhysicalColumnName!
            : PhysicalNaming.ColumnName(field.Fid!.Value);

        string selectExpr;
        string whereExtra = "";
        
        // For Address with a sub-field, use JSON_VALUE
        if (field.TypeCode == "Address" && !string.IsNullOrWhiteSpace(subField))
        {
            var safeSubField = System.Text.RegularExpressions.Regex.Replace(subField, "[^a-zA-Z0-9_]", "");
            selectExpr = $"JSON_VALUE({col}, '$.{safeSubField}')";
            whereExtra = $" AND JSON_VALUE({col}, '$.{safeSubField}') IS NOT NULL AND JSON_VALUE({col}, '$.{safeSubField}') <> ''";
        }
        else
        {
            selectExpr = col;
        }

        var parameters = new DynamicParameters();
        if (onlyRowIds is not null)
        {
            parameters.Add("onlyRowIds", System.Text.Json.JsonSerializer.Serialize(onlyRowIds));
            whereExtra += " AND Id IN (SELECT CAST([value] AS BIGINT) FROM OPENJSON(@onlyRowIds))";
        }
        // A role's View rule as SQL: applied in the same query, over every row (no id list to build or cap).
        if (scopeFilter is not null || scopeRestrictToCreatedBy.HasValue)
            whereExtra += BuildFilterTreeWhere(scopeFilter, parameters, BuildFieldLookup(scopeFields ?? [field]))
                          + BuildOwnerWhere(scopeRestrictToCreatedBy, parameters);

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var encContext = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        // An encrypted app stores every non-system, non-exempt field as ciphertext even when the field's own
        // IsEncrypted flag is off, so the app flag counts too (the same rule every other read path uses).
        bool requiresClientSideDistinct = encContext.IsActive
            && Services.FieldEncryptionContext.StoresCiphertext(field, encContext.IsAppEncrypted);

        // One stored value maps to one dropdown option for every type except MultiSelect (a stored array holds
        // several options), so for those we can stop once limit + 1 distinct values are seen — enough to know
        // the list exceeds the limit — instead of reading every distinct value in the table.
        var canStopEarly = field.TypeCode != "MultiSelect";
        var distinctTop = canStopEarly ? $"TOP ({Math.Max(limit, 1) + 1}) " : "";

        var sql = requiresClientSideDistinct
            ? $"""
                SELECT CAST({selectExpr} AS NVARCHAR(MAX))
                FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0 AND {col} IS NOT NULL AND CAST({col} AS NVARCHAR(MAX)) <> ''{whereExtra}
              """
            : $"""
                SELECT DISTINCT {distinctTop}CAST({selectExpr} AS NVARCHAR(MAX))
                FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0 AND {col} IS NOT NULL AND CAST({col} AS NVARCHAR(MAX)) <> ''{whereExtra}
              """;

        IEnumerable<string> processedValues;
        if (requiresClientSideDistinct)
        {
            // Encrypted values can only be de-duplicated after decrypting, so stream the rows and stop as soon
            // as enough distinct plaintext values are found rather than decrypting the whole table.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await foreach (var v in connection.QueryUnbufferedAsync<string>(sql, parameters).WithCancellation(ct))
            {
                if (string.IsNullOrWhiteSpace(v)) continue;
                if (dropUndecryptable)
                {
                    // DecryptValueAsync hands back the input on failure; here a value that is not decryptable
                    // is left out rather than offered as ciphertext.
                    try { seen.Add(await _encryptionService.DecryptDataAsync(v, encContext.WrappedDek!, QueryContext.TenantId, table.AppId, ct)); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { continue; }
                }
                else
                {
                    seen.Add(await encContext.DecryptValueAsync(v, ct));
                }
                if (canStopEarly && seen.Count > limit) break;
            }
            processedValues = seen.Where(v => !string.IsNullOrWhiteSpace(v));
        }
        else
        {
            var rawValues = await connection.QueryAsync<string>(new CommandDefinition(sql, parameters, cancellationToken: ct));
            processedValues = rawValues.Where(v => !string.IsNullOrWhiteSpace(v));
        }
        
        if (field.TypeCode == "MultiSelect")
        {
            processedValues = processedValues
                .SelectMany(v => 
                {
                    try 
                    {
                        if (v.TrimStart().StartsWith("["))
                        {
                            return System.Text.Json.JsonSerializer.Deserialize<string[]>(v) ?? Array.Empty<string>();
                        }
                    } 
                    catch { }
                    return v.Split(',');
                })
                .Select(v => v.Trim())
                .Where(v => !string.IsNullOrWhiteSpace(v));
        }
        else if (field.TypeCode == "Phone")
        {
            // Extract just the phone number from stored JSON {"number":"...","ext":"..."}
            // Ignore the extension completely for dropdown filters, as requested by user
            processedValues = processedValues.Select(v =>
            {
                try
                {
                     using var doc = System.Text.Json.JsonDocument.Parse(v);
                    if (doc.RootElement.TryGetProperty("number", out var numProp))
                    {
                       var num = numProp.GetString();
                    if (!string.IsNullOrWhiteSpace(num)) return $"{v}|{num}";
                    }
                }   
                catch { }
                return v;
            }).Where(v => v != null && !string.IsNullOrWhiteSpace(v));
        }
        else if (field.TypeCode == "Address" && string.IsNullOrWhiteSpace(subField))
        {
            // No sub-field specified: return empty so the frontend uses text mode
            return (new List<string>(), false);
        }
        // User/MultiUser name resolution intentionally does NOT happen here — CreatedBy/
        // ModifiedBy/User-typed columns store a plain BIGINT user id (core.[User].Id), not a
        // meta.AppUser.PublicId GUID, and meta.AppUser lives in the TENANT database this
        // repository is already connected to, while the actual user directory (core.[User])
        // is in the CONTROL database, reached only through IUserRepository. A previous version
        // tried to resolve names in-line here via `CAST(UserPublicId AS NVARCHAR(36))` against
        // meta.AppUser — that join could never match a plain integer id against a GUID column,
        // so it silently fell back to "id" as its own "name" for every value (the "2|2" bug).
        // GetDistinctFieldValuesQueryHandler resolves names afterward via IUserRepository,
        // the same control-DB lookup RunReportQueryHandler.ResolveUserNamesAsync already uses
        // for the main record grid.

        var distinctList = processedValues.Distinct().ToList();
        bool exceedsLimit = distinctList.Count > limit;
        
        var results = distinctList.Take(limit).OrderBy(v => v).ToList();
        
        return (results, exceedsLimit);
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ReadRowsForFormulaAsync(AppTable table, IReadOnlyList<AppField> fields,
        long afterId, int take, CancellationToken ct = default, IReadOnlyList<PowerBase.Application.Compute.ParentKeyRead>? parentKeys = null)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        // The same columns ApplyUniqueFormulasAsync reads for a save, so the scan and the save work the formula out from the same values.
        var rows = await connection.QueryAsync(new CommandDefinition(
            $"SELECT TOP (@take) Id, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy{BuildFieldColumnList(fields)} " +
            $"FROM {PhysicalNaming.FullTableName(table.Id)} WHERE IsDeleted = 0 AND Id > @afterId ORDER BY Id",
            new { take, afterId }, commandTimeout: 300, cancellationToken: ct));
        var list = rows
            .Select(r => (IDictionary<string, object?>)((IDictionary<string, object?>)r).ToDictionary(kv => kv.Key, kv => kv.Value is DBNull ? null : kv.Value))
            .ToList();
        // In an encrypted app the formula is worked out from the plain values, as the save and the worker do.
        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        await enc.DecryptRowsAsync(list, fields, ct);
        if (parentKeys is { Count: > 0 })
            await Compute.ParentKeyValues.ApplyAsync(connection, null, parentKeys, list, DecryptParentKeys(connection, null), ct);
        return list.Select(r => (IReadOnlyDictionary<string, object?>)(Dictionary<string, object?>)r).ToList();
    }

    public async Task<bool> HasDuplicatesAsync(AppTable table, AppField field, CancellationToken ct = default)
    {
        var col = PhysicalNaming.ColumnName(field.Fid!.Value);
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);

        if (enc.IsActive && NeedsDecrypt(enc, field))
        {
            var sqlEnc = $"""
                SELECT {col} FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0 AND {col} IS NOT NULL
                """;
            var rawCiphers = await connection.QueryAsync<string>(new CommandDefinition(sqlEnc, cancellationToken: ct));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cipher in rawCiphers)
            {
                if (string.IsNullOrEmpty(cipher)) continue;
                try
                {
                    var decrypted = await enc.DecryptValueAsync(cipher, ct);
                    var key = decrypted?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(key) && !seen.Add(key))
                        return true;
                }
                catch { }
            }
            return false;
        }

        var sql = $"""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT {col} FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0 AND {col} IS NOT NULL
                GROUP BY {col} HAVING COUNT(*) > 1
            ) THEN 1 ELSE 0 END AS BIT)
            """;
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(sql, cancellationToken: ct));
    }

    public async Task<bool> HasValueDuplicateAsync(AppTable table, AppField field, object value, long? excludeRecordId = null, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var col = PhysicalNaming.ColumnName(field.Fid!.Value);
        await using var ownedConnection = transaction is null ? await ConnectionFactory.CreateAsync(ct) : null;
        var connection = transaction?.Connection ?? ownedConnection!;
        var enc = await GetEncryptionContextAsync(connection, table.AppId, transaction, ct);

        if (enc.IsActive && NeedsDecrypt(enc, field))
        {
            var targetStr = value?.ToString()?.Trim();
            if (string.IsNullOrEmpty(targetStr)) return false;

            var sqlEnc = $"""
                SELECT {col} FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0 AND {col} IS NOT NULL
                  AND (@excludeRecordId IS NULL OR Id <> @excludeRecordId)
                """;
            var rawCiphers = await connection.QueryAsync<string>(
                new CommandDefinition(sqlEnc, new { excludeRecordId }, transaction, cancellationToken: ct));

            foreach (var cipher in rawCiphers)
            {
                if (string.IsNullOrEmpty(cipher)) continue;
                try
                {
                    var decrypted = await enc.DecryptValueAsync(cipher, ct);
                    if (string.Equals(decrypted?.Trim(), targetStr, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
            }
            return false;
        }

        var sql = $"""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0 AND {col} = @value
                  AND (@excludeRecordId IS NULL OR Id <> @excludeRecordId)
            ) THEN 1 ELSE 0 END AS BIT)
            """;

        // When called mid-write (e.g. bulk upsert's per-row constraint check), the caller's own
        // transaction may already hold locks on this table from earlier rows in the same commit.
        // Opening a second connection here — instead of reusing transaction.Connection — makes
        // that second connection block on those locks under READ COMMITTED, while the first
        // connection sits waiting for THIS call to return: a self-deadlock that only resolves via
        // command timeout ("Execution Timeout Expired"). Same fix as UpdateAsync/CreateAsync.
        if (transaction is not null)
        {
            return await transaction.Connection!.ExecuteScalarAsync<bool>(
                new CommandDefinition(sql, new { value, excludeRecordId }, transaction, cancellationToken: ct));
        }

        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(sql, new { value, excludeRecordId }, cancellationToken: ct));
    }

    public async Task<long?> FindValueDuplicateIdAsync(AppTable table, AppField field, object value, long? excludeRecordId = null, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var col = PhysicalNaming.ColumnName(field.Fid!.Value);
        await using var ownedConnection = transaction is null ? await ConnectionFactory.CreateAsync(ct) : null;
        // Reuses the caller's transaction connection for the same self-deadlock reason as HasValueDuplicateAsync.
        var connection = transaction?.Connection ?? ownedConnection!;
        var enc = await GetEncryptionContextAsync(connection, table.AppId, transaction, ct);

        if (enc.IsActive && NeedsDecrypt(enc, field))
        {
            var targetStr = value?.ToString()?.Trim();
            if (string.IsNullOrEmpty(targetStr)) return null;
            var sqlEnc = $"""
                SELECT Id, {col} AS V FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0 AND {col} IS NOT NULL
                  AND (@excludeRecordId IS NULL OR Id <> @excludeRecordId)
                ORDER BY Id
                """;
            var rows = await connection.QueryAsync<(long Id, string V)>(
                new CommandDefinition(sqlEnc, new { excludeRecordId }, transaction, cancellationToken: ct));
            foreach (var (id, cipher) in rows)
            {
                if (string.IsNullOrEmpty(cipher)) continue;
                try
                {
                    var decrypted = await enc.DecryptValueAsync(cipher, ct);
                    if (string.Equals(decrypted?.Trim(), targetStr, StringComparison.OrdinalIgnoreCase))
                        return id;
                }
                catch { }
            }
            return null;
        }

        var sql = $"""
            SELECT MIN(Id) FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE IsDeleted = 0 AND {col} = @value
              AND (@excludeRecordId IS NULL OR Id <> @excludeRecordId)
            """;
        return await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(sql, new { value, excludeRecordId }, transaction, cancellationToken: ct));
    }

    public async Task<bool> FieldValuesAreEncryptedAsync(AppTable table, AppField field, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        await using var ownedConnection = transaction is null ? await ConnectionFactory.CreateAsync(ct) : null;
        var connection = transaction?.Connection ?? ownedConnection!;
        var enc = await GetEncryptionContextAsync(connection, table.AppId, transaction, ct);
        return enc.IsActive && NeedsDecrypt(enc, field);
    }

    public async Task<IReadOnlyList<string>> GetAllValuesForUniqueCheckAsync(AppTable table, AppField field, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var col = PhysicalNaming.ColumnName(field.Fid!.Value);
        await using var ownedConnection = transaction is null ? await ConnectionFactory.CreateAsync(ct) : null;
        var connection = transaction?.Connection ?? ownedConnection!;
        var enc = await GetEncryptionContextAsync(connection, table.AppId, transaction, ct);
        var sql = $"SELECT CAST({col} AS NVARCHAR(MAX)) FROM {PhysicalNaming.FullTableName(table.Id)} WHERE IsDeleted = 0 AND {col} IS NOT NULL";
        var raw = await connection.QueryAsync<string>(new CommandDefinition(sql, transaction: transaction, cancellationToken: ct));
        var decrypt = enc.IsActive && NeedsDecrypt(enc, field);
        var values = new List<string>();
        foreach (var cipher in raw)
        {
            if (string.IsNullOrEmpty(cipher)) continue;
            // Same reading as HasValueDuplicateAsync: a value that does not decrypt is compared as stored.
            var plain = decrypt ? await enc.DecryptValueAsync(cipher, ct) : cipher;
            if (!string.IsNullOrEmpty(plain)) values.Add(plain);
        }
        return values;
    }

    public async Task<IReadOnlySet<int>> GetExistingValueIndexesAsync(AppTable table, AppField field, IReadOnlyList<object> values, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var existing = new HashSet<int>();
        if (values.Count == 0) return existing;
        var col = PhysicalNaming.ColumnName(field.Fid!.Value);
        await using var ownedConnection = transaction is null ? await ConnectionFactory.CreateAsync(ct) : null;
        var connection = transaction?.Connection ?? ownedConnection!;
        var enc = await GetEncryptionContextAsync(connection, table.AppId, transaction, ct);
        if (enc.IsActive && NeedsDecrypt(enc, field))
            throw new NotSupportedException("An encrypted field's values cannot be compared in SQL; use HasValueDuplicateAsync.");
        // Same equality as HasValueDuplicateAsync ("col = value"), asked for a whole chunk of values at once.
        foreach (var chunk in Enumerable.Range(0, values.Count).Chunk(1000))
        {
            var parameters = new BulkParameters();
            var rowsSql = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                parameters.Add("v" + i, values[chunk[i]]);
                parameters.Add("i" + i, chunk[i]);
                rowsSql[i] = $"(@v{i}, @i{i})";
            }
            var sql = $"""
                SELECT v.idx FROM (VALUES {string.Join(",", rowsSql)}) AS v(val, idx)
                WHERE EXISTS (SELECT 1 FROM {PhysicalNaming.FullTableName(table.Id)} WHERE IsDeleted = 0 AND {col} = v.val)
                """;
            foreach (var idx in await connection.QueryAsync<int>(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct)))
                existing.Add(idx);
        }
        return existing;
    }

    public async Task<bool> HasNullsAsync(AppTable table, AppField field, CancellationToken ct = default)
    {
        var col = PhysicalNaming.ColumnName(field.Fid!.Value);
        var sql = $"""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0 AND ({col} IS NULL OR CAST({col} AS NVARCHAR(MAX)) = '')
            ) THEN 1 ELSE 0 END AS BIT)
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(sql, cancellationToken: ct));
    }

    public async Task<bool> HasAnyRecordsAsync(AppTable table, CancellationToken ct = default)
    {
        var sql = $"""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0
            ) THEN 1 ELSE 0 END AS BIT)
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(sql, cancellationToken: ct));
    }

    public async Task<bool> HasAnyDataAsync(AppTable table, AppField field, CancellationToken ct = default)
    {
        var col = PhysicalNaming.ColumnName(field.Fid!.Value);
        var sql = $"""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0 AND {col} IS NOT NULL AND CAST({col} AS NVARCHAR(MAX)) <> ''
            ) THEN 1 ELSE 0 END AS BIT)
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(sql, cancellationToken: ct));
    }

    private static IReadOnlyDictionary<string, object?> ToDictionary(dynamic row)
    {
        var dict = (IDictionary<string, object>)row;
        return dict.ToDictionary(kvp => kvp.Key, kvp => kvp.Value == DBNull.Value ? null : (object?)kvp.Value, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<int> SanitizeTableEncryptedDataAsync(AppTable table, IReadOnlyList<AppField> fields, CancellationToken ct = default)
    {
        var encryptedFields = fields.Where(f => f.IsEncrypted && f.Fid.HasValue && !PhysicalNaming.IsComputedTypeCode(f.TypeCode)).ToList();
        if (encryptedFields.Count == 0) return 0;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var enc = await GetEncryptionContextAsync(connection, table.AppId, null, ct);
        if (!enc.IsActive) return 0;

        int updatedCount = 0;
        int page = 1;
        const int pageSize = 500;

        var encryptedCols = encryptedFields.Select(f => PhysicalNaming.ColumnName(f.Fid!.Value)).ToList();
        var selectCols = string.Join(", ", encryptedCols.Prepend("Id").Prepend("PublicId"));

        while (true)
        {
            var selectSql = $"""
                SELECT {selectCols}
                FROM {PhysicalNaming.FullTableName(table.Id)}
                WHERE IsDeleted = 0
                ORDER BY Id
                OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
                """;

            var rows = (await connection.QueryAsync<dynamic>(new CommandDefinition(selectSql, new { offset = (page - 1) * pageSize, pageSize }, cancellationToken: ct))).ToList();
            if (rows.Count == 0) break;

            foreach (var row in rows)
            {
                var rowDict = (IDictionary<string, object?>)row;
                var recordId = (long)rowDict["Id"]!;
                var publicId = (Guid)rowDict["PublicId"]!;

                var fieldsToUpdate = new Dictionary<string, object?>();
                var plainSearchableValues = new Dictionary<long, object?>();

                foreach (var field in encryptedFields)
                {
                    var col = PhysicalNaming.ColumnName(field.Fid!.Value);
                    if (rowDict.TryGetValue(col, out var val) && val is string cipherStr && !string.IsNullOrEmpty(cipherStr))
                    {
                        var isEncrypted = false;
                        string? decryptedVal = null;
                        try
                        {
                            decryptedVal = await enc.DecryptValueAsync(cipherStr, ct);
                            await _encryptionService.DecryptDataAsync(cipherStr, enc.WrappedDek!, QueryContext.TenantId, table.AppId, ct);
                            isEncrypted = true;
                        }
                        catch
                        {
                            isEncrypted = false;
                        }

                        if (!isEncrypted)
                        {
                            var cipher = await enc.EncryptValueAsync(field, cipherStr, ct);
                            fieldsToUpdate[col] = cipher;
                            plainSearchableValues[field.Fid.Value] = cipherStr;
                        }
                        else
                        {
                            plainSearchableValues[field.Fid.Value] = decryptedVal;
                        }
                    }
                }

                if (fieldsToUpdate.Count > 0)
                {
                    var setClauses = fieldsToUpdate.Keys.Select(k => $"{k} = @{k}");
                    var updateSql = $"""
                        UPDATE {PhysicalNaming.FullTableName(table.Id)}
                        SET {string.Join(", ", setClauses)}, ModifiedOn = SYSUTCDATETIME()
                        WHERE Id = @recordId
                        """;

                    var updateParams = new DynamicParameters(fieldsToUpdate);
                    updateParams.Add("recordId", recordId);

                    await connection.ExecuteAsync(new CommandDefinition(updateSql, updateParams, cancellationToken: ct));
                    updatedCount++;

                    var allSearchableFields = fields.Where(f => f.IsSearchable || f.IsFilterable).ToList();
                    var searchPayload = new Dictionary<string, object?>();

                    var searchableCols = allSearchableFields
                        .Where(f => f.Fid.HasValue && !PhysicalNaming.IsComputedTypeCode(f.TypeCode))
                        .Select(f => PhysicalNaming.ColumnName(f.Fid!.Value))
                        .ToList();

                    if (searchableCols.Count > 0)
                    {
                        var searchSelectSql = $"""
                            SELECT {string.Join(", ", searchableCols)}
                            FROM {PhysicalNaming.FullTableName(table.Id)}
                            WHERE Id = @recordId
                            """;
                        var rawRecord = await connection.QueryFirstOrDefaultAsync<dynamic>(new CommandDefinition(searchSelectSql, new { recordId }, cancellationToken: ct));
                        if (rawRecord != null)
                        {
                            var recDict = (IDictionary<string, object?>)rawRecord;
                            foreach (var sf in allSearchableFields)
                            {
                                if (!sf.Fid.HasValue) continue;
                                var colName = PhysicalNaming.ColumnName(sf.Fid.Value);
                                if (recDict.TryGetValue(colName, out var v))
                                {
                                    if (!sf.IsSearchable)
                                    {
                                        searchPayload[sf.Fid.Value.ToString()] = null;
                                    }
                                    else if (sf.IsEncrypted)
                                    {
                                        if (plainSearchableValues.TryGetValue(sf.Fid.Value, out var pv))
                                        {
                                            searchPayload[sf.Fid.Value.ToString()] = pv;
                                        }
                                        else if (v is string cStr)
                                        {
                                            searchPayload[sf.Fid.Value.ToString()] = await enc.DecryptValueAsync(cStr, ct);
                                        }
                                    }
                                    else
                                    {
                                        searchPayload[sf.Fid.Value.ToString()] = v;
                                    }
                                }
                            }
                        }
                    }

                    var msg = new PowerBase.Application.Common.Models.SearchIndexMessage
                    {
                        Action = PowerBase.Application.Common.Models.IndexAction.Upsert,
                        TenantId = QueryContext.TenantId,
                        AppId = table.AppId,
                        TableId = table.Id,
                        RecordPublicId = publicId,
                        Payload = searchPayload.Count > 0 ? searchPayload : null
                    };

                    await RecordSearchChangesAsync([msg], null, ct);
                    _ = _messagePublisher.PublishAsync(msg, default);
                }
            }

            page++;
        }

        return updatedCount;
    }
}
