using PowerBase.Application.Pipelines.Queries.GetTimeZones;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.Application.Common.TimeZones;

/// <summary>
/// The time zones a person can pick (App Properties, pipeline and import schedules), as IANA ids with a label that shows the current
/// UTC offset, sorted by that offset. Built from the zones the host knows plus a fixed set of common ones, so the list is never empty on
/// a host with a small zone database. Cached for an hour: the zone set does not change while the process runs, and only the offset in
/// each label moves (daylight saving).
/// </summary>
public static class TimeZoneCatalog
{
    private static readonly string[] RepresentativeZones =
    {
        "UTC", "Asia/Kolkata", "Asia/Tokyo", "Asia/Dubai", "Asia/Singapore", "Europe/London", "Europe/Paris", "Europe/Berlin",
        "America/New_York", "America/Chicago", "America/Denver", "America/Los_Angeles", "America/Toronto", "America/Sao_Paulo",
        "Australia/Sydney", "Pacific/Auckland",
    };

    private static readonly object Gate = new();
    private static IReadOnlyList<TimeZoneDto>? _cached;
    private static DateTime _cachedAtUtc;

    public static IReadOnlyList<TimeZoneDto> List()
    {
        lock (Gate)
        {
            if (_cached is not null && DateTime.UtcNow - _cachedAtUtc < TimeSpan.FromHours(1)) return _cached;
            _cached = Build(DateTime.UtcNow);
            _cachedAtUtc = DateTime.UtcNow;
            return _cached;
        }
    }

    internal static IReadOnlyList<TimeZoneDto> Build(DateTime utcNow)
    {
        var byId = new Dictionary<string, (TimeZoneDto Dto, TimeSpan Offset)>(StringComparer.OrdinalIgnoreCase);

        void Add(string id, TimeZoneInfo zone)
        {
            if (byId.ContainsKey(id)) return;
            var offset = zone.GetUtcOffset(utcNow);
            var sign = offset.Ticks >= 0 ? "+" : "-";
            var label = $"(UTC{sign}{Math.Abs(offset.Hours):00}:{Math.Abs(offset.Minutes):00}) {id} ({zone.StandardName})";
            byId[id] = (new TimeZoneDto { Id = id, DisplayName = label }, offset);
        }

        foreach (var zone in TimeZoneInfo.GetSystemTimeZones())
        {
            var id = AppTimeZone.Normalize(zone.Id);
            if (id is not null) Add(id, zone);
        }

        foreach (var id in RepresentativeZones)
        {
            var zone = AppTimeZone.Resolve(id);
            if (zone is not null) Add(id, zone);
        }

        if (!byId.ContainsKey("UTC"))
            byId["UTC"] = (new TimeZoneDto { Id = "UTC", DisplayName = "(UTC+00:00) UTC (Coordinated Universal Time)" }, TimeSpan.Zero);

        return byId.Values
            .OrderBy(v => v.Offset.TotalMinutes)
            .ThenBy(v => v.Dto.Id, StringComparer.OrdinalIgnoreCase)
            .Select(v => v.Dto)
            .ToList();
    }
}
