using FluentAssertions;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import.Qbl;

/// <summary>A Quickbase role's field access on a report-link field ("Task records" View-only for a role) is carried, found by the link's
/// field id — a report link is created by the relationship, not listed among the table's ordinary fields.</summary>
public class QblReportLinkFieldPermissionTests
{
    private static QblConversionResult Convert(string yaml) => QblToPblConverter.Convert(QblSerializer.Deserialize(yaml));

    private const string App = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Roles:
              $Role_Rep:
                Type: QB::Application::Role
                Properties:
                  Name: Rep
            Tables:
              $Table_Projects:
                Type: QB::Table
                Properties:
                  Name: Projects
                  RolePermissions:
                    $Role_Rep:
                      CanAddRecords: true
                      CanViewRecords:
                        When: Always
                      CanModifyRecords:
                        When: Always
                Fields:
                  $Field_Record_ID:
                    Type: QB::Field::RecordID
                    Id: 3
                  $Field_Project_Name:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Project Name
                      RolePermissions:
                        $Role_Rep: View
                  $Field_Task_Records:
                    Type: QB::Field::ReportLink
                    Id: 22
                    Properties:
                      Label: Task records
                      RolePermissions:
                        $Role_Rep: View
                      FieldRelationship:
                        Source: !Ref
                          Field: $Field_Record_ID
                        Target: !Ref
                          Table: $Table_Tasks
                          Field: $Field_Project
                Relationships:
                  $Relationship_to_Projects_1:
                    Type: QB::Relationship::Parent
              $Table_Tasks:
                Type: QB::Table
                Properties:
                  Name: Tasks
                Fields:
                  $Field_Title:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Title
                  $Field_Project:
                    Type: QB::Field::Reference
                    Id: 8
                    Properties:
                      Label: Project
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Projects
                Relationships:
                  $Relationship_to_Projects:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_Projects
                        Relationship: $Relationship_to_Projects_1
        """;

    [Fact]
    public void ReportLinkFieldAccess_IsCarriedWithTheLinksFieldId()
    {
        var result = Convert(App);
        var perm = result.Document.Roles.Single(r => r.Name == "Rep").TablePermissions.Single(p => p.TableRef.Contains("Projects"));

        perm.FieldAccessLevel.Should().Be("CustomAccess");
        perm.FieldPermissions.Should().ContainSingle(f => f.FieldName == "Project Name" && f.Access == "View" && f.ReportLinkSourceId == null);
        var link = perm.FieldPermissions.Should().ContainSingle(f => f.ReportLinkSourceId != null).Subject;
        link.ReportLinkSourceId.Should().Be(22);
        link.Access.Should().Be("View");
        link.FieldName.Should().Be(result.Document.Relationships.Single().ReportLink!.Label);
    }

    [Fact]
    public void ReportLinkFieldAccess_PassesValidation()
    {
        var validation = new PblValidator().Validate(Convert(App).Document);

        validation.Issues.Should().NotContain(i => i.Code == "UNKNOWN_FIELD_PERMISSION_FIELD");
        validation.IsValid.Should().BeTrue();
    }
}
