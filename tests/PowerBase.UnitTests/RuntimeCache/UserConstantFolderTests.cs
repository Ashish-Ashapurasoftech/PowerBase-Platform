using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Reports;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>P4 of PLAN_Runtime_Field_Cache.md: a condition on a viewer-only formula is answered once and becomes plain SQL.</summary>
public class UserConstantFolderTests
{
    private const long Table = 11, App = 1;

    private static AppField F(int fid, string type, string? expression = null) => new()
    {
        Id = 1000 + fid, AppTableId = Table, Fid = fid, TypeCode = type, Name = $"F{fid}",
        Settings = expression is null ? null : JsonSerializer.Serialize(new { Expression = expression })
    };

    private static readonly List<AppField> Fields =
    [
        F(3, "Number"), F(7, "Text"),
        F(20, "Formula_Text", "UserToEmail(User())"),     // viewer only  -> folded
        F(21, "Formula_Text", "[F7] & UserToEmail(User())"), // per record   -> not folded
        F(22, "Formula_Text", "ToText(Now())"),            // volatile     -> not folded
    ];

    private static FilterGroup Where(long fid, string op = "eq", string? value = "a@b.com", string? mode = null) =>
        new() { Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = fid, Operator = op, Value = value, ValueMode = mode } }] };

    [Fact]
    public void Targets_OnlyViewerOnlyFormulasComparedToALiteral()
    {
        var tree = new FilterGroup
        {
            Nodes =
            [
                new FilterNode { Group = Where(20) }, new FilterNode { Group = Where(21) }, new FilterNode { Group = Where(22) },
                new FilterNode { Group = Where(7) }
            ]
        };

        UserConstantFolder.Targets(tree, Fields, Table, App).Should().BeEquivalentTo([20L]);
    }

    [Theory]
    [InlineData("field")]
    [InlineData("ask")]
    public void Targets_ComparedToAFieldOrAnAskedValue_IsNotFolded(string mode) =>
        UserConstantFolder.Targets(Where(20, mode: mode), Fields, Table, App).Should().BeEmpty();

    [Fact]
    public void Targets_ConditionNamingTheFieldById_IsFolded() =>
        UserConstantFolder.Targets(Where(1020), Fields, Table, App).Should().BeEquivalentTo([20L]);

    [Theory]
    [InlineData("a@b.com", "isNotEmpty")]
    [InlineData("other@b.com", "isEmpty")]
    public void Fold_AnswersTheConditionAndWritesItAsRecordIdIsEmptyOrNot(string viewerEmail, string expectedOperator)
    {
        var tree = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Group = Where(20) }, new FilterNode { Group = Where(7, value: "x") }] };

        var folded = UserConstantFolder.Fold(tree, new HashSet<long> { 20 }, new Dictionary<long, object?> { [20] = viewerEmail }, Fields)!;

        var first = folded.Nodes[0].Group!.Nodes[0].Condition!;
        first.FieldId.Should().Be(3);
        first.Operator.Should().Be(expectedOperator);
        folded.Nodes[1].Should().BeSameAs(tree.Nodes[1], "other conditions are kept as they are");
        tree.Nodes[0].Group!.Nodes[0].Condition!.FieldId.Should().Be(20, "the saved tree is not changed");
    }

    [Fact]
    public void Fold_NothingToFold_ReturnsTheSameTree()
    {
        var tree = Where(7);

        UserConstantFolder.Fold(tree, new HashSet<long> { 20 }, new Dictionary<long, object?> { [20] = "a@b.com" }, Fields).Should().BeSameAs(tree);
    }
}
