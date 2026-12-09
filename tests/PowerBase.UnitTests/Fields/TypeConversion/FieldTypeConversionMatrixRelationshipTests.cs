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
    public void Reference_ToReportLink_IsAllowedAsUnlink() =>
        FieldTypeConversionMatrix.Check("Reference", "ReportLink", Role(RelationshipRole.Reference, keyType: "Number")).Kind
            .Should().Be(ConversionKind.ReferenceUnlink);

    [Fact]
    public void Role_BlockedReason_Wins()
    {
        var constraints = Role(RelationshipRole.Lookup, "Text", blocked: "x");
        var c = FieldTypeConversionMatrix.Check("Lookup", "Text", constraints);
        c.IsAllowed.Should().BeFalse();
        c.BlockedReason.Should().Be("x");
        FieldTypeConversionMatrix.GetAllowedTargets("Lookup", constraints).Should().BeEmpty();
    }

    private static FieldConversionConstraints RefKey(string k) =>
        new FieldConversionConstraints(false, false, false) with { Role = RelationshipRole.Reference, ReferenceKeyTypeCode = k };

    [Fact]
    public void Reference_NumberKey_RegularFittingTarget_IsRetype()
    {
        var c = FieldTypeConversionMatrix.Check("Reference", "Currency", RefKey("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceRetype);
        c.Loss.Should().Be(DataLossLevel.None);
    }

    [Fact]
    public void Reference_NumberKey_FormulaNumber_IsReferenceToFormula()
    {
        var c = FieldTypeConversionMatrix.Check("Reference", "Formula_Number", RefKey("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceToFormula);
        c.Loss.Should().Be(DataLossLevel.Possible);
    }

    [Fact]
    public void Reference_DateKey_Number_IsUnlink()
    {
        var c = FieldTypeConversionMatrix.Check("Reference", "Number", RefKey("Date"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceUnlink);
    }

    [Fact]
    public void Reference_NumberKey_Text_IsUnlink()
    {
        var c = FieldTypeConversionMatrix.Check("Reference", "Text", RefKey("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceUnlink);
        c.Loss.Should().Be(DataLossLevel.Possible);
    }

    [Fact]
    public void Reference_NumberKey_ReportLink_IsUnlink()
    {
        var c = FieldTypeConversionMatrix.Check("Reference", "ReportLink", RefKey("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceUnlink);
    }

    [Fact]
    public void Reference_NumberKey_MultiSelect_IsUnlink()
    {
        var c = FieldTypeConversionMatrix.Check("Reference", "MultiSelect", RefKey("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceUnlink);
    }

    [Fact]
    public void Reference_NumberKey_FormulaText_IsUnlinkToFormula()
    {
        var c = FieldTypeConversionMatrix.Check("Reference", "Formula_Text", RefKey("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceUnlinkToFormula);
        c.Loss.Should().Be(DataLossLevel.Possible);
    }

    private static FieldConversionConstraints Unlinked(string keyType) =>
        new(Role: RelationshipRole.UnlinkedReference, ReferenceKeyTypeCode: keyType);

    [Fact]
    public void Unlinked_NumberKey_Number_IsRelink()
    {
        var c = FieldTypeConversionMatrix.Check("Text", "Number", Unlinked("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceRelink);
    }

    [Fact]
    public void Unlinked_NumberKey_FormulaNumber_IsReferenceToFormula()
    {
        var c = FieldTypeConversionMatrix.Check("Text", "Formula_Number", Unlinked("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceToFormula);
    }

    [Fact]
    public void Unlinked_NumberKey_Date_IsNormalKind()
    {
        var c = FieldTypeConversionMatrix.Check("Text", "Date", Unlinked("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ScalarToScalar);
        FieldTypeConversionMatrix.Check("Text", "Text", Unlinked("Number")).BlockedReason.Should().Be("The field already has this type.");
    }

    // An unlinked reference whose type is Report Link (exact Quickbase: it holds no values, but it can still become any type).
    [Theory]
    [InlineData("Text")]
    [InlineData("Date")]
    [InlineData("MultiSelect")]
    public void UnlinkedReportLink_NonFittingRegularType_IsUnlink_ItStaysUnlinked(string target)
    {
        var c = FieldTypeConversionMatrix.Check("ReportLink", target, Unlinked("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceUnlink);
    }

    [Fact]
    public void UnlinkedReportLink_FittingType_IsRelink()
    {
        var c = FieldTypeConversionMatrix.Check("ReportLink", "Number", Unlinked("Number"));
        c.IsAllowed.Should().BeTrue();
        c.Kind.Should().Be(ConversionKind.ReferenceRelink);
    }

    [Fact]
    public void UnlinkedReportLink_FormulaTypes_FollowTheFormulaRules()
    {
        FieldTypeConversionMatrix.Check("ReportLink", "Formula_Number", Unlinked("Number")).Kind.Should().Be(ConversionKind.ReferenceToFormula);
        FieldTypeConversionMatrix.Check("ReportLink", "Formula_Text", Unlinked("Number")).Kind.Should().Be(ConversionKind.ReferenceUnlinkToFormula);
    }

    private const string KeyBlocked = "This field is a relationship key; it can only become Text, Numeric, Currency, Percent, Rating or Date.";
    private const string UniqueBlocked = "This field is a key and must stay unique; a field of this type can't be unique.";

    [Theory]
    [InlineData("Text", "Number")]            // relink
    [InlineData("Text", "Formula_Number")]    // to a formula that fits the key
    [InlineData("ReportLink", "Number")]
    [InlineData("ReportLink", "Formula_Number")]
    public void Unlinked_RelationshipKey_CantRelinkOrBecomeAFormula(string source, string target)
    {
        var c = new FieldConversionConstraints(IsRelationshipKey: true, Role: RelationshipRole.UnlinkedReference, ReferenceKeyTypeCode: "Number");
        FieldTypeConversionMatrix.Check(source, target, c).BlockedReason.Should().Be(KeyBlocked);
    }

    [Theory]
    [InlineData("Text", "Number")]
    [InlineData("Text", "Formula_Number")]
    [InlineData("ReportLink", "Number")]
    [InlineData("ReportLink", "Formula_Number")]
    public void Unlinked_UniqueLocked_CantRelinkOrBecomeAFormula(string source, string target)
    {
        var c = new FieldConversionConstraints(IsUniqueLocked: true, Role: RelationshipRole.UnlinkedReference, ReferenceKeyTypeCode: "Number");
        FieldTypeConversionMatrix.Check(source, target, c).BlockedReason.Should().Be(UniqueBlocked);
    }

    [Fact]
    public void UnlinkedReportLink_KeyOrUniqueLocked_OnlyKeyEligibleOrUniqueCapableTypes()
    {
        var key = new FieldConversionConstraints(IsRelationshipKey: true, Role: RelationshipRole.UnlinkedReference, ReferenceKeyTypeCode: "Number");
        FieldTypeConversionMatrix.Check("ReportLink", "Date", key).IsAllowed.Should().BeTrue();
        FieldTypeConversionMatrix.Check("ReportLink", "TextMultiLine", key).BlockedReason.Should().Be(KeyBlocked);
        var unique = new FieldConversionConstraints(IsUniqueLocked: true, Role: RelationshipRole.UnlinkedReference, ReferenceKeyTypeCode: "Number");
        FieldTypeConversionMatrix.Check("ReportLink", "Text", unique).IsAllowed.Should().BeTrue();
        FieldTypeConversionMatrix.Check("ReportLink", "File", unique).BlockedReason.Should().Be(UniqueBlocked);
    }

    [Fact]
    public void UnlinkedReportLink_ToReportLink_IsAlreadyThatType()
    {
        FieldTypeConversionMatrix.Check("ReportLink", "ReportLink", Unlinked("Number")).BlockedReason
            .Should().Be("The field already has this type.");
    }

    [Theory]
    [InlineData(RelationshipRole.None)]
    [InlineData(RelationshipRole.Reference)]
    [InlineData(RelationshipRole.UnlinkedReference)]
    public void MultiSelectSource_AnyTarget_IsBlocked(RelationshipRole role)
    {
        var constraints = new FieldConversionConstraints(Role: role, ReferenceKeyTypeCode: "Text");
        foreach (var target in FieldTypeConversionMatrix.AllSupportedTypes)
            FieldTypeConversionMatrix.Check("MultiSelect", target, constraints).BlockedReason
                .Should().Be("You can't change the type of a Multi-select Text field", target);
    }

    [Fact]
    public void Reference_AllTargets_AreListed()
    {
        var targets = FieldTypeConversionMatrix.SupportedScalarTypes
            .Concat(FieldTypeConversionMatrix.SupportedFormulaTypes)
            .Append("ReportLink");
        foreach (var key in new[] { "Number", "Date", "Text" })
            foreach (var target in targets)
            {
                var c = FieldTypeConversionMatrix.Check("Reference", target, RefKey(key));
                (c.IsAllowed ? c.Kind != null : !string.IsNullOrEmpty(c.BlockedReason)).Should().BeTrue($"{key} -> {target}");
            }
    }

    [Fact]
    public void Reference_NumberKey_AllowedTargets_AreEveryType_FittingOnesKeepTheLink()
    {
        var allowed = FieldTypeConversionMatrix.GetAllowedTargets("Reference", RefKey("Number"));
        allowed.Select(t => t.TargetTypeCode).Should().BeEquivalentTo(FieldTypeConversionMatrix.AllSupportedTypes.Where(t => t is not ("Reference" or "Lookup")));
        allowed.Where(t => t.Kind is ConversionKind.ReferenceRetype or ConversionKind.ReferenceToFormula).Select(t => t.TargetTypeCode)
            .Should().BeEquivalentTo("Number", "Currency", "Percent", "Rating", "Formula_Number");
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
