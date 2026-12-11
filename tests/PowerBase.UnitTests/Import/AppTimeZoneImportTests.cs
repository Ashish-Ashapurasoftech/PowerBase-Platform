using FluentAssertions;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>CFTSS mismatch report, App configuration: Quickbase "Eastern" was imported as UTC. The export writes the key as
/// "Timezone" and the zone as a short name; both were missed.</summary>
public class AppTimeZoneImportTests
{
    private static QblConversionResult Convert(string timeZoneLine) => QblToPblConverter.Convert(QblSerializer.Deserialize($"""
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
              {timeZoneLine}
            Tables:
              $Table_Things:
                Type: QB::Table
                Properties:
                  Name: Things
        """));

    [Theory]
    [InlineData("Timezone: Eastern", "America/New_York")]
    [InlineData("TimeZone: Central", "America/Chicago")]
    [InlineData("Timezone: (UTC-05:00) Eastern Time (US & Canada)", "America/New_York")]
    public void Convert_AppTimeZone_IsImportedAsItsIanaZone(string line, string expected)
    {
        var result = Convert(line);

        result.Document.App.Formatting!.TimeZone.Should().Be(expected);
        result.Issues.Should().NotContain(i => i.Code == "QBL_APP_TIME_ZONE_UNSUPPORTED");
    }

    [Fact]
    public void Convert_UnknownAppTimeZone_IsReportedNotSilentlyUtc()
    {
        var result = Convert("Timezone: Nowhere");

        result.Document.App.Formatting!.TimeZone.Should().BeNull();
        result.Issues.Should().ContainSingle(i => i.Code == "QBL_APP_TIME_ZONE_UNSUPPORTED" && i.Message.Contains("'Nowhere'"));
    }

    [Fact]
    public void Convert_NoAppTimeZone_RaisesNoWarning() =>
        Convert("CurrencySymbol: $").Issues.Should().NotContain(i => i.Code == "QBL_APP_TIME_ZONE_UNSUPPORTED");
}
