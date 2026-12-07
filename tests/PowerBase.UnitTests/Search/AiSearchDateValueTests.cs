using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Search;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Search;

/// <summary>
/// A report row answered from the search index must carry the same JSON a row read from SQL does: a Date is a zone-less calendar day
/// ("2026-12-07T00:00:00", no Z, or the UI reads it as an instant and shows the previous day west of UTC); a Date &amp; Time is an
/// instant ("...Z").
/// </summary>
public class AiSearchDateValueTests
{
    private static readonly AppField AnyField = new() { Id = 7, Fid = 7, Name = "When" };

    private static string Json(object? value) => JsonSerializer.Serialize(value);

    [Theory]
    [InlineData("Date")]
    [InlineData("Formula_Date")]
    public void ADate_IsAZoneLessDay_WhetherTheIndexHoldsAnInstantOrText(string typeCode)
    {
        var fromOffset = AiSearchRecordHydrator.ConvertSlotValue(AnyField, typeCode, new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero));
        var fromText = AiSearchRecordHydrator.ConvertSlotValue(AnyField, typeCode, "2026-12-07T00:00:00Z");

        Json(fromOffset).Should().Be("\"2026-12-07T00:00:00\"");
        Json(fromText).Should().Be("\"2026-12-07T00:00:00\"");
        ((DateTime)fromOffset!).Kind.Should().Be(DateTimeKind.Unspecified);
    }

    [Fact]
    public void ADate_DropsAnyTimeOfDay()
    {
        var value = AiSearchRecordHydrator.ConvertSlotValue(AnyField, "Date", new DateTimeOffset(2026, 12, 7, 13, 45, 0, TimeSpan.Zero));

        Json(value).Should().Be("\"2026-12-07T00:00:00\"");
    }

    [Theory]
    [InlineData("DateTime")]
    [InlineData("Formula_DateTime")]
    public void ADateAndTime_StaysAnInstant(string typeCode)
    {
        var value = AiSearchRecordHydrator.ConvertSlotValue(AnyField, typeCode, new DateTimeOffset(2026, 12, 10, 4, 30, 0, TimeSpan.Zero));

        Json(value).Should().Be("\"2026-12-10T04:30:00Z\"");
    }
}
