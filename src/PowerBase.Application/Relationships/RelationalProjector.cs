using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Diagnostics;
using PowerBase.Application.Common.Formatting;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Records;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Application.Reports.Queries.RunReport.OData;
using PowerBase.Application.Search;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;

namespace PowerBase.Application.Relationships;

/// <summary>
/// Compute-on-read projector for relationship fields. Batched (no N+1):
///   • Lookups  — one parent-row fetch per parent table, then map each child row's value.
///   • Summaries — one GROUP-BY aggregate per summary field, restricted to the page's parent Ids.
/// </summary>
public sealed class RelationalProjector : IRelationalProjector
{
    private static readonly IReadOnlyDictionary<long, object?> EmptyMap = new Dictionary<long, object?>();
    private static readonly JsonSerializerOptions FilterJsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IRelationshipRepository _relRepo;
    private readonly IAppRepository _appRepo;
    private readonly IUserRepository _userRepo;
    private readonly IQueryContext _queryContext;

    /// <summary>Picked users' long ids by public id, looked up once per projector for every
    /// summary's matching criteria (see ResolveCriteriaValuesAsync).</summary>
    private readonly ConcurrentDictionary<Guid, long> _userIdsByPublicId = new();

    /// <summary>Each app's display formatting, loaded once per projector (scoped per request) the
    /// first time a Combined Text summary needs it — keyed by AppId, since one scope (e.g. a
    /// pipeline copy) can project tables from more than one app.</summary>
    private readonly ConcurrentDictionary<long, Domain.ValueObjects.AppFormattingSettings> _appFormatting = new();
    private readonly ConcurrentDictionary<long, App> _apps = new();

    private readonly IFormulaProjector _formulaProjector;

    /// <summary>How deep summaries over Formula fields are nested right now (a formula can read a
    /// lookup/summary of its own table, which may itself summarize formulas) — capped so a cycle
    /// of relationships can't recurse forever.</summary>
    private int _formulaSummaryDepth;
    private const int MaxFormulaSummaryDepth = 2;

    /// <summary>How many parent tables deep lookups of computed fields are being projected right now.</summary>
    private int _lookupDepth;

    private readonly PowerBase.Application.Compute.IMaterializedFieldState? _materialized;
    private readonly ILogger<RelationalProjector>? _logger;
    private readonly IAzureSearchService? _searchService;
    private readonly ISearchOutbox? _searchOutbox;

    public RelationalProjector(
        IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IRecordRepository recordRepo,
        IRelationshipRepository relRepo, IAppRepository appRepo, IUserRepository userRepo,
        IFormulaProjector formulaProjector, IQueryContext queryContext,
        PowerBase.Application.Compute.IMaterializedFieldState? materialized = null, ILogger<RelationalProjector>? logger = null,
        IAzureSearchService? searchService = null, ISearchOutbox? searchOutbox = null)
    {
        _searchService = searchService;
        _searchOutbox = searchOutbox;
        _logger = logger;
        _materialized = materialized;
        _queryContext = queryContext;
        _formulaProjector = formulaProjector;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _relRepo = relRepo;
        _appRepo = appRepo;
        _userRepo = userRepo;
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<long, object?>>> ProjectAsync(
        AppTable table,
        IReadOnlyList<AppField> fields,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        CancellationToken ct = default)
    {
        var referenceFields = fields.Where(f => f.TypeCode == "Reference" && f.Fid.HasValue).ToList();
        var lookupFields = fields.Where(f => f.TypeCode == "Lookup" && f.Fid.HasValue).ToList();
        var summaryFields = fields.Where(f => f.TypeCode == "Summary" && f.Fid.HasValue).ToList();
        // Ready formulas are seeded from c_ too (FormulaProjector keeps a value the seed already holds instead of working it out).
        var formulaFields = _materialized is null ? []
            : fields.Where(f => f.Fid.HasValue && FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings)).ToList();
        if ((referenceFields.Count == 0 && lookupFields.Count == 0 && summaryFields.Count == 0 && formulaFields.Count == 0) || rows.Count == 0)
            return rows.Select(_ => EmptyMap).ToList();

        var maps = new Dictionary<long, object?>[rows.Count];
        for (var i = 0; i < rows.Count; i++) maps[i] = new Dictionary<long, object?>();

        // A Ready stored Lookup / Summary / Formula is shown from its c_ column (one query for the whole page) instead of being worked out
        // again: a summary otherwise reads its child rows on every read. Those fields are then left out of the dynamic work below.
        var stored = await StageProfile.TimeAsync("rel.a stored values check",
            () => FillStoredValuesAsync(table, lookupFields.Concat(summaryFields).Concat(formulaFields).ToList(), rows, maps, ct));
        if (stored.Count > 0)
        {
            lookupFields = lookupFields.Where(f => !stored.Contains(f.Fid!.Value)).ToList();
            summaryFields = summaryFields.Where(f => !stored.Contains(f.Fid!.Value)).ToList();
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        using (StageProfile.Begin("rel.b references and lookups (all parents)"))
            await ProjectReferencesAndLookupsAsync(table, fields, referenceFields, lookupFields, rows, maps, ct);
        var referencesMs = clock.ElapsedMilliseconds;
        if (rows.Count > 2000)
            _logger?.LogWarning("[RelationalProjector] table {TableId}: {References} references + {Lookups} lookups of {Rows} rows done in {Ms} ms; now {Summaries} summaries",
                table.Id, referenceFields.Count, lookupFields.Count, rows.Count, referencesMs, summaryFields.Count);
        await ProjectSummariesAsync(table, summaryFields, rows, maps, ct);
        if (clock.ElapsedMilliseconds > 2000)
            _logger?.LogWarning("[RelationalProjector] table {TableId}: rows={Rows}, {References} references + {Lookups} lookups took {ReferencesMs} ms, {Summaries} summaries took {SummariesMs} ms",
                table.Id, rows.Count, referenceFields.Count, lookupFields.Count, referencesMs, summaryFields.Count, clock.ElapsedMilliseconds - referencesMs);

        return maps;
    }

    /// <summary>Text is stored as a 400-character sort key: a value that long may have been cut, so that field is worked out instead.</summary>
    private const int StoredTextLength = 400;

    /// <summary>
    /// Fills <paramref name="maps"/> from the stored c_ columns of the Ready fields among <paramref name="candidates"/> and returns their Fids.
    /// A field is left to the dynamic path when its stored text may be cut (400 characters) or a row is missing from the read.
    /// </summary>
    private async Task<IReadOnlySet<int>> FillStoredValuesAsync(AppTable table, IReadOnlyList<AppField> candidates,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, Dictionary<long, object?>[] maps, CancellationToken ct)
    {
        var none = new HashSet<int>();
        if (_materialized is null || candidates.Count == 0 || PowerBase.Application.Compute.StoredReadExclusion.IsEverything) return none;
        var ready = await _materialized.ReadyFieldIdsAsync(ct);
        // The field the compute worker is working out right now is never read from its own (old) column.
        var computing = PowerBase.Application.Compute.StoredReadExclusion.FieldId;
        var fields = candidates.Where(f => ready.Contains(f.Id) && f.Fid.HasValue && f.Id != computing).ToList();
        if (fields.Count == 0) return none;

        var ids = new long[rows.Count];
        for (var i = 0; i < rows.Count; i++)
            if (!TryGetLong(rows[i], "Id", out ids[i])) return none;   // rows without an Id (a preview): work everything out

        var values = await _materialized.ReadStoredValuesAsync(table.Id, fields.Select(f => f.Fid!.Value).ToList(), ids.Distinct().ToList(), ct);
        if (values.Count == 0) return none;

        var filled = new HashSet<int>();
        foreach (var field in fields)
        {
            var fid = field.Fid!.Value;
            var fullText = PowerBase.Application.Compute.MaterializedReadFields.IsFullTextStored(field);
            var usable = true;
            for (var i = 0; i < rows.Count && usable; i++)
                usable = values.TryGetValue(ids[i], out var row) && row.TryGetValue(fid, out var v)
                    && (fullText || !(v is string s && s.Length >= StoredTextLength));
            if (!usable) continue;
            for (var i = 0; i < rows.Count; i++) maps[i][fid] = values[ids[i]][fid];
            filled.Add(fid);
        }
        return filled;
    }

    private async Task ProjectReferencesAndLookupsAsync(
        AppTable childTable,
        IReadOnlyList<AppField> fields,
        IReadOnlyList<AppField> referenceFields,
        IReadOnlyList<AppField> lookupFields,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        Dictionary<long, object?>[] maps,
        CancellationToken ct)
    {
        // A lookup through an unlinked reference (its field was turned into Text, Number, ...) stays blank: that column is plain data.
        // The reference is looked for among the fields being projected first; when the viewer's role can't see it, the table's own fields are read (once).
        var lookups = lookupFields
            .Select(f => (Field: f, Settings: FormulaTypeMap.ParseLookupSettings(f.Settings)))
            .Where(x => x.Settings is { SourceTableId: not null, ReferenceFid: not null, SourceFid: not null })
            .ToList();
        IReadOnlyList<AppField> childFields = lookups.Any(l => !fields.Any(f => f.Fid == l.Settings!.ReferenceFid))
            ? await _fieldRepo.ListByTableAsync(childTable.Id, ct)
            : [];
        var linkedLookups = lookups.Where(l => !ReferenceLinkState.IsUnlinked(fields, l.Settings!.ReferenceFid!.Value)
            && !ReferenceLinkState.IsUnlinked(childFields, l.Settings!.ReferenceFid!.Value)).ToList();
        foreach (var (field, _) in lookups.Except(linkedLookups))
            for (var i = 0; i < maps.Length; i++) maps[i][field.Fid!.Value] = null;
        lookups = linkedLookups;

        var refs = referenceFields
            .Select(f => (Field: f, Settings: FormulaTypeMap.ParseReferenceSettings(f.Settings)))
            .Where(x => x.Settings is { ParentTableId: not null })
            .ToList();

        // The child table's relationships — used to pick each reference field's display key
        // (per-relationship DisplayKeyFieldId override → parent table key → Record ID#).
        Dictionary<long, Relationship> relsById = new();
        Dictionary<int, Relationship> relsByRefFid = new();
        if (refs.Count > 0)
        {
            var childRels = await StageProfile.TimeAsync("rel.c child relationships (metadata)", () => _relRepo.ListByChildTableAsync(childTable.Id, ct));
            relsById = childRels.ToDictionary(r => r.Id);
            relsByRefFid = childRels.GroupBy(r => r.ReferenceFid).ToDictionary(g => g.Key, g => g.First());
        }

        var parentTableIds = lookups.Select(l => l.Settings!.SourceTableId!.Value)
            .Concat(refs.Select(r => r.Settings!.ParentTableId!.Value))
            .Distinct()
            .ToList();

        async Task<(
            List<(AppField Field, LookupSettings? Settings)> TableLookups,
            List<(AppField Field, ReferenceSettings? Settings)> TableRefs,
            Dictionary<int, AppField> ParentFieldsByFid,
            Dictionary<int, AppField?> DisplayKeyByRefFid,
            Dictionary<(int RowIndex, int RefFid), long?> ResolvedParentId,
            IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>> ParentRows,
            IReadOnlyDictionary<long, IReadOnlyDictionary<long, object?>> ParentComputed)> LoadParentAsync(long parentTableId)
        {
            var tableLookups = lookups.Where(l => l.Settings!.SourceTableId!.Value == parentTableId).ToList();
            var tableRefs = refs.Where(r => r.Settings!.ParentTableId!.Value == parentTableId).ToList();

            var parentTableTask = _tableRepo.GetByIdAsync(parentTableId, ct);
            var parentFieldsTask = _fieldRepo.ListByTableAsync(parentTableId, ct);
            using (StageProfile.Begin("rel.d parent table + fields (metadata wait)"))
                await Task.WhenAll(parentTableTask, parentFieldsTask);
            var parentTable = parentTableTask.Result;
            var parentFields = parentFieldsTask.Result;
            var parentFieldsByFid = parentFields.Where(f => f.Fid.HasValue).ToDictionary(f => f.Fid!.Value);

            // Resolve each reference field's display key once (null ⇒ Record ID#, stored row Id shows as-is).
            var displayKeyByRefFid = new Dictionary<int, AppField?>();
            foreach (var (field, settings) in tableRefs)
            {
                var rel = settings!.RelationshipId is long relId && relsById.TryGetValue(relId, out var r)
                    ? r
                    : relsByRefFid.GetValueOrDefault(field.Fid!.Value);
                displayKeyByRefFid[field.Fid!.Value] = KeyFieldResolver.ResolveDisplayKey(rel, parentTable, parentFields);
            }

            // The Fids of the Reference columns on THIS (child) table that point to the parent table.
            var refFids = tableLookups.Select(l => l.Settings!.ReferenceFid!.Value)
                .Concat(tableRefs.Select(r => r.Field.Fid!.Value))
                .Distinct().ToList();

            // The reference column ALWAYS stores the parent's Record ID# (bigint).
            // Fetch parent rows unconditionally by these IDs.
            var resolvedParentId = new Dictionary<(int RowIndex, int RefFid), long?>();
            var parentIds = new HashSet<long>();
            for (var i = 0; i < rows.Count; i++)
            {
                foreach (var refFid in refFids)
                {
                    long? pid = TryGetLong(rows[i], PhysicalNaming.ColumnName(refFid), out var v) ? v : null;
                    resolvedParentId[(i, refFid)] = pid;
                    if (pid is long id) parentIds.Add(id);
                }
            }
            if (parentIds.Count == 0)
            {
                return (tableLookups, tableRefs, parentFieldsByFid, displayKeyByRefFid, resolvedParentId,
                    new Dictionary<long, IReadOnlyDictionary<string, object?>>(),
                    new Dictionary<long, IReadOnlyDictionary<long, object?>>());
            }

            var sourceFids = tableLookups.Select(l => l.Settings!.SourceFid!.Value).ToList();
            var aiAndSql = await StageProfile.TimeAsync("rel.e parent rows via AI Search",
                () => TryLoadParentViaAiSearchAsync(
                    parentTable, parentFields, parentFieldsByFid, sourceFids, displayKeyByRefFid.Values, parentIds, ct));

            IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>> parentRows;
            IReadOnlyDictionary<long, IReadOnlyDictionary<long, object?>> parentComputed;
            if (aiAndSql is { } hydrated)
            {
                parentRows = hydrated.ParentRows;
                parentComputed = hydrated.PreHydratedComputed.Values.Any(m => m.Count > 0)
                    ? await MergeParentComputedSourcesAsync(parentTable, parentFields, parentFieldsByFid, sourceFids, parentRows, hydrated.PreHydratedComputed, ct)
                    : await ProjectComputedSourcesAsync(parentTable, parentFields, parentFieldsByFid, sourceFids, parentRows, ct);
            }
            else
            {
                parentRows = await StageProfile.TimeAsync("rel.f parent rows from SQL",
                    () => _recordRepo.GetRowsByIdsAsync(parentTable,
                        ParentFieldsRead(parentFields, parentFieldsByFid, sourceFids, displayKeyByRefFid.Values),
                        parentIds, ct));

                // A lookup of a Formula / Lookup / Summary has no column on the parent row, so the parent
                // rows are projected first (relational, then formulas — like a normal record read) and
                // those computed values are what the lookup pulls down. Nested lookups recurse here, capped
                // at LookupChain.MaxLength so a cycle of relationships can't loop forever.
                parentComputed = await ProjectComputedSourcesAsync(parentTable, parentFields, parentFieldsByFid, sourceFids, parentRows, ct);
            }
            return (tableLookups, tableRefs, parentFieldsByFid, displayKeyByRefFid, resolvedParentId, parentRows, parentComputed);
        }

        var parentResults = parentTableIds.Count switch
        {
            0 => [],
            1 => [await LoadParentAsync(parentTableIds[0])],
            _ => await Task.WhenAll(parentTableIds.Select(LoadParentAsync)),
        };

        foreach (var (tableLookups, tableRefs, parentFieldsByFid, displayKeyByRefFid, resolvedParentId, parentRows, parentComputed) in parentResults)
        {
            // Now map the values.
            for (var i = 0; i < rows.Count; i++)
            {
                // 1. Lookups
                foreach (var (field, settings) in tableLookups)
                {
                    object? value = null;
                    if (resolvedParentId.TryGetValue((i, settings!.ReferenceFid!.Value), out var pid) && pid is long parentId
                        && parentRows.TryGetValue(parentId, out var prow))
                    {
                        if (parentFieldsByFid.TryGetValue(settings.SourceFid!.Value, out var srcField)
                            && PhysicalNaming.IsComputedTypeCode(srcField.TypeCode))
                        {
                            if (parentComputed.TryGetValue(parentId, out var computedRow)
                                && computedRow.TryGetValue(settings.SourceFid.Value, out var cv))
                                value = cv;
                        }
                        else
                        {
                            var fidCol = PhysicalNaming.ColumnName(settings.SourceFid.Value);
                            var srcCol = srcField is not null
                                ? (srcField.PhysicalColumnName ?? fidCol)
                                : fidCol;
                            if (!prow.TryGetValue(srcCol, out var v))
                            {
                                prow.TryGetValue(fidCol, out v);
                            }
                            if (v is not null)
                                value = string.IsNullOrWhiteSpace(settings.SourceSubField) ? v : ExtractJsonSubField(v, settings.SourceSubField);
                        }
                    }
                    maps[i][field.Fid!.Value] = value;
                }

                // 2. References — surface the display-key value (Id → readable) for each reference
                //    field. When the display key is Record ID# (null) the stored row Id already shows,
                //    so there is nothing to project.
                foreach (var (field, _) in tableRefs)
                {
                    if (displayKeyByRefFid[field.Fid!.Value] is not AppField displayKey) continue;
                    var displayKeyCol = KeyFieldResolver.ColumnName(displayKey);
                    var displayKeyFidCol = displayKey.Fid.HasValue ? PhysicalNaming.ColumnName(displayKey.Fid.Value) : null;
                    if (resolvedParentId.TryGetValue((i, field.Fid!.Value), out var pid) && pid is long parentId
                        && parentRows.TryGetValue(parentId, out var prow))
                    {
                        if (!prow.TryGetValue(displayKeyCol, out var displayKeyValue) && displayKeyFidCol != null)
                        {
                            prow.TryGetValue(displayKeyFidCol, out displayKeyValue);
                        }
                        if (displayKeyValue is not null)
                        {
                            // Store the display-key value string so RecordResult.FromRow can pick it up.
                            maps[i][field.Fid!.Value] = KeyFieldResolver.FormatForSubmit(displayKeyValue);
                        }
                    }
                }
            }
        }
    }

    /// <summary>The parent fields whose columns are read for the lookups and display keys: the stored fields they pull down
    /// and the keys shown — not every column of the parent table. All of them when a lookup reads a Formula / Lookup /
    /// Summary, which is worked out over the parent rows from whatever fields it reads.</summary>
    private static IReadOnlyList<AppField> ParentFieldsRead(
        IReadOnlyList<AppField> parentFields, IReadOnlyDictionary<int, AppField> parentFieldsByFid,
        IEnumerable<int> sourceFids, IEnumerable<AppField?> displayKeys)
    {
        var read = new HashSet<AppField>(ReferenceEqualityComparer.Instance);
        foreach (var fid in sourceFids)
        {
            if (!parentFieldsByFid.TryGetValue(fid, out var source)) continue;
            if (PhysicalNaming.IsComputedTypeCode(source.TypeCode)) return parentFields;
            read.Add(source);
        }
        foreach (var key in displayKeys)
            if (key is not null) read.Add(key);
        return parentFields.Where(read.Contains).ToList();
    }

    private async Task<(
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>> ParentRows,
        IReadOnlyDictionary<long, Dictionary<long, object?>> PreHydratedComputed)?> TryLoadParentViaAiSearchAsync(
        AppTable parentTable, IReadOnlyList<AppField> parentFields, IReadOnlyDictionary<int, AppField> parentFieldsByFid,
        IReadOnlyList<int> sourceFids, IEnumerable<AppField?> displayKeys, HashSet<long> parentIds, CancellationToken ct)
    {
        if (_searchService is null || !_searchService.UsesAzureAi(DataFeature.Lookup) || _searchOutbox is null
            || parentIds.Count == 0 || parentIds.Count > _searchService.Limit(DataLimit.RelationshipMaxParents)
            || !parentFieldsByFid.TryGetValue(3, out var idField))
            return null;

        var isWide = SearchSlotResolver.IsWideTable(parentFields);
        var slotMap = SearchSlotResolver.BuildSlotMap(parentFields);
        if (!AiSearchRecordHydrator.CanHydrate(idField, slotMap, isWide, out var idSlot, out _, out _))
            return null;

        // If any looked-up computed source on parent is NOT hydrated from AI Search, ParentFieldsRead expands to all parent fields;
        // otherwise keep only the directly needed fields so AI Search hydrates them without touching SQL.
        var directFields = new HashSet<AppField>(ReferenceEqualityComparer.Instance);
        var needsFullParentForUnindexedFormula = false;
        foreach (var fid in sourceFids)
        {
            if (!parentFieldsByFid.TryGetValue(fid, out var src)) continue;
            if (PhysicalNaming.IsComputedTypeCode(src.TypeCode)
                && !AiSearchRecordHydrator.CanHydrate(src, slotMap, isWide, out _, out _, out _))
            {
                needsFullParentForUnindexedFormula = true;
                break;
            }
            directFields.Add(src);
        }
        IReadOnlyList<AppField> fieldsToRead;
        if (needsFullParentForUnindexedFormula)
        {
            fieldsToRead = parentFields;
        }
        else
        {
            foreach (var dk in displayKeys)
                if (dk is not null) directFields.Add(dk);
            fieldsToRead = parentFields.Where(directFields.Contains).ToList();
        }

        var plan = AiSearchRecordHydrator.Plan(fieldsToRead, parentFields, needRecordIdForRemainingProjections: true, needAuditColumns: false);
        if (plan.AiFields.Count == 0) return null;

        try
        {
            var pending = await _searchOutbox.ListPendingRecordsAsync(parentTable.Id, 1, ct);
            if (pending is null || pending.Count > 0 || !await _searchService.IsHealthyAsync(ct)) return null;

            var idClauses = string.Join(" or ", parentIds.Select(id => $"{idSlot} eq {id}"));
            var targetIndex = isWide ? SearchSlotResolver.GetTableIndexName(parentTable.Id) : null;
            var aiDocs = await _searchService.SearchDocumentsByFilterAsync(
                _queryContext.TenantId, parentTable.Id, $"({idClauses})", plan.SelectSlots, parentIds.Count, targetIndex, ct);
            if (aiDocs is null) return null;
            // The index may hold only some of the table's rows (a table whose first indexing has not finished, with nothing pending in the
            // outbox): a parent it lacks would come back blank, and every lookup through it would be blank. Any parent missing → SQL.
            if (aiDocs.Count < parentIds.Count) return null;

            IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>? sqlById = null;
            if (plan.MissingSqlFields.Count > 0)
            {
                sqlById = await _recordRepo.GetRowsByIdsAsync(parentTable, plan.MissingSqlFields, parentIds, ct);
            }

            var parentRows = new Dictionary<long, IReadOnlyDictionary<string, object?>>(aiDocs.Count);
            var preHydrated = new Dictionary<long, Dictionary<long, object?>>(aiDocs.Count);
            var (hydratedRows, computedSeeds) = AiSearchRecordHydrator.BuildRows(plan, aiDocs, sqlRows: null);
            for (var i = 0; i < hydratedRows.Count; i++)
            {
                if (!TryGetLong(hydratedRows[i], "Id", out var rowId)) continue;
                if (sqlById is not null && sqlById.TryGetValue(rowId, out var sqlRow))
                {
                    var merged = new Dictionary<string, object?>(hydratedRows[i], StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in sqlRow) merged[kv.Key] = kv.Value;
                    parentRows[rowId] = merged;
                }
                else
                {
                    parentRows[rowId] = hydratedRows[i];
                }
                preHydrated[rowId] = computedSeeds[i];
            }
            return (parentRows, preHydrated);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "[RelationalProjector] AI Search parent hydration fallback to SQL for table {TableId}", parentTable.Id);
            return null;
        }
    }

    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, object?>>> MergeParentComputedSourcesAsync(
        AppTable parentTable, IReadOnlyList<AppField> parentFields, IReadOnlyDictionary<int, AppField> parentFieldsByFid,
        IReadOnlyList<int> sourceFids, IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>> parentRows,
        IReadOnlyDictionary<long, Dictionary<long, object?>> preHydratedComputed, CancellationToken ct)
    {
        var remainingSourceFids = sourceFids
            .Where(fid => parentFieldsByFid.TryGetValue(fid, out var f) && PhysicalNaming.IsComputedTypeCode(f.TypeCode)
                && !preHydratedComputed.Values.Any(m => m.ContainsKey(fid)))
            .ToList();
        var projected = remainingSourceFids.Count > 0
            ? await ProjectComputedSourcesAsync(parentTable, parentFields, parentFieldsByFid, remainingSourceFids, parentRows, ct)
            : new Dictionary<long, IReadOnlyDictionary<long, object?>>();

        var result = new Dictionary<long, IReadOnlyDictionary<long, object?>>(parentRows.Count);
        foreach (var id in parentRows.Keys)
        {
            var map = new Dictionary<long, object?>();
            if (projected.TryGetValue(id, out var p))
                foreach (var kv in p) map[kv.Key] = kv.Value;
            if (preHydratedComputed.TryGetValue(id, out var pre))
                foreach (var kv in pre) map[kv.Key] = kv.Value;
            result[id] = map;
        }
        return result;
    }

    /// <summary>Computed values (by parent row Id → field Fid) of the parent rows a lookup reads a
    /// Formula / Lookup / Summary from. Empty when no lookup reads a computed field, or the chain is
    /// already <see cref="LookupChain.MaxLength"/> deep (those lookups stay blank).</summary>
    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, object?>>> ProjectComputedSourcesAsync(
        AppTable parentTable, IReadOnlyList<AppField> parentFields, IReadOnlyDictionary<int, AppField> parentFieldsByFid,
        IEnumerable<int> sourceFids, IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>> parentRows, CancellationToken ct)
    {
        var result = new Dictionary<long, IReadOnlyDictionary<long, object?>>();
        var computedSources = sourceFids
            .Where(fid => parentFieldsByFid.TryGetValue(fid, out var f) && PhysicalNaming.IsComputedTypeCode(f.TypeCode))
            .Select(fid => (long)fid)
            .ToHashSet();
        if (computedSources.Count == 0 || parentRows.Count == 0 || _lookupDepth >= LookupChain.MaxLength) return result;

        var ids = parentRows.Keys.ToList();
        var rowList = ids.Select(id => parentRows[id]).ToList();
        using var nestedScope = StageProfile.Begin("rel.g nested projection of parent computed sources");
        _lookupDepth++;
        try
        {
            // Only the looked-up fields and what they read — not every Summary of the parent table.
            var fields = FieldsComputing(parentFields, computedSources);
            var seed = await ProjectAsync(parentTable, fields, rowList, ct);
            var computed = _formulaProjector.Project(fields, rowList, seed, parentTable);
            for (var i = 0; i < ids.Count; i++) result[ids[i]] = computed[i];
        }
        finally { _lookupDepth--; }
        return result;
    }

    private async Task ProjectSummariesAsync(
        AppTable table,
        IReadOnlyList<AppField> summaryFields,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        Dictionary<long, object?>[] maps,
        CancellationToken ct)
    {
        if (summaryFields.Count == 0) return;

        // This table is the parent — gather its row Ids.
        var rowIds = new long[rows.Count];
        var idSet = new HashSet<long>();
        for (var i = 0; i < rows.Count; i++)
            if (TryGetLong(rows[i], "Id", out var id)) { rowIds[i] = id; idSet.Add(id); }
        if (idSet.Count == 0) return;

        // The per-row value the child's reference column actually stores is ALWAYS the parent's row Id!
        var aggKeys = rowIds.Select(id => (object?)id).ToArray();
        var parentKeyValues = aggKeys.Where(k => k is not null).Select(k => k!).Distinct().ToList();
        if (parentKeyValues.Count == 0) return;

        var app = await GetAppAsync(table.AppId, ct);
        var childFieldsByTable = new Dictionary<long, IReadOnlyList<AppField>>();
        var lookupSourcesByTable = new Dictionary<long, IReadOnlyDictionary<long, AppField>>();
        var referenceKeysByTable = new Dictionary<long, IReadOnlyDictionary<long, AppField>>();

        // This table's own fields, for criteria that compare to "the value in the parent's field".
        // Loaded here rather than taken from the caller, whose list may be only what the viewer's
        // role can see — a summary shows everyone the same value. Loaded at most once, and only
        // when some summary's criteria actually compare to a parent field.
        IReadOnlyList<AppField>? tableFields = null;
        IReadOnlyDictionary<long, AppField> tableFieldsByFid = new Dictionary<long, AppField>();
        IReadOnlyDictionary<long, AppField>? tableReferenceKeys = null;

        // What every summary of this read will ask of the same child table (target, sort, criteria): the first in-memory summary
        // decrypts those columns for all the other summaries too, so a table of a million children is not read again and again with
        // one more column each time (see DecryptedChildRowsAsync).
        var otherReads = new Dictionary<(long ChildTableId, int RefFid), HashSet<long>>();
        foreach (var other in summaryFields)
        {
            if (FormulaTypeMap.ParseSummarySettings(other.Settings) is not { ChildTableId: long otherChild, ReferenceFid: int otherRef } os) continue;
            if (!otherReads.TryGetValue((otherChild, otherRef), out var wanted)) otherReads[(otherChild, otherRef)] = wanted = [];
            if (os.TargetFid is int otherTarget) wanted.Add(otherTarget);
            if (os.SortFid is int otherSort) wanted.Add(otherSort);
            foreach (var id in SummaryEncryptionGuard.ConditionFieldIds(ParseFilter(os.FilterTree))) wanted.Add(id);
        }

        // A summary that takes long is logged by name once the next one starts (or the loop ends).
        var summaryClock = System.Diagnostics.Stopwatch.StartNew();
        AppField? lapField = null;
        void Lap()
        {
            if (lapField is not null && summaryClock.ElapsedMilliseconds > 1000)
                _logger?.LogWarning("[RelationalProjector] summary {Fid} ({Type}) over {Rows} rows took {Ms} ms", lapField.Fid, lapField.Settings is { Length: > 0 } ? FormulaTypeMap.ParseSummarySettings(lapField.Settings)?.Function : null, rows.Count, summaryClock.ElapsedMilliseconds);
            summaryClock.Restart();
        }
        foreach (var field in summaryFields)
        {
            Lap();
            lapField = field;
            var s = FormulaTypeMap.ParseSummarySettings(field.Settings);
            // Canonical casing: rows imported before names were normalized may say "sum".
            var function = SummaryFunctions.Normalize(s?.Function);
            if (s?.ChildTableId is not long childId || s.ReferenceFid is not int refFid || function is null)
            {
                for (var i = 0; i < rows.Count; i++) maps[i][field.Fid!.Value] = null;
                continue;
            }

            if (!childFieldsByTable.TryGetValue(childId, out var childFields))
            {
                childFields = await _fieldRepo.ListByTableAsync(childId, ct);
                childFieldsByTable[childId] = childFields;
            }
            // An unlinked relationship (its reference field was turned into Text, Number, ...) holds plain data, not parent row Ids:
            // no child belongs to any parent, so the summary shows what it shows for no children.
            if (ReferenceLinkState.IsUnlinked(childFields, refFid))
            {
                var noChildren = function is SummaryFunctions.Count or SummaryFunctions.DistinctCount ? 0
                    : function == SummaryFunctions.Exists ? (object)false : null;
                for (var i = 0; i < rows.Count; i++) maps[i][field.Fid!.Value] = noChildren;
                continue;
            }
            // The parent field each child lookup pulls down — a summary reads a lookup from there.
            if (!lookupSourcesByTable.TryGetValue(childId, out var lookupSources))
            {
                lookupSources = await SummaryLookupSources.LoadAsync(childFields, _fieldRepo, ct);
                lookupSourcesByTable[childId] = lookupSources;
            }
            var filter = ParseFilter(s.FilterTree);
            // The key each child Reference shows — a summary reads such a Reference as that key. Loaded only when the
            // summary reads a Reference, once per child table.
            IReadOnlyDictionary<long, AppField>? referenceKeys = null;
            if (ReferenceKeys.AnyReference(childFields,
                    SummaryEncryptionGuard.ConditionFieldIds(filter).Concat(s.TargetFid is int refTarget ? [refTarget] : [])))
            {
                if (!referenceKeysByTable.TryGetValue(childId, out var loaded))
                    referenceKeysByTable[childId] = loaded = await ReferenceKeys.LoadAsync(childId, childFields, _relRepo, _tableRepo, _fieldRepo, ct);
                referenceKeys = loaded;
            }
            if (tableFields is null && HasParentFieldCondition(filter))
            {
                tableFields = await _fieldRepo.ListByTableAsync(table.Id, ct);
                tableFieldsByFid = tableFields.Where(f => f.Fid.HasValue)
                    .GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
            }
            // Likewise for a parent Reference the criteria compare to.
            if (tableReferenceKeys is null && tableFields is not null
                && ReferenceKeys.AnyReference(tableFields, SummaryEncryptionGuard.ParentConditionFieldIds(filter)))
                tableReferenceKeys = await ReferenceKeys.LoadAsync(table.Id, tableFields, _relRepo, _tableRepo, _fieldRepo, ct);

            // A summary reading an encrypted column can't be aggregated in SQL (ciphertext), so it is
            // computed in memory over decrypted rows. What that path can't do (lookups, calculated
            // targets, parent-field comparisons) is shown blank, never ciphertext.
            var sortFid = function == SummaryFunctions.CombinedText ? s.SortFid : null;
            if (SummaryEncryptionGuard.FindProblem(app, childFields, refFid, s.TargetFid, sortFid, filter, tableFields, lookupSources) is not null)
            {
                for (var i = 0; i < rows.Count; i++) maps[i][field.Fid!.Value] = null;
                continue;
            }
            var inMemory = SummaryEncryptionGuard.ReadsEncrypted(app, childFields, refFid, s.TargetFid, sortFid, filter, tableFields)
                || SummaryEncryptionGuard.ReadsComputed(childFields, sortFid, filter, lookupSources);
            if (rows.Count > 2000)
                _logger?.LogWarning("[RelationalProjector] summary {Fid} ({Function}, child table {ChildTable}) starts: inMemory={InMemory}, readsComputed={ReadsComputed}",
                    field.Fid, function, childId, inMemory, SummaryEncryptionGuard.ReadsComputed(childFields, sortFid, filter, lookupSources));

            // Criteria comparing to a parent field that has since been deleted or turned into one
            // with no comparable value would silently drop that condition in SQL and match too many
            // children — shown blank instead, like any other summary saved before today's rules.
            if (HasStaleParentFieldCondition(filter, tableFieldsByFid))
            {
                for (var i = 0; i < rows.Count; i++) maps[i][field.Fid!.Value] = null;
                continue;
            }

            // Criteria comparing to a parent Lookup / Summary / Formula ("Salary is greater than the
            // Department's Avg Salary"): those have no column, so each parent's value is worked out first.
            // One that can't be (it depends on this very summary) leaves the summary blank.
            IReadOnlyDictionary<long, IReadOnlyDictionary<long, object?>>? computedParentValues = null;
            if (ComputedParentFieldIds(filter, tableFieldsByFid, tableReferenceKeys) is { Count: > 0 } computedParentFids)
            {
                computedParentValues = await ParentComputedValuesAsync(table, field, tableFields!, idSet, computedParentFids, ct);
                if (computedParentValues is null)
                {
                    for (var i = 0; i < rows.Count; i++) maps[i][field.Fid!.Value] = null;
                    continue;
                }
            }

            // A summary saved before today's rules (e.g. Sum over a formula field, which has no column
            // and would fail the whole read, or Combined Text over a User field, which would show raw
            // ids) is shown blank rather than computed wrong — same rule as creation.
            if (s.TargetFid is int tFid && childFields.FirstOrDefault(f => f.Fid == tFid) is { } targetField
                && SummaryTargetValidator.FindProblem(function, targetField, s.TargetSubField, lookupSources, referenceKeys) is not null)
            {
                for (var i = 0; i < rows.Count; i++) maps[i][field.Fid!.Value] = null;
                continue;
            }

            var childTable = await _tableRepo.GetByIdAsync(childId, ct);
            var childFieldsByFid = childFields.Where(f => f.Fid.HasValue).ToDictionary(f => (long)f.Fid!.Value);
            // A Reference whose parent shows a key field ("Related Client", keyed by Client Name) is compared — and, as
            // the target, summarized — as that key ("Acme"), through a stand-in lookup of it; its own column, the
            // Record ID#, is left alone.
            var criteriaFields = childFields;
            var criteriaLookupSources = lookupSources;
            if (ReferenceKeys.StandIn(filter, s.TargetFid, childFieldsByFid, referenceKeys, function) is { } keys)
            {
                filter = keys.Filter;
                if (s.TargetFid is int keyTarget && keys.Moved.TryGetValue(keyTarget, out var standInTarget))
                    s.TargetFid = (int)standInTarget;   // s is this read's own copy of the settings
                criteriaFields = [.. childFields, .. keys.Lookups];
                childFieldsByFid = criteriaFields.Where(f => f.Fid.HasValue).ToDictionary(f => (long)f.Fid!.Value);
                criteriaLookupSources = lookupSources.Concat(keys.Sources).ToDictionary(kv => kv.Key, kv => kv.Value);
                // An encrypted key holds ciphertext, which SQL can't compare or aggregate: decrypted in memory instead.
                inMemory = inMemory || keys.Sources.Values.Any(key => SummaryEncryptionGuard.IsEncrypted(app, key));
            }
            // A condition on a looked-up User field resolves its picked user like one on the child's own.
            filter = await ResolveCriteriaValuesAsync(filter, SummaryLookupSources.WithSourceTypes(childFieldsByFid, criteriaLookupSources),
                PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc(app?.TimeZoneId), ct);
            var parentScope = new ParentFieldScope(table.Id, refFid, tableFieldsByFid) { ComputedValues = computedParentValues };
            // A Formula / child Summary target — or a lookup of one ("Dept - Min of Salary") — has no column: it is
            // worked out per child record and its values aggregated in memory, as the type that field returns.
            var formulaTarget = s.TargetFid is int formulaFid && childFieldsByFid.TryGetValue(formulaFid, out var tf)
                && (SummaryComputedTargets.IsComputedTarget(tf) || SummaryLookupSources.ReadsComputedSource(tf, lookupSources)) ? tf : null;
            var agg = inMemory
                ? await AggregateInMemoryAsync(app, table, tableFields, childTable, criteriaFields, criteriaLookupSources, function, refFid, s, sortFid, parentKeyValues, filter, computedParentValues,
                    otherReads.GetValueOrDefault((childId, refFid)), ct)
                : await TryAggregateChildSummaryViaAiSearchAsync(childTable, criteriaFields, childFieldsByFid, refFid, function, s, parentKeyValues, filter, ct)
                    is { } aiAgg
                ? aiAgg
                : formulaTarget is not null
                ? await AggregateFormulaAsync(app, childTable, childFields, childFieldsByFid, lookupSources, formulaTarget,
                    SummaryLookupSources.ComputedValueKind(formulaTarget, lookupSources) ?? SummaryComputedTargets.ResultKind(formulaTarget),
                    function, refFid, s, parentKeyValues, filter, parentScope, ct)
                : function == SummaryFunctions.CombinedText && s.TargetFid is int targetFid
                ? await CombineTextAsync(app, childTable, criteriaFields, childFieldsByFid, criteriaLookupSources, refFid, targetFid, s, parentKeyValues, filter, parentScope, ct)
                : await _recordRepo.AggregateByReferenceAsync(childTable, refFid, function, s.TargetFid, parentKeyValues, filter,
                    s.TargetSubField, childFieldsByFid, parentScope, ct);

            // Match results to parents by value, not by boxed type: a reference that was converted
            // from a Number field is a DECIMAL column, so its keys come back as 42.0000m while the
            // parent row Ids here are 42L — and a decimal never equals a long as an object key.
            var aggByKey = new Dictionary<string, object?>();
            foreach (var (key, value) in agg)
                if (NormalizeParentKey(key) is { } k) aggByKey[k] = value;

            var isCount = function is SummaryFunctions.Count or SummaryFunctions.DistinctCount;
            var isExists = function == SummaryFunctions.Exists;
            for (var i = 0; i < rows.Count; i++)
            {
                // No matching children: Count/DistinctCount → 0, Exists → false, others → null.
                if (NormalizeParentKey(aggKeys[i]) is { } key && aggByKey.TryGetValue(key, out var v)) maps[i][field.Fid!.Value] = v;
                else maps[i][field.Fid!.Value] = isCount ? 0 : isExists ? false : null;
            }
        }
        Lap();
    }

    /// <summary>A parent key's canonical text — numbers by value (42L, 42.0000m → "42"), anything
    /// else as its trimmed text — so keys of different CLR types still match.</summary>
    internal static string? NormalizeParentKey(object? key) => key switch
    {
        null => null,
        decimal or double or float or long or int or short or byte =>
            Convert.ToDecimal(key, System.Globalization.CultureInfo.InvariantCulture)
                .ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture),
        _ => Convert.ToString(key, System.Globalization.CultureInfo.InvariantCulture)?.Trim(),
    };

    /// <summary>The app (encryption flag + display formatting), loaded once per app per projector
    /// (scoped per request); one scope — e.g. a pipeline copy — can project more than one app.</summary>
    private async Task<App> GetAppAsync(long appId, CancellationToken ct)
    {
        if (!_apps.TryGetValue(appId, out var app))
        {
            app = await _appRepo.GetByIdAsync(appId, ct);
            _apps[appId] = app;
        }
        return app;
    }

    /// <summary>
    /// A summary over a child Formula field: the formula has no column, so the matching children are
    /// fetched, the formula is evaluated on each (with its lookups/summaries as seed, like a normal
    /// record read), and the values aggregated per parent in memory. Returns parentKey → value.
    /// </summary>
    /// <param name="resultKind">The kind of value the target holds (<see cref="SummaryComputedTargets.ResultKind"/>) —
    /// for a lookup of a Formula / Summary, that field's; null for one only Combined Text can show (a time, users …).</param>
    private async Task<IReadOnlyDictionary<object, object?>> AggregateFormulaAsync(
        App app, AppTable childTable, IReadOnlyList<AppField> childFields, IReadOnlyDictionary<long, AppField> childFieldsByFid,
        IReadOnlyDictionary<long, AppField> lookupSources, AppField target, string? resultKind, string function, int refFid,
        SummarySettings s, IReadOnlyCollection<object> parentKeyValues, FilterGroup? filter, ParentFieldScope parentScope, CancellationToken ct)
    {
        var rows = await TryListFilteredChildrenViaAiSearchAsync(childTable, childFields, childFieldsByFid, refFid, parentKeyValues, filter, ct)
            ?? await _recordRepo.ListRowsByReferenceAsync(childTable, childFields, refFid, parentKeyValues, filter, childFieldsByFid, parentScope, ct);
        var refCol = PhysicalNaming.ColumnName(refFid);
        return await AggregateFormulaRowsAsync(app, childTable, childFields, childFieldsByFid, lookupSources, target, resultKind, function, s, rows,
            row => row.TryGetValue(refCol, out var p) ? p : null, ct);
    }

    /// <summary>When a summary's Reference, optional filter, and optional target field are all stored in Azure AI Search
    /// (with zero pending outbox writes), queries AI Search directly for just those slots and aggregates per parent in memory,
    /// avoiding SQL queries on the child table.</summary>
    private async Task<IReadOnlyDictionary<object, object?>?> TryAggregateChildSummaryViaAiSearchAsync(
        AppTable childTable, IReadOnlyList<AppField> childFields, IReadOnlyDictionary<long, AppField> childFieldsByFid,
        int refFid, string function, SummarySettings s, IReadOnlyCollection<object> parentKeyValues, FilterGroup? filter, CancellationToken ct)
    {
        if (_searchService is null || !_searchService.UsesAzureAi(DataFeature.Summary) || _searchOutbox is null
            || parentKeyValues.Count == 0 || parentKeyValues.Count > _searchService.Limit(DataLimit.RelationshipMaxParents)
            || !string.IsNullOrWhiteSpace(s.TargetSubField)
            || HasParentFieldCondition(filter)
            || function is not (SummaryFunctions.Count or SummaryFunctions.DistinctCount or SummaryFunctions.Exists
                or SummaryFunctions.Sum or SummaryFunctions.Avg or SummaryFunctions.Min or SummaryFunctions.Max)
            || !childFieldsByFid.TryGetValue(refFid, out var refField)
            || !SearchSlotResolver.IsSearchEligible(refField))
            return null;

        var isWide = SearchSlotResolver.IsWideTable(childFields);
        var refSlot = SearchSlotResolver.ResolveSlotName(refField, childFields);
        if (!isWide && refSlot.StartsWith("f_", StringComparison.Ordinal)) return null;

        AppField? targetField = null;
        string? targetSlot = null;
        string? targetEffectiveType = null;
        string? resultKind = null;
        if (s.TargetFid is int targetFid)
        {
            if (!childFieldsByFid.TryGetValue(targetFid, out targetField)) return null;
            var slotMap = SearchSlotResolver.BuildSlotMap(childFields);
            if (!AiSearchRecordHydrator.CanHydrate(targetField, slotMap, isWide, out targetSlot, out targetEffectiveType, out _))
                return null;

            resultKind = SummaryComputedTargets.ResultKind(targetField) ?? SummaryComputedTargets.KindOfValueType(targetEffectiveType);
            if (function is SummaryFunctions.Sum or SummaryFunctions.Avg && resultKind is not "Number") return null;
            if (function is SummaryFunctions.Min or SummaryFunctions.Max && resultKind is not ("Number" or "Date" or "DateTime")) return null;
        }
        else if (function is SummaryFunctions.DistinctCount or SummaryFunctions.Sum or SummaryFunctions.Avg or SummaryFunctions.Min or SummaryFunctions.Max)
        {
            return null;
        }

        string? filterOdata = null;
        if (filter is not null)
        {
            if (!ODataFilterBuilder.CanExpress(filter, childFields)) return null;
            filterOdata = ODataFilterBuilder.Build(filter, childFields);
            if (string.IsNullOrWhiteSpace(filterOdata)) return null;
        }

        try
        {
            var pending = await _searchOutbox.ListPendingRecordsAsync(childTable.Id, 1, ct);
            if (pending is null || pending.Count > 0 || !await _searchService.IsHealthyAsync(ct)) return null;

            var parentFilter = BuildAiParentFilter(refField, refSlot, parentKeyValues);
            if (parentFilter is null) return null;

            var combinedOdata = filterOdata is null
                ? parentFilter
                : $"{parentFilter} and ({filterOdata})";
            var selectSlots = targetSlot is null ? new[] { refSlot } : new[] { refSlot, targetSlot };
            var targetIndex = isWide ? SearchSlotResolver.GetTableIndexName(childTable.Id) : null;

            var aiDocs = await _searchService.SearchDocumentsByFilterAsync(
                _queryContext.TenantId, childTable.Id, combinedOdata, selectSlots, _searchService.Limit(DataLimit.RelationshipMaxDocuments), targetIndex, ct);
            if (aiDocs is null) return null;

            var grouped = new Dictionary<string, List<object?>>(StringComparer.Ordinal);
            foreach (var doc in aiDocs)
            {
                if (!doc.Values.TryGetValue(refSlot, out var rawParent) || NormalizeParentKey(rawParent) is not { } pKey)
                    continue;
                if (!grouped.TryGetValue(pKey, out var list))
                {
                    list = [];
                    grouped[pKey] = list;
                }
                if (targetField is not null && targetSlot is not null)
                {
                    doc.Values.TryGetValue(targetSlot, out var rawVal);
                    list.Add(AiSearchRecordHydrator.ConvertSlotValue(targetField, targetEffectiveType!, rawVal));
                }
                else
                {
                    list.Add(1);
                }
            }

            var result = new Dictionary<object, object?>(grouped.Count);
            foreach (var (pKey, values) in grouped)
            {
                if (function == SummaryFunctions.Count)
                {
                    result[pKey] = targetField is null
                        ? values.Count
                        : values.Count(v => v is not null && !(v is string str && string.IsNullOrWhiteSpace(str)));
                }
                else if (function == SummaryFunctions.Exists)
                {
                    result[pKey] = targetField is null
                        ? values.Count > 0
                        : values.Any(v => v is not null && !(v is string str && string.IsNullOrWhiteSpace(str)));
                }
                else
                {
                    var v = SummaryComputedTargets.Aggregate(function, resultKind ?? "Text", values, null, null);
                    if (v is not null || function == SummaryFunctions.DistinctCount)
                        result[pKey] = v;
                }
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "[RelationalProjector] AI Search child summary fallback to SQL for table {TableId}", childTable.Id);
            return null;
        }
    }

    private static string? BuildAiParentFilter(AppField refField, string refSlot, IReadOnlyCollection<object> parentKeyValues)
    {
        var refIsNumeric = SearchSlotResolver.IsNumeric(SearchSlotResolver.SlotTypeCode(refField));
        var parentClauses = new List<string>(parentKeyValues.Count);
        foreach (var pk in parentKeyValues)
        {
            if (NormalizeParentKey(pk) is not { } k) return null;
            if (refIsNumeric)
            {
                if (!long.TryParse(k, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var idVal))
                    return null;
                parentClauses.Add($"{refSlot} eq {idVal}");
            }
            else
            {
                parentClauses.Add($"{refSlot} eq '{k.Replace("'", "''", StringComparison.Ordinal)}'");
            }
        }
        return parentClauses.Count == 0 ? null : $"({string.Join(" or ", parentClauses)})";
    }

    /// <summary>When a summary has a child filter whose fields and Reference column are all in Azure AI Search (and the child table's
    /// index has no pending outbox writes), queries AI Search first and hydrates/fetches only missing child columns by PublicId.</summary>
    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>?> TryListFilteredChildrenViaAiSearchAsync(
        AppTable childTable, IReadOnlyList<AppField> childFields, IReadOnlyDictionary<long, AppField> childFieldsByFid,
        int refFid, IReadOnlyCollection<object> parentKeyValues, FilterGroup? filter, CancellationToken ct)
    {
        if (_searchService is null || !_searchService.UsesAzureAi(DataFeature.Summary) || _searchOutbox is null
            || filter is null || parentKeyValues.Count == 0 || parentKeyValues.Count > _searchService.Limit(DataLimit.RelationshipMaxParents)
            || HasParentFieldCondition(filter)
            || !childFieldsByFid.TryGetValue(refFid, out var refField)
            || !SearchSlotResolver.IsSearchEligible(refField))
            return null;

        var isWide = SearchSlotResolver.IsWideTable(childFields);
        var refSlot = SearchSlotResolver.ResolveSlotName(refField, childFields);
        if (!isWide && refSlot.StartsWith("f_", StringComparison.Ordinal)) return null;
        if (!ODataFilterBuilder.CanExpress(filter, childFields)) return null;

        var filterOdata = ODataFilterBuilder.Build(filter, childFields);
        if (string.IsNullOrWhiteSpace(filterOdata)) return null;

        try
        {
            var pending = await _searchOutbox.ListPendingRecordsAsync(childTable.Id, 1, ct);
            if (pending is null || pending.Count > 0 || !await _searchService.IsHealthyAsync(ct)) return null;

            var parentFilter = BuildAiParentFilter(refField, refSlot, parentKeyValues);
            if (parentFilter is null) return null;

            var combinedOdata = $"{parentFilter} and ({filterOdata})";
            var targetIndex = isWide ? SearchSlotResolver.GetTableIndexName(childTable.Id) : null;

            // Fast path: hydrate child fields directly from AI Search documents and query SQL only for missing columns.
            var plan = AiSearchRecordHydrator.Plan(childFields, childFields, needRecordIdForRemainingProjections: true, needAuditColumns: false);
            if (plan.AiFields.Count > 0)
            {
                var aiDocs = await _searchService.SearchDocumentsByFilterAsync(
                    _queryContext.TenantId, childTable.Id, combinedOdata, plan.SelectSlots, _searchService.Limit(DataLimit.RelationshipMaxDocuments), targetIndex, ct);
                if (aiDocs is not null)
                {
                    if (aiDocs.Count == 0) return [];
                    var docIds = aiDocs.Select(d => d.PublicId).ToList();
                    var partialSql = plan.NeedsSqlFetch
                        ? await _recordRepo.ListColumnsByPublicIdsAsync(childTable, plan.MissingSqlFields, docIds,
                            includeRecordId: plan.NeedSqlRecordId, includeAuditColumns: false, ct)
                        : null;
                    var (hydratedRows, _) = AiSearchRecordHydrator.BuildRows(plan, aiDocs, partialSql);
                    return hydratedRows;
                }
            }

            var (aiIds, aiTotal) = await _searchService.SearchRecordsByFilterPagedAsync(
                _queryContext.TenantId, childTable.Id, combinedOdata, 1, _searchService.Limit(DataLimit.RelationshipMaxDocuments), targetIndex, ct);
            if (aiTotal == 0) return [];

            IReadOnlyList<Guid> matchedIds;
            if (aiTotal <= aiIds.Count)
            {
                matchedIds = aiIds;
            }
            else if (aiTotal <= InMemoryReadLimit.Rows)
            {
                var streamed = new List<Guid>((int)aiTotal);
                await foreach (var p in _searchService.SearchRecordIdsByFilterPagedAsync(_queryContext.TenantId, childTable.Id, combinedOdata, null, targetIndex, ct))
                {
                    streamed.AddRange(p.Ids);
                    if (streamed.Count >= InMemoryReadLimit.Rows) break;
                }
                if (streamed.Count < aiTotal) return null;
                matchedIds = streamed;
            }
            else
            {
                return null;
            }

            return plan.AiFields.Count > 0 && plan.MissingSqlFields.Count < childFields.Count
                ? await _recordRepo.ListColumnsByPublicIdsAsync(childTable, childFields, matchedIds, ct: ct)
                : await _recordRepo.ListByPublicIdsAsync(childTable, childFields, matchedIds, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "[RelationalProjector] AI Search child subquery fallback to SQL for table {TableId}", childTable.Id);
            return null;
        }
    }

    /// <summary>The part of a formula summary after the matching children are in hand: evaluate the formula on
    /// each row (lookups/summaries as seed), sort, group by <paramref name="keyOf"/> (the parent a row belongs to,
    /// null = none) and aggregate — Combined Text in the value's display format. Shared by the SQL path and the
    /// encrypted in-memory path.</summary>
    /// <param name="resultKind">As for <see cref="AggregateFormulaAsync"/>.</param>
    private async Task<IReadOnlyDictionary<object, object?>> AggregateFormulaRowsAsync(
        App app, AppTable childTable, IReadOnlyList<AppField> childFields, IReadOnlyDictionary<long, AppField> childFieldsByFid,
        IReadOnlyDictionary<long, AppField> lookupSources, AppField target, string? resultKind, string function, SummarySettings s,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, Func<IReadOnlyDictionary<string, object?>, object?> keyOf, CancellationToken ct)
    {
        var result = new Dictionary<object, object?>();
        var combinedText = function == SummaryFunctions.CombinedText;
        if ((resultKind is null && !combinedText) || target.Fid is not int targetFid || rows.Count == 0) return result;

        // Only the target and what it reads — not every Lookup / Summary / Formula of the child table.
        var projected = FieldsComputing(childFields, new HashSet<long> { targetFid });
        IReadOnlyList<IReadOnlyDictionary<long, object?>>? seed = null;
        if (_formulaSummaryDepth < MaxFormulaSummaryDepth)
        {
            _formulaSummaryDepth++;
            try { seed = await ProjectAsync(childTable, projected, rows, ct); }
            finally { _formulaSummaryDepth--; }
        }
        var computed = _formulaProjector.Project(projected, rows, seed, childTable);

        var options = function == SummaryFunctions.CombinedText ? CombinedTextOptions.From(s) : null;
        var sortCol = options?.SortFid is int sortFid && childFieldsByFid.TryGetValue(sortFid, out var sortField) && !SummaryLookupSources.IsLookup(sortField)
            ? sortField.IsSystem ? SystemColumn(sortFid) : PhysicalNaming.ColumnName(sortFid)
            : null;

        var indexes = Enumerable.Range(0, rows.Count);
        if (sortCol is not null)
        {
            var key = (int i) => rows[i].TryGetValue(sortCol, out var v) ? v : null;
            indexes = options!.SortDescending
                ? indexes.OrderByDescending(key, Comparer<object?>.Default)
                : indexes.OrderBy(key, Comparer<object?>.Default);
        }
        else if (options is { SortDescending: true })
            indexes = indexes.Reverse();   // record order: newest first

        // Combined Text shows each value as its field would: the type it returns, in that field's display format — a
        // lookup's as the field it pulls down.
        Func<object?, string?>? toText = null;
        if (combinedText)
        {
            var valueType = SummaryComputedTargets.CombinedTextValueType(target, lookupSources) ?? "Text";
            var displaySettings = SummaryLookupSources.IsLookup(target) && lookupSources.GetValueOrDefault(targetFid) is { } source
                ? source.Settings
                : target.Settings;
            toText = await DisplayFormatAsync(app, valueType, displaySettings, computed.Select(c => c.GetValueOrDefault(targetFid)), ct);
        }

        foreach (var group in indexes.Where(i => keyOf(rows[i]) is not null).GroupBy(i => keyOf(rows[i])!))
        {
            var values = group.Select(i => computed[i].GetValueOrDefault(targetFid)).ToList();
            var value = SummaryComputedTargets.Aggregate(function, resultKind ?? "Text", values, options, toText);
            if (value is not null) result[group.Key] = value;
        }
        return result;
    }

    /// <summary>Renders a value as Combined Text shows it: <paramref name="typeCode"/>'s display format (the app's
    /// Formatting + <paramref name="settings"/>, the field's own Behavior Settings) — users by name, looked up once for
    /// all of <paramref name="values"/>.</summary>
    private async Task<Func<object?, string?>> DisplayFormatAsync(
        App app, string typeCode, string? settings, IEnumerable<object?> values, CancellationToken ct)
    {
        if (!_appFormatting.TryGetValue(app.Id, out var appFormatting))
        {
            appFormatting = DisplayValueFormatter.ParseAppFormatting(app.Formatting);
            _appFormatting[app.Id] = appFormatting;
        }
        IReadOnlyDictionary<long, string>? userNames = null;
        if (typeCode is "User" or "MultiUser")
        {
            var ids = values.SelectMany(v => DisplayValueFormatter.UserIds(v, typeCode)).Distinct().ToList();
            if (ids.Count > 0) userNames = await _userRepo.GetNamesByIdsAsync(ids, ct);
        }
        var zone = PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc(app.TimeZoneId);
        return v => DisplayValueFormatter.Format(v, typeCode, settings, appFormatting, userNames: userNames, zone: zone);
    }

    /// <summary>Decrypted child rows by (child table, reference Fid), loaded once per projector (scoped per request) so
    /// several summaries over the same children share one read — with the parent keys they were read for (null: the
    /// whole table) and the fields whose columns were read. Only rows read for every parent and every column a later
    /// summary asks about can answer it.</summary>
    private readonly Dictionary<(long TableId, int RefFid), (IReadOnlySet<string>? Keys, IReadOnlySet<long> Fids, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows)> _decryptedChildRows = new();

    /// <summary>A summary over encrypted data: SQL can't match or aggregate ciphertext, so the children of the page's
    /// parents are decrypted and aggregated here (<see cref="EncryptedSummaryAggregator"/>). Returns parentKey → value.</summary>
    private async Task<IReadOnlyDictionary<object, object?>> AggregateInMemoryAsync(
        App app, AppTable parentTable, IReadOnlyList<AppField>? parentFields, AppTable childTable,
        IReadOnlyList<AppField> childFields, IReadOnlyDictionary<long, AppField> lookupSources,
        string function, int refFid, SummarySettings s, int? sortFid, IReadOnlyCollection<object> parentKeyValues,
        FilterGroup? filter, IReadOnlyDictionary<long, IReadOnlyDictionary<long, object?>>? computedParentValues,
        IReadOnlyCollection<long>? alsoReadForOtherSummaries, CancellationToken ct)
    {
        var parentKeys = parentKeyValues.Select(NormalizeParentKey).OfType<string>().ToHashSet();
        var readFids = new List<long>();
        if (s.TargetFid.HasValue) readFids.Add(s.TargetFid.Value);
        if (sortFid.HasValue) readFids.Add(sortFid.Value);
        readFids.AddRange(SummaryEncryptionGuard.ConditionFieldIds(filter));

        // The columns the other summaries of this read ask of the same children are decrypted now, in the same pass — unless that
        // would widen the read a lot (a summary that reads a formula makes it every column), then each keeps its own narrow read.
        var ownColumns = ChildFieldsRead(childFields, lookupSources, refFid, readFids);
        var columnsToRead = ownColumns;
        if (alsoReadForOtherSummaries is { Count: > 0 })
        {
            var union = ChildFieldsRead(childFields, lookupSources, refFid, readFids.Concat(alsoReadForOtherSummaries).Distinct().ToList());
            if (union.Count <= ownColumns.Count + 8) columnsToRead = union;
        }
        var childRows = await DecryptedChildRowsAsync(app, childTable, childFields, columnsToRead, refFid, parentKeyValues, parentKeys, ct);

        var tableFields = childFields;
        (childRows, childFields) = await ResolveLookupValuesAsync(childRows, childFields, lookupSources, readFids, ct);

        // Criteria or a sort that read a Formula/Summary — or a lookup of one: evaluate it on every child record first (the
        // same projection a record read does), so the value can be compared and sorted like a stored one.
        var conditionFids = SummaryEncryptionGuard.ConditionFieldIds(filter).Concat(sortFid.HasValue ? new long[] { sortFid.Value } : []).ToList();
        if (SummaryEncryptionGuard.ReadsComputed(tableFields, sortFid, filter, lookupSources))
        {
            // Only the compared and sorted fields and what they read.
            var projected = FieldsComputing(tableFields, conditionFids.ToHashSet());
            IReadOnlyList<IReadOnlyDictionary<long, object?>>? seed = null;
            if (_formulaSummaryDepth < MaxFormulaSummaryDepth)
            {
                _formulaSummaryDepth++;
                try { seed = await ProjectAsync(childTable, projected, childRows, ct); }
                finally { _formulaSummaryDepth--; }
            }
            var computedValues = _formulaProjector.Project(projected, childRows, seed, childTable);
            (childRows, childFields) = EncryptedRowFilter.WithComputedValues(childRows, childFields, computedValues, conditionFids, lookupSources);
        }

        // A Reference holds the parent's Record ID#: judged as the number it is (12 = 12.0000, 9 < 10), as SQL does,
        // not as text.
        childFields = childFields.Select(f => f.TypeCode == nameof(Domain.Enums.FieldTypeCode.Reference)
            ? new AppField { Id = f.Id, Fid = f.Fid, Name = f.Name, Label = f.Label, IsSystem = f.IsSystem, TypeCode = "Number" }
            : f).ToList();

        // Criteria that compare a child field to a field of its own parent (e.g. "Due is on or after the
        // parent's Start Date"): the parent's value, decrypted, stands in for it - one criteria tree per parent.
        // Only the page's parents are read: the parent key is the parent's Record ID#.
        Func<string, FilterGroup?>? filterFor = null;
        if (HasParentFieldCondition(filter) && parentFields is not null)
        {
            // Only the parent fields the criteria compare to: every parent of the page is read and decrypted for this summary, and the
            // table can hold hundreds of fields (Clients: 378, for each of 15,000 parents, once per summary).
            var comparedParentFids = SummaryEncryptionGuard.ParentConditionFieldIds(filter).ToHashSet();
            var comparedParentFields = parentFields.Where(f => f.Fid is int pf && comparedParentFids.Contains(pf)).ToList();
            var parentRows = await _recordRepo.GetRowsByIdsAsync(parentTable, comparedParentFields, RowIds(parentKeyValues), ct);
            var parentById = new Dictionary<string, IReadOnlyDictionary<string, object?>>();
            foreach (var r in parentRows.Values)
                if (r.TryGetValue("Id", out var pid) && EncryptedSummaryAggregator.NormalizeKey(pid) is { } pk) parentById[pk] = r;
            var parentFieldsByFid = parentFields.Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
            var perParent = new Dictionary<string, FilterGroup?>();
            filterFor = key =>
            {
                if (!perParent.TryGetValue(key, out var resolvedFilter))
                    perParent[key] = resolvedFilter = ResolveParentFieldConditions(filter!, parentById.GetValueOrDefault(key),
                        parentFieldsByFid, long.TryParse(key, out var parentId) ? parentId : null, computedParentValues);
                return resolvedFilter;
            };
        }

        // A Formula (or a child's own Summary) has no column: evaluate it on the matching decrypted rows,
        // exactly as the SQL path does on the rows it fetched, then aggregate per parent.
        if (tableFields.FirstOrDefault(f => f.Fid == s.TargetFid) is { } computedTarget
            && (SummaryComputedTargets.IsComputedTarget(computedTarget) || SummaryLookupSources.ReadsComputedSource(computedTarget, lookupSources)))
        {
            var matched = EncryptedSummaryAggregator.MatchingRows(childRows, childFields, refFid, parentKeys, filterFor ?? (_ => filter));
            var keyByRow = new Dictionary<IReadOnlyDictionary<string, object?>, string>(ReferenceEqualityComparer.Instance);
            foreach (var (key, row) in matched) keyByRow[row] = key;
            var fieldsByFid = tableFields.Where(f => f.Fid.HasValue).ToDictionary(f => (long)f.Fid!.Value);
            return await AggregateFormulaRowsAsync(app, childTable, tableFields, fieldsByFid, lookupSources, computedTarget,
                SummaryLookupSources.ComputedValueKind(computedTarget, lookupSources) ?? SummaryComputedTargets.ResultKind(computedTarget), function, s,
                matched.Select(m => m.Row).ToList(), row => keyByRow.GetValueOrDefault(row), ct);
        }

        var options = function == SummaryFunctions.CombinedText ? CombinedTextOptions.From(s) : null;

        Func<object?, string?> format = v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        if (function == SummaryFunctions.CombinedText)
        {
            // Each value in its field's display format — a looked-up one's as the field it pulls down (its type and
            // settings came along with the value).
            var target = childFields.FirstOrDefault(f => f.Fid == s.TargetFid);
            // A Reference was retyped as a Number above, for comparing; it still shows as the Record ID# it holds.
            var shownAs = tableFields.FirstOrDefault(f => f.Fid == s.TargetFid)?.TypeCode == nameof(Domain.Enums.FieldTypeCode.Reference)
                ? nameof(Domain.Enums.FieldTypeCode.Reference)
                : target?.TypeCode;
            var typeCode = string.IsNullOrWhiteSpace(s.TargetSubField) ? shownAs ?? s.TargetTypeCode ?? "Text" : "Text";
            var settings = string.IsNullOrWhiteSpace(s.TargetSubField) ? target?.Settings : null;
            var targetColumn = target is null ? null : EncryptedRowFilter.Column(target);
            format = await DisplayFormatAsync(app, typeCode, settings,
                targetColumn is null ? [] : childRows.Select(r => r.GetValueOrDefault(targetColumn)), ct);
        }

        return EncryptedSummaryAggregator.Aggregate(
            childRows, childFields, function, refFid, s.TargetFid, s.TargetSubField, parentKeys, filter, options, format, filterFor);
    }

    /// <summary>The decrypted child rows an in-memory summary reads: only the children of <paramref name="parentKeys"/>,
    /// and only the columns of <paramref name="fields"/> (see <see cref="ChildFieldsRead"/>) — each read column of each
    /// child is decrypted. The reference column is never encrypted (a plain Record ID#, see
    /// PhysicalNaming.IsEncryptionExemptTypeCode), so SQL still picks the children out by it; only the criteria are judged
    /// in memory. A reference marked encrypted (<see cref="SummaryEncryptionGuard.IsEncrypted"/>) can't be matched in SQL,
    /// so the whole table is read for it.</summary>
    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> DecryptedChildRowsAsync(
        App app, AppTable childTable, IReadOnlyList<AppField> childFields, IReadOnlyList<AppField> fields, int refFid,
        IReadOnlyCollection<object> parentKeyValues, IReadOnlySet<string> parentKeys, CancellationToken ct)
    {
        var cacheKey = (childTable.Id, refFid);
        // Only fields with a column: a lookup (one standing in for a Reference's key too) has none to read.
        var fids = fields.Where(f => f.Fid.HasValue && !PhysicalNaming.IsComputedTypeCode(f.TypeCode)).Select(f => (long)f.Fid!.Value).ToHashSet();
        if (_decryptedChildRows.TryGetValue(cacheKey, out var cached))
        {
            if ((cached.Keys is null || cached.Keys.IsSupersetOf(parentKeys)) && cached.Fids.IsSupersetOf(fids))
                return cached.Rows;
            // Read again with the columns already read as well, so the summaries that used them can still share the rows.
            fids.UnionWith(cached.Fids);
        }
        var columns = childFields.Where(f => f.Fid is int fid && fids.Contains(fid)).ToList();

        var reference = childFields.FirstOrDefault(f => f.Fid == refFid);
        (IReadOnlySet<string>? Keys, IReadOnlySet<long> Fids, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows) read =
            reference is null
                // No reference column: no child row can belong to a parent (it wouldn't be read into the row either).
                ? (null, fids, [])
                : SummaryEncryptionGuard.IsEncrypted(app, reference)
                ? (null, fids, await _recordRepo.ListAllRowsDecryptedAsync(childTable, columns, ct))
                : (parentKeys, fids, await _recordRepo.ListRowsByReferenceAsync(childTable, columns, refFid, parentKeyValues, null, ct: ct));
        _decryptedChildRows[cacheKey] = read;
        return read.Rows;
    }

    /// <summary>The child fields whose columns an in-memory summary reads (and decrypts): the reference, the target, the
    /// Combined Text sort, the criteria fields and the reference each lookup among them pulls its value through — not every
    /// column of the child table, each of which is decrypted for every child of the page's parents. All of them when it
    /// reads a Formula / Summary, or a lookup of one, which is worked out per child record from whatever fields it reads.</summary>
    private IReadOnlyList<AppField> ChildFieldsRead(
        IReadOnlyList<AppField> childFields, IReadOnlyDictionary<long, AppField> lookupSources, int refFid, IEnumerable<long> readFids)
    {
        var read = new HashSet<long> { refFid };
        var formulas = new List<long>();
        foreach (var fid in readFids)
        {
            if (childFields.FirstOrDefault(f => f.Fid == fid) is not { } field) continue;
            if (SummaryLookupSources.IsLookup(field))
            {
                if (SummaryLookupSources.ReadsComputedSource(field, lookupSources)) return childFields;
                if (SummaryLookupSources.Settings(field)?.ReferenceFid is int lookupRefFid) read.Add(lookupRefFid);
            }
            else if (SummaryComputedTargets.IsFormula(field)) formulas.Add(fid);
            else if (PhysicalNaming.IsComputedTypeCode(field.TypeCode)) { /* a child Summary is worked out from the child's Id, always read */ }
            read.Add(fid);
        }
        // A formula the criteria / target read: only the columns it reads (transitively), never every column of a table that can
        // have millions of rows and hundreds of encrypted columns. Unknown dependencies: read everything, as before.
        if (formulas.Count > 0)
        {
            var deps = _formulaProjector.GetFormulaDependencies(childFields, formulas);
            if (deps is null) return childFields;
            read.UnionWith(deps);
            // A lookup the formula reads needs its reference column on the row.
            foreach (var dep in childFields.Where(f => f.Fid is int d && deps.Contains(d) && SummaryLookupSources.IsLookup(f)))
            {
                if (SummaryLookupSources.ReadsComputedSource(dep, lookupSources)) return childFields;
                if (SummaryLookupSources.Settings(dep)?.ReferenceFid is int depRef) read.Add(depRef);
            }
        }
        return childFields.Where(f => f.Fid is int fid && read.Contains(fid)).ToList();
    }

    /// <summary>The row Ids among <paramref name="keys"/> — as rows and decrypted text hold them (42L, 42.0000m, "42").</summary>
    private static HashSet<long> RowIds(IEnumerable<object?> keys) =>
        keys.Select(EncryptedSummaryAggregator.NormalizeKey)
            .Select(k => long.TryParse(k, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : (long?)null)
            .OfType<long>()
            .ToHashSet();

    /// <summary>The criteria with each "the value in the parent's field" comparison replaced by that parent's
    /// (decrypted) value as a literal — for a parent Lookup / Summary / Formula, the value worked out for it
    /// (<paramref name="computedValues"/>). A parent with no value (or no such field) can match nothing, like in SQL.</summary>
    private static FilterGroup ResolveParentFieldConditions(
        FilterGroup group, IReadOnlyDictionary<string, object?>? parentRow, IReadOnlyDictionary<long, AppField> parentFieldsByFid,
        long? parentId, IReadOnlyDictionary<long, IReadOnlyDictionary<long, object?>>? computedValues)
    {
        var nodes = new List<FilterNode>();
        foreach (var node in group.Nodes)
        {
            if (node.Condition is { } c && ParentFieldScope.IsParentFieldMode(c.ValueMode))
            {
                object? raw = null;
                if (c.ValueFieldId is long pf && parentFieldsByFid.TryGetValue(pf, out var parentField))
                {
                    if (PhysicalNaming.IsComputedTypeCode(parentField.TypeCode) || computedValues?.ContainsKey(pf) == true)
                        raw = parentId is long id ? computedValues?.GetValueOrDefault(pf)?.GetValueOrDefault(id) : null;
                    else
                        parentRow?.TryGetValue(EncryptedRowFilter.Column(parentField), out raw);
                }
                var text = raw switch
                {
                    null or DBNull => null,
                    DateTime d => d.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                    _ => Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture),
                };
                nodes.Add(new FilterNode
                {
                    Condition = string.IsNullOrWhiteSpace(text)
                        ? new FilterCondition { FieldId = 3, Operator = "eq", Value = "-1" }   // Record ID# is never negative
                        : new FilterCondition { FieldId = c.FieldId, Operator = c.Operator, Value = text, SubField = c.SubField, ValueMode = "literal" },
                });
            }
            else if (node.Group is { } sub)
                nodes.Add(new FilterNode { Group = ResolveParentFieldConditions(sub, parentRow, parentFieldsByFid, parentId, computedValues) });
            else
                nodes.Add(node);
        }
        return new FilterGroup { Logic = group.Logic, Nodes = nodes };
    }

    /// <summary>A lookup has no column, so for the lookups the summary reads (target, sort, criteria) its
    /// value is put into a copy of each child row under the lookup's own column: the source rows the children
    /// reference are decrypted and the value is taken through the child's reference to it. Those lookups are also
    /// replaced, in the returned field list, by a field of their source's type, so they are compared,
    /// summed and formatted as that type. Everything else is returned as it came — a lookup of a Formula / Summary too:
    /// its source has no column to read, so it's worked out per record with the formulas (EncryptedRowFilter.WithComputedValues).</summary>
    private async Task<(IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows, IReadOnlyList<AppField> Fields)> ResolveLookupValuesAsync(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, IReadOnlyList<AppField> childFields,
        IReadOnlyDictionary<long, AppField> lookupSources, IEnumerable<long> readFids, CancellationToken ct)
    {
        var lookups = readFids.Distinct()
            .Select(fid => childFields.FirstOrDefault(f => f.Fid == fid))
            .Where(f => f is not null && SummaryLookupSources.IsLookup(f) && lookupSources.ContainsKey(f.Fid!.Value)
                && !SummaryLookupSources.ReadsComputedSource(f, lookupSources))
            .Select(f => f!).ToList();

        var resultRows = rows;
        var resultFields = childFields;
        foreach (var lookup in lookups)
        {
            var settings = SummaryLookupSources.Settings(lookup);
            if (settings is not { SourceTableId: long sourceTableId, ReferenceFid: int lookupRefFid } || !lookupSources.TryGetValue(lookup.Fid!.Value, out var source))
                continue;

            var sourceTable = await _tableRepo.GetByIdAsync(sourceTableId, ct);
            var sourceFields = await _fieldRepo.ListByTableAsync(sourceTableId, ct);
            var refCol = PhysicalNaming.ColumnName(lookupRefFid);
            // A lookup through an unlinked reference has no source rows: its column holds plain data, not parent row Ids.
            var sourceIds = ReferenceLinkState.IsUnlinked(childFields, lookupRefFid)
                ? []
                : RowIds(resultRows.Select(r => r.GetValueOrDefault(refCol)));
            IReadOnlyList<IReadOnlyDictionary<string, object?>> sourceRows = sourceIds.Count == 0
                ? []
                : (await _recordRepo.GetRowsByIdsAsync(sourceTable, sourceFields, sourceIds, ct)).Values.ToList();
            (resultRows, resultFields) = EncryptedRowFilter.WithLookupValue(resultRows, resultFields, lookup, settings, source, sourceRows);
        }
        return (resultRows, resultFields);
    }

    /// <summary>A system field's own column (Record ID#, Date Created, …), by its Fid.</summary>
    private static string SystemColumn(int fid) => fid switch
    {
        1 => "CreatedOn", 2 => "ModifiedOn", 4 => "CreatedBy", 5 => "ModifiedBy", _ => "Id",
    };

    /// <summary>
    /// Combined Text: each child value is rendered with its field's display format (the app's
    /// Formatting + the field's own Behavior Settings — "$1,200.00", "09-23-2026", "2 hrs"), blanks
    /// dropped, then joined with the delimiter. Distinct compares the displayed text, so values that
    /// differ only in storage (100 vs 100.0000) still collapse. Returns parentKey → text; parents
    /// with nothing to show are absent (→ null).
    /// </summary>
    private async Task<IReadOnlyDictionary<object, object?>> CombineTextAsync(
        App app, AppTable childTable, IReadOnlyList<AppField> childFields, IReadOnlyDictionary<long, AppField> childFieldsByFid,
        IReadOnlyDictionary<long, AppField> lookupSources, int refFid, int targetFid, SummarySettings s, IReadOnlyCollection<object> parentKeyValues, FilterGroup? filter,
        ParentFieldScope parentScope, CancellationToken ct)
    {
        var options = CombinedTextOptions.From(s);
        var rows = await _recordRepo.ListValuesByReferenceAsync(childTable, refFid, targetFid, s.TargetSubField,
            parentKeyValues, filter, options.SortFid, options.SortDescending, childFieldsByFid, parentScope, ct);
        if (rows.Count == 0) return new Dictionary<object, object?>();

        // An Address sub-key is plain text; otherwise format as the target field currently is — a
        // lookup as the parent field it pulls down (with that field's display settings).
        var target = childFields.FirstOrDefault(f => f.Fid == targetFid);
        if (target is not null && SummaryLookupSources.IsLookup(target))
            target = string.IsNullOrWhiteSpace(SummaryLookupSources.SourceSubField(target))
                ? SummaryLookupSources.ReadableSource(target, lookupSources)
                : null;   // an address part: plain text
        var typeCode = string.IsNullOrWhiteSpace(s.TargetSubField) ? target?.TypeCode ?? s.TargetTypeCode ?? "Text" : "Text";
        var format = await DisplayFormatAsync(app, typeCode, target?.Settings, rows.Select(r => r.Value), ct);

        var result = new Dictionary<object, object?>();
        foreach (var group in rows.GroupBy(r => r.ParentKey))
        {
            var texts = group
                .Select(r => format(r.Value))
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t!);
            if (options.DistinctValues) texts = texts.Distinct(StringComparer.Ordinal);
            var joined = string.Join(options.Delimiter, texts);
            if (joined.Length > 0) result[group.Key] = joined;
        }
        return result;
    }

    /// <summary>Pulls one JSON property out of a composite Address field's raw stored value
    /// (e.g. just the city). Returns null on any parse failure rather than throwing — malformed
    /// or legacy data shouldn't take down the whole record read.</summary>
    internal static object? ExtractJsonSubField(object? rawValue, string subField)
    {
        if (rawValue is not string json || string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(subField, out var prop) && prop.ValueKind != JsonValueKind.Null
                ? prop.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryGetLong(IReadOnlyDictionary<string, object?> row, string key, out long value)
    {
        value = 0;
        if (!row.TryGetValue(key, out var raw) || raw is null) return false;
        try { value = Convert.ToInt64(raw); return true; }
        catch { return long.TryParse(raw.ToString(), out value); }
    }

    /// <summary>Turns saved matching criteria into what the SQL compares, exactly as a report run
    /// does: a picked user's public id becomes the long id the column stores, and relative dates
    /// (today, N days ago, "is during the current week") become real dates — worked out on every
    /// read, so "this week" keeps moving. "is the current user" resolves to whoever is reading
    /// the summary (so two users can see different values); with no known user it matches nobody.</summary>
    private async Task<FilterGroup?> ResolveCriteriaValuesAsync(
        FilterGroup? filter, IReadOnlyDictionary<long, AppField> childFieldsByFid, TimeZoneInfo zone, CancellationToken ct)
    {
        if (filter is null) return null;
        var currentUserId = _queryContext.UserId > 0 ? _queryContext.UserId : -1;
        var resolved = await RunReportQueryHandler.ResolveUserFieldValuesAsync(
            filter, childFieldsByFid, currentUserId, _userIdsByPublicId, _userRepo, ct);
        return RunReportQueryHandler.ResolveDateValueModeConditions(resolved, zone, childFieldsByFid);
    }

    private static bool HasParentFieldCondition(FilterGroup? group) =>
        group is not null && group.Nodes.Any(n =>
            (n.Condition is { } c && ParentFieldScope.IsParentFieldMode(c.ValueMode)) || HasParentFieldCondition(n.Group));

    /// <summary>True when a "parentField" condition names a parent field that's gone or has no
    /// value to compare against (<see cref="ParentFieldScope.IsComparable"/>).</summary>
    internal static bool HasStaleParentFieldCondition(FilterGroup? group, IReadOnlyDictionary<long, AppField> parentFieldsByFid)
    {
        if (group is null) return false;
        foreach (var node in group.Nodes)
        {
            if (node.Condition is { } c && ParentFieldScope.IsParentFieldMode(c.ValueMode)
                && (c.ValueFieldId is not long parentFid
                    || !parentFieldsByFid.TryGetValue(parentFid, out var parentField)
                    || !ParentFieldScope.IsComparable(parentField)))
                return true;
            if (HasStaleParentFieldCondition(node.Group, parentFieldsByFid)) return true;
        }
        return false;
    }

    /// <summary>The parent Lookup / Summary / Formula fields the criteria compare to — the ones with no column, whose
    /// values must be worked out before the summary can be — and the parent References compared as the key they show
    /// (<paramref name="parentReferenceKeys"/>, see <see cref="ReferenceKeys"/>), whose column holds a Record ID# instead.</summary>
    internal static IReadOnlySet<long> ComputedParentFieldIds(FilterGroup? group, IReadOnlyDictionary<long, AppField> parentFieldsByFid,
        IReadOnlyDictionary<long, AppField>? parentReferenceKeys) =>
        SummaryEncryptionGuard.ParentConditionFieldIds(group)
            .Where(fid => parentFieldsByFid.TryGetValue(fid, out var f)
                && (PhysicalNaming.IsComputedTypeCode(f.TypeCode) || ReferenceKeys.ComparesAsKey(f, parentReferenceKeys)))
            .ToHashSet();

    /// <summary>Summaries (table Id, summary Fid) whose criteria's parent values are being worked out right now. Met again
    /// while that is going on, a summary depends on itself (its criteria compare to it, through a formula or another
    /// summary), so it is shown blank rather than recursing forever.</summary>
    private readonly HashSet<(long TableId, int SummaryFid)> _summariesComparingToParent = new();

    /// <summary>Summaries met again while their own parent values were being worked out — their values came out
    /// without them, so the outer one is shown blank too.</summary>
    private readonly HashSet<(long TableId, int SummaryFid)> _summariesDependingOnThemselves = new();

    /// <summary>The values of the given parent Lookup / Summary / Formula fields for the parents being summarized (field
    /// Fid → parent row Id → value), projected like a normal record read over just the fields they need. Null when
    /// <paramref name="summary"/> depends on itself (see <see cref="_summariesComparingToParent"/>).</summary>
    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, object?>>?> ParentComputedValuesAsync(
        AppTable table, AppField summary, IReadOnlyList<AppField> tableFields, IReadOnlyCollection<long> parentIds,
        IReadOnlySet<long> fids, CancellationToken ct)
    {
        var key = (table.Id, summary.Fid!.Value);
        if (!_summariesComparingToParent.Add(key))
        {
            _summariesDependingOnThemselves.Add(key);
            return null;
        }
        try
        {
            var fields = FieldsComputing(tableFields, fids);

            var rowsById = await _recordRepo.GetRowsByIdsAsync(table, fields, parentIds, ct);
            var ids = rowsById.Keys.ToList();
            var rows = ids.Select(id => rowsById[id]).ToList();
            var seed = await ProjectAsync(table, fields, rows, ct);
            var computed = _formulaProjector.Project(fields, rows, seed, table);

            var result = new Dictionary<long, IReadOnlyDictionary<long, object?>>();
            foreach (var fid in fids)
            {
                // A Reference's projected value is the key it shows; one showing Record ID# has none — its column is it.
                var byParent = new Dictionary<long, object?>();
                for (var i = 0; i < ids.Count; i++)
                    byParent[ids[i]] = computed[i].TryGetValue(fid, out var value) ? value : rows[i].GetValueOrDefault(PhysicalNaming.ColumnName((int)fid));
                result[fid] = byParent;
            }
            return _summariesDependingOnThemselves.Remove(key) ? null : result;
        }
        finally { _summariesComparingToParent.Remove(key); }
    }

    /// <summary>The fields to project for the values of <paramref name="fids"/>: the stored fields, those fields, and whatever
    /// their formulas read in turn — not every Lookup / Summary / Formula of the table, each of which costs a query (a Combined
    /// Text over an encrypted child decrypts every child record). All of them when a formula's reads can't be listed.</summary>
    private IReadOnlyList<AppField> FieldsComputing(IReadOnlyList<AppField> tableFields, IReadOnlySet<long> fids)
    {
        var formulaFids = tableFields.Where(f => f.Fid is int fid && fids.Contains(fid) && SummaryComputedTargets.IsFormula(f))
            .Select(f => (long)f.Fid!.Value).ToList();
        var formulaReads = formulaFids.Count > 0 ? _formulaProjector.GetFormulaDependencies(tableFields, formulaFids) : new HashSet<long>();
        return formulaReads is null
            ? tableFields
            : tableFields.Where(f => !PhysicalNaming.IsComputedTypeCode(f.TypeCode)
                || (f.Fid is int fid && (fids.Contains(fid) || formulaReads.Contains(fid)))).ToList();
    }

    private static FilterGroup? ParseFilter(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<FilterGroup>(json, FilterJsonOpts); }
        catch (JsonException) { return null; }
    }
}
