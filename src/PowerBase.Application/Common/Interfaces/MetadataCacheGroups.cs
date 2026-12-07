namespace PowerBase.Application.Common.Interfaces;

/// <summary>The groups of <see cref="IMetadataCache"/>. A repository drops a group BEFORE every write that changes what its cached reads return.</summary>
public static class MetadataCacheGroups
{
    public const string Fields = "fields";
    public const string Tables = "tables";
    public const string Apps = "apps";
    public const string Relationships = "relationships";

    /// <summary>Everything that depends on who the user is or what their roles allow: role assignments, role and table permissions,
    /// field access, record rules, report visibility. One group, so a change to any of them clears all of them.</summary>
    public const string Access = "access";

    /// <summary>The part of <see cref="Access"/> that cached report answers are keyed on. It moves with every <see cref="Access"/> write
    /// except a report-definition write (<see cref="IMetadataCache.InvalidateReportDefinitions"/>): a report answer carries its own
    /// report's last-modified time in its key, so creating or editing one report must not drop the answers of every other report of the
    /// tenant. It has no entries of its own; <see cref="Access"/> itself is left out of the stamp (see MetadataCache.OutsideVersionStamp).</summary>
    public const string AccessStamp = "accessstamp";

    // The tenant-wide part of each group that report answers can also be scoped on (see CacheScope): it moves only with a write made
    // WITHOUT a scope, so an answer that is keyed on the versions of the tables and apps it reads still leaves when such a write happens.
    // They have no entries of their own. Like AccessStamp, they are what the table-scoped stamp holds in place of the group itself.
    /// <summary>Access has no row in the full stamp but <see cref="AccessStamp"/>, which only a write made without a scope moves, so a write
    /// scoped to tables (field access, record rules of a table) moves this one instead: the full stamp holds both, the table-scoped stamp
    /// only AccessStamp. (The other scopable groups need no such row: the full stamp holds the groups themselves.)</summary>
    public const string AccessScopedStamp = "accessscoped";

    public const string FieldsStamp = "fieldsstamp";
    public const string TablesStamp = "tablesstamp";
    public const string RelationshipsStamp = "relationshipsstamp";
    public const string AppsStamp = "appsstamp";
    public const string VariablesStamp = "variablesstamp";

    /// <summary>The name of a scoped version row in <c>meta.CacheVersion</c> (<c>Grp</c> is 32 characters): two letters for the group, then
    /// <c>@t</c> and the table id or <c>@a</c> and the app id, e.g. <c>fl@t1234</c>. The sign is what keeps these rows out of the general
    /// read of a tenant's versions (a row per table ever written would otherwise be read on every request); they are read by name, for the
    /// tables and apps one answer depends on.</summary>
    public const char ScopeSign = '@';

    /// <summary>The groups whose writes can be scoped to tables, and their scoped row prefixes.</summary>
    public static readonly IReadOnlyDictionary<string, string> TableScoped = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Fields] = "fl", [Tables] = "tb", [Relationships] = "rl", [Access] = "ac",
    };

    /// <summary>The groups whose writes can be scoped to an app, and their scoped row prefixes.</summary>
    public static readonly IReadOnlyDictionary<string, string> AppScoped = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Apps] = "ap", [Variables] = "vr",
    };

    /// <summary>The tenant-wide stand-in that moves with an unscoped write to the group, or null when the group has none.</summary>
    public static string? StampOf(string group) => group switch
    {
        Fields => FieldsStamp,
        Tables => TablesStamp,
        Relationships => RelationshipsStamp,
        Apps => AppsStamp,
        Variables => VariablesStamp,
        Access => AccessStamp,
        _ => null,
    };

    /// <summary>The scoped version rows a write to <paramref name="group"/> with this scope moves; empty when the group cannot be scoped
    /// that way (the caller then writes without a scope).</summary>
    public static IReadOnlyList<string> ScopedRows(string group, CacheScope scope)
    {
        var rows = new List<string>();
        if (TableScoped.TryGetValue(group, out var tablePrefix) && scope.TableIds is { } tables)
            rows.AddRange(tables.Distinct().Select(id => TableRow(tablePrefix, id)));
        if (AppScoped.TryGetValue(group, out var appPrefix) && scope.AppIds is { } apps)
            rows.AddRange(apps.Distinct().Select(id => AppRow(appPrefix, id)));
        return rows;
    }

    public static string TableRow(string prefix, long tableId) => $"{prefix}{ScopeSign}t{tableId}";
    public static string AppRow(string prefix, long appId) => $"{prefix}{ScopeSign}a{appId}";

    /// <summary>Every scoped row one table's answers depend on.</summary>
    public static IEnumerable<string> RowsOfTable(long tableId) => TableScoped.Values.Select(p => TableRow(p, tableId));

    /// <summary>Every scoped row one app's answers depend on.</summary>
    public static IEnumerable<string> RowsOfApp(long appId) => AppScoped.Values.Select(p => AppRow(p, appId));

    /// <summary>The app id behind a table, report or app public id. A public id never moves to another app, so only a delete changes it.
    /// Not part of the version stamp of the report result cache (see MetadataCache.OutsideVersionStamp).</summary>
    public const string Ids = "ids";

    /// <summary>A user's permission codes in a tenant (control database). Cached under <see cref="GlobalTenant"/>, because a role edit
    /// there does not say which tenants it reaches.</summary>
    public const string UserPermissions = "userperms";

    /// <summary>"This session is not revoked" answers (control database), so a logout on any instance is honoured by every instance on
    /// its next request. Cached under <see cref="GlobalTenant"/>. Not part of the version stamp of the report result cache (a revoked session
    /// is refused before any answer is looked up; see MetadataCache.OutsideVersionStamp).</summary>
    public const string Sessions = "sessions";

    /// <summary>Forms, their layouts and form rules of a tenant (also read by grid edit). Dropped by form, layout, rule and field writes.
    /// Not part of the version stamp of cached report answers, which never read it; the record picker's cached options do and ask for it
    /// back (see MetadataCache.OutsideVersionStamp).</summary>
    public const string Forms = "forms";

    /// <summary>App variables of a tenant.</summary>
    public const string Variables = "variables";

    /// <summary>Which tables of a tenant are connected (read-only write filter). Dropped when a connected table is created or removed.
    /// Not part of the version stamp of the report result cache (no cached answer reads it; see MetadataCache.OutsideVersionStamp).</summary>
    public const string ConnectedTables = "connected";

    /// <summary>A user's sign-in identity (control database: active, deleted, system role, name, email — never the password hash),
    /// and the immutable id → public id map. Cached under <see cref="GlobalTenant"/>.</summary>
    public const string Users = "users";

    /// <summary>A user's saved preferences (<c>core.[User].Preferences</c>: theme, sidebar, ...), asked on every page load. Cached under
    /// <see cref="GlobalTenant"/>, in a group of their own and not in <see cref="Users"/>: the sidebar toggle saves them in the background, and a
    /// write to <see cref="Users"/> moves the version stamp that every cached report answer of every tenant is keyed on. Not part of that
    /// stamp (see MetadataCache.OutsideVersionStamp).</summary>
    public const string UserPreferences = "userprefs";

    /// <summary>Tenant rows (control database: status, plan, Code Pages switch). Cached under <see cref="GlobalTenant"/>.</summary>
    public const string Tenants = "tenants";

    /// <summary>API user tokens (pb_ut_…) by hash and their allowed apps (control database). Cached under <see cref="GlobalTenant"/>;
    /// dropped by every token write except the last-used stamp. Not part of the version stamp of the report result cache (a revoked or
    /// restricted token is refused before any answer is looked up; see MetadataCache.OutsideVersionStamp).</summary>
    public const string UserTokens = "usertokens";

    /// <summary>"This user has no active or recent import run" answers (<c>GET import-runs/mine</c>, asked on every page load). Dropped before a
    /// run is created. Not part of the version stamp of the report result cache (see MetadataCache.OutsideVersionStamp).</summary>
    public const string ImportRuns = "importruns";

    /// <summary>The field type catalogue (core.FieldType in each tenant database): seeded reference data, changed only by migrations.
    /// One entry per tenant; the TTL is the backstop.</summary>
    public const string FieldTypes = "fieldtypes";

    /// <summary>Groups that decide what a user may do or see: never served from the cache unless their shared version was confirmed
    /// (fail closed — see <see cref="ICacheVersionStore"/>).</summary>
    public static bool IsSecurityRelevant(string group) => group is Access or UserPermissions or Sessions or Users or Tenants or UserTokens or ConnectedTables;

    /// <summary>The tenant id for entries that are not tenant-bound.</summary>
    public const long GlobalTenant = 0;
}
