using System.Globalization;
using System.Text.RegularExpressions;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// Normalises Quickbase input values (developer.quickbase.com "Field type details") to what our record commands store.
/// </summary>
public static class QbInputValues
{
    private static readonly Regex DaysRelative = new(@"^\s*(\d+)\s+days?\s+(ago|from\s+now)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Phone as Quickbase stores it (live realm, 2026-12-04): a lowercase "x" starts the extension (" x" + its digits);
    /// the rest keeps only digits and one "+": up to 4 digits as given, 5-7 as "123-4567", 8+ as "(555) 111-2222"
    /// with the extra leading digits (and "+") in front ("+1 (555) 111-2222"). No digits and no extension → "".
    /// </summary>
    public static string Phone(string value)
    {
        var xi = value.IndexOf('x');
        var main = xi >= 0 ? value[..xi] : value;
        var ext = xi >= 0 ? new string(value[(xi + 1)..].Where(char.IsAsciiDigit).ToArray()) : null;
        var d = new string(main.Where(char.IsAsciiDigit).ToArray());
        var plus = main.Contains('+');
        string body;
        if (d.Length <= 4) body = d;
        else if (d.Length <= 7) body = d[..^4] + "-" + d[^4..];
        else
        {
            var lead = (plus ? "+" : "") + (d.Length > 10 ? d[..^10] : "");
            body = (lead.Length > 0 ? lead + " " : "") + "(" + d[Math.Max(0, d.Length - 10)..^7] + ") " + d[^7..^4] + "-" + d[^4..];
        }
        return ext is null ? body : body + " x" + ext;
    }

    /// <summary>Date: YYYY-MM-DD, or the keywords "today", "N day(s) from now", "N day(s) ago". Anything else is passed on.
    /// "Today" is the app zone's date (<paramref name="zone"/>; UTC when none is given).</summary>
    public static string? Date(string? value, DateTime? utcNow = null, TimeZoneInfo? zone = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        var today = AppTimeZone.LocalToday(zone ?? TimeZoneInfo.Utc, utcNow);
        var v = value.Trim();
        if (v.Equals("today", StringComparison.OrdinalIgnoreCase)) return today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var m = DaysRelative.Match(v);
        if (m.Success)
        {
            var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var d = m.Groups[2].Value.StartsWith("ago", StringComparison.OrdinalIgnoreCase) ? today.AddDays(-n) : today.AddDays(n);
            return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        return v;
    }

    /// <summary>
    /// DateTime: ISO 8601 with optional .sss and an optional zone (Z / +hh:mm / -hh:mm), or "now" / "today". Values with a zone
    /// are converted to UTC. Without a zone the value is the app's wall clock, read in <paramref name="zone"/> (UTC when none is given);
    /// "today" is the start of the app zone's day.
    /// </summary>
    public static string? DateTime(string? value, DateTime? utcNow = null, TimeZoneInfo? zone = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        var now = utcNow ?? System.DateTime.UtcNow;
        var appZone = zone ?? TimeZoneInfo.Utc;
        var v = value.Trim();
        if (v.Equals("now", StringComparison.OrdinalIgnoreCase)) return now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        if (v.Equals("today", StringComparison.OrdinalIgnoreCase))
            return AppTimeZone.StartOfDayUtc(AppTimeZone.LocalToday(appZone, now), appZone).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var hasZone = v.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(v, @"[+-]\d{2}:?\d{2}$");
        if (hasZone && DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        if (!hasZone && System.DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var wall))
            return AppTimeZone.ToUtc(System.DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), appZone)
                .ToString(wall.Millisecond != 0 ? "yyyy-MM-dd'T'HH:mm:ss.fff'Z'" : "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return v;
    }

    public static string ContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif", ".pdf" => "application/pdf",
        ".txt" or ".log" => "text/plain", ".csv" => "text/csv", ".xml" => "application/xml", ".json" => "application/json",
        ".doc" => "application/msword", ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xls" => "application/vnd.ms-excel", ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        _ => "application/octet-stream",
    };
}
