using FluentAssertions;
using PowerBase.Application.Pipelines;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>Text in order (greater / less than) as Quickbase's query orders it — a Search Records step and a trigger's up-front
/// filter. Every expectation below is a Quickbase result: app Test, tables "Text Sort Probe" and "Filter Matrix" (2026-12-09).</summary>
public class PipelineQuickbaseTextOrderTests
{
    /// <summary>Quickbase's sort of table "Text Sort Probe" (ascending; "A" / "a" and "Z" / "z" tie).</summary>
    private static readonly string[] QuickbaseOrder =
    [
        " ", "_", "-", "-5", ",", ";", ":", "!", "?", ".", "'", "\"", "(", ")", "[", "]", "{", "}", "@", "*", "/", "\\", "&", "#", "%",
        "`", "^", "+", "<", "=", ">", "|", "~", "$", "0", "1", "10", "9", "9a", "a", "a b", "a_b", "a-b", "a.b", "a1", "a10", "a2",
        "ab", "ab-", "abc", "ABD", "b", "co op", "co-op", "coop", "e", "f", "ss", "z", "Z1", "z2",
    ];

    [Fact]
    public void Compare_QuickbaseSortOfEveryProbeValue_KeepsItsOrder()
    {
        for (var i = 0; i < QuickbaseOrder.Length - 1; i++)
            PipelineQuickbaseTextOrder.Compare(QuickbaseOrder[i], QuickbaseOrder[i + 1]).Should()
                .BeNegative($"Quickbase sorts '{QuickbaseOrder[i]}' before '{QuickbaseOrder[i + 1]}'");
    }

    [Theory]
    [InlineData("a", "A")]
    [InlineData("abc", "ABC")]
    [InlineData("Z", "z")]
    public void Compare_CaseOnly_IsEqual(string left, string right) =>
        PipelineQuickbaseTextOrder.Compare(left, right).Should().Be(0);

    [Theory]
    [InlineData("coop", "co-op")]   // punctuation counts: {6.EX.'coop'} finds only "coop"
    [InlineData("ab", "a b")]
    public void Compare_PunctuationOrSpace_IsNotEqual(string left, string right) =>
        PipelineQuickbaseTextOrder.Compare(left, right).Should().NotBe(0);

    /// <summary>Quickbase table "Filter Matrix", records FMY S01–S13 (TextVal).</summary>
    private static readonly string?[] FilterMatrixText = [null, "abc", "x yz", "ABC", "nothing", "55", "abcd", "zz yz", "ab", "mid", null, "5x", null];

    [Theory]
    [InlineData("gt", "5", "2,3,4,5,6,7,8,9,10,12")]
    [InlineData("lt", "5", "1,11,13")]
    [InlineData("gte", "55", "2,3,4,5,6,7,8,9,10,12")]
    [InlineData("gt", "b", "3,5,8,10")]
    [InlineData("lt", "abc", "1,6,9,11,12,13")]
    [InlineData("gt", "10", "2,3,4,5,6,7,8,9,10,12")]
    [InlineData("lt", "6", "1,6,11,12,13")]
    [InlineData("gt", "_", "2,3,4,5,6,7,8,9,10,12")]
    [InlineData("gt", "~", "2,3,4,5,6,7,8,9,10,12")]
    [InlineData("gt", "5y", "2,3,4,5,7,8,9,10")]
    [InlineData("gt", "x", "3,8")]
    [InlineData("gt", "x!", "8")]
    [InlineData("lt", "x z", "1,2,3,4,5,6,7,9,10,11,12,13")]
    [InlineData("gt", "ABD", "3,5,8,10")]
    [InlineData("lte", "", "1,11,13")]
    [InlineData("lt", "~", "1,11,13")]
    [InlineData("gt", "zz~", "")]
    [InlineData("gt", "a_", "2,3,4,5,7,8,9,10")]
    [InlineData("gt", "ab_", "2,3,4,5,7,8,10")]
    [InlineData("lt", "ab~", "1,6,9,11,12,13")]
    [InlineData("lt", "0", "1,11,13")]
    public void SearchRecords_TextFieldInOrder_FindsQuickbasesRecords(string op, string value, string expected)
    {
        var field = new AppField { Id = 1, Fid = 7, Label = "TextVal", TypeCode = "Text", PhysicalColumnName = "f_7" };
        var tree = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 7, Operator = op, Value = value } }] };
        var pairs = FilterMatrixText.Select((v, i) => ((IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["Id"] = (long)(i + 1), ["f_7"] = v },
            (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()));

        var found = PipelineComputedFilter.Apply(pairs, tree, [field]).Select(p => (long)p.Row["Id"]!);

        string.Join(",", found).Should().Be(expected);
    }

    [Fact]
    public void OrderedTextFids_OnlyTextFieldsInOrder()
    {
        AppField[] fields =
        [
            new() { Id = 1, Fid = 7, TypeCode = "Text" }, new() { Id = 2, Fid = 8, TypeCode = "Number" },
            new() { Id = 3, Fid = 9, TypeCode = "Email" }, new() { Id = 4, Fid = 10, TypeCode = "Text" },
            new() { Id = 5, Fid = 11, TypeCode = "MultiSelect" }, new() { Id = 6, Fid = 12, TypeCode = "Formula_Text" },
        ];
        FilterNode Rule(long fid, string op) => new() { Condition = new FilterCondition { FieldId = fid, Operator = op, Value = "5" } };
        var tree = new FilterGroup
        {
            Logic = "or",
            Nodes = [Rule(7, "gt"), Rule(8, "gt"), Rule(10, "contains"), Rule(11, "lt"), Rule(12, "lt"),
                new FilterNode { Group = new FilterGroup { Logic = "and", Nodes = [Rule(9, "lte")] } }],
        };

        PipelineQuickbaseTextOrder.OrderedTextFids(fields, tree).Should().BeEquivalentTo(new long[] { 7, 9 });
    }
}
