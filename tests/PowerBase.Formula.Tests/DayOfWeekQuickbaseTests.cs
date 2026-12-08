using FluentAssertions;
using Xunit;

namespace PowerBase.Formula.Tests;

/// <summary>Quickbase's DayOfWeek is 0 = Sunday … 6 = Saturday. Imported formulas map it with Case(…, 0,"Sunday", …), so a 1-based
/// result names the wrong day (CFTSS Session Notes › Sessions › Full Date showed "Thursday" for Wednesday 11-11-2026).</summary>
public class DayOfWeekQuickbaseTests
{
    [Theory]
    [InlineData("2026-11-08", 0)] // Sunday
    [InlineData("2026-11-11", 3)] // Wednesday
    [InlineData("2026-11-14", 6)] // Saturday
    public void DayOfWeek_IsZeroForSunday(string date, int expected)
    {
        FormulaEval.Const($"DayOfWeek(ToDate(\"{date}\"))").AsNumber().Should().Be(expected);
    }

    [Fact]
    public void WeekDay_StaysOneForSunday()
    {
        FormulaEval.Const("WeekDay(ToDate(\"2026-11-08\"))").AsNumber().Should().Be(1);
    }

    [Theory]
    [InlineData("2026-11-11", "Wednesday")]
    [InlineData("2026-11-08", "Sunday")]
    [InlineData("2026-11-14", "Saturday")]
    public void FullDateFormula_NamesTheRightDay(string date, string expected)
    {
        var formula = $"""
            var number weekDayNum = DayOfWeek(ToDate("{date}"));
            Case($weekDayNum, 0,"Sunday", 1,"Monday", 2,"Tuesday", 3,"Wednesday", 4,"Thursday", 5,"Friday", 6,"Saturday")
            """;
        FormulaEval.Const(formula).AsText().Should().Be(expected);
    }
}
