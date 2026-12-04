using System;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.Infrastructure.Pipelines;

/// <summary>Resolves a schedule's zone id to a <see cref="TimeZoneInfo"/>, UTC when it is blank or unknown. The lookup (IANA id, Windows
/// id, Quickbase label, and the IANA to Windows fallback for a host without ICU) is <see cref="AppTimeZone"/>'s, shared with the app zone.</summary>
public static class TimeZoneMapper
{
    public static TimeZoneInfo ResolveTimeZone(string timeZoneId) => AppTimeZone.ResolveOrUtc(timeZoneId);
}
