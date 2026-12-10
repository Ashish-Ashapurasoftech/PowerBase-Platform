using FluentAssertions;
using PowerBase.Application.Pipelines;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>A number, checkbox or date read into a text field: a number and a checkbox as Quickbase writes them there (live run, Test
/// app, 2026-12-10: num=7.0 / 6.25, flag=True / False), a date in the app's own date format (user decision 2026-12-10).</summary>
public class PipelineTokenTextRenderingTests
{
    [Theory]
    [InlineData("Number", "Number")]
    [InlineData("Currency", "Number")]
    [InlineData("Percent", "Number")]
    [InlineData("Rating", "Number")]
    [InlineData("Formula_Number", "Number")]
    [InlineData("Boolean", "Boolean")]
    [InlineData("Formula_Bool", "Boolean")]
    [InlineData("Date", "Date")]
    [InlineData("Formula_Date", "Date")]
    [InlineData("DateTime", "DateTime")]
    [InlineData("Formula_DateTime", "DateTime")]
    [InlineData("Time", "Time")]
    [InlineData("Duration", "Duration")]
    [InlineData("Formula_Duration", "Duration")]
    [InlineData("Text", null)]
    [InlineData("User", null)]
    public void QuickbaseTextKind_ByFieldType(string typeCode, string? kind)
        => PipelineEngine.QuickbaseTextKind(typeCode).Should().Be(kind);

    [Theory]
    [InlineData("7", "7.0")]
    [InlineData("7.0000", "7.0")]
    [InlineData("6.25", "6.25")]
    [InlineData("-3", "-3.0")]
    [InlineData("0", "0.0")]
    [InlineData("44.5000", "44.5")]
    [InlineData("", "")]
    public void Number_ReadsAsAFloat(string value, string expected)
        => PipelineEngine.QuickbaseText("Number", value, null).Should().Be(expected);

    [Theory]
    [InlineData("true", "True")]
    [InlineData("True", "True")]
    [InlineData("1", "True")]
    [InlineData("false", "False")]
    [InlineData("", "False")]
    [InlineData(null, "False")]
    public void Checkbox_ReadsTrueOrFalse_UnsetIsFalse(string? value, string expected)
        => PipelineEngine.QuickbaseText("Boolean", value, null).Should().Be(expected);

    [Theory]
    [InlineData("10:30:00", "10:30 AM")]
    [InlineData("15:05:00", "3:05 PM")]
    [InlineData("00:00:00", "12:00 AM")]
    [InlineData("", "")]
    public void TimeOfDay_ReadsAsQuickbaseWritesIt(string value, string expected)
        => PipelineEngine.QuickbaseText("Time", value, null).Should().Be(expected);

    [Theory]
    [InlineData("2160", "129600000")]   // 1.5 days (Quickbase: dur=129600000)
    [InlineData("90", "5400000")]
    [InlineData("0.5", "30000")]
    [InlineData("", "")]
    public void Duration_ReadsInMilliseconds(string minutes, string expected)
        => PipelineEngine.QuickbaseText("Duration", minutes, null).Should().Be(expected);

    [Fact]
    public void Date_ReadsInTheAppsDateFormat()
    {
        var app = new App { Formatting = "{\"date\":{\"formatString\":\"DD-MM-YYYY\",\"separator\":\"/\"}}" };
        PipelineEngine.QuickbaseText("Date", "2026-12-10", app).Should().Be("10/12/2026");
        PipelineEngine.QuickbaseText("Date", "2026-12-10", null).Should().Be("12-10-2026");   // the default MM-DD-YYYY
        PipelineEngine.QuickbaseText("Date", "", app).Should().Be("");
    }

    [Fact]
    public void DateTime_ReadsInTheAppsDateFormat_AtTheAppZonesWallClock()
    {
        var app = new App { Formatting = "{\"date\":{\"formatString\":\"YYYY-MM-DD\"}}", TimeZoneId = "Asia/Kolkata" };
        PipelineEngine.QuickbaseText("DateTime", "2026-12-10T08:20:04.5713366Z", app).Should().Be("2026-12-10 1:50 PM");
        PipelineEngine.QuickbaseText("DateTime", "2026-12-10T08:20:04Z", null).Should().Be("12-10-2026 8:20 AM");
    }
}
