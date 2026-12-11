using FluentAssertions;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Reports;

/// <summary>A "Count of records" gauge (Quickbase's CountOfRecords) has no measured field and no category: the run groups the matching records
/// internally so the summary query has a group, and the needle is the sum of the Count column.</summary>
public class CountGaugeGroupingTests
{
    private static AppField Field(long fid, string typeCode) => new() { Id = fid, Fid = (int)fid, Name = $"F{fid}", TypeCode = typeCode, IsReportable = true };

    private static ReportDefinition CountGauge() => new()
    {
        Chart = new ChartConfig { ChartType = "Gauge", GaugeFunction = "Count" },
    };

    [Fact]
    public void ResolveRowGroupLevels_CountGauge_GroupsByDateCreatedYear()
    {
        var fields = new Dictionary<long, AppField> { [1] = Field(1, "DateTime"), [2] = Field(2, "DateTime"), [3] = Field(3, "Number") };

        var levels = RunReportQueryHandler.ResolveRowGroupLevels(CountGauge(), fields, [1, 2, 3]);

        levels.Should().ContainSingle().Which.Should().Be((fields[1], "Year"));
    }

    [Fact]
    public void ResolveRowGroupLevels_CountGauge_FallsBackToRecordIdWhenDatesAreHidden()
    {
        var fields = new Dictionary<long, AppField> { [1] = Field(1, "DateTime"), [2] = Field(2, "DateTime"), [3] = Field(3, "Number") };

        var levels = RunReportQueryHandler.ResolveRowGroupLevels(CountGauge(), fields, [3]);

        levels.Should().ContainSingle().Which.Should().Be((fields[3], "EqualValues"));
    }

    [Fact]
    public void ResolveRowGroupLevels_GaugeOverAField_IsUnchanged()
    {
        var fields = new Dictionary<long, AppField> { [1] = Field(1, "DateTime"), [7] = Field(7, "Number") };
        var definition = new ReportDefinition
        {
            GroupByFieldId = 7,
            Chart = new ChartConfig { ChartType = "Gauge", GaugeFieldId = 7, GaugeFunction = "Sum" },
        };

        var levels = RunReportQueryHandler.ResolveRowGroupLevels(definition, fields, [1, 7]);

        levels.Should().ContainSingle().Which.Should().Be((fields[7], "EqualValues"));
    }

    [Fact]
    public void ResolveRowGroupLevels_BarChartWithoutGroup_StillHasNoLevels()
    {
        var fields = new Dictionary<long, AppField> { [1] = Field(1, "DateTime") };
        var definition = new ReportDefinition { Chart = new ChartConfig { ChartType = "Bar" } };

        RunReportQueryHandler.ResolveRowGroupLevels(definition, fields, [1]).Should().BeNull();
    }
}
