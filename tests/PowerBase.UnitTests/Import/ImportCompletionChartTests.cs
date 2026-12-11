using FluentAssertions;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>Chart reports (Pie, StackedBar, Gauge) of the import completion work.</summary>
public class ImportCompletionChartTests
{
    private const string App = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Sessions:
                Type: QB::Table
                Properties:
                  Name: Sessions
                Fields:
                  $Field_Status:
                    Type: QB::Field::Text
                    Properties:
                      Label: Status
                  $Field_Category:
                    Type: QB::Field::Text
                    Properties:
                      Label: Category
                  $Field_Hours:
                    Type: QB::Field::Number
                    Properties:
                      Label: Hours
                Reports:
                  $Chart_Pie:
                    Type: QB::Chart::Pie
                    Properties:
                      DataDetails:
                        Series:
                          Source: !Ref
                            Field: $Field_Status
                          GroupBy: Value
                        DataSource: CountOfRecords
                        DataLabels: Value And Name
                      Sorting:
                        Order: Descending
                        SortBy: Value
                      Name: Sessions By Status
                  $Chart_PieByFormula:
                    Type: QB::Chart::Pie
                    Properties:
                      DataDetails:
                        Series:
                          Source: !Ref
                            ReportFormula: ReportFormula_1
                          GroupBy: Value
                        DataSource: CountOfRecords
                      Name: By Formula
                  $Chart_Stacked:
                    Type: QB::Chart::StackedBar
                    Properties:
                      DataDetails:
                        CategoryAxis:
                          Source: !Ref
                            Field: $Field_Status
                          GroupBy: Value
                        DataAxis:
                          Data:
                            - Source: !Ref
                                Field: $Field_Hours
                              SummarizeBy: Total
                        Series:
                          Source: !Ref
                            Field: $Field_Category
                          GroupBy: Value
                        Sorting:
                          SortBy: Category
                          Direction: Ascending
                        GoalLine:
                          Goal: 40
                          Label: Target
                        DataLabels: None
                      Name: Hours By Status
                  $Chart_GaugeCount:
                    Type: QB::Chart::Gauge
                    Properties:
                      Data:
                        Source: CountOfRecords
                      GaugeLimits:
                        StartAt: 0
                        Goal: 0
                      Colors:
                        Low:
                          Color: '#005EF5'
                          Threshold: 0
                        Medium:
                          Color: '#005ef5'
                          Threshold: 99
                        High:
                          Color: '#005ef5'
                      Name: Count Gauge
                  $Chart_GaugeHours:
                    Type: QB::Chart::Gauge
                    Properties:
                      Data:
                        Source: !Ref
                          Field: $Field_Hours
                        SummarizeBy: Average
                      GaugeLimits:
                        StartAt: 0
                        Goal: 80
                      Name: Hours Gauge
        """;

    private static List<PowerBase.Application.Import.Pbl.PblReport> Reports(out List<PowerBase.Application.Import.Pbl.PblIssue> issues)
    {
        var result = QblToPblConverter.Convert(QblSerializer.Deserialize(App));
        issues = result.Issues;
        return result.Document.Tables[0].Reports;
    }

    [Fact]
    public void Pie_IsConvertedToAChartReportGroupedByItsField()
    {
        var pie = Reports(out _).Single(r => r.Name == "Sessions By Status");

        pie.ReportType.Should().Be("Chart");
        pie.Chart!.ChartType.Should().Be("Pie");
        pie.Chart.Category!.FieldName.Should().Be("Status");
        pie.Chart.DataLabelsVisible.Should().BeTrue();
        pie.Chart.SortBy.Should().Be("Values");
        pie.Chart.SortDirection.Should().Be("Desc");
        pie.Aggregations.Should().BeEmpty();
    }

    [Fact]
    public void Pie_GroupedByAReportFormula_IsReportedAndSkipped()
    {
        var reports = Reports(out var issues);

        reports.Should().NotContain(r => r.Name == "By Formula");
        issues.Should().Contain(i => i.Code == "QBL_UNSUPPORTED_CHART_GROUPING");
    }

    [Fact]
    public void StackedBar_CarriesCategorySeriesMeasureGoalAndSorting()
    {
        var bar = Reports(out _).Single(r => r.Name == "Hours By Status");

        bar.Chart!.ChartType.Should().Be("StackedBar");
        bar.Chart.Category!.FieldName.Should().Be("Status");
        bar.Chart.Series!.FieldName.Should().Be("Category");
        bar.Chart.GoalValue.Should().Be(40);
        bar.Chart.GoalLabel.Should().Be("Target");
        bar.Chart.DataLabelsVisible.Should().BeFalse();
        bar.Chart.SortBy.Should().Be("Labels");
        bar.Aggregations.Should().ContainSingle().Which.Should().Match<PowerBase.Application.Import.Pbl.PblSummaryAggregation>(a => a.FieldName == "Hours" && a.Function == "Sum");
    }

    [Fact]
    public void Gauge_OverAField_IsConvertedWithItsFunctionAndGoal()
    {
        var gauge = Reports(out _).Single(r => r.Name == "Hours Gauge");

        gauge.Chart!.ChartType.Should().Be("Gauge");
        gauge.Chart.GaugeFieldName.Should().Be("Hours");
        gauge.Chart.GaugeFunction.Should().Be("Avg");
        gauge.Chart.GoalValue.Should().Be(80);
    }

    [Fact]
    public void Gauge_ThatCountsRecords_IsConvertedAsACountGaugeWithItsBands()
    {
        var reports = Reports(out var issues);
        var gauge = reports.Single(r => r.Name == "Count Gauge");

        gauge.Chart!.ChartType.Should().Be("Gauge");
        gauge.Chart.GaugeFunction.Should().Be("Count");
        gauge.Chart.GaugeFieldName.Should().BeNull();
        gauge.Aggregations.Should().BeEmpty();
        gauge.Chart.GoalValue.Should().BeNull(); // Quickbase's Goal 0 = no goal
        gauge.Chart.GaugeStartAt.Should().BeNull();
        gauge.Chart.GaugeLowMaxPercent.Should().Be(0);
        gauge.Chart.GaugeMediumMaxPercent.Should().Be(99);
        gauge.Chart.GaugeLowColor.Should().Be("#005ef5");
        gauge.Chart.GaugeMediumColor.Should().Be("#005ef5");
        gauge.Chart.GaugeHighColor.Should().Be("#005ef5");
        issues.Should().NotContain(i => i.ElementRef != null && i.ElementRef.Contains("Chart_GaugeCount"));
    }

    private const string LineBarApp = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Sessions:
                Type: QB::Table
                Properties:
                  Name: Sessions
                Fields:
                  $Field_Date_Created:
                    Type: QB::Field::DateTime
                    Id: 1
                    Properties:
                      Label: Date Created
                  $Field_Record_ID:
                    Type: QB::Field::Numeric
                    Id: 3
                    Properties:
                      Label: Record ID#
                  $Field_Start_Date:
                    Type: QB::Field::Date
                    Id: 6
                    Properties:
                      Label: Start Date
                  $Field_Hours:
                    Type: QB::Field::Number
                    Id: 7
                    Properties:
                      Label: Hours
                Charts:
                  $Chart_Past_90_Days:
                    Type: QB::Chart::LineBar
                    Id: 246
                    Properties:
                      DataDetails:
                        CategoryAxis:
                          Source: !Ref
                            Field: $Field_Start_Date
                          GroupBy: Week
                        DataAxisLine:
                          Data:
                            - Source: CountOfRecords
                              LegendColor: '#FC4242'
                        DataAxisBar:
                          Data:
                            - Source: CountOfRecords
                              LegendColor: '#FC4242'
                        Sorting:
                          SortBy: Category
                          Direction: Ascending
                        DataLabels: Value
                      Name: Past 90 Days
                  $Chart_Hours:
                    Type: QB::Chart::LineBar
                    Id: 247
                    Properties:
                      DataDetails:
                        CategoryAxis:
                          Source: !Ref
                            Field: $Field_Start_Date
                          GroupBy: Month
                        DataAxisLine:
                          Data:
                            - Source: !Ref
                                Field: $Field_Hours
                              SummarizeBy: Average
                        DataAxisBar:
                          Data:
                            - Source: !Ref
                                Field: $Field_Hours
                              SummarizeBy: Total
                            - Source: !Ref
                                Field: $Field_Hours
                              SummarizeBy: Average
                        Sorting:
                          SortBy: Value
                          Direction: Descending
                        DataLabels: None
                      Name: Hours Combo
        """;

    [Fact]
    public void LineBar_CountingRecordsOnBothAxes_BecomesAComboOfTwoCounts()
    {
        var result = QblToPblConverter.Convert(QblSerializer.Deserialize(LineBarApp));
        var chart = result.Document.Tables[0].Reports.Single(r => r.Name == "Past 90 Days");

        chart.ReportType.Should().Be("Chart");
        chart.Chart!.ChartType.Should().Be("LineBarCombo");
        chart.Chart.Category!.FieldName.Should().Be("Start Date");
        chart.Chart.Category.GroupMode.Should().Be("Week");
        chart.Chart.SortBy.Should().Be("Labels");
        chart.Chart.SortDirection.Should().Be("Asc");
        chart.Chart.DataLabelsVisible.Should().BeTrue();
        // The record count is one column in PowerBase: the line counts Record ID#, the bar counts Date Created — both equal the record count.
        chart.Aggregations.Select(a => (a.FieldName, a.Function, a.SecondaryAxis))
            .Should().Equal(("Record ID#", "Count", false), ("Date Created", "Count", true));
        result.Issues.Should().NotContain(i => i.Code == "QBL_UNSUPPORTED_REPORT_TYPE");
    }

    [Fact]
    public void LineBar_FieldValues_AreLinesAndBars_AndAValueOnBothAxesIsKeptOnceAsALine()
    {
        var result = QblToPblConverter.Convert(QblSerializer.Deserialize(LineBarApp));
        var chart = result.Document.Tables[0].Reports.Single(r => r.Name == "Hours Combo");

        chart.Chart!.Category!.GroupMode.Should().Be("Month");
        chart.Chart.SortBy.Should().Be("Values");
        chart.Chart.SortDirection.Should().Be("Desc");
        chart.Chart.DataLabelsVisible.Should().BeFalse();
        chart.Aggregations.Select(a => (a.FieldName, a.Function, a.SecondaryAxis))
            .Should().Equal(("Hours", "Avg", false), ("Hours", "Sum", true));
        result.Issues.Should().Contain(i => i.Code == "QBL_CHART_VALUE_REPEATED" && i.Message.Contains("Hours Combo"));
    }

    [Fact]
    public void Gauge_WithoutColours_KeepsPowerBaseDefaults()
    {
        var gauge = Reports(out _).Single(r => r.Name == "Hours Gauge");

        gauge.Chart!.GaugeLowMaxPercent.Should().BeNull();
        gauge.Chart.GaugeMediumMaxPercent.Should().BeNull();
        gauge.Chart.GaugeLowColor.Should().BeNull();
    }
    private const string ChartsKeyApp = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Sessions:
                Type: QB::Table
                Properties:
                  Name: Sessions
                Fields:
                  $Field_Status:
                    Type: QB::Field::Text
                    Properties:
                      Label: Status
                Charts:
                  $Chart_Pie:
                    Type: QB::Chart::Pie
                    Properties:
                      DataDetails:
                        Series:
                          Source: !Ref
                            Field: $Field_Status
                          GroupBy: Value
                        DataSource: CountOfRecords
                      Name: Sessions By Status
        """;

    [Fact]
    public void Charts_UnderTheTablesChartsKey_AreConvertedLikeReports()
    {
        var reports = QblToPblConverter.Convert(QblSerializer.Deserialize(ChartsKeyApp)).Document.Tables[0].Reports;

        reports.Should().ContainSingle().Which.Should().Match<PowerBase.Application.Import.Pbl.PblReport>(r => r.ReportType == "Chart" && r.Name == "Sessions By Status");
    }
}
