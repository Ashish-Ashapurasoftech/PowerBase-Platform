using FluentAssertions;
using PowerBase.Application.Common.Formatting;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.UnitTests.Fields;

/// <summary>
/// A Date &amp; Time is an instant, so reading it as a Date, a Time of Day or text, and building one from a Date or from typed text, all go
/// through the app's zone (docs/timezone-per-app-plan.md, Phase 5 "server display text"). A UTC app behaves as every app did before.
/// </summary>
public class FieldTypeConversionTimeZoneTests
{
    private static readonly TimeZoneInfo Eastern = AppTimeZone.Resolve("America/New_York")!;
    private static readonly TimeZoneInfo Sydney = AppTimeZone.Resolve("Australia/Sydney")!;

    // 03:30 UTC on 15 Nov 2026 is 10:30 PM on the 14th in New York (UTC-5) and 2:30 PM on the 15th in Sydney (UTC+11).
    private static readonly DateTime Stamp = new(2026, 11, 15, 3, 30, 0, DateTimeKind.Utc);

    private static FieldValueConversionContext In(TimeZoneInfo zone) => new() { TimeZone = zone };

    // ---- display text ----

    [Theory]
    [InlineData("America/New_York", "11-14-2026 10:30 PM")]
    [InlineData("Australia/Sydney", "11-15-2026 2:30 PM")]
    [InlineData("UTC", "11-15-2026 3:30 AM")]
    public void DisplayText_OfADateTime_IsTheAppZoneWallClock(string zoneId, string expected) =>
        DisplayValueFormatter.Format(Stamp, "DateTime", null, new AppFormattingSettings(), zone: AppTimeZone.Resolve(zoneId))
            .Should().Be(expected);

    [Fact]
    public void DisplayText_WithoutAZone_IsUtc() =>
        DisplayValueFormatter.Format(Stamp, "DateTime", null, new AppFormattingSettings()).Should().Be("11-15-2026 3:30 AM");

    [Fact]
    public void DisplayText_OfATimestampSentWithAZ_IsTheSameInstant() =>
        DisplayValueFormatter.Format("2026-11-15T03:30:00Z", "DateTime", null, new AppFormattingSettings(), zone: Eastern)
            .Should().Be("11-14-2026 10:30 PM");

    [Fact]
    public void DisplayText_OfADate_IsNeverMoved() =>
        DisplayValueFormatter.Format(new DateTime(2026, 11, 15), "Date", null, new AppFormattingSettings(), zone: Sydney).Should().Be("11-15-2026");

    // ---- converting ----

    [Fact]
    public void DateTime_ToDate_IsTheAppZoneDay() =>
        FieldValueConverter.Convert(Stamp, "DateTime", "Date", In(Eastern)).Value.Should().Be(new DateTime(2026, 11, 14));

    [Fact]
    public void DateTime_ToDate_InUtc_IsTheUtcDay() =>
        FieldValueConverter.Convert(Stamp, "DateTime", "Date", In(TimeZoneInfo.Utc)).Value.Should().Be(new DateTime(2026, 11, 15));

    [Fact]
    public void DateTime_ToTime_IsTheAppZoneWallClock() =>
        FieldValueConverter.Convert(Stamp, "DateTime", "Time", In(Eastern)).Value.Should().Be(new TimeSpan(22, 30, 0));

    [Fact]
    public void Date_ToDateTime_IsMidnightInTheAppZone()
    {
        var result = FieldValueConverter.Convert(new DateTime(2026, 11, 15), "Date", "DateTime", In(Eastern)).Value;

        result.Should().Be(new DateTime(2026, 11, 15, 5, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Date_ToDateTime_InUtc_IsMidnightUtc() =>
        ((DateTime)FieldValueConverter.Convert(new DateTime(2026, 11, 15), "Date", "DateTime", In(TimeZoneInfo.Utc)).Value!)
            .Should().Be(new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc));

    [Fact]
    public void Text_ToDateTime_IsTheAppZoneWallClock()
    {
        var result = FieldValueConverter.Convert("11-15-2026 3:30 PM", "Text", "DateTime", In(Eastern));

        // 3:30 PM EST is 20:30 UTC.
        ((DateTime)result.Value!).Should().Be(new DateTime(2026, 11, 15, 20, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void DateTime_ToText_IsTheAppZoneWallClock() =>
        FieldValueConverter.Convert(Stamp, "DateTime", "Text", In(Eastern)).Value.Should().Be("11-14-2026 10:30 PM");

    [Fact]
    public void FormulaTimestamp_ToDateTime_IsReadAsAnInstant_NotAsTheServersLocalTime()
    {
        var result = FieldValueConverter.Convert("2026-11-15T03:30:00Z", "Formula_DateTime", "DateTime", In(Eastern));

        ((DateTime)result.Value!).Should().Be(Stamp);
    }

    // ---- SQL Server's name for the zone ----

    [Theory]
    [InlineData("America/New_York", "Eastern Standard Time")]
    [InlineData("Australia/Sydney", "AUS Eastern Standard Time")]
    [InlineData("Asia/Kolkata", "India Standard Time")]
    [InlineData("Europe/London", "GMT Standard Time")]
    public void SqlZoneName_IsTheWindowsId(string ianaId, string expected) =>
        AppTimeZone.SqlZoneName(AppTimeZone.Resolve(ianaId)!).Should().Be(expected);

    [Fact]
    public void SqlZoneName_OfUtc_IsNull_SoNothingIsConverted() =>
        AppTimeZone.SqlZoneName(TimeZoneInfo.Utc).Should().BeNull();
}
