using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.QbMigration;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Services;

namespace PowerBase.Infrastructure.QbMigration;

/// <summary>Writes one chunk of QuickBase records into its PowerBase table, keeping the QuickBase Record IDs.
/// One transaction per chunk: delete whatever an earlier attempt left in the range, bulk copy the rows with their
/// own ids, mark the chunk done, commit. So a chunk can be replayed any number of times (a retry after a commit whose
/// reply was lost gives the same rows, not a duplicate-key failure), and "done" in the ledger always means committed.
/// Encrypted fields are encrypted exactly as a normal record write does, and the load stops if encryption is needed
/// but cannot be confirmed (it never falls back to plain text).</summary>
public sealed class QbmChunkLoader(ITenantConnectionFactory connections, IEncryptionService encryption)
{
    // Namespace for the stable PublicIds of migrated records (RFC 4122 name-based ids).
    private static readonly Guid PublicIdNamespace = new("5b3e8c64-2f4f-4a0e-9a8e-6d1f0c7b2a91");

    public sealed record Result(int RowsWritten, byte[] Checksum);

    /// <summary>The fields a load writes: the given Fids that are real, writable storage columns.</summary>
    public static List<AppField> WrittenFields(IReadOnlyList<AppField> fields, IEnumerable<long> fids)
    {
        var wanted = fids.ToHashSet();
        return fields.Where(f => f.Fid.HasValue && wanted.Contains(f.Fid.Value) && !f.IsSystem && !f.IsDeleted
                                 && !PhysicalNaming.IsComputedTypeCode(f.TypeCode) && !PhysicalNaming.IsRangeTypeCode(f.TypeCode)).ToList();
    }

    public async Task<Result> LoadAsync(long tenantId, AppTable table, IReadOnlyList<AppField> fields, long chunkId, QbRange range,
        IReadOnlyList<QbTransformedRow> rows, CancellationToken ct = default)
    {
        if (rows.Any(r => r.RecordId < range.From || r.RecordId >= range.To))
            throw new InvalidOperationException($"A row is outside chunk range {range.From}..{range.To - 1}.");

        await using var conn = await connections.CreateAsync(ct);
        await conn.OpenAsync(ct);
        var data = await BuildAsync(conn, tenantId, table, fields, rows, ct);

        var checksum = Checksum(rows);
        var tableName = PhysicalNaming.FullTableName(table.Id);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await EnsureNoPowerBaseRecordsAsync(conn, tx, table, "Id >= @from AND Id < @to", new { from = range.From, to = range.To }, ct);
            // A reload must not lose the file attachments the files command copied (a record copy never carries them).
            var fileColumns = FileColumns(fields);
            if (fileColumns.Count > 0)
                // No parameters on purpose, so the #table outlives this statement (the range bounds are numbers).
                await conn.ExecuteAsync(new CommandDefinition(
                    $"SELECT Id, {string.Join(", ", fileColumns)} INTO #qbm_files FROM {tableName} WHERE Id >= {range.From} AND Id < {range.To} " +
                    $"AND ({string.Join(" OR ", fileColumns.Select(c => $"{c} IS NOT NULL"))})",
                    transaction: tx, commandTimeout: 600, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition(
                // A replay clears the chunk's earlier rows first. On a wide table (Sessions: 163 columns, 39 indexes) 12,000 rows take longer
                // than SQL's 30 s default when several chunks run at once and the database throttles log writes.
                $"DELETE FROM {tableName} WHERE Id >= @from AND Id < @to", new { from = range.From, to = range.To }, tx, commandTimeout: 600, cancellationToken: ct));
            await BulkAsync(conn, tx, tableName, data, ct);
            if (fileColumns.Count > 0)
                await conn.ExecuteAsync(new CommandDefinition($"""
                    UPDATE t SET {string.Join(", ", fileColumns.Select(c => $"t.{c} = k.{c}"))}
                    FROM {tableName} t JOIN #qbm_files k ON k.Id = t.Id;
                    DROP TABLE #qbm_files;
                    """, transaction: tx, commandTimeout: 600, cancellationToken: ct));

            var marked = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE qbm.Chunk SET Status = 'done', RowsRead = @count, RowsWritten = @count, Checksum = @checksum,
                       LastError = NULL, FinishedOn = SYSUTCDATETIME()
                WHERE Id = @chunkId AND FromRecordId = @from AND ToRecordId = @to
                """, new { count = rows.Count, checksum, chunkId, from = range.From, to = range.To }, tx, cancellationToken: ct));
            if (marked != 1) throw new InvalidOperationException($"Chunk {chunkId} for range {range.From}..{range.To - 1} is not in the ledger.");

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
        return new Result(rows.Count, checksum);
    }

    /// <summary>Final sync: replaces the given records (changed in QuickBase since the load) with their current values, keeping
    /// their Record IDs and PublicIds, in one transaction. A record that isn't in PowerBase yet is added.</summary>
    public async Task<int> UpsertAsync(long tenantId, AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<QbTransformedRow> rows,
        CancellationToken ct = default)
    {
        if (rows.Count == 0) return 0;
        if (rows.Select(r => r.RecordId).Distinct().Count() != rows.Count) throw new InvalidOperationException("The same record is in the batch twice.");
        await using var conn = await connections.CreateAsync(ct);
        await conn.OpenAsync(ct);
        var data = await BuildAsync(conn, tenantId, table, fields, rows, ct);
        var tableName = PhysicalNaming.FullTableName(table.Id);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var ids = JsonSerializer.Serialize(rows.Select(r => r.RecordId));
            await EnsureNoPowerBaseRecordsAsync(conn, tx, table, "Id IN (SELECT CAST([value] AS BIGINT) FROM OPENJSON(@ids))", new { ids }, ct);
            // File attachments aren't part of a record copy (the files command copies them): keep the ones already there.
            var fileColumns = FileColumns(fields);
            if (fileColumns.Count > 0)
                // No parameters on purpose: a parameterized batch runs in its own scope and its #table would be gone afterwards.
                // The ids are numbers (long), so writing them into the statement is safe.
                await conn.ExecuteAsync(new CommandDefinition(
                    $"SELECT Id, {string.Join(", ", fileColumns)} INTO #qbm_files FROM {tableName} WHERE Id IN ({string.Join(",", rows.Select(r => r.RecordId))})",
                    transaction: tx, commandTimeout: 600, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition(
                $"DELETE FROM {tableName} WHERE Id IN (SELECT CAST([value] AS BIGINT) FROM OPENJSON(@ids))",
                new { ids }, tx, commandTimeout: 600, cancellationToken: ct));
            await BulkAsync(conn, tx, tableName, data, ct);
            if (fileColumns.Count > 0)
                await conn.ExecuteAsync(new CommandDefinition($"""
                    UPDATE t SET {string.Join(", ", fileColumns.Select(c => $"t.{c} = k.{c}"))}
                    FROM {tableName} t JOIN #qbm_files k ON k.Id = t.Id;
                    DROP TABLE #qbm_files;
                    """, transaction: tx, commandTimeout: 600, cancellationToken: ct));
            await QueueSearchAsync(conn, tx, table, rows.Select(r => StablePublicId(table.Id, r.RecordId)).ToList(), SearchUpsert, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
        return rows.Count;
    }

    /// <summary>The physical columns of the table's File fields (their values are written by the files command, never by a copy).</summary>
    public static List<string> FileColumns(IReadOnlyList<AppField> fields) =>
        fields.Where(f => f.Fid.HasValue && !f.IsDeleted && !f.IsSystem && f.TypeCode == "File")
              .Select(f => PhysicalNaming.ColumnName(f.Fid!.Value)).Distinct().ToList();

    /// <summary>Loads and syncs replace rows by Record ID. A row in the way that the migration didn't copy (its PublicId isn't the
    /// stable one) was created in PowerBase, and the same Record ID now names a different QuickBase record: replacing it would
    /// destroy a PowerBase record, so nothing is written and the operator decides.</summary>
    private static async Task EnsureNoPowerBaseRecordsAsync(SqlConnection conn, SqlTransaction tx, AppTable table, string where, object args, CancellationToken ct)
    {
        var rows = await conn.QueryAsync<(long Id, Guid PublicId)>(new CommandDefinition(
            $"SELECT Id, PublicId FROM {PhysicalNaming.FullTableName(table.Id)} WITH (UPDLOCK, HOLDLOCK) WHERE {where}", args, tx, commandTimeout: 600, cancellationToken: ct));
        var foreign = rows.Where(r => r.PublicId != StablePublicId(table.Id, r.Id)).Select(r => r.Id).OrderBy(id => id).ToList();
        if (foreign.Count > 0) throw new QbmRecordIdCollisionException(table.Name, foreign);
    }

    /// <summary>Final sync: marks records deleted (IsDeleted = 1), the way PowerBase deletes a record, and removes them from
    /// search. Returns how many changed.</summary>
    public async Task<int> MarkDeletedAsync(AppTable table, IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return 0;
        await using var conn = await connections.CreateAsync(ct);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var deleted = (await conn.QueryAsync<Guid>(new CommandDefinition($"""
                UPDATE {PhysicalNaming.FullTableName(table.Id)} SET IsDeleted = 1, ModifiedOn = SYSUTCDATETIME()
                OUTPUT inserted.PublicId
                WHERE IsDeleted = 0 AND Id IN (SELECT CAST([value] AS BIGINT) FROM OPENJSON(@ids))
                """, new { ids = JsonSerializer.Serialize(ids) }, tx, commandTimeout: 600, cancellationToken: ct))).AsList();
            await QueueSearchAsync(conn, tx, table, deleted, SearchDelete, ct);
            await tx.CommitAsync(ct);
            return deleted.Count;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private const byte SearchUpsert = 0, SearchDelete = 1; // IndexAction values, as meta.SearchOutbox stores them

    /// <summary>Asks PowerBase to update search for these records: rows in meta.SearchOutbox, written in the same transaction as the
    /// records (as a normal record write does), which the API's search outbox relay sends to the indexer. Upserts are re-read from
    /// the table by the indexer. Does nothing on a database without the outbox (migration 086 not run).</summary>
    private static async Task QueueSearchAsync(SqlConnection conn, SqlTransaction tx, AppTable table, IReadOnlyList<Guid> publicIds, byte action, CancellationToken ct)
    {
        if (publicIds.Count == 0) return;
        await conn.ExecuteAsync(new CommandDefinition("""
            IF OBJECT_ID('meta.SearchOutbox') IS NOT NULL
                INSERT INTO meta.SearchOutbox (TableId, AppId, RecordPublicId, Action, Version)
                SELECT @tableId, @appId, CAST([value] AS UNIQUEIDENTIFIER), @action, @version FROM OPENJSON(@ids)
            """, new { tableId = table.Id, appId = table.AppId, action, version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                       ids = JsonSerializer.Serialize(publicIds) }, tx, commandTimeout: 600, cancellationToken: ct));
    }

    private async Task<DataTable> BuildAsync(SqlConnection conn, long tenantId, AppTable table, IReadOnlyList<AppField> fields,
        IReadOnlyList<QbTransformedRow> rows, CancellationToken ct)
    {
        var written = WrittenFields(fields, rows.SelectMany(r => r.Values.Keys));
        var enc = await ResolveEncryptionAsync(conn, tenantId, table.AppId, written, ct);

        var data = new DataTable();
        data.Columns.Add("Id", typeof(long));
        data.Columns.Add("PublicId", typeof(Guid));
        data.Columns.Add("IsDeleted", typeof(bool));
        data.Columns.Add("CreatedOn", typeof(DateTime));
        data.Columns.Add("CreatedBy", typeof(long));
        data.Columns.Add("ModifiedOn", typeof(DateTime));
        data.Columns.Add("ModifiedBy", typeof(long));
        foreach (var f in written) data.Columns.Add(PhysicalNaming.ColumnName(f.Fid!.Value), typeof(object));

        foreach (var row in rows)
        {
            var dr = data.NewRow();
            dr["Id"] = row.RecordId;
            dr["PublicId"] = StablePublicId(table.Id, row.RecordId);
            dr["IsDeleted"] = false;
            dr["CreatedOn"] = row.CreatedOn ?? DateTime.UtcNow;
            dr["CreatedBy"] = row.CreatedBy;
            dr["ModifiedOn"] = row.ModifiedOn is { } mo ? mo : DBNull.Value;
            dr["ModifiedBy"] = row.ModifiedBy is { } mb ? mb : DBNull.Value;
            var stored = await enc.EncryptValuesAsync(fields, row.Values, ct);
            foreach (var f in written)
            {
                var raw = stored.TryGetValue(f.Fid!.Value, out var v) ? v : null;
                var blank = raw is null || (raw is string s && s.Length == 0 && !PhysicalNaming.IsTextStoringTypeCode(f.TypeCode));
                dr[PhysicalNaming.ColumnName(f.Fid.Value)] = blank ? DBNull.Value : raw!;
            }
            data.Rows.Add(dr);
        }
        return data;
    }

    private static async Task BulkAsync(SqlConnection conn, SqlTransaction tx, string tableName, DataTable data, CancellationToken ct)
    {
        using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.CheckConstraints, tx)
            { DestinationTableName = tableName, BulkCopyTimeout = 600, BatchSize = Math.Max(1, data.Rows.Count) };
        foreach (DataColumn c in data.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        await bulk.WriteToServerAsync(data, ct);
    }

    /// <summary>Encryption, failing closed: the app's flag is read here without swallowing errors, and the load stops if
    /// a field must be encrypted but no key is active. (FieldEncryptionContext.ResolveAsync treats any error as "not
    /// encrypted", which is fine for reads but would write plain text here.)</summary>
    private async Task<FieldEncryptionContext> ResolveEncryptionAsync(SqlConnection conn, long tenantId, long appId, List<AppField> written, CancellationToken ct)
    {
        var appEncrypted = await conn.QuerySingleOrDefaultAsync<bool?>(new CommandDefinition(
            "SELECT IsEncrypted FROM meta.App WHERE Id = @appId AND IsDeleted = 0", new { appId }, cancellationToken: ct))
            ?? throw new InvalidOperationException($"App {appId} does not exist.");
        var needed = written.Any(f => FieldEncryptionContext.StoresCiphertext(f, appEncrypted));

        var enc = await FieldEncryptionContext.ResolveAsync(conn, appId, tenantId, encryption, null, ct);
        if (enc.IsAppEncrypted != appEncrypted)
            throw new InvalidOperationException("Could not read the app's encryption settings; nothing was written.");
        if (needed && !enc.IsActive) await enc.EnsureDekAsync(conn, null, ct);
        if (needed && !enc.IsActive)
            throw new InvalidOperationException("Fields need encryption but no encryption key is active; nothing was written.");
        return enc;
    }

    /// <summary>The same PublicId every time a record is loaded, so replays and reruns don't change it.</summary>
    public static Guid StablePublicId(long tableId, long recordId)
    {
        var ns = PublicIdNamespace.ToByteArray();
        SwapGuidBytes(ns);
        var name = Encoding.UTF8.GetBytes($"{tableId}:{recordId}");
        var hash = SHA1.HashData([.. ns, .. name]);
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50); // version 5
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        SwapGuidBytes(bytes);
        return new Guid(bytes);
    }

    private static void SwapGuidBytes(byte[] b)
    {
        (b[0], b[3]) = (b[3], b[0]);
        (b[1], b[2]) = (b[2], b[1]);
        (b[4], b[5]) = (b[5], b[4]);
        (b[6], b[7]) = (b[7], b[6]);
    }

    /// <summary>SHA-256 over the transformed rows in Record ID order (plain values, before encryption). Validation computes the
    /// same over what PowerBase reads back (decrypted) to prove every value arrived unchanged.</summary>
    public static byte[] Checksum(IEnumerable<QbTransformedRow> rows)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in rows.OrderBy(r => r.RecordId))
        {
            var canonical = JsonSerializer.Serialize(new
            {
                id = row.RecordId,
                v = row.Values.OrderBy(kv => kv.Key).Select(kv => new object?[] { kv.Key, QbValueCanonical.Of(kv.Value) }),
            });
            sha.AppendData(Encoding.UTF8.GetBytes(canonical));
            sha.AppendData([10]);
        }
        return sha.GetHashAndReset();
    }
}

/// <summary>A load or sync would replace records created in PowerBase that hold the same Record IDs as QuickBase records.</summary>
public sealed class QbmRecordIdCollisionException(string table, IReadOnlyList<long> ids)
    : InvalidOperationException($"{table}: Record ID# {string.Join(", ", ids.Take(20))}{(ids.Count > 20 ? $" and {ids.Count - 20} more" : "")} " +
        "were created in PowerBase after the load, and QuickBase now has its own records with these ids. Nothing was written. " +
        "Records must not be created in PowerBase before switch-over; move or delete those PowerBase records (after checking with the app owner), then sync again.")
{
    public IReadOnlyList<long> Ids { get; } = ids;
}
