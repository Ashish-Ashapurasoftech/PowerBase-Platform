using System.Data;
using PowerBase.Application.Common.Models;
using PowerBase.Domain.Entities;
using PowerBase.Application.Fields.Queries.GetFieldUsage;

namespace PowerBase.Application.Common.Interfaces;

public interface IAppFieldRepository
{
    Task<AppField> GetByIdInTableAsync(long fieldId, long tableId, CancellationToken ct = default);
    Task<IReadOnlyList<AppField>> ListByTableAsync(long tableId, CancellationToken ct = default);
    /// <summary>Every live field of every live table of the app, in one query (not cached; callers get their own objects).</summary>
    Task<IReadOnlyList<AppField>> ListByAppAsync(long appId, CancellationToken ct = default);

    /// <summary>How many live, non-hidden fields each live table of the app has (table Id → count; a table without any has no entry).
    /// From the metadata cache (Fields group, dropped by every field write): the dictionary is shared, never change it.</summary>
    Task<IReadOnlyDictionary<long, int>> CountVisibleByTableAsync(long appId, CancellationToken ct = default);

    /// <summary>
    /// Gives every search-eligible field of the table that has no Azure AI Search slot one (see
    /// <see cref="PowerBase.Application.Search.SearchSlotResolver.AllocateMissingSlots"/>) and stores it. Safe to call
    /// repeatedly and from several instances at once. Returns how many fields got a slot; 0 when the slot column does
    /// not exist yet (migration not applied).
    /// </summary>
    Task<int> EnsureSearchSlotsAsync(long tableId, CancellationToken ct = default);

    /// <summary>
    /// Marks the table as wide: its eligible fields get "f_{fid}" slots (and "f_{fid}_e" for ranges), which is what makes the application read and write
    /// the table's own index. Call it only after the table's documents have been copied there.
    /// </summary>
    Task MarkTableWideAsync(long tableId, CancellationToken ct = default);

    /// <summary>
    /// Frees the index column(s) a DELETED field still holds, once its values have been emptied from every document, so another field
    /// can use them (a deleted field keeps them reserved until then, because old documents still carry its values). Only a deleted field
    /// that still holds exactly <paramref name="slot"/> is changed; a live field never is. Returns how many fields were changed.
    /// </summary>
    Task<int> ReleaseDeletedFieldSlotAsync(long tableId, long fid, string slot, CancellationToken ct = default);

    /// <summary>The deleted fields of a table that still hold a column of the shared index (Fid, SearchSlot and SearchSlotEnd filled):
    /// their values may still be in old documents, so the columns stay reserved until a cleanup empties and frees them.</summary>
    Task<IReadOnlyList<AppField>> ListDeletedSlotHoldersAsync(long tableId, CancellationToken ct = default);
    /// <summary>Slim, paged, searchable (by Label), sortable, filterable listing for the fields grid.
    /// <paramref name="filter"/> accepts either a dropdown value (e.g. "System Fields", "Required Fields")
    /// or a category name (Text/Numeric/Date/Other/User/Formula/Relationship/Action); null/"All Fields"
    /// returns everything.</summary>
    Task<IReadOnlyList<AppFieldListItemDto>> ListByTablePagedAsync(
        long tableId, int page, int pageSize, string? search, string sortBy, bool sortDesc, string? filter, CancellationToken ct = default);
    Task<int> CountByTableAsync(long tableId, string? search, string? filter, CancellationToken ct = default);
    /// <summary>Same shape/filtering as <see cref="ListByTablePagedAsync"/> (search/sort/filter) but
    /// genuinely unpaginated — every matching field in one call, no page/pageSize/OFFSET at all.
    /// Backs the Fields settings grid (which no longer paginates) and Field Detail's Prev/Next.</summary>
    Task<IReadOnlyList<AppFieldListItemDto>> ListByTableFilteredAsync(
        long tableId, string? search, string sortBy, bool sortDesc, string? filter, CancellationToken ct = default);
    /// <summary>Internal collision check used only by IFieldNameResolver when generating a new Name. Not a user-facing duplicate check.</summary>
    Task<bool> NameExistsInTableAsync(long tableId, string name, CancellationToken ct = default);
    /// <summary>User-facing duplicate check — Label is the value users edit and must be unique per table.</summary>
    Task<bool> LabelExistsInTableAsync(long tableId, string label, long? excludeFieldId = null, CancellationToken ct = default);
    Task<AppField?> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<(long Id, Guid PublicId)> CreateAsync(AppField field, CancellationToken ct = default);
    /// <summary>The insert inside a transaction the caller owns (the atomic field create of <see cref="ISchemaEngineService.CreateFieldWithColumnAsync"/>).
    /// The cached field lists are dropped as for a write in a transaction.</summary>
    Task<(long Id, Guid PublicId)> CreateAsync(AppField field, IDbTransaction transaction, CancellationToken ct = default);
    Task UpdatePhysicalColumnNameAsync(long id, string physicalColumnName, CancellationToken ct = default);
    /// <summary>Lightweight settings-only update (used when wiring relationship metadata after field creation).</summary>
    Task UpdateSettingsAsync(long id, string? settings, CancellationToken ct = default);

    /// <summary>Lightweight update of the "searchable" and "allowed in reports" switches only. For a field that was just created (empty, no search index yet) — it skips the index sync, version and audit work of a full field update.</summary>
    Task SetSearchableReportableAsync(long id, bool isSearchable, bool isReportable, CancellationToken ct = default);

    /// <summary>Sets (or clears, when <paramref name="sourceFid"/> is null) the field's Snapshot configuration.</summary>
    Task SetSnapshotConfigAsync(long id, int? sourceFid, bool editable, CancellationToken ct = default, IDbTransaction? transaction = null);

    /// <summary>Every non-deleted Shared-values field in the given apps, with its app and table names.</summary>
    Task<IReadOnlyList<PowerBase.Application.Fields.Queries.SharedValues.SharedFieldDto>> ListSharedValuesFieldsAsync(IReadOnlyCollection<long> appIds, CancellationToken ct = default);

    /// <summary>Sets whether the field's values may be used as another field's choices ("Shared values").</summary>
    Task SetSharedValuesAsync(long id, bool isSharedValues, CancellationToken ct = default, IDbTransaction? transaction = null);
    /// <summary>Sets the field's help text (null clears it).</summary>
    Task SetHelpTextAsync(long id, string? helpText, CancellationToken ct = default, IDbTransaction? transaction = null);

    /// <summary>Changes a field's type (and settings/required) in place, keeping its Fid and physical column.
    /// Used when converting an existing physical field into a relationship Reference field.</summary>
    Task UpdateFieldTypeAsync(long id, long fieldTypeId, string? settings, bool isRequired, CancellationToken ct = default);

    /// <summary>
    /// Reverts a Reference field that was converted from an existing Number field back to
    /// plain Number type (clears relationship-specific settings, restores original type code).
    /// </summary>
    Task RevertToNumberFieldAsync(long fieldId, CancellationToken ct = default);

    Task<int> GetNextFidAsync(long tableId, CancellationToken ct = default);
    /// <summary>The next Fid read inside the caller's transaction, which holds the table's DDL lock, so two creates on one table cannot get the same number.</summary>
    Task<int> GetNextFidAsync(long tableId, IDbTransaction transaction, CancellationToken ct = default);
    Task<AppField?> GetByFidInTableAsync(long tableId, int fid, CancellationToken ct = default);
    /// <summary>Updates a field's editable properties. Name is intentionally not a parameter — it is
    /// generated once at creation and immutable thereafter (stable third-party API identifier).</summary>
    Task<int> UpdateAsync(Guid publicId, long tableId, string? label, string? description,
        bool isRequired, string? defaultValue, bool isSearchable, bool isSortable,
        bool isFilterable, bool isReportable, bool isAuditable, bool isUnique, bool isEncrypted, bool isAutoFill, string? settings,
        CancellationToken ct = default, IDbTransaction? transaction = null);
    Task<int> DeleteAsync(Guid publicId, long tableId, CancellationToken ct = default, IDbTransaction? transaction = null);
    Task<int> BulkDeleteAsync(IEnumerable<Guid> publicIds, long tableId, CancellationToken ct = default, IDbTransaction? transaction = null);
    Task<FieldUsageDto> GetFieldUsageAsync(long tableId, long fieldId, int fid, long appId, CancellationToken ct = default);
    /// <summary>The field's per-role permission rows (Default when no custom permission was set). Where the field is used
    /// by forms, reports and formulas lives in meta.FieldReference — see IFieldReferenceRepository.</summary>
    Task<IReadOnlyList<FieldUsageRoleItem>> GetRoleUsageAsync(long fieldId, long appId, CancellationToken ct = default);
}
