using System.Globalization;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// The app's time zone (App Properties &gt; Date Formatting &gt; Time Zone) and how Quickbase's XML calls read a date-time
/// with it, measured on a live realm (app in "(UTC-05:00) Eastern Time (US &amp; Canada)"):
/// <list type="bullet">
/// <item>"MM-DD-YYYY HH:mm[ AM/PM]" and "YYYY-MM-DD HH:mm" are wall-clock times in the app's zone (DST aware);</item>
/// <item>ISO text with a 'T' ("2026-03-15T10:00:00", with or without Z) is UTC, an explicit offset is honoured;</item>
/// <item>milliseconds since the epoch are app-zone wall clock as well, unless the call sends <c>msInUTC=1</c>.</item>
/// </list>
/// </summary>
public static class QbTimeZone
{
    /// <summary>The app's zone (<c>meta.App.TimeZoneId</c>, an IANA id); UTC when it is not a known zone.</summary>
    public static TimeZoneInfo ForApp(App app) => AppTimeZone.ResolveOrUtc(app.TimeZoneId);

    /// <summary>The zone named by an app's raw Formatting JSON (<c>Date.TimeZone</c>), UTC when none is set. Only for callers that hold the
    /// JSON and not the app; the app's own zone is <see cref="ForApp"/>.</summary>
    public static TimeZoneInfo OfApp(string? formattingJson) => AppTimeZone.ResolveOrUtc(AppFormattingSettings.GetTimeZone(formattingJson));

    /// <summary>IANA id, Windows id, or a Quickbase display name such as "(UTC-05:00) Eastern Time (US &amp; Canada)"; null when unknown.</summary>
    public static TimeZoneInfo? Resolve(string? id) => AppTimeZone.Resolve(id);

    /// <summary>
    /// The app time zone as Quickbase getApp writes it: "(UTC-05:00) Eastern Time (US &amp; Canada)" — the zone's standard
    /// offset, then its Windows-style name. A stored Quickbase label is returned as is.
    /// </summary>
    public static string QbLabel(App app) => LabelOf(app.TimeZoneId);

    /// <summary>The same label for a zone named in a raw Formatting JSON (<c>Date.TimeZone</c>), for callers that hold only the JSON.</summary>
    public static string QbLabel(string? formattingJson) => LabelOf(AppFormattingSettings.GetTimeZone(formattingJson));

    private static string LabelOf(string? zoneId)
    {
        var id = string.IsNullOrWhiteSpace(zoneId) ? "UTC" : zoneId;
        if (id.TrimStart().StartsWith('(')) return id.Trim();
        var zone = Resolve(id) ?? TimeZoneInfo.Utc;
        var known = AppTimeZone.KnownLabelOf(zone.Id);
        var name = known
            ?? (zone.DisplayName.StartsWith('(') && zone.DisplayName.IndexOf(')') is var c and > 0 ? zone.DisplayName[(c + 1)..].Trim() : zone.StandardName);
        var off = zone.BaseUtcOffset;
        var prefix = off == TimeSpan.Zero ? "(UTC)" : $"(UTC{(off < TimeSpan.Zero ? "-" : "+")}{off.Duration():hh\\:mm})";
        return $"{prefix} {name}";
    }

    private static readonly string[] WALL_FORMATS =
    {
        "MM-dd-yyyy", "M-d-yyyy", "MM/dd/yyyy", "M/d/yyyy",
        "MM-dd-yyyy HH:mm", "MM-dd-yyyy H:mm", "MM-dd-yyyy HH:mm:ss", "MM-dd-yyyy hh:mm tt", "MM-dd-yyyy h:mm tt",
        "M-d-yyyy H:mm", "M-d-yyyy h:mm tt", "MM/dd/yyyy HH:mm", "MM/dd/yyyy hh:mm tt", "M/d/yyyy H:mm", "M/d/yyyy h:mm tt",
        "yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd hh:mm tt",
    };

    /// <summary>Reads a Quickbase XML date-time value into UTC (rules above); null when it is not a date-time.</summary>
    public static DateTime? ParseToUtc(string text, TimeZoneInfo zone, bool msInUtc = false)
    {
        var s = text.Trim();
        if (s.Length == 0) return null;
        if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ms) && s.Length >= 9)
        {
            var instant = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
            return msInUtc ? instant : FromWall(DateTime.SpecifyKind(instant, DateTimeKind.Unspecified), zone);
        }
        if (s.Contains('T'))
        {
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var iso)) return iso.UtcDateTime;
            return null;
        }
        if (DateTime.TryParseExact(s, WALL_FORMATS, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var wall))
            return FromWall(wall, zone);
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var other))
            return other.Kind == DateTimeKind.Unspecified ? FromWall(other, zone) : other.ToUniversalTime();
        return null;
    }

    /// <summary>A wall-clock time in the app's zone as UTC, with Quickbase's daylight-saving rules (a skipped time reads an hour earlier,
    /// an ambiguous one takes its first occurrence): see <see cref="AppTimeZone.ToUtc"/>.</summary>
    private static DateTime FromWall(DateTime wall, TimeZoneInfo zone) => AppTimeZone.ToUtc(wall, zone);
}
