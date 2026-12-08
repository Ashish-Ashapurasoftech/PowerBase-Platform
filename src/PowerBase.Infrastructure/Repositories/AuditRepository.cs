using System.Data;
using System.Text;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using PowerBase.Application.AppLogs;
using PowerBase.Application.Auth;
using PowerBase.Application.AuditLogs;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

// Auth-audit methods (LoginAttempt, UserSession, InviteToken) use the control
// connection.  Per-tenant activity (ActivityLog) uses the tenant connection.
public class AuditRepository : IAuditRepository
{
    private readonly IControlConnectionFactory _controlFactory;
    private readonly ITenantConnectionFactory _tenantFactory;
    private readonly IQueryContext _queryContext;
    private readonly IMemoryCache _cache;

    private const string InsertLoginAttemptSql = """
        INSERT INTO audit.LoginAttempt (EmailAttempted, IpAddress, WasSuccessful, UserId, FailureReason, AttemptedOn)
        VALUES (@emailAttempted, @ipAddress, @wasSuccessful, @userId, @failureReason, SYSUTCDATETIME())
        """;

    private const string InsertSessionSql = """
        INSERT INTO audit.UserSession (UserId, TenantId, JwtId, IpAddress, ExpiresOn, IssuedOn)
        VALUES (@userId, @tenantId, @jwtId, @ipAddress, @expiresOn, SYSUTCDATETIME())
        """;

    // Identity tokens (pre tenant selection) have no UserSession row, so logout inserts an already-revoked one.
    // ExpiresOn is only retention bookkeeping there; the JWT's own exp still bounds its validity.
    private const string RevokeSessionSql = """
        UPDATE audit.UserSession
        SET RevokedOn = SYSUTCDATETIME(), RevokedReason = @reason
        WHERE JwtId = @jwtId AND RevokedOn IS NULL;

        IF @@ROWCOUNT = 0 AND NOT EXISTS (SELECT 1 FROM audit.UserSession WHERE JwtId = @jwtId)
            INSERT INTO audit.UserSession (UserId, TenantId, JwtId, IssuedOn, ExpiresOn, RevokedOn, RevokedReason)
            VALUES (@userId, @tenantId, @jwtId, SYSUTCDATETIME(), DATEADD(HOUR, 24, SYSUTCDATETIME()), SYSUTCDATETIME(), @reason);
        """;

    private const string IsSessionRevokedSql = """
        SELECT CASE WHEN EXISTS (SELECT 1 FROM audit.UserSession WHERE JwtId = @jwtId AND RevokedOn IS NOT NULL) THEN 1 ELSE 0 END
        """;

    private static readonly TimeSpan RevokedCacheTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan NotRevokedCacheTtl = TimeSpan.FromSeconds(15);
    private static string RevokedKey(Guid jwtId) => $"jwt-revoked:{jwtId}";

    private const string InsertInviteTokenSql = """
        INSERT INTO audit.InviteToken (UserId, TenantId, TenantRoleId, AppId, AppRoleId, TokenHash, InvitedBy, ExpiresOn, CreatedOn)
        VALUES (@userId, @tenantId, @tenantRoleId, @appId, @appRoleId, @tokenHash, @invitedBy, @expiresOn, SYSUTCDATETIME())
        """;

    private const string GetInviteTokenByHashSql = """
        SELECT Id, UserId, TenantId, TenantRoleId, AppId, AppRoleId, TokenHash, InvitedBy, ExpiresOn, UsedOn, CreatedOn
        FROM audit.InviteToken
        WHERE TokenHash = @tokenHash
        """;

    private const string ConsumeInviteTokenSql = """
        UPDATE audit.InviteToken SET UsedOn = SYSUTCDATETIME() WHERE Id = @id
        """;

    private const string InsertActivityLogSql = """
        INSERT INTO audit.ActivityLog (UserId, UserName, UserEmail, Action, EntityType, EntityId, EntityTitle, AppId, TableId, RecordNumber, OldValues, NewValues, IpAddress, OccurredOn)
        VALUES (@userId, @userName, @userEmail, @action, @entityType, @entityId, @entityTitle, @appId, @tableId, @recordNumber, @oldValues, @newValues, @ipAddress, SYSUTCDATETIME())
        """;

    public AuditRepository(
        IControlConnectionFactory controlFactory,
        ITenantConnectionFactory tenantFactory,
        IQueryContext queryContext,
        IMemoryCache cache,
        IMetadataCache? metadataCache = null,
        IAppLogCollector? appLog = null)
    {
        _controlFactory = controlFactory;
        _tenantFactory = tenantFactory;
        _queryContext = queryContext;
        _cache = cache;
        _metadataCache = metadataCache;
        _appLog = appLog;
    }

    private readonly IMetadataCache? _metadataCache;

    /// <summary>Every activity written here is also handed to the application log (logs database, Application Audit page).</summary>
    private readonly IAppLogCollector? _appLog;

    public async Task RevokeSessionAsync(Guid jwtId, long userId, long? tenantId, string reason, CancellationToken ct = default)
    {
        // Every instance's "not revoked" answers are dropped (shared version) before the revocation is written: the very next request
        // with this token, on any instance, asks SQL again.
        _metadataCache?.Invalidate(MetadataCacheGroups.GlobalTenant, MetadataCacheGroups.Sessions);
        await using var connection = _controlFactory.Create();
        await connection.ExecuteAsync(
            new CommandDefinition(RevokeSessionSql, new { jwtId, userId, tenantId, reason }, cancellationToken: ct));
        _cache.Set(RevokedKey(jwtId), true, RevokedCacheTtl);
    }

    private const string LiveSessionUsersSql = """
        SELECT DISTINCT UserId FROM audit.UserSession
        WHERE TenantId = @tenantId AND UserId IN @userIds AND RevokedOn IS NULL AND ExpiresOn > SYSUTCDATETIME()
        """;

    public async Task<IReadOnlySet<long>> UsersWithLiveSessionsAsync(long tenantId, IReadOnlyCollection<long> userIds, CancellationToken ct = default)
    {
        if (userIds.Count == 0) return new HashSet<long>();
        await using var connection = _controlFactory.Create();
        var live = new HashSet<long>();
        foreach (var chunk in userIds.Chunk(2000))
            live.UnionWith(await connection.QueryAsync<long>(new CommandDefinition(LiveSessionUsersSql, new { tenantId, userIds = chunk }, cancellationToken: ct)));
        return live;
    }

    public async Task<bool> IsSessionRevokedAsync(Guid jwtId, CancellationToken ct = default)
    {
        // Revoked is final: cached long, locally.
        if (_cache.TryGetValue(RevokedKey(jwtId), out bool cachedRevoked) && cachedRevoked)
            return true;

        async Task<bool> ReadAsync()
        {
            await using var connection = _controlFactory.Create();
            return await connection.ExecuteScalarAsync<int>(
                new CommandDefinition(IsSessionRevokedSql, new { jwtId }, cancellationToken: ct)) == 1;
        }

        if (_metadataCache is null)
        {
            var revoked = await ReadAsync();
            // Without the shared cache: "not revoked" only briefly so a logout on another instance lands within seconds.
            _cache.Set(RevokedKey(jwtId), revoked, revoked ? RevokedCacheTtl : NotRevokedCacheTtl);
            return revoked;
        }

        // "Not revoked" lives in the shared-versioned cache (group Sessions): valid only while no instance has revoked a session since —
        // checked on every request, fail closed (unreadable versions = ask SQL).
        var answer = await _metadataCache.GetOrAddAsync(MetadataCacheGroups.GlobalTenant, MetadataCacheGroups.Sessions, jwtId.ToString("N"),
            async () => (await ReadAsync()) ? "1" : "0");
        if (answer == "1") _cache.Set(RevokedKey(jwtId), true, RevokedCacheTtl);
        return answer == "1";
    }

    // ── control-scoped: auth audit ───────────────────────────────────────────

    public async Task RecordLoginAttemptAsync(string emailAttempted, string ipAddress, bool wasSuccessful, long? userId = null, string? failureReason = null, CancellationToken ct = default)
    {
        await using var connection = _controlFactory.Create();
        await connection.ExecuteAsync(
            new CommandDefinition(InsertLoginAttemptSql, new { emailAttempted, ipAddress, wasSuccessful, userId, failureReason }, cancellationToken: ct));
    }

    public async Task CreateSessionAsync(long userId, long tenantId, Guid jwtId, string ipAddress, DateTime expiresOn, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(InsertSessionSql, new { userId, tenantId, jwtId, ipAddress, expiresOn }, transaction, cancellationToken: ct));
            return;
        }
        await using var connection = _controlFactory.Create();
        await connection.ExecuteAsync(
            new CommandDefinition(InsertSessionSql, new { userId, tenantId, jwtId, ipAddress, expiresOn }, cancellationToken: ct));
    }

    public async Task CreateInviteTokenAsync(long userId, long? tenantId, long? tenantRoleId, string tokenHash, DateTime expiresOn, long invitedBy, long? appId = null, long? appRoleId = null, CancellationToken ct = default)
    {
        await using var connection = _controlFactory.Create();
        await connection.ExecuteAsync(
            new CommandDefinition(InsertInviteTokenSql, new { userId, tenantId, tenantRoleId, appId, appRoleId, tokenHash, invitedBy, expiresOn }, cancellationToken: ct));
    }

    public async Task<InviteTokenRecord?> GetInviteTokenByHashAsync(string tokenHash, CancellationToken ct = default)
    {
        await using var connection = _controlFactory.Create();
        return await connection.QuerySingleOrDefaultAsync<InviteTokenRecord>(
            new CommandDefinition(GetInviteTokenByHashSql, new { tokenHash }, cancellationToken: ct));
    }

    public async Task ConsumeInviteTokenAsync(long tokenId, CancellationToken ct = default)
    {
        await using var connection = _controlFactory.Create();
        await connection.ExecuteAsync(
            new CommandDefinition(ConsumeInviteTokenSql, new { id = tokenId }, cancellationToken: ct));
    }

    // ── tenant-scoped: activity log ──────────────────────────────────────────

    public async Task LogActivityAsync(
        string action,
        string entityType,
        string entityId,
        string? entityTitle = null,
        long? appId = null,
        string? oldValues = null,
        string? newValues = null,
        CancellationToken ct = default,
        long? tableId = null,
        long? recordNumber = null)
    {
        entityTitle = WithRecordNumber(entityTitle, recordNumber);
        _appLog?.AddEvent(new AppLogEvent(action, entityType, entityId, entityTitle, appId, tableId, recordNumber, oldValues, newValues));
        await using var connection = await _tenantFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(InsertActivityLogSql, new
        {
            userId    = _queryContext.UserId,
            userName  = _queryContext.UserName,
            userEmail = _queryContext.UserEmail,
            action, entityType, entityId, entityTitle, appId, tableId, recordNumber, oldValues, newValues,
            ipAddress = _queryContext.IpAddress,
        }, cancellationToken: ct));
    }

    /// <summary>"Record modified in Clients" → "Record modified in Clients (Record ID# 125)": the number users know the record by.</summary>
    private static string? WithRecordNumber(string? title, long? recordNumber) =>
        recordNumber is long n ? $"{(string.IsNullOrWhiteSpace(title) ? "Record" : title)} (Record ID# {n})" : title;

    // 9 shared parameters + up to 3 per row (id, Record ID#, title), well under SQL Server's 2,100 limit.
    private const int ActivityLogChunk = 500;

    public async Task LogActivitiesAsync(
        string action,
        string entityType,
        IReadOnlyCollection<string> entityIds,
        string? entityTitle = null,
        long? appId = null,
        System.Data.IDbTransaction? transaction = null,
        CancellationToken ct = default,
        long? tableId = null,
        IReadOnlyList<long>? recordNumbers = null)
    {
        if (entityIds.Count == 0) return;
        if (recordNumbers is not null && recordNumbers.Count != entityIds.Count)
            throw new ArgumentException("One Record ID# is needed per entity id.", nameof(recordNumbers));
        var ids = entityIds as IReadOnlyList<string> ?? entityIds.ToList();
        if (_appLog is not null)
            for (var i = 0; i < ids.Count; i++)
            {
                var number = recordNumbers?[i];
                _appLog.AddEvent(new AppLogEvent(action, entityType, ids[i], WithRecordNumber(entityTitle, number), appId, tableId, number, null, null));
            }
        var connection = transaction?.Connection ?? await _tenantFactory.CreateAsync(ct);
        var ownConnection = transaction is null;
        try
        {
            for (var offset = 0; offset < ids.Count; offset += ActivityLogChunk)
            {
                var size = Math.Min(ActivityLogChunk, ids.Count - offset);
                var parameters = new DynamicParameters(new
                {
                    userId    = _queryContext.UserId,
                    userName  = _queryContext.UserName,
                    userEmail = _queryContext.UserEmail,
                    action, entityType, entityTitle, appId, tableId,
                    ipAddress = _queryContext.IpAddress,
                });
                var tuples = new string[size];
                for (var i = 0; i < size; i++)
                {
                    parameters.Add("e" + i, ids[offset + i]);
                    if (recordNumbers is null)
                    {
                        tuples[i] = $"(@userId, @userName, @userEmail, @action, @entityType, @e{i}, @entityTitle, @appId, @tableId, NULL, NULL, NULL, @ipAddress, SYSUTCDATETIME())";
                    }
                    else
                    {
                        tuples[i] = $"(@userId, @userName, @userEmail, @action, @entityType, @e{i}, @t{i}, @appId, @tableId, @r{i}, NULL, NULL, @ipAddress, SYSUTCDATETIME())";
                        parameters.Add("r" + i, recordNumbers[offset + i]);
                        parameters.Add("t" + i, WithRecordNumber(entityTitle, recordNumbers[offset + i]));
                    }
                }
                var sql = "INSERT INTO audit.ActivityLog (UserId, UserName, UserEmail, Action, EntityType, EntityId, EntityTitle, AppId, TableId, RecordNumber, OldValues, NewValues, IpAddress, OccurredOn) VALUES "
                    + string.Join(",", tuples);
                await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
            }
        }
        finally
        {
            if (ownConnection) await ((IAsyncDisposable)connection).DisposeAsync();
        }
    }

    public async Task<(IReadOnlyList<ActivityLog> Items, int Total)> QueryActivityLogsAsync(
        ActivityLogFilter filter, CancellationToken ct = default)
    {
        var (where, parameters) = BuildWhereClause(filter);
        var offset = (filter.Page - 1) * filter.PageSize;

        var countSql = $"""
            SELECT COUNT(*)
            FROM audit.ActivityLog a
            {where}
            """;

        var dataSql = $"""
            SELECT a.Id, a.UserId, a.UserName, a.UserEmail,
                   a.Action, a.EntityType, a.EntityId, a.EntityTitle, a.AppId, a.TableId, a.RecordNumber, a.OldValues, a.NewValues, a.IpAddress, a.UserAgent, a.OccurredOn
            FROM audit.ActivityLog a
            {where}
            ORDER BY a.OccurredOn DESC
            OFFSET {offset} ROWS FETCH NEXT {filter.PageSize} ROWS ONLY
            """;

        await using var connection = await _tenantFactory.CreateAsync(ct);
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(countSql, parameters, cancellationToken: ct));
        var items = (await connection.QueryAsync<ActivityLog>(new CommandDefinition(dataSql, parameters, cancellationToken: ct))).AsList();
        return (items, total);
    }

    public async Task<(long? AppId, long? TableId)?> FindRecordLogScopeAsync(string entityId, CancellationToken ct = default)
    {
        await using var connection = await _tenantFactory.CreateAsync(ct);
        var row = await connection.QueryFirstOrDefaultAsync<(long? AppId, long? TableId)?>(new CommandDefinition(
            """
            SELECT TOP 1 a.AppId, a.TableId
            FROM audit.ActivityLog a
            WHERE a.EntityType = @recordType AND a.EntityId = @entityId AND a.TableId IS NOT NULL
            ORDER BY a.OccurredOn DESC
            """, new { recordType = PowerBase.Domain.Constants.AuditEntityTypes.Record, entityId }, cancellationToken: ct));
        return row;
    }

    public async Task<IReadOnlyList<ActivityLog>> ExportActivityLogsAsync(
        ActivityLogFilter filter, CancellationToken ct = default)
    {
        var (where, parameters) = BuildWhereClause(filter);

        var sql = $"""
            SELECT a.Id, a.UserId, a.UserName, a.UserEmail,
                   a.Action, a.EntityType, a.EntityId, a.EntityTitle, a.AppId, a.TableId, a.RecordNumber, a.OldValues, a.NewValues, a.IpAddress, a.UserAgent, a.OccurredOn
            FROM audit.ActivityLog a
            {where}
            ORDER BY a.OccurredOn DESC
            """;

        await using var connection = await _tenantFactory.CreateAsync(ct);
        return (await connection.QueryAsync<ActivityLog>(new CommandDefinition(sql, parameters, cancellationToken: ct))).AsList();
    }

    private static (string Clause, object Parameters) BuildWhereClause(ActivityLogFilter filter)
    {
        var conditions = new List<string> { "1=1" };
        if (filter.From.HasValue)                          conditions.Add("a.OccurredOn >= @from");
        if (filter.To.HasValue)                            conditions.Add("a.OccurredOn <= @to");
        if (filter.AppId.HasValue)                         conditions.Add("a.AppId = @appId");
        if (!string.IsNullOrWhiteSpace(filter.Email))      conditions.Add("a.UserEmail = @email");
        if (!string.IsNullOrWhiteSpace(filter.EntityType)) conditions.Add("a.EntityType = @entityType");
        if (!string.IsNullOrWhiteSpace(filter.EntityId)) conditions.Add("a.EntityId = @entityId");
        if (!string.IsNullOrWhiteSpace(filter.Action)) conditions.Add("a.Action = @action");
        // Rows written before migration 100 have no TableId; "App Table" rows still match by their EntityId (the table's public id).
        if (filter.TableId.HasValue)
            conditions.Add("(a.TableId = @tableId OR (a.TableId IS NULL AND a.EntityType = 'AppTable' AND a.EntityId = @tablePublicId))");
        if (filter.RecordNumber.HasValue) conditions.Add("a.RecordNumber = @recordNumber");
        // A viewer who may not see every record of a table must not read the history of its records (old / new values).
        if (filter.ExcludeRecordTableIds is { Count: > 0 })
            conditions.Add("NOT (a.EntityType = @recordType AND a.TableId IN @excludeRecordTableIds)");
        if (filter.ExcludeUnattributedRecords)
            conditions.Add("NOT (a.EntityType = @recordType AND a.TableId IS NULL)");

        var clause = "WHERE " + string.Join(" AND ", conditions);
        var parameters = new
        {
            from       = filter.From,
            to         = filter.To,
            appId      = filter.AppId,
            email      = filter.Email,
            entityType = filter.EntityType,
            entityId = filter.EntityId,
            action = filter.Action,
            tableId = filter.TableId,
            tablePublicId = filter.TablePublicId?.ToString(),
            recordNumber = filter.RecordNumber,
            recordType = PowerBase.Domain.Constants.AuditEntityTypes.Record,
            excludeRecordTableIds = filter.ExcludeRecordTableIds ?? [],
        };
        return (clause, parameters);
    }
}
