using FluentAssertions;
using PowerBase.Formula;
using PowerBase.Formula.Evaluation;
using PowerBase.Formula.Types;

namespace PowerBase.Formula.Tests;

/// <summary>
/// Timestamp formulas read and build instants in the app's time zone (docs/timezone-per-app-plan.md, Phase 3). The Eastern values are
/// the ones Quickbase gave on 4 Dec 2026 (12:30Z is 07:30 AM EST; the spring-forward 02:30 reads as 01:30 EST = 06:30Z; the fall-back
/// 01:30 takes the first, daylight occurrence = 05:30Z). A UTC app (the default) is unchanged from before.
/// </summary>
public class FormulaTimeZoneTests
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    private static EvaluationOptions In(TimeZoneInfo zone) => new() { TimeZone = zone };
    private static DateTime Utc(int y, int mo, int d, int h, int mi, int s = 0) => new(y, mo, d, h, mi, s, DateTimeKind.Utc);

    private static FormulaValue Run(string expr, TimeZoneInfo zone, DateTime? stamp = null)
    {
        var bed = new Bed().Field("Stamp", FormulaType.DateTime, stamp);
        return bed.Eval(expr, In(zone));
    }

    // ---- reading a timestamp: the part of it is the part in the app zone ----

    [Fact]
    public void HourDayWeekday_OfATimestamp_AreReadInTheAppZone()
    {
        var stamp = Utc(2026, 11, 15, 23, 30);   // Sunday 23:30 UTC = Monday 10:30 in Sydney, Sunday 18:30 in New York

        Run("Hour([Stamp])", Sydney, stamp).AsNumber().Should().Be(10);
        Run("Day([Stamp])", Sydney, stamp).AsNumber().Should().Be(16);
        Run("WeekDay([Stamp])", Sydney, stamp).AsNumber().Should().Be(2);          // Monday
        Run("NameOfDay([Stamp])", Sydney, stamp).AsText().Should().Be("Monday");

        Run("Hour([Stamp])", Eastern, stamp).AsNumber().Should().Be(18);
        Run("Day([Stamp])", Eastern, stamp).AsNumber().Should().Be(15);
        Run("NameOfDay([Stamp])", Eastern, stamp).AsText().Should().Be("Sunday");
    }

    [Fact]
    public void ToDateAndToTimeOfDay_OfATimestamp_AreTheAppZoneDayAndTime()
    {
        var stamp = Utc(2026, 11, 15, 12, 30);

        Run("ToDate([Stamp])", Eastern, stamp).AsDate().Should().Be(new DateOnly(2026, 11, 15));
        Run("ToTimeOfDay([Stamp])", Eastern, stamp).AsTime().Should().Be(new TimeOnly(7, 30));
        Run("ToDate([Stamp])", Sydney, Utc(2026, 11, 15, 23, 30)).AsDate().Should().Be(new DateOnly(2026, 11, 16));
    }

    [Fact]
    public void MonthEnds_AndWeekdays_FollowTheAppZoneDay()
    {
        // 2026-11-30 23:30 UTC is already 1 December in Sydney.
        var stamp = Utc(2026, 11, 30, 23, 30);

        Run("Month([Stamp])", Sydney, stamp).AsNumber().Should().Be(12);
        Run("FirstDayOfMonth([Stamp])", Sydney, stamp).AsDate().Should().Be(new DateOnly(2026, 12, 1));
        Run("Month([Stamp])", Eastern, stamp).AsNumber().Should().Be(11);
        Run("LastDayOfMonth([Stamp])", Eastern, stamp).AsDate().Should().Be(new DateOnly(2026, 11, 30));
        Run("IsWeekday([Stamp])", Sydney, stamp).AsBool().Should().BeTrue();        // Tuesday there
    }

    // ---- building a timestamp: a date and a time in the app zone is one instant ----

    [Theory]
    [InlineData("ToTimestamp(ToDate(\"2026-11-15\"), ToTimeOfDay(\"07:30 AM\"))", "America/New_York", 2026, 11, 15, 12, 30)]   // EST
    [InlineData("ToTimestamp(ToDate(\"2026-07-15\"), ToTimeOfDay(\"07:30 AM\"))", "America/New_York", 2026, 7, 15, 11, 30)]    // EDT
    [InlineData("ToTimestamp(ToDate(\"2027-03-14\"), ToTimeOfDay(\"02:30 AM\"))", "America/New_York", 2027, 3, 14, 6, 30)]     // skipped: reads as 01:30 EST
    [InlineData("ToTimestamp(ToDate(\"2027-11-07\"), ToTimeOfDay(\"01:30 AM\"))", "America/New_York", 2027, 11, 7, 5, 30)]     // ambiguous: first (EDT)
    [InlineData("ToTimestamp(ToDate(\"2026-12-04\"), ToTimeOfDay(\"11:59 PM\"))", "Australia/Sydney", 2026, 12, 4, 12, 59)]    // AEDT, UTC+11
    [InlineData("ToTimestamp(ToDate(\"2026-12-04\"), ToTimeOfDay(\"11:59 PM\"))", "UTC", 2026, 12, 4, 23, 59)]
    public void ToTimestamp_DateAndTime_IsTheInstantInTheAppZone(string expr, string zoneId, int y, int mo, int d, int h, int mi)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);

        FormulaEval.Const(expr, In(zone)).AsDateTime().Should().Be(Utc(y, mo, d, h, mi));
    }

    [Fact]
    public void ToTimestamp_OfADateAlone_IsItsMidnightInTheAppZone()
    {
        FormulaEval.Const("ToTimestamp(ToDate(\"2026-11-15\"))", In(Eastern)).AsDateTime().Should().Be(Utc(2026, 11, 15, 5, 0));
        FormulaEval.Const("ToTimestamp(ToDate(\"2026-11-15\"))", In(TimeZoneInfo.Utc)).AsDateTime().Should().Be(Utc(2026, 11, 15, 0, 0));
    }

    [Fact]
    public void TheDeadlineInTheUsersQuestion_IsOneInstant_ForEveryViewer()
    {
        // "can sign until the next day 11:59 PM": built once in the app's zone; what each viewer sees is that same instant.
        var deadline = FormulaEval.Const("ToTimestamp(ToDate(\"2026-12-05\"), ToTimeOfDay(\"11:59 PM\"))", In(Sydney)).AsDateTime();

        deadline.Should().Be(Utc(2026, 12, 5, 12, 59));
        deadline.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void ToTimestamp_OfText_UsesTheOffsetWhenThereIsOne_AndTheAppZoneWhenNot()
    {
        FormulaEval.Const("ToTimestamp(\"2026-11-15T12:30:00Z\")", In(Sydney)).AsDateTime().Should().Be(Utc(2026, 11, 15, 12, 30));
        FormulaEval.Const("ToTimestamp(\"2026-11-15T18:00:00+05:30\")", In(Sydney)).AsDateTime().Should().Be(Utc(2026, 11, 15, 12, 30));
        FormulaEval.Const("ToTimestamp(\"2026-11-15 07:30:00\")", In(Eastern)).AsDateTime().Should().Be(Utc(2026, 11, 15, 12, 30));
    }

    // ---- text ----

    [Fact]
    public void ToText_OfATimestamp_PrintsTheAppZoneWallClock()
    {
        var stamp = Utc(2026, 11, 15, 12, 30);

        Run("ToText([Stamp])", Eastern, stamp).AsText().Should().Be("2026-11-15 07:30:00");
        Run("ToText([Stamp])", Sydney, stamp).AsText().Should().Be("2026-11-15 23:30:00");
        Run("ToText([Stamp])", TimeZoneInfo.Utc, stamp).AsText().Should().Be("2026-11-15 12:30:00");
        Run("\"At \" & ToText([Stamp])", Eastern, stamp).AsText().Should().Be("At 2026-11-15 07:30:00");
    }

    // ---- unchanged ----

    [Fact]
    public void ADateIsNeverShifted_Whatever_TheAppZone()
    {
        FormulaEval.Const("Day(ToDate(\"2026-11-15\"))", In(Sydney)).AsNumber().Should().Be(15);
        FormulaEval.Const("Day(ToDate(\"2026-11-15\"))", In(Eastern)).AsNumber().Should().Be(15);
        FormulaEval.Const("ToText(ToDate(\"2026-11-15\"))", In(Sydney)).AsText().Should().Be("2026-11-15");
    }

    [Fact]
    public void ADefaultOptions_MeansUtc_AsBefore()
    {
        var stamp = Utc(2026, 11, 15, 23, 30);

        Run("Hour([Stamp])", TimeZoneInfo.Utc, stamp).AsNumber().Should().Be(23);
        Run("Hour([Stamp])", EvaluationOptions.Default.TimeZone, stamp).AsNumber().Should().Be(23);
    }

    [Fact]
    public void ZoneTime_AgreesWithTheSpringForwardAndFallBackRules()
    {
        ZoneTime.ToUtc(new DateTime(2027, 3, 14, 2, 30, 0), Eastern).Should().Be(Utc(2027, 3, 14, 6, 30));
        ZoneTime.ToUtc(new DateTime(2027, 11, 7, 1, 30, 0), Eastern).Should().Be(Utc(2027, 11, 7, 5, 30));
        ZoneTime.ToLocal(Utc(2027, 3, 14, 7, 0), Eastern).Should().Be(new DateTime(2027, 3, 14, 3, 0, 0));
    }
}
