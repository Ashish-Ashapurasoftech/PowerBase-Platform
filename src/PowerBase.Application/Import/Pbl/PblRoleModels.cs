namespace PowerBase.Application.Import.Pbl;

/// <summary>
/// A custom app role. Cross-cutting, so lives as a top-level list on <see cref="PblDocument"/>,
/// matching <see cref="PblRelationship"/>/<see cref="PblForm"/>. Default roles
/// (Administrator/Participant/Viewer) aren't modeled here — <c>CreateAppCommandHandler</c>
/// already seeds those for every new app; this only covers additional custom roles a QBL
/// export defines.
/// </summary>
public sealed class PblRole
{
    public string LogicalRef { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsDefault { get; set; }

    /// <summary>Source "Manage users" — maps to users:manage + users:invite.</summary>
    public bool ManageUsers { get; set; }

    /// <summary>Source "Edit app" — maps to the app-design permission bundle.</summary>
    public bool EditApp { get; set; }

    /// <summary>Source "Disable access" — the role gets no permissions at all.</summary>
    public bool DisableAccess { get; set; }

    /// <summary>Source "Restrict access to new tables" — tables created later default to no access for this role.</summary>
    public bool RestrictAccessToNewTables { get; set; }

    public List<PblTablePermission> TablePermissions { get; set; } = [];

    /// <summary>What the role's "User interface" settings hide (app menu items, table buttons). UI only, never access. Null = nothing hidden.</summary>
    public PblRoleUi? Ui { get; set; }
}

/// <summary>A role's "User interface" settings: maps onto PowerBase's RoleUiSettings. Every flag hides something; false = shown.</summary>
public sealed class PblRoleUi
{
    public bool HideAppAndTableSettings { get; set; }
    public bool HideUsers { get; set; }
    public bool HideSearch { get; set; }
    public bool HidePersonalSettingsLink { get; set; }

    /// <summary>Per-table switches; only tables that hide something.</summary>
    public List<PblRoleTableUi> Tables { get; set; } = [];

    public bool HidesAnything => HideAppAndTableSettings || HideUsers || HideSearch || HidePersonalSettingsLink || Tables.Any(t => t.HidesAnything);
}

public sealed class PblRoleTableUi
{
    /// <summary>A <see cref="PblTable.LogicalRef"/>.</summary>
    public string TableRef { get; set; } = string.Empty;
    public bool HideInTableBar { get; set; }
    public bool HideAdd { get; set; }
    public bool HideImportExport { get; set; }
    public bool HideSaveAsSpreadsheet { get; set; }
    public bool HideMultiRecord { get; set; }

    public bool HidesAnything => HideInTableBar || HideAdd || HideImportExport || HideSaveAsSpreadsheet || HideMultiRecord;
}

public sealed class PblTablePermission
{
    /// <summary>A <see cref="PblTable.LogicalRef"/>.</summary>
    public string TableRef { get; set; } = string.Empty;

    /// <summary>One of PowerBase's RecordScopes: None, OwnRecords, AllRecords.</summary>
    public string ViewScope { get; set; } = "AllRecords";
    public string ModifyScope { get; set; } = "None";
    public bool CanAdd { get; set; }
    public bool CanDelete { get; set; }
    public bool CanSaveSharedReports { get; set; }
    public bool CanEditFieldProperties { get; set; }

    /// <summary>FullAccess or CustomAccess — gates whether FieldPermissions is consulted.</summary>
    public string FieldAccessLevel { get; set; } = "FullAccess";

    /// <summary>Which records the role sees (translated source criteria). Null = no row filter.</summary>
    public PblFilterGroup? RecordFilter { get; set; }

    /// <summary>Which records the role may edit or delete when that differs from the ones it can see (Quickbase "modify" custom rule).
    /// Only meaningful with <see cref="ModifyScope"/> "AllRecords"; null = modify everything the role can see.</summary>
    public PblFilterGroup? ModifyRecordFilter { get; set; }

    /// <summary>Real QBL exports carry no field-level permission data (confirmed against a
    /// real sample — every RolePermissions block found was on a Table or Report, never a
    /// Field); this stays empty for QBL-sourced imports and exists for hand-authored PBL.</summary>
    public List<PblFieldPermission> FieldPermissions { get; set; } = [];
}

public sealed class PblFieldPermission
{
    /// <summary>A <see cref="PblField.Name"/> on the permission's table.</summary>
    public string FieldName { get; set; } = string.Empty;

    /// <summary>View, Modify, or None.</summary>
    public string Access { get; set; } = "Modify";

    /// <summary>Set for a report-link field: its source field id (kept as the PowerBase Fid), so the right link is found even when
    /// another field carries the same label.</summary>
    public int? ReportLinkSourceId { get; set; }
}
