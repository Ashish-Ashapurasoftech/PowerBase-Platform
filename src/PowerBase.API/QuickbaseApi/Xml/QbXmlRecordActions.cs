using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.API.QuickbaseApi.V1.Services;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Records.Commands.CreateRecord;
using PowerBase.Application.Records.Commands.DeleteRecord;
using PowerBase.Application.Records.Commands.UpdateRecord;
using PowerBase.Application.Records.Queries.GetRecord;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.API.QuickbaseApi.Xml;

/// <summary>
/// Record-level Quickbase XML calls: API_AddRecord, API_EditRecord, API_DeleteRecord, API_GetFieldProperties, API_UploadFile.
/// All writes go through our existing record commands (called, not changed).
/// </summary>
public sealed class QbXmlRecordActions
{
    private readonly IAppTableRepository _tables;
    private readonly IAppFieldRepository _fields;
    private readonly IAppRepository _apps;
    private readonly IRecordRepository _records;
    private readonly IAppAccessService _access;
    private readonly IRolePermissionEnforcer _enforcer;
    private readonly IFileStorageService _storage;
    private readonly IQueryContext _identity;
    private readonly QbRecordService _qbRecords;
    private readonly CreateRecordCommandHandler _create;
    private readonly UpdateRecordCommandHandler _update;
    private readonly DeleteRecordCommandHandler _delete;
    private readonly GetRecordQueryHandler _get;
    private readonly IHttpContextAccessor _http;
    private readonly QbIdResolver _ids;
    private readonly V1.Services.QbReferenceTypes _referenceTypes;

    public QbXmlRecordActions(IAppTableRepository tables, IAppFieldRepository fields, IAppRepository apps, IRecordRepository records,
        IAppAccessService access, IRolePermissionEnforcer enforcer, IFileStorageService storage, IQueryContext identity, QbRecordService qbRecords,
        CreateRecordCommandHandler create, UpdateRecordCommandHandler update, DeleteRecordCommandHandler delete, GetRecordQueryHandler get, IHttpContextAccessor http, QbIdResolver ids, V1.Services.QbReferenceTypes referenceTypes)
    {
        _referenceTypes = referenceTypes;
        _ids = ids;
        _http = http;
        _tables = tables;
        _fields = fields;
        _apps = apps;
        _records = records;
        _access = access;
        _enforcer = enforcer;
        _storage = storage;
        _identity = identity;
        _qbRecords = qbRecords;
        _create = create;
        _update = update;
        _delete = delete;
        _get = get;
    }

    private sealed record TableContext(AppTable Table, IReadOnlyList<AppField> Fields, TimeZoneInfo Zone, bool DayFirst = false)
    {
        public Guid PublicId => Table.PublicId;
    }

    /// <param name="onApp">Each action's own answer when dbid is an app (live realm 2026-12-04): API_AddRecord → errcode 2 with no
    /// detail, API_EditRecord / API_DeleteRecord → 30 "Missing \"rid\" parameter.", API_GetFieldProperties → 31.</param>
    private async Task<TableContext> LoadTableAsync(string dbid, CancellationToken ct, Func<QbXmlException>? onApp = null)
    {
        // dbid: table Guid or numeric table id.
        async Task<QbXmlException> NotATable()
        {
            var e = await QbXmlErrors.NotATableAsync(_ids, dbid, ct);
            return e.Code == QbXmlErrors.WRONG_DBID_TYPE && onApp is not null ? onApp() : e;
        }
        Guid tableId;
        try { tableId = await _ids.TableAsync(dbid, "dbid", ct); }
        catch (QbApiException) { throw await NotATable(); }
        AppTable table;
        try { table = await _tables.GetByPublicIdAsync(tableId, ct); }
        catch (PowerBase.Domain.Exceptions.NotFoundException) { throw await NotATable(); }
        await _access.RequireMembershipByTablePublicIdAsync(tableId, ct);
        return new TableContext(table, await _fields.ListByTableAsync(table.Id, ct), await ZoneAsync(table, ct), await DayFirstAsync(table, ct));
    }

    /// <summary>The app's time zone: wall-clock date-times in XML calls are read in it, as Quickbase does.</summary>
    private async Task<TimeZoneInfo> ZoneAsync(AppTable table, CancellationToken ct)
    {
        // Cached per request: API_ImportFromCSV asks once per row.
        if (!_zones.TryGetValue(table.AppId, out var zone))
            _zones[table.AppId] = zone = QbTimeZone.ForApp(await _apps.GetByIdAsync(table.AppId, ct));
        return zone;
    }

    private readonly Dictionary<long, TimeZoneInfo> _zones = new();
    private readonly Dictionary<long, bool> _dayFirst = new();

    /// <summary>The app's date format starts with the day (DD-MM-YYYY / DD-MM-YY): Quickbase then reads "03-01-2026" as 3 January.</summary>
    private async Task<bool> DayFirstAsync(AppTable table, CancellationToken ct)
    {
        if (!_dayFirst.TryGetValue(table.AppId, out var dayFirst))
            _dayFirst[table.AppId] = dayFirst = PowerBase.Domain.ValueObjects.AppFormattingSettings
                .GetDateFormatString((await _apps.GetByIdAsync(table.AppId, ct)).Formatting).TrimStart().StartsWith("DD", StringComparison.OrdinalIgnoreCase);
        return dayFirst;
    }

    // ---------------------------------------------------------------- field matching / values

    public static string NormalizeName(string? label) =>
        Regex.Replace((label ?? "").Trim().ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');

    private static AppField? TryMatchField(IReadOnlyList<AppField> fields, QbXmlField f)
    {
        try { return MatchField(fields, f); }
        catch (QbXmlException) { return null; }
    }

    private static AppField MatchField(IReadOnlyList<AppField> fields, QbXmlField f)
    {
        AppField? match = null;
        if (f.Fid is { } fid) match = fields.FirstOrDefault(x => x.Fid == fid);
        else if (!string.IsNullOrWhiteSpace(f.Name))
        {
            var wanted = NormalizeName(f.Name);
            match = fields.FirstOrDefault(x => string.Equals(x.Label ?? x.Name, f.Name, StringComparison.OrdinalIgnoreCase))
                ?? fields.FirstOrDefault(x => NormalizeName(x.Label ?? x.Name) == wanted)
                ?? fields.FirstOrDefault(x => NormalizeName(x.Name) == wanted);
        }
        return match ?? throw new QbXmlException(QbXmlErrors.NO_SUCH_FIELD, "No such field", $"Field '{(object?)f.Fid ?? f.Name}' does not exist");
    }

    /// <summary>Converts a Quickbase XML text value ("How to specify values for different field types") into our input value.</summary>
    private static readonly string[] TIME_FORMATS = { "h:mm tt", "h:mm:ss tt", "h tt", "htt", "h:mmtt", "H:mm", "H:mm:ss", "HH:mm", "HH:mm:ss" };

    /// <summary>A Quickbase XML time-of-day value (12- or 24-hour text) as a time span; null when it cannot be read.</summary>
    public static TimeSpan? ParseTimeOfDay(string text)
    {
        var s = text.Trim().ToUpperInvariant();
        if (DateTime.TryParseExact(s, TIME_FORMATS, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var dt))
            return dt.TimeOfDay;
        return null;
    }

    private async Task<object?> ConvertAsync(AppField field, string text, CancellationToken ct, bool msDuration = false,
        TimeZoneInfo? zone = null, bool msInUtc = false, bool dayFirst = false)
    {
        var type = QbFieldPropertiesBuilder.TypeOf(field).FieldType;
        if (string.IsNullOrEmpty(text)) return type == "checkbox" ? false : null;
        if (field.TypeCode is "NumericRange" or "DateRange")
        {
            // Range text "a - b" / "a to b" (or JSON {"start","end"}); XML dates may use MM-DD-YYYY.
            var trimmed = text.Trim();
            using var doc = JsonDocument.Parse(trimmed.StartsWith('{') ? trimmed : JsonSerializer.Serialize(trimmed));
            try { return QbRecordService.RangeValue(doc.RootElement, field, zone); }
            catch (QbApiException e) { throw new QbXmlException(QbXmlErrors.INVALID_INPUT, "Invalid input", e.Description); }
        }
        switch (type)
        {
            case "checkbox":
                return text.Trim().ToLowerInvariant() is "1" or "yes" or "y" or "true" or "on";   // live realm: "Y" → 1
            case "date":
                // a date has no zone; text Quickbase cannot read is stored as empty (live realm: no error). "today" is the app's today.
                if (text.Trim().Equals("today", StringComparison.OrdinalIgnoreCase))
                    return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone ?? TimeZoneInfo.Utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return ParseDate(text, dayFirst) is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
            case "timestamp":
                // Live realm 2026-12-04: "now" is the current instant.
                if (text.Trim().Equals("now", StringComparison.OrdinalIgnoreCase))
                    return DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
                // Live realm: milliseconds and wall-clock text are read in the app's time zone unless msInUTC=1 (ISO 'T…Z' is UTC).
                return QbTimeZone.ParseToUtc(text, zone ?? TimeZoneInfo.Utc, msInUtc) is { } t
                    ? t.ToString(t.Millisecond == 0 ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) : null;   // Quickbase keeps milliseconds
            case "timeofday":
                // Quickbase XML reads "10:30 AM", "13:45", "1:05:09 pm" (live realm: 10:30 AM → 37800000 ms); stored as hh:mm:ss.
                // Live realm 2026-12-04: anything else ("25:00", "abc", a number) fails the call with errcode 2.
                return QbInputRules.TimeOfDay(text.Trim())
                    ?? (ParseTimeOfDay(text) is { } tod ? tod.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture) : null)
                    ?? throw new QbXmlException(QbXmlErrors.INVALID_INPUT, "Invalid input",
                        $"The Time of Day field named \"{(string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label)}\" with field id {field.Fid} can only be formatted as HH:MM (AM|PM) or HH:MM:SS (AM|PM). Please enter a properly formatted value for the field.");
            case "numeric" or "currency" or "percent" or "rating":
            {
                // Live realm: XML numbers may carry a leading "$" and a trailing "%" ("$5" → 5, "50%" → 50).
                var plain = text.Trim();
                if (plain.StartsWith('$')) plain = plain[1..].Trim();
                if (plain.EndsWith('%')) plain = plain[..^1].Trim();
                return decimal.TryParse(plain, NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : text;
            }
            case "duration":
                // Quickbase XML: a bare number is days, or milliseconds with msAsDurationDefault=1. We store minutes.
                if (!decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var dur)) return text;
                return msDuration ? dur / QbValueFormatter.MS_PER_MINUTE : dur * 1440m;
            case "phone":
                return QbInputValues.Phone(text) is { Length: > 0 } phone ? phone : null;
            case "multitext":
                return JsonSerializer.Serialize(text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            case "user" or "multiuser":
            {
                var ids = new List<string>();
                foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    using var doc = JsonDocument.Parse(JsonSerializer.Serialize(part));
                    string? id;
                    try { id = await _qbRecords.ResolveUserAsync(doc.RootElement, ct); }
                    catch (QbApiException) { id = null; } // unknown user → stored as empty, as Quickbase does
                    if (id is not null) ids.Add(id);
                }
                if (ids.Count == 0) return null;
                return type == "multiuser" ? JsonSerializer.Serialize(ids) : ids[0];
            }
            default:
                return text;
        }
    }

    /// <summary>Quickbase XML dates: milliseconds since epoch (UTC) or MM-DD-YYYY; ISO is accepted too.</summary>
    public static DateTime? ParseDate(string text, bool dayFirst = false)
    {
        var s = text.Trim();
        if (long.TryParse(s, out var ms) && s.Length >= 9) return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        // An app whose date format starts with the day reads DD-MM first; a text that cannot be a day-first date still falls back.
        if (dayFirst && DateTime.TryParseExact(s, new[] { "dd-MM-yyyy", "d-M-yyyy", "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yy", "d-M-yy" },
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var df)) return df;
        if (DateTime.TryParseExact(s, new[] { "MM-dd-yyyy", "M-d-yyyy", "MM/dd/yyyy", "M/d/yyyy", "MM-dd-yyyy HH:mm", "MM-dd-yyyy hh:mm tt" },
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)) return d;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var iso)) return iso;
        // Live realm 2026-12-04: a day past the month's end is clamped ("2026-02-30" → 02-28); "31-01-2026" is read day-first.
        var m = System.Text.RegularExpressions.Regex.Match(s, @"^(\d{4})[-/](\d{1,2})[-/](\d{1,2})$");
        int y, mo, dd;
        if (m.Success) { y = int.Parse(m.Groups[1].Value); mo = int.Parse(m.Groups[2].Value); dd = int.Parse(m.Groups[3].Value); }
        else
        {
            m = System.Text.RegularExpressions.Regex.Match(s, @"^(\d{1,2})[-/](\d{1,2})[-/](\d{4})$");
            if (!m.Success) return null;
            int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value);
            y = int.Parse(m.Groups[3].Value);
            (mo, dd) = a > 12 && b <= 12 ? (b, a) : (a, b);
        }
        if (y < 1 || mo is < 1 or > 12 || dd < 1) return null;
        return new DateTime(y, mo, Math.Min(dd, DateTime.DaysInMonth(y, mo)), 0, 0, 0, DateTimeKind.Utc);
    }

    private Task<(Dictionary<long, object?> Values, List<(AppField Field, QbXmlField Xml)> Files)> BuildValuesAsync(
        TableContext t, QbXmlRequest req, CancellationToken ct) => BuildValuesAsync(t, req.Fields, req.Flag("ignoreError"), ct, req.Flag("msAsDurationDefault"), req.Flag("msInUTC"));

    private async Task<(Dictionary<long, object?> Values, List<(AppField Field, QbXmlField Xml)> Files)> BuildValuesAsync(
        TableContext t, IEnumerable<QbXmlField> xmlFields, bool ignoreBuiltIn, CancellationToken ct, bool msDuration = false, bool msInUtc = false)
    {
        var values = new Dictionary<long, object?>();
        var files = new List<(AppField, QbXmlField)>();
        foreach (var xf in xmlFields)
        {
            // Quickbase ignores a <field> whose fid / name is not in the table.
            var field = TryMatchField(t.Fields, xf);
            if (field is null) continue;
            var fid = field.Fid!.Value;
            if (fid is >= 1 and <= 5)
            {
                if (ignoreBuiltIn) continue;
                throw new QbXmlException(QbXmlErrors.CANNOT_CHANGE_FIELD, "You cannot change the value of this field",
                    $"The field named \"{(string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label)}\" with field id {fid} cannot be modified");
            }
            var label = string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label;
            var qbType = QbFieldPropertiesBuilder.TypeOf(field);
            // Live realm: a lookup value is ignored; a formula / summary / report link cannot be written (errcode 34).
            if (qbType.Mode == "lookup") continue;
            if (qbType.Mode is "formula" or "summary" || qbType.FieldType == "dblink" || field.TypeCode.StartsWith("Formula", StringComparison.Ordinal))
                throw new QbXmlException(QbXmlErrors.CANNOT_CHANGE_FIELD, "You cannot change the value of this field",
                    $"The field named \"{label}\" with field id {fid} cannot be modified");
            // Live realm: filename on a non-file field is ignored and the text is saved as the field's value.
            if (!string.IsNullOrEmpty(xf.FileName) && IsFileField(field)) { files.Add((field, xf)); continue; }
            // Live realm: a rating takes only its choices 1-5 (and blank); text longer than the field's maximum is refused.
            if (qbType.FieldType == "rating" && xf.Value.Trim().Length > 0
                && !(decimal.TryParse(xf.Value.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var stars) && stars is >= 0 and <= 5 && stars == decimal.Truncate(stars)))
                throw new QbXmlException(QbXmlErrors.INVALID_INPUT, "Invalid input", $"You must provide a valid choice for the field named \"{label}\" with field id {fid}. ");
            if (qbType.FieldType is "text" or "text-multi-line" or "text-multiple-choice" && qbType.Mode == ""
                && QbFieldPropertiesBuilder.BuildProperties(field).GetValueOrDefault("maxLength") is int max && max > 0 && xf.Value.Length > max)
                throw new QbXmlException(QbXmlErrors.INVALID_INPUT, "Invalid input", $"Sorry, the data for the field named \"{label}\" with field id {fid} is too long.");
            var converted = await ConvertAsync(field, xf.Value, ct, msDuration, t.Zone, msInUtc, t.DayFirst);
            // XML calls keep Quickbase's leniency: a value it cannot read is stored as empty instead of failing the call.
            try { values[fid] = QbRecordService.CheckValue(field, converted, lenient: true); }
            catch (QbApiException e) { throw new QbXmlException(QbXmlErrors.INVALID_INPUT, "Invalid input", e.Description); }
        }
        return (values, files);
    }

    private async Task<(long UpdateId, Application.Records.RecordResult Record)> UpdateIdAsync(Guid tableId, Guid recordId, CancellationToken ct)
    {
        var record = await _get.HandleAsync(new GetRecordQuery(tableId, recordId), ct);
        var stamp = record.ModifiedOn ?? record.CreatedOn;
        return (new DateTimeOffset(DateTime.SpecifyKind(stamp, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), record);
    }

    private async Task<(long Rid, Guid PublicId)> FindRecordAsync(TableContext t, QbXmlRequest req, CancellationToken ct)
    {
        var rid = req.Get("rid");
        var key = req.Get("key");
        if (!string.IsNullOrWhiteSpace(rid))
        {
            var values = new Dictionary<long, object?> { [QbIds.RECORD_ID_FID] = rid.Trim() };
            try
            {
                return await _qbRecords.FindExistingAsync(t.Table, t.Fields, QbIds.RECORD_ID_FID, values, ct)
                    ?? throw NoRecord(rid);
            }
            catch (QbApiException) { throw NoRecord(rid); }
        }
        if (!string.IsNullOrWhiteSpace(key))
        {
            var keyFid = QbRecordService.KeyFid(t.Table, t.Fields);
            var values = new Dictionary<long, object?> { [keyFid] = key.Trim() };
            try
            {
                return await _qbRecords.FindExistingAsync(t.Table, t.Fields, keyFid, values, ct)
                    ?? throw NoKeyRecord();
            }
            catch (QbApiException) { throw NoKeyRecord(); }
        }
        throw MissingRid();
    }

    private static QbXmlException MissingRid() => new(QbXmlErrors.NO_SUCH_RECORD, "No such record", "Missing \"rid\" parameter.");

    private static QbXmlException NoField(string? fid) => new(QbXmlErrors.NO_SUCH_FIELD, "No such field",
        $"Sorry, there is no field in this application table with the field identifier (fid)  of \"{(long.TryParse(fid?.Trim(), out var n) ? n : 0)}\".");

    /// <summary>A key that matches no record: Quickbase reports rid 4294967295 (live realm 2026-12-04, any key value).</summary>
    private static QbXmlException NoKeyRecord() => new(QbXmlErrors.NO_SUCH_RECORD, "No such record",
        "Sorry, there is no record in this application table with the record identifier (rid)  of \"4294967295\".");

    private static QbXmlException NoRecord(string rid) => new(QbXmlErrors.NO_SUCH_RECORD, "No such record",
        // Quickbase reads a non-numeric rid as 0 in this message
        $"Sorry, there is no record in this application table with the record identifier (rid)  of \"{(long.TryParse(rid.Trim(), out var n) ? n : 0)}\".");

    // ---------------------------------------------------------------- actions

    public async Task<QbXmlResponse> AddRecordAsync(QbXmlRequest req, CancellationToken ct)
    {
        var t = await LoadTableAsync(req.DbId, ct, () => new QbXmlException(QbXmlErrors.INVALID_INPUT, "Invalid input"));
        var (values, files) = await BuildValuesAsync(t, req, ct);
        ValidateFiles(files); // before the record exists, so a bad file never leaves a half-added record
        var created = await _create.HandleAsync(new CreateRecordCommand(t.PublicId, values), ct);
        if (files.Count > 0) await SaveFilesAsync(t, created.Id, files, ct);
        var rid = await _records.GetRecordIdByPublicIdAsync(t.Table, created.Id, ct: ct);
        var (updateId, _) = await UpdateIdAsync(t.PublicId, created.Id, ct);
        return new QbXmlResponse(req.Action).Add("rid", rid).Add("update_id", updateId);
    }

    public async Task<QbXmlResponse> EditRecordAsync(QbXmlRequest req, CancellationToken ct)
    {
        var t = await LoadTableAsync(req.DbId, ct, MissingRid);
        var (rid, publicId) = await FindRecordAsync(t, req, ct);
        var (currentUpdateId, current) = await UpdateIdAsync(t.PublicId, publicId, ct);
        if (req.Get("update_id") is { Length: > 0 } wanted && wanted.Trim() != currentUpdateId.ToString(CultureInfo.InvariantCulture))
            throw new QbXmlException(QbXmlErrors.UPDATE_CONFLICT, "Update conflict detected", "") { Extra = new[] { new System.Xml.Linq.XElement("rid", rid) } };

        Dictionary<long, object?> values;
        List<(AppField Field, QbXmlField Xml)> files;
        try { (values, files) = await BuildValuesAsync(t, req, ct); }
        catch (QbXmlException e) when (e.Code == QbXmlErrors.CANNOT_CHANGE_FIELD)
        {
            throw new QbXmlException(e.Code, e.Message, e.Detail)
            {
                Extra = new[] { new System.Xml.Linq.XElement("rid", rid), new System.Xml.Linq.XElement("num_fields_changed", 0), new System.Xml.Linq.XElement("update_id", "") },
            };
        }
        ValidateFiles(files); // a bad file must not leave the other fields half-saved
        var changed = 0;
        foreach (var (fid, value) in values)
            if (!await _qbRecords.FieldUnchangedAsync(t.Table, rid, t.Fields.FirstOrDefault(f => f.Fid == fid), fid, value, current, ct)) changed++;
        // Nothing actually changes → no write, so the record's update_id stays the same (as in Quickbase).
        if (changed > 0) await _update.HandleAsync(new UpdateRecordCommand(t.PublicId, publicId, values), ct);
        // Live realm 2026-12-08: the first file put into an empty attachment field counts as 2 changes, later versions as 1.
        if (files.Count > 0)
        {
            foreach (var (field, _) in files) changed += FileFieldEmpty(current, field) ? 2 : 1;
            await SaveFilesAsync(t, publicId, files, ct);
        }
        var (updateId, _) = await UpdateIdAsync(t.PublicId, publicId, ct);
        return new QbXmlResponse(req.Action).Add("rid", rid).Add("num_fields_changed", changed).Add("update_id", updateId);
    }

    /// <summary>One API_ImportFromCSV row: updates the record whose key field equals <paramref name="keyValue"/>, otherwise adds one.</summary>
    public async Task<(long Rid, long UpdateId, bool IsNew, bool Changed)> ImportRowAsync(AppTable table, IReadOnlyList<AppField> fields, int keyFid,
        string? keyValue, IReadOnlyList<QbXmlField> rowFields, bool msInUtc, CancellationToken ct)
    {
        var t = new TableContext(table, fields, await ZoneAsync(table, ct), await DayFirstAsync(table, ct));
        (long Rid, Guid PublicId)? existing = null;
        if (!string.IsNullOrWhiteSpace(keyValue))
        {
            try
            {
                existing = await _qbRecords.FindExistingAsync(table, fields, keyFid, new Dictionary<long, object?> { [keyFid] = keyValue.Trim() }, ct);
            }
            catch (QbApiException ex) { throw new QbXmlException(QbXmlErrors.NO_SUCH_RECORD, "No such record", ex.Description); }
        }
        var writable = rowFields.Where(f => f.Fid is not (>= 1 and <= 5)).ToList();
        var (values, files) = await BuildValuesAsync(t, writable, ignoreBuiltIn: true, ct, msInUtc: msInUtc);
        if (existing is { } e)
        {
            var (_, current) = await UpdateIdAsync(table.PublicId, e.PublicId, ct);
            var changed = false;
            foreach (var (fid, value) in values)
                if (!await _qbRecords.FieldUnchangedAsync(table, e.Rid, fields.FirstOrDefault(f => f.Fid == fid), fid, value, current, ct)) { changed = true; break; }
            if (changed) await _update.HandleAsync(new UpdateRecordCommand(table.PublicId, e.PublicId, values), ct);
            var (uid, _) = await UpdateIdAsync(table.PublicId, e.PublicId, ct);
            return (e.Rid, uid, false, changed);
        }
        if (keyFid == QbIds.RECORD_ID_FID && !string.IsNullOrWhiteSpace(keyValue))
            throw new QbXmlException(QbXmlErrors.NO_SUCH_RECORD, "No such record", $"Record ID# {keyValue} does not exist");
        ValidateFiles(files);
        var created = await _create.HandleAsync(new CreateRecordCommand(table.PublicId, values), ct);
        if (files.Count > 0) await SaveFilesAsync(t, created.Id, files, ct);
        var rid = await _records.GetRecordIdByPublicIdAsync(table, created.Id, ct: ct);
        var (updateId, _) = await UpdateIdAsync(table.PublicId, created.Id, ct);
        return (rid, updateId, true, true);
    }

    public async Task<QbXmlResponse> DeleteRecordAsync(QbXmlRequest req, CancellationToken ct)
    {
        var t = await LoadTableAsync(req.DbId, ct, MissingRid);
        var (rid, publicId) = await FindRecordAsync(t, req, ct);
        await _delete.HandleAsync(new DeleteRecordCommand(t.PublicId, publicId), ct);
        return new QbXmlResponse(req.Action).Add("rid", rid);
    }

    public async Task<QbXmlResponse> GetFieldPropertiesAsync(QbXmlRequest req, CancellationToken ct)
    {
        var t = await LoadTableAsync(req.DbId, ct, () => NoField(req.Get("fid")));
        if (string.IsNullOrWhiteSpace(req.Get("fid")))
            throw new QbXmlException(QbXmlErrors.NO_SUCH_FIELD, "No such field", "The  \"fid\" parameter was not specified.");
        if (!int.TryParse(req.Get("fid"), out var fid)) fid = 0;  // Quickbase reads a non-numeric fid as 0
        var access = await _enforcer.GetTableAccessAsync(t.Table, t.Fields, ct);
        var visible = access.Unrestricted ? t.Fields : access.VisibleFields;
        var field = visible.FirstOrDefault(f => f.Fid == fid && !f.IsHidden)
            ?? throw new QbXmlException(QbXmlErrors.NO_SUCH_FIELD, "No such field",
                $"Sorry, there is no field in this application table with the field identifier (fid)  of \"{fid}\".");
        var types = await _referenceTypes.ForAsync(new[] { field }, ct);
        return new QbXmlResponse(req.Action).Add(QbFieldShape.XmlField(field, QbFieldPropertiesBuilder.TypeOf(field, types),
            await _referenceTypes.ContextAsync(field, t.Fields, ct)));
    }

    /// <summary>The <c>&lt;field&gt;</c> element of API_GetFieldProperties (attributes and children from the official sample).</summary>
    public static XElement FieldElement(AppField field, IReadOnlyDictionary<long, QbFieldType>? types = null)
        => QbFieldShape.XmlField(field, QbFieldPropertiesBuilder.TypeOf(field, types));

    /// <summary>Previous fixed-element layout, kept for reference by older tests.</summary>
    public static XElement LegacyFieldElement(AppField field, IReadOnlyDictionary<long, QbFieldType>? types = null)
    {
        var type = QbFieldPropertiesBuilder.TypeOf(field, types);
        var p = QbFieldPropertiesBuilder.BuildProperties(field);
        static string B(object? v) => v switch { true => "1", false => "0", _ => "" };
        return new XElement("field",
            new XAttribute("id", field.Fid!.Value),
            new XAttribute("field_type", type.FieldType),
            new XAttribute("base_type", type.BaseType),
            new XAttribute("mode", type.Mode),
            new XElement("label", string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label),
            new XElement("nowrap", B(QbFieldPropertiesBuilder.NoWrap(field))),
            new XElement("bold", B(QbFieldPropertiesBuilder.Bold(field))),
            new XElement("required", B(field.IsRequired)),
            new XElement("appears_by_default", ""),
            new XElement("find_enabled", B(field.IsSearchable)),
            new XElement("allow_new_choices", B(p["allowNewChoices"])),
            new XElement("sort_as_given", B(p["sortAsGiven"])),
            new XElement("formula", p["formula"] as string ?? ""),
            new XElement("carrychoices", B(p["carryChoices"])),
            new XElement("foreignkey", B(p["foreignKey"])),
            new XElement("unique", B(field.IsUnique)),
            new XElement("doesdatacopy", ""),
            new XElement("fieldhelp", field.HelpText ?? ""),
            new XElement("appears_as", p["appearsAs"] as string ?? ""),
            new XElement("abbreviate", B(p["abbreviate"])),
            new XElement("use_new_window", B(p["useNewWindow"])),
            new XElement("auto_save", B(p["autoSave"])),
            // Summary fields (documented on the API_GetFieldProperties page): the reference and target field ids.
            type.Mode == "summary" ? new XElement("summaryReferenceFid", p["summaryReferenceFieldId"] ?? "") : null,
            type.Mode == "summary" ? new XElement("summaryTargetFid", p["summaryTargetFieldId"] ?? "") : null);
    }

    public async Task<QbXmlResponse> UploadFileAsync(QbXmlRequest req, CancellationToken ct)
    {
        var t = await LoadTableAsync(req.DbId, ct);
        long rid; Guid publicId;
        try { (rid, publicId) = await FindRecordAsync(t, req, ct); }
        // Live realm (2026-12-04): an unknown rid is errcode 30 with no errdetail here.
        catch (QbXmlException e) when (e.Code == QbXmlErrors.NO_SUCH_RECORD && !string.IsNullOrWhiteSpace(req.Get("rid")))
        { throw new QbXmlException(QbXmlErrors.NO_SUCH_RECORD, "No such record"); }
        bool IsFile(QbXmlField f) => TryMatchField(t.Fields, f) is { } ff && ff.TypeCode.Equals("File", StringComparison.OrdinalIgnoreCase);
        var (_, files) = await BuildValuesAsync(t, req.Fields.Where(f => !string.IsNullOrEmpty(f.FileName) && IsFile(f)), true, ct);
        if (files.Count == 0)
            throw new QbXmlException(QbXmlErrors.INVALID_INPUT, "Invalid input", "No fields supplied");
        ValidateFiles(files);
        // Live realm: plain <field> elements (no filename) are saved as well, as API_EditRecord would; a filename on a field
        // that is not a file attachment is ignored.
        var (values, _) = await BuildValuesAsync(t, req.Fields.Where(f => string.IsNullOrEmpty(f.FileName) && !IsFile(f)), true, ct);
        if (values.Count > 0) await _update.HandleAsync(new UpdateRecordCommand(t.PublicId, publicId, values), ct);
        var stored = await SaveFilesAsync(t, publicId, files, ct);
        // Quickbase's own layout (live realm 2026-11-27): a blank line, each field block with 1/2-space indents and LF, then CRLF;
        // the url is the realm's file link /up/{dbid}/g/r{rid}/e{fid}/va/{name} (live realm 2026-12-04).
        static string E(string s) => System.Security.SecurityElement.Escape(s)!.Replace("&apos;", "&#039;");
        var sb = new System.Text.StringBuilder(QbXmlQueryActions.Header(req.Action, req.Udata)).Append("\t<file_fields>\r\n\n");
        foreach (var (field, file) in stored)
            sb.Append($" <field id=\"{field.Fid!.Value}\">\n  {E(file.Name)}\n  <url>")
              .Append(E(Origin() + Common.QbFileUrl.Up(QbIds.Format(t.Table.PublicId), rid, field.Fid!.Value, file.Name)))
              .Append("</url>\n </field>\n");
        sb.Append("\r\n\t</file_fields>\r\n</qdbapi>\r\n");
        return new QbXmlResponse(req.Action) { Raw = sb.ToString() };
    }

    /// <summary>Quickbase returns a full download URL here; build it from the request's own scheme and host.</summary>
    private string Origin() => _http.HttpContext?.Request is { } r ? $"{r.Scheme}://{r.Host}" : "";

    /// <summary>Checks every file element (File field, valid base64) without storing anything.</summary>
    private static bool IsFileField(AppField field) => field.TypeCode.Equals("File", StringComparison.OrdinalIgnoreCase);

    private static bool FileFieldEmpty(Application.Records.RecordResult current, AppField field)
    {
        var key = (field.Fid ?? field.Id).ToString(CultureInfo.InvariantCulture);
        if (!current.Fields.TryGetValue(key, out var v) || v is null) return true;
        var text = v is JsonElement je ? (je.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : je.ToString()) : v.ToString();
        return string.IsNullOrWhiteSpace(text) || text.Trim() is "{}" or "[]" or "null";
    }

    /// <summary>
    /// Quickbase never refuses file content: valid base64 decodes normally; otherwise each 4-character group is decoded
    /// with an invalid character read as all ones (-1) (also a lone last character's missing partner), a partial group giving at least one byte
    /// ("!!notbase64!!" is stored as the bytes of "//notbase67//w==", live realm 2026-12-08). Whitespace is skipped,
    /// '=' ends the data.
    /// </summary>
    public static byte[] DecodeBase64Lenient(string? text)
    {
        var s = (text ?? "").Trim();
        try { return Convert.FromBase64String(s); }
        catch (FormatException) { }
        static int Val(char c) => c switch
        {
            >= 'A' and <= 'Z' => c - 'A', >= 'a' and <= 'z' => c - 'a' + 26, >= '0' and <= '9' => c - '0' + 52,
            '+' => 62, '/' => 63, _ => -1,
        };
        var chars = new List<char>();
        foreach (var c in s) { if (c == '=') break; if (!char.IsWhiteSpace(c)) chars.Add(c); }
        var output = new List<byte>();
        for (var i = 0; i < chars.Count; i += 4)
        {
            var n = Math.Min(4, chars.Count - i);
            int c0 = Val(chars[i]), c1 = n > 1 ? Val(chars[i + 1]) : -1, c2 = n > 2 ? Val(chars[i + 2]) : 0, c3 = n > 3 ? Val(chars[i + 3]) : 0;
            output.Add(unchecked((byte)((c0 << 2) | (c1 >> 4))));
            if (n > 2) output.Add(unchecked((byte)((c1 << 4) | (c2 >> 2))));
            if (n > 3) output.Add(unchecked((byte)((c2 << 6) | c3)));
        }
        return output.ToArray();
    }

    private static void ValidateFiles(IReadOnlyList<(AppField Field, QbXmlField Xml)> files)
    {
        foreach (var (field, xml) in files)
        {
            if (!IsFileField(field))
                throw new QbXmlException(QbXmlErrors.INVALID_INPUT, "Invalid input", $"Field {field.Fid} is not a file attachment field");
        }
    }

    /// <summary>Stores each base64 file and writes it into its File field, in the same value shape the app's upload uses.</summary>
    private async Task<List<(AppField Field, StoredFile File)>> SaveFilesAsync(TableContext t, Guid recordId,
        IReadOnlyList<(AppField Field, QbXmlField Xml)> files, CancellationToken ct)
    {
        var stored = new List<(AppField, StoredFile)>();
        var values = new Dictionary<long, object?>();
        foreach (var (field, xml) in files)
        {
            if (!field.TypeCode.Equals("File", StringComparison.OrdinalIgnoreCase))
                throw new QbXmlException(QbXmlErrors.INVALID_INPUT, "Invalid input", $"Field {field.Fid} is not a file attachment field");
            var bytes = DecodeBase64Lenient(xml.Value);
            var name = Path.GetFileName(xml.FileName!);
            await using var stream = new MemoryStream(bytes);
            var file = await _storage.SaveAsync(stream, name, ContentType(name), ct);
            values[field.Fid!.Value] = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["name"] = file.Name, ["path"] = file.Path, ["size"] = file.Size, ["type"] = file.ContentType ?? ContentType(name),
                ["uploadedOn"] = DateTime.UtcNow, ["uploadedBy"] = _identity.UserName,
            });
            stored.Add((field, file));
        }
        await _update.HandleAsync(new UpdateRecordCommand(t.PublicId, recordId, values), ct);
        return stored;
    }

    private static string ContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif", ".pdf" => "application/pdf",
        ".txt" or ".log" => "text/plain", ".csv" => "text/csv", ".xml" => "application/xml", ".json" => "application/json",
        ".doc" => "application/msword", ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xls" => "application/vnd.ms-excel", ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        _ => "application/octet-stream",
    };
}
