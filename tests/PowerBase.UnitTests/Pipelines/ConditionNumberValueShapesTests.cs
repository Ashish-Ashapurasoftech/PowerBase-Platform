using PowerBase.Application.Pipelines;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>"Calculated Amount greater than 0" (Voyage invoice pipeline) with every shape the value can take: a value that is not a
/// number ("///", blank, text) never passes, so the Make Request under the condition is not run.</summary>
public class ConditionNumberValueShapesTests
{
    [Theory]
    [InlineData("///", false)]
    [InlineData("/", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("null", false)]
    [InlineData("abc", false)]
    [InlineData("0", false)]
    [InlineData("0.00", false)]
    [InlineData("-5", false)]
    [InlineData("$0.00", false)]
    [InlineData("0.01", true)]
    [InlineData("12", true)]
    [InlineData("1234.5", true)]
    [InlineData("1,234.50", true)]
    public void GreaterThanZero(string left, bool expected)
        => Assert.Equal(expected, PipelineFilterEvaluator.EvaluateConditionOperator(left, "greater-than", "0", "NUMBER"));

    [Theory]
    [InlineData("///")]
    [InlineData("")]
    [InlineData("abc")]
    public void NotANumber_FailsEveryComparison(string left)
    {
        foreach (var op in new[] { "greater-than", "greater-than-or-equal", "less-than", "less-than-or-equal" })
            Assert.False(PipelineFilterEvaluator.EvaluateConditionOperator(left, op, "0", "NUMBER"), op);
    }
}
