using FluentAssertions;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Forms;

/// <summary>Nested condition subsets of a form rule (Quickbase's "and any of these conditions are true").</summary>
public class FormRuleConditionTreeTests
{
    private sealed record C(string Name, int Order, string? Group = null);

    // A and (B or C)
    private static readonly C[] Conditions = [new("A", 1), new("B", 1, "g1"), new("C", 2, "g1")];
    private static readonly FormRuleConditionGroup[] Groups = [new("g1", null, "any", 2)];

    private static bool Run(string rootLogic, IReadOnlyList<FormRuleConditionGroup> groups, IReadOnlyList<C> conditions, params string[] met) =>
        FormRuleConditionTree.Evaluate(rootLogic, groups, conditions, c => c.Group, c => c.Order, c => met.Contains(c.Name));

    [Theory]
    [InlineData(new[] { "A", "C" }, true)]
    [InlineData(new[] { "A" }, false)]
    [InlineData(new[] { "B", "C" }, false)]
    public void ASubsetIsCombinedWithItsOwnAllOrAny(string[] met, bool expected) =>
        Run("all", Groups, Conditions, met).Should().Be(expected);

    [Fact]
    public void NoSubsets_IsThePlainAllOrAny()
    {
        C[] flat = [new("A", 1), new("B", 2)];
        Run("any", [], flat, "B").Should().BeTrue();
        Run("all", [], flat, "B").Should().BeFalse();
    }

    [Fact]
    public void AnEmptySubset_IsLeftOut()
    {
        Run("all", Groups, [new C("A", 1)], "A").Should().BeTrue();
    }

    [Fact]
    public void ThreeLevels_AreValid_AndAFourthIsNot()
    {
        FormRuleConditionGroup[] three = [new("g1", null, "any", 2), new("g2", "g1", "all", 2)];
        FormRuleConditionTree.Validate(three, ["g2", null]).Should().BeNull();

        FormRuleConditionGroup[] four = [.. three, new("g3", "g2", "any", 1)];
        FormRuleConditionTree.Validate(four, []).Should().Contain("two levels");
    }

    [Fact]
    public void UnknownGroupsAndCycles_AreRejected()
    {
        FormRuleConditionTree.Validate([new("g1", "zz", "all", 1)], []).Should().Contain("unknown parent");
        FormRuleConditionTree.Validate([new("g1", "g2", "all", 1), new("g2", "g1", "all", 1)], []).Should().Contain("inside itself");
        FormRuleConditionTree.Validate([new("g1", null, "all", 1)], ["nope"]).Should().Contain("unknown group");
        FormRuleConditionTree.Validate([new("g1", null, "both", 1)], []).Should().Contain("'all' or 'any'");
    }

    [Fact]
    public void Json_RoundTrips()
    {
        var json = FormRuleConditionTree.Serialize(Groups);
        json.Should().Contain("\"logic\":\"any\"");
        FormRuleConditionTree.Parse(json).Should().BeEquivalentTo(Groups);
        FormRuleConditionTree.Serialize([]).Should().BeNull();
        FormRuleConditionTree.Parse("not json").Should().BeEmpty();
    }
}
