using FluentAssertions;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import.Qbl;

/// <summary>A Quickbase table's "default report": the default columns are the fields flagged "add to all new reports"; the table's
/// <c>DefaultReportSettings</c> carries the default dynamic filters, quick search and sort. The converter hands them to the importer so the
/// "Default report" page shows the same as Quickbase instead of every field.</summary>
public class QblDefaultReportSettingsTests
{
    private static QblConversionResult Convert(string yaml) => QblToPblConverter.Convert(QblSerializer.Deserialize(yaml));

    private static string Table(string defaultReportSettings, string extraFields = "") => $"""
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Tasks:
                Type: QB::Table
                Properties:
        {defaultReportSettings}
                  Name: Tasks
                Fields:
                  $Field_Record_ID:
                    Type: QB::Field::RecordID
                    Id: 3
                    Properties:
                      Label: Record ID#
                      AddToAllNewReports: true
                  $Field_Task_Name:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Task Name
                      AddToAllNewReports: true
                  $Field_Notes:
                    Type: QB::Field::Text
                    Id: 7
                    Properties:
                      Label: Notes
                      AddToAllNewReports: false
                  $Field_Status:
                    Type: QB::Field::Text
                    Id: 8
                    Properties:
                      Label: Status
                      AddToAllNewReports: true
                  $Field_Owner:
                    Type: QB::Field::Text
                    Id: 9
                    Properties:
                      Label: Owner
        {extraFields}
        """;

    private const string Settings = """
                  DefaultReportSettings:
                    DefaultFilters:
                      DynamicFields:
                        - !Ref
                          Field: $Field_Status
                        - !Ref
                          Field: $Field_Owner
                      AllowQuickSearch: false
                    DefaultSortOrder:
                      SortOrder: Descending
                      TargetField: !Ref
                        Field: $Field_Task_Name
        """;

    [Fact]
    public void Convert_DefaultColumns_AreTheFieldsFlaggedAddToAllNewReports_InFileOrder_IncludingSystemFields()
    {
        var settings = Convert(Table(Settings)).Document.Tables[0].DefaultReportSettings;

        settings.Should().NotBeNull();
        settings!.ColumnFieldNames.Should().Equal("Record ID#", "Task Name", "Status");
    }

    [Fact]
    public void Convert_DefaultDynamicFiltersQuickSearchAndSort_ComeFromTheTablesDefaultReportSettings()
    {
        var settings = Convert(Table(Settings)).Document.Tables[0].DefaultReportSettings!;

        settings.DynamicFilterType.Should().Be("Custom");
        settings.DynamicFilterFieldNames.Should().Equal("Status", "Owner");
        settings.AllowQuickSearch.Should().BeFalse();
        settings.SortFieldName.Should().Be("Task Name");
        settings.SortDescending.Should().BeTrue();
    }

    [Fact]
    public void Convert_EmptyDynamicFieldsList_MeansNoDynamicFilters()
    {
        var yaml = """
                  DefaultReportSettings:
                    DefaultFilters:
                      DynamicFields: []
                      AllowQuickSearch: true
        """;

        var settings = Convert(Table(yaml)).Document.Tables[0].DefaultReportSettings!;

        settings.DynamicFilterType.Should().Be("None");
        settings.DynamicFilterFieldNames.Should().BeEmpty();
        settings.AllowQuickSearch.Should().BeTrue();
    }

    [Fact]
    public void Convert_DynamicFieldsDefault_IsPowerBasesAutomaticDynamicFilters()
    {
        var yaml = """
                  DefaultReportSettings:
                    DefaultFilters:
                      DynamicFields: Default
                      AllowQuickSearch: true
        """;

        var settings = Convert(Table(yaml)).Document.Tables[0].DefaultReportSettings!;

        settings.DynamicFilterType.Should().Be("Default");
        settings.DynamicFilterFieldNames.Should().BeEmpty();
    }

    [Fact]
    public void Convert_SortOnADeletedField_LeavesNoSort()
    {
        var yaml = """
                  DefaultReportSettings:
                    DefaultSortOrder:
                      SortOrder: Ascending
                      TargetField: !BadRef "Referenced resource does not exist."
        """;

        var settings = Convert(Table(yaml)).Document.Tables[0].DefaultReportSettings!;

        settings.SortFieldName.Should().BeNull();
    }

    [Fact]
    public void Convert_DynamicFilterOnAFieldThatWasNotConverted_IsReportedAndLeftOut()
    {
        var yaml = """
                  DefaultReportSettings:
                    DefaultFilters:
                      DynamicFields:
                        - !Ref
                          Field: $Field_Status
                        - !Ref
                          Field: $Field_Gone
        """;

        var result = Convert(Table(yaml));

        result.Document.Tables[0].DefaultReportSettings!.DynamicFilterFieldNames.Should().Equal("Status");
        result.Issues.Should().Contain(i => i.Code == "QBL_DEFAULT_DYNAMIC_FILTER_UNAVAILABLE");
    }

    [Fact]
    public void Convert_NoFieldFlaggedAndNoSettings_LeavesPowerBaseDefaults()
    {
        var yaml = Table("").Replace("AddToAllNewReports: true", "AddToAllNewReports: false");

        Convert(yaml).Document.Tables[0].DefaultReportSettings.Should().BeNull();
    }

    [Fact]
    public void Convert_TableHomePageSettings_RoleBased_MapsEveryoneAndRoleReportRefs()
    {
        var yaml = """
            Version: '0.12'
            Resources:
              $App_Test:
                Type: QB::Application
                Properties:
                  Name: Test App
                Roles:
                  $Role_Viewer:
                    Type: QB::Application::Role
                    Properties:
                      Name: Viewer
                  $Role_DSS:
                    Type: QB::Application::Role
                    Properties:
                      Name: DSS
                Tables:
                  $Table_Sessions:
                    Type: QB::Table
                    Properties:
                      Name: Sessions
                      TableHomePageSettings:
                        HomepageView: BasedOnRole
                        RoleViews:
                          Everyone:
                            View: !Ref
                              Report: $Report_List_All_Open
                          $Role_Viewer:
                            View: None
                          $Role_DSS:
                            View: !Ref
                              Report: $Report_DSS_View
                    Fields:
                      $Field_Record_ID:
                        Type: QB::Field::RecordID
                        Id: 3
                        Properties:
                          Label: Record ID#
                    Reports:
                      $Report_DSS_View:
                        Type: QB::Report::Table
                        Properties:
                          Name: DSS View
                          Columns: Default
                      $Report_List_All_Open:
                        Type: QB::Report::Table
                        Properties:
                          Name: List All Open
                          Columns: Default
            """;

        var result = Convert(yaml);
        var home = result.Document.Tables[0].HomePageSettings;

        home.Should().NotBeNull();
        home!.Mode.Should().Be("RoleBased");
        home.EveryoneReportRef.Should().Be("$Table_Sessions::$Report_List_All_Open");
        home.RoleReportRefs.Should().ContainKey("$Role_DSS").WhoseValue.Should().Be("$Table_Sessions::$Report_DSS_View");
        home.RoleReportRefs.Should().NotContainKey("$Role_Viewer");
        result.Issues.Should().NotContain(i => i.Code == "QBL_HOMEPAGE_REPORT_UNAVAILABLE");
    }

    [Fact]
    public void Convert_TableHomePageSettings_SameForEveryone_MapsEveryoneReportRefOnly()
    {
        var yaml = """
            Version: '0.12'
            Resources:
              $App_Test:
                Type: QB::Application
                Properties:
                  Name: Test App
                Tables:
                  $Table_Tasks:
                    Type: QB::Table
                    Properties:
                      Name: Tasks
                      TableHomePageSettings:
                        HomepageView: SameForEveryone
                        RoleViews:
                          Everyone:
                            View: !Ref
                              Report: $Report_Open_Tasks
                          $Role_DSS:
                            View: !Ref
                              Report: $Report_DSS_View
                    Fields:
                      $Field_Record_ID:
                        Type: QB::Field::RecordID
                        Id: 3
                        Properties:
                          Label: Record ID#
                    Reports:
                      $Report_Open_Tasks:
                        Type: QB::Report::Table
                        Properties:
                          Name: Open Tasks
                          Columns: Default
                      $Report_DSS_View:
                        Type: QB::Report::Table
                        Properties:
                          Name: DSS View
                          Columns: Default
            """;

        var home = Convert(yaml).Document.Tables[0].HomePageSettings;

        home.Should().NotBeNull();
        home!.Mode.Should().Be("Everyone");
        home.EveryoneReportRef.Should().Be("$Table_Tasks::$Report_Open_Tasks");
        home.RoleReportRefs.Should().BeEmpty();
    }

    [Fact]
    public void Convert_TableReportOnDefaultColumns_IsMarkedDefault_AndOneWithItsOwnList_IsMarkedCustom()
    {
        var yaml = """
            Version: '0.12'
            Resources:
              $App_Test:
                Type: QB::Application
                Properties:
                  Name: Test App
                Tables:
                  $Table_Tasks:
                    Type: QB::Table
                    Properties:
                      Name: Tasks
                    Fields:
                      $Field_Record_ID:
                        Type: QB::Field::RecordID
                        Id: 3
                        Properties:
                          Label: Record ID#
                          AddToAllNewReports: true
                      $Field_Task_Name:
                        Type: QB::Field::Text
                        Id: 6
                        Properties:
                          Label: Task Name
                          AddToAllNewReports: false
                    Reports:
                      $Report_List_All:
                        Type: QB::Report::Table
                        Id: 1
                        Properties:
                          Name: List All
                          Columns: Default
                      $Report_Embedded:
                        Type: QB::Report::Table
                        Id: 3
                        Properties:
                          Name: Embedded
                          Columns: []
                      $Report_Names:
                        Type: QB::Report::Table
                        Id: 2
                        Properties:
                          Name: Names
                          Columns:
                            - !Ref
                              Field: $Field_Task_Name
            """;

        var result = Convert(yaml);
        var reports = result.Document.Tables[0].Reports;

        // Quickbase "Custom columns" with none picked stays Custom (as its settings page shows) and is reported.
        var embedded = reports.Single(r => r.Name == "Embedded");
        embedded.ColumnsMode.Should().Be("Custom");
        embedded.Columns.Should().BeEmpty();
        result.Issues.Should().Contain(i => i.Code == "QBL_REPORT_CUSTOM_COLUMNS_EMPTY");

        var listAll = reports.Single(r => r.Name == "List All");
        listAll.ColumnsMode.Should().Be("Default");
        listAll.Columns.Should().BeEmpty();

        var names = reports.Single(r => r.Name == "Names");
        names.ColumnsMode.Should().Be("Custom");
        names.Columns.Should().Equal("Task Name");
    }
}
