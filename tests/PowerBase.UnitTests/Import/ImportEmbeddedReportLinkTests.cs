using FluentAssertions;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>Embedded report elements on a form: the report link that picks their records, or none at all.</summary>
public class ImportEmbeddedReportLinkTests
{
    // Clients' "Goals records" matches Client ID with Goals' plain-text "Related Client" (Goals is a connected table in Quickbase): a report
    // link with no relationship behind it. The Main Form shows the Goals report twice, once through that link and once unfiltered.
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
                  $Field_Client_ID:
                    Type: QB::Field::Text
                    Properties:
                      Label: Client ID
                  $Field_Goals_records:
                    Type: QB::Field::ReportLink
                    Properties:
                      Label: Goals records
                      LinkText: Goals In Client records
                      FieldRelationship:
                        Source: !Ref
                          Field: $Field_Client_ID
                        Target: !Ref
                          Table: $Table_Goals
                          Field: $Field_Related_Client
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
                            Name: Client's Goals
                          Sections:
                            $FormV2Section_1:
                              Type: QB::FormV2::Section
                              Properties:
                                Title: Goals
                              Columns:
                                $FormV2Column_1:
                                  Type: QB::FormV2::Column
                                  Elements:
                                    $FormV2Element_Linked:
                                      Type: QB::FormV2::Element::Report
                                      Properties:
                                        LabelMode: Default
                                        ModesToShowIn:
                                          - Edit
                                          - View
                                        Report: !Ref
                                          Table: $Table_Goals
                                          Report: $Report_Embedded_for_Clients
                                        ReportLinkField: !Ref
                                          Field: $Field_Goals_records
                                    $FormV2Element_All:
                                      Type: QB::FormV2::Element::Report
                                      Properties:
                                        LabelMode: Default
                                        ModesToShowIn:
                                          - Edit
                                          - View
                                        Report: !Ref
                                          Table: $Table_Goals
                                          Report: $Report_Embedded_for_Clients
                                    $FormV2Element_Lost:
                                      Type: QB::FormV2::Element::Report
                                      Properties:
                                        LabelMode: Default
                                        Report: !Ref
                                          Table: $Table_Goals
                                          Report: $Report_Embedded_for_Clients
                                        ReportLinkField: !BadRef "Referenced field was deleted"
              $Table_Goals:
                Type: QB::Table
                Properties:
                  Name: Goals
                Fields:
                  $Field_Related_Client:
                    Type: QB::Field::Text
                    Properties:
                      Label: Related Client
                  $Field_Goal_Label:
                    Type: QB::Field::Text
                    Properties:
                      Label: Goal Label
                Reports:
                  $Report_Embedded_for_Clients:
                    Type: QB::Report::Table
                    Properties:
                      Name: Embedded for Clients
        """;

    private static List<PblFormElement> ReportElements()
    {
        var document = QblToPblConverter.Convert(QblSerializer.Deserialize(Yaml)).Document;
        return document.Forms.Single().Sections.SelectMany(s => s.Blocks).SelectMany(b => b.Elements).Where(e => e.ElementType == "Report").ToList();
    }

    [Fact]
    public void AReportFilteredByAStandaloneReportLink_KeepsThatLink()
    {
        var linked = ReportElements().Single(e => e.LogicalRef.EndsWith("$FormV2Element_Linked"));

        (linked.EmbeddedReportUnfiltered, linked.EmbeddedReportLinkRef, linked.EmbeddedReportLinkName)
            .Should().Be((false, "$Table_Clients::$Field_Goals_records", "Goals records"));
        linked.EmbeddedReportTableRef.Should().Be("$Table_Goals");
    }

    [Fact]
    public void AReportWithNoReportLink_IsImportedUnfiltered()
    {
        var all = ReportElements().Single(e => e.LogicalRef.EndsWith("$FormV2Element_All"));

        (all.EmbeddedReportUnfiltered, all.EmbeddedReportLinkRef, all.EmbeddedReportLinkName).Should().Be((true, (string?)null, (string?)null));
        all.EmbeddedReportRef.Should().NotBeNull();
    }

    [Fact]
    public void AReportWhoseLinkQuickbaseLost_IsImportedUnfiltered()
    {
        // !BadRef "Referenced field was deleted": Quickbase shows such an element as "Do not filter for related records".
        var lost = ReportElements().Single(e => e.LogicalRef.EndsWith("$FormV2Element_Lost"));

        (lost.EmbeddedReportUnfiltered, lost.EmbeddedReportLinkRef).Should().Be((true, (string?)null));
    }
}
