using FluentAssertions;
using PowerBase.Application.Fields.TypeConversion;

namespace PowerBase.UnitTests.Fields.TypeConversion;

public class FieldTypeConversionMatrixRelationshipTests
{
    private static FieldConversionConstraints Role(RelationshipRole role, string? valueType = null, string? keyType = null, string? blocked = null) =>
        new(Role: role, ValueTypeCode: valueType, ReferenceKeyTypeCode: keyType, RoleBlockedReason: blocked);

    [Fact]
    public void Lookup_ToText_IsComputedToScalar_NoLoss()
    {
        var c = FieldTypeConversionMatrix.Check("Lookup", "Text", Role(RelationshipRole.Lookup, "Text"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ComputedToScalar);
        c.Loss.Should().Be(DataLossLevel.None);
    }

    [Fact]
    public void Lookup_ToNumber_UsesTheLookupsValueType()
    {
        FieldTypeConversionMatrix.Check("Lookup", "Number", Role(RelationshipRole.Lookup, "Text")).Loss.Should().Be(DataLossLevel.Possible);
        FieldTypeConversionMatrix.Check("Lookup", "Number", Role(RelationshipRole.Lookup, "Currency")).Loss.Should().Be(DataLossLevel.None);
    }

    [Fact]
    public void Summary_ToFormula_IsComputedToFormula_Destructive()
    {
        var c = FieldTypeConversionMatrix.Check("Summary", "Formula_Number", Role(RelationshipRole.Summary, "Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ComputedToFormula);
        c.Loss.Should().Be(DataLossLevel.Destructive);
    }

    [Fact]
    public void ReportLink_ToText_IsComputedToScalar()
    {
        var c = FieldTypeConversionMatrix.Check("ReportLink", "Text", Role(RelationshipRole.ReportLink, "Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ComputedToScalar);
    }

    [Theory]
    [InlineData(RelationshipRole.Lookup)]
    [InlineData(RelationshipRole.Summary)]
    public void ComputedField_ToReportLink_IsAllowedDestructive(RelationshipRole role)
    {
        var c = FieldTypeConversionMatrix.Check(role.ToString(), "ReportLink", Role(role, "Text"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ToReportLink);
        c.Loss.Should().Be(DataLossLevel.Destructive);
    }

    [Fact]
    public void ReportLink_ToReportLink_IsBlocked() =>
        FieldTypeConversionMatrix.Check("ReportLink", "ReportLink", Role(RelationshipRole.ReportLink, "Number")).IsAllowed.Should().BeFalse();

    [Fact]
    public void Reference_ToReportLink_IsBlocked() =>
        FieldTypeConversionMatrix.Check("Reference", "ReportLink", Role(RelationshipRole.Reference, keyType: "Number")).IsAllowed.Should().BeFalse();

    [Fact]
    public void Role_BlockedReason_Wins()
    {
        var constraints = Role(RelationshipRole.Lookup, "Text", blocked: "x");
        var c = FieldTypeConversionMatrix.Check("Lookup", "Text", constraints);
        c.IsAllowed.Should().BeFalse();
        c.BlockedReason.Should().Be("x");
        FieldTypeConversionMatrix.GetAllowedTargets("Lookup", constraints).Should().BeEmpty();
    }

    [Fact]
    public void Reference_OffersOnlyItsKeysFormula()
    {
        var targets = FieldTypeConversionMatrix.GetAllowedTargets("Reference", Role(RelationshipRole.Reference, keyType: "Number"));
        targets.Select(t => t.TargetTypeCode).Should().Equal("Formula_Number");
        targets[0].Kind.Should().Be(ConversionKind.ReferenceToFormula);
        targets[0].Loss.Should().Be(DataLossLevel.None);
    }

    [Theory]
    [InlineData("Text", "Formula_Text")]
    [InlineData("Email", "Formula_Text")]
    [InlineData("Currency", "Formula_Number")]
    [InlineData("RecordId", "Formula_Number")]
    [InlineData("Date", "Formula_Date,Formula_DateTime")]
    public void ReferenceFormulaTargets_FollowTheKey(string key, string expectedCsv) =>
        FieldTypeConversionMatrix.ReferenceFormulaTargets(key).Should().Equal(expectedCsv.Split(','));

    [Fact]
    public void Reference_ToRegularType_IsBlocked()
    {
        var c = FieldTypeConversionMatrix.Check("Reference", "Text", Role(RelationshipRole.Reference, keyType: "Number"));
        c.IsAllowed.Should().BeFalse();
        c.BlockedReason.Should().Be("A reference can only become a formula that returns its parent's key.");
    }

    [Theory]
    [InlineData(RelationshipRole.Lookup)]
    [InlineData(RelationshipRole.Summary)]
    [InlineData(RelationshipRole.ReportLink)]
    public void ComputedField_ToFile_IsBlocked(RelationshipRole role)
    {
        var c = FieldTypeConversionMatrix.Check(role.ToString(), "File", Role(role, "Text"));
        c.IsAllowed.Should().BeFalse();
        c.BlockedReason.Should().Be("A lookup, summary or report link can't become a File Attachment field.");
    }

    [Fact]
    public void ComputedKeyField_OnlyKeyEligibleTargets()
    {
        var key = new FieldConversionConstraints(IsRelationshipKey: true, Role: RelationshipRole.Lookup, ValueTypeCode: "Text");
        var email = FieldTypeConversionMatrix.Check("Lookup", "Email", key);
        email.IsAllowed.Should().BeFalse();
        email.BlockedReason.Should().Be("This field is a relationship key; it can only become Text, Numeric, Currency, Percent, Rating or Date.");
        FieldTypeConversionMatrix.Check("Lookup", "ReportLink", key).IsAllowed.Should().BeFalse();
        FieldTypeConversionMatrix.Check("Lookup", "Formula_Text", key).IsAllowed.Should().BeFalse();
        FieldTypeConversionMatrix.Check("Lookup", "Number", key).IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void ComputedUniqueLockedField_OnlyTargetsThatCanBeUnique()
    {
        var locked = new FieldConversionConstraints(IsUniqueLocked: true, Role: RelationshipRole.Summary, ValueTypeCode: "Number");
        var formula = FieldTypeConversionMatrix.Check("Summary", "Formula_Number", locked);
        formula.IsAllowed.Should().BeFalse();
        formula.BlockedReason.Should().Be("This field is a key and must stay unique; a field of this type can't be unique.");
        FieldTypeConversionMatrix.Check("Summary", "ReportLink", locked).IsAllowed.Should().BeFalse();
        FieldTypeConversionMatrix.Check("Summary", "Number", locked).IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void Reference_IgnoresTheKeyChecks() =>
        FieldTypeConversionMatrix.Check("Reference", "Formula_Number",
                new FieldConversionConstraints(IsRelationshipKey: true, IsUniqueLocked: true, Role: RelationshipRole.Reference, ReferenceKeyTypeCode: "Number"))
            .IsAllowed.Should().BeTrue();
}
