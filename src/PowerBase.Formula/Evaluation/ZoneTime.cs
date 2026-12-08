namespace PowerBase.Formula.Evaluation;

/// <summary>
/// Conversions between a UTC instant and the wall clock in the evaluation's time zone (<see cref="EvaluationOptions.TimeZone"/>, the
/// app's zone). A formula timestamp is an instant; "the hour", "the day" and "the weekday" of it are read in the app zone, and a
/// date plus a time of day is turned back into an instant in that zone (docs/timezone-per-app-plan.md, Phase 3).
///
/// <para>The daylight-saving rules are Quickbase's, measured in Eastern (decision D11): a wall time the clocks skip (02:30 on the
/// spring-forward day) is read as the same time one jump earlier (01:30 standard time), and an ambiguous wall time (01:30 on the
/// fall-back day) is read as its first, daylight-time occurrence. This is the same rule as <c>AppTimeZone.ToUtc</c> in the Domain
/// project, which the formula library cannot reference; a unit test keeps the two in step.</para>
/// </summary>
public static class ZoneTime
{
    /// <summary>The wall clock in <paramref name="zone"/> at the instant <paramref name="utc"/> (the kind of the argument is ignored: it is UTC).</summary>
    public static DateTime ToLocal(DateTime utc, TimeZoneInfo zone)
    {
        if (ReferenceEquals(zone, TimeZoneInfo.Utc) || zone.BaseUtcOffset == TimeSpan.Zero && !zone.SupportsDaylightSavingTime)
            return DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);
        try { return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone), DateTimeKind.Unspecified); }
        catch (ArgumentException) { return DateTime.SpecifyKind(utc, DateTimeKind.Unspecified); }   // outside the zone's range of years
    }

    /// <summary>The instant (kind Utc) at which the wall clock in <paramref name="zone"/> reads <paramref name="wall"/>.</summary>
    public static DateTime ToUtc(DateTime wall, TimeZoneInfo zone)
    {
        var w = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (ReferenceEquals(zone, TimeZoneInfo.Utc) || zone.BaseUtcOffset == TimeSpan.Zero && !zone.SupportsDaylightSavingTime)
            return DateTime.SpecifyKind(w, DateTimeKind.Utc);

        try
        {
            if (zone.IsInvalidTime(w))
            {
                var before = zone.GetUtcOffset(w.AddDays(-2));
                var after = zone.GetUtcOffset(w.AddDays(2));
                var jump = after - before;
                if (jump <= TimeSpan.Zero) jump = TimeSpan.FromHours(1);
                return DateTime.SpecifyKind(w - jump - before, DateTimeKind.Utc);
            }

            if (zone.IsAmbiguousTime(w))
                return DateTime.SpecifyKind(w - zone.GetAmbiguousTimeOffsets(w).Max(), DateTimeKind.Utc);

            return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(w, zone), DateTimeKind.Utc);
        }
        catch (ArgumentException) { return DateTime.SpecifyKind(w, DateTimeKind.Utc); }   // outside the zone's range of years
    }
}
