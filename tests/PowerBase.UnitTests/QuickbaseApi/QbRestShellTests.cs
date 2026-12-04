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
