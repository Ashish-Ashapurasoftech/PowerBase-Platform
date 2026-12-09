using FluentAssertions;
using PowerBase.Formula.Types;
using Xunit;

namespace PowerBase.Formula.Tests;

/// <summary>Quickbase's '&amp;' turns numbers, dates and times into text by itself, so imported formulas need no ToText
/// (CFTSS Session Notes > Sessions > Session Label: [Record ID#] &amp; "TS-" &amp; [Client - Name] &amp; "-" &amp; [Start Date]).</summary>
public class ConcatQuickbaseTests
{
    [Theory]
    [InlineData("\"#\" & 1140044", "#1140044")]
    [InlineData("1.5 & \" hours\"", "1.5 hours")]
    [InlineData("1 & 2", "12")]
    [InlineData("\"Start: \" & ToTimeOfDay(\"15:00\")", "Start: 3:00 PM")]
    public void Concat_TurnsNumbersAndTimesIntoText(string formula, string expected)
    {
        FormulaEval.Const(formula).AsText().Should().Be(expected);
    }

    [Fact]
    public void Concat_JoinsADate_AsToTextWould()
    {
        FormulaEval.Const("\"Day \" & ToDate(\"2026-11-11\")").AsText()
            .Should().Be("Day " + FormulaEval.Const("ToText(ToDate(\"2026-11-11\"))").AsText());
    }

    [Fact]
    public void SessionLabel_AsWrittenInQuickbase_Compiles()
    {
        var text = new Bed()
            .Field("Record ID#", FormulaType.Number, 1140044m)
            .Field("Client - Name", FormulaType.Text, "RIETVELD, TONNI")
            .Field("DSS - Name", FormulaType.Text, "Sheela Devillers")
            .Field("Start Date", FormulaType.Date, new DateOnly(2026, 11, 11))
            .Eval("[Record ID#] & \"TS-\" & [Client - Name] & \"-\" & [DSS - Name] & \"-\" & [Start Date]")
            .AsText();

        text.Should().StartWith("1140044TS-RIETVELD, TONNI-Sheela Devillers-");
    }

    [Fact]
    public void Concat_WithAnEmptyNumber_AddsNothing()
    {
        new Bed().Field("Qty", FormulaType.Number).Eval("\"Qty:\" & [Qty]").AsText().Should().Be("Qty:");
    }
}
