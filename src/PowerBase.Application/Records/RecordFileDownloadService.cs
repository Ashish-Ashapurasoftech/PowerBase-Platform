using System.Text.Json;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Records.Queries.GetRecord;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Records;

/// <summary>One stored version of a File value: its revision number, storage path and file name (and the raw entry).</summary>
public sealed record RecordFileVersion(int Number, string Path, string? FileName, JsonElement Entry);

/// <summary>The versions a File value keeps — older revisions first, the current file last — the way Quickbase numbers them
/// (<c>/v1/files/…/{versionNumber}</c> and the <c>…/a/r{rid}/e{fid}/v{n}</c> attachment link). Version 0 is the current file.</summary>
public static class RecordFileVersions
{
    /// <summary>The stored versions of a File value: revisions (oldest first), then the current file.</summary>
    public static IReadOnlyList<RecordFileVersion> Parse(object? value)
    {
        var text = value as string ?? value?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<RecordFileVersion>();
        JsonElement root;
        try { root = JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { return Array.Empty<RecordFileVersion>(); }
        if (root.ValueKind == JsonValueKind.Array) root = root.EnumerateArray().FirstOrDefault();
        if (root.ValueKind != JsonValueKind.Object) return Array.Empty<RecordFileVersion>();
        var entries = new List<JsonElement>();
        if (root.TryGetProperty("revisions", out var revs) && revs.ValueKind == JsonValueKind.Array) entries.AddRange(revs.EnumerateArray());
        entries.Add(root);
        string? S(JsonElement e, string n) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        return entries.Select((e, i) => new RecordFileVersion(
                e.TryGetProperty("revisionNumber", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var rn) ? rn : i + 1,
                S(e, "path") ?? string.Empty, S(e, "name"), e))
            .Where(v => v.Path.Length > 0).ToList();
    }

    /// <summary>The requested version — 0 (or any number below 1) the current file — or null when there is no such version.</summary>
    public static RecordFileVersion? Pick(IReadOnlyList<RecordFileVersion> versions, int number) =>
        versions.Count == 0 ? null
        : number < 1 ? versions[^1]
        : versions.FirstOrDefault(v => v.Number == number);
}

/// <summary>
/// Opens one version of a record's file attachment by table, Record ID#, field id and version number — what a Quickbase-style
/// attachment link (<c>URLRoot() &amp; "up/" &amp; Dbid() &amp; "/a/r" &amp; [Record ID#] &amp; "/e26/v0"</c>) points at. The record is read
/// through the normal record read, so the caller's role (view scope, hidden fields) decides whether the file is there at all.
/// </summary>
public sealed class RecordFileDownloadService
{
    private readonly IAppTableRepository _tables;
    private readonly IAppFieldRepository _fields;
    private readonly IRecordRepository _records;
    private readonly IAppAccessService _access;
    private readonly GetRecordQueryHandler _get;
    private readonly IFileStorageService _storage;

    public RecordFileDownloadService(IAppTableRepository tables, IAppFieldRepository fields, IRecordRepository records,
        IAppAccessService access, GetRecordQueryHandler get, IFileStorageService storage)
    {
        _tables = tables;
        _fields = fields;
        _records = records;
        _access = access;
        _get = get;
        _storage = storage;
    }

    public sealed record OpenedFile(Stream Content, string FileName);

    /// <summary>Opens the file. Not found (404) when the table, record, field, file or version is not there — a table of
    /// another workspace included; forbidden (403) when the caller's role cannot see the field.</summary>
    public async Task<OpenedFile> OpenAsync(Guid tablePublicId, long recordId, long fid, int version, CancellationToken ct = default)
    {
        await _access.RequireMembershipByTablePublicIdAsync(tablePublicId, ct);
        var table = await _tables.GetByPublicIdAsync(tablePublicId, ct);
        var fields = await _fields.ListByTableAsync(table.Id, ct);
        var field = fields.FirstOrDefault(f => f.Fid == fid && !f.IsDeleted) ?? throw new NotFoundException("Field", fid);
        if (!string.Equals(field.TypeCode, "File", StringComparison.OrdinalIgnoreCase))
            throw new BadRequestException("FILE_DOWNLOAD_ERROR", $"Field {fid} is not a file attachment field.");

        var rows = recordId > 0
            ? await _records.GetRowsByIdsAsync(table, Array.Empty<AppField>(), new[] { recordId }, ct)
            : new Dictionary<long, IReadOnlyDictionary<string, object?>>();
        if (!rows.TryGetValue(recordId, out var row) || !row.TryGetValue("PublicId", out var p) || p is not Guid recordPublicId)
            throw new NotFoundException("Record", recordId);

        // The record read applies the role's view scope (a record outside it is not found) and hidden fields.
        var record = await _get.HandleAsync(new GetRecordQuery(tablePublicId, recordPublicId), ct);
        if (!record.Fields.ContainsKey(fid.ToString()))
            throw new UnauthorizedActionException($"view field {fid}");

        var stored = await _records.GetByPublicIdAsync(table, fields, recordPublicId, ct: ct);
        stored.TryGetValue(PhysicalNaming.GetPhysicalColumnName(field), out var value);
        var picked = RecordFileVersions.Pick(RecordFileVersions.Parse(value), version)
            ?? throw new NotFoundException("File", version < 1 ? $"r{recordId}/e{fid}" : $"r{recordId}/e{fid}/v{version}");

        if (_storage is not IFileStorageReadService readable)
            throw new InvalidOperationException("The configured file storage cannot read files back.");
        var content = await readable.OpenReadAsync(picked.Path, ct);
        var name = Path.GetFileName(picked.FileName ?? string.Empty);
        return new OpenedFile(content, string.IsNullOrWhiteSpace(name) ? "file" : name);
    }
}
