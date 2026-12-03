using System.Text.Json.Nodes;
using FluentAssertions;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Fields.TypeConversion;

public class FieldTypeChangeSettingsTests
{
    private static AppField Field(string type, string? settings = null, string? defaultValue = null) =>
        new() { Id = 1, Fid = 6, Name = "f", Label = "Field", TypeCode = type, Settings = settings, DefaultValue = defaultValue };

    [Fact]
    public void Build_FormulaToFormula_KeepsExpressionOnly()
    {
        var settings = FieldTypeChangeSettings.Build(
            Field("Formula_Text", "{\"expression\":\"[fid_6|Name] & \\\" - \\\"\",\"displayBold\":true}"), "Formula_Number", ConversionKind.FormulaToFormula);

        var obj = JsonNode.Parse(settings!)!.AsObject();
        obj["expression"]!.GetValue<string>().Should().Be("[fid_6|Name] & \" - \"");
        obj.ContainsKey("displayBold").Should().BeFalse();
    }

    [Fact]
    public void Build_FormulaToFormulaUrl_UsesTemplate() =>
        FieldTypeChangeSettings.Build(Field("Formula_Text", "{\"expression\":\"\\\"x\\\"\"}"), "Formula_Url", ConversionKind.FormulaToFormula)
            .Should().Be("{\"template\":\"\\u0022x\\u0022\"}");

    [Fact]
    public void Build_ScalarToFormula_StartsEmptyNeverRestoresOldExpression() =>
        FieldTypeChangeSettings.Build(Field("Text", "{\"expression\":\"old\"}"), "Formula_Text", ConversionKind.ScalarToFormula).Should().BeNull();

    [Fact]
    public void Build_NumericFamily_DisplayAsFollowsNewTypeAndKeepsOthers()
    {
        var settings = FieldTypeChangeSettings.Build(Field("Number", "{\"decimals\":2,\"displayAs\":\"Number\"}"), "Currency", ConversionKind.NumericFamily);

        var obj = JsonNode.Parse(settings!)!.AsObject();
        obj["displayAs"]!.GetValue<string>().Should().Be("Currency");
        obj["decimals"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public void Build_SingleSelect_ChoicesAsOptions() =>
        FieldTypeChangeSettings.Build(Field("Text"), "SingleSelect", ConversionKind.ScalarToScalar, ["a", "b"])
            .Should().Be("{\"options\":[\"a\",\"b\"]}");

    [Fact]
    public void Build_MultiSelect_StoresChoices() =>
        FieldTypeChangeSettings.Build(Field("Text"), "MultiSelect", ConversionKind.ScalarToScalar, ["Red", "Green"])
            .Should().Be("{\"options\":[\"Red\",\"Green\"]}");

    [Fact]
    public void Build_OtherScalar_DefaultSettings() =>
        FieldTypeChangeSettings.Build(Field("Text", "{\"displayBold\":true}"), "Date", ConversionKind.ScalarToScalar).Should().BeNull();

    [Theory]
    [InlineData("Text", "abc12", "Number", "12")]
    [InlineData("Number", "12.5", "Text", "12.5")]
    [InlineData("Text", "x", "Number", null)]
    [InlineData("Text", "10-02-2026", "Date", null)]      // non text/numeric defaults are cleared
    [InlineData("Text", "abc", "Formula_Text", null)]
    public void BuildDefaultValue_ConvertsTextAndNumericOnly(string from, string dflt, string to, string? expected) =>
        FieldTypeChangeSettings.BuildDefaultValue(Field(from, defaultValue: dflt), to, FieldValueConversionContext.Default).Should().Be(expected);

    [Fact]
    public void Build_ComputedToScalar_DropsRelationshipSettings()
    {
        const string lookup = "{\"relationshipId\":9,\"referenceFid\":6,\"sourceTableId\":2,\"sourceFid\":10,\"resultTypeCode\":\"Text\"}";
        FieldTypeChangeSettings.Build(Field("Lookup", lookup), "Text", ConversionKind.ComputedToScalar).Should().BeNull();
        FieldTypeChangeSettings.Build(Field("Summary", "{\"relationshipId\":9,\"function\":\"Count\"}"), "Number", ConversionKind.ComputedToScalar).Should().BeNull();
        FieldTypeChangeSettings.Build(Field("ReportLink", "{\"relationshipId\":9,\"sourceFid\":8}"), "Text", ConversionKind.ComputedToScalar).Should().BeNull();

        var select = JsonNode.Parse(FieldTypeChangeSettings.Build(Field("Lookup", lookup), "SingleSelect", ConversionKind.ComputedToScalar, ["A"])!)!.AsObject();
        select.Select(p => p.Key).Should().Equal("options");
    }

    [Fact]
    public void Build_ComputedToFormula_StartsEmpty() =>
        FieldTypeChangeSettings.Build(Field("Lookup", "{\"relationshipId\":9,\"sourceFid\":10}"), "Formula_Text", ConversionKind.ComputedToFormula).Should().BeNull();

    [Fact]
    public void BuildDefaultValue_ComputedSource_HasNoDefaultToCarry() =>
        FieldTypeChangeSettings.BuildDefaultValue(Field("Lookup", defaultValue: "x"), "Text", FieldValueConversionContext.Default).Should().BeNull();

    [Fact]
    public void Build_ToReportLink_WritesTheAppTableFieldsAndLinkText_AsReportLinkSettings()
    {
        var app = Guid.NewGuid();
        var table = Guid.NewGuid();
        var json = FieldTypeChangeSettings.Build(Field("Text"), "ReportLink", ConversionKind.ToReportLink,
            reportLinkTarget: new ReportLinkTargetDto(table, 6, 8), targetAppPublicId: app)!;

        // Same camelCase shape the relationship-created Report Link is serialized in (RelationshipFieldFactory.Serialize).
        var s = System.Text.Json.JsonSerializer.Deserialize<PowerBase.Domain.FieldSettings.ReportLinkSettings>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase })!;
        s.TargetAppPublicId.Should().Be(app.ToString());
        s.TargetTablePublicId.Should().Be(table.ToString());
        s.TargetFid.Should().Be(6);
        s.SourceFid.Should().Be(8);
        s.LinkText.Should().Be("Field");
        JsonNode.Parse(json)!.AsObject().Select(p => p.Key)
            .Should().Equal("targetAppPublicId", "targetTablePublicId", "targetFid", "sourceFid", "linkText");
    }

    [Fact]
    public void ReportLinkLinkText_FallsBackToTheFieldName()
    {
        var unlabeled = new AppField { Id = 1, Fid = 6, Name = "orders_link", Label = null, TypeCode = "Text" };
        var json = FieldTypeChangeSettings.Build(unlabeled, "ReportLink", ConversionKind.ToReportLink,
            reportLinkTarget: new ReportLinkTargetDto(Guid.NewGuid(), 6, null), targetAppPublicId: Guid.NewGuid())!;
        JsonNode.Parse(json)!["linkText"]!.GetValue<string>().Should().Be("orders_link");
    }
}
