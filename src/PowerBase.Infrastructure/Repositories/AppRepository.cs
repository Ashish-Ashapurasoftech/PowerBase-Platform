using Dapper;
using Microsoft.Extensions.Configuration;
using System.IO;
using System.Linq;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;
using PowerBase.Application.Common.Models;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

public class AppRepository : TenantRepositoryBase, IAppRepository
{
    private const string SelectColumns = "Id, PublicId, OwnerId, OwnerName, Name, Description, Icon, Color, Status, Formatting, TimeZoneId, SecurityOptions, IsEncrypted, Branding, LayoutSettings, IsDeleted, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy, DeletedOn, DeletedBy, RowVersion";

    private const string GetByPublicIdSql = $"""
        SELECT {SelectColumns}
        FROM meta.App
        WHERE PublicId = @publicId
          AND IsDeleted = 0
        """;

    private const string GetByIdSql = $"""
        SELECT {SelectColumns}
        FROM meta.App
        WHERE Id = @id
          AND IsDeleted = 0
        """;

    private const string ListSql = $"""
        SELECT {SelectColumns}
        FROM meta.App
        WHERE IsDeleted = 0
        ORDER BY Name
        OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
        """;

    private const string CountSql = """
        SELECT COUNT(1)
        FROM meta.App
        WHERE IsDeleted = 0
        """;

    private const string ListAllSql = $"""
        SELECT {SelectColumns}
        FROM meta.App
        WHERE IsDeleted = 0
        ORDER BY Name
        """;

    private const string ListByUserSqlTemplate = """
        SELECT DISTINCT a.Id, a.PublicId, a.OwnerId, a.OwnerName, a.Name, a.Description, a.Icon, a.Color,
               a.Status, a.IsEncrypted, a.IsDeleted, a.CreatedOn, a.CreatedBy, a.ModifiedOn, a.ModifiedBy,
               a.DeletedOn, a.DeletedBy, a.RowVersion
        FROM meta.App a
        WHERE a.IsDeleted  = 0
          AND a.Status     = @Status
          {1}
          AND (
              EXISTS (
                  SELECT 1 FROM meta.AppUser au
                  WHERE au.AppId = a.Id AND au.UserId = @userId AND au.IsDeleted = 0
              )
              OR EXISTS (
                  SELECT 1
                  FROM meta.GroupMember gm
                  JOIN meta.[Group] g  ON g.Id  = gm.GroupId
                  JOIN meta.GroupApp ga ON ga.GroupId = g.Id
                  WHERE ga.AppId = a.Id
                    AND gm.UserId  = @userId
                    AND gm.IsDeleted = 0 AND g.IsDeleted = 0 AND ga.IsDeleted = 0
              )
          )
        ORDER BY {0}
        OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
        """;

    /// <summary>Whitelists sortField -> a safe ORDER BY column expression — never interpolate the
    ///  caller-supplied field directly into SQL. Unknown/omitted fields fall back to the previous
    ///  fixed Name-ascending order so existing callers (and this whitelist's DEFAULT branch) don't
    ///  see any behavior change.</summary>
    private static string ResolveAppSortColumn(string? sortField, bool sortDescending)
    {
        var column = sortField?.Trim().ToLowerInvariant() switch
        {
            "name" => "a.Name",
            "ownername" => "a.OwnerName",
            "createdon" => "a.CreatedOn",
            "status" => "a.Status",
            _ => "a.Name",
        };
        return sortDescending ? $"{column} DESC" : $"{column} ASC";
    }

    private const string CountByUserSqlTemplate = """
        SELECT COUNT(DISTINCT a.Id)
        FROM meta.App a
        WHERE a.IsDeleted = 0
          {0}
          AND (
              EXISTS (
                  SELECT 1 FROM meta.AppUser au
                  WHERE au.AppId = a.Id AND au.UserId = @userId AND au.IsDeleted = 0
              )
              OR EXISTS (
                  SELECT 1
                  FROM meta.GroupMember gm
                  JOIN meta.[Group] g  ON g.Id  = gm.GroupId
                  JOIN meta.GroupApp ga ON ga.GroupId = g.Id
                  WHERE ga.AppId = a.Id
                    AND gm.UserId  = @userId
                    AND gm.IsDeleted = 0 AND g.IsDeleted = 0 AND ga.IsDeleted = 0
              )
          )
        """;

    private const string ListAllByUserSql = """
        SELECT DISTINCT a.Id, a.PublicId, a.OwnerId, a.OwnerName, a.Name, a.Description, a.Icon, a.Color,
               a.Status, a.Formatting, a.TimeZoneId, a.SecurityOptions, a.IsEncrypted, a.IsDeleted, a.CreatedOn, a.CreatedBy, a.ModifiedOn, a.ModifiedBy,
               a.DeletedOn, a.DeletedBy, a.RowVersion
        FROM meta.App a
        WHERE a.IsDeleted = 0
          AND (
              EXISTS (
                  SELECT 1 FROM meta.AppUser au
                  WHERE au.AppId = a.Id AND au.UserId = @userId AND au.IsDeleted = 0
              )
              OR EXISTS (
                  SELECT 1
                  FROM meta.GroupMember gm
                  JOIN meta.[Group] g  ON g.Id  = gm.GroupId
                  JOIN meta.GroupApp ga ON ga.GroupId = g.Id
                  WHERE ga.AppId = a.Id
                    AND gm.UserId  = @userId
                    AND gm.IsDeleted = 0 AND g.IsDeleted = 0 AND ga.IsDeleted = 0
              )
          )
        ORDER BY a.Name
        """;

    private const string NameExistsSql = """
        SELECT CAST(CASE WHEN EXISTS (
            SELECT 1 FROM meta.App
            WHERE Name = @name AND IsDeleted = 0
        ) THEN 1 ELSE 0 END AS BIT)
        """;

    private const string GetIdByPublicIdSql = """
        SELECT Id FROM meta.App
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string GetPublicIdByIdSql = """
        SELECT PublicId FROM meta.App
        WHERE Id = @appId AND IsDeleted = 0
        """;

    private const string GetTimeZoneIdByIdSql = """
        SELECT TimeZoneId FROM meta.App
        WHERE Id = @appId AND IsDeleted = 0
        """;

    private const string InsertSql = """
        INSERT INTO meta.App (OwnerId, OwnerName, Name, Description, Icon, Color, Status, Formatting, TimeZoneId, SecurityOptions, IsEncrypted, IsDeleted, CreatedOn, CreatedBy)
        OUTPUT INSERTED.PublicId, INSERTED.Id
        VALUES (@ownerId, @ownerName, @name, @description, @icon, @color, @status, @formatting, @timeZoneId, @securityOptions, @isEncrypted, 0, SYSUTCDATETIME(), @createdBy)
        """;

    private const string SetDefaultRoleSql = """
        UPDATE meta.App
        SET DefaultAppRoleId = @roleId
        WHERE Id = @appId AND IsDeleted = 0
        """;

    private const string GetDefaultRoleIdSql = """
        SELECT DefaultAppRoleId FROM meta.App
        WHERE Id = @appId AND IsDeleted = 0
        """;

    private const string UpdateSql = """
        UPDATE meta.App
        SET Name        = @name,
            Description = @description,
            Icon        = @icon,
            Color       = @color,
            Formatting  = @formatting,
            SecurityOptions = @securityOptions,
            IsEncrypted = @isEncrypted,
            ModifiedOn  = SYSUTCDATETIME(),
            ModifiedBy  = @modifiedBy
        WHERE PublicId  = @publicId
          AND IsDeleted = 0
        """;

    private const string UpdateBrandingSql = """
        UPDATE meta.App
        SET Branding       = @branding,
            LayoutSettings = @layoutSettings,
            ModifiedOn     = SYSUTCDATETIME(),
            ModifiedBy     = @modifiedBy
        WHERE PublicId  = @publicId
          AND IsDeleted = 0
        """;

    /// <summary>Sets the zone and keeps the Formatting JSON's Date.TimeZone in step with it, merging into the JSON that is there
    /// (every other formatting setting is left alone, a missing or unreadable JSON starts a new one).</summary>
    private const string UpdateTimeZoneSql = """
        UPDATE meta.App
        SET TimeZoneId = @timeZoneId,
            Formatting = JSON_MODIFY(
                CASE WHEN ISJSON(Formatting) = 1 THEN Formatting ELSE N'{}' END,
                '$.Date',
                JSON_MODIFY(COALESCE(JSON_QUERY(CASE WHEN ISJSON(Formatting) = 1 THEN Formatting END, '$.Date'), N'{}'), '$.TimeZone', @timeZoneId)),
            ModifiedOn = SYSUTCDATETIME(),
            ModifiedBy = @modifiedBy
        WHERE PublicId = @publicId
          AND IsDeleted = 0
        """;

    private const string SoftDeleteSql = """
        UPDATE meta.App
        SET IsDeleted = 1,
            ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy,
            DeletedOn  = SYSUTCDATETIME(), DeletedBy  = @modifiedBy
        WHERE PublicId = @publicId
          AND IsDeleted = 0
        """;

    private readonly IConfiguration _configuration;
    private readonly IEncryptionService _encryptionService;
    private readonly IMetadataCache _cache;

    public AppRepository(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IConfiguration configuration, IEncryptionService encryptionService, IMetadataCache cache)
        : base(connectionFactory, queryContext)
    {
        _configuration = configuration;
        _encryptionService = encryptionService;
        _cache = cache;
    }

    private const string AppsCacheGroup = MetadataCacheGroups.Apps;

    /// <summary>Drops the cached apps of this tenant. Called BEFORE each write below (see <see cref="IMetadataCache.Invalidate"/>).</summary>
    /// <remarks>A write that knows its app says so: the cached report answers that read tables of other apps keep their keys (see
    /// <see cref="CacheScope"/>). Without it (<c>default</c>: an app being created, or one that was not found) every cached answer of the
    /// tenant leaves, as before.</remarks>
    private void AppsChanging(CacheScope scope = default, bool inTransaction = false) =>
        _cache.Invalidate(QueryContext.TenantId, AppsCacheGroup, scope, inTransaction);

    private static CacheScope AppScope(long appId) => appId > 0 ? CacheScope.App(appId) : default;

    /// <summary>The scope of a write to the app with this public id; no scope (an ordinary write) when there is no such app. Read BEFORE the
    /// write drops the Ids group (a delete does).</summary>
    private async Task<CacheScope> ScopeOfAsync(Guid publicId, CancellationToken ct)
    {
        try { return AppScope(await GetIdByPublicIdAsync(publicId, ct)); }
        catch (NotFoundException) { return default; }
    }

    public async Task<App> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        // Public id → id (Ids group, a delete drops it), then the cached app by id (Apps group): the same columns and filters as
        // GetByPublicIdSql. Unknown or deleted apps throw from either step and are never cached.
        var id = await GetIdByPublicIdAsync(publicId, ct);
        try { return await GetByIdAsync(id, ct); }
        catch (NotFoundException) { throw new NotFoundException("App", publicId); }
    }

    public async Task<App> GetByIdAsync(long id, CancellationToken ct = default)
    {
        // An app that does not exist throws and is never cached. Each caller gets its own copy.
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, AppsCacheGroup, $"id:{id}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var app = await connection.QuerySingleOrDefaultAsync<App>(
                new CommandDefinition(GetByIdSql, new { id }, cancellationToken: ct));
            return app ?? throw new NotFoundException("App", id);
        });
        return cached.Clone();
    }

    public async Task<IReadOnlyList<App>> ListAsync(int page, int pageSize, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<App>(
            new CommandDefinition(ListSql, new { offset = (page - 1) * pageSize, pageSize }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(CountSql, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<App>> ListAllAsync(CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<App>(new CommandDefinition(ListAllSql, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<bool> NameExistsAsync(string name, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(NameExistsSql, new { name }, cancellationToken: ct));
    }

    public async Task<long> GetIdByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        // Resolved on nearly every call by the membership check. An app that does not exist throws and is never cached.
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Ids, $"app:{publicId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var id = await connection.ExecuteScalarAsync<long?>(
                new CommandDefinition(GetIdByPublicIdSql, new { publicId }, cancellationToken: ct));
            return new CachedId(id ?? throw new NotFoundException("App", publicId));
        });
        return cached.Value;
    }

    public async Task<Guid> GetPublicIdByIdAsync(long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var publicId = await connection.ExecuteScalarAsync<Guid?>(
            new CommandDefinition(GetPublicIdByIdSql, new { appId }, cancellationToken: ct));
        return publicId ?? throw new NotFoundException("App", appId);
    }

    public async Task<string?> GetTimeZoneIdByIdAsync(long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition(GetTimeZoneIdByIdSql, new { appId }, cancellationToken: ct));
    }

    public async Task<Guid?> FindPublicIdByQbAppIdAsync(string qbAppId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT TOP 1 PublicId FROM meta.App WHERE QBAppID = @qbAppId AND IsDeleted = 0 ORDER BY Id DESC",
            new { qbAppId }, cancellationToken: ct));
    }

    public async Task<(Guid PublicId, long Id)> CreateAsync(App app, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        AppsChanging(inTransaction: transaction is not null);
        var parameters = new
        {
            ownerId = app.OwnerId,
            ownerName = app.OwnerName,
            name = app.Name,
            description = app.Description,
            icon = app.Icon,
            color = app.Color,
            status = app.Status,
            formatting = app.Formatting,
            timeZoneId = string.IsNullOrWhiteSpace(app.TimeZoneId) ? AppTimeZone.DefaultId : app.TimeZoneId,
            securityOptions = app.SecurityOptions,
            isEncrypted = app.IsEncrypted,
            createdBy = QueryContext.UserId,
        };

        // If IsEncrypted is enabled, but no DEK exists in SecurityOptions, generate one and store it.
        // We use string.Empty or JSON serialization in practice. For simplicity, we assume SecurityOptions holds the DEK.
        if (app.IsEncrypted && string.IsNullOrEmpty(app.SecurityOptions))
        {
            // We need a dummy AppId for DEK generation since the App isn't created yet,
            // but we can generate the DEK using publicId instead for the derivation info.
            // Or generate it in a transaction AFTER insert. Let's do it after insert below.
        }

        if (transaction is not null)
        {
            var row = await transaction.Connection!.QuerySingleAsync<(Guid PublicId, long Id)>(
                new CommandDefinition(InsertSql, parameters, transaction, cancellationToken: ct));
            
            if (app.IsEncrypted)
            {
                var security = string.IsNullOrEmpty(app.SecurityOptions) || !app.SecurityOptions.TrimStart().StartsWith("{")
                    ? new AppSecurityOptionsSettings()
                    : System.Text.Json.JsonSerializer.Deserialize<AppSecurityOptionsSettings>(app.SecurityOptions, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppSecurityOptionsSettings();

                if (string.IsNullOrEmpty(security.WrappedDek))
                {
                    security.WrappedDek = await _encryptionService.GenerateAndWrapDekAsync(QueryContext.TenantId, row.Id, ct);
                    var serializedSecurity = System.Text.Json.JsonSerializer.Serialize(security);
                    await transaction.Connection!.ExecuteAsync("UPDATE meta.App SET SecurityOptions = @serializedSecurity WHERE Id = @Id", new { serializedSecurity, row.Id }, transaction);
                }
            }
            return row;
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var insertedRow = await connection.QuerySingleAsync<(Guid PublicId, long Id)>(
            new CommandDefinition(InsertSql, parameters, cancellationToken: ct));

        if (app.IsEncrypted)
        {
            var security = string.IsNullOrEmpty(app.SecurityOptions) || !app.SecurityOptions.TrimStart().StartsWith("{")
                ? new AppSecurityOptionsSettings()
                : System.Text.Json.JsonSerializer.Deserialize<AppSecurityOptionsSettings>(app.SecurityOptions, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppSecurityOptionsSettings();

            if (string.IsNullOrEmpty(security.WrappedDek))
            {
                security.WrappedDek = await _encryptionService.GenerateAndWrapDekAsync(QueryContext.TenantId, insertedRow.Id, ct);
                var serializedSecurity = System.Text.Json.JsonSerializer.Serialize(security);
                await connection.ExecuteAsync("UPDATE meta.App SET SecurityOptions = @serializedSecurity WHERE Id = @Id", new { serializedSecurity, Id = insertedRow.Id });
            }
        }

        return insertedRow;
    }

    public async Task<IReadOnlyList<AppListItemDto>> ListByUserAsync(long userId, int page, int pageSize, string? search = null, string? sortField = null, bool sortDescending = false, CancellationToken ct = default)
    {
        var searchFilter = string.IsNullOrWhiteSpace(search) ? "" : "AND a.Name LIKE @search";
        var sql = string.Format(ListByUserSqlTemplate, ResolveAppSortColumn(sortField, sortDescending), searchFilter);
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<AppListItemDto>(
            new CommandDefinition(sql, new { userId, Status = "Active", offset = (page - 1) * pageSize, pageSize, search = $"%{search}%" }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<int> CountByUserAsync(long userId, string? search = null, CancellationToken ct = default)
    {
        var searchFilter = string.IsNullOrWhiteSpace(search) ? "" : "AND a.Name LIKE @search";
        var sql = string.Format(CountByUserSqlTemplate, searchFilter);
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(sql, new { userId, search = $"%{search}%" }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<App>> ListAllByUserAsync(long userId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<App>(
            new CommandDefinition(ListAllByUserSql, new { userId }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task SetDefaultRoleAsync(long appId, long roleId, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        AppsChanging(AppScope(appId), transaction is not null);
        var parameters = new { appId, roleId };
        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(new CommandDefinition(SetDefaultRoleSql, parameters, transaction, cancellationToken: ct));
            return;
        }
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(SetDefaultRoleSql, parameters, cancellationToken: ct));
    }

    public async Task<long?> GetDefaultRoleIdAsync(long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(GetDefaultRoleIdSql, new { appId }, cancellationToken: ct));
    }

    public async Task<int> UpdateAsync(Guid publicId, string name, string? description, string? icon, string? color, string? formatting, string? securityOptions, bool isEncrypted, CancellationToken ct = default)
    {
        AppsChanging(await ScopeOfAsync(publicId, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteAsync(
            new CommandDefinition(UpdateSql, new
            {
                publicId, name, description, icon, color, formatting, securityOptions, isEncrypted,
                modifiedBy = QueryContext.UserId,
            }, cancellationToken: ct));
    }

    public async Task<int> UpdateBrandingAsync(Guid publicId, string? branding, string? layoutSettings, CancellationToken ct = default)
    {
        AppsChanging(await ScopeOfAsync(publicId, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteAsync(
            new CommandDefinition(UpdateBrandingSql, new
            {
                publicId, branding, layoutSettings,
                modifiedBy = QueryContext.UserId,
            }, cancellationToken: ct));
    }

    public async Task<int> UpdateTimeZoneAsync(Guid publicId, string timeZoneId, CancellationToken ct = default)
    {
        AppsChanging(await ScopeOfAsync(publicId, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteAsync(
            new CommandDefinition(UpdateTimeZoneSql, new { publicId, timeZoneId, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
    }

    public async Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<long>(
            "SELECT SUM(CAST(size AS BIGINT)) * 8192 FROM sys.database_files"
        );
    }

    public Task<long> GetFileStorageSizeBytesAsync(CancellationToken ct = default)
    {
        var localPath = _configuration["Storage:LocalPath"] ?? "C:\\PowerbaseUploads";
        long size = 0;
        try
        {
            if (Directory.Exists(localPath))
            {
                var dirInfo = new DirectoryInfo(localPath);
                size = dirInfo.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            }
        }
        catch
        {
            size = 0;
        }
        return Task.FromResult(size);
    }

    public async Task DeleteAsync(Guid publicId, CancellationToken ct = default)
    {
        var scope = await ScopeOfAsync(publicId, ct);   // before the Ids group is dropped
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Ids);
        AppsChanging(scope);
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(SoftDeleteSql, new { publicId, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
        if (affected == 0)
            throw new NotFoundException("App", publicId);
    }

    public async Task SetQuickbaseIdsAsync(long appId, string? qbAppId, string? qbAppLogicalId,
        IReadOnlyList<(long TableId, string? QbTableId, string? QbTableLogicalId)> tables, bool onlyWhereEmpty, CancellationToken ct = default)
    {
        // COALESCE keeps the stored value when the new one is null; onlyWhereEmpty also keeps a stored non-empty value.
        var appSql = onlyWhereEmpty
            ? """
              UPDATE meta.App SET
                  QBAppID        = CASE WHEN NULLIF(QBAppID, '') IS NULL THEN @qbAppId ELSE QBAppID END,
                  QBAppLogicalID = CASE WHEN NULLIF(QBAppLogicalID, '') IS NULL THEN @qbAppLogicalId ELSE QBAppLogicalID END
              WHERE Id = @appId
              """
            : """
              UPDATE meta.App SET
                  QBAppID        = COALESCE(@qbAppId, QBAppID),
                  QBAppLogicalID = COALESCE(@qbAppLogicalId, QBAppLogicalID)
              WHERE Id = @appId
              """;
        var tableSql = onlyWhereEmpty
            ? """
              UPDATE meta.AppTable SET
                  QBTableID        = CASE WHEN NULLIF(QBTableID, '') IS NULL THEN @QbTableId ELSE QBTableID END,
                  QBTableLogicalID = CASE WHEN NULLIF(QBTableLogicalID, '') IS NULL THEN @QbTableLogicalId ELSE QBTableLogicalID END
              WHERE Id = @TableId AND AppId = @appId
              """
            : """
              UPDATE meta.AppTable SET
                  QBTableID        = COALESCE(@QbTableId, QBTableID),
                  QBTableLogicalID = COALESCE(@QbTableLogicalId, QBTableLogicalID)
              WHERE Id = @TableId AND AppId = @appId
              """;

        AppsChanging(AppScope(appId));
        // QB table ids are on the cached tables
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Tables, CacheScope.Tables(tables.Select(t => t.TableId).Where(id => id > 0).ToArray()));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(appSql, new { appId, qbAppId, qbAppLogicalId }, cancellationToken: ct));
        foreach (var t in tables)
            await connection.ExecuteAsync(new CommandDefinition(tableSql,
                new { appId, t.TableId, t.QbTableId, t.QbTableLogicalId }, cancellationToken: ct));
    }
}
