using PowerBase.Application.Import.Pbl;

namespace PowerBase.Application.Import.Qbl;

/// <summary>
/// Carries a Quickbase role's "User interface" settings (AppUI / TableUI) onto PowerBase's role UI settings. UI only: what a role may read
/// or write is the table permissions' job. Quickbase's "All Tables" row (TableUI.Global) applies to every table on top of each table's own
/// row, so a table hides a button when either row hides it. Switches PowerBase has no equivalent for are reported by
/// <see cref="QblUnmappedSettings.ForRole"/>. Pure — no I/O.
/// </summary>
public static class QblRoleUiMapper
{
    /// <summary>The role's UI settings over the converted tables; null when the role hides nothing PowerBase can hide.</summary>
    public static PblRoleUi? Map(QblResourceNode role, IReadOnlyCollection<string> tableRefs)
    {
        var appUi = role.Properties.GetValueOrDefault("AppUI");
        var tableUi = role.Properties.GetValueOrDefault("TableUI");
        var global = QblUnmappedSettings.Block(tableUi, "Global");

        var ui = new PblRoleUi
        {
            HideAppAndTableSettings = QblUnmappedSettings.SwitchOn(appUi, "HideSettings"),
            HideUsers = QblUnmappedSettings.SwitchOn(appUi, "HideUsers"),
            HideSearch = QblUnmappedSettings.SwitchOn(appUi, "HideSearch"),
            HidePersonalSettingsLink = QblUnmappedSettings.SwitchOn(global, "HidePersonalSettings"),
        };

        var known = new HashSet<string>(tableRefs, StringComparer.Ordinal);
        var ownRows = QblUnmappedSettings.Entries(tableUi)
            .Where(e => e.Key != "Global" && known.Contains(e.Key))
            .ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);

        foreach (var tableRef in tableRefs)
        {
            var own = ownRows.GetValueOrDefault(tableRef);
            bool Hidden(string key) => QblUnmappedSettings.SwitchOn(global, key) || QblUnmappedSettings.SwitchOn(own, key);

            var row = new PblRoleTableUi
            {
                TableRef = tableRef,
                HideInTableBar = Hidden("HideInBar"),
                HideAdd = Hidden("HideNewRecord"),
                HideImportExport = Hidden("HideImportExport"),
                HideSaveAsSpreadsheet = Hidden("HideSaveSpreadsheet"),
                HideMultiRecord = Hidden("HideGridEdit"),
            };
            if (row.HidesAnything) ui.Tables.Add(row);
        }

        return ui.HidesAnything ? ui : null;
    }
}
