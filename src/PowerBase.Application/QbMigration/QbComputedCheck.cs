using System.Globalization;
using System.Text.Json;

namespace PowerBase.Application.QbMigration;

/// <summary>Gate 6: PowerBase's computed values (formula, lookup, summary) against QuickBase's, on a sample of records.
/// Informational: a difference is listed, never blocks a table. A field the QBL import saved with a broken formula
/// (meta.AppFieldImportNote FORMULA_SAVED_BROKEN) is reported once as such instead of once per record.</summary>
public static class QbComputedCheck
{
    public const string Mismatch = "QBM_GATE6_MISMATCH", FormulaBroken = "QBM_GATE6_FORMULA_BROKEN", NotReturned = "QBM_GATE6_NOT_RETURNED",
        MissingRecord = "QBM_GATE6_MISSING_RECORD", TooMany = "QBM_GATE6_TOO_MANY", Summary = "QBM_GATE6_SUMMARY",
        NotComparable = "QBM_GATE6_NOT_COMPARABLE", NotLoaded = "QBM_GATE6_NOT_LOADED";

    public static readonly IReadOnlySet<string> Codes = new HashSet<string>([Mismatch, FormulaBroken, NotReturned, MissingRecord, TooMany, Summary, NotComparable, NotLoaded]);

    /// <summary>Codes that describe the check rather than a difference (not counted as one in the report).</summary>
    public static readonly IReadOnlySet<string> InfoCodes = new HashSet<string>([Summary, NotComparable]);

    /// <summary>QuickBase types gate 6 doesn't compare: users (their values are names and emails), files, report links.</summary>
    public static readonly IReadOnlySet<string> NotCompared = new HashSet<string>(["user", "multiuser", "file", "dblink", "predecessor"], StringComparer.OrdinalIgnoreCase);

    public enum FieldKind
    {
        /// <summary>PowerBase computes it: compare value by value.</summary>
        Compare,
        /// <summary>The two sides can't hold the same value (links into each product, buttons, values that depend on who reads
        /// them or when): listed once, not compared.</summary>
        NotComparable,
        /// <summary>QuickBase computes it but PowerBase stores it (the QBL import made it a stored field). The migration copies
        /// no computed values, so PowerBase holds nothing: a real gap, listed once per field.</summary>
        NotLoaded,
    }

    /// <summary>One computed field to check. <paramref name="Hide"/>: values are never written into the issue log (encrypted data).</summary>
    public sealed record Field(int Fid, string Label, string QbType, bool Broken, bool Hide)
    {
        public FieldKind Kind { get; init; } = FieldKind.Compare;
        /// <summary>Why the field is not compared, or what PowerBase stores it as.</summary>
        public string? Reason { get; init; }
        /// <summary>A lookup's reference field: when PowerBase's lookup is empty, an empty reference explains it.</summary>
        public int? ReferenceFid { get; init; }
    }

    // Formula functions whose result depends on who reads the record or the moment it is read.
    private static readonly System.Text.RegularExpressions.Regex ContextFunctions = new(
        @"\b(User|UserRoles|Now|CurrentUser)\s*\(", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>What gate 6 does with a QuickBase computed field, from the PowerBase field the QBL import created
    /// (its type code and Settings JSON).</summary>
    public static Field Classify(int fid, string label, string qbType, string? pbTypeCode, string? settingsJson, bool broken, bool hide)
    {
        var field = new Field(fid, label, qbType, broken, hide);
        if (broken || pbTypeCode is null) return field;
        var settings = ReadSettings(settingsJson);
        if (NotComparableReason(pbTypeCode) is { } why) return field with { Kind = FieldKind.NotComparable, Reason = why };
        if (pbTypeCode is "Lookup")
        {
            var source = Setting(settings, "sourceTypeCode");
            if (source is not null && NotComparableReason(source) is { } sourceWhy)
                return field with { Kind = FieldKind.NotComparable, Reason = $"a lookup of {sourceWhy}" };
            return field with { ReferenceFid = int.TryParse(Setting(settings, "referenceFid"), out var r) ? r : null };
        }
        if (pbTypeCode is "Summary") return field;
        if (pbTypeCode is "Formula" || pbTypeCode.StartsWith("Formula_", StringComparison.Ordinal))
        {
            var expression = Setting(settings, "expression") ?? Setting(settings, "template") ?? "";
            return ContextFunctions.IsMatch(expression)
                ? field with { Kind = FieldKind.NotComparable, Reason = "a formula using User(), UserRoles() or Now(): its value depends on who reads the record and when" }
                : field;
        }
        // Not a computed PowerBase type: the QBL import made a stored field of a QuickBase formula / lookup / summary.
        return field with { Kind = FieldKind.NotLoaded, Reason = pbTypeCode };
    }

    private static string? NotComparableReason(string typeCode) => typeCode switch
    {
        "Formula_Url" or "FormulaUrl" => "a URL formula: QuickBase builds links into QuickBase, PowerBase into PowerBase",
        "ReportLink" => "a report link",
        _ when typeCode == "ActionButton" || typeCode.StartsWith("ActionButton_", StringComparison.Ordinal) => "an action button: it has no value of its own in PowerBase",
        _ => null,
    };

    private static Dictionary<string, JsonElement> ReadSettings(string? json)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject()) result[p.Name] = p.Value.Clone();
        }
        catch (JsonException) { }
        return result;
    }

    private static string? Setting(Dictionary<string, JsonElement> settings, string name) =>
        settings.TryGetValue(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    /// <summary>One sampled record: QuickBase's values by fid, and PowerBase's (null when PowerBase has no such record).</summary>
    public sealed record Record(long RecordId, IReadOnlyDictionary<int, JsonElement> Qb, IReadOnlyDictionary<int, JsonElement>? Pb);

    public sealed record Result(int Records, int Fields, int Compared, int Mismatches, int FieldsDiffering, int BrokenFields, int MissingRecords, IReadOnlyList<QbIssue> Issues)
    {
        public int NotComparableFields { get; init; }
        public int NotLoadedFields { get; init; }
        public bool Passed => Mismatches == 0 && MissingRecords == 0 && BrokenFields == 0;
    }

    /// <summary>Compares every comparable field of every sampled record and turns the differences into issues: one per broken,
    /// not-comparable or not-loaded field, one per (record, field) otherwise, at most <paramref name="cap"/> of those per table.</summary>
    public static Result Check(IReadOnlyList<Field> fields, IReadOnlyList<Record> records, int cap = 200)
    {
        var issues = new List<QbIssue>();
        var perRecord = new List<QbIssue>();
        int compared = 0, mismatches = 0, missing = 0;
        var differing = new HashSet<int>();
        var skipped = fields.Where(f => !f.Broken && f.Kind == FieldKind.NotComparable).ToList();
        var checkedFields = fields.Except(skipped).ToList();
        var fieldDiffs = checkedFields.Where(f => f.Broken || f.Kind == FieldKind.NotLoaded).ToDictionary(f => f.Fid, _ => new List<long>());
        var qbHasValue = checkedFields.ToDictionary(f => f.Fid, _ => 0);
        var returned = new HashSet<int>();

        foreach (var r in records)
        {
            if (r.Pb is null)
            {
                missing++;
                perRecord.Add(new("warning", MissingRecord, "In QuickBase but PowerBase returned no record.", r.RecordId));
                continue;
            }
            foreach (var f in checkedFields)
            {
                var present = r.Pb.TryGetValue(f.Fid, out var pb);
                if (present) returned.Add(f.Fid);
                r.Qb.TryGetValue(f.Fid, out var qb);
                if (Canonical(f.QbType, qb) is not null) qbHasValue[f.Fid]++;
                compared++;
                if (Same(f.QbType, qb, pb)) continue;
                mismatches++;
                differing.Add(f.Fid);
                if (fieldDiffs.TryGetValue(f.Fid, out var ids)) { ids.Add(r.RecordId); continue; }
                perRecord.Add(new("warning", Mismatch, $"'{f.Label}': {Describe(f, qb, pb, present)}{Cause(f, pb, r.Pb)}.", r.RecordId, f.Fid));
            }
        }

        var withPb = records.Count(r => r.Pb is not null);
        foreach (var f in checkedFields.Where(f => f.Broken))
        {
            var ids = fieldDiffs[f.Fid];
            issues.Add(new("warning", FormulaBroken,
                $"'{f.Label}': the import saved this formula broken (FORMULA_SAVED_BROKEN); {ids.Count} of {withPb} sampled records differ from QuickBase" +
                Examples(ids), ids.Count > 0 ? ids[0] : null, f.Fid));
        }
        foreach (var f in checkedFields.Where(f => !f.Broken && f.Kind == FieldKind.NotLoaded))
        {
            var ids = fieldDiffs[f.Fid];
            issues.Add(new("warning", NotLoaded,
                $"'{f.Label}': QuickBase computes this field but PowerBase stores it ({f.Reason}), and the migration copies no computed values; " +
                $"{ids.Count} of {withPb} sampled records differ ({qbHasValue[f.Fid]} have a QuickBase value)" + Examples(ids), ids.Count > 0 ? ids[0] : null, f.Fid));
        }
        foreach (var f in skipped)
            issues.Add(new("info", NotComparable, $"'{f.Label}': not compared, {f.Reason}.", null, f.Fid));
        // A field PowerBase never returned for any sampled record: listed once, its per-record differences say no more.
        foreach (var f in checkedFields.Where(f => !f.Broken && f.Kind == FieldKind.Compare && withPb > 0 && !returned.Contains(f.Fid)))
        {
            issues.Add(new("warning", NotReturned, $"'{f.Label}': PowerBase returned no value for this field in any of {withPb} sampled records.", null, f.Fid));
            perRecord.RemoveAll(i => i.QbFid == f.Fid && i.Code == Mismatch);
        }

        issues.AddRange(perRecord.Take(cap));
        if (perRecord.Count > cap)
            issues.Add(new("warning", TooMany, $"More than {cap} computed-value differences; the rest are not listed."));
        var broken = checkedFields.Count(f => f.Broken);
        var notLoaded = checkedFields.Count(f => !f.Broken && f.Kind == FieldKind.NotLoaded);
        issues.Insert(0, new("info", Summary,
            $"Gate 6: {records.Count} sampled records, {checkedFields.Count} computed fields compared ({skipped.Count} not comparable); " +
            $"{mismatches} values differ in {differing.Count} field(s), {broken} field(s) saved broken by the import, " +
            $"{notLoaded} field(s) stored in PowerBase but not loaded, {missing} record(s) not in PowerBase."));
        return new(records.Count, checkedFields.Count, compared, mismatches, differing.Count, broken, missing, issues)
        {
            NotComparableFields = skipped.Count, NotLoadedFields = notLoaded,
        };
    }

    private static string Examples(List<long> ids) => ids.Count > 0 ? $", e.g. Record ID# {string.Join(", ", ids.Take(5))}." : ".";

    /// <summary>A lookup PowerBase shows empty because the record's own reference is empty there: say so.</summary>
    private static string Cause(Field f, JsonElement pb, IReadOnlyDictionary<int, JsonElement> pbRecord)
    {
        if (f.ReferenceFid is not { } refFid || Canonical(f.QbType, pb) is not null) return "";
        pbRecord.TryGetValue(refFid, out var reference);
        return Canonical("text", reference) is null ? $" (its reference field {refFid} is empty in PowerBase)" : "";
    }

    /// <summary>Whether PowerBase's value is QuickBase's value, read by the QuickBase field type: dates by day, timestamps by
    /// second, numbers to PowerBase's 4 decimals, checkboxes as true/false, text trimmed. Empty and missing are the same.</summary>
    public static bool Same(string qbType, JsonElement qb, JsonElement pb)
    {
        var type = qbType.ToLowerInvariant();
        if (type == "checkbox") return Bool(qb) == Bool(pb);
        var e = Canonical(type, qb);
        var a = Canonical(type, pb);
        if (e is null || a is null) return e is null && a is null;
        if (string.Equals(e, a, StringComparison.Ordinal)) return true;
        if (!IsNumeric(type)) return false;
        if (!decimal.TryParse(e, NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            || !decimal.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;
        if (QbValueCanonical.SameRounded(x, y)) return true;
        // PowerBase may keep a percent as a whole number (75 for QuickBase's 0.75) and a duration in minutes (QuickBase: ms).
        return type switch
        {
            "percent" => QbValueCanonical.SameRounded(x * 100m, y),
            "duration" => new[] { 1_000m, 60_000m, 3_600_000m, 86_400_000m }.Any(unit => QbValueCanonical.SameRounded(x / unit, y)),
            _ => false,
        };
    }

    private static bool IsNumeric(string type) => type is "numeric" or "currency" or "percent" or "rating" or "duration";

    /// <summary>One text form of a QuickBase or PowerBase JSON value for the given QuickBase type; null for empty.</summary>
    public static string? Canonical(string qbType, JsonElement v)
    {
        var type = qbType.ToLowerInvariant();
        switch (v.ValueKind)
        {
            case JsonValueKind.Undefined or JsonValueKind.Null: return null;
            case JsonValueKind.Array:
                var items = v.EnumerateArray().Select(i => Canonical(type, i)).Where(i => i is not null).Order(StringComparer.Ordinal).ToList();
                return items.Count == 0 ? null : string.Join("; ", items);
            case JsonValueKind.Object:
                return v.GetRawText();
            case JsonValueKind.True or JsonValueKind.False:
                return v.ValueKind == JsonValueKind.True ? "1" : "0";
        }
        var text = v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : v.GetRawText();
        if (text.Length == 0) return null;
        if (IsNumeric(type))
            return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? QbValueCanonical.Of(d) : text;
        if (type == "date")
            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var day)
                ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : text;
        if (type == "timestamp")
            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
                ? at.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : text;
        // Rich text (buttons and coloured labels built in HTML) is compared by its visible text: the markup and the links
        // inside it point into each product.
        if (type == "rich-text")
            return VisibleText(text) is { Length: > 0 } visible ? visible : null;
        if (type == "timeofday")
            return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var time) ? time.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture) : text;
        return text;
    }

    private static readonly System.Text.RegularExpressions.Regex Tags = new(@"<[^>]*>", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Spaces = new(@"\s+", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>HTML without its tags and entities, whitespace collapsed.</summary>
    public static string VisibleText(string html) =>
        Spaces.Replace(System.Net.WebUtility.HtmlDecode(Tags.Replace(html, " ")), " ").Trim();

    private static bool Bool(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => v.TryGetDecimal(out var d) && d != 0,
        JsonValueKind.String => v.GetString()!.Trim().ToLowerInvariant() is "true" or "1" or "yes",
        _ => false, // QuickBase never returns an empty checkbox; PowerBase's empty is unchecked
    };

    private static string Describe(Field f, JsonElement qb, JsonElement pb, bool present)
    {
        var type = f.QbType.ToLowerInvariant();
        var e = type == "checkbox" ? (Bool(qb) ? "1" : "0") : Canonical(type, qb);
        var a = type == "checkbox" ? (Bool(pb) ? "1" : "0") : Canonical(type, pb);
        if (f.Hide)
            return e is null ? "QuickBase is empty, PowerBase has a value (encrypted data, values not shown)"
                : a is null ? (present ? "QuickBase has a value, PowerBase is empty (encrypted data, values not shown)" : "QuickBase has a value, PowerBase returned none (encrypted data, values not shown)")
                : "values differ (encrypted data, values not shown)";
        return $"QuickBase {Show(e)}, PowerBase {(present ? Show(a) : "(not returned)")}";
    }

    private static string Show(string? v) => v is null ? "(empty)" : v.Length <= 120 ? $"'{v}'" : $"'{v[..120]}…'";

    /// <summary>Up to <paramref name="count"/> Record IDs spread evenly from <paramref name="min"/> to <paramref name="max"/>,
    /// always including both ends. Targets only: the caller takes the first existing record at or after each.</summary>
    public static IReadOnlyList<long> SpreadTargets(long min, long max, int count)
    {
        if (count <= 0 || max < min) return [];
        if (count == 1) return [min];
        var span = max - min;
        return Enumerable.Range(0, count).Select(i => min + (long)Math.Round((double)span * i / (count - 1), MidpointRounding.AwayFromZero))
            .Distinct().ToList();
    }

    /// <summary>QuickBase where clause selecting exactly these Record IDs.</summary>
    public static string WhereRecordIds(IEnumerable<long> ids) =>
        string.Join("OR", ids.Select(id => $"{{3.EX.{id.ToString(CultureInfo.InvariantCulture)}}}"));
}
