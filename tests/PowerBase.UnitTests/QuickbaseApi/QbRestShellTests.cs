using FluentAssertions;
using PowerBase.API.QuickbaseApi.Common;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

public class QbRestShellTests
{
    [Fact]
    public void JsonError_TrailingComma_IsPropertyNameMessage() =>
        QbJsonErrors.Describe("'}' is invalid after a value. Expected either ',', '}', or ']'. Path: $ | LineNumber: 0 | BytePositionInLine: 9.")
            .Should().Be("Expected double-quoted property name in JSON at position 9 (line 1 column 10)");

    [Theory]
    [InlineData("/v1/records", true)]
    [InlineData("/V1/tables/x", true)]
    [InlineData("/api/v1/user-tokens", false)]
    [InlineData("/db/main", false)]
    public void OnlyRestPaths(string path, bool rest) => QbRestShellMiddleware.IsRest(path).Should().Be(rest);
}

public class QbJsonTypeErrorTests
{
    [Theory]
    [InlineData("The JSON value could not be converted to System.Nullable`1[System.Int32]. Path: $.options.top | LineNumber: 0 | BytePositionInLine: 40.", "'options.top' must be integer")]
    [InlineData("The JSON value could not be converted to System.Collections.Generic.List`1[System.Text.Json.JsonElement]. Path: $.select | LineNumber: 0 | BytePositionInLine: 30.", "'select' must be array")]
    [InlineData("The JSON value could not be converted to PowerBase.API.QuickbaseApi.V1.Models.QbQueryRequest. Path: $ | LineNumber: 0 | BytePositionInLine: 1.", "must be object")]
    public void TypeError_NamesPathAndType(string message, string expected) => QbJsonErrors.TypeError(message).Should().Be(expected);

    [Fact]
    public void Period_LastDays_IsDaysBeforeToday() =>
        QbWhereParser.Period("15", "last 30 d", false, new System.DateTime(2026, 12, 4)).Should().Be("({15.OAF.'2026-11-04'})AND({15.OBF.'2026-12-03'})");

    [Fact]
    public void Period_Date_IsThatDay_AndXirIncludesBlank() =>
        QbWhereParser.Period("16", "11-05-2026", true, new System.DateTime(2026, 12, 4)).Should().Be("(({16.BF.'2026-11-05'})OR({16.AF.'2026-11-05'}))OR({16.EX.''})");

    [Fact]
    public void Period_WordUnits_AreNotPeriods() => QbWhereParser.Period("15", "last 30 days", false, new System.DateTime(2026, 12, 4)).Should().BeNull();
}

public class QbIdShapeTests
{
    [Theory]
    [InlineData("bwi95mhkb", null)]
    [InlineData("bzzzz", null)]
    [InlineData("2222222222", null)]
    [InlineData("ab2764b5-aaef-f111-bc01-002324be71d7", null)]
    [InlineData("12345", null)]
    [InlineData("zzz", "Invalid request")]
    [InlineData("BWI95MHKB", "Invalid request")]
    [InlineData("blllllllll", "Invalid request")]
    [InlineData("bzzzzzzzzzzzzzzz", "Invalid request")]
    [InlineData("a-b", "Bad Request")]
    [InlineData("", "Bad Request")]
    public void CheckShape_FollowsQuickbase(string raw, string? message) =>
        ((PowerBase.API.QuickbaseApi.Common.QbApiException?)PowerBase.API.QuickbaseApi.Common.QbIdResolver.CheckShape(raw, "tableId", table: true))?.Message.Should().Be(message);
}

public class QbXmlNumberIdTests
{
    [Theory]
    [InlineData("1", true)]
    [InlineData(" 17161 ", true)]
    [InlineData("btyae52qa", false)]
    [InlineData("ab2764b5-aaef-f111-bc01-002324be71d7", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void NumberId_IsDigitsOnly(string? dbid, bool expected) =>
        PowerBase.API.QuickbaseApi.Xml.QbXmlQueryActions.IsNumberId(dbid).Should().Be(expected);
}
