using FluentAssertions;
using PowerBase.Application.Pipelines;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>
/// A date a pipeline step writes: a Date &amp; Time is an instant (text with a Z or an offset is exact, text without one is the app zone's wall
/// clock) and a Date is a calendar day (the app zone's day for an instant). Without a zone the value is stored as written, as before.
/// </summary>
public class PipelineDateValueTimeZoneTests
{
    private static readonly TimeZoneInfo Eastern = AppTimeZone.Resolve("America/New_York")!;

    // The parse the engine does first: Z and offsets converted to UTC, zone-less text taken as written.
    private static DateTime Parsed(string text) => DateTime.Parse(text, System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

    [Fact]
    public void ZoneLessDateTime_IsTheAppZoneWallClock()
    {
        var result = PipelineEngine.DateValue(Parsed("2026-11-15T07:30:00"), "2026-11-15T07:30:00", "DATETIME", Eastern);

        result.Should().Be(new DateTime(2026, 11, 15, 12, 30, 0, DateTimeKind.Utc));
        result.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Theory]
    [InlineData("2026-11-15T12:30:00Z")]
    [InlineData("2026-11-15T07:30:00-05:00")]
    [InlineData("2026-11-15T18:00:00+05:30")]
    public void DateTimeWithAZoneDesignator_IsTheExactInstant(string text)
    {
        var result = PipelineEngine.DateValue(Parsed(text), text, "DATETIME", Eastern);

        result.Should().Be(new DateTime(2026, 11, 15, 12, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void ADateTimeThatDoesNotExistInTheZone_SnapsLikeQuickbase() =>
        // Eastern springs forward on 2027-03-14 at 02:00: 02:30 reads one jump earlier, 01:30 EST = 06:30 UTC.
        PipelineEngine.DateValue(Parsed("2027-03-14T02:30:00"), "2027-03-14T02:30:00", "DATETIME", Eastern)
            .Should().Be(new DateTime(2027, 3, 14, 6, 30, 0, DateTimeKind.Utc));

    [Fact]
    public void ABareUsDate_IsNotMistakenForAnOffset()
    {
        // "11-15-2026" ends in "-2026", which would read as an offset if a time of day were not required in front of it.
        var result = PipelineEngine.DateValue(Parsed("11-15-2026"), "11-15-2026", "DATETIME", Eastern);

        result.Should().Be(new DateTime(2026, 11, 15, 5, 0, 0, DateTimeKind.Utc), "midnight in the app zone");
    }

    [Fact]
    public void ADate_FromAnInstant_IsTheAppZoneDay() =>
        // 03:30 UTC on the 16th is still the 15th in New York.
        PipelineEngine.DateValue(Parsed("2026-11-16T03:30:00Z"), "2026-11-16T03:30:00Z", "DATE", Eastern)
            .Should().Be(new DateTime(2026, 11, 15));

    [Fact]
    public void ADate_WithoutAZoneDesignator_IsAsWritten() =>
        PipelineEngine.DateValue(Parsed("2026-11-16"), "2026-11-16", "DATE", Eastern).Should().Be(new DateTime(2026, 11, 16));

    [Fact]
    public void WithoutAZone_NothingIsConverted()
    {
        PipelineEngine.DateValue(Parsed("2026-11-15T07:30:00"), "2026-11-15T07:30:00", "DATETIME", null)
            .Should().Be(new DateTime(2026, 11, 15, 7, 30, 0));
        PipelineEngine.DateValue(Parsed("2026-11-16T03:30:00Z"), "2026-11-16T03:30:00Z", "DATE", null)
            .Should().Be(new DateTime(2026, 11, 16));
    }
}
