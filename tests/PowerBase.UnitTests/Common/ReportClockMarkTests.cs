using FluentAssertions;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Formulas;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Domain.Entities;
using PowerBase.Formula;
using PowerBase.Formula.Evaluation;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// What marks a report run as "moves with time" (<see cref="ReportReadSet.ShortLived"/>), so the result cache keeps its answer for the short
/// time only: a formula that reads the clock (Now(), Today()) and a relative-date filter that is really resolved against today's date.
/// A formula or filter that does not read the clock leaves the run alone.
/// </summary>
[Collection("ReportResultCache")]   // the formula engine's clock observer is process-wide
public class ReportClockMarkTests
{
    private static readonly FormulaEngine Engine = new();

    private sealed class NoFields : IRecordContext
    {
        public object? GetValue(long fid) => null;
    }

    private static void Evaluate(string expression)
    {
        var compiled = Engine.Compile(expression, new AppFieldSchema(Array.Empty<AppField>()));
        compiled.HasErrors.Should().BeFalse($"'{expression}' must compile");
        Engine.Evaluate(compiled, new NoFields(), new EvaluationOptions());
    }

    [Theory]
    [InlineData("Now()")]
    [InlineData("Today()")]
    [InlineData("Year(Today()) + 1")]
    public void A_formula_that_reads_the_clock_marks_the_open_read_scope(string expression)
    {
        using var scope = ReportReadScope.Begin();
        ReportReadScope.Current!.ShortLived.Should().BeFalse();

        Evaluate(expression);

        ReportReadScope.Current!.ShortLived.Should().BeTrue();
    }

    [Theory]
    [InlineData("1 + 1")]
    [InlineData("Year(Date(2026, 1, 1))")]
    public void A_formula_that_does_not_read_the_clock_leaves_the_scope_alone(string expression)
    {
        using var scope = ReportReadScope.Begin();

        Evaluate(expression);

        ReportReadScope.Current!.ShortLived.Should().BeFalse();
    }

    [Fact]
    public void Reading_the_clock_outside_a_scope_does_nothing()
    {
        ReportReadScope.Current.Should().BeNull();
        var act = () => Evaluate("Now()");
        act.Should().NotThrow();
    }

    [Fact]
    public void A_new_scope_starts_not_marked_and_the_mark_ends_with_its_scope()
    {
        using (ReportReadScope.Begin())
        {
            ReportReadScope.MarkShortLived();
            ReportReadScope.Current!.ShortLived.Should().BeTrue();
        }

        using var next = ReportReadScope.Begin();
        ReportReadScope.Current!.ShortLived.Should().BeFalse();
    }

    private static FilterGroup Filter(string? valueMode, string? value, string op = "eq") => new()
    {
        Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 1, Operator = op, Value = value, ValueMode = valueMode } }],
    };

    [Theory]
    [InlineData("today", null, "eq")]
    [InlineData("yesterday", null, "eq")]
    [InlineData("tomorrow", null, "eq")]
    [InlineData("pastDays", "3", "gte")]
    [InlineData("futureDays", "3", "lte")]
    [InlineData("duringCurrent", "1:week", "during")]
    [InlineData("duringPrevious", "2:month", "notDuring")]
    public void A_relative_date_filter_marks_the_scope(string valueMode, string? value, string op)
    {
        using var scope = ReportReadScope.Begin();

        RunReportQueryHandler.ResolveDateValueModeConditions(Filter(valueMode, value, op));

        ReportReadScope.Current!.ShortLived.Should().BeTrue();
    }

    [Theory]
    [InlineData("literal", "2026-01-01")]
    [InlineData(null, "2026-01-01")]
    [InlineData("field", null)]
    public void A_filter_that_is_not_relative_to_today_leaves_the_scope_alone(string? valueMode, string? value)
    {
        using var scope = ReportReadScope.Begin();

        RunReportQueryHandler.ResolveDateValueModeConditions(Filter(valueMode, value));

        ReportReadScope.Current!.ShortLived.Should().BeFalse();
    }
}
