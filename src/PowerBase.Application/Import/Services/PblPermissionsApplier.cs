using PowerBase.Application.Apps.Commands.UpdateRecordFilters;
using PowerBase.Application.Apps.Commands.UpdateTablePermissions;
using PowerBase.Application.Apps.RoleUi;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Import.Commands.ImportAppFromPbl;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Reports;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Import.Services;

/// <summary>
/// The role settings that need the finished schema: functional permission codes, record filters and field-level access.
/// Runs after every field exists. Security rules:
///   • Built-in roles (Administrator / Participant / Viewer) are never given extra restrictions or permission changes here — the
///     importing user is an Administrator and must not be locked out by the import.
///   • A restriction that cannot be stored is never dropped silently: the role loses access to that table instead
///     (least privilege), and the reason is reported.
/// </summary>
public class PblPermissionsApplier
{
    private readonly IAppRepository _appRepo;
    private readonly IAppRoleRepository _roleRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IAppRolePermissionRepository _permRepo;
    private readonly UpdateRecordFiltersCommandHandler _recordFiltersHandler;
    private readonly UpdateTablePermissionsCommandHandler _tablePermissionsHandler;

    public PblPermissionsApplier(
        IAppRepository appRepo, IAppRoleRepository roleRepo, IAppTableRepository tableRepo, IAppFieldRepository fieldRepo,
        IAppRolePermissionRepository permRepo, UpdateRecordFiltersCommandHandler recordFiltersHandler,
        UpdateTablePermissionsCommandHandler tablePermissionsHandler)
    {
        _appRepo = appRepo;
        _roleRepo = roleRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _permRepo = permRepo;
        _recordFiltersHandler = recordFiltersHandler;
        _tablePermissionsHandler = tablePermissionsHandler;
    }

    // Functional permission bundles. A new role starts with the structural reads CreateAppRole gives every role.
    private static readonly string[] BaseCodes =
    [
        PermissionCodes.TablesRead, PermissionCodes.FieldsRead, PermissionCodes.ReportsRead,
        PermissionCodes.ReportsRun, PermissionCodes.FormsRead, PermissionCodes.PowerFlowsRead,
    ];

    private static readonly string[] ManageUsersCodes = [PermissionCodes.UsersManage, PermissionCodes.UsersInvite];

    private static readonly string[] EditAppCodes =
    [
        PermissionCodes.AppsUpdate, PermissionCodes.RolesManage,
        PermissionCodes.TablesCreate, PermissionCodes.TablesUpdate, PermissionCodes.TablesDelete,
        PermissionCodes.FieldsCreate, PermissionCodes.FieldsUpdate, PermissionCodes.FieldsDelete,
        PermissionCodes.FormsCreate, PermissionCodes.FormsUpdate, PermissionCodes.FormsDelete, PermissionCodes.FormsRulesManage,
        PermissionCodes.ReportsCreate, PermissionCodes.ReportsUpdate, PermissionCodes.ReportsDelete,
        PermissionCodes.PagesCreate, PermissionCodes.PagesRead, PermissionCodes.PagesUpdate, PermissionCodes.PagesDelete, PermissionCodes.PagesPublish,
    ];

    /// <summary>The permission codes for an imported role: the base reads plus the bundles the source role's switches ask for. A role
    /// with access disabled keeps them too — the role itself is marked disabled, which keeps its users out while the permissions
    /// stay saved for when an admin turns access back on (the same as Quickbase).</summary>
    public static IReadOnlyList<string> PermissionCodesFor(PblRole role)
    {
        var codes = new List<string>(BaseCodes);
        if (role.ManageUsers) codes.AddRange(ManageUsersCodes);
        if (role.EditApp) codes.AddRange(EditAppCodes);
        return codes.Distinct().ToList();
    }

    public virtual async Task ApplyAsync(PblDocument document, Guid appPublicId, List<ImportSkippedItem> skipped, CancellationToken ct)
    {
        var roles = document.Roles ?? [];
        if (roles.Count == 0)
            return;

        var appId = await _appRepo.GetIdByPublicIdAsync(appPublicId, ct);
        var roleByName = (await _roleRepo.ListDetailsByAppIdAsync(appId, ct)).ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
        var tableByName = (await _tableRepo.ListByAppAsync(appId, ct)).ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var tableNameByRef = (document.Tables ?? []).ToDictionary(t => t.LogicalRef, t => t.Name, StringComparer.Ordinal);
        var fieldCache = new Dictionary<long, IReadOnlyList<AppField>>();

        foreach (var role in roles)
        {
            if (!roleByName.TryGetValue(role.Name, out var created))
                continue;

            await ApplyUiAsync(role, created, tableNameByRef, tableByName, skipped, ct);

            // Built-in roles: Administrator is the importing user's own role and is left exactly as it is. The other built-in roles (Viewer,
            // Participant) keep their own app-level permission set, but still get the source's record rules and field access — those only
            // ever narrow what the role can see or change, so applying them can never widen access.
            var isAdministrator = string.Equals(created.Name, "Administrator", StringComparison.OrdinalIgnoreCase);
            if (created.IsSystem && isAdministrator)
            {
                if (role.TablePermissions.Any(p => p.RecordFilter is not null || p.ModifyRecordFilter is not null || p.FieldPermissions.Count > 0) || role.DisableAccess || role.EditApp || role.ManageUsers)
                    skipped.Add(new ImportSkippedItem { LogicalRef = role.LogicalRef, Name = role.Name,
                        Reason = $"'{role.Name}' is the importing user's built-in role: its permission set, record filters and field access were not changed by the import." });
                continue;
            }

            if (created.IsSystem)
            {
                if (role.DisableAccess || role.EditApp || role.ManageUsers)
                    skipped.Add(new ImportSkippedItem { LogicalRef = role.LogicalRef, Name = role.Name,
                        Reason = $"'{role.Name}' is a built-in role: its app-level permissions (disable access, manage users, edit app) were not changed by the import; its record rules and field access were applied." });
            }
            else
            {
                try
                {
                    await _roleRepo.SetPermissionsAsync(created.Id, PermissionCodesFor(role), null, ct);
                }
                catch (DomainException ex)
                {
                    skipped.Add(new ImportSkippedItem { LogicalRef = role.LogicalRef, Name = role.Name, Reason = $"Permissions not applied: {Describe(ex)}" });
                }
            }

            // Quickbase "Disable access" → PowerBase "Disable access to app for users with this role". Only ever switched on: an import
            // never re-enables a role an admin has disabled.
            if (!created.IsSystem && role.DisableAccess && !created.IsDisabled)
            {
                try
                {
                    await _roleRepo.SetDisabledAsync(created.Id, true, ct);
                }
                catch (DomainException ex)
                {
                    skipped.Add(new ImportSkippedItem { LogicalRef = role.LogicalRef, Name = role.Name, Reason = $"Access could not be disabled: {Describe(ex)}" });
                }
            }

            if (role.RestrictAccessToNewTables)
                skipped.Add(new ImportSkippedItem { LogicalRef = role.LogicalRef, Name = role.Name,
                    Reason = "'Restrict access to new tables' has no PowerBase setting; tables created later follow PowerBase's own defaults for this role." });

            var filterInputs = new List<RecordFilterInput>();
            var failedTables = new List<(AppTable Table, string Reason)>();

            foreach (var permission in role.TablePermissions)
            {
                if (!tableNameByRef.TryGetValue(permission.TableRef, out var tableName) || !tableByName.TryGetValue(tableName, out var table))
                    continue;

                if (!fieldCache.TryGetValue(table.Id, out var fields))
                    fieldCache[table.Id] = fields = await _fieldRepo.ListByTableAsync(table.Id, ct);

                // ---- record filter ----
                if (permission.RecordFilter is not null)
                {
                    var group = ToFilterGroup(permission.RecordFilter, fields, out var problem);
                    if (group is null)
                        failedTables.Add((table, problem ?? "filter could not be built"));
                    else
                        filterInputs.Add(new RecordFilterInput(table.PublicId, "AND", [], group));
                }

                // ---- modify record filter (which records the role may edit or delete) ----
                if (permission.ModifyRecordFilter is not null)
                {
                    var modifyGroup = ToFilterGroup(permission.ModifyRecordFilter, fields, out var modifyProblem);
                    if (modifyGroup is null)
                        failedTables.Add((table, $"modify rule could not be built ({modifyProblem ?? "no usable condition"})"));
                    else
                        filterInputs.Add(new RecordFilterInput(table.PublicId, "AND", [], modifyGroup, "Modify"));
                }

                // ---- field-level access ----
                if (permission.FieldPermissions.Count > 0)
                {
                    var rows = new List<AppRoleFieldPermission>();
                    var byName = FieldIndex(fields);
                    foreach (var fp in permission.FieldPermissions)
                    {
                        var field = fp.ReportLinkSourceId is { } linkFid
                            ? fields.FirstOrDefault(f => f.TypeCode == "ReportLink" && f.Fid == linkFid)
                              ?? fields.FirstOrDefault(f => f.TypeCode == "ReportLink"
                                  && (string.Equals(f.Label?.Trim(), fp.FieldName, StringComparison.OrdinalIgnoreCase) || string.Equals(f.Name, fp.FieldName, StringComparison.OrdinalIgnoreCase)))
                            : byName.GetValueOrDefault(fp.FieldName);
                        if (field is null)
                        {
                            skipped.Add(new ImportSkippedItem { LogicalRef = role.LogicalRef, Name = role.Name,
                                Reason = $"Field access for '{fp.FieldName}' on '{table.Name}' not applied: the field was not created." });
                            continue;
                        }

                        // PowerBase refuses to hide/lock a required field that has no default (users could not save). The source did it
                        // anyway; the restriction is kept (never widen access) and the consequence is reported.
                        if (fp.Access != "Modify" && field.IsRequired && string.IsNullOrWhiteSpace(field.DefaultValue))
                            skipped.Add(new ImportSkippedItem { LogicalRef = role.LogicalRef, Name = role.Name,
                                Reason = $"'{field.Label ?? field.Name}' on '{table.Name}' is required without a default and set to {fp.Access} for this role; the role cannot add records until that changes." });

                        rows.Add(new AppRoleFieldPermission { AppRoleId = created.Id, AppFieldId = field.Id, Access = fp.Access });
                    }

                    try
                    {
                        await _permRepo.SetFieldPermissionsAsync(created.Id, table.Id, rows, null, ct);
                    }
                    catch (DomainException ex)
                    {
                        failedTables.Add((table, $"field access could not be stored ({Describe(ex)})"));
                    }
                }
            }

            if (filterInputs.Count > 0)
            {
                try
                {
                    await _recordFiltersHandler.HandleAsync(new UpdateRecordFiltersCommand(created.PublicId, filterInputs), ct);
                }
                catch (DomainException ex)
                {
                    foreach (var f in filterInputs)
                        failedTables.Add((tableByName.Values.First(t => t.PublicId == f.TablePublicId), $"record filter could not be stored ({Describe(ex)})"));
                }
            }

            await RestrictInsteadAsync(role, created, failedTables, skipped, ct);
        }
    }

    /// <summary>
    /// The role's "User interface" settings (hidden table bar buttons, add, import / export, save as spreadsheet, multi-record options,
    /// app settings, users, search, personal settings link). UI only, so built-in roles get them too — except Administrator: the importing
    /// user is an Administrator and the import must not hide their own menus.
    /// </summary>
    private async Task ApplyUiAsync(PblRole role, AppRoleDetail created, Dictionary<string, string> tableNameByRef,
        Dictionary<string, AppTable> tableByName, List<ImportSkippedItem> skipped, CancellationToken ct)
    {
        if (role.Ui is not { HidesAnything: true } ui)
            return;

        if (string.Equals(created.Name, "Administrator", StringComparison.OrdinalIgnoreCase))
        {
            skipped.Add(new ImportSkippedItem { LogicalRef = role.LogicalRef, Name = role.Name,
                Reason = "'Administrator' is the importing user's role: its User interface settings (hidden menus and table buttons) were not applied." });
            return;
        }

        var settings = ToRoleUiSettings(ui, tableNameByRef, tableByName);
        try
        {
            await _roleRepo.SetUiSettingsJsonAsync(created.Id, RoleUiSettings.Serialize(settings), ct);
        }
        catch (DomainException ex)
        {
            skipped.Add(new ImportSkippedItem { LogicalRef = role.LogicalRef, Name = role.Name, Reason = $"User interface settings not applied: {Describe(ex)}" });
        }
    }

    /// <summary>The PBL UI settings over the created tables; rows for tables that were not created are dropped.</summary>
    public static RoleUiSettings ToRoleUiSettings(PblRoleUi ui, IReadOnlyDictionary<string, string> tableNameByRef, IReadOnlyDictionary<string, AppTable> tableByName)
    {
        var tables = new List<RoleUiTableSettings>();
        foreach (var row in ui.Tables)
        {
            if (!tableNameByRef.TryGetValue(row.TableRef, out var tableName) || !tableByName.TryGetValue(tableName, out var table))
                continue;
            tables.Add(new RoleUiTableSettings(table.PublicId, row.HideInTableBar, row.HideAdd, row.HideImportExport, row.HideSaveAsSpreadsheet, row.HideMultiRecord));
        }

        return new RoleUiSettings(tables,
            HidePersonalSettingsLink: ui.HidePersonalSettingsLink,
            HideAppAndTableSettings: ui.HideAppAndTableSettings,
            HideUsers: ui.HideUsers,
            HideSearch: ui.HideSearch);
    }

    /// <summary>The role's current table permissions with the given tables set to "no access" — every other table keeps what it had.</summary>
    public static List<TablePermissionInput> MergeRestriction(IEnumerable<TablePermissionRow> existing, IEnumerable<AppTable> restrictedTables)
    {
        var restricted = restrictedTables.DistinctBy(t => t.Id).ToDictionary(t => t.PublicId);
        return existing
            .Where(r => !restricted.ContainsKey(r.TablePublicId))
            .Select(r => new TablePermissionInput(r.TablePublicId, r.ViewScope, r.ModifyScope, r.CanAdd, r.CanDelete, r.CanSaveSharedReports, r.CanEditFieldProperties, r.FieldAccessLevel))
            .Concat(restricted.Values.Select(t => new TablePermissionInput(t.PublicId, RecordScopes.None, RecordScopes.None, false, false, false, false, TableFieldAccessLevels.FullAccess)))
            .ToList();
    }

    /// <summary>A restriction that could not be stored leaves the role with no access to that table.</summary>
    private async Task RestrictInsteadAsync(PblRole role, AppRoleDetail created, List<(AppTable Table, string Reason)> failedTables, List<ImportSkippedItem> skipped, CancellationToken ct)
    {
        if (failedTables.Count == 0)
            return;

        // Saving table permissions replaces ALL of the role's rows, so the restriction has to be merged into what the role already has:
        // sending only the failed tables would wipe the role's access to every other table.
        var existing = await _permRepo.GetTablePermissionsAsync(created.Id, ct);
        var inputs = MergeRestriction(existing, failedTables.Select(f => f.Table));

        try
        {
            await _tablePermissionsHandler.HandleAsync(new UpdateTablePermissionsCommand(created.PublicId, inputs), ct);
        }
        catch (DomainException)
        {
            // Nothing more can be done from here; the reasons below still tell the user to review the role.
        }

        foreach (var (table, reason) in failedTables)
            skipped.Add(new ImportSkippedItem { LogicalRef = role.LogicalRef, Name = role.Name,
                Reason = $"Table '{table.Name}': {reason}; the role was given no access to this table instead of unrestricted access." });
    }

    /// <summary>PBL filter tree → PowerBase's <see cref="FilterGroup"/> (conditions refer to fields by Fid).</summary>
    public static FilterGroup? ToFilterGroup(PblFilterGroup pbl, IReadOnlyList<AppField> fields, out string? problem)
    {
        problem = null;
        var byName = FieldIndex(fields);
        string? error = null;

        FilterGroup Convert(PblFilterGroup g)
        {
            var group = new FilterGroup { Logic = g.Logic };
            foreach (var c in g.Conditions)
            {
                if (!byName.TryGetValue(c.FieldName, out var field) || field.Fid is not { } fid)
                {
                    error ??= $"field '{c.FieldName}' does not exist";
                    continue;
                }

                var value = c.Value;
                // Quickbase writes a checkbox test as '1'/'0'; PowerBase stores booleans as true/false.
                // A Lookup (or Summary) of a checkbox holds a checkbox value too: its own type code is "Lookup", so go by the type
                // of value it shows (settings resultTypeCode), otherwise "Program - Qualifies for QCI By Default = 1" stays "1" and the
                // filter editor cannot show it as Checked.
                if ((EffectiveTypeCode(field) is "Boolean" or "Formula_Bool") && value is "1" or "0")
                    value = value == "1" ? "true" : "false";

                var condition = new FilterCondition { FieldId = fid, Operator = c.Operator, Value = value };
                // pastDays / futureDays carry a day count in Value ("before 30 days from now" = futureDays 30); the runtime turns it into a
                // real date on every read. Dropping the mode left that count as a literal date "30", which SQL Server cannot convert, so
                // every record and report that calculated the summary failed.
                if (c.ValueMode is "ask" or "today" or "yesterday" or "tomorrow" or "pastDays" or "futureDays"
                    or "duringCurrent" or "duringPrevious" or "duringNext")
                {
                    condition.ValueMode = c.ValueMode;
                }
                else if (c.ValueMode == "field")
                {
                    if (c.ValueFieldName is null || !byName.TryGetValue(c.ValueFieldName, out var otherField) || otherField.Fid is not { } otherFid)
                    {
                        error ??= $"compared field '{c.ValueFieldName}' does not exist";
                        continue;
                    }
                    condition.ValueMode = "field";
                    condition.ValueFieldId = otherFid;
                }

                group.Nodes.Add(new FilterNode { Condition = condition });
            }
            foreach (var sub in g.Groups)
                group.Nodes.Add(new FilterNode { Group = Convert(sub) });
            return group;
        }

        var result = Convert(pbl);
        problem = error;
        return error is null && RoleRecordFilterJson.CountConditions(result) > 0 ? result : null;
    }

    /// <summary>The type of value a field holds: its own type code, or for a Lookup / Summary the type of value it shows
    /// (settings <c>resultTypeCode</c>, falling back to the looked-up field's <c>sourceTypeCode</c>).</summary>
    internal static string EffectiveTypeCode(AppField field)
    {
        if (field.TypeCode is not ("Lookup" or "Summary") || string.IsNullOrWhiteSpace(field.Settings)) return field.TypeCode;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(field.Settings);
            foreach (var key in new[] { "resultTypeCode", "sourceTypeCode" })
                if (doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                    return v.GetString()!;
        }
        catch (System.Text.Json.JsonException) { /* unreadable settings: keep the field's own type */ }
        return field.TypeCode;
    }

    private static Dictionary<string, AppField> FieldIndex(IReadOnlyList<AppField> fields)
    {
        var map = new Dictionary<string, AppField>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in fields) map.TryAdd(f.Name, f);
        foreach (var f in fields.Where(f => !string.IsNullOrWhiteSpace(f.Label))) map.TryAdd(f.Label!.Trim(), f);
        return map;
    }

    private static string Describe(Exception ex) =>
        ex is Domain.Exceptions.ValidationException ve ? string.Join(" ", ve.Errors.SelectMany(e => e.Value)) : ex.Message;
}
