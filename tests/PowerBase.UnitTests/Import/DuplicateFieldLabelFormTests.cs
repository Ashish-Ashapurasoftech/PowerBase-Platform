using FluentAssertions;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>CFTSS mismatch report, Forms: Sessions has two fields labelled "Goals And Objectives" (lookup 392, report link 553). PowerBase
/// finds fields by name, so every form asking for the lookup got the report link. The report link is now numbered.</summary>
public class DuplicateFieldLabelFormTests
{
    private const string Yaml = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Clients:
                Type: QB::Table
                Properties:
                  Name: Clients
                Fields:
                  $Field_Goals_And_Objectives:
                    Type: QB::Field::Text
                    Id: 106
                    Properties:
                      Label: Goals And Objectives
                Relationships:
                  $Relationship_to_Sessions:
                    Type: QB::Relationship::Parent
              $Table_Objectives:
                Type: QB::Table
                Properties:
                  Name: Objectives
                Fields:
                  $Field_Related_Service_Plan:
                    Type: QB::Field::Text
                    Id: 14
                    Properties:
                      Label: Related Service Plan
              $Table_Sessions:
                Type: QB::Table
                Properties:
                  Name: Sessions
                Fields:
                  $Field_Related_Client:
                    Type: QB::Field::Reference
                    Id: 14
                    Properties:
                      Label: Related Client
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Sessions
                  $Field_Service_Plan:
                    Type: QB::Field::Text
                    Id: 840
                    Properties:
                      Label: Service Plan
                  $Field_Goals_And_Objectives_1:
                    Type: QB::Field::ReportLink
                    Id: 553
                    Properties:
                      Label: Goals And Objectives
                      LinkText: Goals And Objective records
                      FieldRelationship:
                        Source: !Ref
                          Field: $Field_Service_Plan
                        Target: !Ref
                          Table: $Table_Objectives
                          Field: $Field_Related_Service_Plan
                  $Field_Goals_And_Objectives:
                    Type: QB::Field::Lookup
                    Id: 392
                    Properties:
                      Label: Goals And Objectives
                      Lookup:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Sessions
                        TargetField: !Ref
                          Table: $Table_Clients
                          Field: $Field_Goals_And_Objectives
                Relationships:
                  $Relationship_to_Sessions:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_Clients
                        Relationship: $Relationship_to_Sessions
                Forms:
                  Resources:
                    $FormV2_Main_Form:
                      Type: QB::FormV2
                      Properties:
                        Name: Main Form
                      Pages:
                        $FormV2Page_1:
                          Type: QB::FormV2::Page
                          Properties:
                            Name: Page
                          Sections:
                            $FormV2Section_1:
                              Type: QB::FormV2::Section
                              Properties:
                                Title: Goals
                              Columns:
                                $FormV2Column_1:
                                  Type: QB::FormV2::Column
                                  Elements:
                                    $FormV2Element_Lookup:
                                      Type: QB::FormV2::Element::Field
                                      Properties:
                                        LabelMode: Default
                                        Field: !Ref
                                          Field: $Field_Goals_And_Objectives
                                    $FormV2Element_Link:
                                      Type: QB::FormV2::Element::Field
                                      Properties:
                                        LabelMode: Default
                                        Field: !Ref
                                          Field: $Field_Goals_And_Objectives_1
        """;

    private static QblConversionResult Convert() => QblToPblConverter.Convert(QblSerializer.Deserialize(Yaml));

    [Fact]
    public void Convert_ReportLinkWithTheLabelOfALookup_IsNumberedAndTheLookupKeepsItsName()
    {
        var result = Convert();
        var sessions = result.Document.Tables.Single(t => t.Name == "Sessions");

        result.Document.Relationships.Single().Lookups.Should().ContainSingle(l => l.Name == "Goals And Objectives" && l.SourceId == 392);
        sessions.ReportLinks.Should().ContainSingle().Which.Should()
            .Match<PblStandaloneReportLink>(l => l.Label == "Goals And Objectives (2)" && l.SourceId == 553);
        result.Issues.Should().ContainSingle(i => i.Code == "QBL_DUPLICATE_FIELD_NAME" && i.Message.Contains("'Goals And Objectives (2)'"));
    }

    [Fact]
    public void Convert_FormAskingForTheLookup_GetsTheLookupAndTheReportLinkElementStillFindsItsLink()
    {
        var elements = Convert().Document.Forms.Single().Sections.SelectMany(s => s.Blocks).SelectMany(b => b.Elements).ToList();

        elements.Single(e => e.LogicalRef.EndsWith("$FormV2Element_Lookup")).FieldName.Should().Be("Goals And Objectives");
        // A report link element is tied to its target, not to a name, so numbering it does not move it.
        elements.Single(e => e.LogicalRef.EndsWith("$FormV2Element_Link")).Should()
            .Match<PblFormElement>(e => e.FieldName == null && e.ReportLinkChildTableRef == "$Table_Objectives");
    }

    [Fact]
    public void Convert_ReportLinkWithAFreeLabel_IsNotRenamed()
    {
        var result = QblToPblConverter.Convert(QblSerializer.Deserialize(
            System.Text.RegularExpressions.Regex.Replace(Yaml, @"Label: Goals And Objectives(\s+LinkText)", "Label: Objective records$1")));

        result.Document.Tables.Single(t => t.Name == "Sessions").ReportLinks.Single().Label.Should().Be("Objective records");
        result.Issues.Should().NotContain(i => i.Code == "QBL_DUPLICATE_FIELD_NAME");
    }
}
