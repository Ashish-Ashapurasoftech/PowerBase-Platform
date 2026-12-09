using System.Globalization;
using PowerBase.Formula.Types;

namespace PowerBase.Formula.Evaluation;

/// <summary>
/// Conversions between raw stored values and <see cref="FormulaValue"/>, and the
/// explicit type conversions used by the <c>To*</c> functions. Runtime conversion
/// failures fail soft (return a typed null) so a single bad cell never breaks a
/// record read. Duration values are stored/exposed as minutes.
/// </summary>
internal static class ValueConvert
{
    private const string DateFormat = "yyyy-MM-dd";
    private const string DateTimeFormat = "yyyy-MM-dd HH:mm:ss";
    // Quickbase shows a time of day as text in 12-hour form: "3:00 PM" (seconds only when set).
    private const string TimeFormat = "h:mm tt";
    private const string TimeWithSecondsFormat = "h:mm:ss tt";
    private const string NumberFormat = "0.###############";
    // After the app's date format, a date-time's time as Quickbase writes it: "11-12-2026 8:17 PM".
    private const string AppTimeSuffix = " h:mm tt";

    /// <summary>Coerce a raw stored value (from the record context) into the field's declared type.</summary>
    public static FormulaValue FromRaw(FormulaType type, object? raw)
    {
        if (raw is null or DBNull) return FormulaValue.Null(type);

        return type switch
        {
            FormulaType.Text => FormulaValue.Text(RawToString(raw)),
            FormulaType.Number => TryToDecimal(raw, out var d) ? FormulaValue.Number(d) : FormulaValue.Null(FormulaType.Number),
            FormulaType.Bool => FormulaValue.Bool(RawToBool(raw)),
            FormulaType.Date => TryToDateOnly(raw, out var dt) ? FormulaValue.Date(dt) : FormulaValue.Null(FormulaType.Date),
            FormulaType.DateTime => TryToDateTime(raw, out var dtt) ? FormulaValue.DateTime(dtt) : FormulaValue.Null(FormulaType.DateTime),
            FormulaType.Time => TryToTimeOnly(raw, out var tm) ? FormulaValue.Time(tm) : FormulaValue.Null(FormulaType.Time),
            FormulaType.Duration => TryToDecimal(raw, out var m) ? FormulaValue.Duration(TimeSpan.FromMinutes((double)m)) : FormulaValue.Null(FormulaType.Duration),
            FormulaType.User => FormulaValue.User(new UserRef(RawToString(raw))),
            FormulaType.UserList => FormulaValue.UserList(ParseUserList(raw)),
            _ => FormulaValue.Null(type),
        };
    }

    // ── Explicit conversions (To* functions) ─────────────────────────────────

    /// <summary>Text of a value. A timestamp prints as the wall clock it has in <paramref name="zone"/> (the app's zone, decision D5), so
    /// <c>ToText(ts)</c> and text built with <c>&amp;</c> read the same for every viewer. Dates use the app's date format
    /// (<paramref name="dateFormat"/>) when the host gave one, else ISO.</summary>
    public static string ToTextString(FormulaValue v, TimeZoneInfo zone, string? dateFormat = null) => v.IsNull ? string.Empty : v.Type switch
    {
        FormulaType.Text => v.AsText(),
        FormulaType.Number => v.AsNumber().ToString(NumberFormat, CultureInfo.InvariantCulture),
        FormulaType.Bool => v.AsBool() ? "true" : "false",
        FormulaType.Date => v.AsDate().ToString(dateFormat ?? DateFormat, CultureInfo.InvariantCulture),
        FormulaType.DateTime => ZoneTime.ToLocal(v.AsDateTime(), zone).ToString(dateFormat is { } appDate ? appDate + AppTimeSuffix : DateTimeFormat, CultureInfo.InvariantCulture),
        FormulaType.Time => TimeText(v.AsTime()),
        FormulaType.Duration => ((decimal)v.AsDuration().TotalMinutes).ToString(NumberFormat, CultureInfo.InvariantCulture),
        FormulaType.User => v.AsUser().Email ?? v.AsUser().UserId,
        FormulaType.UserList => string.Join(";", v.AsUserList().Select(u => u.Email ?? u.UserId)),
        FormulaType.TextList => string.Join("; ", v.AsTextList()),
        FormulaType.RecordList => string.Join(";", v.AsRecordList().RecordIds.Select(id => id.ToString(CultureInfo.InvariantCulture))),
        _ => string.Empty,
    };

    private static string TimeText(TimeOnly t) =>
        t.ToString(t.Second == 0 ? TimeFormat : TimeWithSecondsFormat, CultureInfo.InvariantCulture);

    public static FormulaValue ToNumberValue(FormulaValue v)
    {
        if (v.IsNull) return FormulaValue.Null(FormulaType.Number);
        switch (v.Type)
        {
            case FormulaType.Number: return v;
            case FormulaType.Bool: return FormulaValue.Number(v.AsBool() ? 1 : 0);
            case FormulaType.Duration: return FormulaValue.Number((decimal)v.AsDuration().TotalMinutes);
            case FormulaType.Text:
                return decimal.TryParse(v.AsText(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d)
                    ? FormulaValue.Number(d)
                    : FormulaValue.Null(FormulaType.Number);
            default: return FormulaValue.Null(FormulaType.Number);
        }
    }

    /// <summary>ToDate. A timestamp becomes the calendar day it is in <paramref name="zone"/>. Text is read in the app's date format
    /// (<paramref name="dateFormat"/>) first, so a date written by ToText reads back the same (11-12-2026 is 12 November in a DD-MM-YYYY app).</summary>
    public static FormulaValue ToDateValue(FormulaValue v, TimeZoneInfo zone, string? dateFormat = null)
    {
        if (v.IsNull) return FormulaValue.Null(FormulaType.Date);
        switch (v.Type)
        {
            case FormulaType.Date: return v;
            case FormulaType.DateTime: return FormulaValue.Date(DateOnly.FromDateTime(ZoneTime.ToLocal(v.AsDateTime(), zone)));
            case FormulaType.Text:
                var text = v.AsText().Trim();
                if (dateFormat is { } appDate
                    && DateOnly.TryParseExact(text, appDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var inApp))
                    return FormulaValue.Date(inApp);
                return DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                    ? FormulaValue.Date(dt)
                    : FormulaValue.Null(FormulaType.Date);
            default: return FormulaValue.Null(FormulaType.Date);
        }
    }

    /// <summary>ToTimeOfDay. A timestamp becomes the time of day it has in <paramref name="zone"/>.</summary>
    public static FormulaValue ToTimeValue(FormulaValue v, TimeZoneInfo zone)
    {
        if (v.IsNull) return FormulaValue.Null(FormulaType.Time);
        switch (v.Type)
        {
            case FormulaType.Time: return v;
            case FormulaType.DateTime: return FormulaValue.Time(TimeOnly.FromDateTime(ZoneTime.ToLocal(v.AsDateTime(), zone)));
            case FormulaType.Text:
                return TimeOnly.TryParse(v.AsText(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                    ? FormulaValue.Time(t)
                    : FormulaValue.Null(FormulaType.Time);
            default: return FormulaValue.Null(FormulaType.Time);
        }
    }

    /// <summary>ToTimestamp(value). A date is its midnight in <paramref name="zone"/>; text with Z or an offset is that exact instant and
    /// text without one is a wall clock in <paramref name="zone"/> (it used to depend on the server's own zone). Text in the app's date
    /// format (<paramref name="dateFormat"/>) is read first, as a wall clock in <paramref name="zone"/>.</summary>
    public static FormulaValue ToDateTimeValue(FormulaValue v, TimeZoneInfo zone, string? dateFormat = null)
    {
        if (v.IsNull) return FormulaValue.Null(FormulaType.DateTime);
        switch (v.Type)
        {
            case FormulaType.DateTime: return v;
            case FormulaType.Date: return FormulaValue.DateTime(ZoneTime.ToUtc(v.AsDate().ToDateTime(TimeOnly.MinValue), zone));
            case FormulaType.Text:
                var text = v.AsText().Trim();
                if (dateFormat is { } appDate
                    && DateTime.TryParseExact(text, new[] { appDate + AppTimeSuffix, appDate + " h:mm:ss tt", appDate + " H:mm", appDate + " H:mm:ss", appDate },
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var inApp))
                    return FormulaValue.DateTime(ZoneTime.ToUtc(inApp, zone));
                return TryParseInstantText(text, zone, out var dt)
                    ? FormulaValue.DateTime(dt)
                    : FormulaValue.Null(FormulaType.DateTime);
            default: return FormulaValue.Null(FormulaType.DateTime);
        }
    }

    public static FormulaValue ToBoolValue(FormulaValue v)
    {
        if (v.IsNull) return FormulaValue.Bool(false);
        return v.Type switch
        {
            FormulaType.Bool => v,
            FormulaType.Number => FormulaValue.Bool(v.AsNumber() != 0),
            FormulaType.Text => FormulaValue.Bool(IsTruthy(v.AsText())),
            _ => FormulaValue.Bool(false),
        };
    }

    private static bool IsTruthy(string s) =>
        s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";

    // ── Raw helpers ──────────────────────────────────────────────────────────

    private static string RawToString(object raw) => raw switch
    {
        string s => s,
        DateTime dt => dt.ToString(DateTimeFormat, CultureInfo.InvariantCulture),
        DateOnly d => d.ToString(DateFormat, CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => raw.ToString() ?? string.Empty,
    };

    private static bool RawToBool(object raw) => raw switch
    {
        bool b => b,
        string s => IsTruthy(s),
        IConvertible => TryToDecimal(raw, out var d) && d != 0,
        _ => false,
    };

    private static bool TryToDecimal(object raw, out decimal value)
    {
        switch (raw)
        {
            case decimal d: value = d; return true;
            case int i: value = i; return true;
            case long l: value = l; return true;
            case short sh: value = sh; return true;
            case byte by: value = by; return true;
            case double db: value = (decimal)db; return true;
            case float f: value = (decimal)f; return true;
            case bool b: value = b ? 1 : 0; return true;
            case string s when decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed):
                value = parsed; return true;
            default: value = 0; return false;
        }
    }

    private static bool TryToDateOnly(object raw, out DateOnly value)
    {
        switch (raw)
        {
            case DateOnly d: value = d; return true;
            case DateTime dt: value = DateOnly.FromDateTime(dt); return true;
            case string s when DateOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var p):
                value = p; return true;
            case string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var pdt):
                value = DateOnly.FromDateTime(pdt); return true;
            default: value = default; return false;
        }
    }

    private static bool TryToTimeOnly(object raw, out TimeOnly value)
    {
        switch (raw)
        {
            case TimeOnly t: value = t; return true;
            case TimeSpan ts: value = TimeOnly.FromTimeSpan(ts); return true;
            case DateTime dt: value = TimeOnly.FromDateTime(dt); return true;
            case string s when TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var p):
                value = p; return true;
            default: value = default; return false;
        }
    }

    private static bool TryToDateTime(object raw, out DateTime value)
    {
        switch (raw)
        {
            case DateTime dt: value = dt; return true;
            case DateTimeOffset o: value = o.UtcDateTime; return true;
            case DateOnly d: value = d.ToDateTime(TimeOnly.MinValue); return true;
            // A stored text value: with Z or an offset it is an exact instant; without, it is read as UTC (how it was kept before).
            case string s when TryParseInstantText(s, TimeZoneInfo.Utc, out var p):
                value = p; return true;
            default: value = default; return false;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex ZoneSuffix = new(@"(Z|z|[+-]\d{2}(:?\d{2})?)\s*$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Date-and-time text as a UTC instant: Z or an offset is exact (never converted through the server's own zone), anything
    /// else is a wall clock in <paramref name="zone"/>. False when the text is not a date.</summary>
    private static bool TryParseInstantText(string text, TimeZoneInfo zone, out DateTime utc)
    {
        utc = default;
        var s = text.Trim();
        if (s.Length == 0) return false;
        if (s.Length > 10 && ZoneSuffix.IsMatch(s) && s.Contains(':'))
        {
            if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var o)) return false;
            utc = DateTime.SpecifyKind(o.UtcDateTime, DateTimeKind.Utc);
            return true;
        }
        if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)) return false;
        utc = ZoneTime.ToUtc(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), zone);
        return true;
    }

    /// <summary>A MultiUser cell is stored as a JSON array of ids (<c>[11,22]</c>); older or hand-built values are
    /// delimited text (<c>11;22</c> / <c>11,22</c>), and a host may hand over a ready-made list.</summary>
    private static IReadOnlyList<UserRef> ParseUserList(object raw)
    {
        if (raw is System.Collections.IEnumerable items && raw is not string)
            return items.Cast<object?>()
                        .Select(i => Convert.ToString(i, CultureInfo.InvariantCulture)?.Trim())
                        .Where(p => !string.IsNullOrEmpty(p))
                        .Select(p => new UserRef(p!))
                        .ToList();

        var s = RawToString(raw).Trim();
        if (s.Length == 0) return Array.Empty<UserRef>();

        if (s.StartsWith('['))
        {
            try
            {
                var parsed = System.Text.Json.JsonSerializer.Deserialize<List<System.Text.Json.JsonElement>>(s) ?? new();
                return parsed
                    .Select(e => (e.ValueKind == System.Text.Json.JsonValueKind.String ? e.GetString() : e.GetRawText())?.Trim())
                    .Where(p => !string.IsNullOrEmpty(p))
                    .Select(p => new UserRef(p!))
                    .ToList();
            }
            catch (System.Text.Json.JsonException) { /* not an array after all — treat as delimited text */ }
        }

        return s.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => new UserRef(part))
                .ToList();
    }
}
