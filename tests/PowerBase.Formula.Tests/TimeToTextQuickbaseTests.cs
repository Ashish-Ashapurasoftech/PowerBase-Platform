using FluentAssertions;
using Xunit;

namespace PowerBase.Formula.Tests;

/// <summary>Quickbase shows a time of day as 12-hour text with AM/PM; ToText of a time (and joining it to text) must do the same.</summary>
public class TimeToTextQuickbaseTests
{
    [Theory]
    [InlineData("15:00", "3:00 PM")]
    [InlineData("07:05", "7:05 AM")]
    [InlineData("00:30", "12:30 AM")]
    [InlineData("12:00", "12:00 PM")]
    [InlineData("09:30:15", "9:30:15 AM")]
    public void ToText_OfATime_IsTwelveHour(string time, string expected)
    {
        FormulaEval.Const($"ToText(ToTimeOfDay(\"{time}\"))").AsText().Should().Be(expected);
    }

    [Fact]
    public void JoiningATimeToText_IsTwelveHour()
    {
        FormulaEval.Const("\"Starts \" & ToText(ToTimeOfDay(\"14:15\"))").AsText().Should().Be("Starts 2:15 PM");
    }

    [Fact]
    public void TwelveHourText_ReadsBackAsTheSameTime()
    {
        FormulaEval.Const("ToTimeOfDay(ToText(ToTimeOfDay(\"23:45\"))) = ToTimeOfDay(\"23:45\")").AsBool().Should().BeTrue();
    }
}
