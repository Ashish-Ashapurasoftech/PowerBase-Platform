using System.Data;
using Dapper;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

public class AppUserRepository : TenantRepositoryBase, IAppUserRepository
{
    private const string ListByAppIdSql = """
        SELECT
            au.PublicId,
            au.UserPublicId,
            au.UserName,
            au.UserEmail,
            ar.PublicId AS RolePublicId,
            ar.Name     AS RoleName,
            au.Status,
            ISNULL(au.ShowInUserPickers, 1) AS ShowInUserPickers,
            au.CreatedOn,
            CAST(IIF(a.OwnerId = au.UserId, 1, 0) AS BIT) AS IsOwner,
            ISNULL(au.IsFromGroup, 0) AS IsFromGroup,
            g.Name AS GroupName
        FROM meta.AppUser au
        JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
        JOIN meta.App a ON a.Id = au.AppId
        LEFT JOIN meta.[Group] g ON g.Id = au.GroupId AND au.IsFromGroup = 1
        WHERE au.AppId    = @appId
          AND au.IsDeleted = 0
        ORDER BY au.UserName
        """;

    private const string ListForUserPickerSql = """
        WITH RankedUsers AS (
            SELECT
                au.PublicId,
                au.UserPublicId,
                au.UserName,
                au.UserEmail,
                ar.PublicId AS RolePublicId,
                ar.Name     AS RoleName,
                au.Status,
                ISNULL(au.ShowInUserPickers, 1) AS ShowInUserPickers,
                au.CreatedOn,
                CAST(IIF(a.OwnerId = au.UserId, 1, 0) AS BIT) AS IsOwner,
                ISNULL(au.IsFromGroup, 0) AS IsFromGroup,
                g.Name AS GroupName,
                ROW_NUMBER() OVER (
                    PARTITION BY au.UserId 
                    ORDER BY ISNULL(ar.Rank, 999999) ASC, au.CreatedOn ASC
                ) AS rn
            FROM meta.AppUser au
            JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
            JOIN meta.App a ON a.Id = au.AppId
            LEFT JOIN meta.[Group] g ON g.Id = au.GroupId AND au.IsFromGroup = 1
            WHERE au.AppId    = @appId
              AND au.IsDeleted = 0
              AND au.Status    = 'Active'
              AND ISNULL(au.ShowInUserPickers, 1) = 1
        )
        SELECT
            PublicId,
            UserPublicId,
            UserName,
            UserEmail,
            RolePublicId,
            RoleName,
            Status,
            ShowInUserPickers,
            CreatedOn,
            IsOwner,
            IsFromGroup,
            GroupName
        FROM RankedUsers
        WHERE rn = 1
        ORDER BY UserName
        """;

    private const string ListByAppBaseSql = """
        SELECT
            au.PublicId,
            au.UserPublicId,
            au.UserName,
            au.UserEmail,
            ar.PublicId AS RolePublicId,
            ar.Name     AS RoleName,
            au.Status,
            ISNULL(au.ShowInUserPickers, 1) AS ShowInUserPickers,
            au.CreatedOn,
            CAST(IIF(a.OwnerId = au.UserId, 1, 0) AS BIT) AS IsOwner,
            ISNULL(au.IsFromGroup, 0) AS IsFromGroup,
            g.Name AS GroupName
        FROM meta.AppUser au
        JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
        JOIN meta.App a ON a.Id = au.AppId
        LEFT JOIN meta.[Group] g ON g.Id = au.GroupId AND au.IsFromGroup = 1
        {0}
        ORDER BY {1}
        """;

    private const string CountByAppBaseSql = """
        SELECT COUNT(1)
        FROM meta.AppUser au
        JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
        JOIN meta.App a ON a.Id = au.AppId
        LEFT JOIN meta.[Group] g ON g.Id = au.GroupId AND au.IsFromGroup = 1
        {0}
        """;

    private const string GetByAppAndUserSql = """
        SELECT TOP 1 au.Id, au.PublicId, au.AppId, au.UserId, au.UserPublicId, au.UserName, au.UserEmail, au.AppRoleId, au.Status, ISNULL(au.ShowInUserPickers, 1) AS ShowInUserPickers, au.AddedBy, au.CreatedOn, au.UpdatedOn, au.IsDeleted, au.IsFromGroup, au.GroupId
        FROM meta.AppUser au
        JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
        WHERE au.AppId = @appId AND au.UserId = @userId AND au.IsDeleted = 0 AND au.Status = 'Active'
          AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0
        ORDER BY ISNULL(ar.Rank, 999999) ASC, au.CreatedOn ASC
        """;

    private const string GetByPublicIdSql = """
        SELECT Id, PublicId, AppId, UserId, UserPublicId, UserName, UserEmail, AppRoleId, Status, ISNULL(ShowInUserPickers, 1) AS ShowInUserPickers, AddedBy, CreatedOn, UpdatedOn, IsDeleted, IsFromGroup, GroupId
        FROM meta.AppUser
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string GetByAppUserAndRoleSql = """
        SELECT Id, PublicId, AppId, UserId, UserPublicId, UserName, UserEmail, AppRoleId, Status, ISNULL(ShowInUserPickers, 1) AS ShowInUserPickers, AddedBy, CreatedOn, UpdatedOn, IsDeleted, IsFromGroup, GroupId
        FROM meta.AppUser
        WHERE AppId = @appId AND UserId = @userId AND AppRoleId = @appRoleId AND IsDeleted = 0 AND Status = 'Active'
        """;

    private const string InsertSql = """
        IF @isFromGroup = 0 AND EXISTS (SELECT 1 FROM meta.AppUser WHERE AppId = @appId AND UserId = @userId AND AppRoleId = @appRoleId AND IsFromGroup = 0)
        BEGIN
            UPDATE meta.AppUser
            SET IsDeleted = 0, Status = @status, UserName = @userName, UserEmail = @userEmail, UpdatedOn = SYSUTCDATETIME()
            WHERE Id = (
                SELECT TOP 1 Id 
                FROM meta.AppUser 
                WHERE AppId = @appId AND UserId = @userId AND AppRoleId = @appRoleId AND IsFromGroup = 0 
                ORDER BY Id DESC
            );
        END
        ELSE IF @isFromGroup = 1 AND EXISTS (SELECT 1 FROM meta.AppUser WHERE AppId = @appId AND UserId = @userId AND AppRoleId = @appRoleId AND GroupId = @groupId AND IsFromGroup = 1)
        BEGIN
            UPDATE meta.AppUser
            SET IsDeleted = 0, Status = @status, UserName = @userName, UserEmail = @userEmail, UpdatedOn = SYSUTCDATETIME()
            WHERE Id = (
                SELECT TOP 1 Id 
                FROM meta.AppUser 
                WHERE AppId = @appId AND UserId = @userId AND AppRoleId = @appRoleId AND GroupId = @groupId AND IsFromGroup = 1 
                ORDER BY Id DESC
            );
        END
        ELSE
        BEGIN
            INSERT INTO meta.AppUser (PublicId, AppId, UserId, UserPublicId, UserName, UserEmail, AppRoleId, Status, ShowInUserPickers, AddedBy, CreatedOn, IsFromGroup, GroupId)
            VALUES (COALESCE(@publicId, NEWID()), @appId, @userId, @userPublicId, @userName, @userEmail, @appRoleId, @status, 1, @addedBy, SYSUTCDATETIME(), @isFromGroup, @groupId);
        END
        """;

    private const string UpdateRoleSql = """
        UPDATE meta.AppUser
        SET AppRoleId = @appRoleId, UpdatedOn = SYSUTCDATETIME()
        WHERE AppId = @appId AND UserId = @userId AND IsDeleted = 0
        """;

    private const string UpdateRoleByAssignmentSql = """
        UPDATE meta.AppUser
        SET AppRoleId = @appRoleId, UpdatedOn = SYSUTCDATETIME()
        WHERE AppId = @appId AND PublicId = @appUserPublicId AND IsDeleted = 0
        """;

    private const string UpdateShowInUserPickersSql = """
        UPDATE meta.AppUser
        SET ShowInUserPickers = @showInUserPickers, UpdatedOn = SYSUTCDATETIME()
        WHERE AppId = @appId AND UserId = @userId AND IsDeleted = 0
        """;

    private const string UpdateShowInUserPickersByAssignmentSql = """
        UPDATE meta.AppUser
        SET ShowInUserPickers = @showInUserPickers, UpdatedOn = SYSUTCDATETIME()
        WHERE AppId = @appId AND PublicId = @appUserPublicId AND IsDeleted = 0
        """;

    private const string GetUserRoleNameSql = """
        SELECT TOP 1 Name FROM (
            SELECT ar.Name, ISNULL(ar.Rank, 999999) AS SortRank
            FROM meta.AppUser au
            JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
            WHERE au.AppId = @appId AND au.UserId = @userId AND au.IsDeleted = 0
              AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0

            UNION ALL

            SELECT ar.Name, ISNULL(ar.Rank, 999999) AS SortRank
            FROM meta.GroupMember gm
            JOIN meta.[Group] g  ON g.Id  = gm.GroupId
            JOIN meta.GroupApp ga ON ga.GroupId = g.Id
            JOIN meta.AppRole ar  ON ar.Id  = ga.AppRoleId
            WHERE ga.AppId     = @appId
              AND gm.UserId    = @userId
              AND gm.IsDeleted = 0 AND g.IsDeleted = 0 AND ga.IsDeleted = 0
              AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0
        ) AS AllRoles
        ORDER BY SortRank ASC
        """;

    private const string GetUserRolePublicIdSql = """
        SELECT TOP 1 PublicId FROM (
            SELECT ar.PublicId, ISNULL(ar.Rank, 999999) AS SortRank
            FROM meta.AppUser au
            JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
            WHERE au.AppId = @appId AND au.UserId = @userId AND au.IsDeleted = 0
              AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0

            UNION ALL

            SELECT ar.PublicId, ISNULL(ar.Rank, 999999) AS SortRank
            FROM meta.GroupMember gm
            JOIN meta.[Group] g  ON g.Id  = gm.GroupId
            JOIN meta.GroupApp ga ON ga.GroupId = g.Id
            JOIN meta.AppRole ar  ON ar.Id  = ga.AppRoleId
            WHERE ga.AppId     = @appId
              AND gm.UserId    = @userId
              AND gm.IsDeleted = 0 AND g.IsDeleted = 0 AND ga.IsDeleted = 0
              AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0
        ) AS AllRoles
        ORDER BY SortRank ASC
        """;

    private const string GetPermissionFlagsSql = """
        SELECT ar.CanViewRecords, ar.CanAddRecords, ar.CanEditRecords, ar.CanDeleteRecords
        FROM meta.AppUser au
        JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
        JOIN meta.AppRolePermission arp ON arp.AppRoleId = ar.Id
        JOIN meta.Permission p ON p.Id = arp.PermissionId
        WHERE au.AppId = @appId AND au.UserId = @userId AND au.IsDeleted = 0
          AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0
        """;

    private const string GetAppPermissionsSql = """
        SELECT p.Code
        FROM meta.AppUser au
        JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
        JOIN meta.AppRolePermission arp ON arp.AppRoleId = ar.Id
        JOIN meta.Permission p ON p.Id = arp.PermissionId
        WHERE au.AppId = @appId AND au.UserId = @userId AND au.IsDeleted = 0
          AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0
        
        UNION
        
        SELECT p.Code
        FROM meta.GroupMember gm
        JOIN meta.[Group] g ON g.Id = gm.GroupId
        JOIN meta.GroupApp ga ON ga.GroupId = g.Id
        JOIN meta.AppRole ar ON ar.Id = ga.AppRoleId
        JOIN meta.AppRolePermission arp ON arp.AppRoleId = ar.Id
        JOIN meta.Permission p ON p.Id = arp.PermissionId
        WHERE ga.AppId = @appId 
          AND gm.UserId = @userId
          AND gm.IsDeleted = 0 AND g.IsDeleted = 0 AND ga.IsDeleted = 0
          AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0
        """;

    private const string GetUserAppRoleIdsSql = """
        SELECT DISTINCT au.AppRoleId
        FROM meta.AppUser au
        JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
        WHERE au.AppId = @appId AND au.UserId = @userId AND au.IsDeleted = 0
          AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0

        UNION

        SELECT DISTINCT ga.AppRoleId
        FROM meta.GroupMember gm
        JOIN meta.[Group] g ON g.Id = gm.GroupId
        JOIN meta.GroupApp ga ON ga.GroupId = g.Id
        JOIN meta.AppRole ar ON ar.Id = ga.AppRoleId
        WHERE ga.AppId = @appId 
          AND gm.UserId = @userId
          AND gm.IsDeleted = 0 AND g.IsDeleted = 0 AND ga.IsDeleted = 0
          AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0
        """;

    private const string GetUserAppRoleNamesSql = """
        SELECT DISTINCT ar.Name
        FROM meta.AppUser au
        JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
        WHERE au.AppId = @appId AND au.UserId = @userId AND au.IsDeleted = 0
          AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0

        UNION

        SELECT DISTINCT ar.Name
        FROM meta.GroupMember gm
        JOIN meta.[Group] g ON g.Id = gm.GroupId
        JOIN meta.GroupApp ga ON ga.GroupId = g.Id
        JOIN meta.AppRole ar ON ar.Id = ga.AppRoleId
        WHERE ga.AppId = @appId
          AND gm.UserId = @userId
          AND gm.IsDeleted = 0 AND g.IsDeleted = 0 AND ga.IsDeleted = 0
          AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0
        """;

    private const string RemoveSql = """
        UPDATE meta.AppUser
        SET IsDeleted = 1, Status = 'InActive', UpdatedOn = SYSUTCDATETIME()
        WHERE AppId = @appId AND UserId = @userId AND IsDeleted = 0
        """;

    private const string RemoveAssignmentSql = """
        UPDATE meta.AppUser
        SET IsDeleted = 1, Status = 'InActive', UpdatedOn = SYSUTCDATETIME()
        WHERE AppId = @appId AND PublicId = @appUserPublicId AND IsDeleted = 0
        """;

    private readonly IMetadataCache _cache;

    public AppUserRepository(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IMetadataCache cache)
        : base(connectionFactory, queryContext)
    {
        _cache = cache;
    }

    /// <summary>Drops everything cached about who the user is and what their roles allow. Called BEFORE each write below.</summary>
    private void AccessChanging(bool inTransaction = false) => _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Access, inTransaction);

    public async Task<IReadOnlyList<AppUserDetail>> ListByAppIdAsync(long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<AppUserDetail>(
            new CommandDefinition(ListByAppIdSql, new { appId }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<IReadOnlyList<AppUserDetail>> ListForUserPickerAsync(long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<AppUserDetail>(
            new CommandDefinition(ListForUserPickerSql, new { appId }, cancellationToken: ct));
        return results.AsList();
    }

    private static (string WhereSql, DynamicParameters Params) BuildFilterClause(
        long appId,
        string? search,
        IReadOnlyList<string>? roles,
        IReadOnlyList<string>? accessTypes,
        IReadOnlyList<string>? userPickerFilters,
        IReadOnlyList<string>? groups)
    {
        var parameters = new DynamicParameters();
        parameters.Add("appId", appId);

        var conditions = new List<string>
        {
            "au.AppId = @appId",
            "au.IsDeleted = 0"
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            parameters.Add("search", $"%{search.Trim()}%");
            conditions.Add("(au.UserName LIKE @search OR au.UserEmail LIKE @search)");
        }

        // Role filter (multi-select)
        var activeRoles = roles?.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (activeRoles != null && activeRoles.Count > 0)
        {
            parameters.Add("roles", activeRoles);
            conditions.Add("ar.Name IN @roles");
        }

        // Access Type filter (individual vs group)
        var activeAccessTypes = accessTypes?.Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim().ToLowerInvariant()).Distinct().ToList();
        if (activeAccessTypes != null && activeAccessTypes.Count == 1)
        {
            if (activeAccessTypes.Contains("individual"))
            {
                conditions.Add("ISNULL(au.IsFromGroup, 0) = 0");
            }
            else if (activeAccessTypes.Contains("group"))
            {
                conditions.Add("ISNULL(au.IsFromGroup, 0) = 1");
            }
        }

        // User Picker filter (shown vs hidden)
        var activePickerFilters = userPickerFilters?.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().ToLowerInvariant()).Distinct().ToList();
        if (activePickerFilters != null && activePickerFilters.Count == 1)
        {
            if (activePickerFilters.Contains("shown"))
            {
                conditions.Add("ISNULL(au.ShowInUserPickers, 1) = 1");
            }
            else if (activePickerFilters.Contains("hidden"))
            {
                conditions.Add("ISNULL(au.ShowInUserPickers, 1) = 0");
            }
        }

        // Groups filter (multi-select)
        var activeGroups = groups?.Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (activeGroups != null && activeGroups.Count > 0)
        {
            parameters.Add("groups", activeGroups);
            conditions.Add("(au.IsFromGroup = 1 AND g.Name IN @groups)");
        }

        var whereSql = "WHERE " + string.Join(" AND ", conditions);
        return (whereSql, parameters);
    }

    public async Task<IReadOnlyList<AppUserDetail>> ListByAppPagedAsync(
        long appId,
        int page,
        int pageSize,
        string? search,
        IReadOnlyList<string>? roles,
        IReadOnlyList<string>? accessTypes,
        IReadOnlyList<string>? userPickerFilters,
        IReadOnlyList<string>? groups,
        string sortBy,
        bool sortDesc,
        CancellationToken ct = default)
    {
        var column = sortBy.ToLower() switch
        {
            "useremail" => "au.UserEmail",
            "accessvia" => "au.IsFromGroup",
            "rolename"  => "ar.Name",
            "addedon"   => "au.CreatedOn",
            _           => "au.UserName",
        };
        var orderBy = $"{column} {(sortDesc ? "DESC" : "ASC")}";
        var (whereSql, parameters) = BuildFilterClause(appId, search, roles, accessTypes, userPickerFilters, groups);
        parameters.Add("offset", (page - 1) * pageSize);
        parameters.Add("pageSize", pageSize);

        var sql = $"{string.Format(ListByAppBaseSql, whereSql, orderBy)} OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY";

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<AppUserDetail>(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<AppUserDetail>> ListByAppFilteredAsync(
        long appId,
        string? search,
        IReadOnlyList<string>? roles,
        IReadOnlyList<string>? accessTypes,
        IReadOnlyList<string>? userPickerFilters,
        IReadOnlyList<string>? groups,
        string sortBy,
        bool sortDesc,
        CancellationToken ct = default)
    {
        var column = sortBy.ToLower() switch
        {
            "useremail" => "au.UserEmail",
            "accessvia" => "au.IsFromGroup",
            "rolename"  => "ar.Name",
            "addedon"   => "au.CreatedOn",
            _           => "au.UserName",
        };
        var orderBy = $"{column} {(sortDesc ? "DESC" : "ASC")}";
        var (whereSql, parameters) = BuildFilterClause(appId, search, roles, accessTypes, userPickerFilters, groups);

        var sql = string.Format(ListByAppBaseSql, whereSql, orderBy);

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<AppUserDetail>(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<int> CountByAppAsync(
        long appId,
        string? search,
        IReadOnlyList<string>? roles,
        IReadOnlyList<string>? accessTypes,
        IReadOnlyList<string>? userPickerFilters,
        IReadOnlyList<string>? groups,
        CancellationToken ct = default)
    {
        var (whereSql, parameters) = BuildFilterClause(appId, search, roles, accessTypes, userPickerFilters, groups);
        var sql = string.Format(CountByAppBaseSql, whereSql);

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    public async Task<AppUser?> GetByAppAndUserAsync(long appId, long userId, CancellationToken ct = default)
    {
        // Read by the record-level enforcer on every record read. A user who is in the app only through a group has no AppUser row,
        // and the cache stores nothing for a null answer: the answer is wrapped, so "no row" is cached too. Key "appuser2": the old
        // "appuser" entries hold the bare row and must never be read as a wrapper.
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Access, $"appuser2:{appId}:{userId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            return new CachedValue<AppUser?>(await connection.QuerySingleOrDefaultAsync<AppUser>(
                new CommandDefinition(GetByAppAndUserSql, new { appId, userId }, cancellationToken: ct)));
        });
        return cached.Value?.Clone();
    }

    public async Task<AppUser?> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<AppUser>(
            new CommandDefinition(GetByPublicIdSql, new { publicId }, cancellationToken: ct));
    }

    public async Task<AppUser?> GetByAppUserAndRoleAsync(long appId, long userId, long appRoleId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<AppUser>(
            new CommandDefinition(GetByAppUserAndRoleSql, new { appId, userId, appRoleId }, cancellationToken: ct));
    }

    public async Task CreateAsync(AppUser appUser, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        AccessChanging(transaction is not null);
        var parameters = new
        {
            publicId   = appUser.PublicId == Guid.Empty ? (Guid?)null : appUser.PublicId,
            appId      = appUser.AppId,
            userId     = appUser.UserId,
            userPublicId = appUser.UserPublicId,
            userName   = appUser.UserName,
            userEmail  = appUser.UserEmail,
            appRoleId  = appUser.AppRoleId,
            status     = appUser.Status,
            addedBy    = QueryContext.UserId,
            isFromGroup = appUser.IsFromGroup,
            groupId    = appUser.GroupId
        };

        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(InsertSql, parameters, transaction, cancellationToken: ct));
            return;
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(InsertSql, parameters, cancellationToken: ct));
    }

    public async Task UpdateRoleAsync(long appId, long userId, long newRoleId, CancellationToken ct = default)
    {
        AccessChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(UpdateRoleSql, new { appId, userId, appRoleId = newRoleId }, cancellationToken: ct));
    }

    public async Task UpdateRoleByAssignmentAsync(long appId, Guid appUserPublicId, long newRoleId, CancellationToken ct = default)
    {
        AccessChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(UpdateRoleByAssignmentSql, new { appId, appUserPublicId, appRoleId = newRoleId }, cancellationToken: ct));
    }

    public async Task UpdateShowInUserPickersAsync(long appId, long userId, bool showInUserPickers, CancellationToken ct = default)
    {
        AccessChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(UpdateShowInUserPickersSql, new { appId, userId, showInUserPickers }, cancellationToken: ct));
    }

    public async Task UpdateShowInUserPickersByAssignmentAsync(long appId, Guid appUserPublicId, bool showInUserPickers, CancellationToken ct = default)
    {
        AccessChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(UpdateShowInUserPickersByAssignmentSql, new { appId, appUserPublicId, showInUserPickers }, cancellationToken: ct));
    }

    public async Task<string?> GetUserRoleNameAsync(long appId, long userId, CancellationToken ct = default)
    {
        // Asked on every app entry (GET /apps/{id}/permissions). "No role" is cached too: a role assignment writes Access first.
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Access, $"rolename:{appId}:{userId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            return new CachedValue<string?>(await connection.ExecuteScalarAsync<string?>(
                new CommandDefinition(GetUserRoleNameSql, new { appId, userId }, cancellationToken: ct)));
        });
        return cached.Value;
    }

    public async Task<Guid?> GetUserRolePublicIdAsync(long appId, long userId, CancellationToken ct = default)
    {
        // The user's highest-ranked role: asked when a form or a default report is resolved, and by every user / role management
        // handler. "No role" is cached too; assignments, group and role writes drop Access first (same as GetUserRoleNameAsync).
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Access, $"rolepublicid:{appId}:{userId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            return new CachedValue<Guid?>(await connection.ExecuteScalarAsync<Guid?>(
                new CommandDefinition(GetUserRolePublicIdSql, new { appId, userId }, cancellationToken: ct)));
        });
        return cached.Value;
    }

    public async Task<IReadOnlySet<string>> GetUserAppPermissionsAsync(long appId, long userId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<IReadOnlySet<string>>(QueryContext.TenantId, MetadataCacheGroups.Access, $"appperms:{appId}:{userId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var result = await connection.QueryAsync<string>(
                new CommandDefinition(GetAppPermissionsSql, new { appId, userId }, cancellationToken: ct));
            return result.ToHashSet();
        });
        return cached.ToHashSet();
    }

    public async Task RemoveAsync(long appId, long userId, CancellationToken ct = default)
    {
        AccessChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(RemoveSql, new { appId, userId }, cancellationToken: ct));
    }

    public async Task RemoveAssignmentAsync(long appId, Guid appUserPublicId, CancellationToken ct = default)
    {
        AccessChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(RemoveAssignmentSql, new { appId, appUserPublicId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<long>> GetUserAppRoleIdsAsync(long appId, long userId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<long>>(QueryContext.TenantId, MetadataCacheGroups.Access, $"approles:{appId}:{userId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var result = await connection.QueryAsync<long>(
                new CommandDefinition(GetUserAppRoleIdsSql, new { appId, userId }, cancellationToken: ct));
            return result.ToList();
        });
        return cached.ToList();
    }

    public async Task<IReadOnlyList<string>> GetUserAppRoleNamesAsync(long appId, long userId, CancellationToken ct = default)
    {
        // GET /apps/{id}/my-roles. Role renames and assignments write Access first (AppRoleRepository, this repository, GroupRepository).
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<string>>(QueryContext.TenantId, MetadataCacheGroups.Access, $"rolenames:{appId}:{userId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var result = await connection.QueryAsync<string>(
                new CommandDefinition(GetUserAppRoleNamesSql, new { appId, userId }, cancellationToken: ct));
            return result.ToList();
        });
        return cached.ToList();
    }

    public async Task<PowerBase.Application.Groups.Queries.GetUserEffectivePermissions.UserEffectivePermissionsDto> GetUserEffectivePermissionsAsync(Guid userPublicId, CancellationToken ct = default)
    {
        await using var conn = await ConnectionFactory.CreateAsync(ct);

        const string GetAppUsersSql = @"
            SELECT au.Id AS AppUserId, au.AppId, a.PublicId AS AppPublicId, a.Name AS AppName, 
                   au.UserName, au.UserEmail, au.UserPublicId,
                   au.AppRoleId AS DirectRoleId, ar.PublicId AS DirectRolePublicId, ar.Name AS DirectRoleName
              FROM meta.AppUser au
              INNER JOIN meta.App a ON a.Id = au.AppId
              LEFT JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
              WHERE au.UserPublicId = @userPublicId AND au.IsDeleted = 0 AND a.IsDeleted = 0
              
            UNION
            
            SELECT NULL AS AppUserId, a.Id AS AppId, a.PublicId AS AppPublicId, a.Name AS AppName,
                   (SELECT TOP 1 UserName FROM meta.AppUser WHERE UserPublicId = @userPublicId AND IsDeleted = 0) AS UserName,
                   (SELECT TOP 1 UserEmail FROM meta.AppUser WHERE UserPublicId = @userPublicId AND IsDeleted = 0) AS UserEmail,
                   @userPublicId AS UserPublicId,
                   NULL AS DirectRoleId, NULL AS DirectRolePublicId, NULL AS DirectRoleName
              FROM meta.GroupMember gm
              INNER JOIN meta.[Group] g ON g.Id = gm.GroupId
              INNER JOIN meta.GroupApp ga ON ga.GroupId = g.Id
              INNER JOIN meta.App a ON a.Id = ga.AppId
              CROSS APPLY (
                  SELECT TOP 1 au.UserId 
                  FROM meta.AppUser au 
                  WHERE au.UserPublicId = @userPublicId AND au.IsDeleted = 0
              ) u
              WHERE gm.UserId = u.UserId
                AND gm.IsDeleted = 0 AND g.IsDeleted = 0 AND ga.IsDeleted = 0 AND a.IsDeleted = 0
                AND NOT EXISTS (
                    SELECT 1 FROM meta.AppUser au2 
                    WHERE au2.AppId = a.Id AND au2.UserPublicId = @userPublicId AND au2.IsDeleted = 0
                );";

        var appUsers = (await conn.QueryAsync<dynamic>(GetAppUsersSql, new { userPublicId })).ToList();
        if (appUsers.Count == 0)
        {
            return new PowerBase.Application.Groups.Queries.GetUserEffectivePermissions.UserEffectivePermissionsDto
            {
                UserPublicId = userPublicId,
                Apps = new()
            };
        }

        var userName = appUsers[0].UserName;
        var userEmail = appUsers[0].UserEmail;

        const string GetInheritedRolesSql = @"
            SELECT gm.UserId, ga.AppId, g.PublicId AS GroupPublicId, g.Name AS GroupName, 
                   ar.PublicId AS AppRolePublicId, ar.Name AS AppRoleName
              FROM meta.GroupMember gm
              INNER JOIN meta.[Group] g ON g.Id = gm.GroupId
              INNER JOIN meta.GroupApp ga ON ga.GroupId = g.Id
              INNER JOIN meta.AppRole ar ON ar.Id = ga.AppRoleId
              CROSS APPLY (
                  SELECT TOP 1 au.UserId 
                  FROM meta.AppUser au 
                  WHERE au.UserPublicId = @userPublicId AND au.IsDeleted = 0
              ) u
              WHERE gm.UserId = u.UserId 
                AND gm.IsDeleted = 0 AND g.IsDeleted = 0 AND ga.IsDeleted = 0;";

        var inheritedRoles = (await conn.QueryAsync<dynamic>(GetInheritedRolesSql, new { userPublicId })).ToList();

        var resultApps = new List<PowerBase.Application.Groups.Queries.GetUserEffectivePermissions.AppPermissionDetailDto>();
        foreach (var au in appUsers)
        {
            var appId = (long)au.AppId;

            var appInherited = inheritedRoles
                .Where(r => (long)r.AppId == appId)
                .Select(r => new PowerBase.Application.Groups.Queries.GetUserEffectivePermissions.InheritedRoleDto
                {
                    GroupPublicId = r.GroupPublicId,
                    GroupName = r.GroupName,
                    AppRolePublicId = r.AppRolePublicId,
                    AppRoleName = r.AppRoleName
                }).ToList();

            const string GetPermissionsSql = @"
                SELECT p.Code
                FROM meta.AppUser au
                JOIN meta.AppRole ar ON ar.Id = au.AppRoleId
                JOIN meta.AppRolePermission arp ON arp.AppRoleId = ar.Id
                JOIN meta.Permission p ON p.Id = arp.PermissionId
                WHERE au.AppId = @appId AND au.UserPublicId = @userPublicId AND au.IsDeleted = 0
                  AND ar.IsDeleted = 0 AND ISNULL(ar.IsDisabled, 0) = 0
                
                UNION
                
                SELECT p.Code
                FROM meta.GroupMember gm
                JOIN meta.[Group] g ON g.Id = gm.GroupId
                JOIN meta.GroupApp ga ON ga.GroupId = g.Id
                JOIN meta.AppRole ar ON ar.Id = ga.AppRoleId
                JOIN meta.AppRolePermission arp ON arp.AppRoleId = ar.Id
                JOIN meta.Permission p ON p.Id = arp.PermissionId
                CROSS APPLY (
                    SELECT TOP 1 au.UserId 
                    FROM meta.AppUser au 
                    WHERE au.UserPublicId = @userPublicId AND au.IsDeleted = 0
                ) u
                WHERE ga.AppId = @appId 
                  AND gm.UserId = u.UserId 
                  AND gm.IsDeleted = 0 
                  AND g.IsDeleted = 0 
                  AND ga.IsDeleted = 0
                  AND ar.IsDeleted = 0
                  AND ISNULL(ar.IsDisabled, 0) = 0;";

            var permissions = (await conn.QueryAsync<string>(GetPermissionsSql, new { appId, userPublicId })).ToList();

            resultApps.Add(new PowerBase.Application.Groups.Queries.GetUserEffectivePermissions.AppPermissionDetailDto
            {
                AppPublicId = au.AppPublicId,
                AppName = au.AppName,
                DirectRoleName = au.DirectRoleName,
                InheritedRoles = appInherited,
                ConsolidatedPermissions = permissions
            });
        }

        return new PowerBase.Application.Groups.Queries.GetUserEffectivePermissions.UserEffectivePermissionsDto
        {
            UserPublicId = userPublicId,
            UserName = userName,
            UserEmail = userEmail,
            Apps = resultApps
        };
    }
}
