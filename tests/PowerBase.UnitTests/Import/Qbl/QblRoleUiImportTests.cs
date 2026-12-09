using FluentAssertions;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using PowerBase.Application.Import.Services;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Import.Qbl;

/// <summary>A Quickbase role's "User interface" settings (AppUI / TableUI) are carried onto PowerBase's role UI settings: the "All Tables"
/// row applies to every table on top of each table's own row.</summary>
public class QblRoleUiImportTests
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
              $Role_DSP:
                Type: QB::Application::Role
                Properties:
                  Name: DSP
                  AppUI:
                    HideSettings: true
                    HideUsers: false
                    HideSearch: true
                    HideHelp: true
                  TableUI:
                    Global:
                      HideInBar: false
                      HideNewRecord: false
                      HideGridEdit: true
                      HidePersonalSettings: true
                    $Table_Things:
                      HideInBar: true
                      HideNewRecord: true
                      HideImportExport: true
                      HideSaveSpreadsheet: true
                    $Table_Gone:
                      HideInBar: true
              $Role_Clerk:
                Type: QB::Application::Role
                Properties:
                  Name: Clerk
                  AppUI:
                    HideSearch: false
                  TableUI:
                    Global:
                      HideNewRecord: false
            Tables:
              $Table_Things:
                Type: QB::Table
                Properties:
                  Name: Things
                Fields:
                  $Field_Record_ID:
                    Type: QB::Field::RecordID
                    Id: 3
              $Table_Others:
                Type: QB::Table
                Properties:
                  Name: Others
                Fields:
                  $Field_Record_ID:
                    Type: QB::Field::RecordID
                    Id: 3
        """;

    private static PblRole Role(string name) => Convert(App).Document!.Roles.Single(r => r.Name == name);

    [Fact]
    public void AppMenuSwitches_AreCarried()
    {
        var ui = Role("DSP").Ui!;

        ui.HideAppAndTableSettings.Should().BeTrue();
        ui.HideSearch.Should().BeTrue();
        ui.HideUsers.Should().BeFalse();
        ui.HidePersonalSettingsLink.Should().BeTrue();
    }

    [Fact]
    public void TableRow_IsGlobalOrOwnRow()
    {
        var tables = Role("DSP").Ui!.Tables.ToDictionary(t => t.TableRef);

        tables.Keys.Should().BeEquivalentTo("$Table_Things", "$Table_Others");

        var things = tables["$Table_Things"];
        things.HideInTableBar.Should().BeTrue();
        things.HideAdd.Should().BeTrue();
        things.HideImportExport.Should().BeTrue();
        things.HideSaveAsSpreadsheet.Should().BeTrue();
        things.HideMultiRecord.Should().BeTrue();

        var others = tables["$Table_Others"];
        others.HideMultiRecord.Should().BeTrue();
        others.HideInTableBar.Should().BeFalse();
        others.HideAdd.Should().BeFalse();
    }

    [Fact]
    public void RoleThatHidesNothing_HasNoUiSettings()
    {
        Role("Clerk").Ui.Should().BeNull();
    }

    [Fact]
    public void ToRoleUiSettings_MapsTableRefsToCreatedTables_AndDropsMissingOnes()
    {
        var thingsId = Guid.NewGuid();
        var ui = new PblRoleUi
        {
            HideSearch = true,
            Tables =
            [
                new PblRoleTableUi { TableRef = "$Table_Things", HideInTableBar = true, HideMultiRecord = true },
                new PblRoleTableUi { TableRef = "$Table_NotCreated", HideAdd = true },
            ],
        };
        var tableNameByRef = new Dictionary<string, string> { ["$Table_Things"] = "Things", ["$Table_NotCreated"] = "Missing" };
        var tableByName = new Dictionary<string, AppTable>(StringComparer.OrdinalIgnoreCase) { ["Things"] = new AppTable { PublicId = thingsId, Name = "Things" } };

        var settings = PblPermissionsApplier.ToRoleUiSettings(ui, tableNameByRef, tableByName);

        settings.HideSearch.Should().BeTrue();
        settings.Tables.Should().ContainSingle().Which.Should().Be(new PowerBase.Application.Apps.RoleUi.RoleUiTableSettings(thingsId, HideInTableBar: true, HideMultiRecord: true));
    }
}
