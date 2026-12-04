using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using PowerBase.Domain.Entities;

namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// REST record-value rules measured on a live Quickbase realm (2026-12-04, per-type input matrix).
/// <see cref="Rest"/> returns a converted value, <see cref="Pass"/> (use the generic conversion) or <see cref="Fail"/> (incompatible).
/// </summary>
public static class QbInputRules
{
    public static readonly object Pass = new();
    public static readonly object Fail = new();

    /// <summary>Numbers as Quickbase reads them from text: optional sign, digits, optional "." and decimals, optional exponent.</summary>
    public static readonly Regex NUMBER = new(@"^[+-]?\d+(\.\d*)?([eE][+-]?\d+)?$", RegexOptions.Compiled);
    private static readonly Regex TIME_AMPM = new(@"^(\d{1,2})(?::(\d{2}))?(?::(\d{2})(\.\d+)?)?\s*([aApP])\.?[mM]\.?$", RegexOptions.Compiled);
    private static readonly Regex TIME_24 = new(@"^(\d{1,2}):(\d{2})(?::(\d{2})(\.\d+)?)?$", RegexOptions.Compiled);
    private static readonly Regex DURATION_CLOCK = new(@"^(-)?(\d+):(\d{1,2})(?::(\d{1,2})(\.\d+)?)?$", RegexOptions.Compiled);
    private static readonly Regex DURATION_WORDS = new(@"^([+-]?\d+(?:\.\d+)?)\s*(weeks?|days?|hours?|hrs?|minutes?|mins?|seconds?|secs?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ISO_TS = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:?\d{2})?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static object? Rest(string qbType, JsonElement v, AppField field, TimeZoneInfo zone)
    {
        switch (qbType)
        {
            case "text" or "rich-text" or "text-multi-line" or "email" or "phone" or "url" or "text-multiple-choice":
                return v.ValueKind switch
                {
                    JsonValueKind.String => Lines(v.GetString()!),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Array => string.Join(";", v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())),
                    _ => Pass,
                };
            case "multitext":
            {
                IEnumerable<string> items = v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString()!.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0),
                    JsonValueKind.Array => v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText()),
                    _ => null!,
                };
                if (items is null) return Pass;
                var list = items.Distinct().ToList();
                return list.Count == 0 ? null : JsonSerializer.Serialize(list);
            }
            case "date":
                return v.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Array or JsonValueKind.Object ? Fail : Pass;
            case "timestamp":
                if (v.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Array or JsonValueKind.Object) return Fail;
                if (v.ValueKind == JsonValueKind.String)
                {
                    var raw = v.GetString()!.Trim();
                    if (raw.Length == 0 || raw.Equals("now", StringComparison.OrdinalIgnoreCase) || raw.Equals("today", StringComparison.OrdinalIgnoreCase)) return Pass;
                    if (!ISO_TS.IsMatch(raw)) return Fail;
                }
                return Pass;
            case "timeofday":
                if (v.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    throw QbApiException.BadRequest($"The value for Time Of Day field with ID \"{field.Fid}\" is invalid.");
                if (v.ValueKind == JsonValueKind.String)
                {
                    var raw = v.GetString()!.Trim();
                    if (raw.Length == 0) return null;
                    return TimeOfDay(raw) ?? throw QbApiException.BadRequest($"The value for Time Of Day field with ID \"{field.Fid}\" is invalid.");
                }
                return Pass;
            case "duration" when field.TypeCode is not ("NumericRange" or "Reference"):
                if (v.ValueKind == JsonValueKind.Number) return Math.Truncate(v.GetDecimal()) / QbValueFormatter.MS_PER_MINUTE;
                if (v.ValueKind == JsonValueKind.String)
                    return DurationMs(v.GetString()!) is { } ms ? ms / QbValueFormatter.MS_PER_MINUTE : null;
                return Pass;
            case "numeric" or "currency" or "rating" or "percent" when field.TypeCode is not ("NumericRange" or "Reference"):
                if (v.ValueKind == JsonValueKind.String)
                {
                    var t = v.GetString()!.Trim();
                    if (t.Length == 0) return null;
                    if (!NUMBER.IsMatch(t) || !double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var dbl) || !InRange(dbl)) return Fail;
                    var n = (decimal)dbl;
                    return qbType == "percent" ? n * 100m : n;
                }
                if (v.ValueKind == JsonValueKind.Number && !InRange(v.GetDouble())) return Fail;
                return Pass;
            case "file":
                return v.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Array
                    ? throw QbApiException.BadRequest($"Cannot find file attachment content for field with ID '{field.Fid}'.")
                    : Pass;
            case "user" or "multiuser":
                // Quickbase resolves a user object only by "id" (an object with only email/name is stored as no user).
                if (v.ValueKind == JsonValueKind.Object && !v.TryGetProperty("id", out _)) return null;
                return Pass;
            default:
                return Pass;
        }
    }

    /// <summary>Our number columns are DECIMAL(18,4): larger values cannot be stored (Quickbase keeps them as doubles).</summary>
    private static bool InRange(double d) => !double.IsNaN(d) && !double.IsInfinity(d) && Math.Abs(d) < 1e14;

    public static string Lines(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>"10:30 PM", "10 PM", "22:30:15.250" → "HH:mm:ss[.fff]"; null when invalid.</summary>
    public static string? TimeOfDay(string raw)
    {
        int h, m, sec; string? frac;
        var a = TIME_AMPM.Match(raw);
        if (a.Success)
        {
            h = int.Parse(a.Groups[1].Value); m = a.Groups[2].Success ? int.Parse(a.Groups[2].Value) : 0;
            sec = a.Groups[3].Success ? int.Parse(a.Groups[3].Value) : 0; frac = a.Groups[4].Success ? a.Groups[4].Value : null;
            if (h < 1 || h > 12) return null;
            var pm = char.ToLowerInvariant(a.Groups[5].Value[0]) == 'p';
            h = h % 12 + (pm ? 12 : 0);
        }
        else
        {
            var b = TIME_24.Match(raw);
            if (!b.Success) return null;
            h = int.Parse(b.Groups[1].Value); m = int.Parse(b.Groups[2].Value);
            sec = b.Groups[3].Success ? int.Parse(b.Groups[3].Value) : 0; frac = b.Groups[4].Success ? b.Groups[4].Value : null;
        }
        if (h > 23 || m > 59 || sec > 59) return null;
        var ms = frac is null ? 0 : (int)Math.Round(double.Parse("0" + frac, CultureInfo.InvariantCulture) * 1000);
        return ms == 0 ? $"{h:00}:{m:00}:{sec:00}" : $"{h:00}:{m:00}:{sec:00}.{ms:000}";
    }

    /// <summary>Quickbase duration text → milliseconds: "h:mm[:ss[.f]]", "N days/hours/…", or a plain number of ms (truncated); null if unreadable.</summary>
    public static decimal? DurationMs(string raw)
    {
        var t = raw.Trim();
        if (t.Length == 0) return null;
        var c = DURATION_CLOCK.Match(t);
        if (c.Success)
        {
            decimal ms = int.Parse(c.Groups[2].Value) * 3600000m + int.Parse(c.Groups[3].Value) * 60000m;
            if (c.Groups[4].Success) ms += int.Parse(c.Groups[4].Value) * 1000m;
            if (c.Groups[5].Success) ms += Math.Round(decimal.Parse("0" + c.Groups[5].Value, CultureInfo.InvariantCulture) * 1000m);
            return c.Groups[1].Success ? -ms : ms;
        }
        var w = DURATION_WORDS.Match(t);
        if (w.Success)
        {
            var n = decimal.Parse(w.Groups[1].Value, CultureInfo.InvariantCulture);
            var unit = w.Groups[2].Value.ToLowerInvariant();
            var per = unit.StartsWith("w") ? 604800000m : unit.StartsWith("d") ? 86400000m : unit.StartsWith("h") ? 3600000m : unit.StartsWith("m") ? 60000m : 1000m;
            return n * per;
        }
        if (NUMBER.IsMatch(t) && decimal.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain)) return Math.Truncate(plain);
        return null;
    }

    /// <summary>
    /// Quickbase decodes file data leniently (live realm): valid base64 is decoded as is; otherwise every character outside the
    /// alphabet becomes "/", a lone trailing character gets a "/" partner, and the rest is padded.
    /// </summary>
    public static byte[] LenientBase64(string data)
    {
        var t = data.Trim();
        try { return Convert.FromBase64String(t.Length % 4 == 0 ? t : t + new string('=', (4 - t.Length % 4) % 4)); }
        catch (FormatException) { }
        var chars = t.Select(ch => ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/' ? ch : '/').ToList();
        if (chars.Count % 4 == 1) chars.Add('/');
        var s = new string(chars.ToArray());
        s += new string('=', (4 - s.Length % 4) % 4);
        try { return Convert.FromBase64String(s); } catch (FormatException) { return Array.Empty<byte>(); }
    }
}
