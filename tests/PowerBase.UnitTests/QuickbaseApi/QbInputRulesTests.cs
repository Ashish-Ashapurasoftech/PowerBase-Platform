using FluentAssertions;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.API.QuickbaseApi.Xml;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

/// <summary>Record value input rules measured on the live realm (2026-12-04 per-type matrix).</summary>
public class QbInputRulesTests
{
    [Theory]
    [InlineData("1e3", true)]
    [InlineData("+5", true)]
    [InlineData("5.", true)]
    [InlineData("2.5", true)]
    [InlineData(".5", false)]
    [InlineData("1,234.5", false)]
    [InlineData("$5", false)]
    [InlineData("5%", false)]
    [InlineData("0x10", false)]
    [InlineData("Infinity", false)]
    [InlineData("NaN", false)]
    public void Number_Text_FollowsQuickbase(string text, bool ok) => QbInputRules.NUMBER.IsMatch(text).Should().Be(ok);

    [Theory]
    [InlineData("10:30 PM", "22:30:00")]
    [InlineData("10:30pm", "22:30:00")]
    [InlineData("10 PM", "22:00:00")]
    [InlineData("12:00 AM", "00:00:00")]
    [InlineData("12:15 PM", "12:15:00")]
    [InlineData("10:30", "10:30:00")]
    [InlineData("10:30:15.250", "10:30:15.250")]
    [InlineData("25:00", null)]
    [InlineData("1030", null)]
    [InlineData("abc", null)]
    public void TimeOfDay_Parses(string text, string? expected) => QbInputRules.TimeOfDay(text).Should().Be(expected);

    [Theory]
    [InlineData("1:30", 5400000)]
    [InlineData("1:30:15", 5415000)]
    [InlineData("0:00:30", 30000)]
    [InlineData("-1:30", -5400000)]
    [InlineData("1:30:15.5", 5415500)]
    [InlineData("2 days", 172800000)]
    [InlineData("90", 90)]
    [InlineData("1.5", 1)]
    public void Duration_Text_IsMilliseconds(string text, long ms) => QbInputRules.DurationMs(text).Should().Be(ms);

    [Fact]
    public void Duration_Unreadable_IsNull() => QbInputRules.DurationMs("abc").Should().BeNull();

    [Theory]
    [InlineData("aGk=", new byte[] { 0x68, 0x69 })]
    [InlineData("aGk", new byte[] { 0x68, 0x69 })]
    [InlineData("!!", new byte[] { 0xff })]
    [InlineData("aG k=", new byte[] { 0x68, 0x6f, 0xe4, 0xff })]
    [InlineData("", new byte[0])]
    public void Base64_IsLenient(string data, byte[] expected) => QbInputRules.LenientBase64(data).Should().Equal(expected);

    [Fact]
    public void Text_LineBreaks_AreLf() => QbInputRules.Lines("a\r\nb\rc").Should().Be("a\nb\nc");

    [Theory]
    [InlineData("2026-02-30", "2026-02-28")]
    [InlineData("31-01-2026", "2026-01-31")]
    [InlineData("01-31-2026", "2026-01-31")]
    public void XmlDate_ClampsAndReadsDayFirst(string text, string expected) =>
        QbXmlRecordActions.ParseDate(text)!.Value.ToString("yyyy-MM-dd").Should().Be(expected);
}
