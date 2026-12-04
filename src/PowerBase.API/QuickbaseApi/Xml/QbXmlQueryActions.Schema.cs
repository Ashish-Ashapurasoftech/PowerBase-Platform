using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Primitives;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.API.QuickbaseApi.V1.Models;
using PowerBase.API.QuickbaseApi.V1.Services;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.API.QuickbaseApi.Xml;

/// <summary>
/// API_GetSchema, API_GetRecordInfo, API_GetNumRecords and API_GetDBInfo, laid out byte for byte as the live realm answers them
/// (2026-12-04, ysl "Test" app): CRLF line ends except after &lt;qdbapi&gt;, tabs as Quickbase writes them.
/// </summary>
public sealed partial class QbXmlQueryActions
{
    // ---------------------------------------------------------------- API_GetNumRecords

    /// <summary>API_GetNumRecords: the table's record count (an app id → errcode 14).</summary>
    public async Task<QbXmlResponse> GetNumRecordsAsync(QbXmlRequest req, CancellationToken ct)
    {
        var (table, _) = await LoadTableAsync(req.DbId, ct);
        var count = await CountAsync(table, ct);
        return new QbXmlResponse(req.Action) { Raw = Header(req.Action, req.Udata) + $"\t<num_records>{count}</num_records>{CRLF}</qdbapi>{CRLF}" };
    }

    private async Task<int> CountAsync(AppTable table, CancellationToken ct) =>
        (await _records.QueryAsync(new QbQueryRequest
        {
            From = table.PublicId.ToString(),
            Select = new List<JsonElement> { JsonSerializer.SerializeToElement(QbIds.RECORD_ID_FID) },
            SortBy = JsonSerializer.SerializeToElement(false),
            Options = new QbQueryOptions { Top = 1 },
        }, ct)).Metadata.TotalRecords;

    /// <summary>The newest record change of a table (ms), or null when it has no records.</summary>
    private async Task<long?> LastRecordChangeAsync(AppTable table, CancellationToken ct)
    {
        DateTime? last = null;
        await _records.QueryAsync(new QbQueryRequest
        {
            From = table.PublicId.ToString(),
            Select = new List<JsonElement> { JsonSerializer.SerializeToElement(QbIds.RECORD_ID_FID) },
            SortBy = JsonSerializer.SerializeToElement(new[] { new { fieldId = QbIds.DATE_MODIFIED_FID, order = "DESC" } }),
            Options = new QbQueryOptions { Top = 1 },
        }, ct, (_, rec) => { var s = rec.ModifiedOn ?? rec.CreatedOn; if (last is null || s > last) last = s; });
        return last is { } l ? Ms(l) : null;
    }

    // ---------------------------------------------------------------- API_GetDBInfo

    /// <summary>
    /// API_GetDBInfo on a table or an app (live realm): name, last record change, last change, creation, record count (0 for an
    /// app), the app manager (id + sign-in name), version "65535.65535" for a table and "2.0" for an app, and the app time zone.
    /// </summary>
    public async Task<QbXmlResponse> GetDbInfoAsync(QbXmlRequest req, CancellationToken ct)
    {
        string name; long lastRec; long lastMod; long created; int numRecords; string version; App app;
        if (await TryTableAsync(req.DbId, ct) is { } table)
        {
            app = await _apps.GetByIdAsync(table.AppId, ct);
            name = table.Name;
            var rec = await LastRecordChangeAsync(table, ct);
            created = Ms(table.CreatedOn);
            lastMod = Math.Max(rec ?? 0, Ms(table.ModifiedOn ?? table.CreatedOn));
            lastRec = rec ?? lastMod;
            numRecords = await CountAsync(table, ct);
            version = "65535.65535";
        }
        else
        {
            var appId = await _ids.AppAsync(req.DbId, "dbid", ct);
            app = await _apps.GetByPublicIdAsync(appId, ct);
            await _access.RequireMembershipByAppPublicIdAsync(appId, ct);
            name = app.Name;
            created = Ms(app.CreatedOn);
            lastMod = Ms(app.ModifiedOn ?? app.CreatedOn);
            long newest = 0;
            foreach (var t in await _tables.ListByAppAsync(app.Id, ct))
                if (await LastRecordChangeAsync(t, ct) is { } l && l > newest) newest = l;
            lastRec = newest > 0 ? newest : lastMod;
            numRecords = 0;
            version = "2.0";
        }
        var (mgrId, mgrName) = await ManagerAsync(app, ct);
        var sb = new StringBuilder(Header(req.Action, req.Udata))
            .Append("\t<dbname>").Append(Esc(name)).Append("</dbname>").Append(CRLF)
            .Append("\t<lastRecModTime>").Append(lastRec).Append("</lastRecModTime>").Append(CRLF)
            .Append("\t<lastModifiedTime>").Append(lastMod).Append("</lastModifiedTime>").Append(CRLF)
            .Append("\t<createdTime>").Append(created).Append("</createdTime>").Append(CRLF)
            .Append("\t<numRecords>").Append(numRecords).Append("</numRecords>").Append(CRLF)
            .Append("\t<mgrID>").Append(Esc(mgrId)).Append("</mgrID>").Append(CRLF)
            .Append("\t<mgrName>").Append(Esc(mgrName)).Append("</mgrName>").Append(CRLF)
            .Append("\t<version>").Append(version).Append("</version>").Append(CRLF)
            .Append("\t<time_zone>").Append(Esc(QbTimeZone.QbLabel(app.Formatting))).Append("</time_zone>").Append(CRLF)
            .Append("</qdbapi>").Append(CRLF);
        return new QbXmlResponse(req.Action) { Raw = sb.ToString() };
    }

    /// <summary>The app manager (owner): our user id and sign-in name (the e-mail).</summary>
    private async Task<(string Id, string Name)> ManagerAsync(App app, CancellationToken ct)
    {
        try
        {
            var u = await _users.GetByIdAsync(app.OwnerId, ct);
            return (QbIds.Format(u.PublicId), u.Email);
        }
        catch (Domain.Exceptions.NotFoundException) { return ("", app.OwnerName ?? ""); }
    }

    private async Task<AppTable?> TryTableAsync(string dbid, CancellationToken ct, bool orApp = true)
    {
        try { return (await LoadTableAsync(dbid, ct)).Table; }
        catch (QbXmlException e) when (e.Code == QbXmlErrors.WRONG_DBID_TYPE) { return null; }
        // A number can name a table and an app at once (our extension, Quickbase has no number ids): the table wins only
        // when the caller can open it; otherwise the number is read as an app id and the app path answers.
        catch (Exception e) when (orApp && IsNumberId(dbid) && e is QbXmlException or QbApiException) { return null; }
    }

    /// <summary>A dbid made only of digits: a PowerBase number id, never a Quickbase dbid.</summary>
    public static bool IsNumberId(string? dbid) => !string.IsNullOrWhiteSpace(dbid) && dbid.Trim().All(char.IsAsciiDigit);

    // ---------------------------------------------------------------- API_GetSchema

    /// <summary>
    /// API_GetSchema. A table: exactly the &lt;table&gt; of API_DoQuery fmt=structured clist=a without its records, the head
    /// carrying the app's time zone and date format instead of qid/qname (live realm). An app: name, &lt;original&gt; with
    /// Quickbase's fixed app counters, the app variables, and one &lt;chdbid&gt; per table.
    /// </summary>
    public async Task<QbXmlResponse> GetSchemaAsync(QbXmlRequest req, CancellationToken ct)
    {
        if (await TryTableAsync(req.DbId, ct) is { } table)
        {
            var app = await _apps.GetByIdAsync(table.AppId, ct);
            var inner = QbXmlRequest.Parse(req.DbId, "API_DoQuery", new QueryCollection(new Dictionary<string, StringValues>
            {
                ["fmt"] = "structured", ["clist"] = "a", ["query"] = "{3.EX.''}",
            }), null);
            var xml = (await DoQueryAsync(inner, ct)).Raw!;
            var head = Header(req.Action, req.Udata);
            var body = xml[xml.IndexOf("    <table>", StringComparison.Ordinal)..];
            var cut = body.IndexOf("<lastluserid>", StringComparison.Ordinal);
            var end = body.IndexOf("    </table>", StringComparison.Ordinal);
            if (cut >= 0 && end > cut) body = body[..cut] + body[end..];
            return new QbXmlResponse(req.Action)
            {
                Raw = head + "    <time_zone>" + Esc(QbTimeZone.QbLabel(app.Formatting)) + "</time_zone>" + CRLF
                    + "    <date_format>" + Esc(DateFormat(app.Formatting)) + "</date_format>" + CRLF + body,
            };
        }

        var appId = await _ids.AppAsync(req.DbId, "dbid", ct);
        var a = await _apps.GetByPublicIdAsync(appId, ct);
        await _access.RequireMembershipByAppPublicIdAsync(appId, ct);
        var sb = new StringBuilder(Header(req.Action, req.Udata))
            .Append("    <time_zone>").Append(Esc(QbTimeZone.QbLabel(a.Formatting))).Append("</time_zone>").Append(CRLF)
            .Append("    <date_format>").Append(Esc(DateFormat(a.Formatting))).Append("</date_format>").Append(CRLF)
            .Append("    <table>").Append(CRLF)
            .Append("      <name>").Append(Esc(a.Name)).Append("</name>").Append(CRLF)
            .Append(string.IsNullOrEmpty(a.Description) ? "" : "      <desc>" + Esc(a.Description) + "</desc>" + CRLF)
            .Append("      <original>").Append(CRLF)
            .Append("        <table_id>").Append(QbIds.Format(a.PublicId)).Append("</table_id>").Append(CRLF)
            .Append("\t\t <app_id>").Append(QbIds.Format(a.PublicId)).Append("</app_id>").Append(CRLF)
            .Append("        <cre_date>").Append(Ms(a.CreatedOn)).Append("</cre_date>").Append(CRLF)
            .Append("        <mod_date>").Append(Ms(a.ModifiedOn ?? a.CreatedOn)).Append("</mod_date>").Append(CRLF)
            // An application has no records or fields of its own: Quickbase's fixed counters (live realm).
            .Append("        <next_record_id>1</next_record_id>").Append(CRLF)
            .Append("        <next_field_id>6</next_field_id>").Append(CRLF)
            .Append("        <next_query_id>5</next_query_id>").Append(CRLF)
            .Append("        <def_sort_fid>0</def_sort_fid>").Append(CRLF)
            .Append("        <def_sort_order>1</def_sort_order>").Append(CRLF)
            .Append("      </original>").Append(CRLF);
        var variables = (await _variables.ListAsync(a.Id, ct)).Where(v => !v.IsDeleted).ToList();
        if (variables.Count > 0)
        {
            sb.Append("      <variables>").Append(CRLF);
            foreach (var v in variables)
                sb.Append("        <var name=\"").Append(Esc(v.Name)).Append("\">").Append(Esc(v.Value)).Append("</var>").Append(CRLF);
            sb.Append("      </variables>").Append(CRLF);
        }
        sb.Append("<chdbids>").Append(CRLF);
        foreach (var t in (await _tables.ListByAppAsync(a.Id, ct)).OrderBy(t => t.Id))
            sb.Append("<chdbid name=\"").Append(Esc(ChdbidName(t.Name))).Append("\">").Append(QbIds.Format(t.PublicId)).Append("</chdbid>").Append(CRLF);
        sb.Append("</chdbids>").Append(CRLF)
          .Append("      <fields>").Append(CRLF).Append("      </fields>").Append(CRLF)
          .Append("    </table>").Append(CRLF).Append("</qdbapi>").Append(CRLF);
        return new QbXmlResponse(req.Action) { Raw = sb.ToString() };
    }

    /// <summary>Quickbase's table alias: "_dbid_" + the name in lower case, every other character as "_" ("PB Parity" → _dbid_pb_parity).</summary>
    public static string ChdbidName(string tableName) => "_dbid_" + Regex.Replace(tableName.Trim().ToLowerInvariant(), "[^a-z0-9]", "_");

    private static string DateFormat(string? formatting) => AppFormattingSettings.GetDateFormatString(formatting).Trim().ToUpperInvariant();

    // ---------------------------------------------------------------- API_GetRecordInfo

    /// <summary>
    /// API_GetRecordInfo (rid, or key = the key field's value): every field the caller may see — its own fields by id, then
    /// fields 1-5 — with Quickbase's type name, the XML value and, where Quickbase writes one, a &lt;printable&gt; form.
    /// Missing rid (or an app id) → errcode 30 "Missing "rid" parameter."; an unknown record → errcode 30 (HTTP 404).
    /// </summary>
    public async Task<QbXmlResponse> GetRecordInfoAsync(QbXmlRequest req, CancellationToken ct)
    {
        var table = await TryTableAsync(req.DbId, ct, orApp: false);
        var ridText = req.Get("rid")?.Trim();
        var key = req.Get("key");
        if (table is null || (string.IsNullOrEmpty(ridText) && key is null))
            throw new QbXmlException(QbXmlErrors.NO_SUCH_RECORD, "No such record", "Missing \"rid\" parameter.");
        var fields = await _fields.ListByTableAsync(table.Id, ct);
        var app = await _apps.GetByIdAsync(table.AppId, ct);
        string where;
        string asked;
        if (!string.IsNullOrEmpty(ridText)) { asked = ridText; where = "{3.EX.'" + ridText.Replace("'", "\\'") + "'}"; }
        else { asked = key!; where = "{" + QbRecordService.KeyFid(table, fields) + ".EX.'" + key!.Replace("\\", "\\\\").Replace("'", "\\'") + "'}"; }

        var byFid = fields.Where(f => f.Fid.HasValue && !f.IsDeleted).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
        var order = byFid.Keys.Where(f => f > 5).OrderBy(f => f).Concat(new long[] { 1, 2, 3, 4, 5 }.Where(byFid.ContainsKey)).ToList();
        if (!order.Contains(QbIds.RECORD_ID_FID)) order.Add(QbIds.RECORD_ID_FID);
        Application.Records.RecordResult? meta = null;
        QbRunReportResponse? result = null;
        try
        {
            result = await _records.QueryAsync(new QbQueryRequest
            {
                From = table.PublicId.ToString(),
                Select = order.Select(f => JsonSerializer.SerializeToElement(f)).ToList(),
                Where = where,
                SortBy = JsonSerializer.SerializeToElement(false),
                Options = new QbQueryOptions { Top = 1 },
            }, ct, (_, rec) => meta = rec);
        }
        catch (QbApiException) { }
        if (result is null || result.Data.Count == 0 || meta is null)
            throw new QbXmlException(QbXmlErrors.NO_SUCH_RECORD, "No such record",
                $"Sorry, there is no record in this application table with the record identifier (rid)  of \"{asked}\".");

        var cells = result.Data[0];
        var rid = Convert.ToInt64(cells["3"].Value, CultureInfo.InvariantCulture);
        var stamp = meta.ModifiedOn ?? meta.CreatedOn;
        var row = new Row(rid, Ms(stamp), cells, meta.Fields);
        var refTypes = await _referenceTypes.ForAsync(fields, ct);
        var zone = QbTimeZone.OfApp(app.Formatting);
        var dateFormat = DateFormat(app.Formatting);
        var visible = result.Fields.Select(f => f.Id).ToHashSet();

        var body = new StringBuilder();
        var count = 0;
        foreach (var fid in order)
        {
            if (!visible.Contains(fid)) continue;
            string type; int? decimals = null; string label; IDictionary<string, object?>? props = null;
            if (byFid.TryGetValue(fid, out var field))
            {
                var t = QbFieldPropertiesBuilder.TypeOf(field, refTypes);
                type = t.FieldType;
                props = QbFieldShape.Properties(field, t, await _referenceTypes.ContextAsync(field, fields, ct));
                if (props.TryGetValue("decimalPlaces", out var dp) && dp is not null) decimals = Convert.ToInt32(dp, CultureInfo.InvariantCulture);
                label = string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label!;
            }
            else { type = "recordid"; label = "Record ID#"; }
            var col = new Col(fid, label, type, decimals, field);
            var value = CellText(col, row, structured: false, origin: "").Replace("<BR/>\n", "&#010;");
            var raw = cells.TryGetValue(fid.ToString(), out var cell) ? cell.Value : null;
            var printable = await PrintableAsync(type, raw, value, props, zone, dateFormat, row, fid, ct);
            count++;
            body.Append("\t<field>").Append(CRLF)
                .Append("\t\t<fid>").Append(fid).Append("</fid>").Append('\n')
                .Append("\t\t<name>").Append(Esc(label)).Append("</name>").Append('\n')
                .Append("\t\t<type>").Append(TypeName(type)).Append("</type>").Append('\n')
                .Append("\t\t<value>").Append(value).Append("</value>").Append('\n');
            if (printable is not null) body.Append("\t\t<printable>").Append(Esc(printable)).Append("</printable>").Append('\n');
            body.Append(CRLF).Append("\t</field>").Append(CRLF);
        }
        var sb = new StringBuilder(Header(req.Action, req.Udata))
            .Append("\t<rid>").Append(rid).Append("</rid>").Append(CRLF)
            .Append("\t<num_fields>").Append(count).Append("</num_fields>").Append(CRLF)
            .Append("\t<update_id>").Append(row.UpdateId).Append("</update_id>").Append(CRLF)
            .Append(body).Append("</qdbapi>").Append(CRLF);
        return new QbXmlResponse(req.Action) { Raw = sb.ToString() };
    }

    /// <summary>Quickbase's &lt;type&gt; names in API_GetRecordInfo (live realm).</summary>
    public static string TypeName(string qbType) => qbType switch
    {
        "text" or "rich-text" or "text-multi-line" or "text-multiple-choice" => "Text",
        "multitext" => "Multi-select Text",
        "numeric" or "currency" or "percent" or "rating" => "Numeric",
        "date" => "Date",
        "timestamp" => "Date / Time",
        "timeofday" => "Time Of Day",
        "duration" => "Duration",
        "checkbox" => "Checkbox",
        "email" => "Email",
        "phone" => "Phone Number",
        "url" => "URL",
        "user" => "User",
        "multiuser" => "List - User",
        "file" => "File Attachment",
        "recordid" => "Record ID#",
        "address" => "Address",
        "dblink" => "Report Link",
        "predecessor" => "Predecessor",
        _ => "Text",
    };

    /// <summary>The &lt;printable&gt; Quickbase adds for formatted types (null = none).</summary>
    private async Task<string?> PrintableAsync(string type, object? raw, string xmlValue, IDictionary<string, object?>? props,
        TimeZoneInfo zone, string dateFormat, Row row, long fid, CancellationToken ct)
    {
        switch (type)
        {
            case "checkbox":
                return xmlValue == "1" ? "yes" : "no";
            case "multitext":
                return raw is System.Collections.IEnumerable l and not string && l.Cast<object?>().Count() > 1
                    ? string.Join(" ; ", l.Cast<object?>().Select(x => x?.ToString() ?? "")) : null;
        }
        if (xmlValue.Length == 0) return null;
        switch (type)
        {
            case "currency" when decimal.TryParse(xmlValue, NumberStyles.Any, CultureInfo.InvariantCulture, out var c):
                var symbol = props?.TryGetValue("currencySymbol", out var cs) == true ? cs?.ToString() ?? "$" : "$";
                var dp = props?.TryGetValue("decimalPlaces", out var d) == true && d is not null ? Convert.ToInt32(d, CultureInfo.InvariantCulture) : 2;
                var text = Math.Abs(c).ToString("N" + dp, CultureInfo.InvariantCulture);
                return (c < 0 ? "-" : "") + symbol + text;
            case "percent" when decimal.TryParse(xmlValue, NumberStyles.Any, CultureInfo.InvariantCulture, out var p):
                return ((p * 100m) / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture) + "%";
            case "date" when long.TryParse(xmlValue, out var dms):
                return FormatDate(DateTimeOffset.FromUnixTimeMilliseconds(dms).UtcDateTime, dateFormat);
            case "timestamp" when long.TryParse(xmlValue, out var tms):
                var local = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(tms).UtcDateTime, zone);
                return FormatDate(local, dateFormat) + " " + local.ToString("hh:mm tt", CultureInfo.InvariantCulture);
            case "timeofday" when long.TryParse(xmlValue, out var tod):
                return DateTime.Today.AddMilliseconds(tod).ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant();
            case "duration" when decimal.TryParse(xmlValue, NumberStyles.Any, CultureInfo.InvariantCulture, out var ms):
                return DurationText(ms);
            case "user":
                foreach (var u in UserValues(raw))
                    if (Guid.TryParse(u.Id, out var g))
                        try
                        {
                            var user = await _users.GetByPublicIdAsync(g, ct);
                            return string.IsNullOrWhiteSpace(user.LastName) && string.IsNullOrWhiteSpace(user.FirstName)
                                ? user.Email : $"{user.LastName}, {user.FirstName}";
                        }
                        catch (Domain.Exceptions.NotFoundException) { }
                return null;
        }
        return null;
    }

    private static string FormatDate(DateTime d, string format)
    {
        var f = format.Replace("YYYY", "yyyy").Replace("DD", "dd").Replace("YY", "yy");
        return d.ToString(f, CultureInfo.InvariantCulture);
    }

    /// <summary>Quickbase's duration text (live realm: 3600000 → "1 hour", 90000 → "1.5 mins"): the largest unit that is at
    /// least 1, up to two decimals, singular for exactly 1.</summary>
    public static string DurationText(decimal ms)
    {
        var units = new (decimal Size, string One, string Many)[]
        {
            (604_800_000m, "week", "weeks"), (86_400_000m, "day", "days"), (3_600_000m, "hour", "hours"),
            (60_000m, "min", "mins"), (1_000m, "sec", "secs"),
        };
        var abs = Math.Abs(ms);
        foreach (var (size, one, many) in units)
            if (abs >= size || size == 1_000m)
            {
                var n = decimal.Round(ms / size, 2);
                var text = (n / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);
                return text + " " + (Math.Abs(n) == 1m ? one : many);
            }
        return ms.ToString(CultureInfo.InvariantCulture);
    }
}
