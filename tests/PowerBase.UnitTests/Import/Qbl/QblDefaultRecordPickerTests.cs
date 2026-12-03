using FluentAssertions;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import.Qbl;

/// <summary>Quickbase's "Default" record picker is not written to the export (<c>DefaultRecordPicker: Default</c>); Quickbase then shows the
/// table's first three ordinary fields by field id (CARES "File Log Types": File Log Type, Send Email, Related File Log Type). The converter
/// sets the same three, so the picker does not depend on the order PowerBase creates fields in.</summary>
public class QblDefaultRecordPickerTests
{
    private static QblConversionResult Convert(string yaml) => QblToPblConverter.Convert(QblSerializer.Deserialize(yaml));

    private static string App(string picker) => $"""
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Parents:
                Type: QB::Table
                Properties:
                  Name: Parents
                Fields:
                  $Field_Title:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Title
                Relationships:
                  $Relationship_to_Log_Types_2:
                    Type: QB::Relationship::Parent
              $Table_Log_Types:
                Type: QB::Table
                Properties:
                  Name: Log Types
        {picker}
                Fields:
                  $Field_Related_Parent:
                    Type: QB::Field::Reference
                    Id: 16
                    Properties:
                      Label: Related Parent
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Log_Types_1
                  $Field_Send_Email:
                    Type: QB::Field::Checkbox
                    Id: 13
                    Properties:
                      Label: Send Email
                  $Field_Record_ID:
                    Type: QB::Field::RecordID
                    Id: 3
                    Properties:
                      Label: Record ID#
                  $Field_Date_Created:
                    Type: QB::Field::DateCreated
                    Id: 1
                    Properties:
                      Label: Date Created
                  $Field_Add_Log:
                    Type: QB::Field::URL::Formula
                    Id: 8
                    Properties:
                      Label: Add Log
                      Formula: '"https://example.com"'
                  $Field_Log_Type:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Log Type
                  $Field_Notes:
                    Type: QB::Field::Text
                    Id: 20
                    Properties:
                      Label: Notes
                Relationships:
                  $Relationship_to_Log_Types_1:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_Parents
                        Relationship: $Relationship_to_Log_Types_2
        """;

    private static List<string> Picker(QblConversionResult result) =>
        result.Document.Tables.Single(t => t.Name == "Log Types").RecordPickerFieldNames;

    [Fact]
    public void Convert_DefaultPicker_IsTheFirstThreeOrdinaryFieldsByFieldId()
    {
        var result = Convert(App("          DefaultRecordPicker: Default"));
        var reference = result.Document.Relationships.Should().ContainSingle().Subject;

        Picker(result).Should().Equal("Log Type", "Send Email", reference.ReferenceFieldLabel ?? "Related Parent");
    }

    [Fact]
    public void Convert_ChosenPicker_IsKeptAsChosen()
    {
        var result = Convert(App("          DefaultRecordPicker:\n            - !Ref\n              Field: $Field_Notes"));

        Picker(result).Should().Equal("Notes");
    }

    [Fact]
    public void Convert_NoPickerSetting_LeavesPowerBasesDefault()
    {
        Picker(Convert(App(""))).Should().BeEmpty();
    }
}
