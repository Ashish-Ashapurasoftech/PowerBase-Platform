using FluentAssertions;
using PowerBase.Application.Records;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Records;

/// <summary>2026-12-08: the Quickbase-compatible API skips form rules, as Quickbase does on every API call.</summary>
public class FormRuleBypassTests
{
    [Fact]
    public void IsActive_OnlyInsideTheScope()
    {
        FormRuleBypass.IsActive.Should().BeFalse();
        using (FormRuleBypass.Begin())
        {
            FormRuleBypass.IsActive.Should().BeTrue();
            using (FormRuleBypass.Begin()) FormRuleBypass.IsActive.Should().BeTrue();
            FormRuleBypass.IsActive.Should().BeTrue();
        }
        FormRuleBypass.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task IsActive_FlowsIntoAwaitedCalls_ButNotToOtherFlows()
    {
        bool inner, other;
        var otherFlow = Task.Run(async () => { await Task.Delay(50); return FormRuleBypass.IsActive; });
        using (FormRuleBypass.Begin())
        {
            inner = await Task.Run(async () => { await Task.Yield(); return FormRuleBypass.IsActive; });
        }
        other = await otherFlow;
        inner.Should().BeTrue();
        other.Should().BeFalse();
    }

    [Fact]
    public async Task CollectViolations_InsideTheScope_ChecksNoRule()
    {
        // Inside the scope nothing is read: the repositories are never touched (null here would throw).
        using var _ = FormRuleBypass.Begin();
        var violations = await FormRuleServerValidator.CollectViolationsAsync(
            new AppTable(), Array.Empty<AppField>(), new Dictionary<long, object?>(), null, 1,
            null!, null!, null!, null!, null!, null!, null!, null!, CancellationToken.None);
        violations.Should().BeEmpty();
    }
}
