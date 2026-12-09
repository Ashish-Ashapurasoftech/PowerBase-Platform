using System.Data;
using Dapper;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

public class AppRoleRepository : TenantRepositoryBase, IAppRoleRepository
{
    private const string ListDetailsByAppIdSql = """
        SELECT r.Id, r.PublicId, r.AppId, r.Name, r.IsDefault, r.IsSystem, ISNULL(r.IsDisabled, 0) AS IsDisabled,
               r.ManageableRolesType, r.Rank,
               hp.PublicId AS HomePagePublicId,
               ISNULL(STRING_AGG(p.Code, ','), '') AS PermissionsString
        FROM meta.AppRole r
        LEFT JOIN meta.Page hp ON hp.Id = r.HomePageId AND hp.IsDeleted = 0
        LEFT JOIN meta.AppRolePermission arp ON arp.AppRoleId = r.Id
        LEFT JOIN meta.Permission p ON p.Id = arp.PermissionId
        WHERE r.AppId = @appId AND r.IsDeleted = 0
        GROUP BY r.Id, r.PublicId, r.AppId, r.Name, r.IsDefault, r.IsSystem, r.IsDisabled, r.ManageableRolesType, r.Rank, hp.PublicId
        ORDER BY ISNULL(r.Rank, 999999) ASC, r.Name
        """;

    private const string DeleteRolePermissionsSql = """
        DELETE FROM meta.AppRolePermission WHERE AppRoleId = @appRoleId
        """;

    private const string InsertRolePermissionsSql = """
        INSERT INTO meta.AppRolePermission (AppRoleId, PermissionId)
        SELECT @appRoleId, Id FROM meta.Permission WHERE Code IN @codes
        """;

    private const string SoftDeleteSql = """
        UPDATE meta.AppRole
        SET IsDeleted = 1
        WHERE PublicId = @publicId AND IsSystem = 0 AND IsDeleted = 0
        """;

    private const string GetByPublicIdSql = """
        SELECT Id, PublicId, AppId, Name, IsDefault, IsSystem, ISNULL(IsDisabled, 0) AS IsDisabled, ManageableRolesType, Rank, HomePageId
        FROM meta.AppRole
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string NameExistsSql = """
        SELECT CASE WHEN EXISTS (
            SELECT 1 FROM meta.AppRole
            WHERE AppId = @appId AND Name = @name AND IsDeleted = 0
              AND (@excludeRoleId IS NULL OR Id <> @excludeRoleId)
        ) THEN 1 ELSE 0 END
        """;

    private const string InsertSql = """
        INSERT INTO meta.AppRole (AppId, Name, IsDefault, IsSystem, CreatedBy, ManageableRolesType, Rank)
        OUTPUT inserted.Id, inserted.PublicId
        VALUES (@appId, @name, @isDefault, @isSystem, @createdBy, @manageableRolesType, @rank)
        """;

    private const string UpdateNameSql = """
        UPDATE meta.AppRole
        SET Name = @name
        WHERE Id = @roleId AND IsDeleted = 0
        """;

    private const string UnsetDefaultSql = """
        UPDATE meta.AppRole
        SET IsDefault = 0
        WHERE AppId = @appId AND IsDeleted = 0 AND IsDefault = 1
        """;

    private const string SetRoleDefaultSql = """
        UPDATE meta.AppRole
        SET IsDefault = 1
        WHERE Id = @roleId AND IsDeleted = 0
        """;

    private readonly IMetadataCache _cache;

    public AppRoleRepository(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IMetadataCache cache)
        : base(connectionFactory, queryContext)
    {
        _cache = cache;
    }

    /// <summary>Drops everything cached about who the user is and what their roles allow. Called BEFORE each write below.</summary>
    private void AccessChanging(bool inTransaction = false) => _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Access, inTransaction);

    private const string ListIdsIncludingDeletedSql = """
        SELECT Id, PublicId, IsSystem
        FROM meta.AppRole
        WHERE AppId = @appId
        ORDER BY Id
        """;

    public async Task<IReadOnlyList<(long Id, Guid PublicId, bool IsSystem)>> ListIdsIncludingDeletedAsync(long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<(long Id, Guid PublicId, bool IsSystem)>(
            new CommandDefinition(ListIdsIncludingDeletedSql, new { appId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<AppRoleDetail>> ListDetailsByAppIdAsync(long appId, CancellationToken ct = default)
    {
        // Read on every app entry (home page resolution), by formulas that call UserRoles() and by every Roles / role-assignment screen.
        // Every write that changes a role, its permissions, hierarchy, default flag, home page or the page it points at drops Access.
        // The records are immutable; each caller gets its own list.
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<AppRoleDetail>>(QueryContext.TenantId, MetadataCacheGroups.Access, $"roledetails:{appId}",
            () => LoadDetailsByAppIdAsync(appId, ct));
        return cached.ToList();
    }

    private async Task<IReadOnlyList<AppRoleDetail>> LoadDetailsByAppIdAsync(long appId, CancellationToken ct)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync(
            new CommandDefinition(ListDetailsByAppIdSql, new { appId }, cancellationToken: ct));

        // Fetch manageable roles mappings for this app
        const string manageableSql = """
            SELECT mp.AppRoleId, r.PublicId AS AllowedPublicId
            FROM meta.AppRoleManageableRole mp
            JOIN meta.AppRole r ON r.Id = mp.ManageableRoleId
            JOIN meta.AppRole parent ON parent.Id = mp.AppRoleId
            WHERE parent.AppId = @appId AND r.IsDeleted = 0
            """;
        var manageableResults = await connection.QueryAsync(
            new CommandDefinition(manageableSql, new { appId }, cancellationToken: ct));

        var manageableMap = manageableResults
            .GroupBy(x => (long)x.AppRoleId)
            .ToDictionary(g => g.Key, g => g.Select(x => (Guid)x.AllowedPublicId).ToList());

        return results.Select(r => {
            long id = (long)r.Id;
            var manageableList = manageableMap.TryGetValue(id, out var list) ? list : new List<Guid>();
            return new AppRoleDetail(
                id, 
                (Guid)r.PublicId, 
                (long)r.AppId, 
                (string)r.Name, 
                (bool)r.IsDefault, 
                (bool)r.IsSystem,
                ((string)r.PermissionsString).Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(),
                (string)(r.ManageableRolesType ?? "None"),
                r.Rank == null ? (int?)null : (int)r.Rank,
                manageableList,
                (Guid?)r.HomePagePublicId,
                (bool)r.IsDisabled
            );
        }).ToList();
    }

    public async Task<AppRole?> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        // Resolved by the permission check of every role endpoint and by every role / user-management handler. A role that does not
        // exist (or was deleted) is not cached (the cache stores no null); every write to meta.AppRole drops Access first.
        var cached = await _cache.GetOrAddAsync<AppRole?>(QueryContext.TenantId, MetadataCacheGroups.Access, $"role:{publicId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            return await connection.QuerySingleOrDefaultAsync<AppRole>(
                new CommandDefinition(GetByPublicIdSql, new { publicId }, cancellationToken: ct));
        });
        return cached?.Clone();
    }

    public async Task<bool> NameExistsInAppAsync(long appId, string name, long? excludeRoleId = null, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(NameExistsSql, new { appId, name, excludeRoleId }, cancellationToken: ct));
    }

    public async Task UpdateNameAsync(long roleId, string name, CancellationToken ct = default)
    {
        AccessChanging(); // role names are cached (GetUserRoleNameAsync / GetUserAppRoleNamesAsync)
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(UpdateNameSql, new { roleId, name }, cancellationToken: ct));
    }

    public async Task SetDisabledAsync(long roleId, bool isDisabled, CancellationToken ct = default)
    {
        AccessChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE meta.AppRole SET IsDisabled = @isDisabled WHERE Id = @roleId AND IsDeleted = 0",
            new { roleId, isDisabled }, cancellationToken: ct));
    }

    public async Task SetDefaultAsync(long appId, long roleId, CancellationToken ct = default)
    {
        AccessChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            await connection.ExecuteAsync(
                new CommandDefinition(UnsetDefaultSql, new { appId }, transaction: transaction, cancellationToken: ct));
            await connection.ExecuteAsync(
                new CommandDefinition(SetRoleDefaultSql, new { roleId }, transaction: transaction, cancellationToken: ct));
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    public async Task SetHomePageAsync(long roleId, long? pageId, CancellationToken ct = default)
    {
        AccessChanging(); // a role's home page is always visible to its users: the cached nav pages (PageRepository) depend on it
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE meta.AppRole SET HomePageId = @pageId WHERE Id = @roleId AND IsDeleted = 0",
            new { roleId, pageId }, cancellationToken: ct));
    }

    /// <summary>One role's "User interface" settings JSON, cached per role. Most roles have none, and the cache stores nothing for a
    /// null answer, so the value is wrapped. Read on every app entry (GET /apps/{id}/permissions).</summary>
    private async Task<string?> UiSettingsOfRoleAsync(long roleId, CancellationToken ct)
    {
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Access, $"uisettings:{roleId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            return new CachedValue<string?>(await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT UiSettingsJson FROM meta.AppRole WHERE Id = @roleId AND IsDeleted = 0",
                new { roleId }, cancellationToken: ct)));
        });
        return cached.Value;
    }

    public async Task<string?> GetUiSettingsJsonAsync(long roleId, CancellationToken ct = default) =>
        await UiSettingsOfRoleAsync(roleId, ct);

    public async Task SetUiSettingsJsonAsync(long roleId, string? json, CancellationToken ct = default)
    {
        AccessChanging(); // the settings are cached per role (UiSettingsOfRoleAsync) and served with every app entry
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE meta.AppRole SET UiSettingsJson = @json WHERE Id = @roleId AND IsDeleted = 0",
            new { roleId, json }, cancellationToken: ct));
    }

    public async Task<IReadOnlyDictionary<long, string>> GetUiSettingsJsonsAsync(IReadOnlyCollection<long> roleIds, CancellationToken ct = default)
    {
        if (roleIds.Count == 0) return new Dictionary<long, string>();
        var distinct = roleIds.Distinct().ToList();
        var perRole = await Task.WhenAll(distinct.Select(async id => (RoleId: id, Json: await UiSettingsOfRoleAsync(id, ct))));
        return perRole.Where(r => r.Json is not null).ToDictionary(r => r.RoleId, r => r.Json!);
    }

    public async Task<(long Id, Guid PublicId)> CreateAsync(AppRole role, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        AccessChanging(transaction is not null);
        var parameters = new { 
            appId = role.AppId, 
            name = role.Name, 
            isDefault = role.IsDefault, 
            isSystem = role.IsSystem, 
            createdBy = QueryContext.UserId,
            manageableRolesType = role.ManageableRolesType ?? "None",
            rank = role.Rank
        };

        if (transaction is not null)
            return await transaction.Connection!.QuerySingleAsync<(long Id, Guid PublicId)>(
                new CommandDefinition(InsertSql, parameters, transaction, cancellationToken: ct));

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleAsync<(long Id, Guid PublicId)>(
            new CommandDefinition(InsertSql, parameters, cancellationToken: ct));
    }

    public async Task SetPermissionsAsync(long appRoleId, IReadOnlyList<string> permissionCodes, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        AccessChanging(transaction is not null);
        if (transaction != null)
        {
            await transaction.Connection!.ExecuteAsync(new CommandDefinition(DeleteRolePermissionsSql, new { appRoleId }, transaction, cancellationToken: ct));
            if (permissionCodes.Any())
                await transaction.Connection!.ExecuteAsync(new CommandDefinition(InsertRolePermissionsSql, new { appRoleId, codes = permissionCodes }, transaction, cancellationToken: ct));
        }
        else
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            await conn.ExecuteAsync(new CommandDefinition(DeleteRolePermissionsSql, new { appRoleId }, cancellationToken: ct));
            if (permissionCodes.Any())
                await conn.ExecuteAsync(new CommandDefinition(InsertRolePermissionsSql, new { appRoleId, codes = permissionCodes }, cancellationToken: ct));
        }
    }

    public async Task DeleteAsync(Guid publicId, CancellationToken ct = default)
    {
        AccessChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(SoftDeleteSql, new { publicId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Guid>> GetManageableRolePublicIdsAsync(long roleId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT r.PublicId
            FROM meta.AppRoleManageableRole mp
            JOIN meta.AppRole r ON r.Id = mp.ManageableRoleId
            WHERE mp.AppRoleId = @roleId AND r.IsDeleted = 0
            """;
        // Read by every user-management handler to decide which roles the caller may hand out. UpdateRoleHierarchyAsync (the only
        // writer of meta.AppRoleManageableRole) and role deletes drop Access first. Each caller gets its own list.
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<Guid>>(QueryContext.TenantId, MetadataCacheGroups.Access, $"manageable:{roleId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var results = await connection.QueryAsync<Guid>(new CommandDefinition(sql, new { roleId }, cancellationToken: ct));
            return results.ToList();
        });
        return cached.ToList();
    }

    public async Task UpdateRoleHierarchyAsync(Guid publicId, string manageableRolesType, int? rank, IReadOnlyList<Guid> manageableRolePublicIds, CancellationToken ct = default)
    {
        AccessChanging();
        const string getRoleSql = "SELECT Id, AppId FROM meta.AppRole WHERE PublicId = @publicId AND IsDeleted = 0";
        const string updateRoleSql = """
            UPDATE meta.AppRole
            SET ManageableRolesType = @manageableRolesType, Rank = @rank
            WHERE Id = @id
            """;
        const string clearManageableSql = "DELETE FROM meta.AppRoleManageableRole WHERE AppRoleId = @roleId";
        const string insertManageableSql = """
            INSERT INTO meta.AppRoleManageableRole (AppRoleId, ManageableRoleId)
            SELECT @roleId, Id FROM meta.AppRole WHERE PublicId = @allowedPublicId AND AppId = @appId AND IsDeleted = 0
            """;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        if (connection.State != ConnectionState.Open) connection.Open();
        
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            var roleInfo = await connection.QuerySingleOrDefaultAsync(
                new CommandDefinition(getRoleSql, new { publicId }, transaction, cancellationToken: ct));
            
            if (roleInfo == null)
                throw new NotFoundException("AppRole", publicId);

            long roleId = (long)roleInfo.Id;
            long appId = (long)roleInfo.AppId;

            // 1. Update AppRole fields
            await connection.ExecuteAsync(
                new CommandDefinition(updateRoleSql, new { id = roleId, manageableRolesType, rank }, transaction, cancellationToken: ct));

            // 2. Clear manageable list
            await connection.ExecuteAsync(
                new CommandDefinition(clearManageableSql, new { roleId }, transaction, cancellationToken: ct));

            // 3. Re-insert manageable list
            if (manageableRolePublicIds != null && manageableRolePublicIds.Any())
            {
                foreach (var allowedPublicId in manageableRolePublicIds)
                {
                    await connection.ExecuteAsync(
                        new CommandDefinition(insertManageableSql, new { roleId, allowedPublicId, appId }, transaction, cancellationToken: ct));
                }
            }

            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }
}
