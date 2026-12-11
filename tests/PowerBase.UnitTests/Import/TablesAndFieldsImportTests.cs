using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Formulas;
using PowerBase.Application.Import.Commands.ImportAppFromPbl;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula.Types;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>CFTSS mismatch report, Tables &amp; fields: unique formula fields, a formula over "Min of a summary of dates", and a Quickbase
/// lookup used as a relationship's reference (Connection Imports › CurrentUser - User).</summary>
public class TablesAndFieldsImportTests
{
    private const string App = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_User_Settings:
                Type: QB::Table
                Properties:
                  Name: User Settings
                Fields:
                  $Field_User:
                    Type: QB::Field::User
                    Id: 6
                    Properties:
                      Label: User
                Relationships:
                  $Relationship_to_Imports:
                    Type: QB::Relationship::Parent
                  $Relationship_to_Imports_2:
                    Type: QB::Relationship::Parent
              $Table_Imports:
                Type: QB::Table
                Properties:
                  Name: Imports
                Fields:
                  $Field_DuplicateDetector:
                    Type: QB::Field::Text::Formula
                    Id: 9
                    Properties:
                      Label: DuplicateDetector
                      IsUnique: true
                      Formula: |-
                        ToText([Record ID#])
                  $Field_Plain_Formula:
                    Type: QB::Field::Text::Formula
                    Id: 10
                    Properties:
                      Label: Plain Formula
                      IsUnique: false
                      Formula: |-
                        "x"
                  $Field_CurrentUser:
                    Type: QB::Field::Reference
                    Id: 11
                    Properties:
                      Label: CurrentUser
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Imports
                        DisplayType: QB::Field::User::Formula
                      Formula: |-
                        User()
                  $Field_CurrentUser_User:
                    Type: QB::Field::Reference
                    Id: 15
                    Properties:
                      Label: CurrentUser - User
                      Comments: The current user's own settings
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Imports_2
                        DisplayAsLinkToParent: true
                        DisplayType: QB::Field::User
                        Lookup:
                          Relationship: !Ref
                            Relationship: $Relationship_to_Imports
                          TargetField: !Ref
                            Table: $Table_User_Settings
                            Field: $Field_User
                Relationships:
                  $Relationship_to_Imports:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_User_Settings
                        Relationship: $Relationship_to_Imports
                  $Relationship_to_Imports_2:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_User_Settings
                        Relationship: $Relationship_to_Imports_2
        """;

    private static QblConversionResult ConvertResult() => QblToPblConverter.Convert(QblSerializer.Deserialize(App));

    private static PblDocument Convert() => ConvertResult().Document;

    // ── 1. Unique formula fields ──

    [Fact]
    public void Convert_UniqueFormulaField_KeepsUnique()
    {
        var fields = Convert().Tables.Single(t => t.Name == "Imports").Fields;

        fields.Single(f => f.Name == "DuplicateDetector").Should().Match<PblField>(f => f.TypeCode == "Formula" && f.IsUnique == true);
        fields.Single(f => f.Name == "Plain Formula").IsUnique.Should().NotBe(true);
    }

    // ── 2. Formula over Min of a summary ──

    [Fact]
    public void FieldType_MinOfASummaryOfDates_IsTheSavedResultType()
    {
        // CFTSS Clients › "First Unsigned Session (Approval Date)": Min of a Sessions summary that is itself Max of a Date Created.
        var settings = JsonSerializer.Serialize(new SummarySettings { Function = "Min", TargetFid = 685, TargetTypeCode = "Summary", ResultTypeCode = "DateTime" },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        FormulaTypeMap.FieldType("Summary", settings).Should().Be(FormulaType.DateTime);
    }

    [Theory]
    [InlineData("Count", null, null, FormulaType.Number)]
    [InlineData("Min", "Date", null, FormulaType.Date)]
    [InlineData("Min", "Summary", null, FormulaType.Number)]   // nothing saved to tell: as before
    [InlineData("Sum", "Currency", "Currency", FormulaType.Number)]
    public void FieldType_Summary_WithoutOrWithMatchingResultType_IsUnchanged(string function, string? targetType, string? resultType, FormulaType expected)
    {
        var settings = JsonSerializer.Serialize(new SummarySettings { Function = function, TargetTypeCode = targetType, ResultTypeCode = resultType },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        FormulaTypeMap.FieldType("Summary", settings).Should().Be(expected);
    }

    // ── 3. Lookup used as a reference ──

    [Fact]
    public void Convert_ReferenceThatIsALookup_BecomesALookupOfItsRelationshipAndTheOtherRelationshipIsBuiltOnIt()
    {
        var doc = Convert();
        var throughCurrentUser = doc.Relationships.Single(r => r.ReferenceFieldName == "CurrentUser");
        var builtOnLookup = doc.Relationships.Single(r => r.ReferenceLookupName is not null);

        throughCurrentUser.Lookups.Should().ContainSingle(l => l.Name == "CurrentUser - User").Which
            .Should().Match<PblLookupField>(l => l.SourceFieldName == "User" && l.SourceId == 15 && l.Description == "The current user's own settings");

        builtOnLookup.ReferenceLookupName.Should().Be("CurrentUser - User");
        builtOnLookup.ReferenceFieldName.Should().Be("CurrentUser - User (reference)");
        builtOnLookup.ReferenceFieldSourceId.Should().BeNull("number 15 belongs to the lookup");
        builtOnLookup.ReferenceFieldDescription.Should().BeNull("the comment went to the lookup");
    }

    [Fact]
    public void Convert_ReferenceThatIsALookup_NoDuplicateNameError()
    {
        var result = ConvertResult();

        result.Issues.Should().NotContain(i => i.Code == "QBL_DUPLICATE_FIELD_NAME" || i.Severity == PblIssueSeverity.Error);
        new PblValidator().Validate(result.Document).IsValid.Should().BeTrue();
    }

    private static PblRelationship Owner(string? formula) => new()
    {
        LogicalRef = "$Imports::r1", ChildTableRef = "$Table_Imports", ParentTableRef = "$Table_User_Settings", ReferenceFieldName = "CurrentUser",
        ReferenceFormula = formula, Lookups = [new PblLookupField { Name = "CurrentUser - User", SourceFieldName = "User" }],
    };

    private static PblRelationship BuiltOnLookup() => new()
    {
        LogicalRef = "$Imports::r2", ChildTableRef = "$Table_Imports", ParentTableRef = "$Table_User_Settings",
        ReferenceFieldName = "CurrentUser - User (reference)", ReferenceLookupName = "CurrentUser - User",
    };

    private static readonly AppField[] ChildFields =
    [
        new() { Fid = 11, Label = "CurrentUser", TypeCode = "Reference" },
        new() { Fid = 15, Label = "CurrentUser - User", TypeCode = "Lookup" },
    ];

    [Fact]
    public void ReferenceLookupFor_LookupThroughAPickedReference_UsesTheLookup()
    {
        var rel = BuiltOnLookup();

        ImportAppFromPblCommandHandler.ReferenceLookupFor(rel, [Owner(null), rel], ChildFields).Should().Be(((int?)15, (string?)null));
    }

    [Fact]
    public void ReferenceLookupFor_LookupThroughACalculatedReference_FallsBackToAPickedReferenceAndSaysWhy()
    {
        // CFTSS: CurrentUser is User(), so PowerBase cannot decide a parent from a lookup through it.
        var rel = BuiltOnLookup();

        var (fid, note) = ImportAppFromPblCommandHandler.ReferenceLookupFor(rel, [Owner("User()"), rel], ChildFields);

        fid.Should().BeNull();
        note.Should().Contain("User()").And.Contain("'CurrentUser - User (reference)'");
    }

    [Fact]
    public void ReferenceLookupFor_LookupNotCreated_FallsBackAndSaysWhy()
    {
        var rel = BuiltOnLookup();

        var (fid, note) = ImportAppFromPblCommandHandler.ReferenceLookupFor(rel, [Owner(null), rel], [ChildFields[0]]);

        fid.Should().BeNull();
        note.Should().Contain("was not created");
    }

    [Fact]
    public void ReferenceLookupFor_NormalRelationship_NothingToDo() =>
        ImportAppFromPblCommandHandler.ReferenceLookupFor(Owner(null), [Owner(null)], ChildFields).Should().Be(((int?)null, (string?)null));
}
