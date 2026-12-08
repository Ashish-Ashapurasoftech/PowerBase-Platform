using System.Collections.Concurrent;

namespace PowerBase.Domain.ValueObjects;

/// <summary>
/// The one place that turns an app's time zone setting into a <see cref="TimeZoneInfo"/> and converts between UTC and the
/// app's wall clock (docs/timezone-per-app-plan.md, decisions D2 and D11).
///
/// <para><b>Naming.</b> The canonical form stored on <c>meta.App.TimeZoneId</c> is an IANA id ("America/New_York", "UTC").
/// <see cref="Resolve"/> also reads a Windows id ("Eastern Standard Time") and a Quickbase display name
/// ("(UTC-05:00) Eastern Time (US &amp; Canada)"), because imports and older rows carry those.</para>
///
/// <para><b>Daylight-saving edges</b> follow what Quickbase does with a typed time (measured in Eastern, see
/// <c>quickbase-timezone-handling</c>): a wall time skipped by the clock change (02:30 on the spring-forward day) is read as
/// the same time an hour earlier (01:30 standard time), and an ambiguous wall time (01:30 on the fall-back day) is read as its
/// first, daylight-time occurrence. .NET's own <see cref="TimeZoneInfo.ConvertTimeToUtc(DateTime, TimeZoneInfo)"/> throws for
/// the first and picks the second occurrence for the other, so it is not used directly.</para>
/// </summary>
public static class AppTimeZone
{
    /// <summary>The zone of an app that never chose one.</summary>
    public const string DefaultId = "UTC";

    /// <summary>Longest id stored in <c>meta.App.TimeZoneId</c> (the column is NVARCHAR(100), wide enough for a Quickbase label).</summary>
    public const int MaxIdLength = 100;

    private static readonly ConcurrentDictionary<string, TimeZoneInfo?> ResolveCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Quickbase labels whose system display name differs between Windows and Linux.</summary>
    private static readonly Dictionary<string, string> KnownLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Eastern Time (US & Canada)"] = "America/New_York",
        ["Central Time (US & Canada)"] = "America/Chicago",
        ["Mountain Time (US & Canada)"] = "America/Denver",
        ["Arizona"] = "America/Phoenix",
        ["Pacific Time (US & Canada)"] = "America/Los_Angeles",
        ["Alaska"] = "America/Anchorage",
        ["Hawaii"] = "Pacific/Honolulu",
        ["Coordinated Universal Time"] = "UTC",
        ["Chennai, Kolkata, Mumbai, New Delhi"] = "Asia/Kolkata",
        ["Dublin, Edinburgh, Lisbon, London"] = "Europe/London",
    };

    /// <summary>IANA ids → Windows ids, for a host without ICU support for IANA names.</summary>
    private static readonly Dictionary<string, string> IanaToWindows = new(StringComparer.OrdinalIgnoreCase)
    {
        ["America/New_York"] = "Eastern Standard Time",
        ["America/Detroit"] = "Eastern Standard Time",
        ["America/Kentucky/Louisville"] = "Eastern Standard Time",
        ["America/Indiana/Indianapolis"] = "Eastern Standard Time",
        ["America/Toronto"] = "Eastern Standard Time",
        ["America/Chicago"] = "Central Standard Time",
        ["America/Indiana/Knox"] = "Central Standard Time",
        ["America/North_Dakota/Center"] = "Central Standard Time",
        ["America/North_Dakota/New_Salem"] = "Central Standard Time",
        ["America/Denver"] = "Mountain Standard Time",
        ["America/Boise"] = "Mountain Standard Time",
        ["America/Phoenix"] = "US Mountain Standard Time",
        ["America/Los_Angeles"] = "Pacific Standard Time",
        ["America/Anchorage"] = "Alaskan Standard Time",
        ["America/Adak"] = "Hawaiian Standard Time",
        ["Pacific/Honolulu"] = "Hawaiian Standard Time",
        ["Europe/London"] = "GMT Standard Time",
        ["Europe/Paris"] = "Romance Standard Time",
        ["Europe/Berlin"] = "W. Europe Standard Time",
        ["Asia/Kolkata"] = "India Standard Time",
        ["Asia/Calcutta"] = "India Standard Time",
        ["Asia/Tokyo"] = "Tokyo Standard Time",
        ["Asia/Singapore"] = "Singapore Standard Time",
        ["Asia/Dubai"] = "Arabian Standard Time",
        ["America/Sao_Paulo"] = "E. South America Standard Time",
        ["Australia/Sydney"] = "AUS Eastern Standard Time",
        ["Pacific/Auckland"] = "New Zealand Standard Time",
        ["UTC"] = "UTC",
    };

    // ---- naming ----

    /// <summary>The zone an id names (IANA id, Windows id or Quickbase display name); null when blank or not a known zone.</summary>
    public static TimeZoneInfo? Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var name = id.Trim();
        if (name.Length > MaxIdLength) return null;
        return ResolveCache.GetOrAdd(name, ResolveUncached);
    }

    /// <summary>The zone an id names, or UTC when it is blank or unknown (what a reader that must not fail uses).</summary>
    public static TimeZoneInfo ResolveOrUtc(string? id) => Resolve(id) ?? TimeZoneInfo.Utc;

    /// <summary>The Quickbase display name ("Eastern Time (US &amp; Canada)") of a zone id the label table lists, or null when it lists none.</summary>
    public static string? KnownLabelOf(string zoneId) => KnownLabels.FirstOrDefault(k => string.Equals(k.Value, zoneId, StringComparison.OrdinalIgnoreCase)).Key;

    /// <summary>
    /// The IANA id to store for what the user, an import or an older row named: an IANA id stays as written (so "America/Detroit"
    /// is not rewritten to "America/New_York"), a Windows id or Quickbase label becomes its IANA id. Null when it names no known zone.
    /// </summary>
    public static string? Normalize(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var name = id.Trim();
        var zone = Resolve(name);
        if (zone is null) return null;

        if (string.Equals(name, "UTC", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "Etc/UTC", StringComparison.OrdinalIgnoreCase))
            return DefaultId;
        // Already an IANA id (they contain a slash; Windows ids and labels do not start that way).
        if (name.Contains('/') && !name.StartsWith('('))
            return string.Equals(name, "Asia/Calcutta", StringComparison.OrdinalIgnoreCase) ? "Asia/Kolkata" : CanonicalCase(name, zone);

        if (zone.HasIanaId) return zone.Id;
        if (zone.Id == "UTC") return DefaultId;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana)
            ? (string.Equals(iana, "Etc/UTC", StringComparison.OrdinalIgnoreCase) ? DefaultId : iana)
            : null;
    }

    /// <summary>The name SQL Server's <c>AT TIME ZONE</c> knows <paramref name="zone"/> by (a Windows id such as "Eastern Standard Time"); null
    /// for UTC (nothing to convert) or a zone with no such name. Only letters, digits, spaces and a few marks, so it is safe to write into SQL.</summary>
    public static string? SqlZoneName(TimeZoneInfo zone)
    {
        if (zone.BaseUtcOffset == TimeSpan.Zero && !zone.SupportsDaylightSavingTime) return null;
        string? name;
        if (!zone.HasIanaId) name = zone.Id;
        else if (TimeZoneInfo.TryConvertIanaIdToWindowsId(zone.Id, out var windowsId)) name = windowsId;
        else name = IanaToWindows.GetValueOrDefault(zone.Id);
        return name is { Length: > 0 and <= 80 } && name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '(' or ')' or '+' or '-' or '.' or ',' or '&' or '/' or '_')
            ? name
            : null;
    }

    /// <summary>True when <paramref name="id"/> names a known zone; <paramref name="normalized"/> is the id to store.</summary>
    public static bool TryNormalize(string? id, out string normalized)
    {
        normalized = Normalize(id) ?? string.Empty;
        return normalized.Length > 0;
    }

    private static string CanonicalCase(string name, TimeZoneInfo zone) => zone.HasIanaId ? zone.Id : name;

    private static TimeZoneInfo? ResolveUncached(string name)
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById(name, out var zone)) return zone;

        // No ICU: an IANA id the system does not know, through the Windows id.
        if (IanaToWindows.TryGetValue(name, out var windowsId) && TimeZoneInfo.TryFindSystemTimeZoneById(windowsId, out var viaWindows))
            return viaWindows;

        // Quickbase display names: "(UTC-05:00) Eastern Time (US & Canada)" -> the zone whose display or standard name matches.
        var label = Label(name);
        foreach (var z in TimeZoneInfo.GetSystemTimeZones())
        {
            if (string.Equals(Label(z.DisplayName), label, StringComparison.OrdinalIgnoreCase)
                || string.Equals(z.StandardName, label, StringComparison.OrdinalIgnoreCase))
                return z;
        }
        return KnownLabels.TryGetValue(label, out var iana) && TimeZoneInfo.TryFindSystemTimeZoneById(iana, out var known) ? known : null;
    }

    /// <summary>"(UTC-05:00) Eastern Time (US &amp; Canada)" → "Eastern Time (US &amp; Canada)"; text without a leading "(...)" is returned as is.</summary>
    private static string Label(string name) =>
        name.StartsWith('(') && name.IndexOf(')') is var close and > 0 ? name[(close + 1)..].Trim() : name.Trim();

    // ---- conversion ----

    /// <summary>
    /// A wall-clock time in <paramref name="zone"/> as the UTC instant it names, with the daylight-saving rules in the class summary.
    /// The result has <see cref="DateTimeKind.Utc"/>; the kind of <paramref name="wall"/> is ignored (it is always read as wall clock).
    /// </summary>
    public static DateTime ToUtc(DateTime wall, TimeZoneInfo zone)
    {
        var w = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);

        if (zone.IsInvalidTime(w))
        {
            // The clock jumped over this time. Read it as the same time one jump earlier, on the offset in force before the jump.
            var before = zone.GetUtcOffset(w.AddDays(-2));
            var after = zone.GetUtcOffset(w.AddDays(2));
            var jump = after - before;
            if (jump <= TimeSpan.Zero) jump = TimeSpan.FromHours(1);
            return DateTime.SpecifyKind(w - jump - before, DateTimeKind.Utc);
        }

        if (zone.IsAmbiguousTime(w))
        {
            // The clock repeated this time: the first occurrence is the one still on the larger (daylight) offset.
            var first = zone.GetAmbiguousTimeOffsets(w).Max();
            return DateTime.SpecifyKind(w - first, DateTimeKind.Utc);
        }

        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(w, zone), DateTimeKind.Utc);
    }

    // ISO 8601 as the UI, the API and the pipelines write it: a date, optionally a time (seconds and fraction optional), optionally Z or an offset.
    private static readonly System.Text.RegularExpressions.Regex IsoInstant = new(
        @"^(?<date>\d{4}-\d{2}-\d{2})(?:[T ](?<time>\d{2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?))?\s*(?<zone>Z|z|[+-]\d{2}(?::?\d{2})?)?$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads a value written to a Date &amp; Time field as the UTC instant it names (decision D3):
    /// <list type="bullet">
    /// <item>text with <c>Z</c> or an offset ("2026-11-15T12:30:00Z", "2026-11-15T18:00:00+05:30") is that exact instant;</item>
    /// <item>text without a zone ("2026-11-15T07:30:00", "2026-11-15") is a wall-clock time in <paramref name="zone"/> (the app's zone),
    /// with the daylight-saving rules of <see cref="ToUtc"/>; the browser's zone plays no part;</item>
    /// <item>a <see cref="DateTime"/> or <see cref="DateTimeOffset"/> is already an instant (a writer that built one meant it: imports,
    /// pipelines, the system columns); a DateTime of unspecified kind is taken as UTC, which is how it was stored before.</item>
    /// </list>
    /// False (and the value is left alone) for anything else: blank, a non-ISO text ("05-04-2026"), a number.
    /// </summary>
    public static bool TryParseInstant(object? raw, TimeZoneInfo zone, out DateTime utc)
    {
        utc = default;
        switch (raw)
        {
            case DateTime d:
                utc = d.Kind switch
                {
                    DateTimeKind.Utc => d,
                    DateTimeKind.Local => d.ToUniversalTime(),
                    _ => DateTime.SpecifyKind(d, DateTimeKind.Utc),
                };
                return true;
            case DateTimeOffset o:
                utc = o.UtcDateTime;
                return true;
            case string s:
            {
                var m = IsoInstant.Match(s.Trim());
                if (!m.Success) return false;
                try { return TryParseIso(m, zone, out utc); }
                catch (ArgumentOutOfRangeException) { return false; }   // an instant outside DateTime's range
            }
            default:
                return false;
        }
    }

    private static bool TryParseIso(System.Text.RegularExpressions.Match m, TimeZoneInfo zone, out DateTime utc)
    {
        utc = default;
        var time = m.Groups["time"].Success ? m.Groups["time"].Value : "00:00:00";
        var text = $"{m.Groups["date"].Value}T{time}";
        if (!DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var wall))
            return false;

        if (!m.Groups["zone"].Success)
        {
            utc = ToUtc(wall, zone);
            return true;
        }

        var z = m.Groups["zone"].Value;
        var offset = TimeSpan.Zero;
        if (z is not ("Z" or "z"))
        {
            var digits = z[1..].Replace(":", "");
            var hours = int.Parse(digits[..2], System.Globalization.CultureInfo.InvariantCulture);
            var minutes = digits.Length > 2 ? int.Parse(digits[2..], System.Globalization.CultureInfo.InvariantCulture) : 0;
            offset = new TimeSpan(hours, minutes, 0);
            if (z[0] == '-') offset = -offset;
        }
        utc = DateTime.SpecifyKind(wall - offset, DateTimeKind.Utc);
        return true;
    }

    /// <summary>A UTC instant as the wall-clock time in <paramref name="zone"/> (kind Unspecified, because it is not an instant).</summary>
    public static DateTime ToLocal(DateTime utc, TimeZoneInfo zone) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone), DateTimeKind.Unspecified);

    /// <summary>The calendar date it is right now in <paramref name="zone"/> (midnight, kind Unspecified).</summary>
    public static DateTime LocalToday(TimeZoneInfo zone, DateTime? utcNow = null) => ToLocal(utcNow ?? DateTime.UtcNow, zone).Date;

    /// <summary>The UTC instant a calendar day starts at in <paramref name="zone"/> (its midnight; a midnight the clocks skip uses the rule above).</summary>
    public static DateTime StartOfDayUtc(DateTime localDate, TimeZoneInfo zone) => ToUtc(localDate.Date, zone);
}
