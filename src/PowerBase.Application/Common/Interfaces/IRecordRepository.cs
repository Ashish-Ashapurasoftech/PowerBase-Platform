using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Common.Interfaces;

public interface IRecordRepository
{
    /// <summary>True if a non-deleted record with the given row Id exists (used to validate Reference values).</summary>
    Task<bool> ExistsAsync(AppTable table, long recordId, CancellationToken ct = default);

    /// <summary>
    /// Returns true if the non-deleted record identified by <paramref name="publicId"/> exists AND passes
    /// all role-level record-level permission constraints (<paramref name="viewFilter"/> AND/OR
    /// <paramref name="restrictToCreatedBy"/>). Used by <c>GetRecordQueryHandler</c> to enforce
    /// ViewFilter on direct record-ID access so a restricted record cannot be fetched by knowing its URL.
    /// </summary>
    Task<bool> ExistsWithViewFilterAsync(
        AppTable table,
        IReadOnlyList<AppField> fields,
        Guid publicId,
        FilterGroup? viewFilter,
        long? restrictToCreatedBy = null,
        CancellationToken ct = default);

    /// <summary>Resolve record PublicIds to their internal row Ids (used by parent-delete restrict).</summary>
    Task<IReadOnlyList<long>> GetIdsByPublicIdsAsync(AppTable table, IReadOnlyCollection<Guid> publicIds, CancellationToken ct = default);

    /// <summary>Same lookup as <see cref="GetIdsByPublicIdsAsync"/>, but keyed by PublicId so callers can
    /// tell which requested ids exist and correlate each row Id back to the record that asked for it
    /// (used by mass update to validate every record before writing anything).</summary>
    Task<IReadOnlyDictionary<Guid, long>> GetIdsByPublicIdsMapAsync(AppTable table, IReadOnlyCollection<Guid> publicIds, CancellationToken ct = default);

    /// <summary>Live records created or modified at or after <paramref name="sinceUtc"/> (the time they last changed: Date Modified,
    /// else Date Created), with Id in (<paramref name="afterId"/>, <paramref name="maxRecordId"/>], at most <paramref name="take"/>,
    /// ordered by Id — a keyset page. These are the records the search index may not have caught up with yet.</summary>
    Task<IReadOnlyList<(long Id, DateTime ChangedOn)>> ListRecordsChangedSinceAsync(
        AppTable table, DateTime sinceUtc, long afterId, long maxRecordId, int take, CancellationToken ct = default);

    /// <summary>Which of <paramref name="recordIds"/> are live records created or modified at or after <paramref name="sinceUtc"/>.</summary>
    Task<IReadOnlySet<long>> GetRecordIdsChangedSinceAsync(
        AppTable table, IReadOnlyCollection<long> recordIds, DateTime sinceUtc, CancellationToken ct = default);

    /// <summary>Count non-deleted child records whose reference column (f_{referenceFid}) points at the parent row.</summary>
    Task<int> CountReferencingAsync(AppTable childTable, int referenceFid, long parentRecordId, CancellationToken ct = default);

    /// <summary>Search parent records for a Reference picker, returning (row Id, display label) pairs.
    /// <paramref name="primaryLabelField"/> is the parent's descriptive/picker field to project as
    /// <see cref="ReferenceOption.Label"/> for the closed-input text; pass null to fall back to
    /// <paramref name="labelFields"/>[0] (the standard-key case, where they're the same field).
    /// <paramref name="extraFilter"/> (a report-based picker's filter, on physical fields only) is AND-ed with
    /// <paramref name="roleFilter"/>; <paramref name="orderBy"/> (the report's sort) replaces the default order by the first
    /// label column — sort levels on computed fields are skipped, and when none remain the default order applies.
    /// <paramref name="keyField"/> (the parent's Set Key / Display Key field, a stored field) is projected as
    /// <see cref="ReferenceOption.KeyValue"/>, never as a column.
    /// <paramref name="unsorted"/> (big parent tables): the page is the first records by record number (Id) instead of A–Z by the
    /// first label column, so the database does not have to sort the whole table to find the first rows; the search still filters,
    /// and its matches also come in record-number order. A report-based picker's own sort (<paramref name="orderBy"/>) is kept.</summary>
    Task<IReadOnlyList<ReferenceOption>> SearchForReferenceAsync(
        AppTable parentTable, IReadOnlyList<AppField> labelFields, string? search, int take,
        AppField? primaryLabelField = null, CancellationToken ct = default,
        IReadOnlyList<ReferenceFilterClause>? filters = null,
        IReadOnlyCollection<long>? onlyRowIds = null,
        FilterGroup? roleFilter = null,
        long? restrictToCreatedBy = null,
        int timeoutSeconds = 30,
        IReadOnlyList<AppField>? allParentFields = null,
        FilterGroup? extraFilter = null,
        IReadOnlyList<SortSpec>? orderBy = null,
        AppField? keyField = null,
        IReadOnlyList<AppField>? filterFields = null,
        int skip = 0,
        bool unsorted = false);

    /// <summary>Fast lookup of matching row Ids only (1 column, bounded, with timeout) for security filtering.</summary>
    Task<IReadOnlyList<long>> ListMatchingRowIdsAsync(
        AppTable table, IReadOnlyList<AppField> fields,
        FilterGroup? filterTree = null,
        long? restrictToCreatedBy = null,
        int maxRows = int.MaxValue,
        int timeoutSeconds = 30,
        CancellationToken ct = default);

    /// <summary>True when the parent row satisfies every dependent-dropdown clause (used to reject a
    /// Reference value the picker would not have offered).</summary>
    Task<bool> MatchesReferenceFilterAsync(
        AppTable parentTable, long parentRowId, IReadOnlyList<ReferenceFilterClause> filters, CancellationToken ct = default);

    /// <summary>Fetch a label value for each of the given parent row Ids (drives Lookup/Reference label resolution).</summary>
    Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>> GetRowsByIdsAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyCollection<long> ids, CancellationToken ct = default);

    /// <summary>Bulk-upsert lookups that run inside the commit transaction.</summary>
    Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>> GetBulkUpsertRowsByIdsAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyCollection<long> ids, System.Data.IDbTransaction transaction, CancellationToken ct = default);

    Task<IReadOnlyDictionary<object, IReadOnlyDictionary<string, object?>>> GetBulkUpsertRowsByColumnValuesAsync(
        AppTable table, IReadOnlyList<AppField> fields, string columnName, IReadOnlyCollection<object> values, System.Data.IDbTransaction transaction, CancellationToken ct = default);

    /// <summary>Row Id → the raw value of an arbitrary column, for the given row Ids. Used to resolve a
    /// table's Set-Key key-field value per row (Lookup/Summary/reference-picker/delete-guard), without
    /// needing SQL-building changes in the existing Id-based methods above.</summary>
    Task<IReadOnlyDictionary<long, object?>> GetColumnValuesByIdsAsync(
        AppTable table, string columnName, IReadOnlyCollection<long> ids, CancellationToken ct = default);

    /// <summary>Reverse lookup: the row Id of the non-deleted row whose given column equals each of the
    /// provided raw values (native-typed — e.g. decimal/DateTime/string — compared directly against the
    /// column with no string cast, so no format-mismatch risk). Used to translate a submitted or stored
    /// Set-Key key value back to a row Id so the existing Id-based repository methods can be reused unchanged.</summary>
    Task<IReadOnlyDictionary<object, long>> GetIdsByColumnValuesAsync(
        AppTable table, string columnName, IReadOnlyCollection<object> values, CancellationToken ct = default);

    /// <summary>Aggregate a child field grouped by the reference column, restricted to the given parent key
    /// values — always the parent row Ids, which is what a reference column stores even when the parent
    /// table has a Set Key (drives Summary projection and the parent-delete restrict check). Returns
    /// parentKeyValue → aggregate value.</summary>
    /// <param name="targetSubField">When the target field is a composite Address field, the JSON
    /// sub-key (see <see cref="PowerBase.Domain.FieldSettings.AddressSubFields"/>) to aggregate
    /// instead of the whole value. Only meaningful with Count/Exists/DistinctCount.</param>
    /// <param name="fieldLookup">The child table's fields by Fid, so <paramref name="filterTree"/>
    /// is built with each field's type — the same way a report's filter is.</param>
    /// <param name="parentScope">The parent table, so "parentField" conditions in
    /// <paramref name="filterTree"/> can compare each child with its own parent's field. Without
    /// it those conditions are no-ops.</param>
    Task<IReadOnlyDictionary<object, object?>> AggregateByReferenceAsync(
        AppTable childTable, int referenceFid, string function, int? targetFid,
        IReadOnlyCollection<object> parentKeyValues, FilterGroup? filterTree, string? targetSubField = null,
        IReadOnlyDictionary<long, AppField>? fieldLookup = null, ParentFieldScope? parentScope = null,
        CancellationToken ct = default);

    /// <summary>The target field's raw non-NULL values for every child of the given parents, in
    /// display order — grouped by parent, then by <paramref name="sortFid"/> (or record creation
    /// order when null), then Id. Feeds the Combined Text summary, which formats each value with its
    /// field's display format before joining (hence raw rows, not a SQL STRING_AGG).
    /// <paramref name="fieldLookup"/> and <paramref name="parentScope"/> are as for
    /// <see cref="AggregateByReferenceAsync"/>.</summary>
    Task<IReadOnlyList<(object ParentKey, object Value)>> ListValuesByReferenceAsync(
        AppTable childTable, int referenceFid, int targetFid, string? targetSubField,
        IReadOnlyCollection<object> parentKeyValues, FilterGroup? filterTree,
        int? sortFid, bool sortDescending, IReadOnlyDictionary<long, AppField>? fieldLookup = null,
        ParentFieldScope? parentScope = null, CancellationToken ct = default);

    /// <summary>Every child row (stored columns of <paramref name="fields"/>, plus Id), decrypted, of the given
    /// parents that matches <paramref name="filterTree"/>, ordered by Id. Feeds a summary over a
    /// Formula field, whose value has no column to aggregate in SQL and is computed per row instead, and
    /// (with no <paramref name="filterTree"/>) a summary over encrypted data, whose criteria are judged in memory.
    /// <paramref name="fieldLookup"/> and <paramref name="parentScope"/> are as for
    /// <see cref="AggregateByReferenceAsync"/>.</summary>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListRowsByReferenceAsync(
        AppTable childTable, IReadOnlyList<AppField> fields, int referenceFid,
        IReadOnlyCollection<object> parentKeyValues, FilterGroup? filterTree,
        IReadOnlyDictionary<long, AppField>? fieldLookup = null, ParentFieldScope? parentScope = null,
        CancellationToken ct = default);

    /// <summary>Every live row of the table (stored columns of <paramref name="fields"/>, plus Id and
    /// the system columns), decrypted, ordered by Id. Reads the whole table: a summary over encrypted data
    /// uses it only when its reference column is marked encrypted, so it can't pick out the page's children
    /// with <see cref="ListRowsByReferenceAsync"/>.</summary>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListAllRowsDecryptedAsync(
        AppTable table, IReadOnlyList<AppField> fields, CancellationToken ct = default);

    /// <summary>Encrypts <paramref name="plainByRowId"/> (row Id → text) the way a stored value of
    /// <paramref name="field"/> is encrypted on write — unchanged when that field's column isn't encrypted (app and
    /// field both unencrypted, or an encryption-exempt type). Used to refill a column with ciphertext in bulk.</summary>
    Task<IReadOnlyDictionary<long, string>> EncryptColumnTextsAsync(
        AppTable table, AppField field, IReadOnlyDictionary<long, string> plainByRowId, CancellationToken ct = default);

    /// <summary>The live rows of <paramref name="child"/> whose <paramref name="reference"/> is blank and whose hidden
    /// <paramref name="original"/> field kept the text that matched no parent record (see <c>ReferenceSettings.OriginalFid</c>),
    /// with that text decrypted. The blank references are found through the reference column's index, so the cost follows the
    /// number of such rows, not the size of the table.</summary>
    Task<IReadOnlyList<(long Id, string Text)>> ListUnlinkedOriginalsAsync(
        AppTable child, AppField reference, AppField original, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);

    /// <summary>Sets the reference column of each listed row (row Id → parent Record ID, or null for none), whatever it held
    /// before. Only live rows whose value actually changes are written. Used when a Reference becomes calculated by a formula,
    /// to give every existing record the parent its formula points at. Returns the number of rows changed.</summary>
    Task<int> SetReferenceColumnAsync(
        AppTable child, AppField reference, IReadOnlyDictionary<long, long?> parentIdByRowId, CancellationToken ct = default);

    /// <summary>Sets a text column of each listed row (row Id → stored text, or null to clear) exactly as given: the caller encrypts
    /// first (<see cref="EncryptColumnTextsAsync"/>). Only live rows whose value actually changes are written; Date Modified is not
    /// touched. Used to keep a calculated Reference's hidden "(original)" field in step with its formula. Returns the rows changed.</summary>
    Task<int> SetTextColumnAsync(
        AppTable table, AppField field, IReadOnlyDictionary<long, string?> storedTextByRowId, CancellationToken ct = default);

    /// <summary>Points each row of <paramref name="parentIdByRowId"/> (row Id → parent Record ID) at its parent and clears its
    /// <paramref name="original"/> text — only while its reference is still blank, so a link made in the meantime is never
    /// overwritten. Returns the rows changed (PublicId and the parent Record ID they now hold).</summary>
    Task<IReadOnlyList<(Guid PublicId, long ParentId)>> LinkUnlinkedReferencesAsync(
        AppTable child, AppField reference, AppField original, IReadOnlyDictionary<long, long> parentIdByRowId,
        System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);

    /// <param name="sqlLookupFids">Lookups (by Fid) the filter and sort read in SQL — the parent column each pulls down, through
    /// the row's reference. Only Lookups of a stored, unencrypted parent field (the caller checks); any other calculated
    /// field in <paramref name="filterTree"/> or <paramref name="sortFields"/> is skipped, as without it.</param>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListAsync(
        AppTable table, IReadOnlyList<AppField> fields, int page, int pageSize,
        FilterGroup? filterTree = null,
        IReadOnlyList<SortSpec>? sortFields = null,
        long? restrictToCreatedBy = null,
        CancellationToken ct = default,
        IReadOnlySet<long>? sqlLookupFids = null);

    /// <summary>
    /// Fetches the live records matching the provided PublicIds, decrypted, preserving the exact order of <paramref name="publicIds"/>.
    /// Used for high-scale report execution where Azure AI Search resolves the exact page of sorted IDs.
    /// </summary>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListByPublicIdsAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<Guid> publicIds, CancellationToken ct = default);

    /// <summary>Dynamic minimal SQL fetch for ONLY the fields/system columns not already hydrated from Azure AI Search.</summary>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListColumnsByPublicIdsAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<Guid> publicIds,
        bool includeRecordId = true, bool includeAuditColumns = true, CancellationToken ct = default)
        => ListByPublicIdsAsync(table, fields, publicIds, ct);

    /// <summary>The live rows matching <paramref name="filterTree"/> in ONE query — no paging and no command timeout (the
    /// request's cancellation token still aborts it), but at most <see cref="Records.InMemoryReadLimit.Rows"/> of them, in
    /// <paramref name="sortFields"/> order. Rows are decrypted. For reports that filter, sort or total computed (Formula)
    /// fields in memory. <paramref name="sqlLookupFids"/> is as for <see cref="ListAsync"/>.</summary>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListAllMatchingAsync(
        AppTable table, IReadOnlyList<AppField> fields,
        FilterGroup? filterTree = null,
        IReadOnlyList<SortSpec>? sortFields = null,
        long? restrictToCreatedBy = null,
        CancellationToken ct = default,
        IReadOnlySet<long>? sqlLookupFids = null);

    /// <summary>The next <paramref name="batchSize"/> live rows with Id greater than <paramref name="afterId"/>,
    /// ordered by Id (keyset paging), decrypted, with no command timeout. Call repeatedly with the last Id
    /// returned until a batch comes back short or empty to stream every matching record without holding them
    /// all in memory — a summary over computed (Formula) fields accumulates its groups batch by batch.</summary>
    /// <param name="sqlLookupFids">As for <see cref="ListAsync"/>: conditions on these Lookups compare the parent column in SQL.</param>
    /// <param name="upToId">When set, only rows with Id up to and including it: lets several workers each read their own id range.</param>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ListBatchAfterIdAsync(
        AppTable table, IReadOnlyList<AppField> fields, long afterId, int batchSize,
        FilterGroup? filterTree = null,
        long? restrictToCreatedBy = null,
        CancellationToken ct = default,
        IReadOnlySet<long>? sqlLookupFids = null,
        long? upToId = null);

    /// <summary>The lowest and highest Id the table's physical table holds (deleted rows included: a range, not a count), or null when
    /// the table is empty or the repository cannot tell. Two index lookups, whatever the table's size.</summary>
    Task<(long Min, long Max)?> GetIdBoundsAsync(AppTable table, CancellationToken ct = default) => Task.FromResult<(long Min, long Max)?>(null);

    /// <summary>Like <see cref="ListBatchAfterIdAsync"/> but returns only (Id, PublicId) — no field columns, no
    /// decryption — so a background delete can walk millions of matching records cheaply. The filter must be
    /// expressible in SQL (no computed or encrypted fields).</summary>
    Task<IReadOnlyList<(long Id, Guid PublicId)>> ListIdsAfterIdAsync(
        AppTable table, IReadOnlyList<AppField> fields, long afterId, int batchSize,
        FilterGroup? filterTree = null,
        long? restrictToCreatedBy = null,
        CancellationToken ct = default);

    /// <summary>Soft-deletes the given rows by internal Id in a single statement (the ids travel as one JSON
    /// parameter, so there is no 2,100-parameter limit) and reports one search-index delete per record.</summary>
    Task BulkDeleteByIdsAsync(
        AppTable table, IReadOnlyList<(long Id, Guid PublicId)> rows,
        System.Data.IDbTransaction? transaction = null, CancellationToken ct = default,
        Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null);

    /// <param name="sqlLookupFids">As for <see cref="ListAsync"/>.</param>
    /// <param name="cap">Null (the default) is the exact count. With a cap, at most <c>cap + 1</c> matching rows are read: a result
    /// above <paramref name="cap"/> means "more than the cap" (see <see cref="Records.CountCap.Apply"/>), and the query stops there
    /// however large the table is.</param>
    Task<int> CountAsync(AppTable table, IReadOnlyList<AppField> fields, FilterGroup? filterTree = null, long? restrictToCreatedBy = null, CancellationToken ct = default,
        IReadOnlySet<long>? sqlLookupFids = null, int? cap = null);

    /// <summary>
    /// Sum / non-blank count / row count of the given physical numeric (or checkbox) columns across
    /// EVERY record matching <paramref name="filterTree"/> — one SQL round trip with the same WHERE
    /// as <see cref="ListAsync"/>/<see cref="CountAsync"/>, so the numbers always agree with the
    /// grid's own filtering. Only for non-computed, non-encrypted columns (callers route formula and
    /// encrypted columns through an in-memory pass instead). Keyed by the field's Fid.
    /// </summary>
    /// <param name="sqlLookupFids">As for <see cref="ListAsync"/>.</param>
    Task<IReadOnlyDictionary<long, Records.ColumnTotal>> AggregateColumnsAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<AppField> columns,
        FilterGroup? filterTree = null, long? restrictToCreatedBy = null, CancellationToken ct = default,
        IReadOnlySet<long>? sqlLookupFids = null);

    /// <summary>Returns true if the table has at least one non-deleted row — an EXISTS check, not a
    /// COUNT, so it stays cheap on tables with millions of records. Used to gate whether a field's
    /// encryption setting can still be changed (see FieldDetailResponse.HasRecords).</summary>
    Task<bool> HasAnyRecordsAsync(AppTable table, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, object?>> GetByPublicIdAsync(
        AppTable table, IReadOnlyList<AppField> fields, Guid publicId, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);

    Task<IReadOnlyDictionary<long, object?>> GetSearchableFieldsAsync(long tableId, Guid recordPublicId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<long, object?>> GetSearchableFieldsAsync(Guid recordPublicId, CancellationToken ct = default);

    /// <summary>Current (decrypted) values of the search-eligible fields for these records, read from the database in one query. A record that is deleted or missing is absent from the result.</summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<long, object?>>> GetSearchableFieldsBatchAsync(long tableId, IReadOnlyList<Guid> recordPublicIds, CancellationToken ct = default);

    /// <summary>The row version of each of these records as it is now (deleted ones included: deleting changes it). Any change to a
    /// record changes its version, so comparing two reads tells whether the record changed in between. Missing records are absent.</summary>
    Task<IReadOnlyDictionary<Guid, long>> GetRowVersionsAsync(long tableId, IReadOnlyList<Guid> recordPublicIds, CancellationToken ct = default);

    /// <summary>
    /// Up to <paramref name="pageSize"/> live records whose id is greater than <paramref name="afterId"/>, in id order, with all their
    /// search-eligible values, and the id of the last one (to continue after). Paging by id never skips or repeats a record when
    /// records are deleted or added while a job runs, and each page costs the same however far the job has got.
    /// <paramref name="skip"/> is only for a job queued before paging by id existed, which knows its position by page number.
    /// </summary>
    Task<(IReadOnlyList<SearchIndexDocument> Documents, long LastId)> GetTableIndexPageAsync(
        long tenantId, long tableId, long afterId, int pageSize, CancellationToken ct = default, int skip = 0);
    /// <summary>The record id the table's next new record will get: its id counter + 1 (deleted records keep their ids,
    /// so they still count); 1 for a table that never had a record.</summary>
    Task<long> GetNextRecordIdAsync(AppTable table, CancellationToken ct = default);
    /// <summary>
    /// The newest change on any live record: the latest of MAX(ModifiedOn) and MAX(CreatedOn), each answered by its filtered
    /// index (IX_t_X_ModifiedOn / IX_t_X_CreatedOn) instead of sorting the table; null for a table without live records.
    /// </summary>
    Task<DateTime?> GetLastRecordChangeAsync(AppTable table, CancellationToken ct = default);
    Task<long> GetRecordIdByPublicIdAsync(AppTable table, Guid publicId, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);
    /// <summary>The PublicId of the live (not deleted) row whose numeric Record ID# is <paramref name="recordId"/>, or null when there is none.</summary>
    Task<Guid?> FindPublicIdByRecordIdAsync(AppTable table, long recordId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, long>> GetRecordIdsByPublicIdsAsync(AppTable table, IReadOnlyCollection<Guid> publicIds, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<long> GetActiveRecordIdByPublicIdAsync(AppTable table, Guid publicId, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, long>> GetActiveRecordIdsByPublicIdsAsync(AppTable table, IReadOnlyCollection<Guid> publicIds, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);

    Task<Guid> CreateAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyDictionary<long, object?> values, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null);

    /// <summary>Inserts many records with multi-row INSERT statements inside <paramref name="transaction"/> (required). Each row is
    /// stored exactly as <see cref="CreateAsync"/> would store it (same encryption, same blank handling, same search-index
    /// message); only the round trips differ. Returns the new records' PublicIds in the order of <paramref name="rows"/>. A unique-index
    /// violation fails the whole call (nothing is inserted) with <c>ConflictException</c>, like the single insert.</summary>
    Task<IReadOnlyList<Guid>> CreateManyAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<IReadOnlyDictionary<long, object?>> rows,
        System.Data.IDbTransaction transaction, CancellationToken ct = default,
        Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null,
        bool isPriority = false);

    /// <summary>For each requested key, the live records whose (plain, unencrypted Text or Number) <paramref name="field"/> equals
    /// it: (value as stored, PublicId). Keys are looked up in chunks, so the number of keys is not limited.</summary>
    Task<IReadOnlyList<(object? Value, Guid PublicId)>> FindRecordsByFieldValuesAsync(
        AppTable table, AppField field, IReadOnlyCollection<object> keys, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);

    Task UpdateAsync(
        AppTable table, IReadOnlyList<AppField> fields, Guid publicId,
        IReadOnlyDictionary<long, object?> values, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null);

    /// <summary>Writes the same set of field values to every row in <paramref name="recordIds"/> in a
    /// single UPDATE statement (implicitly atomic — either every matched row is updated or none is).
    /// Used by mass update, after constraint validation has already passed for every record.</summary>
    Task<int> MassUpdateAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyCollection<long> recordIds,
        IReadOnlyDictionary<long, object?> values, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null, System.Data.IDbTransaction? transaction = null);

    Task DeleteAsync(AppTable table, Guid publicId, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null);

    Task BulkDeleteAsync(AppTable table, IReadOnlyList<Guid> publicIds, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default, Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null);

    /// <summary>Set the given field's column to <paramref name="defaultValue"/> for all non-deleted rows
    /// whose value is currently NULL or empty. Used when an optional field becomes required. Returns rows affected.</summary>
    Task<int> BackfillDefaultAsync(AppTable table, AppField field, string defaultValue, CancellationToken ct = default);

    /// <summary>Returns true if any non-deleted rows have a duplicate non-null value in the field's column.</summary>
    Task<bool> HasDuplicatesAsync(AppTable table, AppField field, CancellationToken ct = default);

    /// <summary>
    /// One page of non-deleted rows (Id, the system columns and every f_ column of <paramref name="fields"/>, decrypted in an encrypted
    /// app), ordered by Id and starting after <paramref name="afterId"/>. What a unique formula's "Check existing entries" scan
    /// evaluates the formula over (StoredFormulaEvaluator reads exactly these columns). <paramref name="parentKeys"/>: References replaced by
    /// their parent's key value (ParentKeyValues), as the save does.
    /// </summary>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ReadRowsForFormulaAsync(AppTable table, IReadOnlyList<AppField> fields,
        long afterId, int take, CancellationToken ct = default, IReadOnlyList<PowerBase.Application.Compute.ParentKeyRead>? parentKeys = null);

    /// <summary>Returns true if any other non-deleted row already has <paramref name="value"/> in the
    /// field's column — the per-write check behind the Unique constraint. <paramref name="excludeRecordId"/>
    /// (the record's internal row Id, not PublicId) excludes the record being updated from the check.</summary>
    Task<bool> HasValueDuplicateAsync(AppTable table, AppField field, object value, long? excludeRecordId = null, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);

    /// <summary>The Record ID# of one other non-deleted row that already has <paramref name="value"/> (the lowest), or null when none —
    /// same comparison as <see cref="HasValueDuplicateAsync"/>. Used to name the duplicate record in the Unique error.</summary>
    Task<long?> FindValueDuplicateIdAsync(AppTable table, AppField field, object value, long? excludeRecordId = null, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);

    /// <summary>True when the field's values are stored encrypted (so SQL cannot compare them).</summary>
    Task<bool> FieldValuesAreEncryptedAsync(AppTable table, AppField field, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);

    /// <summary>Every non-empty value the field holds across the table's non-deleted rows, decrypted — one scan, for callers
    /// that check many values against it in memory (the per-value <see cref="HasValueDuplicateAsync"/> on an encrypted field
    /// decrypts the whole column each time).</summary>
    Task<IReadOnlyList<string>> GetAllValuesForUniqueCheckAsync(AppTable table, AppField field, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);

    /// <summary>Batched form of <see cref="HasValueDuplicateAsync"/> for a plain (not encrypted) Text/Number field:
    /// the positions in <paramref name="values"/> whose value some non-deleted row already holds, decided by the
    /// database's own comparison, in one query per chunk instead of one table scan per value.</summary>
    Task<IReadOnlySet<int>> GetExistingValueIndexesAsync(AppTable table, AppField field, IReadOnlyList<object> values, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);

    /// <summary>Returns true if any non-deleted row has a NULL or empty-string value in the field's
    /// column (a candidate key field must be populated on every row).</summary>
    Task<bool> HasNullsAsync(AppTable table, AppField field, CancellationToken ct = default);

    /// <summary>Returns true if any non-deleted rows have a non-null, non-empty value in the field's column.</summary>
    Task<bool> HasAnyDataAsync(AppTable table, AppField field, CancellationToken ct = default);

    /// <summary>Run a GROUP BY aggregation query for Summary (and Chart) reports. When <paramref name="seriesField"/>
    /// is supplied (Chart reports only), groups by both <paramref name="groupByField"/> and it, and each result
    /// row additionally carries a "SeriesValue" key.</summary>
    /// <param name="sort">Overrides the default "ORDER BY every group level, ascending" — Summary-
    /// only (RunSummaryAsync resolves ReportDefinition.SummarySortFields into this; Chart never
    /// populates it, so its rows keep the pre-existing default order). Null/empty = unchanged
    /// default behavior.</param>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> SummarizeAsync(
        AppTable table,
        IReadOnlyList<(AppField Field, string Mode)> groupByFields,
        IReadOnlyList<SummaryAggregation> aggregations,
        IReadOnlyList<AppField> allFields,
        FilterGroup? filterTree = null,
        long? restrictToCreatedBy = null,
        AppField? seriesField = null,
        string seriesMode = "EqualValues",
        IReadOnlyList<SummarizeSortSpec>? sort = null,
        CancellationToken ct = default);

    /// <param name="onlyRowIds">When given, only these rows are read (the rows the user's role may view).</param>
    /// <param name="scopeFilter">When given, only rows matching this filter are read (a role's View rule run in SQL — no id
    /// list, so no limit on the table size), resolved against <paramref name="scopeFields"/> (stand-ins of Ready stored
    /// columns included). <paramref name="scopeRestrictToCreatedBy"/>: only that owner's rows.</param>
    /// <param name="dropUndecryptable">For an encrypted field, leave out a value that cannot be decrypted instead of
    /// returning it as stored (ciphertext).</param>
    Task<(IReadOnlyList<string> Values, bool ExceedsLimit)> GetDistinctFieldValuesAsync(
        AppTable table, AppField field, int limit, string? subField = null, CancellationToken ct = default,
        IReadOnlyCollection<long>? onlyRowIds = null, bool dropUndecryptable = false,
        FilterGroup? scopeFilter = null, IReadOnlyList<AppField>? scopeFields = null, long? scopeRestrictToCreatedBy = null);

    Task<int> SanitizeTableEncryptedDataAsync(AppTable table, IReadOnlyList<AppField> fields, CancellationToken ct = default);
}
