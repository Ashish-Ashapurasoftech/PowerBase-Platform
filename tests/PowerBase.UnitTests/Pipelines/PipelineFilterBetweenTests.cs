using System.Collections.Generic;
using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Pipelines;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>"is between" / "is not between" on a Date filter rule: Value is the start, ValueEnd the end, both included.</summary>
public class PipelineFilterBetweenTests
{
    private readonly List<AppField> _fields = new()
    {
        new() { Id = 7, Fid = 7, Name = "DOB", TypeCode = "Date" },
        new() { Id = 8, Fid = 8, Name = "Name", TypeCode = "Text" },
    };

    private bool Evaluate(string op, string? date, string? start, string? end)
    {
        var rule = new TriggerFilterRule { Field = "fid_7", Operator = op, Value = start, ValueEnd = end };
        var source = new Dictionary<long, object?> { [7] = date };
        return PipelineFilterEvaluator.EvaluateRule(rule, source, _fields);
    }

    [Theory]
    [InlineData("2026-01-09", false)]
    [InlineData("2026-01-10", true)]   // the start is included
    [InlineData("2026-01-15", true)]
    [InlineData("2026-01-20", true)]   // the end is included
    [InlineData("2026-01-20T23:59:00Z", true)] // same calendar day as the end
    [InlineData("2026-01-21", false)]
    public void Between_IncludesBothEnds(string date, bool expected)
    {
        Evaluate("between", date, "2026-01-10", "2026-01-20").Should().Be(expected);
        Evaluate("is-between", date, "2026-01-10", "2026-01-20").Should().Be(expected);
    }

    [Theory]
    [InlineData("2026-01-09", true)]
    [InlineData("2026-01-10", false)]
    [InlineData("2026-01-20", false)]
    [InlineData("2026-01-21", true)]
    public void NotBetween_IsTheOpposite(string date, bool expected)
    {
        Evaluate("not-between", date, "2026-01-10", "2026-01-20").Should().Be(expected);
    }

    [Theory]
    [InlineData("MM-DD-YYYY", "01-10-2026", "01-20-2026")]
    [InlineData("DD-MM-YYYY", "10-01-2026", "20-01-2026")]
    [InlineData("YYYY-MM-DD", "2026-01-10", "2026-01-20")]
    public void Between_ReadsTypedDatesInTheAppFormat(string format, string start, string end)
    {
        bool Run(string date) => PipelineFilterEvaluator.EvaluateRule(
            new TriggerFilterRule { Field = "fid_7", Operator = "between", Value = start, ValueEnd = end, FormatString = format },
            new Dictionary<long, object?> { [7] = date }, _fields);
        Run("2026-01-15").Should().BeTrue();
        Run("2026-01-10").Should().BeTrue();
        Run("2026-01-20").Should().BeTrue();
        Run("2026-01-21").Should().BeFalse();
        Run("2026-01-09").Should().BeFalse();
    }

    [Theory]
    [InlineData("is", "DD-MM-YYYY", "15-01-2026", "2026-01-15", true)]
    [InlineData("is", "MM-DD-YYYY", "01-15-2026", "2026-01-15", true)]
    [InlineData("is-after", "DD-MM-YYYY", "10-01-2026", "2026-01-15", true)]
    [InlineData("is-before", "DD-MM-YYYY", "10-01-2026", "2026-01-15", false)]
    [InlineData("is-on-or-before", "DD-MM-YYYY", "15-01-2026", "2026-01-15", true)]
    [InlineData("is-not", "DD-MM-YYYY", "15-01-2026", "2026-01-16", true)]
    [InlineData("is", "DD-MM-YYYY", "2026-01-12", "2026-01-12", true)] // ISO stays as it is (not read as 2026-12-01)
    [InlineData("is", "DD-MM-YYYY", "@relative-date|today|0|UTC", "2000-01-01", false)] // a relative day is untouched
    public void EveryDateOperator_ReadsATypedDateInTheAppFormat(string op, string format, string value, string stored, bool expected)
    {
        PipelineFilterEvaluator.EvaluateRule(new TriggerFilterRule { Field = "fid_7", Operator = op, Value = value, FormatString = format },
            new Dictionary<long, object?> { [7] = stored }, _fields).Should().Be(expected);
    }

    [Fact]
    public void Between_BlankDate_IsNotInTheRange()
    {
        Evaluate("between", null, "2026-01-10", "2026-01-20").Should().BeFalse();
        Evaluate("not-between", null, "2026-01-10", "2026-01-20").Should().BeTrue();
    }

    [Fact]
    public void IsBetweenOperator_RecognisesEverySpelling()
    {
        PipelineFilterEvaluator.IsBetweenOperator("between", out var n1).Should().BeTrue(); n1.Should().BeFalse();
        PipelineFilterEvaluator.IsBetweenOperator("IS_BETWEEN", out var n2).Should().BeTrue(); n2.Should().BeFalse();
        PipelineFilterEvaluator.IsBetweenOperator("not-between", out var n3).Should().BeTrue(); n3.Should().BeTrue();
        PipelineFilterEvaluator.IsBetweenOperator("is-on-or-after", out _).Should().BeFalse();
    }

    [Fact]
    public void ValueEnd_DeserializesFromTheSavedConfig()
    {
        var rule = JsonSerializer.Deserialize<TriggerFilterRule>(
            "{\"field\":\"fid_7\",\"operator\":\"between\",\"value\":\"2026-01-10\",\"valueEnd\":\"2026-01-20\"}",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        rule.ValueEnd.Should().Be("2026-01-20");
    }

    [Fact]
    public void Validator_AcceptsBetweenOnDate_AndRejectsItOnText()
    {
        PipelineFilterEvaluator.AllowedOperatorsByTypeCategory["DATE"].Should().Contain(new[] { "between", "not-between" });
        PipelineFilterEvaluator.AllowedOperatorsByTypeCategory["TEXT"].Should().NotContain("between");
    }
}
