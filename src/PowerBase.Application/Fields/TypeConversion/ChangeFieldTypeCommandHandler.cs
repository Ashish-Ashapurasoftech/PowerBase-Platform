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
    Guid TablePublicId, Guid FieldPublicId, string TargetTypeCode, string? CommitMessage, ReportLinkTargetDto? ReportLinkTarget = null,
    LookupTargetDto? LookupTarget = null);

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
    private readonly ReferenceLinkConverter? _linkConverter;
    private readonly IFieldSearchRefresher _searchRefresher;
    private readonly PowerBase.Application.Relationships.Commands.UpdateReferenceFormula.UpdateReferenceFormulaCommandHandler? _referenceFormula;

    public ChangeFieldTypeCommandHandler(
        FieldTypeChangePlanner planner, FieldTypeChangeAnalyzer analyzer, IFieldColumnConversionService columns,
        IAppFieldRepository fieldRepo, ISchemaEngineService schemaEngine, IRecordRepository recordRepo,
        IAzureSearchService searchService, IMessagePublisher messagePublisher, IQueryContext queryContext,
        IAuditRepository auditRepo, IFieldReferenceIndexer? refIndexer = null, IRelationshipRepository? relRepo = null,
        ILogger<ChangeFieldTypeCommandHandler>? logger = null, ISearchFieldJobs? fieldJobs = null,
        IAppTableRepository? tableRepo = null, FieldVersionService? versionService = null, ITenantUnitOfWork? uow = null,
        ReferenceLinkConverter? linkConverter = null,
        PowerBase.Application.Relationships.Commands.UpdateReferenceFormula.UpdateReferenceFormulaCommandHandler? referenceFormula = null)
    {
        _linkConverter = linkConverter;
        _searchRefresher = new FieldSearchRefresher(fieldRepo, recordRepo, searchService, messagePublisher, queryContext, logger, fieldJobs);
        _referenceFormula = referenceFormula;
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
        // Reference → a regular type that fits the parent's key: settings only, no column or data change.
        if (kind == ConversionKind.ReferenceRetype)
        {
            var uow = _uow ?? throw new InvalidOperationException("A unit of work is required to retype a reference field.");
            var versions = _versionService ?? throw new InvalidOperationException("A field version service is required to retype a reference field.");
            return await new ReferenceRetypeApplier(_fieldRepo, _relRepo, versions, uow, _auditRepo, _refIndexer)
                .ApplyAsync(plan, command.CommitMessage, ct);
        }
        var targetType = plan.TargetType!;
        // A relationship's reference field linking or unlinking (spec §8): ReferenceLinkConverter moves the data.
        var isLinkChange = IsLinkChange(kind);
        Relationship? linkRelationship = null;
        if (isLinkChange)
        {
            linkRelationship = await RelationshipOfAsync(plan, ct);
            if (kind == ConversionKind.ReferenceToFormula && SameCalculatedType(field, plan.TargetTypeCode))
                throw new ValidationException(new Dictionary<string, string[]> { ["targetTypeCode"] = ["The field already has this type."] });
            // A calculated Reference becoming another formula type that fits the key keeps its formula (as Formula → Formula does): it is
            // saved with the new result type and every record's parent worked out again, exactly as saving the formula on the field page.
            if (kind == ConversionKind.ReferenceToFormula && FormulaOf(field) is { } expression)
                return await RetypeCalculatedReferenceAsync(plan, expression, command.CommitMessage, ct);
        }
        // Report Link: the link's table and field come with the request; checked before anything is read or written.
        var reportLinkSettings = kind == ConversionKind.ToReportLink
                                 || (kind == ConversionKind.ReferenceUnlink && plan.TargetTypeCode == FieldTypeConversionMatrix.ReportLinkTypeCode)
            ? await BuildReportLinkSettingsAsync(plan, command.ReportLinkTarget, ct)
            : null;
        // Lookup: the relationship and parent field come with the request, checked here before anything is read or written.
        (string SettingsJson, Relationship Relationship, AppTable Parent, AppField Source)? lookupBuilt = kind == ConversionKind.ToLookup
            ? await LookupBuilder().BuildAsync(plan.Table, field, command.LookupTarget, ct)
            : null;
        var lookupSettings = lookupBuilt?.SettingsJson;
        reportLinkSettings ??= lookupSettings;
        // A Reference changed to a formula that fits the key stays a Reference (like a retype), so there is no new type for dependents to
        // follow. An unlinked field becoming one really changes type, so it is checked like any Change Type.
        var impact = SkipsAnalyzer(kind, field)
            ? new FieldTypeChangeImpact()
            : await _analyzer.AnalyzeAsync(plan.App, plan.Table, field, plan.TableFields, plan.TargetTypeCode,
                reportLinkSettings ?? FieldTypeChangeSettings.Build(field, plan.TargetTypeCode, kind), ct);
        if (impact.Blockers.Count > 0)
            throw new ConflictException(string.Join(" ", impact.Blockers));

        // 2. Dry run: Unique and SingleSelect choices are settled before any data moves. A link change settles its own (its values
        // are the parents' keys, not what the column holds now).
        var warnings = new List<string>();
        var dryRun = !isLinkChange && (field.IsUnique || plan.TargetTypeCode is "SingleSelect" or "MultiSelect")
            ? await FieldTypeChangeDryRun.RunAsync(plan, _columns, sampleSize: 0, ct)
            : null;

        // A key must stay unique (RelationshipKeyRules): repeats block the change rather than turn Unique off.
        if (impact.IsUniqueLocked && FieldTypeChangeAnalyzer.KeyDuplicatesBlocker(field, dryRun?.DuplicateValues ?? 0) is { } keyBlocker)
            throw new ConflictException(keyBlocker);

        // Same per-type rules the field page enforces (FieldGeneralSettingsCapability). A formula has no column, so
        // it can't hold a unique index here.
        var capabilities = FieldGeneralSettingsCapability.Resolve(plan.TargetTypeCode, null);
        // A Report Link has no column either.
        var targetIsFormula = FieldTypeConversionMatrix.IsFormula(plan.TargetTypeCode) || kind is ConversionKind.ToReportLink or ConversionKind.ToLookup;
        // A link change turns Unique off (parents and keys repeat), and keeps Required where the new type allows it (the converter decides).
        var keepUnique = !isLinkChange && field.IsUnique && !targetIsFormula && capabilities?.Unique != false && (dryRun?.DuplicateValues ?? 0) == 0;
        var keepRequired = field.IsRequired && capabilities?.Required != false && kind is not (ConversionKind.ToReportLink or ConversionKind.ToLookup)
                           && !(isLinkChange && (targetIsFormula || plan.TargetTypeCode == FieldTypeConversionMatrix.ReportLinkTypeCode));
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
            capabilities?.Default == false || kind == ConversionKind.ToLookup ? null : FieldTypeChangeSettings.BuildDefaultValue(field, plan.TargetTypeCode, plan.ConversionContext),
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
        // An unlinked reference field that stays unlinked keeps the Reference settings it holds for linking again.
        if (!isLinkChange && plan.Constraints.Role == RelationshipRole.UnlinkedReference)
            metadata = metadata with { Settings = PowerBase.Application.Relationships.UnlinkedReferenceSettings.CarryOver(field.Settings, metadata.Settings) };

        ColumnConversionResult result;
        if (isLinkChange)
        {
            // The converter writes the column and the field's new type together; its metadata is what the field now is.
            var linked = await ApplyLinkChangeAsync(plan, kind, linkRelationship!, reportLinkSettings, ct);
            metadata = linked.Metadata;
            result = linked.Columns;
        }
        else result = kind switch
        {
            ConversionKind.ScalarToScalar or ConversionKind.NumericFamily =>
                await _columns.ConvertAsync(plan.Table, field, metadata, plan.Convert, ct),
            ConversionKind.FormulaToScalar or ConversionKind.ComputedToScalar =>
                await _columns.CreateFromValuesAsync(plan.Table, field, metadata,
                    (plan.EvaluatedValues ?? new Dictionary<long, object?>()).ToDictionary(p => p.Key, p => plan.Convert(p.Value).Value), ct),
            ConversionKind.ScalarToFormula =>
                await _columns.DropAsync(plan.Table, field, metadata, ct),
            // A stored column is dropped (an unlinked reference field's too: it holds plain data); a formula, Lookup or Summary has none, so
            // only its metadata changes. Leaving the column of an unlinked field would make every way back fail ("already exists").
            ConversionKind.ToReportLink when plan.Constraints.Role is RelationshipRole.None or RelationshipRole.UnlinkedReference
                                             && !PhysicalNaming.IsComputedTypeCode(field.TypeCode) =>
                await _columns.DropAsync(plan.Table, field, metadata, ct),
            ConversionKind.ToReportLink =>
                await ApplyMetadataOnlyAsync(field, metadata, ct),
            // A stored field's column is dropped (the lookup reads the parent's value); a formula has none, so only its metadata changes.
            ConversionKind.ToLookup when !PhysicalNaming.IsComputedTypeCode(field.TypeCode) =>
                await _columns.DropAsync(plan.Table, field, metadata, ct),
            ConversionKind.ToLookup =>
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
        // A formula becoming a lookup can't stay another relationship's proxy either (ReferenceProxyRules: a proxy is a lookup of its own
        // relationship or a formula); the role moves to that relationship's next lookup.
        if ((kind is ConversionKind.FormulaToScalar or ConversionKind.ToReportLink or ConversionKind.ToLookup
             || plan.Constraints.Role == RelationshipRole.Lookup) && _relRepo is not null)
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

        // A field that links again (or stays a Reference with an empty formula) is stored as a Reference.
        if ((field.IsSearchable || field.IsFilterable) && field.Fid is int fid)
            await _searchRefresher.RefreshAsync(plan.Table, fid, metadata.TargetTypeCode ?? plan.TargetTypeCode, oldSlot, ct);

        var label = string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label!;
        await _auditRepo.LogActivityAsync(
            AuditActions.SchemaChanged, AuditEntityTypes.AppField, field.PublicId.ToString(),
            $"Field type changed: {label} from {field.TypeCode} to {plan.TargetTypeCode}"
            + (lookupBuilt is { } lb ? $" ({LookupTargetBuilder.Display(lb.Source)} from {lb.Parent.Name})" : "")
            + $" in TableName : {plan.Table.Name}",
            appId: plan.Table.AppId,
            oldValues: System.Text.Json.JsonSerializer.Serialize(new { typeCode = field.TypeCode, settings = field.Settings, field.DefaultValue, field.IsUnique }),
            newValues: System.Text.Json.JsonSerializer.Serialize(new
            {
                typeCode = plan.TargetTypeCode, settings = metadata.Settings, metadata.DefaultValue, metadata.IsUnique,
                recordsScanned = result.RowsScanned, valuesKept = result.ValuesKept, valuesBlanked, reason = command.CommitMessage,
            }),
            ct: ct, tableId: plan.Table.Id);

        await _refIndexer.ReindexFieldAsync(field.PublicId, ct);
        if (linkRelationship is not null) await _refIndexer.ReindexRelationshipAsync(linkRelationship.PublicId, ct);
        if (kind == ConversionKind.ToLookup && command.LookupTarget is { } lookupTarget)
            await _refIndexer.ReindexRelationshipAsync(lookupTarget.RelationshipPublicId, ct);

        return new ChangeFieldTypeResultDto(field.TypeCode, plan.TargetTypeCode, result.RowsScanned, result.ValuesKept, valuesBlanked, warnings);
    }

    /// <summary>Change Type → Lookup needs the relationship and table repositories (always registered in the API).</summary>
    private LookupTargetBuilder LookupBuilder() => new(
        _relRepo ?? throw new InvalidOperationException("A relationship repository is required to change a field to a lookup."),
        _tableRepo ?? throw new InvalidOperationException("A table repository is required to change a field to a lookup."),
        _fieldRepo);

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

    /// <summary>The kinds that move a relationship's reference field between linked and unlinked (<see cref="ReferenceLinkConverter"/>).</summary>
    internal static bool IsLinkChange(ConversionKind kind) =>
        kind is ConversionKind.ReferenceUnlink or ConversionKind.ReferenceUnlinkToFormula or ConversionKind.ReferenceRelink
            or ConversionKind.ReferenceToFormula;

    /// <summary>The relationship whose reference field this is: found by the field's id (kept while the field is unlinked), else its Fid.</summary>
    private async Task<Relationship> RelationshipOfAsync(FieldTypeChangePlan plan, CancellationToken ct)
    {
        var rels = _relRepo ?? throw new InvalidOperationException("A relationship repository is required to change a relationship's reference field.");
        var children = (await rels.ListByChildTableAsync(plan.Table.Id, ct)).Where(r => !r.IsDeleted).ToList();
        return children.FirstOrDefault(r => r.ReferenceFieldId == plan.Field.Id)
               ?? children.FirstOrDefault(r => plan.Field.Fid is int fid && r.ReferenceFid == fid)
               ?? throw new ValidationException(new Dictionary<string, string[]> { ["targetTypeCode"] = ["This reference field has no relationship."] });
    }

    /// <summary>The analyzer is skipped where the field keeps TypeCode Reference: a retype, and a Reference changed to a formula that fits the key.</summary>
    internal static bool SkipsAnalyzer(ConversionKind kind, AppField field) =>
        kind == ConversionKind.ReferenceRetype || (kind == ConversionKind.ReferenceToFormula && field.TypeCode == "Reference");

    /// <summary>A calculated Reference's (non-blank) formula, or null.</summary>
    private static string? FormulaOf(AppField field) =>
        field.TypeCode == "Reference"
        && PowerBase.Application.Formulas.FormulaTypeMap.ParseReferenceSettings(field.Settings)?.FormulaExpression is { } expression
        && !string.IsNullOrWhiteSpace(expression)
            ? expression
            : null;

    private async Task<ChangeFieldTypeResultDto> RetypeCalculatedReferenceAsync(
        FieldTypeChangePlan plan, string expression, string commitMessage, CancellationToken ct)
    {
        var referenceFormula = _referenceFormula
            ?? throw new InvalidOperationException("The reference formula handler is required to change a calculated reference's formula type.");
        var result = await referenceFormula.HandleAsync(new PowerBase.Application.Relationships.Commands.UpdateReferenceFormula.UpdateReferenceFormulaCommand(
            plan.Table.PublicId, plan.Field.PublicId, expression, commitMessage, plan.TargetTypeCode), ct);
        return new ChangeFieldTypeResultDto(plan.Field.TypeCode, plan.TargetTypeCode, 0, result.RecordsChanged, 0, []);
    }

    /// <summary>A calculated Reference whose formula already returns this type: choosing it again would only empty the formula.</summary>
    private static bool SameCalculatedType(AppField field, string targetTypeCode) =>
        field.TypeCode == "Reference"
        && PowerBase.Application.Formulas.FormulaTypeMap.ParseReferenceSettings(field.Settings) is { } settings
        && !string.IsNullOrWhiteSpace(settings.FormulaExpression)
        && string.Equals("Formula_" + settings.FormulaResultType, targetTypeCode, StringComparison.Ordinal);

    private Task<ReferenceLinkResult> ApplyLinkChangeAsync(
        FieldTypeChangePlan plan, ConversionKind kind, Relationship rel, string? reportLinkSettings, CancellationToken ct)
    {
        var converter = _linkConverter
            ?? throw new InvalidOperationException("A reference link converter is required to change a relationship's reference field.");
        return kind switch
        {
            ConversionKind.ReferenceUnlink =>
                converter.UnlinkAsync(plan.Table, plan.Field, rel, plan.TargetTypeCode, ct, reportLinkSettings, plan.ConversionContext),
            ConversionKind.ReferenceUnlinkToFormula =>
                converter.UnlinkToFormulaAsync(plan.Table, plan.Field, rel, plan.TargetTypeCode, ct),
            ConversionKind.ReferenceRelink =>
                converter.RelinkAsync(plan.Table, plan.Field, rel, plan.TargetTypeCode, ct, plan.EvaluatedValues, plan.ConversionContext),
            ConversionKind.ReferenceToFormula =>
                converter.ToEmptyFormulaAsync(plan.Table, plan.Field, rel, plan.TargetTypeCode, ct),
            _ => throw new InvalidOperationException($"{kind} is not a reference link change."),
        };
    }

    private async Task<ColumnConversionResult> ApplyMetadataOnlyAsync(AppField field, FieldTypeMetadata metadata, CancellationToken ct)
    {
        await _columns.ApplyMetadataAsync(field, metadata, ct);
        return new ColumnConversionResult(0, 0, 0, []);
    }
}
