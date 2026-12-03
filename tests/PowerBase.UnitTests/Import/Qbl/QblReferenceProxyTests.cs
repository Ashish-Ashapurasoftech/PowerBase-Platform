using FluentAssertions;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import.Qbl;

/// <summary>A Reference's "Proxy field" (Quickbase <c>Reference: Proxy</c>) is the child field that acts as the parent picker on forms.
/// The converter carries it by name, so the import does not fall back to PowerBase's default (the relationship's first lookup).</summary>
public class QblReferenceProxyTests
{
    private static QblConversionResult Convert(string yaml) => QblToPblConverter.Convert(QblSerializer.Deserialize(yaml));

    private static string App(string proxy) => $"""
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_File_Types:
                Type: QB::Table
                Properties:
                  Name: File Types
                Fields:
                  $Field_Implementation_Type:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Implementation Type
                  $Field_File_Type:
                    Type: QB::Field::Text
                    Id: 7
                    Properties:
                      Label: File Type
                Relationships:
                  $Relationship_to_File_Fields_2:
                    Type: QB::Relationship::Parent
              $Table_File_Fields:
                Type: QB::Table
                Properties:
                  Name: File Fields
                Fields:
                  $Field_Related_File_Type:
                    Type: QB::Field::Reference
                    Id: 12
                    Properties:
                      Label: Related File Type
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_File_Fields_1
        {proxy}
                  $Field_Implementation_Type:
                    Type: QB::Field::Lookup
                    Id: 27
                    Properties:
                      Label: Implementation Type
                      Lookup:
                        Relationship: !Ref
                          Relationship: $Relationship_to_File_Fields_1
                        TargetField: !Ref
                          Table: $Table_File_Types
                          Field: $Field_Implementation_Type
                  $Field_File_Type:
                    Type: QB::Field::Lookup
                    Id: 13
                    Properties:
                      Label: File Type
                      Lookup:
                        Relationship: !Ref
                          Relationship: $Relationship_to_File_Fields_1
                        TargetField: !Ref
                          Table: $Table_File_Types
                          Field: $Field_File_Type
                Relationships:
                  $Relationship_to_File_Fields_1:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_File_Types
                        Relationship: $Relationship_to_File_Fields_2
        """;

    private const string FileTypeProxy = """
                        Proxy: !Ref
                          Field: $Field_File_Type
        """;

    [Fact]
    public void Convert_ReferenceProxy_IsTheSourcesOwn_NotTheFirstLookup()
    {
        var rel = Convert(App(FileTypeProxy)).Document.Relationships.Should().ContainSingle().Subject;

        rel.Lookups.Select(l => l.Name).Should().Contain(["Implementation Type", "File Type"]);
        rel.ProxyFieldName.Should().Be("File Type");
    }

    [Fact]
    public void Convert_ReferenceWithoutProxy_LeavesPowerBasesDefault()
    {
        var rel = Convert(App("")).Document.Relationships.Should().ContainSingle().Subject;

        rel.ProxyFieldName.Should().BeNull();
    }
}
