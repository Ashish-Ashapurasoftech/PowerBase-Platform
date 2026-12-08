using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Records;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.UnitTests.Records;

/// <summary>
/// How a Date &amp; Time value written by a client becomes the stored UTC instant (decision D3): the app's zone for text without a zone,
/// exact for text with Z or an offset, and untouched for Date, Time and anything that is not ISO text. The Eastern values are the ones
/// Quickbase gave on 4 Dec 2026 (typed 11-15-2026 07:30 AM = 12:30Z).
/// </summary>
public class RecordInstantValuesTests
{
    private static readonly TimeZoneInfo Eastern = AppTimeZone.Resolve("America/New_York")!;
    private static readonly TimeZoneInfo Sydney = AppTimeZone.Resolve("Australia/Sydney")!;

    private static readonly AppField Stamp = new() { Id = 1, Fid = 6, Name = "C_stamp", TypeCode = "DateTime" };
    private static readonly AppField Day = new() { Id = 2, Fid = 7, Name = "C_day", TypeCode = "Date" };
    private static readonly AppField Clock = new() { Id = 3, Fid = 8, Name = "C_clock", TypeCode = "Time" };
    private static readonly AppField Name = new() { Id = 4, Fid = 9, Name = "C_name", TypeCode = "Text" };
    private static readonly IReadOnlyList<AppField> Fields = [Stamp, Day, Clock, Name];

    private static DateTime Utc(int y, int mo, int d, int h, int mi, int s = 0) => new(y, mo, d, h, mi, s, DateTimeKind.Utc);

    private static object? Read(string? text, TimeZoneInfo zone)
    {
        var values = new Dictionary<long, object?> { [6] = text };
        return RecordInstantValues.ToInstants(Fields, values, zone)[6];
    }

    [Theory]
    [InlineData("2026-11-15T07:30:00")]
    [InlineData("2026-11-15T07:30")]
    [InlineData("2026-11-15 07:30:00")]
    public void ZoneLessText_IsTheAppsWallClock(string text) =>
        Read(text, Eastern).Should().Be(Utc(2026, 11, 15, 12, 30));

    [Fact]
    public void ZoneLessText_InAnotherZone_IsThatZonesWallClock() =>
        Read("2026-12-04T23:59:00", Sydney).Should().Be(Utc(2026, 12, 4, 12, 59));

    [Fact]
    public void ZoneLessText_InUtc_IsUnchangedAsAnInstant() =>
        Read("2026-11-15T07:30:00", TimeZoneInfo.Utc).Should().Be(Utc(2026, 11, 15, 7, 30));

    [Theory]
    [InlineData("2026-11-15T12:30:00Z")]
    [InlineData("2026-11-15T12:30:00.000Z")]
    [InlineData("2026-11-15T18:00:00+05:30")]
    [InlineData("2026-11-15T07:30:00-05:00")]
    [InlineData("2026-11-15T07:30:00-0500")]
    public void TextWithZoneOrOffset_IsThatExactInstant_WhateverTheAppZone(string text)
    {
        Read(text, Eastern).Should().Be(Utc(2026, 11, 15, 12, 30));
        Read(text, Sydney).Should().Be(Utc(2026, 11, 15, 12, 30));
    }

    [Fact]
    public void DateOnlyText_IsMidnightInTheAppZone() =>
        Read("2026-07-15", Eastern).Should().Be(Utc(2026, 7, 15, 4, 0));

    [Fact]
    public void ResultIsMarkedUtc_SoItSerialisesWithZ() =>
        ((DateTime)Read("2026-11-15T07:30:00", Eastern)!).Kind.Should().Be(DateTimeKind.Utc);

    [Theory]
    [InlineData("05-04-2026")]       // the app's display format: the validator's business, not an ISO instant
    [InlineData("not a date")]
    [InlineData("")]
    [InlineData("   ")]
    public void TextThatIsNotIso_IsLeftAlone(string text) =>
        Read(text, Eastern).Should().Be(text);

    [Fact]
    public void Null_IsLeftAlone() => Read(null, Eastern).Should().BeNull();

    [Fact]
    public void Dates_Times_AndOtherTypes_AreNeverConverted()
    {
        var values = new Dictionary<long, object?> { [7] = "2026-11-15", [8] = "07:30:00", [9] = "2026-11-15T07:30:00" };
        var result = RecordInstantValues.ToInstants(Fields, values, Eastern);

        result[7].Should().Be("2026-11-15");
        result[8].Should().Be("07:30:00");
        result[9].Should().Be("2026-11-15T07:30:00");
        result.Should().BeSameAs(values, "nothing changed, so nothing is copied");
    }

    [Fact]
    public void DateTimeObjects_AreInstants_AWriterThatBuiltOneMeantIt()
    {
        var local = new DateTime(2026, 11, 15, 12, 30, 0, DateTimeKind.Utc);
        var unspecified = new DateTime(2026, 11, 15, 12, 30, 0, DateTimeKind.Unspecified);   // how it was stored before: as UTC
        var offset = new DateTimeOffset(2026, 11, 15, 18, 0, 0, TimeSpan.FromHours(5.5));

        var values = new Dictionary<long, object?> { [6] = unspecified };
        RecordInstantValues.ToInstants(Fields, values, Sydney)[6].Should().Be(local);
        ((DateTime)RecordInstantValues.ToInstants(Fields, values, Sydney)[6]!).Kind.Should().Be(DateTimeKind.Utc);

        RecordInstantValues.ToInstants(Fields, new Dictionary<long, object?> { [6] = offset }, Sydney)[6].Should().Be(local);

        var alreadyUtc = new Dictionary<long, object?> { [6] = local };
        RecordInstantValues.ToInstants(Fields, alreadyUtc, Sydney).Should().BeSameAs(alreadyUtc);
    }

    [Fact]
    public void JsonStringElements_AreReadLikeText_OtherJsonIsLeftAlone()
    {
        var text = JsonDocument.Parse("\"2026-11-15T07:30:00\"").RootElement.Clone();
        var number = JsonDocument.Parse("42").RootElement.Clone();

        RecordInstantValues.ToInstants(Fields, new Dictionary<long, object?> { [6] = text }, Eastern)[6].Should().Be(Utc(2026, 11, 15, 12, 30));
        RecordInstantValues.ToInstants(Fields, new Dictionary<long, object?> { [6] = number }, Eastern)[6].Should().Be(number);
    }

    [Fact]
    public void TheInputDictionary_IsNeverMutated()
    {
        var values = new Dictionary<long, object?> { [6] = "2026-11-15T07:30:00", [9] = "x" };

        var result = RecordInstantValues.ToInstants(Fields, values, Eastern);

        values[6].Should().Be("2026-11-15T07:30:00");
        result[9].Should().Be("x");
        result.Should().NotBeSameAs(values);
    }

    [Fact]
    public void AnInstantOutsideTheDateTimeRange_IsLeftAlone() =>
        Read("0001-01-01T00:00:00+05:00", Eastern).Should().Be("0001-01-01T00:00:00+05:00");

    [Fact]
    public void ReadSide_MarksOnlyDateAndTimeColumnsAndTheSystemStampsAsUtc()
    {
        var created = new DateTime(2026, 11, 15, 12, 30, 0, DateTimeKind.Unspecified);
        var row = new Dictionary<string, object?>
        {
            ["CreatedOn"] = created,
            ["ModifiedOn"] = null,
            ["f_6"] = created,                                                  // Date & Time field
            ["f_7"] = new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Unspecified),   // Date field: no zone, stays as it is
            ["f_9"] = "text",
        };

        RecordInstantValues.TagRowInstants(row, Fields);

        ((DateTime)row["CreatedOn"]!).Kind.Should().Be(DateTimeKind.Utc);
        ((DateTime)row["f_6"]!).Kind.Should().Be(DateTimeKind.Utc);
        ((DateTime)row["f_6"]!).Should().Be(Utc(2026, 11, 15, 12, 30), "tagging marks the kind and never moves the instant");
        ((DateTime)row["f_7"]!).Kind.Should().Be(DateTimeKind.Unspecified);
        row["ModifiedOn"].Should().BeNull();
        row["f_9"].Should().Be("text");
    }

    [Fact]
    public void ReadSide_TaggedValueSerialisesWithZ_AndADateStaysAPlainDate()
    {
        var row = new Dictionary<string, object?>
        {
            ["f_6"] = new DateTime(2026, 11, 15, 12, 30, 0, DateTimeKind.Unspecified),
            ["f_7"] = new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Unspecified),
        };

        RecordInstantValues.TagRowInstants(row, Fields);
        var json = JsonSerializer.Serialize(row);

        json.Should().Contain("\"f_6\":\"2026-11-15T12:30:00Z\"");
        json.Should().Contain("\"f_7\":\"2026-11-15T00:00:00\"");
    }
}
