using FluentAssertions;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Fields.TypeConversion;

/// <summary>Change Type → Lookup (Quickbase "Lookup - &lt;type&gt;"): when the matrix offers it.</summary>
public class LookupTargetMatrixTests
{
    private static readonly FieldConversionConstraints CanLookup = new(CanBecomeLookup: true);

    private static readonly List<FieldType> Catalog = FieldTypeConversionMatrix.AllSupportedTypes
        .Select((c, i) => new FieldType { Code = c, DisplayName = c, Category = "x", Icon = "i", DisplayOrder = i, IsActive = true })
        .ToList();

    [Theory]
    [InlineData("Text")]
    [InlineData("Number")]
    [InlineData("Formula_Text")]
    public void ToLookup_Allowed_WhenTheFieldCanBecomeALookup(string source)
    {
        var check = FieldTypeConversionMatrix.Check(source, "Lookup", CanLookup);

        check.IsAllowed.Should().BeTrue();
        check.Kind.Should().Be(ConversionKind.ToLookup);
        check.Loss.Should().Be(DataLossLevel.Destructive);
    }

    [Fact]
    public void ToLookup_Blocked_WithoutSources_UsesTheGivenReason()
    {
        FieldTypeConversionMatrix.Check("Text", "Lookup").BlockedReason
            .Should().Be(LookupTargetSources.NoRelationshipMessage);
        FieldTypeConversionMatrix.Check("Text", "Lookup", new(LookupBlockedReason: "why not")).BlockedReason
            .Should().Be("why not");
    }

    [Fact]
    public void ToLookup_Blocked_ForAKey()
    {
        FieldTypeConversionMatrix.Check("Text", "Lookup", CanLookup with { IsRelationshipKey = true }).BlockedReason
            .Should().Be("This field is a relationship key; it can't become a lookup.");
    }

    [Fact]
    public void ToLookup_Blocked_ForAUniqueLockedField()
    {
        FieldTypeConversionMatrix.Check("Text", "Lookup", CanLookup with { IsUniqueLocked = true }).BlockedReason
            .Should().Be("This field is a key and must stay unique; a field of this type can't be unique.");
    }

    [Theory]
    [InlineData(RelationshipRole.Reference, "Reference", "A relationship's reference field can't become a lookup.")]
    [InlineData(RelationshipRole.UnlinkedReference, "Text", "A relationship's reference field can't become a lookup.")]
    [InlineData(RelationshipRole.Summary, "Summary", "A summary or report link field can't become a lookup.")]
    [InlineData(RelationshipRole.ReportLink, "ReportLink", "A summary or report link field can't become a lookup.")]
    [InlineData(RelationshipRole.Lookup, "Lookup", "The field already has this type.")]
    public void ToLookup_Blocked_ForRelationshipFields(RelationshipRole role, string source, string reason)
    {
        FieldTypeConversionMatrix.Check(source, "Lookup", CanLookup with { Role = role }).BlockedReason.Should().Be(reason);
    }

    [Fact]
    public void ToLookup_Blocked_ForSystemAndMultiSelectFields()
    {
        FieldTypeConversionMatrix.Check("Text", "Lookup", CanLookup with { IsSystemField = true }).BlockedReason
            .Should().Be("System fields can't change type.");
        FieldTypeConversionMatrix.Check("MultiSelect", "Lookup", CanLookup).BlockedReason
            .Should().Be(FieldTypeConversionMatrix.MultiSelectSourceMessage);
    }

    [Fact]
    public void ToLookup_Blocked_ForAnUnsupportedSource()
    {
        FieldTypeConversionMatrix.Check("Address", "Lookup", CanLookup).IsAllowed.Should().BeFalse();
    }

    [Fact]
    public void TargetList_ForAPlainTextFieldWithNoRelationship_HasNoLookup()
    {
        var targets = GetFieldTypeChangeTargetsQueryHandler.BuildTargets("Text", FieldConversionConstraints.None, Catalog);

        targets.Select(t => t.Code).Should().NotContain("Lookup");
        targets.Select(t => t.Code).Should().Equal(
            FieldTypeConversionMatrix.AllSupportedTypes.Where(c => c is not ("Text" or "Lookup")));
    }

    [Fact]
    public void TargetList_OffersLookup_WhenTheFieldCanBecomeOne()
    {
        var targets = GetFieldTypeChangeTargetsQueryHandler.BuildTargets("Text", CanLookup, Catalog);

        targets.Single(t => t.Code == "Lookup").Kind.Should().Be("ToLookup");
    }

    [Fact]
    public void TargetList_ForAReference_DoesNotListLookup()
    {
        var constraints = new FieldConversionConstraints(Role: RelationshipRole.Reference, ReferenceKeyTypeCode: "Number");

        GetFieldTypeChangeTargetsQueryHandler.BuildTargets("Reference", constraints, Catalog)
            .Select(t => t.Code).Should().NotContain("Lookup");
    }
}
