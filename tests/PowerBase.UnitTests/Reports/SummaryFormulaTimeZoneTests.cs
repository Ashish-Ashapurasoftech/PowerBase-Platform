using FluentAssertions;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;
using Xunit;

namespace PowerBase.UnitTests.Reports;

/// <summary>
/// A summary formula that reads "today" gets the app zone's date, like every other formula (docs/timezone-per-app-plan.md, Phase 5).
/// </summary>
public class SummaryFormulaTimeZoneTests
{
    private static readonly TimeZoneInfo Kiritimati = AppTimeZone.Resolve("Pacific/Kiritimati")!;   // UTC+14
    private static readonly TimeZoneInfo PagoPago = AppTimeZone.Resolve("Pacific/Pago_Pago")!;      // UTC-11

    private static SummaryFormulaEvaluator.Plan DayOfTodayPlan()
    {
        var definition = new ReportDefinition
        {
            SummaryFormulas = { new SummaryFormula { Id = SummaryFormulaFields.FirstId, Name = "Day", TypeCode = "Formula_Number", Expression = "Day(Today())" } },
        };
        return SummaryFormulaEvaluator.CreatePlan(definition, new List<AppField>(), tableId: 1, new HashSet<long>(), []);
    }

    private static object? DayOfToday(TimeZoneInfo? zone)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?>() };
        var result = SummaryFormulaEvaluator.Apply(rows, DayOfTodayPlan(), zone);
        return result[0][SummaryFormulaFields.RowKey(SummaryFormulaFields.FirstId)];
    }

    [Fact]
    public void Today_IsTheAppZoneDate()
    {
        DayOfToday(Kiritimati).Should().Be((decimal)AppTimeZone.LocalToday(Kiritimati).Day);
        DayOfToday(PagoPago).Should().Be((decimal)AppTimeZone.LocalToday(PagoPago).Day);
        DayOfToday(Kiritimati).Should().NotBe(DayOfToday(PagoPago), "the two zones are 25 hours apart, so never on the same date");
    }

    [Fact]
    public void Today_WithoutAZone_IsTheUtcDate() =>
        DayOfToday(null).Should().Be((decimal)DateTime.UtcNow.Day);
}
