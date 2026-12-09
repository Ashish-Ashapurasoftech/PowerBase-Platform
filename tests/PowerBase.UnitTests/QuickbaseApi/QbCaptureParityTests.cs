using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using PowerBase.API.QuickbaseApi.Xml;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

/// <summary>Capture.aspx.cs parity with the live Quickbase realm (2026-12-08).</summary>
public class QbCaptureParityTests
{
    private static QbXmlRequest Parse(string body)
        => QbXmlRequest.Parse("db", null, new QueryCollection(new Dictionary<string, StringValues> { ["act"] = "API_EditRecord" }), body);

    [Fact]
    public void DecodeBase64Lenient_ValidBase64_DecodesNormally()
        => QbXmlRecordActions.DecodeBase64Lenient(" aGVsbG8= ").Should().Equal("hello"u8.ToArray());

    [Fact]
    public void DecodeBase64Lenient_InvalidCharacters_MatchesQuickbaseBytes()
        => Convert.ToBase64String(QbXmlRecordActions.DecodeBase64Lenient("!!notbase64!!")).Should().Be("//notbase67//w==");

    [Fact]
    public void DecodeBase64Lenient_Empty_ReturnsNoBytes()
        => QbXmlRecordActions.DecodeBase64Lenient("").Should().BeEmpty();

    [Fact]
    public void Parse_FieldWithRawHtmlChildren_KeepsMarkupAsText()
        => Parse("<qdbapi><field fid=\"8\"><p>Signed <b>now</b></p></field></qdbapi>").Fields.Single().Value
            .Should().Be("<p>Signed <b>now</b></p>");

    [Fact]
    public void Parse_EscapedHtml_IsUnescapedText()
        => Parse("<qdbapi><field fid=\"8\">&lt;p&gt;A &amp; B&lt;/p&gt;</field></qdbapi>").Fields.Single().Value
            .Should().Be("<p>A & B</p>");

    [Fact]
    public void Parse_RawAmpersand_GivesQuickbaseErrdetailAndUdata()
    {
        var body = "<?xml version='1.0' ?><qdbapi><udata>mydata</udata><field fid=\"7\">A & B</field></qdbapi>";
        var act = () => Parse(body);
        var ex = act.Should().Throw<QbXmlException>().Which;
        ex.Code.Should().Be(QbXmlErrors.XML_PARSE);
        ex.Detail.Should().Be("XML Parsing Error. not well-formed (invalid token) at line 1 column 69 (which is byte 69)");
        ex.Extra.Should().ContainSingle(e => e.Name == "udata" && e.Value == "mydata");
    }
}
