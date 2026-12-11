using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Import.FormulaTranslation;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using PowerBase.Domain.Entities;
using PowerBase.Formula;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>Quickbase keeps a percent as a fraction (0.83 shows 83%), PowerBase as a whole number (83 shows 83%). CFTSS Clients › FSD
/// Utilization (Billed/FSD) would otherwise show 1% instead of 83%.</summary>
public class PercentFormulaImportTests
{
    private static QblConversionResult Convert(string formula, string extraField = "") => QblToPblConverter.Convert(QblSerializer.Deserialize($$"""
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Clients:
                Type: QB::Table
                Properties:
                  Name: Clients
                Fields:
                  $Field_Billed:
                    Type: QB::Field::Numeric
                    Id: 6
                    Properties:
                      Label: Billed
                  $Field_FSD:
                    Type: QB::Field::Numeric
                    Id: 7
                    Properties:
                      Label: FSD
                  $Field_Rate:
                    Type: QB::Field::Percent
                    Id: 8
                    Properties:
                      Label: Rate
        {{extraField}}
                  $Field_Utilization:
                    Type: QB::Field::Percent::Formula
                    Id: 9
                    Properties:
                      Label: Utilization
                      DecimalPlaces: 0
                      Formula: |-
                        {{formula}}
        """));

    private static PblField Utilization(QblConversionResult result) =>
        result.Document.Tables.Single().Fields.Single(f => f.Name == "Utilization");

    [Fact]
    public void Convert_PercentFormula_IsMultipliedBy100AndShownAsPercent()
    {
        var result = Convert("[Billed]/[FSD] // ratio");
        var field = Utilization(result);

        field.FormulaExpression.Should().Be("(\n[Billed]/[FSD] // ratio\n) * 100");
        JsonDocument.Parse(field.Settings!).RootElement.GetProperty("displayAs").GetString().Should().Be("Percent");
        result.Issues.Should().NotContain(i => i.Code == "QBL_PERCENT_FORMULA_NOT_SCALED");
    }

    [Fact]
    public void ScaledPercentFormula_IsAcceptedByTheFormulaTranslator()
    {
        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 6, Name = "Billed", TypeCode = "Number" },
            new() { Id = 2, Fid = 7, Name = "FSD", TypeCode = "Number" },
        };

        var translation = new FormulaTranslator(new FormulaEngine()).Translate("Number", Utilization(Convert("[Billed]/[FSD] // ratio")).FormulaExpression!, fields);

        translation.Status.Should().Be(FormulaTranslationStatus.Clean, string.Join("; ", translation.Diagnostics));
    }

    [Theory]
    [InlineData("[Rate] * 2", "reads another percent field")]
    [InlineData("var number b = [Billed];\nb/[FSD]", "uses var statements")]
    public void Convert_PercentFormulaThatCannotBeScaled_IsLeftAsItWasAndReported(string formula, string reason)
    {
        var result = Convert(formula.Replace("\n", "\n                        "));
        var field = Utilization(result);

        field.FormulaExpression.Should().NotContain("* 100");
        (field.Settings ?? "").Should().NotContain("displayAs");
        result.Issues.Should().ContainSingle(i => i.Code == "QBL_PERCENT_FORMULA_NOT_SCALED" && i.Message.Contains(reason));
    }

    [Fact]
    public void Convert_PercentFormulaWithBracketsInText_IsStillScaled() =>
        Utilization(Convert("If([FSD]=0, 0, [Billed]/[FSD]) // \"[Rate] var x\" is only text")).FormulaExpression.Should().EndWith(") * 100");
}
