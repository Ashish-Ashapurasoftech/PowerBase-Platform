using FluentAssertions;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.Application.Reports;
using PowerBase.Domain.ValueObjects;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

/// <summary>
/// Quickbase REST input and query text follow the app's time zone (docs/timezone-per-app-plan.md, Phase 6): a Date &amp; Time without a
/// zone is the app's wall clock, "today" and "N days ago" are the app zone's days, and one with a Z or an offset stays exact.
/// A UTC app (and a call with no zone) reads as every call did before.
/// </summary>
public class QbRestTimeZoneTests
{
    private static readonly TimeZoneInfo Eastern = AppTimeZone.Resolve("America/New_York")!;
    private static readonly TimeZoneInfo Kiritimati = AppTimeZone.Resolve("Pacific/Kiritimati")!;   // UTC+14

    // 03:30 UTC on 5 Nov 2026 is still the evening of the 4th in New York (22:30 EST); it is already the 5th, 17:30, in Kiritimati.
    private static readonly DateTime Now = new(2026, 11, 5, 3, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("today", "2026-11-04")]
    [InlineData("3 days ago", "2026-11-01")]
    [InlineData("1 day from now", "2026-11-05")]
    [InlineData("2019-12-18", "2019-12-18")]
    public void Date_Keywords_AreTheAppZoneDays(string input, string expected) =>
        QbInputValues.Date(input, Now, Eastern).Should().Be(expected);

    [Fact]
    public void Date_Today_InAnEastZone_IsAlreadyTomorrowInUtc()
    {
        QbInputValues.Date("today", Now, Kiritimati).Should().Be("2026-11-05");
        QbInputValues.Date("today", Now).Should().Be("2026-11-05", "no zone is UTC");
        QbInputValues.Date("today", Now, Eastern).Should().Be("2026-11-04");
    }

    [Theory]
    [InlineData("2026-11-15T07:30:00", "2026-11-15T12:30:00Z")]          // wall clock in EST (UTC-5)
    [InlineData("2026-11-15T07:30:00.000", "2026-11-15T12:30:00Z")]
    [InlineData("2026-07-15T07:30:00", "2026-07-15T11:30:00Z")]          // wall clock in EDT (UTC-4)
    [InlineData("2026-11-15T12:30:00Z", "2026-11-15T12:30:00Z")]         // a Z is exact
    [InlineData("2026-11-15T07:30:00-05:00", "2026-11-15T12:30:00Z")]    // so is an offset
    [InlineData("2026-11-15T18:00:00+05:30", "2026-11-15T12:30:00Z")]
    public void DateTime_ZoneLessIsTheAppWallClock_ExplicitZonesAreExact(string input, string expected) =>
        QbInputValues.DateTime(input, Now, Eastern).Should().Be(expected);

    [Fact]
    public void DateTime_ZoneLess_WithoutAZone_IsUtc() =>
        QbInputValues.DateTime("2026-11-15T07:30:00", Now).Should().Be("2026-11-15T07:30:00Z");

    [Fact]
    public void DateTime_ATimeThatDoesNotExistInTheZone_SnapsLikeQuickbase() =>
        // Eastern springs forward on 2027-03-14 at 02:00: 02:30 reads one jump earlier, 01:30 EST = 06:30 UTC.
        QbInputValues.DateTime("2027-03-14T02:30:00", Now, Eastern).Should().Be("2027-03-14T06:30:00Z");

    [Fact]
    public void DateTime_Now_IsTheInstant_Today_IsTheStartOfTheAppZoneDay()
    {
        QbInputValues.DateTime("now", Now, Eastern).Should().Be("2026-11-05T03:30:00Z");
        // The 4th in New York began at 05:00 UTC (EDT ended on 1 Nov, so the offset is UTC-5).
        QbInputValues.DateTime("today", Now, Eastern).Should().Be("2026-11-04T05:00:00Z");
        QbInputValues.DateTime("today", Now).Should().Be("2026-11-05T00:00:00Z");
    }

    private static FilterGroup One(FilterCondition c) => new() { Nodes = { new FilterNode { Condition = c } } };

    [Fact]
    public void Serialize_LastDays_CountBackFromTheAppZoneToday()
    {
        var tree = One(new FilterCondition { FieldId = 8, Operator = "gte", ValueMode = "pastdays", Value = "2" });

        QbQuerySerializer.Serialize(tree, f => f == 8, Eastern, Now).Should().Be("{8.OAF.'11-02-2026'}");
        QbQuerySerializer.Serialize(tree, f => f == 8, null, Now).Should().Be("{8.OAF.'11-03-2026'}");
    }

    [Fact]
    public void Serialize_NextDays_CountForwardFromTheAppZoneToday()
    {
        var tree = One(new FilterCondition { FieldId = 8, Operator = "lte", ValueMode = "futuredays", Value = "3" });

        QbQuerySerializer.Serialize(tree, f => f == 8, Kiritimati, Now).Should().Be("{8.OBF.'11-08-2026'}");
        QbQuerySerializer.Serialize(tree, f => f == 8, Eastern, Now).Should().Be("{8.OBF.'11-07-2026'}");
    }
}
