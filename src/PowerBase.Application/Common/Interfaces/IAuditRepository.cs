using System.Data;
using PowerBase.Application.Auth;
using PowerBase.Application.AuditLogs;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Common.Interfaces;

public interface IAuditRepository
{
    Task RecordLoginAttemptAsync(string emailAttempted, string ipAddress, bool wasSuccessful, long? userId = null, string? failureReason = null, CancellationToken ct = default);
    Task CreateSessionAsync(long userId, long tenantId, Guid jwtId, string ipAddress, DateTime expiresOn, IDbTransaction? transaction = null, CancellationToken ct = default);

    /// <summary>Marks the session for this JWT id as revoked (creating the row if it was never recorded, e.g. identity tokens).</summary>
    Task RevokeSessionAsync(Guid jwtId, long userId, long? tenantId, string reason, CancellationToken ct = default);
    Task<bool> IsSessionRevokedAsync(Guid jwtId, CancellationToken ct = default);

    /// <summary>Which of these users still hold a live (not revoked, not expired) session in the tenant. Runtime field cache P8: a user's
    /// own cached values are removed only when no session of theirs is left. The default keeps everyone (removes nothing).</summary>
    Task<IReadOnlySet<long>> UsersWithLiveSessionsAsync(long tenantId, IReadOnlyCollection<long> userIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlySet<long>>(new HashSet<long>(userIds));

    Task CreateInviteTokenAsync(long userId, long? tenantId, long? tenantRoleId, string tokenHash, DateTime expiresOn, long invitedBy, long? appId = null, long? appRoleId = null, CancellationToken ct = default);
    Task<InviteTokenRecord?> GetInviteTokenByHashAsync(string tokenHash, CancellationToken ct = default);
    Task ConsumeInviteTokenAsync(long tokenId, CancellationToken ct = default);

    Task LogActivityAsync(
        string action,
        string entityType,
        string entityId,
        string? entityTitle = null,
        long? appId = null,
        string? oldValues = null,
        string? newValues = null,
        CancellationToken ct = default,
        long? tableId = null,
        long? recordNumber = null);

    /// <summary>recordNumber (a record's Record ID#) is stored on the row and appended to its description as " (Record ID# n)".</summary>
    /// <summary>Writes one activity-log row per entity id (same action, type, title and app) with multi-row inserts. When a
    /// transaction is supplied the rows are written inside it, so they commit or roll back with the records they describe.</summary>
    Task LogActivitiesAsync(
        string action,
        string entityType,
        IReadOnlyCollection<string> entityIds,
        string? entityTitle = null,
        long? appId = null,
        System.Data.IDbTransaction? transaction = null,
        CancellationToken ct = default,
        long? tableId = null,
        IReadOnlyList<long>? recordNumbers = null);

    Task<(IReadOnlyList<ActivityLog> Items, int Total)> QueryActivityLogsAsync(
        ActivityLogFilter filter,
        CancellationToken ct = default);

    /// <summary>The app and table a record's history (entity id = the record's public id) was written for; null when it has no entry with a table.</summary>
    Task<(long? AppId, long? TableId)?> FindRecordLogScopeAsync(string entityId, CancellationToken ct = default);

    Task<IReadOnlyList<ActivityLog>> ExportActivityLogsAsync(
        ActivityLogFilter filter,
        CancellationToken ct = default);
}
