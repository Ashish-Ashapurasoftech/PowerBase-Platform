using System.Collections.Concurrent;
using Dapper;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.Enums;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

public class AppTableRepository : TenantRepositoryBase, IAppTableRepository
{
    private const string SelectColumns = """
        Id, PublicId, AppId, Name, Alias, SingularLabel, PluralLabel, Description,
        PhysicalTableName, DefaultReportSettings, DisplayFieldId, KeyFieldId, DefaultRecordPickerField1Id, DefaultRecordPickerField2Id, DefaultRecordPickerField3Id, RecordCount, IsShowInBar, IsSystem, DisplayOrder,
        IsDeleted, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy, DeletedOn, DeletedBy, RowVersion, Icon, CustomDataRule, IsCustomDataRuleEnabled, IsAutoSaveOnLeave
        """;

    private const string GetByIdSql = $"""
        SELECT {SelectColumns}
        FROM meta.AppTable
        WHERE Id = @id
          AND IsDeleted = 0
        """;

    private const string GetByPublicIdSql = $"""
        SELECT {SelectColumns}
        FROM meta.AppTable
        WHERE PublicId = @publicId
          AND IsDeleted = 0
        """;

    private const string GetAppIdByPublicIdSql = """
        SELECT AppId FROM meta.AppTable
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string GetIdByPublicIdSql = """
        SELECT Id FROM meta.AppTable
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string GetRecordCountSql = """
        SELECT RecordCount FROM meta.AppTable
        WHERE Id = @id AND IsDeleted = 0
        """;

    private const string ListByAppSql = """
        SELECT t.Id, t.PublicId, t.AppId, t.Name, t.Alias, t.SingularLabel, t.PluralLabel, t.Description,
               t.PhysicalTableName, t.DisplayFieldId, t.KeyFieldId, t.DefaultRecordPickerField1Id, t.DefaultRecordPickerField2Id, t.DefaultRecordPickerField3Id, t.RecordCount, t.IsShowInBar, t.IsSystem, t.DisplayOrder,
               t.IsDeleted, t.CreatedOn, t.CreatedBy, t.ModifiedOn, t.ModifiedBy, t.DeletedOn, t.DeletedBy, t.RowVersion, t.Icon, t.CustomDataRule, t.IsCustomDataRuleEnabled,
               f.Id, f.PublicId, f.AppTableId, f.FieldTypeId,
               f.Name, f.Label, f.Description, f.PhysicalColumnName, f.DefaultValue,
               f.IsRequired, f.IsSearchable, f.IsSortable, f.IsFilterable, f.IsReportable,
               f.IsUnique, f.IsSystem, f.IsDeleted, f.CreatedOn, f.CreatedBy
        FROM meta.AppTable t
        LEFT JOIN meta.AppField f ON t.Id = f.AppTableId AND f.IsDeleted = 0
        WHERE t.AppId = @appId
          AND t.IsDeleted = 0
        ORDER BY t.DisplayOrder, t.Name, f.Id
        """;

    // {0} = whitelisted "column direction" fragment — never built from raw user input.
    private const string ListByAppPagedSqlTemplate = """
        SELECT t.PublicId, t.Name, t.SingularLabel, t.Icon, t.RecordCount, t.IsShowInBar, t.CreatedOn,
               (SELECT COUNT(1) FROM meta.AppField f WHERE f.AppTableId = t.Id AND f.IsDeleted = 0 AND f.IsHidden = 0) AS FieldCount
        FROM meta.AppTable t
        WHERE t.AppId = @appId
          AND t.IsDeleted = 0
          AND (@search IS NULL OR t.Name LIKE @search OR t.SingularLabel LIKE @search)
          AND (@isShowInBar IS NULL OR t.IsShowInBar = @isShowInBar)
        ORDER BY {0}
        OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
        """;

    // No paging/search/sort — every table in the app, ordered to match the rest of the app's
    // canonical nav ordering (DisplayOrder, falling back to creation order for ties).
    private const string ListNavByAppSql = """
        SELECT t.PublicId, t.Name, t.SingularLabel, t.PluralLabel, t.Icon, t.IsShowInBar
        FROM meta.AppTable t
        WHERE t.AppId = @appId
          AND t.IsDeleted = 0
        ORDER BY t.DisplayOrder, t.CreatedOn
        """;

    // No field JOIN, unlike ListByAppSql — AppTableAliasSchema only ever reads PublicId/Alias off
    // each table row, so pulling every table's fields along with it (as ListByAppAsync does) is
    // pure waste, and gets expensive on tables with hundreds/thousands of fields.
    private const string ListAliasesByAppSql = """
        SELECT t.PublicId, t.Alias
        FROM meta.AppTable t
        WHERE t.AppId = @appId
          AND t.IsDeleted = 0
        """;

    // The manage-tables listing without its two moving numbers (see AppTableListRow): paging, search and sort happen in the handler.
    private const string ListRowsByAppSql = """
        SELECT t.Id, t.PublicId, t.Name, t.SingularLabel, t.Icon, t.IsShowInBar, t.CreatedOn
        FROM meta.AppTable t
        WHERE t.AppId = @appId
          AND t.IsDeleted = 0
        """;

    private const string RecordCountsByAppSql = """
        SELECT t.Id AS TableId, t.RecordCount AS [Count]
        FROM meta.AppTable t
        WHERE t.AppId = @appId
          AND t.IsDeleted = 0
        """;

    private const string CountByAppSql = """
        SELECT COUNT(1)
        FROM meta.AppTable t
        WHERE t.AppId = @appId
          AND t.IsDeleted = 0
          AND (@search IS NULL OR t.Name LIKE @search OR t.SingularLabel LIKE @search)
          AND (@isShowInBar IS NULL OR t.IsShowInBar = @isShowInBar)
        """;

    private const string NameExistsSql = """
        SELECT CAST(CASE WHEN EXISTS (
            SELECT 1 FROM meta.AppTable
            WHERE AppId = @appId AND Name = @name AND IsDeleted = 0
        ) THEN 1 ELSE 0 END AS BIT)
        """;

    private const string AliasExistsSql = """
        SELECT CAST(CASE WHEN EXISTS (
            SELECT 1 FROM meta.AppTable
            WHERE AppId = @appId AND Alias = @alias AND IsDeleted = 0
        ) THEN 1 ELSE 0 END AS BIT)
        """;

    private const string InsertSql = """
        INSERT INTO meta.AppTable (AppId, Name, Alias, SingularLabel, PluralLabel, Description, Icon, IsDeleted, CreatedOn, CreatedBy)
        OUTPUT INSERTED.Id, INSERTED.PublicId
        VALUES (@appId, @name, @alias, @singularLabel, @pluralLabel, @description, @icon, 0, SYSUTCDATETIME(), @createdBy)
        """;

    private const string UpdatePhysicalNameSql = """
        UPDATE meta.AppTable SET PhysicalTableName = @physicalTableName WHERE Id = @id
        """;

    private const string UpdateTableSql = """
        UPDATE meta.AppTable
        SET Name          = @name,
            SingularLabel = @singularLabel,
            PluralLabel   = @pluralLabel,
            Description   = @description,
            Icon          = @icon,
            DefaultRecordPickerField1Id = @defaultRecordPickerField1Id,
            DefaultRecordPickerField2Id = @defaultRecordPickerField2Id,
            DefaultRecordPickerField3Id = @defaultRecordPickerField3Id,
            IsShowInBar   = ISNULL(@isShowInBar, IsShowInBar),
            ModifiedOn    = SYSUTCDATETIME(),
            ModifiedBy    = @modifiedBy
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string SelectShowInBarChangesSql = """
        SELECT PublicId, Name
        FROM meta.AppTable
        WHERE AppId = @appId AND PublicId IN @publicIds AND IsDeleted = 0 AND IsShowInBar <> @isShowInBar
        """;

    private const string SetShowInBarSql = """
        UPDATE meta.AppTable
        SET IsShowInBar = @isShowInBar,
            ModifiedOn  = SYSUTCDATETIME(),
            ModifiedBy  = @modifiedBy
        WHERE AppId = @appId AND PublicId IN @publicIds AND IsDeleted = 0 AND IsShowInBar <> @isShowInBar
        """;

    private const string SetKeyFieldSql = """
        UPDATE meta.AppTable
        SET KeyFieldId = @keyFieldId,
            ModifiedOn = SYSUTCDATETIME(),
            ModifiedBy = @modifiedBy
        WHERE Id = @tableId AND IsDeleted = 0
        """;

    private const string SetDisplayFieldSql = """
        UPDATE meta.AppTable
        SET DisplayFieldId = @displayFieldId,
            ModifiedOn = SYSUTCDATETIME(),
            ModifiedBy = @modifiedBy
        WHERE Id = @tableId AND IsDeleted = 0
        """;

    private const string SetDefaultRecordPickerFieldsSql = """
        UPDATE meta.AppTable
        SET DefaultRecordPickerField1Id = @field1Id,
            DefaultRecordPickerField2Id = @field2Id,
            DefaultRecordPickerField3Id = @field3Id,
            ModifiedOn = SYSUTCDATETIME(),
            ModifiedBy = @modifiedBy
        WHERE Id = @tableId AND IsDeleted = 0
        """;

    private const string UpdateDefaultReportSettingsSql = """
        UPDATE meta.AppTable
        SET DefaultReportSettings = @defaultReportSettings,
            ModifiedOn            = SYSUTCDATETIME(),
            ModifiedBy            = @modifiedBy
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string UpdateCustomDataRuleSql = """
        UPDATE meta.AppTable
        SET CustomDataRule           = @customDataRule,
            IsCustomDataRuleEnabled  = @isEnabled,
            ModifiedOn     = SYSUTCDATETIME(),
            ModifiedBy     = @modifiedBy
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string SetAutoSaveOnLeaveSql = """
        UPDATE meta.AppTable
        SET IsAutoSaveOnLeave = @isEnabled,
            ModifiedOn        = SYSUTCDATETIME(),
            ModifiedBy        = @modifiedBy
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string SoftDeleteSql = """
        UPDATE meta.AppTable
        SET IsDeleted = 1,
            ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy,
            DeletedOn  = SYSUTCDATETIME(), DeletedBy  = @modifiedBy
        WHERE PublicId = @publicId
          AND IsDeleted = 0
        """;

    private const string IncrementRecordCountSql = """
        UPDATE meta.AppTable SET RecordCount = RecordCount + 1 WHERE Id = @id
        """;

    private const string IncrementRecordCountBySql = """
        UPDATE meta.AppTable SET RecordCount = RecordCount + @count WHERE Id = @id
        """;

    private const string DecrementRecordCountSql = """
        UPDATE meta.AppTable SET RecordCount = RecordCount - 1 WHERE Id = @id AND RecordCount > 0
        """;

    private const string DecrementRecordCountBySql = """
        UPDATE meta.AppTable SET RecordCount = CASE WHEN RecordCount >= @count THEN RecordCount - @count ELSE 0 END WHERE Id = @id
        """;

    private const string TablesCacheGroup = MetadataCacheGroups.Tables;

    private readonly IMetadataCache _cache;

    public AppTableRepository(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IMetadataCache cache)
        : base(connectionFactory, queryContext)
    {
        _cache = cache;
    }

    /// <summary>Drops the cached tables of this tenant. Called BEFORE each write below that changes what <see cref="GetByIdAsync"/> returns
    /// (see <see cref="IMetadataCache.Invalidate"/>). The record-count counters are deliberately not among them: they change on every record
    /// added or deleted, and nothing reads RecordCount from a table fetched by id (the table detail and lists read it from their own queries).</summary>
    /// <remarks>A write that knows its tables says so: the cached report answers that read other tables keep their keys (see
    /// <see cref="CacheScope"/>). Without them (<c>default</c>: a table being created, or one that was not found) every cached answer of the
    /// tenant leaves, as before.</remarks>
    private void TablesChanging(CacheScope scope = default)
    {
        _cache.Invalidate(QueryContext.TenantId, TablesCacheGroup, scope);
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Relationships, scope);
        // The cached role permission lists join AppTable (name, deleted): see AppRolePermissionRepository.GetTablePermissionsAsync.
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Access, scope);
        // Cached form lists find their table through meta.AppTable (deleted tables drop out). Forms is not scoped (see AppFieldRepository.FieldsChanging).
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Forms);
    }

    private static CacheScope TableScope(long tableId) => tableId > 0 ? CacheScope.Tables(tableId) : default;

    /// <summary>The scope of a write to the table with this public id; no scope (an ordinary write) when there is no such table. Read BEFORE the
    /// write drops the Ids group (a delete does).</summary>
    private async Task<CacheScope> ScopeOfAsync(Guid publicId, CancellationToken ct)
    {
        try { return TableScope((await CachedTableIdAsync(publicId, ct)).Value); }
        catch (NotFoundException) { return default; }
    }

    private Task<CachedId> CachedTableIdAsync(Guid publicId, CancellationToken ct) =>
        _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Ids, $"tableid:{publicId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var id = await connection.ExecuteScalarAsync<long?>(
                new CommandDefinition(GetIdByPublicIdSql, new { publicId }, cancellationToken: ct));
            return new CachedId(id ?? throw new NotFoundException("Table", publicId));
        });

    public async Task<Guid?> FindPublicIdByQbTableIdAsync(string qbTableId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            """
            SELECT TOP 1 t.PublicId FROM meta.AppTable t JOIN meta.App a ON a.Id = t.AppId
            WHERE t.QBTableID = @qbTableId AND t.IsDeleted = 0 AND a.IsDeleted = 0
            ORDER BY t.Id DESC
            """, new { qbTableId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<(long AppId, string? QbAppId, long? TableId, string? QbTableId)>> ListQuickbaseIdsAsync(IReadOnlyCollection<long> appIds, CancellationToken ct = default)
    {
        if (appIds.Count == 0) return [];
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<(long AppId, string? QbAppId, long? TableId, string? QbTableId)>(new CommandDefinition(
            """
            SELECT a.Id AS AppId, a.QBAppID AS QbAppId, t.Id AS TableId, t.QBTableID AS QbTableId
            FROM meta.App a LEFT JOIN meta.AppTable t ON t.AppId = a.Id AND t.IsDeleted = 0
            WHERE a.Id IN @appIds AND a.IsDeleted = 0
            """, new { appIds = appIds.ToArray() }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<AppTable> GetByIdAsync(long id, CancellationToken ct = default)
    {
        // A table that does not exist throws and is never cached. Each caller gets its own copy.
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, TablesCacheGroup, $"id:{id}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var table = await connection.QuerySingleOrDefaultAsync<AppTable>(
                new CommandDefinition(GetByIdSql, new { id }, cancellationToken: ct));
            return table ?? throw new NotFoundException("Table", id);
        });
        return cached.Clone();
    }

    public async Task<AppTable> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        // Public id → id (Ids group; a delete drops it), then the cached table by id: same columns and filters as GetByPublicIdSql.
        // Like GetByIdAsync, RecordCount may lag (the counters do not drop the cache): read GetRecordCountAsync where it is shown.
        var cachedId = await CachedTableIdAsync(publicId, ct);
        try { return await GetByIdAsync(cachedId.Value, ct); }
        catch (NotFoundException) { throw new NotFoundException("Table", publicId); }
    }

    public async Task<int> GetRecordCountAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(GetRecordCountSql, new { id }, cancellationToken: ct));
    }

    public async Task<long> GetAppIdByPublicIdAsync(Guid tablePublicId, CancellationToken ct = default)
    {
        // Resolved on nearly every call by the membership check. A table that does not exist throws and is never cached.
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Ids, $"table:{tablePublicId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var appId = await connection.ExecuteScalarAsync<long?>(
                new CommandDefinition(GetAppIdByPublicIdSql, new { publicId = tablePublicId }, cancellationToken: ct));
            return new CachedId(appId ?? throw new NotFoundException("Table", tablePublicId));
        });
        return cached.Value;
    }

    public async Task<IReadOnlyList<AppTable>> ListByAppAsync(long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var lookup = new Dictionary<long, AppTable>();

        await connection.QueryAsync<AppTable, AppField, AppTable>(
            new CommandDefinition(ListByAppSql, new { appId }, cancellationToken: ct),
            (table, field) =>
            {
                if (!lookup.TryGetValue(table.Id, out var currentTable))
                {
                    currentTable = table;
                    currentTable.Fields = new List<AppField>();
                    lookup.Add(currentTable.Id, currentTable);
                }
                if (field != null)
                {
                    field.TypeCode = ((FieldTypeCode)field.FieldTypeId).ToString();
                    currentTable.Fields.Add(field);
                }
                return currentTable;
            },
            splitOn: "Id");

        return lookup.Values.OrderBy(t => t.DisplayOrder).ThenBy(t => t.Name).ToList();
    }

    public async Task<IReadOnlyList<AppTableListItemDto>> ListByAppPagedAsync(long appId, int page, int pageSize, string? search, string sortBy, bool sortDesc, bool? isShowInBar = null, CancellationToken ct = default)
    {
        var column = sortBy switch
        {
            "singularLabel" => "t.SingularLabel",
            "recordCount"   => "t.RecordCount",
            "fieldCount"    => "FieldCount",
            "createdOn"     => "t.CreatedOn",
            "isShowInBar"   => "t.IsShowInBar",
            _               => "t.Name",
        };
        var sql = string.Format(ListByAppPagedSqlTemplate, $"{column} {(sortDesc ? "DESC" : "ASC")}, t.Id");

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<AppTableListItemDto>(
            new CommandDefinition(sql, new
            {
                appId,
                search = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%",
                isShowInBar,
                // long math: an unbounded pageSize on a high page must not overflow the int offset.
                offset = (int)Math.Min((long)(page - 1) * pageSize, int.MaxValue),
                pageSize
            }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<AppTableListRow>> ListRowsByAppAsync(long appId, CancellationToken ct = default)
    {
        // Asked on every app entry (the page title and the dashboard) and by the tables settings page. Every table write drops the
        // Tables group first (TablesChanging), exactly as for the nav list; the rows are shared, the handler only reads them.
        return await _cache.GetOrAddAsync<IReadOnlyList<AppTableListRow>>(QueryContext.TenantId, TablesCacheGroup, $"list:{appId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var rows = await connection.QueryAsync<AppTableListRow>(
                new CommandDefinition(ListRowsByAppSql, new { appId }, cancellationToken: ct));
            return rows.ToList();
        });
    }

    /// <summary>How long one instance reuses the record counters it read for an app. The counters change on every record written or
    /// deleted and no write drops a cache for them, so a version-based entry would go stale; a few seconds is the same trade the
    /// other fast-moving counters of this code base make (see MaterializedFieldStateRepository).</summary>
    internal static readonly TimeSpan RecordCountReuse = TimeSpan.FromSeconds(5);

    private sealed record RecordCountSnapshot(DateTime ReadAtUtc, IReadOnlyDictionary<long, int> Counts);

    private static readonly ConcurrentDictionary<(long Tenant, long App), RecordCountSnapshot> RecordCountSnapshots = new();

    private sealed class RecordCountRow { public long TableId { get; set; } public int Count { get; set; } }

    public async Task<IReadOnlyDictionary<long, int>> GetRecordCountsByAppAsync(long appId, CancellationToken ct = default)
    {
        var key = (QueryContext.TenantId, appId);
        if (RecordCountSnapshots.TryGetValue(key, out var snapshot) && DateTime.UtcNow - snapshot.ReadAtUtc < RecordCountReuse)
            return snapshot.Counts;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<RecordCountRow>(
            new CommandDefinition(RecordCountsByAppSql, new { appId }, cancellationToken: ct));
        var counts = rows.ToDictionary(r => r.TableId, r => r.Count);

        var now = DateTime.UtcNow;
        if (RecordCountSnapshots.Count > 2000)
            foreach (var stale in RecordCountSnapshots.Where(kv => now - kv.Value.ReadAtUtc >= RecordCountReuse).Select(kv => kv.Key).ToList())
                RecordCountSnapshots.TryRemove(stale, out _);
        RecordCountSnapshots[key] = new RecordCountSnapshot(now, counts);
        return counts;
    }

    public async Task<IReadOnlyList<AppTableNavItemDto>> ListNavByAppAsync(long appId, CancellationToken ct = default)
    {
        // The app's table bar, asked on every app entry. Every table write here drops the Tables group first (TablesChanging).
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<AppTableNavItemDto>>(QueryContext.TenantId, TablesCacheGroup, $"nav:{appId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var rows = await connection.QueryAsync<AppTableNavItemDto>(
                new CommandDefinition(ListNavByAppSql, new { appId }, cancellationToken: ct));
            return rows.ToList();
        });
        return cached.Select(CopyOf).ToList();
    }

    // The cached lists are shared: each caller gets its own copies of the (mutable) items.
    private static AppTableNavItemDto CopyOf(AppTableNavItemDto t) => new()
    {
        PublicId = t.PublicId, Name = t.Name, SingularLabel = t.SingularLabel, PluralLabel = t.PluralLabel, Icon = t.Icon, IsShowInBar = t.IsShowInBar,
    };

    private static AppTableAliasDto CopyOf(AppTableAliasDto t) => new() { PublicId = t.PublicId, Alias = t.Alias };

    public async Task<IReadOnlyList<AppTableAliasDto>> ListAliasesByAppAsync(long appId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<AppTableAliasDto>>(QueryContext.TenantId, TablesCacheGroup, $"aliases:{appId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var rows = await connection.QueryAsync<AppTableAliasDto>(
                new CommandDefinition(ListAliasesByAppSql, new { appId }, cancellationToken: ct));
            return rows.ToList();
        });
        return cached.Select(CopyOf).ToList();
    }

    public async Task<int> CountByAppAsync(long appId, string? search, bool? isShowInBar = null, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(CountByAppSql, new
            {
                appId,
                search = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%",
                isShowInBar,
            }, cancellationToken: ct));
    }

    public async Task<bool> NameExistsInAppAsync(long appId, string name, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(NameExistsSql, new { appId, name }, cancellationToken: ct));
    }

    public async Task<bool> AliasExistsInAppAsync(long appId, string alias, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(AliasExistsSql, new { appId, alias }, cancellationToken: ct));
    }

    public async Task<(long Id, Guid PublicId)> CreateAsync(AppTable table, CancellationToken ct = default)
    {
        TablesChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var row = await connection.QuerySingleAsync(
            new CommandDefinition(InsertSql, new
            {
                appId = table.AppId,
                name = table.Name,
                alias = table.Alias,
                singularLabel = table.SingularLabel,
                pluralLabel = table.PluralLabel,
                description = table.Description,
                icon = table.Icon,
                createdBy = QueryContext.UserId,
            }, cancellationToken: ct));
        return ((long)row.Id, (Guid)row.PublicId);
    }

    public async Task UpdatePhysicalNameAsync(long id, string physicalTableName, CancellationToken ct = default)
    {
        TablesChanging(TableScope(id));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(UpdatePhysicalNameSql, new { id, physicalTableName }, cancellationToken: ct));
    }

    public async Task<int> UpdateAsync(Guid publicId, string name, string? singularLabel, string? pluralLabel, string? description, string? icon, long? defaultRecordPickerField1Id = null, long? defaultRecordPickerField2Id = null, long? defaultRecordPickerField3Id = null, bool? isShowInBar = null, CancellationToken ct = default)
    {
        TablesChanging(await ScopeOfAsync(publicId, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteAsync(
            new CommandDefinition(UpdateTableSql, new
            {
                publicId, name, singularLabel, pluralLabel, description, icon,
                defaultRecordPickerField1Id, defaultRecordPickerField2Id, defaultRecordPickerField3Id,
                isShowInBar,
                modifiedBy = QueryContext.UserId,
            }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<(Guid PublicId, string Name)>> SetShowInBarAsync(long appId, IReadOnlyList<Guid> publicIds, bool isShowInBar, CancellationToken ct = default)
    {
        TablesChanging();   // not scoped: a handful of tables at once, and nothing a cached answer holds depends on the nav bar
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var parameters = new { appId, publicIds, isShowInBar, modifiedBy = QueryContext.UserId };
        var changed = (await connection.QueryAsync<(Guid PublicId, string Name)>(
            new CommandDefinition(SelectShowInBarChangesSql, parameters, cancellationToken: ct))).AsList();
        if (changed.Count == 0) return changed;
        await connection.ExecuteAsync(new CommandDefinition(SetShowInBarSql, parameters, cancellationToken: ct));
        return changed;
    }

    public async Task SetKeyFieldAsync(long tableId, long? keyFieldId, CancellationToken ct = default)
    {
        TablesChanging(TableScope(tableId));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(SetKeyFieldSql, new { tableId, keyFieldId, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
    }

    public async Task SetDisplayFieldAsync(long tableId, long? displayFieldId, CancellationToken ct = default)
    {
        TablesChanging(TableScope(tableId));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(SetDisplayFieldSql, new { tableId, displayFieldId, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
    }

    public async Task SetDefaultRecordPickerFieldsAsync(long tableId, long? field1Id, long? field2Id, long? field3Id, CancellationToken ct = default)
    {
        TablesChanging(TableScope(tableId));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(SetDefaultRecordPickerFieldsSql, new { tableId, field1Id, field2Id, field3Id, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
    }

    public async Task UpdateDefaultReportSettingsAsync(Guid publicId, string defaultReportSettings, CancellationToken ct = default)
    {
        TablesChanging(await ScopeOfAsync(publicId, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(UpdateDefaultReportSettingsSql, new
            {
                publicId, defaultReportSettings,
                modifiedBy = QueryContext.UserId,
            }, cancellationToken: ct));
        if (affected == 0)
            throw new NotFoundException("Table", publicId);
    }

    public async Task UpdateCustomDataRuleAsync(Guid publicId, string? customDataRule, bool isEnabled, CancellationToken ct = default)
    {
        TablesChanging(await ScopeOfAsync(publicId, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(UpdateCustomDataRuleSql, new
            {
                publicId, customDataRule, isEnabled,
                modifiedBy = QueryContext.UserId,
            }, cancellationToken: ct));
        if (affected == 0)
            throw new NotFoundException("Table", publicId);
    }

    public async Task SetAutoSaveOnLeaveAsync(Guid publicId, bool isEnabled, CancellationToken ct = default)
    {
        TablesChanging(await ScopeOfAsync(publicId, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(SetAutoSaveOnLeaveSql, new
            {
                publicId, isEnabled,
                modifiedBy = QueryContext.UserId,
            }, cancellationToken: ct));
        if (affected == 0)
            throw new NotFoundException("Table", publicId);
    }

    public async Task DeleteAsync(Guid publicId, CancellationToken ct = default)
    {
        var scope = await ScopeOfAsync(publicId, ct);   // before the Ids group is dropped
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Ids);
        TablesChanging(scope);
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(SoftDeleteSql, new { publicId, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
        if (affected == 0)
            throw new NotFoundException("Table", publicId);
    }

    public async Task IncrementRecordCountAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(IncrementRecordCountSql, new { id }, cancellationToken: ct));
    }

    public async Task IncrementRecordCountByAsync(long id, int count, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        if (count <= 0) return;
        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(IncrementRecordCountBySql, new { id, count }, transaction, cancellationToken: ct));
            return;
        }
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(IncrementRecordCountBySql, new { id, count }, cancellationToken: ct));
    }

    public async Task DecrementRecordCountAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(DecrementRecordCountSql, new { id }, cancellationToken: ct));
    }

    public async Task DecrementRecordCountByAsync(long id, int count, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(DecrementRecordCountBySql, new { id, count }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<QbSourceTableMatch>> ListByQbTableIdAsync(string qbTableId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(qbTableId)) return [];
        const string sql = """
            SELECT t.Id AS TableId, t.PublicId AS TablePublicId, t.Name AS TableName, a.Id AS AppId, a.PublicId AS AppPublicId, a.Name AS AppName
            FROM meta.AppTable t
            JOIN meta.App a ON a.Id = t.AppId
            WHERE t.QBTableID = @qbTableId AND t.IsDeleted = 0 AND a.IsDeleted = 0
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<QbSourceTableMatch>(
            new CommandDefinition(sql, new { qbTableId = new DbString { Value = qbTableId.Trim(), IsAnsi = false, Length = 20 } }, cancellationToken: ct));
        return rows.ToList();
    }
    public async Task<long> GetDataSizeBytesAsync(long appTableId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        // The data rows only (heap or clustered index); a table with no rows uses 0 bytes, as Quickbase shows "0 KB".
        return await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            """
            SELECT CASE WHEN SUM(ps.row_count) = 0 THEN 0 ELSE SUM(CAST(ps.used_page_count AS BIGINT)) * 8192 END
            FROM sys.dm_db_partition_stats ps
            WHERE ps.object_id = OBJECT_ID(@name) AND ps.index_id IN (0, 1)
            """, new { name = PowerBase.Domain.Constants.PhysicalNaming.FullTableName(appTableId) }, cancellationToken: ct)) ?? 0;
    }
}
