using System.Globalization;
using FluentAssertions;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.UnitTests.Apps;

/// <summary>
/// The app time zone helper. The Eastern vectors are what Quickbase gave on a live realm (4 Dec 2026, Tes app, raw UTC read back from the
/// record JSON): typed 11-15-2026 07:30 AM -> 12:30Z, 07-15-2026 -> 11:30Z, the spring-forward time 02:30 -> 06:30Z (01:30 EST), the
/// fall-back time 01:30 -> 05:30Z (the first, daylight occurrence). The Sydney vectors apply the same rule (decision D11) and have NOT been
/// measured in Quickbase yet; repeat that measurement before treating them as fact.
/// </summary>
public class AppTimeZoneTests
{
    private static readonly TimeZoneInfo Eastern = AppTimeZone.Resolve("America/New_York")!;
    private static readonly TimeZoneInfo Sydney = AppTimeZone.Resolve("Australia/Sydney")!;
    private static readonly TimeZoneInfo Hawaii = AppTimeZone.Resolve("Pacific/Honolulu")!;

    private static DateTime Utc(string iso) =>
        DateTime.SpecifyKind(DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), DateTimeKind.Utc);

    private static DateTime Wall(string text) => DateTime.Parse(text, CultureInfo.InvariantCulture);

    [Theory]
    // measured in Quickbase (Eastern)
    [InlineData("2026-11-15 07:30", "2026-11-15T12:30:00Z")]   // EST, UTC-5
    [InlineData("2026-07-15 07:30", "2026-07-15T11:30:00Z")]   // EDT, UTC-4
    [InlineData("2027-03-14 02:30", "2027-03-14T06:30:00Z")]   // skipped by spring-forward: reads as 01:30 EST
    [InlineData("2027-11-07 01:30", "2027-11-07T05:30:00Z")]   // ambiguous on fall-back: first (EDT) occurrence
    // neighbours that are not edge cases
    [InlineData("2027-03-14 01:59", "2027-03-14T06:59:00Z")]
    [InlineData("2027-03-14 03:00", "2027-03-14T07:00:00Z")]   // first valid time after the jump, EDT
    [InlineData("2027-11-07 00:59", "2027-11-07T04:59:00Z")]
    [InlineData("2027-11-07 02:00", "2027-11-07T07:00:00Z")]   // after the repeat, EST
    public void ToUtc_Eastern_MatchesQuickbase(string wall, string expectedUtc) =>
        AppTimeZone.ToUtc(Wall(wall), Eastern).Should().Be(Utc(expectedUtc));

    [Theory]
    // D11 applied to a southern-hemisphere zone (not measured in Quickbase)
    [InlineData("2026-12-04 23:59", "2026-12-04T12:59:00Z")]   // AEDT, UTC+11
    [InlineData("2027-10-03 02:30", "2027-10-02T15:30:00Z")]   // skipped: 01:30 AEST (UTC+10)
    [InlineData("2027-04-04 02:30", "2027-04-03T15:30:00Z")]   // ambiguous: first occurrence is AEDT (UTC+11)
    public void ToUtc_Sydney_FollowsTheSameRule(string wall, string expectedUtc) =>
        AppTimeZone.ToUtc(Wall(wall), Sydney).Should().Be(Utc(expectedUtc));

    [Fact]
    public void ToUtc_UtcZone_KeepsTheWallClock() =>
        AppTimeZone.ToUtc(Wall("2026-11-15 07:30"), TimeZoneInfo.Utc).Should().Be(Utc("2026-11-15T07:30:00Z"));

    [Fact]
    public void ToUtc_ResultIsUtcKind_AndIgnoresTheKindOfTheInput()
    {
        var local = DateTime.SpecifyKind(Wall("2026-11-15 07:30"), DateTimeKind.Local);
        var asUtc = DateTime.SpecifyKind(Wall("2026-11-15 07:30"), DateTimeKind.Utc);
        AppTimeZone.ToUtc(local, Eastern).Kind.Should().Be(DateTimeKind.Utc);
        AppTimeZone.ToUtc(local, Eastern).Should().Be(AppTimeZone.ToUtc(asUtc, Eastern));
    }

    [Theory]
    [InlineData("2026-11-15T12:30:00Z", "2026-11-15 07:30")]
    [InlineData("2026-07-15T11:30:00Z", "2026-07-15 07:30")]
    public void ToLocal_Eastern_IsTheWallClock(string utc, string expectedWall) =>
        AppTimeZone.ToLocal(Utc(utc), Eastern).Should().Be(Wall(expectedWall));

    [Fact]
    public void ToLocal_ThenToUtc_RoundTripsAnyInstantOutsideTheRepeatedHour()
    {
        foreach (var instant in new[] { "2026-01-15T03:00:00Z", "2026-03-08T06:59:00Z", "2026-03-08T07:00:00Z", "2026-11-01T04:59:00Z", "2026-11-01T07:00:00Z" })
        {
            var utc = Utc(instant);
            AppTimeZone.ToUtc(AppTimeZone.ToLocal(utc, Eastern), Eastern).Should().Be(utc, instant);
        }
    }

    [Fact]
    public void LocalToday_FollowsTheAppZone()
    {
        // Quickbase's Today() at 2026-12-04 06:40Z: Eastern and Sydney already on 12-04, Hawaii still on 12-03.
        var now = Utc("2026-12-04T06:40:00Z");
        AppTimeZone.LocalToday(Eastern, now).Should().Be(new DateTime(2026, 12, 4));
        AppTimeZone.LocalToday(Sydney, now).Should().Be(new DateTime(2026, 12, 4));
        AppTimeZone.LocalToday(Hawaii, now).Should().Be(new DateTime(2026, 12, 3));
    }

    [Fact]
    public void StartOfDayUtc_IsTheLocalMidnight()
    {
        AppTimeZone.StartOfDayUtc(new DateTime(2026, 12, 4, 15, 20, 0), Eastern).Should().Be(Utc("2026-12-04T05:00:00Z"));
        AppTimeZone.StartOfDayUtc(new DateTime(2026, 12, 4), Sydney).Should().Be(Utc("2026-12-03T13:00:00Z"));
    }

    [Theory]
    [InlineData("America/New_York")]
    [InlineData("Eastern Standard Time")]
    [InlineData("(UTC-05:00) Eastern Time (US & Canada)")]
    [InlineData("  America/New_York  ")]
    public void Resolve_AcceptsIanaWindowsAndQuickbaseNames(string name) =>
        AppTimeZone.Resolve(name)!.GetUtcOffset(new DateTime(2026, 1, 15)).Should().Be(TimeSpan.FromHours(-5));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Nowhere")]
    [InlineData("America/Nowhere")]
    public void Resolve_Unknown_IsNull_AndResolveOrUtcFallsBackToUtc(string? name)
    {
        AppTimeZone.Resolve(name).Should().BeNull();
        AppTimeZone.ResolveOrUtc(name).Should().Be(TimeZoneInfo.Utc);
    }

    [Fact]
    public void Resolve_TooLongName_IsRejected() =>
        AppTimeZone.Resolve(new string('x', AppTimeZone.MaxIdLength + 1)).Should().BeNull();

    [Theory]
    [InlineData("America/New_York", "America/New_York")]
    [InlineData("America/Detroit", "America/Detroit")]                              // an IANA id stays as chosen
    [InlineData("Eastern Standard Time", "America/New_York")]                       // Windows id
    [InlineData("(UTC-05:00) Eastern Time (US & Canada)", "America/New_York")]      // Quickbase label
    [InlineData("UTC", "UTC")]
    [InlineData("Etc/UTC", "UTC")]
    [InlineData("Asia/Calcutta", "Asia/Kolkata")]
    [InlineData("Australia/Sydney", "Australia/Sydney")]
    [InlineData("Nowhere", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Normalize_GivesTheIanaIdToStore(string? input, string? expected) =>
        AppTimeZone.Normalize(input).Should().Be(expected);

    [Fact]
    public void TryNormalize_ReportsUnknownNames()
    {
        AppTimeZone.TryNormalize("Australia/Sydney", out var ok).Should().BeTrue();
        ok.Should().Be("Australia/Sydney");
        AppTimeZone.TryNormalize("Nowhere", out var bad).Should().BeFalse();
        bad.Should().BeEmpty();
    }
}
