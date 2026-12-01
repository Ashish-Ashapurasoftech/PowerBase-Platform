using System.Data;
using Dapper;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

public class AppRolePermissionRepository : TenantRepositoryBase, IAppRolePermissionRepository
{
    private readonly IMetadataCache _cache;

    public AppRolePermissionRepository(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IMetadataCache cache)
        : base(connectionFactory, queryContext)
    {
        _cache = cache;
    }

    /// <summary>Drops everything cached about who the user is and what their roles allow. Called BEFORE each write below.</summary>
    private void AccessChanging(bool inTransaction = false) => _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Access, inTransaction);

    // ── Table-scoped builder permissions (Roles > Advanced Permissions > Table selection) ──

    public async Task<IReadOnlyList<RoleTableExclusionRow>> GetTableExclusionsAsync(IReadOnlyCollection<long> appRoleIds, CancellationToken ct = default)
    {
        if (appRoleIds.Count == 0) return [];
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        var rows = await conn.QueryAsync<RoleTableExclusionRow>(new CommandDefinition("""
            SELECT x.AppRoleId, p.Code, x.AppTableId, t.PublicId AS TablePublicId
            FROM meta.AppRolePermissionTableExclusion x
            JOIN meta.Permission p ON p.Id = x.PermissionId
            JOIN meta.AppTable t   ON t.Id = x.AppTableId AND t.IsDeleted = 0
            WHERE x.AppRoleId IN @appRoleIds
            """, new { appRoleIds }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task SetTableExclusionsAsync(long appRoleId, IReadOnlyList<(string Code, long AppTableId)> rows, CancellationToken ct = default)
    {
        AccessChanging();
        await using var c = await ConnectionFactory.CreateAsync(ct);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(
            "DELETE FROM meta.AppRolePermissionTableExclusion WHERE AppRoleId = @appRoleId", new { appRoleId }, tx, cancellationToken: ct));
        foreach (var r in rows.Distinct())
        {
            // Only codes the role holds, and only tables of the role's own app.
            await c.ExecuteAsync(new CommandDefinition("""
                INSERT INTO meta.AppRolePermissionTableExclusion (AppRoleId, PermissionId, AppTableId)
                SELECT @appRoleId, p.Id, t.Id
                FROM meta.Permission p
                JOIN meta.AppRolePermission arp ON arp.PermissionId = p.Id AND arp.AppRoleId = @appRoleId
                JOIN meta.AppRole r   ON r.Id = @appRoleId
                JOIN meta.AppTable t  ON t.Id = @tableId AND t.AppId = r.AppId
                WHERE p.Code = @code
                """, new { appRoleId, code = r.Code, tableId = r.AppTableId }, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<RolePermissionCodeRow>> GetRoleCodesAsync(IReadOnlyCollection<long> appRoleIds, CancellationToken ct = default)
    {
        if (appRoleIds.Count == 0) return [];
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        var rows = await conn.QueryAsync<RolePermissionCodeRow>(new CommandDefinition("""
            SELECT arp.AppRoleId, p.Code
            FROM meta.AppRolePermission arp
            JOIN meta.Permission p ON p.Id = arp.PermissionId
            WHERE arp.AppRoleId IN @appRoleIds
            """, new { appRoleIds }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<AppTableRef>> ListAppTablesAsync(long appId, CancellationToken ct = default)
    {
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        var rows = await conn.QueryAsync<AppTableRef>(new CommandDefinition(
            "SELECT Id, PublicId, Name FROM meta.AppTable WHERE AppId = @appId AND IsDeleted = 0",
            new { appId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<bool> HasTablePermissionAsync(IReadOnlyCollection<long> appRoleIds, string code, long appTableId, CancellationToken ct = default)
    {
        if (appRoleIds.Count == 0) return false;
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        return await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT CASE WHEN EXISTS (
                SELECT 1
                FROM meta.AppRolePermission arp
                JOIN meta.Permission p ON p.Id = arp.PermissionId AND p.Code = @code
                WHERE arp.AppRoleId IN @appRoleIds
                  AND NOT EXISTS (SELECT 1 FROM meta.AppRolePermissionTableExclusion x
                                  WHERE x.AppRoleId = arp.AppRoleId AND x.PermissionId = p.Id AND x.AppTableId = @appTableId)
            ) THEN 1 ELSE 0 END
            """, new { appRoleIds, code, appTableId }, cancellationToken: ct));
    }

    // ── Table-level ──────────────────────────────────────────────────────────

    private const string GetTablePermissionsSql = """
        SELECT t.PublicId AS TablePublicId, t.Name AS TableName,
               tp.ViewScope, tp.ModifyScope, tp.CanAdd, tp.CanDelete,
               tp.CanSaveSharedReports, tp.CanEditFieldProperties, tp.FieldAccessLevel
        FROM meta.AppRoleTablePermission tp
        JOIN meta.AppTable t ON t.Id = tp.AppTableId AND t.IsDeleted = 0
        WHERE tp.AppRoleId = @appRoleId
        """;

    private const string DeleteTablePermissionsSql = """
        DELETE FROM meta.AppRoleTablePermission WHERE AppRoleId = @appRoleId
        """;

    private const string InsertTablePermissionSql = """
        INSERT INTO meta.AppRoleTablePermission
            (AppRoleId, AppTableId, ViewScope, ModifyScope, CanAdd, CanDelete,
             CanSaveSharedReports, CanEditFieldProperties, FieldAccessLevel)
        VALUES
            (@AppRoleId, @AppTableId, @ViewScope, @ModifyScope, @CanAdd, @CanDelete,
             @CanSaveSharedReports, @CanEditFieldProperties, @FieldAccessLevel)
        """;

    private const string GetTablePermissionSql = """
        SELECT Id, AppRoleId, AppTableId, ViewScope, ModifyScope, CanAdd, CanDelete,
               CanSaveSharedReports, CanEditFieldProperties, FieldAccessLevel
        FROM meta.AppRoleTablePermission
        WHERE AppRoleId = @appRoleId AND AppTableId = @appTableId
        """;

    public async Task<IReadOnlyList<TablePermissionRow>> GetTablePermissionsAsync(long appRoleId, CancellationToken ct = default)
    {
        // Per role, on every app entry (GET /apps/{id}/permissions). Joins AppTable (name, deleted): table writes drop Access too
        // (AppTableRepository.TablesChanging). Rows are immutable records; each caller gets its own list.
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<TablePermissionRow>>(QueryContext.TenantId, MetadataCacheGroups.Access, $"tableperms:{appRoleId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            var rows = await conn.QueryAsync<TablePermissionRow>(
                new CommandDefinition(GetTablePermissionsSql, new { appRoleId }, cancellationToken: ct));
            return rows.AsList();
        });
        return cached.ToList();
    }

    public async Task SetTablePermissionsAsync(long appRoleId, IReadOnlyList<AppRoleTablePermission> rows, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        AccessChanging(transaction is not null);
        async Task Exec(IDbConnection conn, IDbTransaction? tx)
        {
            await conn.ExecuteAsync(new CommandDefinition(DeleteTablePermissionsSql, new { appRoleId }, tx, cancellationToken: ct));
            foreach (var r in rows)
            {
                await conn.ExecuteAsync(new CommandDefinition(InsertTablePermissionSql, new
                {
                    AppRoleId = appRoleId, r.AppTableId, r.ViewScope, r.ModifyScope, r.CanAdd, r.CanDelete,
                    r.CanSaveSharedReports, r.CanEditFieldProperties, r.FieldAccessLevel,
                }, tx, cancellationToken: ct));
            }
        }

        if (transaction is not null) { await Exec(transaction.Connection!, transaction); return; }
        // Delete + re-insert must be all-or-nothing: a failure halfway would leave the role without its rows,
        // and missing rows fall back to the defaults (View "All records", no Custom Rules) — wider access.
        await using var c = await ConnectionFactory.CreateAsync(ct);
        await c.OpenAsync(ct); // the factory returns a closed connection; a transaction needs it open
        await using var tx = await c.BeginTransactionAsync(ct);
        await Exec(c, tx);
        await tx.CommitAsync(ct);
    }

    public async Task<AppRoleTablePermission?> GetTablePermissionAsync(long appRoleId, long appTableId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<AppRoleTablePermission?>(QueryContext.TenantId, MetadataCacheGroups.Access, $"tableperm:{appRoleId}:{appTableId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            return await conn.QuerySingleOrDefaultAsync<AppRoleTablePermission>(
                new CommandDefinition(GetTablePermissionSql, new { appRoleId, appTableId }, cancellationToken: ct));
        });
        return cached?.Clone();
    }

    // ── Field-level ──────────────────────────────────────────────────────────

    private const string GetFieldPermissionsSql = """
        SELECT f.PublicId AS FieldPublicId, COALESCE(NULLIF(f.Label, ''), f.Name) AS FieldName, fp.Access
        FROM meta.AppRoleFieldPermission fp
        JOIN meta.AppField f ON f.Id = fp.AppFieldId AND f.IsDeleted = 0
        WHERE fp.AppRoleId = @appRoleId AND f.AppTableId = @appTableId
        """;

    private const string DeleteFieldPermissionsSql = """
        DELETE FROM meta.AppRoleFieldPermission
        WHERE AppRoleId = @appRoleId
          AND AppFieldId IN (SELECT Id FROM meta.AppField WHERE AppTableId = @appTableId)
        """;

    private const string InsertFieldPermissionSql = """
        INSERT INTO meta.AppRoleFieldPermission (AppRoleId, AppFieldId, Access)
        VALUES (@AppRoleId, @AppFieldId, @Access)
        """;

    private const string GetFieldAccessMapSql = """
        SELECT fp.AppFieldId, fp.Access
        FROM meta.AppRoleFieldPermission fp
        JOIN meta.AppField f ON f.Id = fp.AppFieldId AND f.IsDeleted = 0
        WHERE fp.AppRoleId = @appRoleId AND f.AppTableId = @appTableId
        """;

    public async Task<IReadOnlyList<FieldPermissionRow>> GetFieldPermissionsAsync(long appRoleId, long appTableId, CancellationToken ct = default)
    {
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        var rows = await conn.QueryAsync<FieldPermissionRow>(
            new CommandDefinition(GetFieldPermissionsSql, new { appRoleId, appTableId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task SetFieldPermissionsAsync(long appRoleId, long appTableId, IReadOnlyList<AppRoleFieldPermission> rows, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        AccessChanging(transaction is not null);
        async Task Exec(IDbConnection conn, IDbTransaction? tx)
        {
            await conn.ExecuteAsync(new CommandDefinition(DeleteFieldPermissionsSql, new { appRoleId, appTableId }, tx, cancellationToken: ct));
            foreach (var r in rows)
            {
                await conn.ExecuteAsync(new CommandDefinition(InsertFieldPermissionSql, new
                {
                    AppRoleId = appRoleId, r.AppFieldId, r.Access,
                }, tx, cancellationToken: ct));
            }
        }

        if (transaction is not null) { await Exec(transaction.Connection!, transaction); return; }
        // Delete + re-insert must be all-or-nothing: a failure halfway would leave the role without its rows,
        // and missing rows fall back to the defaults (View "All records", no Custom Rules) — wider access.
        await using var c = await ConnectionFactory.CreateAsync(ct);
        await c.OpenAsync(ct); // the factory returns a closed connection; a transaction needs it open
        await using var tx = await c.BeginTransactionAsync(ct);
        await Exec(c, tx);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyDictionary<long, string>> GetFieldAccessMapAsync(long appRoleId, long appTableId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<IReadOnlyDictionary<long, string>>(QueryContext.TenantId, MetadataCacheGroups.Access, $"fieldaccess:{appRoleId}:{appTableId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            var rows = await conn.QueryAsync<(long AppFieldId, string Access)>(
                new CommandDefinition(GetFieldAccessMapSql, new { appRoleId, appTableId }, cancellationToken: ct));
            return rows.ToDictionary(r => r.AppFieldId, r => r.Access);
        });
        return new Dictionary<long, string>(cached);
    }

    private const string GetAllFieldPermissionsSql = """
        SELECT t.PublicId AS TablePublicId, f.PublicId AS FieldPublicId, fp.Access
        FROM meta.AppRoleFieldPermission fp
        JOIN meta.AppField f ON f.Id = fp.AppFieldId AND f.IsDeleted = 0
        JOIN meta.AppTable t ON t.Id = f.AppTableId AND t.IsDeleted = 0
        WHERE fp.AppRoleId = @appRoleId
        """;

    public async Task<IReadOnlyList<FieldPermissionScopedRow>> GetAllFieldPermissionsAsync(long appRoleId, CancellationToken ct = default)
    {
        // Joins AppField / AppTable: field writes drop Access (AppFieldRepository.FieldsChanging), table writes too.
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<FieldPermissionScopedRow>>(QueryContext.TenantId, MetadataCacheGroups.Access, $"fieldperms:{appRoleId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            var rows = await conn.QueryAsync<FieldPermissionScopedRow>(
                new CommandDefinition(GetAllFieldPermissionsSql, new { appRoleId }, cancellationToken: ct));
            return rows.AsList();
        });
        return cached.ToList();
    }

    private const string CountRolesWithNoneAccessForFieldSql = """
        SELECT COUNT(*) FROM meta.AppRoleFieldPermission WHERE AppFieldId = @appFieldId AND Access = 'None'
        """;

    public async Task<int> CountRolesWithNoneAccessForFieldAsync(long appFieldId, CancellationToken ct = default)
    {
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        return await conn.ExecuteScalarAsync<int>(
            new CommandDefinition(CountRolesWithNoneAccessForFieldSql, new { appFieldId }, cancellationToken: ct));
    }

    // ── Record-level row filters ───────────────────────────────────────────────

    private const string GetRecordFiltersSql = """
        SELECT t.PublicId AS TablePublicId, rf.Conjunction, rf.FilterJson, rf.Kind
        FROM meta.AppRoleRecordFilter rf
        JOIN meta.AppTable t ON t.Id = rf.AppTableId AND t.IsDeleted = 0
        WHERE rf.AppRoleId = @appRoleId
        """;

    private const string DeleteRecordFiltersSql = """
        DELETE FROM meta.AppRoleRecordFilter WHERE AppRoleId = @appRoleId
        """;

    private const string InsertRecordFilterSql = """
        INSERT INTO meta.AppRoleRecordFilter (AppRoleId, AppTableId, Conjunction, FilterJson, Kind)
        VALUES (@AppRoleId, @AppTableId, @Conjunction, @FilterJson, @Kind)
        """;

    private const string GetRecordFilterSql = """
        SELECT Id, AppRoleId, AppTableId, Conjunction, FilterJson, Kind
        FROM meta.AppRoleRecordFilter
        WHERE AppRoleId = @appRoleId AND AppTableId = @appTableId AND Kind = @kind
        """;

    public async Task<IReadOnlyList<RecordFilterRow>> GetRecordFiltersAsync(long appRoleId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<RecordFilterRow>>(QueryContext.TenantId, MetadataCacheGroups.Access, $"recordfilters:{appRoleId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            var rows = await conn.QueryAsync<RecordFilterRow>(
                new CommandDefinition(GetRecordFiltersSql, new { appRoleId }, cancellationToken: ct));
            return rows.AsList();
        });
        return cached.ToList();
    }

    public async Task SetRecordFiltersAsync(long appRoleId, IReadOnlyList<AppRoleRecordFilter> rows, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        AccessChanging(transaction is not null);
        async Task Exec(IDbConnection conn, IDbTransaction? tx)
        {
            await conn.ExecuteAsync(new CommandDefinition(DeleteRecordFiltersSql, new { appRoleId }, tx, cancellationToken: ct));
            foreach (var r in rows)
            {
                await conn.ExecuteAsync(new CommandDefinition(InsertRecordFilterSql, new
                {
                    AppRoleId = appRoleId, r.AppTableId, r.Conjunction, r.FilterJson, r.Kind,
                }, tx, cancellationToken: ct));
            }
        }

        if (transaction is not null) { await Exec(transaction.Connection!, transaction); return; }
        // Delete + re-insert must be all-or-nothing: a failure halfway would leave the role without its rows,
        // and missing rows fall back to the defaults (View "All records", no Custom Rules) — wider access.
        await using var c = await ConnectionFactory.CreateAsync(ct);
        await c.OpenAsync(ct); // the factory returns a closed connection; a transaction needs it open
        await using var tx = await c.BeginTransactionAsync(ct);
        await Exec(c, tx);
        await tx.CommitAsync(ct);
    }

    public async Task<AppRoleRecordFilter?> GetRecordFilterAsync(long appRoleId, long appTableId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<AppRoleRecordFilter?>(QueryContext.TenantId, MetadataCacheGroups.Access, $"recordfilter:View:{appRoleId}:{appTableId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            return await conn.QuerySingleOrDefaultAsync<AppRoleRecordFilter>(
                new CommandDefinition(GetRecordFilterSql, new { appRoleId, appTableId, kind = "View" }, cancellationToken: ct));
        });
        return cached?.Clone();
    }

    public async Task<AppRoleRecordFilter?> GetModifyRecordFilterAsync(long appRoleId, long appTableId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<AppRoleRecordFilter?>(QueryContext.TenantId, MetadataCacheGroups.Access, $"recordfilter:Modify:{appRoleId}:{appTableId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            return await conn.QuerySingleOrDefaultAsync<AppRoleRecordFilter>(
                new CommandDefinition(GetRecordFilterSql, new { appRoleId, appTableId, kind = "Modify" }, cancellationToken: ct));
        });
        return cached?.Clone();
    }

    // ── Seeding helpers ──────────────────────────────────────────────────────────

    private const string SeedDefaultsForRoleSql = """
        INSERT INTO meta.AppRoleTablePermission
            (AppRoleId, AppTableId, ViewScope, ModifyScope, CanAdd, CanDelete,
             CanSaveSharedReports, CanEditFieldProperties, FieldAccessLevel)
        SELECT @appRoleId, t.Id,
               'AllRecords', 
               CASE WHEN r.Name = 'Administrator' THEN 'AllRecords' ELSE 'None' END, 
               CASE WHEN r.Name = 'Administrator' THEN 1 ELSE 0 END, 
               CASE WHEN r.Name = 'Administrator' THEN 1 ELSE 0 END, 
               CASE WHEN r.Name = 'Administrator' THEN 1 ELSE 0 END, 
               CASE WHEN r.Name = 'Administrator' THEN 1 ELSE 0 END, 
               'FullAccess'
        FROM meta.AppTable t
        JOIN meta.AppRole r ON r.Id = @appRoleId
        WHERE t.AppId = @appId
          AND t.IsDeleted = 0
          AND NOT EXISTS (
              SELECT 1 FROM meta.AppRoleTablePermission x
              WHERE x.AppRoleId = @appRoleId AND x.AppTableId = t.Id
          )
        """;

    private const string SeedDefaultsForTableSql = """
        INSERT INTO meta.AppRoleTablePermission
            (AppRoleId, AppTableId, ViewScope, ModifyScope, CanAdd, CanDelete,
             CanSaveSharedReports, CanEditFieldProperties, FieldAccessLevel)
        SELECT r.Id, @appTableId,
               'AllRecords', 
               CASE WHEN r.Name = 'Administrator' THEN 'AllRecords' ELSE 'None' END, 
               CASE WHEN r.Name = 'Administrator' THEN 1 ELSE 0 END, 
               CASE WHEN r.Name = 'Administrator' THEN 1 ELSE 0 END, 
               CASE WHEN r.Name = 'Administrator' THEN 1 ELSE 0 END, 
               CASE WHEN r.Name = 'Administrator' THEN 1 ELSE 0 END, 
               'FullAccess'
        FROM meta.AppRole r
        WHERE r.AppId = @appId
          AND r.IsDeleted = 0
          AND NOT EXISTS (
              SELECT 1 FROM meta.AppRoleTablePermission x
              WHERE x.AppRoleId = r.Id AND x.AppTableId = @appTableId
          )
        """;

    public async Task SeedDefaultsForRoleAsync(long appRoleId, long appId, CancellationToken ct = default)
    {
        AccessChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(SeedDefaultsForRoleSql, new { appRoleId, appId }, cancellationToken: ct));
    }

    public async Task SeedDefaultsForTableAsync(long appTableId, long appId, CancellationToken ct = default)
    {
        AccessChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(SeedDefaultsForTableSql, new { appTableId, appId }, cancellationToken: ct));
    }
}
