using FluentAssertions;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import.Qbl;

/// <summary>A Quickbase summary report's <c>SummaryVariables</c> and <c>SummaryFormulas</c>: the variables carry Quickbase's own names
/// ("{field} (tot)", which the formulas refer to), and a summarize column that shows a formula becomes a "Formula" value.</summary>
public class QblSummaryFormulaTests
{
    private static QblConversionResult Convert(string yaml) => QblToPblConverter.Convert(QblSerializer.Deserialize(yaml));

    private const string Yaml = """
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
                  $Field_Name:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Name
                  $Field_Hours_Approved:
                    Type: QB::Field::Number
                    Id: 7
                    Properties:
                      Label: Hours Approved
                  $Field_Hours_Billed:
                    Type: QB::Field::Number
                    Id: 8
                    Properties:
                      Label: Hours Billed
                Reports:
                  $Report_Utilization:
                    Type: QB::Report::Summary
                    Id: 8
                    Properties:
                      Name: Utilization
                      GroupingAndCrosstabs:
                        Rows:
                          - Source: !Ref
                              Field: $Field_Name
                            GroupBy: Value
                        Crosstabs: None
                    Columns:
                      SummaryColumn_1:
                        Type: QB::Report::Summary::Column
                        Properties:
                          Source: !Ref
                            Field: $Field_Hours_Billed
                          SummarizeBy: DistinctCount
                          DisplayAs: NormalValue
                      SummaryColumn_2:
                        Type: QB::Report::Summary::Column
                        Properties:
                          Source: !Ref
                            SummaryFormula: SummaryFormula_1
                          DisplayAs: NormalValue
                    SummaryFormulas:
                      SummaryFormula_1:
                        Type: QB::Report::SummaryFormula::NumericPercent
                        Properties:
                          Label: Utilization Percentage
                          Formula: |-
                            [Hours Billed (tot)]/[Hours Approved (tot)]
                          DecimalPlaces: 2
                      SummaryFormula_2:
                        Type: QB::Report::SummaryFormula::Numeric
                        Properties:
                          Label: Empty One
                          Formula:
                    SummaryVariables:
                      SummaryVariable_1:
                        Type: QB::Report::SummaryVariable
                        Properties:
                          Source: !Ref
                            Field: $Field_Hours_Approved
                          SummarizeBy: Total
                      SummaryVariable_2:
                        Type: QB::Report::SummaryVariable
                        Properties:
                          Source: !Ref
                            Field: $Field_Hours_Billed
                          SummarizeBy: Total
        """;

    [Fact]
    public void Convert_SummaryVariables_GetQuickbasesNames_AndFormulasKeepTheirTypeAndText()
    {
        var result = Convert(Yaml);
        var report = result.Document.Tables[0].Reports.Single(r => r.Name == "Utilization");

        report.SummaryVariables.Select(v => (v.Name, v.FieldName, v.Function)).Should().Equal(
            ("Hours Approved (tot)", "Hours Approved", "Sum"),
            ("Hours Billed (tot)", "Hours Billed", "Sum"));

        var formula = report.SummaryFormulas.Should().ContainSingle().Subject; // the empty one is left out, and reported
        formula.Key.Should().Be("SummaryFormula_1");
        formula.Name.Should().Be("Utilization Percentage");
        formula.ResultType.Should().Be("Number");
        formula.DisplayAs.Should().Be("Percent");
        formula.DecimalPlaces.Should().Be(2);
        formula.Expression.Should().Be("[Hours Billed (tot)]/[Hours Approved (tot)]");
        result.Issues.Should().Contain(i => i.Code == "QBL_SUMMARY_FORMULA_EMPTY");
    }

    private const string ReportFormulaSummaryYaml = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Expenses:
                Type: QB::Table
                Properties:
                  Name: Expenses
                Fields:
                  $Field_Month:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Month
                  $Field_Acuity:
                    Type: QB::Field::Text
                    Id: 7
                    Properties:
                      Label: Acuity
                Reports:
                  $Report_Records:
                    Type: QB::Report::Table
                    Id: 1
                    Properties:
                      Name: Records
                      Columns: Default
                  $Report_Total_By_Month:
                    Type: QB::Report::Summary
                    Id: 8
                    Properties:
                      Name: Total By Month
                      DrilldownReport: !Ref
                        Report: $Report_Records
                      GroupingAndCrosstabs:
                        Rows:
                          - Source: !Ref
                              ReportFormula: ReportFormula_2
                            GroupBy: Value
                        Crosstabs: None
                    Columns:
                      SummaryColumn_1:
                        Type: QB::Report::Summary::Column
                        Properties:
                          Source: !Ref
                            ReportFormula: ReportFormula_1
                          SummarizeBy: Total
                          DisplayAs: NormalValue
                    SummaryVariables:
                      SummaryVariable_1:
                        Type: QB::Report::SummaryVariable
                        Properties:
                          Source: !Ref
                            ReportFormula: ReportFormula_1
                          SummarizeBy: Total
                    ReportFormulas:
                      ReportFormula_1:
                        Type: QB::Report::Formula::Numeric
                        Properties:
                          Label: High Acuity
                          Formula: If([Acuity]="High",1,0)
                      ReportFormula_2:
                        Type: QB::Report::Formula::Text
                        Properties:
                          Label: Month Label
                          Formula: "[Month]"
        """;

    [Fact]
    public void Convert_SummaryReport_GroupsSummarizesAndDefinesVariablesOnItsOwnReportFormulas()
    {
        var result = Convert(ReportFormulaSummaryYaml);
        var report = result.Document.Tables[0].Reports.Single(r => r.Name == "Total By Month");

        report.ReportFormulas.Select(f => (f.Name, f.ResultType)).Should().BeEquivalentTo([("Month Label", "Text"), ("High Acuity", "Number")]);
        report.SummaryRows.Should().ContainSingle().Which.FieldName.Should().Be("Month Label");
        report.Aggregations.Select(a => (a.FieldName, a.Function)).Should().Equal(("High Acuity", "Sum"));
        report.SummaryVariables.Select(v => (v.Name, v.FieldName)).Should().Equal(("High Acuity (tot)", "High Acuity"));
    }

    [Fact]
    public void Convert_SummaryReport_CarriesItsDrilldownReport()
    {
        var report = Convert(ReportFormulaSummaryYaml).Document.Tables[0].Reports.Single(r => r.Name == "Total By Month");

        report.DrilldownReportRef.Should().Be("$Table_Expenses::$Report_Records");
    }

    [Fact]
    public void Convert_SummaryColumns_CarryDistinctCount_AndTheFormulaColumn()
    {
        var report = Convert(Yaml).Document.Tables[0].Reports.Single(r => r.Name == "Utilization");

        report.Aggregations.Select(a => (a.FieldName, a.Function, a.SummaryFormulaKey)).Should().Equal(
            ("Hours Billed", "DistinctCount", (string?)null),
            ("", "Formula", "SummaryFormula_1"));
    }
}
