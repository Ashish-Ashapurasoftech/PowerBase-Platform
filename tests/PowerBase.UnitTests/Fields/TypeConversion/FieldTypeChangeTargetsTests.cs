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
    public void Targets_ForReference_ListEveryTypeAsAllowed()
    {
        var constraints = new FieldConversionConstraints(Role: RelationshipRole.Reference, ReferenceKeyTypeCode: "Number");
        var targets = GetFieldTypeChangeTargetsQueryHandler.BuildTargets("Reference", constraints, Catalog);

        targets.Should().OnlyContain(t => t.BlockedReason == null);
        targets.Single(t => t.Code == "Text").Kind.Should().Be("ReferenceUnlink");
        targets.Single(t => t.Code == "Currency").Kind.Should().Be("ReferenceRetype");
        targets.Single(t => t.Code == "ReportLink").Kind.Should().Be("ReferenceUnlink");
        targets.Single(t => t.Code == "MultiSelect").Kind.Should().Be("ReferenceUnlink");
        targets.Single(t => t.Code == "Formula_Text").Kind.Should().Be("ReferenceUnlinkToFormula");
    }

    [Fact]
    public void Targets_ForUnlinkedReference_ListEveryType()
    {
        var constraints = new FieldConversionConstraints(Role: RelationshipRole.UnlinkedReference, ReferenceKeyTypeCode: "Number");
        var targets = GetFieldTypeChangeTargetsQueryHandler.BuildTargets("Text", constraints, Catalog);

        targets.Single(t => t.Code == "Number").Kind.Should().Be("ReferenceRelink");
        targets.Single(t => t.Code == "Date").Kind.Should().Be("ScalarToScalar");
        targets.Single(t => t.Code == "Text").BlockedReason.Should().Be("The field already has this type.");
    }

    [Fact]
    public void Targets_ForMultiSelectUnlinkedReference_AreEmpty_AndTheReasonIsTheMultiSelectMessage()
    {
        var constraints = new FieldConversionConstraints(Role: RelationshipRole.UnlinkedReference, ReferenceKeyTypeCode: "Text");
        GetFieldTypeChangeTargetsQueryHandler.BuildTargets("MultiSelect", constraints, Catalog).Should().BeEmpty();
        FieldTypeConversionMatrix.Check("MultiSelect", "Text", constraints).BlockedReason
            .Should().Be("You can't change the type of a Multi-select Text field");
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
