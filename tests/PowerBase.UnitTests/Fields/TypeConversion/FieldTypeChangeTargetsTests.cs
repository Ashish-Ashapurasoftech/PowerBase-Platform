using FluentAssertions;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Fields.TypeConversion;

public class FieldTypeChangeTargetsTests
{
    private static readonly List<FieldType> Catalog = FieldTypeConversionMatrix.AllSupportedTypes
        .Select((c, i) => new FieldType { Code = c, DisplayName = c, Category = "x", Icon = "i", DisplayOrder = i, IsActive = true })
        .ToList();

    [Fact]
    public void Targets_ForReference_IncludeBlockedTypesWithReason()
    {
        var constraints = new FieldConversionConstraints(Role: RelationshipRole.Reference, ReferenceKeyTypeCode: "Number");
        var targets = GetFieldTypeChangeTargetsQueryHandler.BuildTargets("Reference", constraints, Catalog);

        targets.Single(t => t.Code == "Text").BlockedReason.Should().Be(
            "This type doesn't fit the parent's key (Number), so records would stop linking. This isn't available yet.");
        targets.Single(t => t.Code == "Currency").BlockedReason.Should().BeNull();
        targets.Single(t => t.Code == "ReportLink").BlockedReason.Should().Be(
            "A relationship's reference field can't become a Report Link. Delete the relationship first.");
        targets.Single(t => t.Code == "MultiSelect").BlockedReason.Should().NotBeNull();
    }

    [Fact]
    public void Targets_ForTextField_AreUnchanged()
    {
        var targets = GetFieldTypeChangeTargetsQueryHandler.BuildTargets("Text", FieldConversionConstraints.None, Catalog);

        targets.Should().NotBeEmpty();
        targets.Should().OnlyContain(t => t.BlockedReason == null);
        targets.Select(t => t.Code).Should().BeEquivalentTo(
            FieldTypeConversionMatrix.GetAllowedTargets("Text").Select(c => c.TargetTypeCode));
    }
}
