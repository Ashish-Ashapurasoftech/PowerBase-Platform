using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Fields.Versioning;
using PowerBase.Application.Search;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>The table and field a Report Link matches (and, optionally, the field on this table whose value is matched;
/// none = the record's Id). Needed only when the new type is Report Link.</summary>
public sealed record ReportLinkTargetDto(Guid TargetTablePublicId, int TargetFid, int? SourceFid);

public sealed record ChangeFieldTypeCommand(
    Guid TablePublicId, Guid FieldPublicId, string TargetTypeCode, string? CommitMessage, ReportLinkTargetDto? ReportLinkTarget = null);

/// <summary>
/// Changes a field's type (docs/field-type-conversion.md). Order matters:
///  1. load + check (matrix, blockers: system/key/encrypted/Summary) — nothing written if anything blocks;
///  2. dry run — decides Unique (duplicates turn it off) and SingleSelect choices before data moves;
///  3. one transaction: physical column conversion + the field's new FieldTypeId/Settings/Default/Unique;
///  4. dependents: Lookup/Summary stored source types follow the new type;
///  5. Unique index rebuilt, search index refreshed, audit logged, usage index refreshed.
/// Records are never deleted; values that can't be converted become blank.
/// </summary>
public sealed class ChangeFieldTypeCommandHandler
{
    private readonly FieldTypeChangePlanner _planner;
    private readonly FieldTypeChangeAnalyzer _analyzer;
    private readonly IFieldColumnConversionService _columns;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly ISchemaEngineService _schemaEngine;
    private readonly IRecordRepository _recordRepo;
    private readonly IAzureSearchService _searchService;
    private readonly IMessagePublisher _messagePublisher;
    private readonly IQueryContext _queryContext;
    private readonly IAuditRepository _auditRepo;
    private readonly IFieldReferenceIndexer _refIndexer;
    private readonly IRelationshipRepository? _relRepo;
    private readonly ILogger<ChangeFieldTypeCommandHandler>? _logger;
    private readonly ISearchFieldJobs? _fieldJobs;
    private readonly IAppTableRepository? _tableRepo;
    private readonly FieldVersionService? _versionService;
    private readonly ITenantUnitOfWork? _uow;

    public ChangeFieldTypeCommandHandler(
        FieldTypeChangePlanner planner, FieldTypeChangeAnalyzer analyzer, IFieldColumnConversionService columns,
        IAppFieldRepository fieldRepo, ISchemaEngineService schemaEngine, IRecordRepository recordRepo,
        IAzureSearchService searchService, IMessagePublisher messagePublisher, IQueryContext queryContext,
        IAuditRepository auditRepo, IFieldReferenceIndexer? refIndexer = null, IRelationshipRepository? relRepo = null,
        ILogger<ChangeFieldTypeCommandHandler>? logger = null, ISearchFieldJobs? fieldJobs = null,
        IAppTableRepository? tableRepo = null, FieldVersionService? versionService = null, ITenantUnitOfWork? uow = null)
    {
        _versionService = versionService;
        _uow = uow;
        _tableRepo = tableRepo;
        _logger = logger;
        _fieldJobs = fieldJobs;
        _relRepo = relRepo;
        _planner = planner;
        _analyzer = analyzer;
        _columns = columns;
        _fieldRepo = fieldRepo;
        _schemaEngine = schemaEngine;
        _recordRepo = recordRepo;
        _searchService = searchService;
        _messagePublisher = messagePublisher;
        _queryContext = queryContext;
        _auditRepo = auditRepo;
        _refIndexer = refIndexer ?? NullFieldReferenceIndexer.Instance;
    }

    public async Task<ChangeFieldTypeResultDto> HandleAsync(ChangeFieldTypeCommand command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command.CommitMessage))
            throw new ValidationException(new Dictionary<string, string[]> { ["commitMessage"] = ["A reason for this change is required."] });

        // 1. Load and check.
        var plan = await _planner.BuildAsync(command.TablePublicId, command.FieldPublicId, command.TargetTypeCode, ct);
        if (!plan.Check.IsAllowed)
            throw new ValidationException(new Dictionary<string, string[]> { ["targetTypeCode"] = [plan.Check.BlockedReason!] });

        var field = plan.Field;
        var kind = plan.Check.Kind!.Value;
        // Reference → formula is set up on the field's page (it keeps the relationship); Change Type doesn't run it.
        if (kind == ConversionKind.ReferenceToFormula)
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["targetTypeCode"] = ["Write the formula on the field page. The type changes when the formula is saved."],
            });
        // Reference → a regular type that fits the parent's key: settings only, no column or data change.
        if (kind == ConversionKind.ReferenceRetype)
        {
            var uow = _uow ?? throw new InvalidOperationException("A unit of work is required to retype a reference field.");
            var versions = _versionService ?? throw new InvalidOperationException("A field version service is required to retype a reference field.");
            return await new ReferenceRetypeApplier(_fieldRepo, _relRepo, versions, uow, _auditRepo, _refIndexer)
                .ApplyAsync(plan, command.CommitMessage, ct);
        }
        var targetType = plan.TargetType!;
        // Report Link: the link's table and field come with the request; checked before anything is read or written.
        var reportLinkSettings = kind == ConversionKind.ToReportLink ? await BuildReportLinkSettingsAsync(plan, command.ReportLinkTarget, ct) : null;
        var impact = await _analyzer.AnalyzeAsync(plan.App, plan.Table, field, plan.TableFields, plan.TargetTypeCode,
            reportLinkSettings ?? FieldTypeChangeSettings.Build(field, plan.TargetTypeCode, kind), ct);
        if (impact.Blockers.Count > 0)
            throw new ConflictException(string.Join(" ", impact.Blockers));

        // 2. Dry run: Unique and SingleSelect choices are settled before any data moves.
        var warnings = new List<string>();
        var dryRun = field.IsUnique || plan.TargetTypeCode is "SingleSelect" or "MultiSelect"
            ? await FieldTypeChangeDryRun.RunAsync(plan, _columns, sampleSize: 0, ct)
            : null;

        // A key must stay unique (RelationshipKeyRules): repeats block the change rather than turn Unique off.
        if (impact.IsUniqueLocked && FieldTypeChangeAnalyzer.KeyDuplicatesBlocker(field, dryRun?.DuplicateValues ?? 0) is { } keyBlocker)
            throw new ConflictException(keyBlocker);

        // Same per-type rules the field page enforces (FieldGeneralSettingsCapability). A formula has no column, so
        // it can't hold a unique index here.
        var capabilities = FieldGeneralSettingsCapability.Resolve(plan.TargetTypeCode, null);
        // A Report Link has no column either.
        var targetIsFormula = FieldTypeConversionMatrix.IsFormula(plan.TargetTypeCode) || kind == ConversionKind.ToReportLink;
        var keepUnique = field.IsUnique && !targetIsFormula && capabilities?.Unique != false && (dryRun?.DuplicateValues ?? 0) == 0;
        var keepRequired = field.IsRequired && capabilities?.Required != false && kind != ConversionKind.ToReportLink;
        if (field.IsUnique && !keepUnique)
            warnings.Add("\"Must be unique\" was turned off: the converted values repeat or the new type can't be unique.");
        if (field.IsRequired && !keepRequired)
            warnings.Add("\"Must be filled in\" was turned off: the new type can't be required.");
        if (dryRun?.Choices is { Overflowed: true } overflow)
            warnings.Add($"Only the first {SelectChoiceBuilder.MaxChoices} distinct values became choices; {overflow.OverflowCount} more were kept on their records.");

        var metadata = new FieldTypeMetadata(
            targetType.Id,
            targetType.SqlDataType,
            reportLinkSettings ?? FieldTypeChangeSettings.Build(field, plan.TargetTypeCode, kind, dryRun?.Choices?.Choices),
            capabilities?.Default == false ? null : FieldTypeChangeSettings.BuildDefaultValue(field, plan.TargetTypeCode, plan.ConversionContext),
            keepUnique,
            keepRequired,
            plan.TargetTypeCode);

        // The index column(s) the field uses now: a change to another column family (Text to Number, say) moves it to a new column,
        // and the old one, which still holds the old values in every document, must be emptied before another field can use it.
        SlotRef? oldSlot = null;
        if (field.Fid is int oldFid)
            SearchTableSlotInfo.From(plan.Table.Id, plan.TableFields).StoredSlots.TryGetValue(oldFid, out oldSlot);

        // 3. Data + field type, all-or-nothing. A Lookup / Summary / Report Link is frozen like a formula: every live
        // record's current value is stored in the new column (the relationship settings were dropped above).
        var freezesValues = kind is ConversionKind.FormulaToScalar or ConversionKind.ComputedToScalar;
        var result = kind switch
        {
            ConversionKind.ScalarToScalar or ConversionKind.NumericFamily =>
                await _columns.ConvertAsync(plan.Table, field, metadata, plan.Convert, ct),
            ConversionKind.FormulaToScalar or ConversionKind.ComputedToScalar =>
                await _columns.CreateFromValuesAsync(plan.Table, field, metadata,
                    (plan.EvaluatedValues ?? new Dictionary<long, object?>()).ToDictionary(p => p.Key, p => plan.Convert(p.Value).Value), ct),
            ConversionKind.ScalarToFormula =>
                await _columns.DropAsync(plan.Table, field, metadata, ct),
            // A stored column is dropped; a formula, Lookup or Summary has none, so only its metadata changes.
            ConversionKind.ToReportLink when plan.Constraints.Role == RelationshipRole.None && !FieldTypeConversionMatrix.IsFormula(field.TypeCode) =>
                await _columns.DropAsync(plan.Table, field, metadata, ct),
            ConversionKind.ToReportLink =>
                await ApplyMetadataOnlyAsync(field, metadata, ct),
            ConversionKind.FormulaToFormula or ConversionKind.ComputedToFormula =>
                await ApplyMetadataOnlyAsync(field, metadata, ct),
            _ => throw new InvalidOperationException($"Change Type can't run a {kind} conversion."),
        };
        var valuesBlanked = freezesValues
            ? (plan.EvaluatedValues ?? new Dictionary<long, object?>()).Count(p => plan.Convert(p.Value).Lost)
            : result.ValuesLost;

        // 4. Dependents that keep a copy of the source type.
        foreach (var update in impact.LookupUpdates.Concat(impact.SummaryUpdates))
            await _fieldRepo.UpdateSettingsAsync(update.Field.Id, update.NewSettings, ct);
        if (impact.BrokenFormulas.Count > 0)
            warnings.Add($"{impact.BrokenFormulas.Count} formula(s) no longer work with the new type: "
                         + string.Join("; ", impact.BrokenFormulas.Select(b => $"{b.TableName} › {b.FieldLabel}")) + ".");

        // A formula that was a reference proxy can't stay one once it is a stored field, and a lookup that changes type
        // leaves its relationship: the role moves to the relationship's next lookup (or is cleared).
        // A Report Link can't be a proxy either (only a Lookup or a formula can).
        if ((kind is ConversionKind.FormulaToScalar or ConversionKind.ToReportLink || plan.Constraints.Role == RelationshipRole.Lookup) && _relRepo is not null)
            await PowerBase.Application.Relationships.ReferenceProxyRules.ReassignIfRemovedAsync(
                plan.Table.Id, [field.Id], _relRepo, _fieldRepo, ct);

        // 5. Unique index, search, audit, usage index.
        var converted = await _fieldRepo.GetByPublicIdAsync(field.PublicId, ct) ?? field;

        // Lookups (and lookups of lookups) save the type of value they show; they follow the field's new type, so e.g. a Snapshot
        // can still tell what a lookup of this field holds. Only the source type copy was updated above.
        if (_relRepo is not null && PowerBase.Application.Relationships.FieldValueTypes.Of(converted) is { } newValueType)
            await PowerBase.Application.Relationships.FieldValueTypes.RefreshLookupsOfAsync(converted, newValueType, _relRepo, _fieldRepo, ct);

        // When this field is a parent's key, the new-field References showing it follow its new type.
        if (_relRepo is not null)
            await PowerBase.Application.Relationships.ReferenceResultTypeRefresher.RefreshForParentAsync(plan.Table, _relRepo, _fieldRepo, ct);

        if (keepUnique)
        {
            try
            {
                await _schemaEngine.SetUniqueAsync(plan.Table, converted, true, ct);
            }
            catch (Exception ex) when (impact.IsUniqueLocked)
            {
                // A key keeps Unique; saving the field again rebuilds the missing index (UpdateFieldCommandHandler).
                warnings.Add("The unique index couldn't be rebuilt. This field is a key, so \"Must be unique\" stays on: save the field again to rebuild the index.");
                Console.WriteLine($"[ChangeFieldType] unique index for key field {field.Id} not rebuilt: {ex.Message}");
            }
            catch (Exception ex)
            {
                await _columns.ApplyMetadataAsync(converted, metadata with { IsUnique = false }, ct);
                warnings.Add("\"Must be unique\" was turned off: the unique index couldn't be rebuilt.");
                Console.WriteLine($"[ChangeFieldType] unique index for field {field.Id} not rebuilt: {ex.Message}");
            }
        }

        if ((field.IsSearchable || field.IsFilterable) && field.Fid is int fid)
            await RefreshSearchIndexAsync(plan.Table, fid, plan.TargetTypeCode, oldSlot, ct);

        var label = string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label!;
        await _auditRepo.LogActivityAsync(
            AuditActions.SchemaChanged, AuditEntityTypes.AppField, field.PublicId.ToString(),
            $"Field type changed: {label} from {field.TypeCode} to {plan.TargetTypeCode} in TableName : {plan.Table.Name}",
            appId: plan.Table.AppId,
            oldValues: System.Text.Json.JsonSerializer.Serialize(new { typeCode = field.TypeCode, settings = field.Settings, field.DefaultValue, field.IsUnique }),
            newValues: System.Text.Json.JsonSerializer.Serialize(new
            {
                typeCode = plan.TargetTypeCode, settings = metadata.Settings, metadata.DefaultValue, metadata.IsUnique,
                recordsScanned = result.RowsScanned, valuesKept = result.ValuesKept, valuesBlanked, reason = command.CommitMessage,
            }),
            ct: ct, tableId: plan.Table.Id);

        await _refIndexer.ReindexFieldAsync(field.PublicId, ct);

        return new ChangeFieldTypeResultDto(field.TypeCode, plan.TargetTypeCode, result.RowsScanned, result.ValuesKept, valuesBlanked, warnings);
    }

    /// <summary>The Report Link settings from the request, checked by the same validator the field page uses.</summary>
    private async Task<string> BuildReportLinkSettingsAsync(FieldTypeChangePlan plan, ReportLinkTargetDto? target, CancellationToken ct)
    {
        var field = plan.Field;
        const string key = "reportLinkTarget";
        ValidationException Invalid(string message) => new(new Dictionary<string, string[]> { [key] = [message] });
        if (target is null || target.TargetTablePublicId == Guid.Empty || target.TargetFid <= 0)
            throw new ValidationException(new Dictionary<string, string[]> { [key] = ["Choose the table and field this report link matches."] });
        if (target.SourceFid is int sourceFid && sourceFid == field.Fid)
            throw new ValidationException(new Dictionary<string, string[]> { [key] = ["A report link can't match on its own value. Choose another field."] });

        // The target must exist in this app (a missing table is NotFound; another app's table is treated the same).
        var tableRepo = _tableRepo ?? throw new InvalidOperationException("A table repository is required to check a report link's target.");
        AppTable? targetTable;
        try { targetTable = await tableRepo.GetByPublicIdAsync(target.TargetTablePublicId, ct); }
        catch (NotFoundException) { targetTable = null; }
        if (targetTable is null || targetTable.AppId != plan.Table.AppId)
            throw Invalid("The report link's table doesn't exist in this app.");
        var targetFields = await _fieldRepo.ListByTableAsync(targetTable.Id, ct);
        if (!targetFields.Any(f => !f.IsDeleted && f.Fid == target.TargetFid))
            throw Invalid("The report link's matching field doesn't exist in that table.");
        if (target.SourceFid is int source && !plan.TableFields.Any(f => !f.IsDeleted && f.Fid == source))
            throw Invalid("The report link's field in this table doesn't exist.");

        // The target is in this app (checked above); the link's URL needs that app's PublicId.
        var json = FieldTypeChangeSettings.ReportLinkSettingsJson(target, plan.App.PublicId, FieldTypeChangeSettings.LinkTextOf(field));
        var errors = new PowerBase.Application.Fields.Settings.ReportLinkSettingsValidator().Validate(json);
        if (errors.Count > 0)
            throw new ValidationException(new Dictionary<string, string[]> { [key] = errors.SelectMany(e => e.Value).Distinct().ToArray() });
        return json;
    }

    private async Task<ColumnConversionResult> ApplyMetadataOnlyAsync(AppField field, FieldTypeMetadata metadata, CancellationToken ct)
    {
        await _columns.ApplyMetadataAsync(field, metadata, ct);
        return new ColumnConversionResult(0, 0, 0, []);
    }

    /// <summary>How long the request waits for the search queue to take the job before answering; the send carries on after that.</summary>
    internal static readonly TimeSpan SearchQueueWait = TimeSpan.FromSeconds(3);

    /// <summary>Stored values changed, so their indexed copies are stale — same refresh UpdateFieldCommandHandler does after a Percent
    /// rescale, through the same slots and documents the indexer writes. A field that became a formula (no stored value) or a time of
    /// day (not indexed) is cleared instead, and a field that moved to another column has its old column emptied. Never throws: the
    /// type change itself succeeded.
    /// The change is already committed, so the request does not wait on Azure: the job is recorded in the database (meta.SearchFieldJob),
    /// then queued for the indexer worker, which writes every page. If the queue can't be reached the send carries on in the background and
    /// the search relay re-sends the recorded job, so the index still catches up. Where jobs can't be recorded, the shared
    /// <see cref="FieldSlotSync.SyncAsync"/> runs as before.</summary>
    private async Task RefreshSearchIndexAsync(AppTable table, int fid, string targetTypeCode, SlotRef? oldSlot, CancellationToken ct)
    {
        var notIndexed = PhysicalNaming.IsComputedTypeCode(targetTypeCode) || !SearchSlotResolver.IsIndexableType(targetTypeCode);
        Action<Exception, string> logError = (ex, message) => _logger?.LogError(ex, "{Message}", message);
        var tenantId = _queryContext.TenantId;

        long? jobId = null;
        try
        {
            var plan = await FieldSlotSync.PlanAsync(_fieldRepo, table.Id, fid, notIndexed, ct, oldSlot);
            if (!plan.HasTarget) return; // the index does not hold this field: nothing to write or empty

            var message = FieldSlotSync.Message(tenantId, table.AppId, table.Id, fid, notIndexed, oldSlot, afterId: 0);
            jobId = await FieldSlotSync.RecordJobAsync(_fieldJobs, message, logError);
            if (jobId is null)
            {
                await FieldSlotSync.SyncAsync(_fieldRepo, _recordRepo, _searchService, _messagePublisher, tenantId, table.AppId, table.Id, fid,
                    isNullify: notIndexed, clearSlot: oldSlot, logError, ct, _fieldJobs);
                return;
            }

            // Only singletons (publisher, search service, logger) are used past this point, so the work may outlive the request.
            var queued = FieldSlotSync.PublishAsync(_messagePublisher,
                FieldSlotSync.Message(tenantId, table.AppId, table.Id, fid, notIndexed, oldSlot, afterId: 0, jobId), logError, CancellationToken.None);

            // A field that became indexable can push the table past what the shared index takes (as in FieldSlotSync.SyncAsync).
            var fields = await _fieldRepo.ListByTableAsync(table.Id, ct);
            var moveTable = SearchSlotResolver.ShouldBeWide(fields) ? StartWideMigrationAsync(tenantId, table, logError) : Task.CompletedTask;

            await Task.WhenAny(Task.WhenAll(queued, moveTable), Task.Delay(SearchQueueWait, CancellationToken.None));
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
                logError(ex, jobId is null
                    ? $"Search index update for field {fid} of table {table.Id} could not be started. Run the search reindex for this table to repair it."
                    : $"Search index update for field {fid} of table {table.Id} is recorded; the search relay sends it.");
        }
    }

    private async Task StartWideMigrationAsync(long tenantId, AppTable table, Action<Exception, string> logError)
    {
        try
        {
            if (await _searchService.CanUseWideIndexAsync(table.Id, CancellationToken.None))
                await _messagePublisher.PublishAsync(SearchWideMigration.Message(tenantId, table.AppId, table.Id, 1, afterId: 0), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logError(ex, $"Could not check whether table {table.Id} has to move to its own search index; the indexer checks again.");
        }
    }
}
