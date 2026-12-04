using FluentAssertions;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>A checkbox grouped with a small initials box (CFTSS Supervision Notes, "Main Form Multiple Selection"): the box has a custom label
/// left empty and a width of 25px. Quickbase shows it with no label, about 115px wide.</summary>
public class ImportFormElementLabelWidthTests
{
    private const string Yaml = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Sessions:
                Type: QB::Table
                Properties:
                  Name: Sessions
                Fields:
                  $Field_Discussed:
                    Type: QB::Field::Checkbox
                    Properties:
                      Label: Discussed high risk case
                  $Field_Initials:
                    Type: QB::Field::Text
                    Properties:
                      Label: Supervisor Initials for high risk
                  $Field_Notes:
                    Type: QB::Field::Text
                    Properties:
                      Label: Notes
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
                            Name: Page 1
                          Sections:
                            $FormV2Section_1:
                              Type: QB::FormV2::Section
                              Properties:
                                Title: S1
                              Columns:
                                $FormV2Column_1:
                                  Type: QB::FormV2::Column
                                  Elements:
                                    $FormV2Element_Group:
                                      Type: QB::FormV2::Element::Group
                                      Elements:
                                        $FormV2Element_Check:
                                          Type: QB::FormV2::Element::Field
                                          Properties:
                                            LabelMode: Default
                                            Field: !Ref
                                              Field: $Field_Discussed
                                            Width: 25px
                                        $FormV2Element_Initials:
                                          Type: QB::FormV2::Element::Field
                                          Properties:
                                            LabelMode: Custom
                                            LabelOverride:
                                            Field: !Ref
                                              Field: $Field_Initials
                                            Width: 25px
                                    $FormV2Element_Notes:
                                      Type: QB::FormV2::Element::Field
                                      Properties:
                                        LabelMode: Custom
                                        LabelOverride: My notes
                                        Field: !Ref
                                          Field: $Field_Notes
                                        Width: 30%
        """;

    private static PblFormElement Element(string suffix) =>
        QblToPblConverter.Convert(QblSerializer.Deserialize(Yaml)).Document.Forms.Single()
            .Sections.SelectMany(s => s.Blocks).SelectMany(b => b.Elements).Single(e => e.LogicalRef.EndsWith(suffix));

    [Fact]
    public void ACustomLabelLeftEmpty_IsHidden_AndOneWithTextStaysCustom()
    {
        Element("$FormV2Element_Initials").LabelMode.Should().Be("Hide");
        var notes = Element("$FormV2Element_Notes");
        (notes.LabelMode, notes.CustomLabel).Should().Be(("Custom", "My notes"));
    }

    [Fact]
    public void ATinyPixelWidth_GetsQuickbasesMinimum_ButACheckboxAndAPercentKeepTheirs()
    {
        var initials = Element("$FormV2Element_Initials");
        (initials.ContentWidthValue, initials.ContentWidthUnit, initials.WidthValue).Should().Be((115, "px", 115));

        var check = Element("$FormV2Element_Check");
        (check.ContentWidthValue, check.WidthValue).Should().Be((25, 25));

        var notes = Element("$FormV2Element_Notes");
        (notes.ContentWidthValue, notes.ContentWidthUnit).Should().Be((30, "%"));
    }
}
