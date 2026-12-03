using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Dapper;
using PowerBase.Application.QbMigration;
using PowerBase.Domain.Constants;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.QbMigration;

/// <summary>Gate 6: computed values (formula, lookup, summary) of a sample of records, read from QuickBase and from the
/// PowerBase API (which computes them), compared by <see cref="QbComputedCheck"/>. Read-only on both sides.</summary>
public sealed class QbmComputedValidator(IQuickBaseClient client, ITenantConnectionFactory connections, QbmPowerBaseApi api)
{
    /// <summary>The broken-formula note the QBL import leaves on a field (ImportFieldNotes.BROKEN_FORMULA_CODE).</summary>
    public const string BrokenFormulaNote = "FORMULA_SAVED_BROKEN";
    private const int IdsPerQuickBaseQuery = 100;

    /// <param name="showValues">Values go into qbm.Issue and the report only when asked for (Migration:Gate6ShowValues). A computed
    /// field can carry data from an encrypted field elsewhere (a lookup's source, a formula's input), so by default no value is shown.</param>
    public async Task<QbComputedCheck.Result> CheckTableAsync(QbmTableContext ctx, int sampleSize, CancellationToken ct = default, bool showValues = false)
    {
        var computed = ctx.Mappings.Where(m => m.Action == QbFieldAction.Computed && m.PbFid is not null
                                               && m.Qb.Mode is "formula" or "lookup" or "summary"
                                               && !QbComputedCheck.NotCompared.Contains(m.Qb.FieldType)).ToList();
        if (computed.Count == 0) return QbComputedCheck.Check([], []);

        await using var conn = await connections.CreateAsync(ct);
        await conn.OpenAsync(ct);
        var table = await conn.QuerySingleAsync<(Guid PublicId, bool AppEncrypted)>(new CommandDefinition("""
            SELECT t.PublicId, a.IsEncrypted FROM meta.AppTable t JOIN meta.App a ON a.Id = t.AppId
            WHERE t.Id = @tableId AND t.IsDeleted = 0
            """, new { tableId = ctx.PbTable.Id }, cancellationToken: ct));
        var broken = (await conn.QueryAsync<int>(new CommandDefinition("""
            SELECT DISTINCT f.Fid FROM meta.AppFieldImportNote n JOIN meta.AppField f ON f.Id = n.AppFieldId
            WHERE n.AppTableId = @tableId AND n.Code = @code AND n.ResolvedOn IS NULL AND f.IsDeleted = 0 AND f.Fid IS NOT NULL
            """, new { tableId = ctx.PbTable.Id, code = BrokenFormulaNote }, cancellationToken: ct))).ToHashSet();

        // Targets spread over the Record ID range; each becomes the first live record at or after it.
        var range = await conn.QuerySingleAsync<(long? Min, long? Max)>(new CommandDefinition(
            $"SELECT MIN(Id), MAX(Id) FROM {PhysicalNaming.FullTableName(ctx.PbTable.Id)} WHERE IsDeleted = 0", commandTimeout: 300, cancellationToken: ct));
        var ids = new List<long>();
        if (range is { Min: { } min, Max: { } max })
        {
            var targets = JsonSerializer.Serialize(QbComputedCheck.SpreadTargets(min, max, sampleSize));
            ids = (await conn.QueryAsync<long>(new CommandDefinition($"""
                SELECT DISTINCT x.Id FROM OPENJSON(@targets) WITH (t BIGINT '$') v
                CROSS APPLY (SELECT TOP 1 Id FROM {PhysicalNaming.FullTableName(ctx.PbTable.Id)} WHERE Id >= v.t AND IsDeleted = 0 ORDER BY Id) x
                """, new { targets }, commandTimeout: 300, cancellationToken: ct))).Order().ToList();
        }

        var pbFields = ctx.PbFields.Where(f => f.Fid.HasValue).GroupBy(f => f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
        // Settings say what a lookup points at and what a formula uses (the shared field reader doesn't load them).
        var settings = (await conn.QueryAsync<(int Fid, string? Settings)>(new CommandDefinition(
                "SELECT Fid, Settings FROM meta.AppField WHERE AppTableId = @tableId AND IsDeleted = 0 AND Fid IS NOT NULL",
                new { tableId = ctx.PbTable.Id }, cancellationToken: ct)))
            .GroupBy(f => f.Fid).ToDictionary(g => g.Key, g => g.First().Settings);
        var fields = computed.Select(m =>
        {
            var fid = m.PbFid!.Value;
            var pbField = pbFields.GetValueOrDefault(fid);
            return QbComputedCheck.Classify(fid, m.Qb.Label, m.Qb.FieldType, pbField?.TypeCode, settings.GetValueOrDefault(fid), broken.Contains(fid),
                !showValues || table.AppEncrypted || pbField?.IsEncrypted == true);
        }).ToList();
        // QuickBase field id = PowerBase Fid (the QBL import keeps them), so one fid names the field on both sides.
        var select = new[] { QbSystemFids.RecordId }.Concat(fields.Where(f => f.Broken || f.Kind != QbComputedCheck.FieldKind.NotComparable).Select(f => f.Fid)).Distinct().ToList();

        if (select.Count == 1) return QbComputedCheck.Check(fields, []); // nothing comparable: no record to read
        var records = new List<QbComputedCheck.Record>();
        foreach (var batch in ids.Chunk(IdsPerQuickBaseQuery))
        {
            foreach (var row in await ReadQuickBaseAsync(ctx.QbTableId, select, batch, ct))
            {
                // Deleted in QuickBase since the load: gate 3 reports that, gate 6 has nothing to compare.
                var pb = await api.RecordFieldsAsync(table.PublicId, row.RecordId, ct);
                records.Add(new(row.RecordId, row.Values, pb));
            }
        }
        return QbComputedCheck.Check(fields, records.OrderBy(r => r.RecordId).ToList());
    }

    private async Task<List<QbRow>> ReadQuickBaseAsync(string tableId, IReadOnlyList<int> select, IReadOnlyList<long> ids, CancellationToken ct)
    {
        var rows = new List<QbRow>();
        var where = QbComputedCheck.WhereRecordIds(ids);
        while (true)
        {
            var page = await client.QueryAsync(tableId, select, where, rows.Count, null, ct);
            rows.AddRange(page.Rows);
            if (page.NumRecords == 0 || rows.Count >= page.TotalRecords) return rows;
        }
    }
}

/// <summary>Reads records through the PowerBase API, so computed fields come back computed. Same host rules and token as the
/// reindex (QbmSafety.ApiUri, PowerBase:ApiToken); GET only.</summary>
public sealed class QbmPowerBaseApi : IDisposable
{
    private readonly HttpClient _http;

    public QbmPowerBaseApi(HttpClient http) => _http = http;

    /// <summary>Checks the url against the allowed hosts before the token is attached.</summary>
    public static QbmPowerBaseApi Create(string apiUrl, string? allowedHosts, string token)
    {
        var baseUri = QbmSafety.ApiUri(apiUrl, allowedHosts);
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(100) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new QbmPowerBaseApi(http);
    }

    /// <summary>The record's field values by fid, computed ones included; null when PowerBase has no such record (404).</summary>
    public async Task<IReadOnlyDictionary<int, JsonElement>?> RecordFieldsAsync(Guid tablePublicId, long recordId, CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var response = await _http.GetAsync($"tables/{tablePublicId}/records/by-number/{recordId}", ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.IsSuccessStatusCode) return ParseFields(await response.Content.ReadAsStringAsync(ct));
            var transient = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500;
            // The body is not echoed: it may hold record data.
            if (!transient || attempt >= 4)
                throw new InvalidOperationException($"PowerBase API: GET record {recordId} of table {tablePublicId} failed with {(int)response.StatusCode} {response.ReasonPhrase}.");
            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
        }
    }

    /// <summary>{"data": {"fields": {"48": value, ...}}} -> fid -> value. Keys that are not field numbers are ignored.</summary>
    public static IReadOnlyDictionary<int, JsonElement> ParseFields(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<int, JsonElement>();
        if (!TryGet(doc.RootElement, "data", out var data) || !TryGet(data, "fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("PowerBase API: the record response has no data.fields.");
        foreach (var p in fields.EnumerateObject())
            if (int.TryParse(p.Name, out var fid)) result[fid] = p.Value.Clone();
        return result;
    }

    private static bool TryGet(JsonElement e, string name, out JsonElement value)
    {
        value = default;
        if (e.ValueKind != JsonValueKind.Object) return false;
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        return false;
    }

    public void Dispose() => _http.Dispose();
}
