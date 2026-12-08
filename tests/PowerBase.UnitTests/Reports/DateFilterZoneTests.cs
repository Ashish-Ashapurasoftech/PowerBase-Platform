using FluentAssertions;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.UnitTests.Reports;

/// <summary>
/// A whole-day condition on a Date &amp; Time field means the day in the APP's zone, so it becomes the instants that bound that day there
/// (23 or 25 hours on a daylight-saving change); a Date field stays a plain calendar date and a UTC app is unchanged. "Today" is the app's
/// today. The Eastern values match what Quickbase showed on 4 Dec 2026 (UTC-5 in winter, UTC-4 in summer).
/// </summary>
public class DateFilterZoneTests
{
    private static readonly TimeZoneInfo Eastern = AppTimeZone.Resolve("America/New_York")!;
    private static readonly TimeZoneInfo Sydney = AppTimeZone.Resolve("Australia/Sydney")!;

    private const long Stamp = 6, Day = 7, Created = 1;

    private static readonly IReadOnlyDictionary<long, AppField> Fields = new Dictionary<long, AppField>
    {
        [Stamp] = new() { Fid = 6, TypeCode = "DateTime" },
        [Day] = new() { Fid = 7, TypeCode = "Date" },
        [Created] = new() { Fid = 1, TypeCode = "DateTime", IsSystem = true, PhysicalColumnName = "CreatedOn" },
    };

    private static FilterGroup Tree(long field, string op, string? value, string? valueMode = null) => new()
    {
        Logic = "and",
        Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = field, Operator = op, Value = value, ValueMode = valueMode } }],
    };

    private static List<(string Op, string? Value)> Leaves(FilterGroup? g) =>
        g!.Nodes.SelectMany(n => n.Condition is { } c ? [(c.Operator, c.Value)] : Leaves(n.Group)).ToList();

    private static string InnerLogic(FilterGroup g) => g.Nodes.Single().Group!.Logic;

    private static FilterGroup? Run(FilterGroup tree, TimeZoneInfo? zone) => DateFilterZone.ToInstants(tree, Fields, zone);

    private static string Instant(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    [Fact]
    public void Eq_OnADateTime_IsTheTwentyFourHoursOfThatDayInTheAppZone()
    {
        var result = Run(Tree(Stamp, "eq", "2026-11-15"), Eastern);

        Leaves(result).Should().Equal(("gte", "2026-11-15T05:00:00Z"), ("lt", "2026-11-16T05:00:00Z"));
        InnerLogic(result!).Should().Be("and");
    }

    [Theory]
    [InlineData("gt", "gte", "2026-11-16T05:00:00Z")]
    [InlineData("gte", "gte", "2026-11-15T05:00:00Z")]
    [InlineData("lt", "lt", "2026-11-15T05:00:00Z")]
    [InlineData("lte", "lt", "2026-11-16T05:00:00Z")]
    public void EachOrderingOperator_BecomesOneBoundOfTheDay(string op, string expectedOp, string expectedInstant) =>
        Leaves(Run(Tree(Stamp, op, "2026-11-15"), Eastern)).Should().Equal((expectedOp, expectedInstant));

    [Fact]
    public void Ne_IsEitherSideOfTheDay_JoinedByOr()
    {
        var result = Run(Tree(Stamp, "ne", "2026-11-15"), Eastern);

        Leaves(result).Should().Equal(("lt", "2026-11-15T05:00:00Z"), ("gte", "2026-11-16T05:00:00Z"));
        InnerLogic(result!).Should().Be("or");
    }

    [Fact]
    public void ADateOperator_IsTreatedLikeItsPlainForm() =>
        Leaves(Run(Tree(Stamp, "date_eq", "2026-11-15"), Eastern)).Should().Equal(("gte", "2026-11-15T05:00:00Z"), ("lt", "2026-11-16T05:00:00Z"));

    [Fact]
    public void ADayThatLosesAnHour_IsTwentyThreeHoursLong() =>
        // Eastern springs forward on 2027-03-14 at 02:00: the day starts at UTC-5 and ends at UTC-4.
        Leaves(Run(Tree(Stamp, "eq", "2027-03-14"), Eastern)).Should().Equal(("gte", "2027-03-14T05:00:00Z"), ("lt", "2027-03-15T04:00:00Z"));

    [Fact]
    public void ADayThatGainsAnHour_IsTwentyFiveHoursLong() =>
        // Eastern falls back on 2027-11-07 at 02:00: the day starts at UTC-4 and ends at UTC-5.
        Leaves(Run(Tree(Stamp, "eq", "2027-11-07"), Eastern)).Should().Equal(("gte", "2027-11-07T04:00:00Z"), ("lt", "2027-11-08T05:00:00Z"));

    [Fact]
    public void ASouthernZone_StartsTheDayBeforeUtcDoes() =>
        Leaves(Run(Tree(Stamp, "eq", "2026-12-04"), Sydney)).Should().Equal(("gte", "2026-12-03T13:00:00Z"), ("lt", "2026-12-04T13:00:00Z"));

    [Fact]
    public void DateCreated_IsAnInstantToo() =>
        Leaves(Run(Tree(Created, "gte", "2026-11-15"), Eastern)).Should().Equal(("gte", "2026-11-15T05:00:00Z"));

    // ---- a date WITH a time and no zone: the wall clock in the app's zone ----

    [Theory]
    [InlineData("eq", "2026-12-09T23:30:00", "2026-12-10T04:30:00Z")]    // Eastern winter: UTC-5, so late evening is the next UTC day
    [InlineData("eq", "2026-12-09T23:30", "2026-12-10T04:30:00Z")]       // seconds optional
    [InlineData("gte", "2026-12-09 23:30:00", "2026-12-10T04:30:00Z")]   // a space instead of the T
    [InlineData("lt", "2026-07-01T09:00:00", "2026-07-01T13:00:00Z")]    // Eastern summer: UTC-4
    [InlineData("ne", "2026-12-09T19:00:00", "2026-12-10T00:00:00Z")]
    public void ADateTimeWithoutAZone_IsTheWallClockInTheAppZone(string op, string value, string expectedInstant) =>
        Leaves(Run(Tree(Stamp, op, value), Eastern)).Should().Equal((op, expectedInstant));

    [Fact]
    public void ADateTimeWithoutAZone_InASouthernZone_IsTheDayBefore() =>
        Leaves(Run(Tree(Stamp, "eq", "2026-12-04T08:00:00"), Sydney)).Should().Equal(("eq", "2026-12-03T21:00:00Z"));

    [Fact]
    public void ADateTimeWithoutAZone_OnDateCreated_IsConvertedToo() =>
        Leaves(Run(Tree(Created, "gt", "2026-12-09T23:30:00"), Eastern)).Should().Equal(("gt", "2026-12-10T04:30:00Z"));

    [Fact]
    public void ADateTimeWithoutAZone_OnADateField_IsNeverConverted() =>
        Leaves(Run(Tree(Day, "eq", "2026-12-09T23:30:00"), Eastern)).Should().Equal(("eq", "2026-12-09T23:30:00"));

    [Fact]
    public void ADateTimeWithoutAZone_InAUtcApp_IsLeftAsItIs()
    {
        var tree = Tree(Stamp, "eq", "2026-12-09T23:30:00");

        DateFilterZone.ToInstants(tree, Fields, TimeZoneInfo.Utc).Should().BeSameAs(tree);
    }

    [Theory]
    [InlineData("2026-12-09T23:30:00Z")]
    [InlineData("2026-12-09T23:30:00+05:30")]
    public void ADateTimeWithAZoneOrOffset_IsAlreadyAnInstant_AndIsLeftAlone(string value) =>
        Leaves(Run(Tree(Stamp, "eq", value), Eastern)).Should().Equal(("eq", value));

    [Fact]
    public void ADateTimeWithoutAZone_UnderADateOperator_IsLeftAlone() =>
        Leaves(Run(Tree(Stamp, "date_eq", "2026-12-09T23:30:00"), Eastern)).Should().Equal(("date_eq", "2026-12-09T23:30:00"));

    [Fact]
    public void ADateField_IsNeverConverted()
    {
        Leaves(Run(Tree(Day, "eq", "2026-11-15"), Eastern)).Should().Equal(("eq", "2026-11-15"));
    }

    [Fact]
    public void AUtcApp_ReturnsTheSameTree()
    {
        var tree = Tree(Stamp, "eq", "2026-11-15");

        DateFilterZone.ToInstants(tree, Fields, TimeZoneInfo.Utc).Should().BeSameAs(tree);
        DateFilterZone.ToInstants(tree, Fields, null).Should().BeSameAs(tree);
        DateFilterZone.ToInstants(tree, null, Eastern).Should().BeSameAs(tree);
    }

    [Theory]
    [InlineData("eq", "2026-11-15T12:30:00Z")]   // already an instant
    [InlineData("eq", "11-15-2026")]             // not the ISO day
    [InlineData("contains", "2026-11-15")]       // not a comparison
    [InlineData("isEmpty", "")]
    public void OtherConditions_AreLeftAlone(string op, string value) =>
        Leaves(Run(Tree(Stamp, op, value), Eastern)).Should().Equal((op, value));

    [Fact]
    public void NestedGroups_AreRewritten_AndTheOtherNodesKept()
    {
        var tree = new FilterGroup
        {
            Logic = "or",
            Nodes =
            [
                new FilterNode { Condition = new FilterCondition { FieldId = Day, Operator = "eq", Value = "2026-11-15" } },
                new FilterNode { Group = Tree(Stamp, "lte", "2026-11-15") },
            ],
        };

        var result = Run(tree, Eastern)!;

        result.Logic.Should().Be("or");
        Leaves(result).Should().Equal(("eq", "2026-11-15"), ("lt", "2026-11-16T05:00:00Z"));
    }

    // ---- "today" ----

    [Fact]
    public void Today_IsTheAppZoneDate_NotTheUtcDate()
    {
        var kiritimati = AppTimeZone.Resolve("Pacific/Kiritimati")!;   // UTC+14
        var pago = AppTimeZone.Resolve("Pacific/Pago_Pago")!;          // UTC-11

        var a = Leaves(RunReportQueryHandler.ResolveDateValueModeConditions(Tree(Day, "eq", null, "today"), kiritimati, Fields)).Single().Value;
        var b = Leaves(RunReportQueryHandler.ResolveDateValueModeConditions(Tree(Day, "eq", null, "today"), pago, Fields)).Single().Value;

        a.Should().Be(AppTimeZone.LocalToday(kiritimati).ToString("yyyy-MM-dd"));
        b.Should().Be(AppTimeZone.LocalToday(pago).ToString("yyyy-MM-dd"));
        a.Should().NotBe(b, "25 hours apart, the two zones are never on the same calendar day");
    }

    [Fact]
    public void TodayOnADateTime_IsTheInstantsOfTodayInTheAppZone()
    {
        var leaves = Leaves(RunReportQueryHandler.ResolveDateValueModeConditions(Tree(Stamp, "eq", null, "today"), Eastern, Fields));

        var today = AppTimeZone.LocalToday(Eastern);
        leaves.Should().Equal(
            ("gte", Instant(AppTimeZone.StartOfDayUtc(today, Eastern))),
            ("lt", Instant(AppTimeZone.StartOfDayUtc(today.AddDays(1), Eastern))));
    }

    [Fact]
    public void WithoutAZone_ResolvingIsAsItWasBefore_TheUtcToday() =>
        Leaves(RunReportQueryHandler.ResolveDateValueModeConditions(Tree(Stamp, "eq", null, "today"))).Single().Value
            .Should().Be(DateTime.UtcNow.Date.ToString("yyyy-MM-dd"));
}
