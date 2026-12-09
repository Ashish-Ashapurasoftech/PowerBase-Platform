using System.Text.Json;
using PowerBase.Application.Apps.RoleUi;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Reports;
using PowerBase.Domain.Constants;

namespace PowerBase.Application.Apps.Queries.GetAppPermissions;

public record AppGranularTablePermission(
    Guid TablePublicId, string ViewScope, string ModifyScope,
    bool CanAdd, bool CanDelete, bool CanSaveSharedReports, bool CanEditFieldProperties,
    string FieldAccessLevel,
    // True when Modify Custom Rules narrow which records of the table the user may edit / delete, so the
    // client asks the server per page (POST .../records/can-modify) instead of assuming "All records".
    bool HasModifyRules = false);

public record AppGranularFieldPermission(Guid TablePublicId, Guid FieldPublicId, string Access);

public record AppGranularRecordFilter(
    Guid TablePublicId, string Conjunction, IReadOnlyList<RoleRecordFilterCondition> Conditions,
    FilterGroup? Group = null);

public record AppPermissionsResult(
    string? RoleName,
    IReadOnlySet<string> Permissions,
    IReadOnlyList<AppGranularTablePermission> TablePermissions,
    IReadOnlyList<AppGranularFieldPermission> FieldPermissions,
    IReadOnlyList<AppGranularRecordFilter> RecordFilters,
    long CurrentUserId = 0,
    // A User/MultiUser field's live value on the frontend is the user's PublicId (GUID) — see
    // rule-condition-row.component.ts's userOptions — not the numeric CurrentUserId above (which
    // is what the *backend* compares against once UserFieldValueResolver has resolved the field
    // to its physical numeric id). The client needs THIS one to resolve a rule condition's
    // "<the current user>" option (FormRuleCondition.value === '__current_user__') against a
    // User field's own live value.
    Guid CurrentUserPublicId = default,
    // Tenant-level Code Pages switch (Super Admin per-tenant toggle, Tenant.CodePagesEnabled) —
    // piggybacked on this already-fetched-once-per-app-entry call rather than a new bootstrap
    // endpoint. The New Page dialog uses this to hide the "Code" page-type option outright,
    // distinct from the existing app-ROLE `pages:code` permission (which only gates whether a
    // member of this specific app can author Code pages once the tenant has them at all).
    bool CodePagesEnabled = false,
    // The user's "User interface" settings, merged over all their roles (hidden only when every role hides it).
    // UI only — the client hides tables / buttons / menus with it; data access is unaffected. Null = nothing hidden.
    RoleUiSettings? UiSettings = null,
    // Roles > Advanced Permissions > Table selection: builder permissions the user holds app-wide but NOT on these tables
    // (every role of theirs that has the code excludes the table). The client uses it to hide builder screens/buttons.
    IReadOnlyList<TableScopeDenial>? TableScopeDenials = null);

public record TableScopeDenial(string Code, Guid TablePublicId);

public class GetAppPermissionsQueryHandler
{
    private readonly IAppRepository _appRepo;
    private readonly IAppUserRepository _appUserRepo;
    private readonly IAppRolePermissionRepository _permRepo;
    private readonly IUserRepository _userRepo;
    private readonly ITenantRepository _tenantRepo;
    private readonly IQueryContext _queryContext;
    private readonly IAppRoleRepository _appRoleRepo;

    public GetAppPermissionsQueryHandler(
        IAppRepository appRepo,
        IAppUserRepository appUserRepo,
        IAppRolePermissionRepository permRepo,
        IUserRepository userRepo,
        ITenantRepository tenantRepo,
        IQueryContext queryContext,
        IAppRoleRepository appRoleRepo)
    {
        _appRoleRepo = appRoleRepo;
        _appRepo = appRepo;
        _appUserRepo = appUserRepo;
        _permRepo = permRepo;
        _userRepo = userRepo;
        _tenantRepo = tenantRepo;
        _queryContext = queryContext;
    }

    public async Task<AppPermissionsResult> HandleAsync(GetAppPermissionsQuery query, CancellationToken ct = default)
    {
        var appId = await _appRepo.GetIdByPublicIdAsync(query.AppPublicId, ct);

        // Independent reads, each its own connection (or cache entry): run together instead of one round trip after another.
        // Within the request the cache reads the shared versions once and every one of these waits for that read.
        var permissionsTask = _appUserRepo.GetUserAppPermissionsAsync(appId, _queryContext.UserId, ct);
        var roleNameTask = _appUserRepo.GetUserRoleNameAsync(appId, _queryContext.UserId, ct);
        var publicIdsTask = _userRepo.GetPublicIdsByIdsAsync([_queryContext.UserId], ct);
        var tenantTask = _tenantRepo.GetByIdAsync(_queryContext.TenantId, ct);
        // All role IDs for this user in this app — direct assignments (multi-role supported) and group-based ones via UNION.
        var roleIdsTask = _appUserRepo.GetUserAppRoleIdsAsync(appId, _queryContext.UserId, ct);
        await Task.WhenAll(permissionsTask, roleNameTask, publicIdsTask, tenantTask, roleIdsTask);

        var permissions = await permissionsTask;
        var roleName = await roleNameTask;
        var currentUserPublicId = (await publicIdsTask).GetValueOrDefault(_queryContext.UserId);
        var tenant = await tenantTask;
        var roleIds = await roleIdsTask;

        // If the user has no roles at all (not directly assigned and not in any group
        // that has access to this app), return flat permissions only (no granular perms).
        if (roleIds.Count == 0)
            return new AppPermissionsResult(roleName, permissions, [], [], [], _queryContext.UserId, currentUserPublicId, tenant.CodePagesEnabled);

        var roleTablePerms = new Dictionary<long, IReadOnlyList<TablePermissionRow>>();
        var roleFieldPerms = new Dictionary<long, IReadOnlyList<FieldPermissionScopedRow>>();
        var roleFilters = new Dictionary<long, IReadOnlyList<RecordFilterRow>>();
        var roleModifyRuleTables = new Dictionary<long, HashSet<Guid>>();

        // Every role's three lists at once (cached per role in the Access group).
        var perRole = roleIds.Distinct().Select(rId => (
            RoleId: rId,
            Tables: _permRepo.GetTablePermissionsAsync(rId, ct),
            Fields: _permRepo.GetAllFieldPermissionsAsync(rId, ct),
            Filters: _permRepo.GetRecordFiltersAsync(rId, ct))).ToList();
        await Task.WhenAll(perRole.SelectMany(r => new Task[] { r.Tables, r.Fields, r.Filters }));

        foreach (var role in perRole)
        {
            var rId = role.RoleId;
            roleTablePerms[rId] = await role.Tables;
            roleFieldPerms[rId] = await role.Fields;
            var filterRows = await role.Filters;
            roleFilters[rId] = filterRows.Where(r => r.Kind == RoleRecordFilterJson.ViewKind).ToList();
            roleModifyRuleTables[rId] = filterRows
                .Where(r => r.Kind == RoleRecordFilterJson.ModifyKind
                            && RoleRecordFilterJson.CountConditions(RoleRecordFilterJson.ParseGroup(r.FilterJson)) > 0)
                .Select(r => r.TablePublicId)
                .ToHashSet();
        }

        // 1. Merge Table Permissions
        var allTablePublicIds = roleTablePerms.Values
            .SelectMany(list => list.Select(r => r.TablePublicId))
            .Distinct()
            .ToList();

        var mergedTablePerms = new List<AppGranularTablePermission>();
        foreach (var tablePublicId in allTablePublicIds)
        {
            var list = roleTablePerms.Values
                .SelectMany(perms => perms)
                .Where(r => r.TablePublicId == tablePublicId)
                .ToList();

            var canAdd = list.Any(r => r.CanAdd);
            var canDelete = list.Any(r => r.CanDelete);
            var canSaveSharedReports = list.Any(r => r.CanSaveSharedReports);
            var canEditFieldProperties = list.Any(r => r.CanEditFieldProperties);
            // Same policy as RolePermissionEnforcer: a role with no row here has the defaults (View All records,
            // Modify None); View "None" on any role is an explicit deny of the table (nothing to view, edit or
            // delete); otherwise the roles' grants add up.
            var hasDefaultRole = list.Count < roleIds.Count;
            var viewDenied = list.Any(r => r.ViewScope == RecordScopes.None);
            var viewScope = viewDenied
                ? RecordScopes.None
                : ResolveScope(list.Select(r => r.ViewScope).Concat(hasDefaultRole ? [RecordScopes.AllRecords] : []));
            var modifyScope = viewDenied ? RecordScopes.None : ResolveScope(list.Select(r => r.ModifyScope));
            if (viewDenied) canDelete = false;

            var hasFullAccess = list.Count < roleIds.Count || list.Any(r => r.FieldAccessLevel == TableFieldAccessLevels.FullAccess);
            var fieldAccessLevel = hasFullAccess ? TableFieldAccessLevels.FullAccess : TableFieldAccessLevels.CustomAccess;

            // Modify rules narrow the table only when every role granting "All records" modify has rules
            // (a role without rules may modify everything, and permissions of several roles add up).
            var modifyRoleIds = roleTablePerms
                .Where(kv => kv.Value.Any(r => r.TablePublicId == tablePublicId && r.ModifyScope == RecordScopes.AllRecords))
                .Select(kv => kv.Key)
                .ToList();
            var hasModifyRules = modifyScope == RecordScopes.AllRecords && modifyRoleIds.Count > 0
                && modifyRoleIds.All(rId => roleModifyRuleTables[rId].Contains(tablePublicId));

            mergedTablePerms.Add(new AppGranularTablePermission(
                tablePublicId, viewScope, modifyScope, canAdd, canDelete,
                canSaveSharedReports, canEditFieldProperties, fieldAccessLevel, hasModifyRules));
        }

        // 2. Merge Field Permissions
        var mergedFieldPerms = new List<AppGranularFieldPermission>();
        var customTables = mergedTablePerms.Where(t => t.FieldAccessLevel == TableFieldAccessLevels.CustomAccess).ToList();

        foreach (var table in customTables)
        {
            var fieldPublicIds = roleFieldPerms.Values
                .SelectMany(perms => perms)
                .Where(fp => fp.TablePublicId == table.TablePublicId)
                .Select(fp => fp.FieldPublicId)
                .Distinct()
                .ToList();

            foreach (var fieldPublicId in fieldPublicIds)
            {
                var maxAccess = FieldAccessLevels.None;
                foreach (var rId in roleIds)
                {
                    var tablePerm = roleTablePerms[rId].FirstOrDefault(t => t.TablePublicId == table.TablePublicId);
                    if (tablePerm == null || tablePerm.FieldAccessLevel == TableFieldAccessLevels.FullAccess)
                    {
                        maxAccess = FieldAccessLevels.Modify;
                        break;
                    }

                    var fp = roleFieldPerms[rId].FirstOrDefault(f => f.TablePublicId == table.TablePublicId && f.FieldPublicId == fieldPublicId);
                    var access = fp?.Access ?? FieldAccessLevels.Modify;
                    maxAccess = GetHigherFieldAccess(maxAccess, access);
                }

                if (maxAccess != FieldAccessLevels.Modify)
                {
                    mergedFieldPerms.Add(new AppGranularFieldPermission(table.TablePublicId, fieldPublicId, maxAccess));
                }
            }
        }

        // 3. Merge Record Filters
        var mergedFilters = new List<AppGranularRecordFilter>();
        var filterGroups = roleFilters.Values
            .SelectMany(list => list)
            .GroupBy(r => r.TablePublicId);

        foreach (var group in filterGroups)
        {
            var list = group.ToList();
            foreach (var filterRow in list)
            {
                var filterGroup = RoleRecordFilterJson.ParseGroup(filterRow.FilterJson);
                if (RoleRecordFilterJson.CountConditions(filterGroup) > 0)
                {
                    mergedFilters.Add(new AppGranularRecordFilter(group.Key, filterRow.Conjunction, new List<RoleRecordFilterCondition>(), filterGroup));
                    continue;
                }
                var conditions = RoleRecordFilterJson.ParseLegacyConditions(filterRow.FilterJson);
                if (conditions.Count > 0)
                {
                    mergedFilters.Add(new AppGranularRecordFilter(group.Key, filterRow.Conjunction, conditions));
                }
            }
        }

        var denials = await GetTableScopeDenialsAsync(roleIds, ct);

        var uiJsons = await _appRoleRepo.GetUiSettingsJsonsAsync(roleIds.ToList(), ct);
        var uiSettings = RoleUiSettings.Merge(roleIds.Select(id => RoleUiSettings.Parse(uiJsons.GetValueOrDefault(id))).ToList());

        return new AppPermissionsResult(roleName, permissions, mergedTablePerms, mergedFieldPerms, mergedFilters, _queryContext.UserId, currentUserPublicId, tenant.CodePagesEnabled,
            uiSettings.HidesAnything ? uiSettings : null, denials);
    }

    /// <summary>(code, table) pairs where every role holding the code excludes the table.</summary>
    private async Task<IReadOnlyList<TableScopeDenial>> GetTableScopeDenialsAsync(IReadOnlyList<long> roleIds, CancellationToken ct)
    {
        var exclusions = await _permRepo.GetTableExclusionsAsync(roleIds.ToList(), ct);
        if (exclusions.Count == 0) return [];
        var codes = await _permRepo.GetRoleCodesAsync(roleIds.ToList(), ct);
        var rolesByCode = codes.GroupBy(c => c.Code).ToDictionary(g => g.Key, g => g.Select(c => c.AppRoleId).ToHashSet());
        return exclusions
            .GroupBy(x => (x.Code, x.TablePublicId))
            .Where(g => rolesByCode.TryGetValue(g.Key.Code, out var holders) && holders.All(r => g.Any(x => x.AppRoleId == r)))
            .Select(g => new TableScopeDenial(g.Key.Code, g.Key.TablePublicId))
            .ToList();
    }

    private static string ResolveScope(IEnumerable<string> scopes)
    {
        var scopeList = scopes.ToList();
        if (scopeList.Contains(RecordScopes.AllRecords)) return RecordScopes.AllRecords;
        if (scopeList.Contains(RecordScopes.OwnRecords)) return RecordScopes.OwnRecords;
        return RecordScopes.None;
    }

    private static string GetHigherFieldAccess(string a, string b)
    {
        if (a == FieldAccessLevels.Modify || b == FieldAccessLevels.Modify) return FieldAccessLevels.Modify;
        if (a == FieldAccessLevels.View || b == FieldAccessLevels.View) return FieldAccessLevels.View;
        return FieldAccessLevels.None;
    }
}
