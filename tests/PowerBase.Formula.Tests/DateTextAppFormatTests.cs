using FluentAssertions;
using PowerBase.Formula.Evaluation;
using PowerBase.Formula.Types;
using Xunit;

namespace PowerBase.Formula.Tests;

/// <summary>Quickbase writes a date as text in the app's date format (CFTSS Session Notes > Sessions > Session Label
/// ends "-11-11-2026", not "-2026-11-11"). The host passes the format; without one, dates stay yyyy-MM-dd.</summary>
public class DateTextAppFormatTests
{
    private static readonly EvaluationOptions MonthFirst = new() { DateFormat = "MM'-'dd'-'yyyy" };
    private static readonly EvaluationOptions DayFirstSlash = new() { DateFormat = "dd'/'MM'/'yyyy" };

    [Fact]
    public void ToText_OfADate_UsesTheAppFormat()
    {
        FormulaEval.Const("ToText(ToDate(\"2026-11-11\"))", MonthFirst).AsText().Should().Be("11-11-2026");
        FormulaEval.Const("ToText(ToDate(\"2026-11-12\"))", DayFirstSlash).AsText().Should().Be("12/11/2026");
    }

    [Fact]
    public void ToText_OfADate_WithoutAnAppFormat_StaysYearFirst()
    {
        FormulaEval.Const("ToText(ToDate(\"2026-11-11\"))").AsText().Should().Be("2026-11-11");
    }

    [Fact]
    public void Concat_WithADate_UsesTheAppFormat()
    {
        FormulaEval.Const("\"Day \" & ToDate(\"2026-11-11\")", MonthFirst).AsText().Should().Be("Day 11-11-2026");
    }

    [Fact]
    public void ToText_OfADateTime_UsesTheAppFormatAndAmPm()
    {
        FormulaEval.Const("ToText(ToTimestamp(ToDate(\"2026-11-12\"), ToTimeOfDay(\"20:17\")))", MonthFirst)
            .AsText().Should().Be("11-12-2026 8:17 PM");
    }

    [Fact]
    public void DateText_ReadsBackAsTheSameDate()
    {
        FormulaEval.Const("ToDate(ToText(ToDate(\"2026-11-12\"))) = ToDate(\"2026-11-12\")", DayFirstSlash).AsBool().Should().BeTrue();
        FormulaEval.Const("ToDate(\"12/11/2026\") = ToDate(\"2026-11-12\")", DayFirstSlash).AsBool().Should().BeTrue();
        FormulaEval.Const("ToTimestamp(\"11-12-2026 8:17 PM\") = ToTimestamp(ToDate(\"2026-11-12\"), ToTimeOfDay(\"20:17\"))", MonthFirst)
            .AsBool().Should().BeTrue();
    }

    [Fact]
    public void FullDateFormula_AsImported_ShowsTheWeekdayAndAppDate()
    {
        var text = new Bed()
            .Field("Start Date", FormulaType.Date, new DateOnly(2026, 11, 11))
            .Eval("""
                var number d = DayOfWeek([Start Date]);
                var text weekDayText = Case($d, 0,"Sunday", 1,"Monday", 2,"Tuesday", 3,"Wednesday", 4,"Thursday", 5,"Friday", 6,"Saturday");
                $weekDayText & " " & ToText([Start Date])
                """, MonthFirst)
            .AsText();

        text.Should().Be("Wednesday 11-11-2026");
    }
}
