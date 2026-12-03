using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Records;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.AuditLogs;

/// <summary>What a caller may read of the activity log (which records old / new values of records, tables, roles …).</summary>
/// <param name="Empty">Nothing: the one record asked for does not exist for this user.</param>
public sealed record AuditScope(bool Empty, IReadOnlyList<long> ExcludeRecordTableIds, bool ExcludeUnattributedRecords)
{
    public static readonly AuditScope Everything = new(false, [], false);
    public static readonly AuditScope Nothing = new(true, [], false);
}

/// <summary>
/// Who may read which activity-log entries. Super Admins and Tenant Admins read everything. Anyone else needs either
/// <list type="bullet">
/// <item><b>one record's history</b> (the Stream panel: a record id, or a table and Record ID#) — View Audit Logs or View Record
/// Activity Stream in that app, and the record must be one they may view; a record they may not see has no history for them; or</item>
/// <item><b>an app's audit</b> — View Audit Logs in that app. Its record entries are left out for every table where the user
/// does not see every record (a record that is not theirs must not show through its history).</item>
/// </list>
/// A request that names neither is refused.
/// </summary>
public sealed class AuditLogAccess(
    IQueryContext queryContext, IAuditRepository auditRepo, IAppRepository appRepo, IAppTableRepository tableRepo,
    IAppFieldRepository fieldRepo, IRolePermissionEnforcer enforcer, IAppAccessService appAccess, IRecordVisibility recordVisibility)
{
    public async Task<AuditScope> ResolveAsync(
        Guid? appPublicId, Guid? tablePublicId, string? entityType, string? entityId, long? recordNumber, CancellationToken ct = default)
    {
        if (queryContext.UserId == 0) throw new UnauthorizedActionException("Authentication required.");
        if (queryContext.IsSuperAdmin || queryContext.IsTenantAdmin) return AuditScope.Everything;

        var oneRecord = (string.Equals(entityType, AuditEntityTypes.Record, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(entityId))
            || (tablePublicId.HasValue && recordNumber.HasValue);
        return oneRecord
            ? await OneRecordAsync(tablePublicId, entityId, recordNumber, ct)
            : await AppAuditAsync(appPublicId, tablePublicId, ct);
    }

    private async Task<AuditScope> OneRecordAsync(Guid? tablePublicId, string? entityId, long? recordNumber, CancellationToken ct)
    {
        AppTable? table = null;
        if (tablePublicId.HasValue)
            table = await tableRepo.GetByPublicIdAsync(tablePublicId.Value, ct);
        else if (await auditRepo.FindRecordLogScopeAsync(entityId!, ct) is { TableId: long tableId })
            table = await tableRepo.GetByIdAsync(tableId, ct);
        if (table is null) return AuditScope.Nothing;

        if (!await HasAnyAsync(table.AppId, [PermissionCodes.AuditLogsRead, PermissionCodes.AuditLogsReadOfStream], ct))
            throw new UnauthorizedActionException("You do not have permission to perform this action in this app.");

        Guid? recordPublicId = Guid.TryParse(entityId, out var parsed) ? parsed : null;
        if (recordPublicId is null && recordNumber.HasValue)
            recordPublicId = await recordVisibility.ResolveViewableAsync(table, recordNumber.Value, ct);
        else if (recordPublicId is { } id && !await recordVisibility.IsViewableAsync(table, id, ct))
            recordPublicId = null;

        return recordPublicId is null ? AuditScope.Nothing : AuditScope.Everything;
    }

    private async Task<AuditScope> AppAuditAsync(Guid? appPublicId, Guid? tablePublicId, CancellationToken ct)
    {
        long appId;
        if (appPublicId.HasValue) appId = (await appRepo.GetByPublicIdAsync(appPublicId.Value, ct)).Id;
        else if (tablePublicId.HasValue) appId = (await tableRepo.GetByPublicIdAsync(tablePublicId.Value, ct)).AppId;
        else throw new UnauthorizedActionException("Choose an app to read its audit log.");

        if (!await HasAnyAsync(appId, [PermissionCodes.AuditLogsRead], ct))
            throw new UnauthorizedActionException("You do not have permission to perform this action in this app.");

        // Record history only for tables where the user sees every record.
        var excluded = new List<long>();
        foreach (var table in await tableRepo.ListByAppAsync(appId, ct))
        {
            var fields = await fieldRepo.ListByTableAsync(table.Id, ct);
            var access = await enforcer.GetTableAccessAsync(table, fields, ct);
            var seesEveryRecord = access.Unrestricted || (access.CanView && access.ViewFilter is null && access.RestrictToCreatedBy is null);
            if (!seesEveryRecord) excluded.Add(table.Id);
        }
        return excluded.Count == 0 ? AuditScope.Everything : new AuditScope(false, excluded, ExcludeUnattributedRecords: true);
    }

    private async Task<bool> HasAnyAsync(long appId, string[] codes, CancellationToken ct)
    {
        foreach (var code in codes)
        {
            try { await appAccess.RequirePermissionByAppIdAsync(appId, code, ct); return true; }
            catch (UnauthorizedActionException) { }
        }
        return false;
    }
}
