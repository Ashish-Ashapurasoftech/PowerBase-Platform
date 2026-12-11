using PowerBase.Application.Pipelines;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>Search Records rules SQL cannot evaluate are matched in memory as Quickbase does ("Search Filter Check", Test app, 2026-12-11).</summary>
public class PipelineSearchMemoryRulesTests
{
    private static readonly List<AppField> Fields =
    [
        new() { Fid = 6, Name = "Text", TypeCode = "Text" },
        new() { Fid = 15, Name = "Day", TypeCode = "Date" },
    ];

    private static bool Match(long fid, string op, string value, object? stored)
    {
        var tree = new FilterGroup
        {
            Logic = "and",
            Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = fid, Operator = PipelineQuickbaseTriggerFilter.SearchMemoryOperatorPrefix + op, Value = value } }]
        };
        return PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [fid] = stored }, Fields);
    }

    [Theory]
    [InlineData("SRZ Apple", true)]
    [InlineData("SRZ apple pie", false)]   // case-sensitive
    [InlineData("", false)]
    public void Regex_IsCaseSensitive(string text, bool expected) => Assert.Equal(expected, Match(6, "matches-regex", "^SRZ [A-Z]", text));

    [Theory]
    [InlineData("SRZ Cherry42", false)]
    [InlineData("SRZ Apple", true)]
    public void NotRegex(string text, bool expected) => Assert.Equal(expected, Match(6, "not-matches-regex", "\\d", text));

    [Fact]
    public void LessThanDaysAgo_IncludesFutureDates_MoreThan_OnlyOlder()
    {
        PipelineQuickbaseTriggerFilter.UtcNow = () => new DateTime(2026, 12, 11, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            const string span = "@relative-span|30|days|past|";
            Assert.True(Match(15, "relative-less-than", span, "2026-12-25"));
            Assert.True(Match(15, "relative-less-than", span, "2026-12-11"));
            Assert.False(Match(15, "relative-less-than", span, "2026-06-30"));
            Assert.True(Match(15, "relative-more-than", span, "2026-06-30"));
            Assert.False(Match(15, "relative-more-than", span, "2026-12-25"));
        }
        finally { PipelineQuickbaseTriggerFilter.UtcNow = () => DateTime.UtcNow; }
    }

    [Fact]
    public void SearchMemoryFids_FindsNestedConditions()
    {
        var tree = new FilterGroup { Logic = "and", Nodes =
        [
            new FilterNode { Condition = new FilterCondition { FieldId = 6, Operator = "startsWith", Value = "SRZ" } },
            new FilterNode { Group = new FilterGroup { Logic = "or", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 15, Operator = PipelineQuickbaseTriggerFilter.SearchMemoryOperatorPrefix + "relative-more-than" } }] } }
        ] };
        Assert.Equal([15L], PipelineEngine.SearchMemoryFids(tree).ToList());
    }
}
