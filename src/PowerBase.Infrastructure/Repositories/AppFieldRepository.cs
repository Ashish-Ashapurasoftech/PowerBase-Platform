using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Application.Fields.Queries.GetFieldUsage;

namespace PowerBase.Infrastructure.Repositories;

public class AppFieldRepository : TenantRepositoryBase, IAppFieldRepository
{
    private const string SelectColumns = """
        af.Id, af.PublicId, af.AppTableId, af.FieldTypeId, ft.Code AS TypeCode,
        af.Name, af.Label, af.Description, af.HelpText, af.PhysicalColumnName, af.DefaultValue,
        af.IsRequired, af.IsSearchable, af.IsSortable, af.IsFilterable, af.IsReportable, af.IsAuditable,
        af.IsUnique, af.IsSystem, af.Fid, af.Settings, af.IsEncrypted, af.IsAutoFill, af.SnapshotSourceFid, af.SnapshotEditable, af.IsSharedValues, af.IsHidden, af.IsDeleted, af.CreatedOn, af.CreatedBy
        """;

    private const string GetByIdInTableSql = $"""
        SELECT {SelectColumns}
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.Id         = @fieldId
          AND af.AppTableId = @tableId
          AND af.IsDeleted  = 0
        """;

    private const string ListByTableSql = $"""
        SELECT {SelectColumns}
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId
          AND af.IsDeleted  = 0
        ORDER BY af.Id
        """;

    // Same list, plus the stored Azure AI Search slot(s). Which variant runs depends on which columns exist (see GetSlotColumnsAsync),
    // so the application keeps working, with search answered from SQL, if it is deployed before migrations 084/085 have run.
    // Every live field of every live table of one app, in one round trip (a table at a time made matching a file against
    // dozens of apps with thousands of tables send thousands of queries).
    private const string ListByAppSql = $"""
        SELECT {SelectColumns}
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        JOIN meta.AppTable t ON t.Id = af.AppTableId
        WHERE t.AppId     = @appId
          AND t.IsDeleted = 0
          AND af.IsDeleted = 0
        ORDER BY af.AppTableId, af.Id
        """;

    // The "Fields" column of the manage-tables listing: live, non-hidden fields per live table. Same rule the listing's old
    // correlated sub-query used, in one grouped read for the whole app.
    private const string CountVisibleByTableSql = """
        SELECT af.AppTableId AS TableId, COUNT(1) AS [Count]
        FROM meta.AppField af
        JOIN meta.AppTable t ON t.Id = af.AppTableId
        WHERE t.AppId = @appId
          AND t.IsDeleted = 0
          AND af.IsDeleted = 0
          AND af.IsHidden = 0
        GROUP BY af.AppTableId
        """;

    private sealed class TableFieldCountRow { public long TableId { get; set; } public int Count { get; set; } }

    private const string ListByTableWithSlotSql = $"""
        SELECT {SelectColumns}, af.SearchSlot
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId
          AND af.IsDeleted  = 0
        ORDER BY af.Id
        """;

    private const string ListByTableWithSlotsSql = $"""
        SELECT {SelectColumns}, af.SearchSlot, af.SearchSlotEnd
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId
          AND af.IsDeleted  = 0
        ORDER BY af.Id
        """;

    // Every field of the table, deleted ones included: a slot held by a deleted field must stay reserved.
    private const string ListAllForSlotSql = """
        SELECT af.Id, af.AppTableId, af.Fid, af.IsDeleted, af.IsSearchable, af.IsFilterable, af.SearchSlot, ft.Code AS TypeCode, af.Settings
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId
        """;

    private const string ListAllForSlotsSql = """
        SELECT af.Id, af.AppTableId, af.Fid, af.IsDeleted, af.IsSearchable, af.IsFilterable, af.SearchSlot, af.SearchSlotEnd, ft.Code AS TypeCode, af.Settings
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId
        """;

    // Compare-and-set: only if the field still holds what the decision was based on.
    private const string SetSearchSlotSql = """
        UPDATE meta.AppField SET SearchSlot = @slot
        WHERE Id = @id AND ISNULL(SearchSlot, '') = ISNULL(@oldSlot, '')
        """;

    private const string SetSearchSlotsSql = """
        UPDATE meta.AppField SET SearchSlot = @slot, SearchSlotEnd = @endSlot
        WHERE Id = @id AND ISNULL(SearchSlot, '') = ISNULL(@oldSlot, '') AND ISNULL(SearchSlotEnd, '') = ISNULL(@oldEndSlot, '')
        """;

    private const string MarkWideSql = """
        UPDATE af
        SET af.SearchSlot = 'f_' + CAST(af.Fid AS VARCHAR(11)),
            af.SearchSlotEnd = CASE WHEN ft.Code IN ('NumericRange', 'DateRange') THEN 'f_' + CAST(af.Fid AS VARCHAR(11)) + '_e' END
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId AND af.IsDeleted = 0 AND af.Fid IS NOT NULL
          AND (af.IsFilterable = 1 OR af.IsSearchable = 1) AND ft.Code <> 'Time'
        """;

    private const string MarkWideNoEndSql = """
        UPDATE af
        SET af.SearchSlot = 'f_' + CAST(af.Fid AS VARCHAR(11))
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId AND af.IsDeleted = 0 AND af.Fid IS NOT NULL
          AND (af.IsFilterable = 1 OR af.IsSearchable = 1) AND ft.Code <> 'Time'
        """;

    private enum SlotColumns { Unknown = 0, None = 1, SlotOnly = 2, Both = 3 }

    // Which slot columns exist. A positive answer is cached for the life of the process; a "missing" answer is re-checked every minute.
    private static int _slotColumns;
    private static long _slotColumnsCheckedTicks;

    private static async Task<SlotColumns> GetSlotColumnsAsync(IDbConnection connection, CancellationToken ct, IDbTransaction? tx = null)
    {
        var known = (SlotColumns)Volatile.Read(ref _slotColumns);
        if (known == SlotColumns.Both) return known;
        if (known != SlotColumns.Unknown && DateTime.UtcNow.Ticks - Interlocked.Read(ref _slotColumnsCheckedTicks) < TimeSpan.FromMinutes(1).Ticks)
            return known;

        var row = await connection.QuerySingleAsync<(int? Slot, int? End)>(new CommandDefinition(
            "SELECT COL_LENGTH('meta.AppField', 'SearchSlot') AS Slot, COL_LENGTH('meta.AppField', 'SearchSlotEnd') AS [End]",
            transaction: tx, cancellationToken: ct));
        var state = row.Slot is null ? SlotColumns.None : row.End is null ? SlotColumns.SlotOnly : SlotColumns.Both;
        Interlocked.Exchange(ref _slotColumnsCheckedTicks, DateTime.UtcNow.Ticks);
        Volatile.Write(ref _slotColumns, (int)state);
        return state;
    }

    // The three list/count templates below skip fields flagged IsHidden — the hidden "(original)" Text
    // field a relationship conversion creates (see HelperFields).
    // The field still exists everywhere else (ListByTableAsync is unchanged), so reads/projection can use it.
    // {0} = whitelisted "column direction" fragment; {1} = whitelisted filter-predicate fragment —
    // both built from fixed C# switches (ResolveSortColumn/ResolveFilterFragment), never from raw
    // user input, so string.Format here can't introduce SQL injection.
    private const string ListByTablePagedSqlTemplate = """
        SELECT af.Id, af.PublicId, af.Name, af.Label, af.Description, ft.Code AS TypeCode,
               af.IsRequired, af.IsSearchable, af.IsSortable, af.IsFilterable, af.IsReportable, af.IsAuditable,
               af.IsUnique, af.IsSystem, af.IsAutoFill, af.SnapshotSourceFid, af.SnapshotEditable, af.IsSharedValues, af.Fid, af.CreatedOn,
               -- The type a Reference / Lookup / Summary is shown as (its settings' resultTypeCode, see RelationshipTypeLabel).
               CASE WHEN ft.Code IN ('Reference', 'Lookup', 'Summary') AND ISJSON(af.Settings) = 1
                    THEN JSON_VALUE(af.Settings, '$.resultTypeCode') END AS ResultTypeCode,
               -- A calculated Reference's formula type (RelationshipTypeLabel.CalculatedResultType is the C# twin of this rule).
               -- An empty formula box ("" — DATALENGTH, as '' = ' ' in SQL) with a result type counts too (HasEmptyFormula).
               CASE WHEN ft.Code = 'Reference' AND ISJSON(af.Settings) = 1
                         AND (NULLIF(LTRIM(RTRIM(JSON_VALUE(af.Settings, '$.formulaExpression'))), '') IS NOT NULL
                              OR (DATALENGTH(JSON_VALUE(af.Settings, '$.formulaExpression')) = 0
                                  AND NULLIF(LTRIM(RTRIM(JSON_VALUE(af.Settings, '$.formulaResultType'))), '') IS NOT NULL))
                    THEN JSON_VALUE(af.Settings, '$.formulaResultType') END AS CalculatedResultType
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId
          AND af.IsDeleted = 0
          AND (@search IS NULL OR af.Label LIKE @search)
          AND af.IsHidden = 0
          {1}
        ORDER BY {0}
        OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
        """;

    // Same shape as ListByTablePagedSqlTemplate minus the OFFSET/FETCH — every matching row, one call.
    private const string ListByTableFilteredSqlTemplate = """
        SELECT af.Id, af.PublicId, af.Name, af.Label, af.Description, ft.Code AS TypeCode,
               af.IsRequired, af.IsSearchable, af.IsSortable, af.IsFilterable, af.IsReportable, af.IsAuditable,
               af.IsUnique, af.IsSystem, af.IsAutoFill, af.SnapshotSourceFid, af.SnapshotEditable, af.IsSharedValues, af.Fid, af.CreatedOn,
               -- The type a Reference / Lookup / Summary is shown as (its settings' resultTypeCode, see RelationshipTypeLabel).
               CASE WHEN ft.Code IN ('Reference', 'Lookup', 'Summary') AND ISJSON(af.Settings) = 1
                    THEN JSON_VALUE(af.Settings, '$.resultTypeCode') END AS ResultTypeCode,
               -- A calculated Reference's formula type (RelationshipTypeLabel.CalculatedResultType is the C# twin of this rule).
               -- An empty formula box ("" — DATALENGTH, as '' = ' ' in SQL) with a result type counts too (HasEmptyFormula).
               CASE WHEN ft.Code = 'Reference' AND ISJSON(af.Settings) = 1
                         AND (NULLIF(LTRIM(RTRIM(JSON_VALUE(af.Settings, '$.formulaExpression'))), '') IS NOT NULL
                              OR (DATALENGTH(JSON_VALUE(af.Settings, '$.formulaExpression')) = 0
                                  AND NULLIF(LTRIM(RTRIM(JSON_VALUE(af.Settings, '$.formulaResultType'))), '') IS NOT NULL))
                    THEN JSON_VALUE(af.Settings, '$.formulaResultType') END AS CalculatedResultType
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId
          AND af.IsDeleted = 0
          AND (@search IS NULL OR af.Label LIKE @search)
          AND af.IsHidden = 0
          {1}
        ORDER BY {0}
        """;

    private const string CountByTableFilteredSqlTemplate = """
        SELECT COUNT(1)
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId
          AND af.IsDeleted = 0
          AND (@search IS NULL OR af.Label LIKE @search)
          AND af.IsHidden = 0
          {0}
        """;

    private const string NameExistsSql = """
        SELECT CAST(CASE WHEN EXISTS (
            SELECT 1 FROM meta.AppField
            WHERE AppTableId = @tableId AND Name = @name AND IsDeleted = 0
        ) THEN 1 ELSE 0 END AS BIT)
        """;

    private const string LabelExistsSql = """
        SELECT CAST(CASE WHEN EXISTS (
            SELECT 1 FROM meta.AppField
            WHERE AppTableId = @tableId AND Label = @label AND IsDeleted = 0
              AND (@excludeFieldId IS NULL OR Id <> @excludeFieldId)
        ) THEN 1 ELSE 0 END AS BIT)
        """;

    // Decision Q4 (see ComputedFieldSearch): a Lookup / Summary / Formula is always Searchable and Filterable. Every write of those flags
    // below applies it in SQL too, so a path that does not go through a handler (an import, a type change) cannot store them off.
    // Same rule as PhysicalNaming.IsMaterializableTypeCode; lft is core.FieldType.
    private const string ComputedFieldTypeSql = "(lft.Code IN ('Lookup', 'Summary', 'Formula') OR lft.Code LIKE 'Formula[_]%')";
    private const string NewFieldLockedSql =
        $"@isHidden = 0 AND @isSystem = 0 AND EXISTS (SELECT 1 FROM core.FieldType lft WHERE lft.Id = @fieldTypeId AND {ComputedFieldTypeSql})";
    private const string RowLockedSql =
        $"meta.AppField.IsHidden = 0 AND meta.AppField.IsSystem = 0 AND EXISTS (SELECT 1 FROM core.FieldType lft WHERE lft.Id = meta.AppField.FieldTypeId AND {ComputedFieldTypeSql})";

    private const string InsertSql = $"""
        INSERT INTO meta.AppField
            (AppTableId, FieldTypeId, Name, Label, Description, HelpText, IsRequired, DefaultValue,
             IsSystem, PhysicalColumnName, IsSearchable, IsSortable, IsFilterable, IsReportable, IsAuditable, IsEncrypted, IsAutoFill, IsHidden,
             Fid, Settings, DisplayOrder, IsDeleted, CreatedOn, CreatedBy)
        OUTPUT INSERTED.Id, INSERTED.PublicId
        VALUES (@tableId, @fieldTypeId, @name, @label, @description, @helpText, @isRequired, @defaultValue,
                @isSystem, @physicalColumnName,
                CASE WHEN {NewFieldLockedSql} THEN 1 ELSE @isSearchable END, @isSortable,
                CASE WHEN {NewFieldLockedSql} THEN 1 ELSE @isFilterable END, @isReportable, @isAuditable, @isEncrypted, @isAutoFill, @isHidden,
                @fid, @settings, @displayOrder, 0, SYSUTCDATETIME(), @createdBy)
        """;

    private const string GetNextFidSql = """
        SELECT ISNULL(MAX(Fid), 5) + 1 FROM meta.AppField WHERE AppTableId = @tableId
        """;

    private const string GetByFidInTableSql = $"""
        SELECT {SelectColumns}
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId AND af.Fid = @fid AND af.IsDeleted = 0
        """;

    private const string UpdatePhysicalColumnNameSql = """
        UPDATE meta.AppField SET PhysicalColumnName = @physicalColumnName WHERE Id = @id
        """;

    private const string UpdateSettingsSql = """
        UPDATE meta.AppField SET Settings = @settings, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy WHERE Id = @id
        """;

    private const string SetSearchableReportableSql = $"""
        UPDATE meta.AppField SET IsSearchable = CASE WHEN {RowLockedSql} THEN 1 ELSE @isSearchable END, IsReportable = @isReportable,
            ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy WHERE Id = @id
        """;

    // TypeCode is not a physical column on meta.AppField — it's derived via the ft.Code join in
    // SelectColumns, so changing type is just a FieldTypeId swap. A field that becomes a Lookup / Summary / Formula is made Searchable
    // and Filterable (decision Q4); one that stops being one keeps its flags.
    private const string UpdateFieldTypeSql = $"""
        UPDATE meta.AppField
        SET FieldTypeId = @fieldTypeId, Settings = @settings, IsRequired = @isRequired,
            IsSearchable = CASE WHEN meta.AppField.IsHidden = 0 AND meta.AppField.IsSystem = 0
                AND EXISTS (SELECT 1 FROM core.FieldType lft WHERE lft.Id = @fieldTypeId AND {ComputedFieldTypeSql}) THEN 1 ELSE IsSearchable END,
            IsFilterable = CASE WHEN meta.AppField.IsHidden = 0 AND meta.AppField.IsSystem = 0
                AND EXISTS (SELECT 1 FROM core.FieldType lft WHERE lft.Id = @fieldTypeId AND {ComputedFieldTypeSql}) THEN 1 ELSE IsFilterable END,
            ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
        WHERE Id = @id
        """;

    private const string GetByPublicIdSql = $"""
        SELECT {SelectColumns}
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.PublicId = @publicId AND af.IsDeleted = 0
        """;

    // No "AND IsSystem = 0" here (deliberately removed) — system fields now legitimately reach
    // this path too, with their persisted values already coerced to the restricted allow-list by
    // UpdateFieldCommandHandler before this SQL ever runs (Label/Description pinned, most flags
    // forced false, Settings stripped). Excluding IsSystem rows here used to be redundant
    // defense-in-depth for a save path system fields never took; now it just silently matches zero
    // rows and the handler reports a false "Field not found" for every system-field save.
    private const string UpdateFieldSql = $"""
        UPDATE meta.AppField
        SET Label = @label, Description = @description,
            IsRequired = @isRequired, DefaultValue = @defaultValue,
            IsSearchable = CASE WHEN {RowLockedSql} THEN 1 ELSE @isSearchable END, IsSortable = @isSortable,
            IsFilterable = CASE WHEN {RowLockedSql} THEN 1 ELSE @isFilterable END, IsReportable = @isReportable, IsAuditable = @isAuditable,
            IsUnique = @isUnique,
            IsEncrypted = @isEncrypted,
            IsAutoFill = @isAutoFill,
            Settings = @settings,
            ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
        WHERE PublicId = @publicId AND AppTableId = @tableId AND IsDeleted = 0
        """;

    private const string SetSnapshotConfigSql = """
        UPDATE meta.AppField
        SET SnapshotSourceFid = @sourceFid, SnapshotEditable = @editable
        WHERE Id = @id AND IsDeleted = 0
        """;

    private const string SetHelpTextSql = """
        UPDATE meta.AppField
        SET HelpText = @helpText
        WHERE Id = @id AND IsDeleted = 0
        """;

    private const string SetSharedValuesSql = """
        UPDATE meta.AppField
        SET IsSharedValues = @isSharedValues
        WHERE Id = @id AND IsDeleted = 0
        """;

    private const string ListSharedValuesFieldsSql = """
        SELECT a.PublicId AS AppPublicId, a.Name AS AppName, t.PublicId AS TablePublicId, t.Name AS TableName,
               af.PublicId AS FieldPublicId, af.Fid, af.Label, af.Name, ft.Code AS TypeCode
        FROM meta.AppField af
        JOIN meta.AppTable t ON t.Id = af.AppTableId
        JOIN meta.App a ON a.Id = t.AppId
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.IsSharedValues = 1 AND af.IsDeleted = 0 AND af.Fid IS NOT NULL
          AND t.IsDeleted = 0 AND a.IsDeleted = 0 AND t.AppId IN @appIds
        ORDER BY a.Name, t.Name, af.Label
        """;

    private const string SoftDeleteFieldSql = """
        DECLARE @fid INT = (
                   SELECT Fid FROM meta.AppField
                   WHERE PublicId = @publicId AND AppTableId = @tableId AND IsSystem = 0 AND IsDeleted = 0);
               -- Remove orphaned FormElement rows that point to this field's Fid
               DELETE fe
               FROM meta.FormElement fe
               JOIN meta.FormSection fs ON fs.Id = fe.FormSectionId
               JOIN meta.Form f ON f.Id = fs.FormId
               WHERE f.AppTableId = @tableId
                 AND fe.AppFieldId = @fid;
               -- Soft-delete the field itself
               UPDATE meta.AppField
               SET IsDeleted = 1, DeletedOn = SYSUTCDATETIME(), DeletedBy = @deletedBy
               WHERE PublicId = @publicId AND AppTableId = @tableId AND IsSystem = 0 AND IsDeleted = 0
        """;

    private const string SoftBulkDeleteFieldsSql = """
        -- Collect the Fids of all fields being deleted
        DECLARE @fids TABLE (Fid INT);
        INSERT INTO @fids
        SELECT Fid FROM meta.AppField
        WHERE PublicId IN @publicIds AND AppTableId = @tableId AND IsSystem = 0 AND IsDeleted = 0;
        -- Remove orphaned FormElement rows that point to any of those Fids
        DELETE fe
        FROM meta.FormElement fe
        JOIN meta.FormSection fs ON fs.Id = fe.FormSectionId
        JOIN meta.Form f ON f.Id = fs.FormId
        WHERE f.AppTableId = @tableId
          AND fe.AppFieldId IN (SELECT Fid FROM @fids);
        -- Soft-delete the fields themselves
        UPDATE meta.AppField                        
        SET IsDeleted = 1, DeletedOn = SYSUTCDATETIME(), DeletedBy = @deletedBy
        WHERE PublicId IN @publicIds AND AppTableId = @tableId AND IsSystem = 0 AND IsDeleted = 0
        """;

    private const string FieldsCacheGroup = MetadataCacheGroups.Fields;

    private readonly IMetadataCache _cache;
    /// <summary>Stored columns (c_{fid}): a definition change stops the columns that read the field from being used until rebuilt.</summary>
    private readonly PowerBase.Application.Compute.IMaterializedFieldState? _materialized;

    public AppFieldRepository(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IMetadataCache cache,
        PowerBase.Application.Compute.IMaterializedFieldState? materialized = null)
        : base(connectionFactory, queryContext)
    {
        _cache = cache;
        _materialized = materialized;
    }

    /// <summary>Design 12B: after a change to what a field IS (settings, type, deletion, encryption), every stored column built from it —
    /// its own, and every Lookup / Summary reading it — goes back to "not built" and is rebuilt by the worker; reads use the dynamic path
    /// meanwhile. In the change's own transaction when it has one.</summary>
    private Task InvalidateMaterializedAsync(IReadOnlyCollection<long> fieldIds, IDbTransaction? transaction, CancellationToken ct) =>
        _materialized is null || fieldIds.Count == 0 ? Task.CompletedTask : _materialized.InvalidateAsync(fieldIds, transaction, ct);

    private async Task<IReadOnlyList<long>> FieldIdsAsync(IEnumerable<Guid> publicIds, long tableId, IDbTransaction? transaction, CancellationToken ct)
    {
        if (_materialized is null) return [];
        const string sql = "SELECT Id FROM meta.AppField WHERE PublicId IN @publicIds AND AppTableId = @tableId";
        if (transaction is not null)
            return (await transaction.Connection!.QueryAsync<long>(new CommandDefinition(sql, new { publicIds, tableId }, transaction, cancellationToken: ct))).AsList();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return (await connection.QueryAsync<long>(new CommandDefinition(sql, new { publicIds, tableId }, cancellationToken: ct))).AsList();
    }

    /// <summary>Drops the cached field lists of this tenant. Called BEFORE each write below (see <see cref="IMetadataCache.Invalidate"/>).
    /// A write that knows its table says so: the cached report answers that read other tables keep their keys (see <see cref="CacheScope"/>).
    /// Without a table (<c>default</c>) every cached answer of the tenant leaves, as before.</summary>
    private void FieldsChanging(CacheScope scope = default, bool inTransaction = false)
    {
        _cache.Invalidate(QueryContext.TenantId, FieldsCacheGroup, scope, inTransaction);
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Relationships, scope, inTransaction);
        // The role field-access maps are read through a join on meta.AppField.
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Access, scope, inTransaction);
        // So are the cached form layouts (FormRepository.GetLayoutAsync) and the grid-edit rule lists. Forms is not scoped: the record picker's
        // answers ask for it and are keyed on the form's table, which is not the table the picker reads.
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Forms, inTransaction);
    }

    private static CacheScope TableScope(long tableId) => tableId > 0 ? CacheScope.Tables(tableId) : default;

    /// <summary>The table of a field, for a write that is given only the field's id (its table never changes). No scope when the field is
    /// not found: the write is then an ordinary one. In the write's own transaction when it has one (another connection would wait for it).</summary>
    private async Task<CacheScope> ScopeOfFieldAsync(long fieldId, IDbTransaction? transaction, CancellationToken ct)
    {
        const string sql = "SELECT AppTableId FROM meta.AppField WHERE Id = @fieldId";
        if (transaction is not null)
            return TableScope(await transaction.Connection!.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(sql, new { fieldId }, transaction, cancellationToken: ct)) ?? 0);
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return TableScope(await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(sql, new { fieldId }, cancellationToken: ct)) ?? 0);
    }

    public async Task<AppField> GetByIdInTableAsync(long fieldId, long tableId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var field = await connection.QuerySingleOrDefaultAsync<AppField>(
            new CommandDefinition(GetByIdInTableSql, new { fieldId, tableId }, cancellationToken: ct));
        return field ?? throw new NotFoundException("Field", fieldId);
    }

    public async Task<IReadOnlyList<AppField>> ListByTableAsync(long tableId, CancellationToken ct = default)
    {
        // Every request gets its own copies: callers are free to change the fields they receive.
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<AppField>>(QueryContext.TenantId, FieldsCacheGroup, $"table:{tableId}",
            () => LoadFieldsByTableAsync(tableId, ct));
        return cached.Select(f => f.Clone()).ToList();
    }

    public async Task<IReadOnlyList<AppField>> ListByAppAsync(long appId, CancellationToken ct = default)
    {
        // Same group as ListByTableAsync: every field write drops it first (FieldsChanging), and so do the services that rewrite
        // field rows directly (column conversion, encryption cleanup). Each caller gets its own copies.
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<AppField>>(QueryContext.TenantId, FieldsCacheGroup, $"app:{appId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var results = await connection.QueryAsync<AppField>(
                new CommandDefinition(ListByAppSql, new { appId }, cancellationToken: ct));
            return results.AsList();
        });
        return cached.Select(f => f.Clone()).ToList();
    }

    public async Task<IReadOnlyDictionary<long, int>> CountVisibleByTableAsync(long appId, CancellationToken ct = default)
    {
        // Same group as the field lists, so every field write (add, delete, hide/show, conversion, encryption) drops it first.
        // A table with no visible field has no entry: the caller reads that as 0.
        return await _cache.GetOrAddAsync<IReadOnlyDictionary<long, int>>(QueryContext.TenantId, FieldsCacheGroup, $"visiblecount:{appId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            var rows = await connection.QueryAsync<TableFieldCountRow>(
                new CommandDefinition(CountVisibleByTableSql, new { appId }, cancellationToken: ct));
            return rows.ToDictionary(r => r.TableId, r => r.Count);
        });
    }

    private async Task<IReadOnlyList<AppField>> LoadFieldsByTableAsync(long tableId, CancellationToken ct)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var sql = await GetSlotColumnsAsync(connection, ct) switch
        {
            SlotColumns.Both => ListByTableWithSlotsSql,
            SlotColumns.SlotOnly => ListByTableWithSlotSql,
            _ => ListByTableSql
        };
        var results = await connection.QueryAsync<AppField>(
            new CommandDefinition(sql, new { tableId }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<int> EnsureSearchSlotsAsync(long tableId, CancellationToken ct = default)
    {
        FieldsChanging(TableScope(tableId), inTransaction: true); // the slots are allocated in a transaction of its own
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        var columns = await GetSlotColumnsAsync(connection, ct);
        if (columns is SlotColumns.None or SlotColumns.Unknown) return 0;
        var supportsEnd = columns == SlotColumns.Both;

        // Allocation runs under a per-table lock held for the transaction: two instances (or the API and a worker) allocating for
        // the same table at once would otherwise both see the same free slot. The unique indexes stay as a backstop.
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        try
        {
            // sp_getapplock reports failure (timeout, deadlock victim) by return code, not by exception.
            var rc = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "DECLARE @r INT; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000; SELECT @r;",
                new { res = $"pb_search_slots_{tableId}" }, tx, cancellationToken: ct));
            if (rc < 0) throw new InvalidOperationException($"Could not lock search slot allocation for table {tableId} (sp_getapplock returned {rc}).");

            var all = (await connection.QueryAsync<AppField>(new CommandDefinition(
                supportsEnd ? ListAllForSlotsSql : ListAllForSlotSql, new { tableId }, tx, cancellationToken: ct))).AsList();
            var assignments = PowerBase.Application.Search.SearchSlotResolver.AllocateMissingSlots(all, supportsEnd);

            var changed = 0;
            foreach (var a in assignments)
            {
                changed += supportsEnd
                    ? await connection.ExecuteAsync(new CommandDefinition(SetSearchSlotsSql,
                        new { id = a.FieldId, slot = a.Slot, endSlot = a.EndSlot, oldSlot = a.OldSlot, oldEndSlot = a.OldEndSlot }, tx, cancellationToken: ct))
                    : await connection.ExecuteAsync(new CommandDefinition(SetSearchSlotSql,
                        new { id = a.FieldId, slot = a.Slot, oldSlot = a.OldSlot }, tx, cancellationToken: ct));
            }
            await tx.CommitAsync(ct);
            return changed;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    // Only a deleted field, and only while it still holds the column the cleanup emptied (compare-and-set, like slot allocation).
    private const string ReleaseDeletedFieldSlotSql = """
        UPDATE meta.AppField SET SearchSlot = NULL
        WHERE AppTableId = @tableId AND Fid = @fid AND IsDeleted = 1 AND SearchSlot = @slot
        """;

    private const string ReleaseDeletedFieldSlotsSql = """
        UPDATE meta.AppField SET SearchSlot = NULL, SearchSlotEnd = NULL
        WHERE AppTableId = @tableId AND Fid = @fid AND IsDeleted = 1 AND SearchSlot = @slot
        """;

    // A table's own (wide) index has one column per field and no pool to give back: only shared-index slots are listed.
    private const string ListDeletedSlotHoldersSql = """
        SELECT af.Id, af.AppTableId, af.Fid, af.IsDeleted, af.SearchSlot, af.SearchSlotEnd, ft.Code AS TypeCode
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId AND af.IsDeleted = 1 AND af.Fid IS NOT NULL
          AND af.SearchSlot IS NOT NULL AND af.SearchSlot NOT LIKE 'f[_]%'
        """;

    private const string ListDeletedSlotHolderSql = """
        SELECT af.Id, af.AppTableId, af.Fid, af.IsDeleted, af.SearchSlot, ft.Code AS TypeCode
        FROM meta.AppField af
        JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
        WHERE af.AppTableId = @tableId AND af.IsDeleted = 1 AND af.Fid IS NOT NULL
          AND af.SearchSlot IS NOT NULL AND af.SearchSlot NOT LIKE 'f[_]%'
        """;

    public async Task<int> ReleaseDeletedFieldSlotAsync(long tableId, long fid, string slot, CancellationToken ct = default)
    {
        if (PowerBase.Application.Search.SearchSlotResolver.IsWideSlot(slot)) return 0;
        FieldsChanging(TableScope(tableId));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var columns = await GetSlotColumnsAsync(connection, ct);
        if (columns is SlotColumns.None or SlotColumns.Unknown) return 0;
        return await connection.ExecuteAsync(new CommandDefinition(
            columns == SlotColumns.Both ? ReleaseDeletedFieldSlotsSql : ReleaseDeletedFieldSlotSql, new { tableId, fid, slot }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AppField>> ListDeletedSlotHoldersAsync(long tableId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var columns = await GetSlotColumnsAsync(connection, ct);
        if (columns is SlotColumns.None or SlotColumns.Unknown) return [];
        return (await connection.QueryAsync<AppField>(new CommandDefinition(
            columns == SlotColumns.Both ? ListDeletedSlotHoldersSql : ListDeletedSlotHolderSql, new { tableId }, cancellationToken: ct))).AsList();
    }

    public async Task MarkTableWideAsync(long tableId, CancellationToken ct = default)
    {
        FieldsChanging(TableScope(tableId));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var columns = await GetSlotColumnsAsync(connection, ct);
        if (columns is SlotColumns.None or SlotColumns.Unknown) return;
        await connection.ExecuteAsync(new CommandDefinition(
            columns == SlotColumns.Both ? MarkWideSql : MarkWideNoEndSql, new { tableId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AppFieldListItemDto>> ListByTablePagedAsync(
        long tableId, int page, int pageSize, string? search, string sortBy, bool sortDesc, string? filter, CancellationToken ct = default)
    {
        var column = ResolveSortColumn(sortBy);
        var (filterFragment, categoryFilter) = ResolveFilterFragment(filter);
        var sql = string.Format(ListByTablePagedSqlTemplate, $"{column} {(sortDesc ? "DESC" : "ASC")}, af.Id", filterFragment);

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<AppFieldListItemDto>(
            new CommandDefinition(sql, new
            {
                tableId,
                search = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%",
                categoryFilter,
                offset = (page - 1) * pageSize,
                pageSize
            }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<AppFieldListItemDto>> ListByTableFilteredAsync(
        long tableId, string? search, string sortBy, bool sortDesc, string? filter, CancellationToken ct = default)
    {
        var column = ResolveSortColumn(sortBy);
        var (filterFragment, categoryFilter) = ResolveFilterFragment(filter);
        var sql = string.Format(ListByTableFilteredSqlTemplate, $"{column} {(sortDesc ? "DESC" : "ASC")}, af.Id", filterFragment);

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<AppFieldListItemDto>(
            new CommandDefinition(sql, new
            {
                tableId,
                search = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%",
                categoryFilter,
            }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<int> CountByTableAsync(long tableId, string? search, string? filter, CancellationToken ct = default)
    {
        var (filterFragment, categoryFilter) = ResolveFilterFragment(filter);
        var sql = string.Format(CountByTableFilteredSqlTemplate, filterFragment);

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(sql, new
            {
                tableId,
                search = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%",
                categoryFilter,
            }, cancellationToken: ct));
    }

    /// <summary>Maps a grid column name to its SQL sort expression. Settings is intentionally not
    /// sortable (excluded from the grid entirely). Unknown values fall back to Name.</summary>
    private static string ResolveSortColumn(string sortBy) => sortBy switch
    {
        "id" => "af.Id",
        "label" => "af.Label",
        "description" => "af.Description",
        "typeCode" => "TypeCode",
        "isRequired" => "af.IsRequired",
        "isSearchable" => "af.IsSearchable",
        "isSortable" => "af.IsSortable",
        "isFilterable" => "af.IsFilterable",
        "isReportable" => "af.IsReportable",
        "isAuditable" => "af.IsAuditable",
        "isUnique" => "af.IsUnique",
        "isSystem" => "af.IsSystem",
        "fid" => "af.Fid",
        "createdOn" => "af.CreatedOn",
        _ => "af.Name",
    };

    private static readonly HashSet<string> CategoryFilterValues =
        new(StringComparer.OrdinalIgnoreCase) { "Text", "Numeric", "Date", "Other", "User", "Formula", "Relationship", "Action" };

    /// <summary>Exact field-type codes the Field List "Show" dropdown can filter to individually via
    /// a "Type:&lt;code&gt;" filter value — finer-grained than the Category filter above (e.g. just
    /// Duration fields, not the whole Date category). Some of these codes collide with a category
    /// name (Text, User), which is exactly why the "Type:" prefix exists — it disambiguates which
    /// of the two the caller means.</summary>
    private static readonly HashSet<string> TypeCodeFilterValues =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Text", "Duration", "Boolean", "Phone", "Address", "Email",
            "User", "MultiUser", "MultiSelect", "File", "Url", "ReportLink",
        };

    /// <summary>Resolves the "filter" dropdown value into a whitelisted SQL predicate fragment (never
    /// built from raw user input) plus the parameter value when the filter needs one.
    /// "All Fields", blank, or an unrecognized value returns no filter (the full dataset).</summary>
    private static (string Fragment, string? CategoryFilter) ResolveFilterFragment(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return (string.Empty, null);

        var value = filter.Trim();

        // "Type:<code>" — exact field-type match, e.g. "Type:Duration".
        if (value.StartsWith("Type:", StringComparison.OrdinalIgnoreCase))
        {
            var typeCode = value["Type:".Length..];
            return TypeCodeFilterValues.TryGetValue(typeCode, out var resolvedType)
                ? ("AND ft.Code = @categoryFilter", resolvedType)
                : (string.Empty, null);
        }

        // "Name:<exact name>" — e.g. "Name:Record ID#" for the built-in key field.
        if (value.StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
        {
            var name = value["Name:".Length..];
            return string.IsNullOrEmpty(name) ? (string.Empty, null) : ("AND af.Name = @categoryFilter", name);
        }

        if (CategoryFilterValues.TryGetValue(value, out var category))
            return ("AND ft.Category = @categoryFilter", category);

        return value switch
        {
            var v when string.Equals(v, "System Fields", StringComparison.OrdinalIgnoreCase) => ("AND af.IsSystem = 1", null),
            var v when string.Equals(v, "Custom Fields", StringComparison.OrdinalIgnoreCase) => ("AND af.IsSystem = 0", null),
            var v when string.Equals(v, "Required Fields", StringComparison.OrdinalIgnoreCase) => ("AND af.IsRequired = 1", null),
            var v when string.Equals(v, "Reportable Fields", StringComparison.OrdinalIgnoreCase) => ("AND af.IsReportable = 1", null),
            var v when string.Equals(v, "Searchable Fields", StringComparison.OrdinalIgnoreCase) => ("AND af.IsSearchable = 1", null),
            var v when string.Equals(v, "Filterable Fields", StringComparison.OrdinalIgnoreCase) => ("AND af.IsFilterable = 1", null),
            var v when string.Equals(v, "Unique Fields", StringComparison.OrdinalIgnoreCase) => ("AND af.IsUnique = 1", null),
            var v when string.Equals(v, "Auditable Fields", StringComparison.OrdinalIgnoreCase) => ("AND af.IsAuditable = 1", null),
            _ => (string.Empty, null), // "All Fields" and anything unrecognized
        };
    }

    public async Task<bool> NameExistsInTableAsync(long tableId, string name, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(NameExistsSql, new { tableId, name }, cancellationToken: ct));
    }

    public async Task<bool> LabelExistsInTableAsync(long tableId, string label, long? excludeFieldId = null, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(LabelExistsSql, new { tableId, label, excludeFieldId }, cancellationToken: ct));
    }

    public async Task<int> GetNextFidAsync(long tableId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var next = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(GetNextFidSql, new { tableId }, cancellationToken: ct));
        // During an import, numbers up to the highest source field id of the table are kept for the source fields.
        var floor = PowerBase.Application.Import.Jobs.ImportRuntime.Fids?.FloorOf(tableId) ?? 0;
        return Math.Max(next, floor + 1);
    }

    public async Task<int> GetNextFidAsync(long tableId, IDbTransaction transaction, CancellationToken ct = default)
    {
        var next = await transaction.Connection!.ExecuteScalarAsync<int>(
            new CommandDefinition(GetNextFidSql, new { tableId }, transaction, cancellationToken: ct));
        var floor = PowerBase.Application.Import.Jobs.ImportRuntime.Fids?.FloorOf(tableId) ?? 0;
        return Math.Max(next, floor + 1);
    }

    public async Task<AppField?> GetByFidInTableAsync(long tableId, int fid, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<AppField>(
            new CommandDefinition(GetByFidInTableSql, new { tableId, fid }, cancellationToken: ct));
    }

    public async Task<(long Id, Guid PublicId)> CreateAsync(AppField field, CancellationToken ct = default)
    {
        FieldsChanging(TableScope(field.AppTableId));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var row = await connection.QuerySingleAsync(
            new CommandDefinition(InsertSql, InsertParameters(field), cancellationToken: ct));
        // No index column is added here: fields are stored in the shared index's fixed slot columns (or, for a table with its own
        // index, in columns created on first write). The f_{fid} column this used to add to the shared index was never written or read,
        // and one per field ever created ran the index toward the service's column limit.
        return ((long)row.Id, (Guid)row.PublicId);
    }

    public async Task<(long Id, Guid PublicId)> CreateAsync(AppField field, IDbTransaction transaction, CancellationToken ct = default)
    {
        FieldsChanging(TableScope(field.AppTableId), inTransaction: true);
        var row = await transaction.Connection!.QuerySingleAsync(
            new CommandDefinition(InsertSql, InsertParameters(field), transaction, cancellationToken: ct));
        return ((long)row.Id, (Guid)row.PublicId);
    }

    private object InsertParameters(AppField field) => new
            {
                tableId = field.AppTableId,
                fieldTypeId = field.FieldTypeId,
                name = field.Name,
                label = field.Label,
                description = field.Description,
                helpText = field.HelpText,
                isRequired = field.IsRequired,
                defaultValue = field.DefaultValue,
                isSystem = field.IsSystem,
                physicalColumnName = field.PhysicalColumnName,
                isSearchable = field.IsSearchable,
                isSortable = field.IsSortable,
                isFilterable = field.IsFilterable,
                isReportable = field.IsReportable,
                isAuditable = field.IsAuditable,
                isEncrypted = field.IsEncrypted,
                isAutoFill = field.IsAutoFill,
                isHidden = field.IsHidden,
                fid = field.Fid,
                settings = field.Settings,
                displayOrder = field.DisplayOrder,
                createdBy = QueryContext.UserId,
            };

    public async Task UpdatePhysicalColumnNameAsync(long id, string physicalColumnName, CancellationToken ct = default)
    {
        FieldsChanging(await ScopeOfFieldAsync(id, null, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(UpdatePhysicalColumnNameSql, new { id, physicalColumnName }, cancellationToken: ct));
    }

    public async Task SetSnapshotConfigAsync(long id, int? sourceFid, bool editable, CancellationToken ct = default, IDbTransaction? transaction = null)
    {
        FieldsChanging(await ScopeOfFieldAsync(id, transaction, ct), transaction is not null);
        var command = new CommandDefinition(SetSnapshotConfigSql, new { id, sourceFid, editable }, transaction, cancellationToken: ct);
        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(command);
            return;
        }
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(command);
    }

    public async Task<IReadOnlyList<PowerBase.Application.Fields.Queries.SharedValues.SharedFieldDto>> ListSharedValuesFieldsAsync(IReadOnlyCollection<long> appIds, CancellationToken ct = default)
    {
        if (appIds.Count == 0) return Array.Empty<PowerBase.Application.Fields.Queries.SharedValues.SharedFieldDto>();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<PowerBase.Application.Fields.Queries.SharedValues.SharedFieldDto>(
            new CommandDefinition(ListSharedValuesFieldsSql, new { appIds }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task SetSharedValuesAsync(long id, bool isSharedValues, CancellationToken ct = default, IDbTransaction? transaction = null)
    {
        FieldsChanging(inTransaction: transaction is not null);   // not scoped: shared values are read across tables
        var command = new CommandDefinition(SetSharedValuesSql, new { id, isSharedValues }, transaction, cancellationToken: ct);
        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(command);
            return;
        }
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(command);
    }

    public async Task SetHelpTextAsync(long id, string? helpText, CancellationToken ct = default, IDbTransaction? transaction = null)
    {
        FieldsChanging(await ScopeOfFieldAsync(id, transaction, ct), transaction is not null);
        var command = new CommandDefinition(SetHelpTextSql, new { id, helpText }, transaction, cancellationToken: ct);
        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(command);
            return;
        }
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(command);
    }

    public async Task UpdateSettingsAsync(long id, string? settings, CancellationToken ct = default)
    {
        FieldsChanging(await ScopeOfFieldAsync(id, null, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(UpdateSettingsSql, new { id, settings, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
        await InvalidateMaterializedAsync([id], null, ct);
    }

    public async Task SetSearchableReportableAsync(long id, bool isSearchable, bool isReportable, CancellationToken ct = default)
    {
        FieldsChanging(await ScopeOfFieldAsync(id, null, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(SetSearchableReportableSql, new { id, isSearchable, isReportable, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
    }

    public async Task UpdateFieldTypeAsync(long id, long fieldTypeId, string? settings, bool isRequired, CancellationToken ct = default)
    {
        FieldsChanging(await ScopeOfFieldAsync(id, null, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(UpdateFieldTypeSql,
                new { id, fieldTypeId, settings, isRequired, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
        await InvalidateMaterializedAsync([id], null, ct);
    }

    public async Task RevertToNumberFieldAsync(long fieldId, CancellationToken ct = default)
    {
        FieldsChanging(await ScopeOfFieldAsync(fieldId, null, ct));
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        
        // core.FieldType (tenant DB — see database/migrations/tenant/002_core_fieldtype.sql) has no
        // IsActive column — it's a static reference table, unlike the control-DB copy of the same
        // table name. That extra predicate made this throw "Invalid column name 'IsActive'" any time
        // a relationship whose reference field pre-existed got force-deleted (e.g. deleting its table).
        var numberTypeId = await connection.QuerySingleAsync<long>(
            new CommandDefinition(
                "SELECT Id FROM core.FieldType WHERE Code = 'Number'",
                cancellationToken: ct));

        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE meta.AppField
                SET FieldTypeId = @numberTypeId,
                    Settings    = NULL,
                    ModifiedOn  = SYSUTCDATETIME(),
                    ModifiedBy  = @modifiedBy
                WHERE Id = @fieldId
                """,
                new { fieldId, numberTypeId, modifiedBy = QueryContext.UserId },
                cancellationToken: ct));
        await InvalidateMaterializedAsync([fieldId], null, ct);
    }


    public async Task<AppField?> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        // A field that does not exist is not cached (null is never stored).
        var cached = await _cache.GetOrAddAsync<AppField?>(QueryContext.TenantId, FieldsCacheGroup, $"pub:{publicId}", async () =>
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            return await connection.QuerySingleOrDefaultAsync<AppField>(
                new CommandDefinition(GetByPublicIdSql, new { publicId }, cancellationToken: ct));
        });
        return cached?.Clone();
    }

    public async Task<int> UpdateAsync(Guid publicId, long tableId, string? label, string? description,
        bool isRequired, string? defaultValue, bool isSearchable, bool isSortable,
        bool isFilterable, bool isReportable, bool isAuditable, bool isUnique, bool isEncrypted, bool isAutoFill, string? settings,
        CancellationToken ct = default, IDbTransaction? transaction = null)
    {
        FieldsChanging(TableScope(tableId), transaction is not null);
        var parameters = new
        {
            publicId, tableId, label, description,
            isRequired, defaultValue, isSearchable, isSortable,
            isFilterable, isReportable, isAuditable, isUnique, isEncrypted, isAutoFill, settings,
            modifiedBy = QueryContext.UserId,
        };

        // Stored columns care only about what the field IS: a label or flag edit must not throw away a built column.
        (long Id, string? Settings, bool IsEncrypted, bool IsUnique)? before = null;
        if (_materialized is not null)
        {
            const string beforeSql = "SELECT Id, Settings, IsEncrypted, IsUnique FROM meta.AppField WHERE PublicId = @publicId AND AppTableId = @tableId AND IsDeleted = 0";
            if (transaction is not null)
                before = await transaction.Connection!.QuerySingleOrDefaultAsync<(long, string?, bool, bool)?>(
                    new CommandDefinition(beforeSql, new { publicId, tableId }, transaction, cancellationToken: ct));
            else
            {
                await using var beforeConnection = await ConnectionFactory.CreateAsync(ct);
                before = await beforeConnection.QuerySingleOrDefaultAsync<(long, string?, bool, bool)?>(
                    new CommandDefinition(beforeSql, new { publicId, tableId }, cancellationToken: ct));
            }
        }

        // No index column is added on update either (see CreateAsync): the field's slot is allocated by the search sync that follows.
        int affected;
        if (transaction is not null)
            affected = await transaction.Connection!.ExecuteAsync(new CommandDefinition(UpdateFieldSql, parameters, transaction, cancellationToken: ct));
        else
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            affected = await connection.ExecuteAsync(new CommandDefinition(UpdateFieldSql, parameters, cancellationToken: ct));
        }

        if (affected > 0 && before is { } b && (!SameSettings(b.Settings, settings) || b.IsEncrypted != isEncrypted || b.IsUnique != isUnique))
            await InvalidateMaterializedAsync([b.Id], transaction, ct);
        return affected;
    }

    /// <summary>Same settings JSON, ignoring key order and white space: a field saved again with nothing changed keeps its stored
    /// column and everything that reads it.</summary>
    internal static bool SameSettings(string? before, string? after)
    {
        if (string.Equals(before, after, StringComparison.Ordinal)) return true;
        if (string.IsNullOrWhiteSpace(before) || string.IsNullOrWhiteSpace(after)) return false;
        try
        {
            return System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(before), System.Text.Json.Nodes.JsonNode.Parse(after));
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    public async Task<int> DeleteAsync(Guid publicId, long tableId, CancellationToken ct = default, IDbTransaction? transaction = null)
    {
        FieldsChanging(TableScope(tableId), transaction is not null);
        var parameters = new { publicId, tableId, deletedBy = QueryContext.UserId };
        var ids = await FieldIdsAsync([publicId], tableId, transaction, ct);
        int affected;
        if (transaction is not null)
        {
            affected = await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(SoftDeleteFieldSql, parameters, transaction, cancellationToken: ct));
        }
        else
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            affected = await connection.ExecuteAsync(
                new CommandDefinition(SoftDeleteFieldSql, parameters, cancellationToken: ct));
        }
        if (affected > 0) await InvalidateMaterializedAsync(ids, transaction, ct);
        return affected;
    }

    public async Task<int> BulkDeleteAsync(IEnumerable<Guid> publicIds, long tableId, CancellationToken ct = default, IDbTransaction? transaction = null)
    {
        if (!publicIds.Any()) return 0;
        FieldsChanging(TableScope(tableId), transaction is not null);
        var parameters = new { publicIds, tableId, deletedBy = QueryContext.UserId };
        var ids = await FieldIdsAsync(publicIds, tableId, transaction, ct);
        int affected;
        if (transaction is not null)
        {
            affected = await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(SoftBulkDeleteFieldsSql, parameters, transaction, cancellationToken: ct));
        }
        else
        {
            await using var connection = await ConnectionFactory.CreateAsync(ct);
            affected = await connection.ExecuteAsync(
                new CommandDefinition(SoftBulkDeleteFieldsSql, parameters, cancellationToken: ct));
        }
        if (affected > 0) await InvalidateMaterializedAsync(ids, transaction, ct);
        return affected;
    }

    public async Task<FieldUsageDto> GetFieldUsageAsync(long tableId, long fieldId, int fid, long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);

        const string formsSql = """
            SELECT f.PublicId AS Id, f.Name, CAST(1 AS BIT) AS IsExplicitlyPlaced
            FROM   meta.Form f
            JOIN   meta.FormSection fs   ON fs.FormId = f.Id
            JOIN   meta.FormElement  fe  ON fe.FormSectionId = fs.Id
            WHERE  f.AppTableId = @tableId
              AND  fe.AppFieldId = @fieldId
              AND  f.IsDeleted  = 0
            GROUP BY f.PublicId, f.Name
            
            UNION
            
            SELECT f.PublicId, f.Name, CAST(0 AS BIT) AS IsExplicitlyPlaced
            FROM   meta.Form f
            WHERE  f.AppTableId = @tableId
              AND  f.IsDeleted  = 0
              AND  f.PublicId NOT IN (
                  SELECT f2.PublicId
                  FROM   meta.Form f2
                  JOIN   meta.FormSection fs ON fs.FormId = f2.Id
                  JOIN   meta.FormElement  fe ON fe.FormSectionId = fs.Id
                  WHERE  f2.AppTableId = @tableId AND fe.AppFieldId = @fieldId AND f2.IsDeleted = 0
              )
            """;

        const string reportsSql = """
            SELECT r.PublicId AS Id, r.Name,
                CAST(CASE WHEN cols.value IS NOT NULL THEN 1 ELSE 0 END AS BIT) AS IsColumn,
                CAST(CASE WHEN filters.fieldId IS NOT NULL 
                    OR r.Definition LIKE '%"FieldId":' + @fid + '[,}]%' 
                    OR r.Definition LIKE '%"FieldId": ' + @fid + '[,}]%' 
                    OR r.Definition LIKE '%"FieldId":' + @fid + CHAR(13) + '%' 
                    OR r.Definition LIKE '%"FieldId": ' + @fid + CHAR(13) + '%' THEN 1 ELSE 0 END AS BIT) AS IsFilter,
                CAST(CASE WHEN JSON_VALUE(r.Definition, '$.SortFieldId') = @fid OR sortFields.fieldId IS NOT NULL THEN 1 ELSE 0 END AS BIT) AS IsSort,
                CAST(CASE WHEN JSON_VALUE(r.Definition, '$.GroupByFieldId') = @fid THEN 1 ELSE 0 END AS BIT) AS IsGroupBy
            FROM meta.Report r
            OUTER APPLY OPENJSON(r.Definition, '$.Columns')
                WITH (value INT '$') AS cols
            OUTER APPLY OPENJSON(r.Definition, '$.Filters')
                WITH (fieldId INT '$.FieldId') AS filters
            OUTER APPLY OPENJSON(r.Definition, '$.SortFields')
                WITH (fieldId INT '$.FieldId') AS sortFields
            WHERE r.AppTableId = @tableId
              AND r.IsDeleted  = 0
              AND (
                  cols.value = @fid
                  OR filters.fieldId = @fid
                  OR JSON_VALUE(r.Definition, '$.SortFieldId') = @fid
                  OR sortFields.fieldId = @fid
                  OR JSON_VALUE(r.Definition, '$.GroupByFieldId') = @fid
                  OR r.Definition LIKE '%"FieldId":' + @fid + '[,}]%'
                  OR r.Definition LIKE '%"FieldId": ' + @fid + '[,}]%'
                  OR r.Definition LIKE '%"FieldId":' + @fid + CHAR(13) + '%'
                  OR r.Definition LIKE '%"FieldId": ' + @fid + CHAR(13) + '%'
              )
            """;

        const string rolesSql = """
            SELECT ar.PublicId AS RoleId, ar.Name AS RoleName,
                ISNULL(fp.Access, 'Default') AS EffectiveAccess,
                CAST(CASE WHEN fp.Id IS NOT NULL THEN 1 ELSE 0 END AS BIT) AS IsCustom
            FROM meta.AppRole ar
            LEFT JOIN meta.AppRoleFieldPermission fp
                ON fp.AppRoleId = ar.Id AND fp.AppFieldId = @fieldId
            WHERE ar.AppId = @appId
              AND ar.IsDeleted = 0
            """;

        using var multi = await connection.QueryMultipleAsync(
            new CommandDefinition(
                formsSql + ";" + reportsSql + ";" + rolesSql, 
                new { tableId, fieldId, fid = fid.ToString(), appId }, 
                cancellationToken: ct)
        );

        var formsRaw = await multi.ReadAsync<FieldUsageFormItem>();
        
        var reportsRaw = await multi.ReadAsync();
        var reportItems = new List<FieldUsageReportItem>();
        foreach (var r in reportsRaw)
        {
            var reasons = new List<string>();
            if ((bool)r.IsColumn) reasons.Add("column");
            if ((bool)r.IsFilter) reasons.Add("filter");
            if ((bool)r.IsSort) reasons.Add("sort");
            if ((bool)r.IsGroupBy) reasons.Add("group-by");
            
            reportItems.Add(new FieldUsageReportItem((Guid)r.Id, (string)r.Name, reasons));
        }
        
        var rolesRaw = await multi.ReadAsync<FieldUsageRoleItem>();

        return new FieldUsageDto
        {
            Forms = formsRaw.ToList(),
            Reports = reportItems,
            Roles = rolesRaw.ToList()
        };
    }

    public async Task<IReadOnlyList<FieldUsageRoleItem>> GetRoleUsageAsync(long fieldId, long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);

        // Every role of the app, with the field's custom permission when one was set (IsCustom) and
        // "Default" otherwise. (Forms, reports and formulas are answered by meta.FieldReference.)
        const string rolesSql = """
            SELECT ar.PublicId AS RoleId, ar.Name AS RoleName,
                ISNULL(fp.Access, 'Default') AS EffectiveAccess,
                CAST(CASE WHEN fp.Id IS NOT NULL THEN 1 ELSE 0 END AS BIT) AS IsCustom
            FROM meta.AppRole ar
            LEFT JOIN meta.AppRoleFieldPermission fp
                ON fp.AppRoleId = ar.Id AND fp.AppFieldId = @fieldId
            WHERE ar.AppId = @appId
              AND ar.IsDeleted = 0
            """;

        var roles = await connection.QueryAsync<FieldUsageRoleItem>(
            new CommandDefinition(rolesSql, new { fieldId, appId }, cancellationToken: ct));
        return roles.ToList();
    }
}
