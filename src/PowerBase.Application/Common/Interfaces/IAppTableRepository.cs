using PowerBase.Application.Common.Models;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Common.Interfaces;

public interface IAppTableRepository
{
    Task<AppTable> GetByIdAsync(long id, CancellationToken ct = default);
    /// <summary>PublicId of the (not deleted, in a not deleted app) table whose meta.AppTable.QBTableID equals the given Quickbase table id; newest wins. Null when none.</summary>
    Task<Guid?> FindPublicIdByQbTableIdAsync(string qbTableId, CancellationToken ct = default);
    /// <summary>The stored Quickbase ids of the given apps and their (not deleted) tables: one row per table (TableId null for an app
    /// with no table). Used by the pipeline-only import to find the app / table a Quickbase id of the file was imported as.</summary>
    Task<IReadOnlyList<(long AppId, string? QbAppId, long? TableId, string? QbTableId)>> ListQuickbaseIdsAsync(IReadOnlyCollection<long> appIds, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<(long, string?, long?, string?)>>([]);
    /// <summary>From the metadata cache (like <see cref="GetByIdAsync"/>): RecordCount may lag behind; use
    /// <see cref="GetRecordCountAsync"/> where the count is shown.</summary>
    Task<AppTable> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    /// <summary>The table's current record counter, read from the database (never cached).</summary>
    Task<int> GetRecordCountAsync(long id, CancellationToken ct = default);
    Task<long> GetAppIdByPublicIdAsync(Guid tablePublicId, CancellationToken ct = default);
    Task<IReadOnlyList<AppTable>> ListByAppAsync(long appId, CancellationToken ct = default);
    /// <summary>Slim, paged, searchable, sortable listing for the tables list UI — excludes Fields.
    /// When <paramref name="isShowInBar"/> is supplied, only tables matching it are returned (sidebar use case);
    /// when null, all tables are returned (full listing use case).</summary>
    Task<IReadOnlyList<AppTableListItemDto>> ListByAppPagedAsync(long appId, int page, int pageSize, string? search, string sortBy, bool sortDesc, bool? isShowInBar = null, CancellationToken ct = default);
    Task<int> CountByAppAsync(long appId, string? search, bool? isShowInBar = null, CancellationToken ct = default);
    /// <summary>Every table of the app as the "manage tables" listing shows it, without record and field counts. From the metadata cache
    /// (Tables group, dropped by every table write): shared between requests, so never change the rows.</summary>
    Task<IReadOnlyList<AppTableListRow>> ListRowsByAppAsync(long appId, CancellationToken ct = default);
    /// <summary>Record counter of every table of the app (table Id → count), in one small query. The counters move on every record write
    /// and drop nothing, so this is NOT held by the metadata cache: one instance reuses what it read for at most 5 seconds.</summary>
    Task<IReadOnlyDictionary<long, int>> GetRecordCountsByAppAsync(long appId, CancellationToken ct = default);
    /// <summary>Slim, unpaginated listing for nav surfaces (sidebar, top nav, table switcher) — every
    /// table in the app, no search/sort/paging. Callers filter (isShowInBar) and search client-side.</summary>
    Task<IReadOnlyList<AppTableNavItemDto>> ListNavByAppAsync(long appId, CancellationToken ct = default);
    /// <summary>Just PublicId/Alias for every (non-deleted) table in the app — backs
    /// <see cref="PowerBase.Application.Formulas.AppTableAliasSchema"/>'s <c>[_DBID_*]</c>
    /// resolution. Deliberately doesn't reuse <see cref="ListByAppAsync"/>, which joins in every
    /// field of every table in the app — this needs none of that, and that join gets expensive on
    /// large tables (1000+ fields) for a query that only ever reads two columns off the parent
    /// table row.</summary>
    Task<IReadOnlyList<AppTableAliasDto>> ListAliasesByAppAsync(long appId, CancellationToken ct = default);
    Task<bool> NameExistsInAppAsync(long appId, string name, CancellationToken ct = default);
    /// <summary>Whether an existing (non-deleted) table in the app already has this Alias — used
    /// by table creation to dedupe generated <c>_DBID_*</c> aliases.</summary>
    Task<bool> AliasExistsInAppAsync(long appId, string alias, CancellationToken ct = default);
    Task<(long Id, Guid PublicId)> CreateAsync(AppTable table, CancellationToken ct = default);
    Task UpdatePhysicalNameAsync(long id, string physicalTableName, CancellationToken ct = default);
    Task<int> UpdateAsync(Guid publicId, string name, string? singularLabel, string? pluralLabel, string? description, string? icon, long? defaultRecordPickerField1Id = null, long? defaultRecordPickerField2Id = null, long? defaultRecordPickerField3Id = null, bool? isShowInBar = null, CancellationToken ct = default);
    /// <summary>Sets IsShowInBar on every given table (scoped to <paramref name="appId"/>) in one
    /// statement and returns the (PublicId, Name) of the tables whose value actually changed - tables
    /// already at the requested value, outside the app, or deleted are left out. Touches no other column.</summary>
    Task<IReadOnlyList<(Guid PublicId, string Name)>> SetShowInBarAsync(long appId, IReadOnlyList<Guid> publicIds, bool isShowInBar, CancellationToken ct = default);
    Task UpdateDefaultReportSettingsAsync(Guid publicId, string defaultReportSettings, CancellationToken ct = default);
    /// <summary>Sets (or clears, when null) the table's Custom Data Rule formula and its
    /// "Turn custom data rules on?" enabled flag together. Kept separate from
    /// <see cref="UpdateAsync"/> deliberately — unlike Name/Description/etc. there is no "leave
    /// unchanged" ambiguity to preserve here, and the Alias this rule can reference is intentionally
    /// not settable through any update path.</summary>
    Task UpdateCustomDataRuleAsync(Guid publicId, string? customDataRule, bool isEnabled, CancellationToken ct = default);
    /// <summary>Sets the "Auto save when redirected away from the page" flag.</summary>
    Task SetAutoSaveOnLeaveAsync(Guid publicId, bool isEnabled, CancellationToken ct = default);
    /// <summary>Sets the table's key field (null = reset to Record ID#, the default).</summary>
    Task SetKeyFieldAsync(long tableId, long? keyFieldId, CancellationToken ct = default);
    /// <summary>Sets the field that titles a record in this table (null clears it). Read by relationship pickers, global search and pipeline history.</summary>
    Task SetDisplayFieldAsync(long tableId, long? displayFieldId, CancellationToken ct = default);
    /// <summary>Targeted update of just the three Identifying Records fields — used by table/field
    /// creation to auto-advance the picker slots without touching Name/Description/etc.</summary>
    Task SetDefaultRecordPickerFieldsAsync(long tableId, long? field1Id, long? field2Id, long? field3Id, CancellationToken ct = default);
    Task DeleteAsync(Guid publicId, CancellationToken ct = default);
    Task IncrementRecordCountAsync(long id, CancellationToken ct = default);
    /// <summary>Adds <paramref name="count"/> to the table's record count in one statement; inside <paramref name="transaction"/> when given.</summary>
    Task IncrementRecordCountByAsync(long id, int count, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);
    Task DecrementRecordCountAsync(long id, CancellationToken ct = default);
    Task DecrementRecordCountByAsync(long id, int count, CancellationToken ct = default);
    /// <summary>Every live table (in a live app) whose stored Quickbase table id is <paramref name="qbTableId"/> — usually one,
    /// more when the same Quickbase app was imported more than once.</summary>
    Task<IReadOnlyList<QbSourceTableMatch>> ListByQbTableIdAsync(string qbTableId, CancellationToken ct = default);
    /// <summary>Bytes the table's data rows use (data.t_X: used pages of its heap / clustered index); 0 when the table has no rows yet.</summary>
    Task<long> GetDataSizeBytesAsync(long appTableId, CancellationToken ct = default);
}

/// <summary>A PowerBase table found by its Quickbase table id, with the app it belongs to.</summary>
public sealed record QbSourceTableMatch(long TableId, Guid TablePublicId, string TableName, long AppId, Guid AppPublicId, string AppName);
