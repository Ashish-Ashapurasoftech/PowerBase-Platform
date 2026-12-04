using System.Globalization;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Imports;
using PowerBase.Domain.Exceptions;

namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// Every identifier the Quickbase-compatible API receives may be either our PublicId (a Guid) or our numeric Id —
/// Quickbase callers often send numbers (e.g. report "5"). A Guid is looked up by PublicId, a positive whole number by Id,
/// and (apps/tables only) a Quickbase dbid like "bv77y482c" by meta.App.QBAppID / meta.AppTable.QBTableID.
/// Lookups by number stay inside the caller's tenant database (and, for users, the caller's account), and every API still
/// runs its normal permission checks on the resolved record.
/// </summary>
public sealed class QbIdResolver
{
    private readonly IAppRepository _apps;
    private readonly IAppTableRepository _tables;
    private readonly IReportRepository _reports;
    private readonly IAppRoleRepository _roles;
    private readonly IUserRepository _users;
    private readonly ITenantRepository _tenants;
    private readonly IImportDefinitionRepository _imports;

    public QbIdResolver(IAppRepository apps, IAppTableRepository tables, IReportRepository reports, IAppRoleRepository roles,
        IUserRepository users, ITenantRepository tenants, IImportDefinitionRepository imports)
    {
        _apps = apps;
        _tables = tables;
        _reports = reports;
        _roles = roles;
        _users = users;
        _tenants = tenants;
        _imports = imports;
    }

    /// <summary>Kind of identifier a raw value is.</summary>
    public enum IdKind { Missing, PublicId, Number, QuickbaseId, Invalid }

    public static IdKind Classify(string? raw, out Guid publicId, out long number)
    {
        publicId = Guid.Empty;
        number = 0;
        if (string.IsNullOrWhiteSpace(raw)) return IdKind.Missing;
        var v = raw.Trim();
        if (Guid.TryParse(v, out publicId)) return IdKind.PublicId;
        if (long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0) return IdKind.Number;
        if (IsQuickbaseId(v)) return IdKind.QuickbaseId;
        return IdKind.Invalid;
    }

    /// <summary>A Quickbase dbid such as <c>bv77y482c</c>: letters and digits only (stored in meta.App.QBAppID / meta.AppTable.QBTableID).</summary>
    public static bool IsQuickbaseId(string v) => v.Length is >= 2 and <= 64 && v.All(char.IsAsciiLetterOrDigit) && !v.All(char.IsAsciiDigit);

    private static Exception Bad(string raw, string param) => param is "to" or "from" or "tableId" or "appId" or "dbid"
        ? QbApiException.InvalidRequest(V1.Services.QbRecordService.APP_GONE)          // Quickbase's answer for an id it cannot use
        : QbApiException.BadRequest($"Invalid value '{raw}' for parameter '{param}': expected a Guid, a numeric id or a Quickbase id");

    /// <summary>Live realm (2026-12-04): a dbid-shaped id the token cannot reach (unknown included) → 401 "User token is invalid"
    /// on every REST endpoint (downloadFile and getTable reword it; see there).</summary>
    public static QbApiException UnknownDbid() => new(401, "Access denied", "User token is invalid");

    /// <summary>Quickbase wording: "Required key 'x' not found" for body keys, "Required query 'x' not found" for URL parameters.</summary>
    private static Exception Required(string param) => QbApiException.BadRequest(param is "to" or "from" or "data" or "where"
        ? $"Required key '{param}' not found" : $"Required query '{param}' not found");

    public async Task<Guid> AppAsync(string? raw, string param, CancellationToken ct)
    {
        switch (Classify(raw, out var g, out var n))
        {
            case IdKind.PublicId: return g;
            case IdKind.Number:
                try { return await _apps.GetPublicIdByIdAsync(n, ct); }
                catch (NotFoundException) { throw QbApiException.InvalidRequest(V1.Services.QbRecordService.APP_GONE); }
            case IdKind.QuickbaseId:
                return await _apps.FindPublicIdByQbAppIdAsync(raw!.Trim(), ct) ?? throw UnknownDbid();
            case IdKind.Missing: throw Required(param);
            default: throw Bad(raw!, param);
        }
    }

    public async Task<Guid> TableAsync(string? raw, string param, CancellationToken ct)
    {
        switch (Classify(raw, out var g, out var n))
        {
            case IdKind.PublicId: return g;
            case IdKind.Number:
                try { return (await _tables.GetByIdAsync(n, ct)).PublicId; }
                catch (NotFoundException) { throw QbApiException.InvalidRequest(V1.Services.QbRecordService.APP_GONE); }
            case IdKind.QuickbaseId:
                return await _tables.FindPublicIdByQbTableIdAsync(raw!.Trim(), ct) ?? throw UnknownDbid();
            case IdKind.Missing: throw Required(param);
            default: throw Bad(raw!, param);
        }
    }

    /// <summary>A report id, looked up within the report's table (Quickbase report ids are table-scoped).</summary>
    public async Task<Guid> ReportAsync(string? raw, Guid tablePublicId, string param, CancellationToken ct)
    {
        switch (Classify(raw, out var g, out var n))
        {
            case IdKind.PublicId: return g;
            case IdKind.Number:
            {
                var table = await _tables.GetByPublicIdAsync(tablePublicId, ct);
                var report = (await _reports.ListAllByAppAsync(table.AppId, ct)).FirstOrDefault(r => r.Id == n && r.AppTableId == table.Id);
                // The app listing leaves out the table's "Default Report Settings" report; it is still a runnable report.
                if (report is null && await _reports.GetDefaultSettingsRecordAsync(tablePublicId, ct) is { } settings && settings.Id == n)
                    report = settings;
                if (report is not null) return report.PublicId;
                // A Quickbase caller sends the table's own report number (List All = 1, List Changes = 2, then 5, 6, ...),
                // the same numbers API_DoQuery qid uses (live realm: GET /v1/reports/1?tableId=... is List All).
                var all = await _reports.ListByTableIncludingDeletedAsync(table.Id, ct) ?? Array.Empty<PowerBase.Domain.Entities.Report>();
                var hit = Xml.QbXmlQueryActions.QueryNumbers(all).FirstOrDefault(p => p.Value == n);
                if (hit.Value == n && all.FirstOrDefault(r => r.PublicId == hit.Key) is { IsDeleted: false } byNumber)
                    return byNumber.PublicId;
                throw QbApiException.NotFound($"Report with Id \"{n}\" not found.");
            }
            case IdKind.Missing: throw Required(param);
            default: throw Bad(raw!, param);
        }
    }

    /// <summary>A role of the given app.</summary>
    public async Task<Guid?> RoleAsync(string? raw, long appId, string param, CancellationToken ct)
    {
        switch (Classify(raw, out var g, out var n))
        {
            case IdKind.PublicId: return g;
            case IdKind.Number:
            {
                // Quickbase's role number (10 Viewer, 11 Participant, 12 Administrator, 13+) first, then our internal id.
                var roles = await _roles.ListDetailsByAppIdAsync(appId, ct);
                var byNumber = (await QbRoleNumbers.ForAppAsync(_roles, appId, ct)).FirstOrDefault(p => p.Value == n);
                // A deleted role's number names nothing (as in Quickbase); a live one is the role.
                if (byNumber.Value == n)
                    return roles.Any(r => r.PublicId == byNumber.Key) ? byNumber.Key : throw QbApiException.NotFound($"Role {n} not found in this application");
                return roles.FirstOrDefault(r => r.Id == n)?.PublicId
                    ?? throw QbApiException.NotFound($"Role {n} not found in this application");
            }
            case IdKind.Missing: return null;
            default: throw Bad(raw!, param);
        }
    }

    /// <summary>A user of the caller's account (active or pending). Numeric ids of people outside the account are not found.</summary>
    public async Task<Guid> UserAsync(string? raw, string param, CancellationToken ct)
    {
        switch (Classify(raw, out var g, out var n))
        {
            case IdKind.PublicId: return g;
            case IdKind.Number:
            {
                Guid publicId;
                try { publicId = (await _users.GetByIdAsync(n, ct)).PublicId; }
                catch (NotFoundException) { throw QbApiException.NotFound($"User {n} not found"); }
                if (await _tenants.GetTenantUserByUserPublicIdAsync(publicId, ct) is null)
                    throw QbApiException.NotFound($"User {n} not found");
                return publicId;
            }
            case IdKind.Missing: throw Required(param);
            default: throw Bad(raw!, param);
        }
    }

    /// <summary>A saved import into the given table.</summary>
    public async Task<Guid> ImportAsync(string? raw, long destinationTableId, string param, CancellationToken ct)
    {
        switch (Classify(raw, out var g, out var n))
        {
            case IdKind.PublicId: return g;
            case IdKind.Number:
                return (await _imports.ListEntitiesByDestinationAsync(destinationTableId, ct)).FirstOrDefault(d => d.Id == n)?.PublicId
                    ?? throw QbApiException.NotFound($"Import {n} not found for this table");
            case IdKind.Missing: throw Required(param);
            default: throw Bad(raw!, param);
        }
    }
}
