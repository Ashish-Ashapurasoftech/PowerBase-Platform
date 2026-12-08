using FluentAssertions;
using PowerBase.Application.Fields;

namespace PowerBase.UnitTests.Fields;

public class FieldAutoFillCapabilityTests
{
    [Fact]
    public void Reference_SupportsAutoFill_ButIsNotOnByDefault()
    {
        FieldAutoFillCapability.IsSupported("Reference").Should().BeTrue();
        FieldAutoFillCapability.IsOnByDefault("Reference").Should().BeFalse();
        FieldAutoFillCapability.Validate("Reference", "Department", newIsAutoFill: true).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("Date")]
    public void RegularTypes_AreSupportedAndOnByDefault(string typeCode)
    {
        FieldAutoFillCapability.IsSupported(typeCode).Should().BeTrue();
        FieldAutoFillCapability.IsOnByDefault(typeCode).Should().BeTrue();
    }

    [Theory]
    [InlineData("Lookup")]
    [InlineData("Summary")]
    [InlineData("Formula_Text")]
    public void ComputedTypes_AreNotSupported(string typeCode)
    {
        FieldAutoFillCapability.IsSupported(typeCode).Should().BeFalse();
        FieldAutoFillCapability.IsOnByDefault(typeCode).Should().BeFalse();
        FieldAutoFillCapability.Validate(typeCode, "X", newIsAutoFill: true).Should().ContainKey("IsAutoFill");
    }
}
