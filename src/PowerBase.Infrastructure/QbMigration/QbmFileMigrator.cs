using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.QbMigration;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Services;

namespace PowerBase.Infrastructure.QbMigration;

/// <summary>PowerBase refused the API token (401/403). The files command stops: it never works around PowerBase's auth.</summary>
public sealed class QbmApiAuthException(int status) : Exception($"PowerBase refused the API token ({status}). Nothing more was uploaded; check PowerBase--ApiToken.")
{
    public int Status { get; } = status;
}

/// <summary>Uploads and reads back files through PowerBase's own file endpoints (apps/{app}/files/upload, .../download), with the
/// migration's PowerBase API token. The worker never holds storage keys: PowerBase stores the bytes where it stores every upload.</summary>
public sealed class QbmPowerBaseFiles(HttpClient http, Guid appPublicId)
{
    public sealed record Stored(string Name, string Path, long Size, string Type);

    public async Task<Stored> UploadAsync(byte[] bytes, string fileName, string contentType, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(file, "file", fileName);
        using var response = await http.PostAsync($"apps/{appPublicId}/files/upload", form, ct);
        await EnsureAsync(response, "upload", ct);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var data = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
        string S(string name) => data.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
        var size = data.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : -1;
        return new Stored(S("name"), S("path"), size, S("type"));
    }

    /// <summary>The stored bytes, through PowerBase's download endpoint. The file name in the url is a placeholder: names never go in urls.</summary>
    public async Task<byte[]> DownloadAsync(string path, CancellationToken ct)
    {
        using var response = await http.GetAsync($"apps/{appPublicId}/files/download?path={Uri.EscapeDataString(path)}&fileName=file", ct);
        await EnsureAsync(response, "download", ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = (int)response.StatusCode;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new QbmApiAuthException(status);
        var body = await response.Content.ReadAsStringAsync(ct);
        throw new HttpRequestException($"PowerBase file {what} answered {status}: {(body.Length <= 300 ? body : body[..300])}", null, response.StatusCode);
    }
}

/// <summary>Copies QuickBase file attachments (every version) into the PowerBase File fields of records the migration loaded.
/// Per record: download each version from QuickBase, upload it through PowerBase's API, then write the File value in PowerBase's
/// own shape (current file + older versions as revisions), encrypted when the app or field is, with a search outbox row, in one
/// transaction that only succeeds if the record hasn't changed meanwhile (RowVersion). Records already holding the same versions
/// are skipped, so it can be run any number of times. Logs and issues carry ids only, never file or user names.</summary>
public sealed class QbmFileMigrator(long tenantId, ITenantConnectionFactory connections, IEncryptionService encryption, QuickBaseHttpClient quickBase,
    QbmPowerBaseFiles? files, ILogger logger)
{
    /// <param name="MaxUploadBytes">Largest file PowerBase's upload endpoint takes. FilesController.Upload sets no RequestSizeLimit, so
    /// Kestrel's default request limit (30,000,000 bytes, multipart form included) applies; a bigger upload is cut off and the App Service
    /// front end answers 502. Such a file is reported as QBM_FILE_TOO_LARGE without sending it.</param>
    public sealed record Options(bool DryRun, bool Verify, int PageSize = 200, long MaxUploadBytes = DefaultMaxUploadBytes);

    /// <summary>Kestrel's default MaxRequestBodySize less room for the multipart form around the file.</summary>
    public const long DefaultMaxUploadBytes = 30_000_000 - 64 * 1024;

    public sealed class Counts
    {
        public int Records, Copied, AlreadyCopied, Conflicts, Failed, NotMigrated, Versions, Trimmed;
        public long Bytes;
        public void Add(Counts o)
        {
            Records += o.Records; Copied += o.Copied; AlreadyCopied += o.AlreadyCopied; Conflicts += o.Conflicts; Failed += o.Failed;
            NotMigrated += o.NotMigrated; Versions += o.Versions; Trimmed += o.Trimmed; Bytes += o.Bytes;
        }
        public override string ToString() =>
            $"{Records} records with files: {Copied} copied ({Versions} versions, {Bytes:N0} bytes), {AlreadyCopied} already there, " +
            $"{Conflicts} different in PowerBase (left alone), {NotMigrated} not loaded by the migration, {Failed} failed" +
            (Trimmed > 0 ? $"; {Trimmed} with more versions than the PowerBase field keeps" : "");
    }

    /// <summary>Copies one QuickBase file field of one table. Issues for the qbm.Issue table are added to <paramref name="issues"/>.</summary>
    public async Task<Counts> CopyFieldAsync(string qbTableId, AppTable table, AppField field, Options options, List<QbIssue> issues, CancellationToken ct)
    {
        var fid = field.Fid!.Value;
        var counts = new Counts();
        var column = PhysicalNaming.ColumnName(fid);
        var limit = QbFileValues.RevisionLimit(await SettingsAsync(table.Id, fid, ct));
        var encryptionContext = await ResolveEncryptionAsync(table.AppId, field, needKey: !options.DryRun, ct);

        long after = 0;
        while (true)
        {
            var page = await quickBase.QueryAsync(qbTableId, [QbSystemFids.RecordId, fid],
                $"{{{fid}.XEX.''}}AND{{{QbSystemFids.RecordId}.GT.{after.ToString(CultureInfo.InvariantCulture)}}}", 0, options.PageSize, ct);
            if (page.Rows.Count == 0) break;
            after = page.Rows.Max(r => r.RecordId);
            var pbRows = await RowsAsync(table, column, page.Rows.Select(r => r.RecordId).ToList(), ct);

            foreach (var row in page.Rows)
            {
                ct.ThrowIfCancellationRequested();
                var rid = row.RecordId;
                var versions = row.Values.TryGetValue(fid, out var value) ? QbFileValues.Versions(value) : [];
                if (versions.Count == 0) continue;
                counts.Records++;

                if (!pbRows.TryGetValue(rid, out var pb) || pb.IsDeleted || pb.PublicId != QbmChunkLoader.StablePublicId(table.Id, rid))
                {
                    counts.NotMigrated++;
                    issues.Add(new("warning", "QBM_FILE_NOT_MIGRATED", pb is null || pb.IsDeleted
                        ? $"Record {rid} is not in PowerBase table {table.Id} (not loaded, or deleted); its file was not copied."
                        : $"Record {rid} in PowerBase table {table.Id} was not created by the migration; its file was not copied.", rid, fid));
                    continue;
                }

                var kept = QbFileValues.Keep(versions, limit);
                if (kept.Count < versions.Count)
                {
                    counts.Trimmed++;
                    issues.Add(new("info", "QBM_FILE_VERSIONS_TRIMMED",
                        $"Record {rid}: QuickBase has {versions.Count} versions; the PowerBase field keeps {limit}, so the newest {limit} are copied.", rid, fid));
                }

                var existing = pb.Value is null ? null : encryptionContext.IsActive ? await encryptionContext.DecryptValueAsync(pb.Value, ct) : pb.Value;
                switch (QbFileValues.Decide(existing, kept))
                {
                    case QbFileDecision.AlreadyCopied:
                        counts.AlreadyCopied++;
                        continue;
                    case QbFileDecision.Conflict:
                        counts.Conflicts++;
                        issues.Add(new("warning", "QBM_FILE_CONFLICT",
                            $"Record {rid}: PowerBase already has a different file in field {fid}; left as it is.", rid, fid));
                        continue;
                }

                if (options.DryRun)
                {
                    counts.Copied++;
                    counts.Versions += kept.Count;
                    continue;
                }

                // Where a failure happened, for the log and the issue: step, version, size (ids and numbers only).
                var step = "download";
                int? at = null;
                long? size = null;
                try
                {
                    var uploaded = new List<QbUploadedFileVersion>();
                    long bytes = 0;
                    foreach (var v in kept)
                    {
                        (step, at, size) = ("download", v.Number, null);
                        var content = await quickBase.DownloadFileAsync(qbTableId, rid, fid, v.Number, ct);
                        size = content.Length;
                        if (content.Length == 0) throw new QbmFileException("QBM_FILE_FAILED", "the file is empty in QuickBase");
                        if (content.Length > options.MaxUploadBytes)
                            throw new QbmFileException("QBM_FILE_TOO_LARGE", $"larger than PowerBase's upload limit ({options.MaxUploadBytes:N0} bytes); not sent");
                        var type = QbFileValues.ContentType(v.FileName);
                        step = "upload";
                        var stored = await files!.UploadAsync(content, v.FileName, type, ct);
                        if (stored.Size != content.Length || string.IsNullOrWhiteSpace(stored.Path))
                            throw new QbmFileException("QBM_FILE_FAILED", $"PowerBase stored {stored.Size} bytes");
                        step = "verify";
                        if (options.Verify && !SHA256.HashData(await files.DownloadAsync(stored.Path, ct)).AsSpan().SequenceEqual(SHA256.HashData(content)))
                            throw new QbmFileException("QBM_FILE_FAILED", "the bytes PowerBase serves back differ from QuickBase's");
                        uploaded.Add(new(v, string.IsNullOrWhiteSpace(stored.Name) ? v.FileName : stored.Name, stored.Path, stored.Size,
                            string.IsNullOrWhiteSpace(stored.Type) ? type : stored.Type));
                        bytes += content.Length;
                    }

                    (step, at, size) = ("write", null, null);
                    var json = QbFileValues.Build(uploaded, v => RevisionId(table.Id, rid, fid, v.Number));
                    var storedValue = encryptionContext.IsActive && FieldEncryptionContext.StoresCiphertext(field, encryptionContext.IsAppEncrypted)
                        ? await encryptionContext.EncryptValueAsync(field, json, ct) : json;
                    if (!await WriteAsync(table, column, pb, storedValue, ct))
                    {
                        counts.Failed++;
                        issues.Add(new("warning", "QBM_FILE_RECORD_CHANGED",
                            $"Record {rid} changed in PowerBase while its file was copied; nothing was written. Run files again.", rid, fid));
                        continue;
                    }
                    counts.Copied++;
                    counts.Versions += uploaded.Count;
                    counts.Bytes += bytes;
                    logger.LogInformation("Table {Table} record {Record} field {Fid}: {Versions} versions copied", table.Id, rid, fid, uploaded.Count);
                }
                catch (Exception ex) when (ex is QbmFileException or QuickBaseRequestException or QuickBaseTimeoutException or HttpRequestException)
                {
                    counts.Failed++;
                    var status = StatusOf(ex);
                    logger.LogWarning("Table {Table} record {Record} field {Fid}: file not copied at {Step} of version {Version} ({Bytes} bytes): {Error} {Status}",
                        table.Id, rid, fid, step, at, size, ex.GetType().Name, status);
                    var where = $"{step}{(at is { } n ? $" of version {n}" : "")}{(size is { } b ? $" ({b:N0} bytes)" : "")}";
                    issues.Add(new("error", ex is QbmFileException fe ? fe.Code : "QBM_FILE_FAILED",
                        $"Record {rid} field {fid}: {where} failed{(status is { } st ? $" (HTTP {st})" : "")}: {ex.Message}", rid, fid));
                }
            }
        }
        return counts;
    }

    /// <summary>A copy that failed for this record only; the run goes on. <see cref="Code"/> is the qbm.Issue code.</summary>
    private sealed class QbmFileException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    /// <summary>The HTTP status behind a failure, when there was one (QuickBase or PowerBase).</summary>
    public static int? StatusOf(Exception ex) => ex switch
    {
        QuickBaseRequestException q => q.Status,
        HttpRequestException { StatusCode: { } code } => (int)code,
        _ => null,
    };

    private sealed class PbRow
    {
        public long Id { get; set; }
        public Guid PublicId { get; set; }
        public bool IsDeleted { get; set; }
        public byte[] RowVersion { get; set; } = [];
        public string? Value { get; set; }
    }

    private async Task<string?> SettingsAsync(long tableId, int fid, CancellationToken ct)
    {
        await using var conn = await connections.CreateAsync(ct);
        return await conn.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT Settings FROM meta.AppField WHERE AppTableId = @tableId AND Fid = @fid AND IsDeleted = 0", new { tableId, fid }, cancellationToken: ct));
    }

    private async Task<Dictionary<long, PbRow>> RowsAsync(AppTable table, string column, IReadOnlyList<long> ids, CancellationToken ct)
    {
        await using var conn = await connections.CreateAsync(ct);
        var rows = await conn.QueryAsync<PbRow>(new CommandDefinition($"""
            SELECT Id, PublicId, IsDeleted, RowVersion, CAST({column} AS NVARCHAR(MAX)) AS Value
            FROM {PhysicalNaming.FullTableName(table.Id)}
            WHERE Id IN (SELECT CAST([value] AS BIGINT) FROM OPENJSON(@ids))
            """, new { ids = JsonSerializer.Serialize(ids) }, commandTimeout: 300, cancellationToken: ct));
        return rows.ToDictionary(r => r.Id);
    }

    /// <summary>Writes the value only if the record is still the migrated one and unchanged since it was read (RowVersion), and queues
    /// it for search in the same transaction, as a PowerBase record write does. ModifiedOn stays QuickBase's.</summary>
    private async Task<bool> WriteAsync(AppTable table, string column, PbRow row, string value, CancellationToken ct)
    {
        await using var conn = await connections.CreateAsync(ct);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var changed = await conn.ExecuteAsync(new CommandDefinition($"""
                UPDATE {PhysicalNaming.FullTableName(table.Id)} SET {column} = @value
                WHERE Id = @id AND PublicId = @publicId AND IsDeleted = 0 AND RowVersion = @rowVersion
                """, new { value, id = row.Id, publicId = row.PublicId, rowVersion = row.RowVersion }, tx, cancellationToken: ct));
            if (changed != 1)
            {
                await tx.RollbackAsync(CancellationToken.None);
                return false;
            }
            await conn.ExecuteAsync(new CommandDefinition("""
                IF OBJECT_ID('meta.SearchOutbox') IS NOT NULL
                    INSERT INTO meta.SearchOutbox (TableId, AppId, RecordPublicId, Action, Version)
                    VALUES (@tableId, @appId, @publicId, 0, @version)
                """, new { tableId = table.Id, appId = table.AppId, publicId = row.PublicId, version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>Encryption, failing closed as the loader does: the app's flag is read without swallowing errors, and nothing is written
    /// if the field must be encrypted but no key is active. <paramref name="needKey"/> is false for a dry run, which only reads.</summary>
    private async Task<FieldEncryptionContext> ResolveEncryptionAsync(long appId, AppField field, bool needKey, CancellationToken ct)
    {
        await using var conn = await connections.CreateAsync(ct);
        await conn.OpenAsync(ct);
        var appEncrypted = await conn.QuerySingleOrDefaultAsync<bool?>(new CommandDefinition(
            "SELECT IsEncrypted FROM meta.App WHERE Id = @appId AND IsDeleted = 0", new { appId }, cancellationToken: ct))
            ?? throw new InvalidOperationException($"App {appId} does not exist.");
        var enc = await FieldEncryptionContext.ResolveAsync(conn, appId, tenantId, encryption, null, ct);
        if (enc.IsAppEncrypted != appEncrypted)
            throw new InvalidOperationException("Could not read the app's encryption settings; nothing was written.");
        var needed = FieldEncryptionContext.StoresCiphertext(field, appEncrypted);
        if (needed && needKey && !enc.IsActive) await enc.EnsureDekAsync(conn, null, ct);
        if (needed && needKey && !enc.IsActive)
            throw new InvalidOperationException("The File field needs encryption but no encryption key is active; nothing was written.");
        return enc;
    }

    /// <summary>The same revision id for the same QuickBase version every run (name-based, like the records' PublicIds).</summary>
    public static string RevisionId(long tableId, long recordId, int fid, int version)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"qbm-file:{tableId}:{recordId}:{fid}:{version}"));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }
}
