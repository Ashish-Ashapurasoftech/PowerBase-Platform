using FluentAssertions;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using PowerBase.Application.Import.Services;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>CFTSS mismatch report, Tables &amp; fields: DSS (Supervision) and DSS (Training) are keyed on DSP ID, their Reference to DSS.
/// The key is a relationship's field, so the import sets it after relationships are created (first pass leaves it out).</summary>
public class ReferenceKeyImportTests
{
    private const string Yaml = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_DSS:
                Type: QB::Table
                Properties:
                  Name: DSS
                Fields:
                  $Field_Name:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Name
                Relationships:
                  $Relationship_to_Supervision:
                    Type: QB::Relationship::Parent
              $Table_DSS_Supervision:
                Type: QB::Table
                Properties:
                  Name: DSS (Supervision)
                  KeyField: !Ref
                    Field: $Field_DSP_ID
                Fields:
                  $Field_DSP_ID:
                    Type: QB::Field::Reference
                    Id: 6
                    Properties:
                      Label: DSP ID
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Supervision
                Relationships:
                  $Relationship_to_Supervision:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_DSS
                        Relationship: $Relationship_to_Supervision
              $Table_Notes:
                Type: QB::Table
                Properties:
                  Name: Notes
                  KeyField: !Ref
                    Field: $Field_Code
                Fields:
                  $Field_Code:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Code
        """;

    [Fact]
    public void Convert_TableKeyedOnItsReference_IsSetAfterRelationships_OtherKeysFirst()
    {
        var document = QblToPblConverter.Convert(QblSerializer.Deserialize(Yaml)).Document;
        var supervision = document.Tables.Single(t => t.Name == "DSS (Supervision)");
        var notes = document.Tables.Single(t => t.Name == "Notes");

        supervision.KeyFieldName.Should().Be("DSP ID");
        PblSettingsApplier.IsReferenceKey(document, supervision).Should().BeTrue();
        notes.KeyFieldName.Should().Be("Code");
        PblSettingsApplier.IsReferenceKey(document, notes).Should().BeFalse();
    }
}
