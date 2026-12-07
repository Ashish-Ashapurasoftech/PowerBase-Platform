using FluentAssertions;
using PowerBase.API.QuickbaseApi.Xml;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

/// <summary>API_GetSchema / API_GetRecordInfo helpers, checked against the live realm (2026-12-04).</summary>
public class QbSchemaActionsTests
{
    [Theory]
    [InlineData("PB Parity All Types", "_dbid_pb_parity_all_types")]
    [InlineData("Client Test Option 1", "_dbid_client_test_option_1")]
    [InlineData("LR-Clients", "_dbid_lr_clients")]
    public void ChdbidName_IsLowercaseUnderscored(string name, string expected) => QbXmlQueryActions.ChdbidName(name).Should().Be(expected);

    [Theory]
    [InlineData("text", "Text")]
    [InlineData("numeric", "Numeric")]
    [InlineData("timestamp", "Date / Time")]
    [InlineData("checkbox", "Checkbox")]
    [InlineData("phone", "Phone Number")]
    [InlineData("file", "File Attachment")]
    [InlineData("recordid", "Record ID#")]
    public void TypeName_IsQuickbaseLabel(string type, string expected) => QbXmlQueryActions.TypeName(type).Should().Be(expected);

    [Theory]
    [InlineData(90000, "1.5 mins")]
    [InlineData(60000, "1 min")]
    [InlineData(3600000, "1 hour")]
    public void DurationText_UsesLargestUnit(int ms, string expected) => QbXmlQueryActions.DurationText(ms).Should().Be(expected);

    [Theory]
    [InlineData("1.5", null, true, "150")]
    [InlineData("0.25", null, true, "25")]
    [InlineData("0.2500", 2, true, "25.00")]
    [InlineData("1.5", null, false, "1.5")]
    public void ReturnPercentage_MultipliesBy100(string text, int? dp, bool asPercent, string expected) =>
        QbXmlQueryActions.Percent(text, "percent", dp, asPercent).Should().Be(expected);

    [Theory]
    [InlineData("sortorder-D.sortorder-A", "DA")]
    [InlineData("sortorder-AD", "AD")]
    [InlineData("onlynew.sortorder-D", "D")]
    public void SortOrderOptions_Accumulate(string options, string expected) =>
        QbXmlQueryActions.ParseOptions(options).SortOrder.Should().Be(expected);
}
