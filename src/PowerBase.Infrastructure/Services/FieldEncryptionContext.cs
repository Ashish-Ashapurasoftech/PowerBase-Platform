using PowerBase.Application.Records;
using System.Data;
using Dapper;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// Resolves the wrapped DEK for an App and provides transparent per-field
/// encrypt / decrypt helpers.  All callers (List, GetById, Create, Update)
/// go through this single class so that encryption logic is never duplicated.
///
/// Rules:
///  - If the App is NOT encrypted (IsEncrypted = 0), both methods are no-ops
///    — existing apps are completely unaffected.
///  - If the App IS encrypted, ALL non-system data fields are automatically
///    encrypted on write and decrypted on read.  No per-field flag needed.
///  - System fields (Id, CreatedOn, ModifiedOn, CreatedBy, ModifiedBy) are
///    never encrypted so queries / ordering continue to work normally.
/// </summary>
public sealed class FieldEncryptionContext
{
    private readonly IEncryptionService _encryptionService;
    private readonly long _tenantId;
    private readonly long _appId;
    private string? _wrappedDek;   // null → encryption not active

    private FieldEncryptionContext(IEncryptionService svc, long tenantId, long appId, string? wrappedDek)
    {
        _encryptionService = svc;
        _tenantId = tenantId;
        _appId = appId;
        _wrappedDek = wrappedDek;
    }

    /// <summary>A context over an already-known wrapped DEK, without reading it from the tenant database (tests, and callers that hold it).</summary>
    internal static FieldEncryptionContext Create(IEncryptionService encryptionService, long tenantId, long appId, string? wrappedDek, bool isAppEncrypted, TimeZoneInfo? timeZone = null) =>
        new(encryptionService, tenantId, appId, wrappedDek) { IsAppEncrypted = isAppEncrypted, TimeZone = timeZone ?? TimeZoneInfo.Utc };

    /// <summary>Whether encryption is active (DEK is available).</summary>
    public bool IsActive => !string.IsNullOrEmpty(_wrappedDek);

    /// <summary>The wrapped data encryption key (DEK).</summary>
    public string? WrappedDek => _wrappedDek;

    /// <summary>Whether the App is marked as globally encrypted.</summary>
    public bool IsAppEncrypted { get; private set; }

    /// <summary>The app's time zone (UTC when it has none or the context was built without one): how a Date &amp; Time value written
    /// without a zone is read. It rides on this context because every record write and read already looks the app up for encryption.</summary>
    public TimeZoneInfo TimeZone { get; private set; } = TimeZoneInfo.Utc;

    // ------------------------------------------------------------------
    // Factory
    // ------------------------------------------------------------------

    private sealed class AppEncryptionInfo
    {
        public string? SecurityOptions { get; set; }
        public bool IsEncrypted { get; set; }
        public string? TimeZoneId { get; set; }
    }

    /// <summary>
    /// Resolves the DEK from the tenant DB using an already-open connection.
    /// Returns a context whose <see cref="IsActive"/> is false when the App
    /// is not encrypted — all subsequent calls become no-ops.
    /// </summary>
    public static async Task<FieldEncryptionContext> ResolveAsync(
        IDbConnection tenantConnection,
        long appId,
        long tenantId,
        IEncryptionService encryptionService,
        IDbTransaction? transaction = null,
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT SecurityOptions, IsEncrypted, TimeZoneId
            FROM meta.App
            WHERE Id = @appId AND IsDeleted = 0
            """;

        string? wrappedDek = null;
        bool isAppEncrypted = false;
        var timeZone = TimeZoneInfo.Utc;
        try
        {
            var row = await tenantConnection.QuerySingleOrDefaultAsync<AppEncryptionInfo>(
                new CommandDefinition(sql, new { appId }, transaction, cancellationToken: ct));

            if (row != null)
            {
                isAppEncrypted = row.IsEncrypted;
                timeZone = PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc(row.TimeZoneId);
                string? secOpts = row.SecurityOptions;
                if (!string.IsNullOrWhiteSpace(secOpts) && secOpts.TrimStart().StartsWith("{"))
                {
                    var settings = System.Text.Json.JsonSerializer.Deserialize<
                        PowerBase.Domain.ValueObjects.AppSecurityOptionsSettings>(
                            secOpts,
                            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    wrappedDek = settings?.WrappedDek;
                }
            }
        }
        catch (Exception ex)
        {
            // Any failure → treat app as non-encrypted; no crash
            Console.WriteLine($"Error in ResolveAsync: {ex}");
        }

        var ctx = new FieldEncryptionContext(encryptionService, tenantId, appId, wrappedDek);
        ctx.IsAppEncrypted = isAppEncrypted;
        ctx.TimeZone = timeZone;
        return ctx;
    }

    /// <summary>
    /// Lazily generates and persists a Master Encryption Key (DEK) for the App if it doesn't have one.
    /// Used when a user enables field-level encryption on an unencrypted app.
    /// </summary>
    public async Task EnsureDekAsync(IDbConnection tenantConnection, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        if (IsActive) return;

        _wrappedDek = await _encryptionService.GenerateAndWrapDekAsync(_tenantId, _appId, ct);
        
        const string selectSql = "SELECT SecurityOptions FROM meta.App WHERE Id = @appId";
        var existingSecOpts = await tenantConnection.QuerySingleOrDefaultAsync<string>(
            new CommandDefinition(selectSql, new { appId = _appId }, transaction, cancellationToken: ct));

        PowerBase.Domain.ValueObjects.AppSecurityOptionsSettings settings;
        if (!string.IsNullOrWhiteSpace(existingSecOpts) && existingSecOpts.TrimStart().StartsWith("{"))
        {
            settings = System.Text.Json.JsonSerializer.Deserialize<PowerBase.Domain.ValueObjects.AppSecurityOptionsSettings>(
                existingSecOpts,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? new PowerBase.Domain.ValueObjects.AppSecurityOptionsSettings();
        }
        else
        {
            settings = new PowerBase.Domain.ValueObjects.AppSecurityOptionsSettings();
        }

        settings.WrappedDek = _wrappedDek;
        var json = System.Text.Json.JsonSerializer.Serialize(settings);
        
        const string sql = "UPDATE meta.App SET SecurityOptions = @json WHERE Id = @appId";
        await tenantConnection.ExecuteAsync(new CommandDefinition(sql, new { json, appId = _appId }, transaction, cancellationToken: ct));
    }

    // ------------------------------------------------------------------
    // Helpers: which fields to encrypt
    // ------------------------------------------------------------------

    /// <summary>
    /// If App is globally encrypted, encrypt ALL non-system fields.
    /// Otherwise, encrypt ONLY non-system fields explicitly marked as IsEncrypted = true.
    /// Reference fields are never encrypted (see PhysicalNaming.IsEncryptionExemptTypeCode).
    /// </summary>
    private IEnumerable<AppField> FieldsToEncrypt(IEnumerable<AppField> fields)
        => fields.Where(f => f.Fid.HasValue && StoresCiphertext(f, this.IsAppEncrypted));

    /// <summary>Whether <paramref name="field"/>'s column holds ciphertext: every non-system, non-exempt field of an encrypted App,
    /// otherwise only a field flagged IsEncrypted. Anything that reads the column raw (e.g. to index it) must decrypt exactly these.</summary>
    public static bool StoresCiphertext(AppField field, bool appEncrypted) =>
        !field.IsSystem
        && !PhysicalNaming.IsEncryptionExemptTypeCode(field.TypeCode)
        && (appEncrypted || field.IsEncrypted);

    // ------------------------------------------------------------------
    // Encrypt helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// What a client wrote into the Date &amp; Time fields, read as UTC instants in the app's zone (see <see cref="RecordInstantValues"/>).
    /// Runs before encryption and before the values are bound or sent to the search index, so all of them see the same instant.
    /// </summary>
    public IReadOnlyDictionary<long, object?> ToInstants(IReadOnlyList<AppField> fields, IReadOnlyDictionary<long, object?> values) =>
        RecordInstantValues.ToInstants(fields, values, TimeZone);

    /// <summary>
    /// Encrypts plaintext values for ALL non-system fields when the App is
    /// encrypted.  Returns a new dictionary — the original is never mutated.
    /// If encryption is not active, returns the same reference unchanged.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, object?>> EncryptValuesAsync(
        IReadOnlyList<AppField> fields,
        IReadOnlyDictionary<long, object?> values,
        CancellationToken ct = default)
    {
        if (!IsActive) return values;

        var toEncrypt = FieldsToEncrypt(fields).ToList();
        if (toEncrypt.Count == 0) return values;

        var copy = new Dictionary<long, object?>(values);
        foreach (var f in toEncrypt)
        {
            var key = (long)f.Fid!.Value;
            if (copy.TryGetValue(key, out var raw) && raw is not null)
            {
                string plainText;
                if (raw is System.Text.Json.JsonElement je)
                {
                    plainText = je.ValueKind == System.Text.Json.JsonValueKind.String ? je.GetString() ?? string.Empty : je.GetRawText();
                }
                else if (raw is DateTime dt)
                {
                    plainText = dt.ToString("o");
                }
                else
                {
                    plainText = raw.ToString() ?? string.Empty;
                }

                if (!string.IsNullOrEmpty(plainText))
                {
                    copy[key] = await _encryptionService.EncryptDataAsync(plainText, _wrappedDek!, _tenantId, _appId, ct);
                }
            }
        }
        return copy;
    }

    // ------------------------------------------------------------------
    // Decrypt helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Decrypts ALL non-system field values inside a row dictionary
    /// (keyed by physical column name).  Mutates the dictionary in-place.
    /// Any decryption failure is swallowed so legacy plaintext rows in a
    /// newly-encrypted app are returned as-is rather than crashing.
    /// </summary>
    public Task DecryptRowAsync(
        IDictionary<string, object?> row,
        IEnumerable<AppField> fields,
        CancellationToken ct = default)
    {
        RecordInstantValues.TagRowInstants(row, fields);
        if (!IsActive) return Task.CompletedTask;
        return DecryptRowAsync(row, ColumnsToCheck(FieldsToEncrypt(fields)), ct);
    }

    /// <summary>The columns a field's value can sit under in a row: its f_{fid} column, its mapped physical column, its bare Fid.
    /// Worked out once per field, not once per row.</summary>
    private static string[][] ColumnsToCheck(IEnumerable<AppField> fieldsToDecrypt) =>
        fieldsToDecrypt.Select(f =>
        {
            var colsToCheck = new List<string> { PhysicalNaming.ColumnName(f.Fid!.Value) };
            if (!string.IsNullOrWhiteSpace(f.PhysicalColumnName) && !colsToCheck.Contains(f.PhysicalColumnName, StringComparer.OrdinalIgnoreCase))
                colsToCheck.Add(f.PhysicalColumnName);
            if (!colsToCheck.Contains(f.Fid!.Value.ToString(), StringComparer.OrdinalIgnoreCase))
                colsToCheck.Add(f.Fid.Value.ToString());
            return colsToCheck.ToArray();
        }).ToArray();

    private async Task DecryptRowAsync(IDictionary<string, object?> row, string[][] columnsByField, CancellationToken ct)
    {
        HashSet<string>? decryptedCols = null;

        foreach (var colsToCheck in columnsByField)
        {
            foreach (var col in colsToCheck)
            {
                if (row.TryGetValue(col, out var val) && val is string cipher && !string.IsNullOrEmpty(cipher))
                {
                    try
                    {
                        var plain = await DecryptOrNullAsync(cipher, ct);
                        if (plain is null)
                        {
                            Console.WriteLine($"[DECRYPT ERROR] Col {col}: not a ciphertext of this app's key");
                            continue;   // leave value as-is — may be a legacy plaintext row
                        }
                        row[col] = plain;
                        (decryptedCols ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(col);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[DECRYPT ERROR] Col {col}: {ex.Message}");
                        /* leave value as-is — may be a legacy plaintext row */
                    }
                }
            }
        }

        // Safety Net: if row has any remaining string values that match ciphertext length/format, attempt to decrypt them.
        // Found without copying the row and without any crypto: only a value that LOOKS like a sealed value (Base64, nonce + tag
        // or more) is tried, and a miss is a null, not an exception.
        List<string>? candidates = null;
        foreach (var (key, val) in row)
        {
            if (decryptedCols is not null && decryptedCols.Contains(key)) continue;
            if (val is string str && str.Length >= 40 && !str.Contains(' ') && AesGcmCodec.LooksLikeCiphertext(str))
                (candidates ??= []).Add(key);
        }
        if (candidates is null) return;

        foreach (var key in candidates)
        {
            try
            {
                var decrypted = await DecryptOrNullAsync((string)row[key]!, ct);
                if (!string.IsNullOrEmpty(decrypted))
                {
                    row[key] = decrypted;
                }
            }
            catch
            {
                // Not ciphertext or decrypt failed, leave as-is
            }
        }
    }

    /// <summary>
    /// The plaintext of <paramref name="value"/>, or <c>null</c> when it is not a ciphertext of this app's key. With a service that can
    /// say so without throwing (<see cref="IEncryptionTryDecrypt"/>, both real ones) a miss costs nothing; any other service falls back
    /// to <see cref="IEncryptionService.DecryptDataAsync"/>, whose failure is an exception the caller catches, as it always did.
    /// </summary>
    private async ValueTask<string?> DecryptOrNullAsync(string value, CancellationToken ct) =>
        _encryptionService is IEncryptionTryDecrypt fast
            ? await fast.TryDecryptDataAsync(value, _wrappedDek!, _tenantId, _appId, ct)
            : await _encryptionService.DecryptDataAsync(value, _wrappedDek!, _tenantId, _appId, ct);

    /// <summary>Encrypts a single string value.</summary>
    public async Task<string> EncryptValueAsync(AppField field, string plainText, CancellationToken ct = default)
    {
        if (!IsActive || string.IsNullOrEmpty(plainText)) return plainText;
        return await _encryptionService.EncryptDataAsync(plainText, _wrappedDek!, _tenantId, _appId, ct);
    }

    /// <summary>Decrypts a single string value. Swallows failures and returns the original.</summary>
    public async Task<string> DecryptValueAsync(string value, CancellationToken ct = default)
    {
        if (!IsActive || string.IsNullOrEmpty(value)) return value;
        try { return await DecryptOrNullAsync(value, ct) ?? value; }
        catch { return value; }
    }

    /// <summary>Convenience: decrypts many rows returned from a list query.</summary>
    public async Task DecryptRowsAsync(
        IEnumerable<IDictionary<string, object?>> rows,
        IReadOnlyList<AppField> fields,
        CancellationToken ct = default)
    {
        // Every record read passes here with the app's context, so this is where its Date & Time values are marked as UTC (they come
        // out of DATETIME2 with an unspecified kind and would serialise without the Z).
        var instantColumns = RecordInstantValues.InstantColumns(fields);
        var rowList = rows as IList<IDictionary<string, object?>> ?? rows.ToList();
        foreach (var row in rowList) RecordInstantValues.TagColumns(row, instantColumns);
        rows = rowList;

        if (!IsActive) return;
        var toDecrypt = FieldsToEncrypt(fields).ToList();
        if (toDecrypt.Count == 0) return;

        var columnsByField = ColumnsToCheck(toDecrypt);
        foreach (var row in rows)
            await DecryptRowAsync(row, columnsByField, ct);
    }
}
