using System.Xml.Linq;
using FluentAssertions;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.API.QuickbaseApi.V1.Services;
using PowerBase.API.QuickbaseApi.Xml;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

/// <summary>GET parity fixes measured on the live realm 2026-12-04 (ysl "Test" app, GET calls only).</summary>
public class QbGetParity1204Tests
{
    [Theory]
    [InlineData(0L, "0 KB")]
    [InlineData(200L, "1 KB")]
    [InlineData(8192L, "8 KB")]
    [InlineData(500L * 1024 * 1024, "500 MB")]
    [InlineData(500L * 1024 * 1024 - 1024, "500 MB")]
    public void TableSize_IsWrittenLikeQuickbase(long bytes, string expected) =>
        QbSchemaService.Size(bytes).Should().Be(expected);

    [Fact]
    public void DefaultSort_WithoutReportSort_IsRecordIdAscending()
    {
        QbSchemaService.DEFAULT_SORT.FieldId.Should().Be(3);
        QbSchemaService.DEFAULT_SORT.Order.Should().Be("ASC");
    }

    [Fact]
    public void TextKeyReference_HasTextProperties_NoNumberProperties()
    {
        // live realm "Related dept": text, foreignKey, masterTable*, maxLength/numLines, no blankIsZero/commaStart/...
        var f = new AppField { TypeCode = "Reference", Fid = 8 };
        var t = new QbFieldType("text", "", "text");
        var p = QbFieldShape.Properties(f, t, new QbFieldContext(MasterTableId: "bwi79acx6", MasterTableTag: "_DBID_DEPT", MasterKeyFid: 6));
        p["foreignKey"].Should().Be(true);
        p["masterTableId"].Should().Be("bwi79acx6");
        p["masterTableKeyFid"].Should().Be(6);
        p["numLines"].Should().Be(1);
        p.Should().ContainKey("maxLength").And.ContainKey("appendOnly").And.ContainKey("allowHTML");
        p.Should().NotContainKey("blankIsZero").And.NotContainKey("commaStart").And.NotContainKey("numberFormat")
            .And.NotContainKey("decimalPlaces").And.NotContainKey("doesTotal").And.NotContainKey("doesAverage");
    }

    [Fact]
    public void NumericKeyReference_KeepsNumberProperties()
    {
        var f = new AppField { TypeCode = "Reference", Fid = 8 };
        var p = QbFieldShape.Properties(f, QbFieldPropertiesBuilder.TypeOf(f), new QbFieldContext(MasterTableId: "x", MasterTableTag: "_DBID_X", MasterKeyFid: 3));
        p["blankIsZero"].Should().Be(true);
        p["numberFormat"].Should().Be(0);
        p.Should().NotContainKey("maxLength");
    }

    [Fact]
    public void RichTextLookup_OneLine_NoWidth()
    {
        var f = new AppField { TypeCode = "Lookup", Fid = 10, Settings = "{\"resultTypeCode\":\"RichText\",\"sourceFid\":7,\"referenceFid\":8}" };
        var p = QbFieldShape.Properties(f, new QbFieldType("rich-text", "lookup", "text"));
        p["numLines"].Should().Be(1);
        p.Should().NotContainKey("width");
    }

    [Fact]
    public void RichTextFormula_KeepsSixLines_AndWidth60()
    {
        var f = new AppField { TypeCode = "Formula_RichText", Fid = 18, Settings = "{\"expression\":\"\\\"\\\"\"}" };
        var p = QbFieldShape.Properties(f, new QbFieldType("rich-text", "formula", "text"));
        p["numLines"].Should().Be(6);
        p["width"].Should().Be(60);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("{\"SortAsGiven\":false}", false)]
    public void SortAsGiven_DefaultsTrue_FieldSettingWins(string? settings, bool expected)
    {
        var f = new AppField { TypeCode = "Text", Fid = 6, Settings = settings };
        QbFieldShape.Properties(f, QbFieldPropertiesBuilder.TypeOf(f))["sortAsGiven"].Should().Be(expected);
    }

    [Fact]
    public void XmlEscape_WritesApostropheAsNumericEntity() =>
        QbXmlQueryActions.Esc("class = 'OpenAsPopup'").Should().Be("class = &#039;OpenAsPopup&#039;");

    [Fact]
    public void GenericXml_WritesApostropheAsNumericEntity()
    {
        var xml = new QbXmlResponse("API_DoQueryCount").Add("note", "it's").ToXml(null);
        xml.Should().Contain("<note>it&#039;s</note>");
    }

    [Fact]
    public void GetFieldProperties_FormulaLineBreaks_AreBrLf()
    {
        var field = new XElement("field", new XAttribute("id", "7"),
            new XElement("label", "F"), new XElement("formula", "var text a = 'x';\r\n\r\n$a"));
        var xml = new QbXmlResponse("API_GetFieldProperties").Add(field).ToXml(null);
        xml.Should().Contain("<formula>var text a = &#039;x&#039;;<BR/>\n<BR/>\n$a</formula>\n");
    }

    [Fact]
    public void TimeZoneLabel_IsQuickbaseStyle()
    {
        QbTimeZone.QbLabel("{\"date\":{\"timeZone\":\"America/New_York\"}}").Should().Be("(UTC-05:00) Eastern Time (US & Canada)");
        QbTimeZone.QbLabel("{\"date\":{\"timeZone\":\"(UTC-06:00) Central Time (US & Canada)\"}}").Should().Be("(UTC-06:00) Central Time (US & Canada)");
    }
}
