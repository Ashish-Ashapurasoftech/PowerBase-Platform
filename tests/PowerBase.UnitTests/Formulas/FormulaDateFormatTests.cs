using FluentAssertions;
using PowerBase.Application.Formulas;
using Xunit;

namespace PowerBase.UnitTests.Formulas;

public class FormulaDateFormatTests
{
    [Theory]
    [InlineData(null, "MM'-'dd'-'yyyy")]
    [InlineData("", "MM'-'dd'-'yyyy")]
    [InlineData("{\"date\":{\"formatString\":\"MM-DD-YYYY\"}}", "MM'-'dd'-'yyyy")]
    [InlineData("{\"date\":{\"formatString\":\"DD-MM-YYYY\",\"separator\":\"/\"}}", "dd'/'MM'/'yyyy")]
    [InlineData("{\"date\":{\"formatString\":\"YYYY-MM-DD\"}}", "yyyy'-'MM'-'dd")]
    [InlineData("{\"date\":{\"formatString\":\"MM-DD-YY\"}}", "MM'-'dd'-'yy")]
    [InlineData("{\"date\":{\"formatString\":\"nonsense\"}}", "MM'-'dd'-'yyyy")]
    [InlineData("not json", "MM'-'dd'-'yyyy")]
    public void ForApp_MapsTheAppDateSetting(string? formatting, string expected)
    {
        FormulaDateFormat.ForApp(formatting).Should().Be(expected);
    }
}
