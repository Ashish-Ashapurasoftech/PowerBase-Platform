using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Fields.Commands.SetKey;

/// <summary>
/// Designates a table's key field (or resets it to the default Record ID#). The key field is a
/// display/identity choice only — it drives which column the reference picker, grid, filter, and
/// report show for records of this table. It does <b>not</b> change how relationships store their
/// link: a child's Reference column always holds the parent's internal row Id, which never
/// changes, so switching the key field can never break an existing reference. Eligible key
/// fields are stored scalar types (Text/Number/Currency/Percent/Rating/Date) plus User (Quickbase allows a
/// table keyed on a person, e.g. User Settings) and Reference (a table keyed on its parent, one record per
/// parent, e.g. CFTSS DSS (Supervision) keyed on DSP ID); the field is forced
/// unique + always-populated to match Record ID#.
/// </summary>
public class SetKeyCommandHandler
{
    private static readonly HashSet<string> EligibleScalarTypes =
        ["Text", "Number", "Currency", "Percent", "Rating", "Date", "User", "Reference"];
    private const int RecordIdFid = 3;

    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly ISchemaEngineService _schemaEngine;
    private readonly IRelationshipRepository _relRepo;
    private readonly RelationshipKeyCarryOverService _carryOver;
    private readonly IAuditRepository _auditRepo;
    private readonly IFieldReferenceIndexer _refIndexer;
    private readonly IFieldTypeRepository _fieldTypes;
    private readonly IFieldColumnConversionService _columns;
    private readonly IFieldSearchRefresher _searchRefresher;
    private readonly ILogger<SetKeyCommandHandler>? _logger;

    public SetKeyCommandHandler(
        IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IRecordRepository recordRepo,
        ISchemaEngineService schemaEngine, IRelationshipRepository relRepo,
        RelationshipKeyCarryOverService carryOver, IAuditRepository auditRepo,
        IFieldTypeRepository fieldTypes, IFieldColumnConversionService columns, IFieldSearchRefresher searchRefresher,
        IFieldReferenceIndexer? refIndexer = null, ILogger<SetKeyCommandHandler>? logger = null)
    {
        _refIndexer = refIndexer ?? NullFieldReferenceIndexer.Instance;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _schemaEngine = schemaEngine;
        _relRepo = relRepo;
        _carryOver = carryOver;
        _auditRepo = auditRepo;
        _fieldTypes = fieldTypes;
        _columns = columns;
        _searchRefresher = searchRefresher;
        _logger = logger;
    }

    public async Task HandleAsync(SetKeyCommand command, CancellationToken ct = default)
    {
        var table = await _tableRepo.GetByPublicIdAsync(command.TablePublicId, ct);
        var fields = await _fieldRepo.ListByTableAsync(table.Id, ct);
        var oldKeyField = await KeyFieldResolver.ResolveAsync(table, _fieldRepo, ct);

        AppField? newKeyField = null;
        var resettingToDefault = command.FieldFid is null or RecordIdFid;
        if (!resettingToDefault)
        {
            newKeyField = fields.FirstOrDefault(f => f.Fid == command.FieldFid)
                ?? throw new NotFoundException("Field", command.FieldFid!.Value);

            if (newKeyField.IsSystem || !EligibleScalarTypes.Contains(newKeyField.TypeCode))
                throw new ValidationException(new Dictionary<string, string[]>
                {
                    ["fieldFid"] = ["The selected field type cannot be used as a key field."],
                });

            if (oldKeyField?.Id == newKeyField.Id)
                throw new ValidationException(new Dictionary<string, string[]> { ["fieldFid"] = ["This field is already the key."] });

            if (await _recordRepo.HasDuplicatesAsync(table, newKeyField, ct))
                throw new ValidationException(new Dictionary<string, string[]>
                {
                    ["fieldFid"] = [$"Error attempting to change the key field to Field ID: {newKeyField.Fid}. The selected field contains non-unique values."],
                });

            if (await _recordRepo.HasNullsAsync(table, newKeyField, ct))
                throw new ValidationException(new Dictionary<string, string[]>
                {
                    ["fieldFid"] = [$"Error attempting to change the key field to Field ID: {newKeyField.Fid}. The selected field contains empty values."],
                });
        }
        else if (oldKeyField is null)
        {
            throw new ValidationException(new Dictionary<string, string[]> { ["fieldFid"] = ["This field is already the key."] });
        }

        // A unique formula on a child that reads this table's key through a Reference would change all at once (UniqueFormulaKeyGuard).
        await Fields.Common.UniqueFormulaKeyGuard.EnsureKeyChangeAllowedAsync(
            (await _relRepo.ListByParentTableAsync(table.Id, ct)).Where(r => r.DisplayKeyFieldId is null), _fieldRepo, "fieldFid", ct);

        // A key field must be guaranteed unique + always populated (Record ID# already is both).
        if (newKeyField is not null)
        {
            await _schemaEngine.SetUniqueAsync(table, newKeyField, true, ct);
            await _fieldRepo.UpdateAsync(
                newKeyField.PublicId, table.Id,
                newKeyField.Label, newKeyField.Description,
                isRequired: true, newKeyField.DefaultValue,
                newKeyField.IsSearchable, newKeyField.IsSortable,
                newKeyField.IsFilterable, newKeyField.IsReportable, newKeyField.IsAuditable,
                isUnique: true, isEncrypted: newKeyField.IsEncrypted, isAutoFill: newKeyField.IsAutoFill, newKeyField.Settings, ct);
        }

        await _tableRepo.SetKeyFieldAsync(table.Id, newKeyField?.Id, ct);

        // Cascade to every relationship where this table is the parent and that relies on this
        // table-wide default (no per-relationship override of its own — see
        // KeyFieldResolver.ResolveDisplayKey's precedence). A relationship with its own override is
        // untouched: that override always wins over Set Key, so nothing about it actually changed.
        // Same carry-over/removal auto-chain as UpdateDisplayKeyCommandHandler, just applied per
        // affected relationship instead of to one — Record ID# is a normal field here too, via the
        // same fid-3 fallback.
        var effectiveOldKeyField = oldKeyField
            ?? fields.FirstOrDefault(f => f.IsSystem && f.Fid == RecordIdFid)
            ?? fields.FirstOrDefault(f => f.Fid == RecordIdFid);
        var effectiveNewKeyField = newKeyField
            ?? fields.FirstOrDefault(f => f.IsSystem && f.Fid == RecordIdFid)
            ?? fields.FirstOrDefault(f => f.Fid == RecordIdFid);

        var updatedRelationshipCount = 0;
        var keyChanged = effectiveOldKeyField?.Id != effectiveNewKeyField?.Id;
        if (keyChanged)
        {
            var affectedRelationships = (await _relRepo.ListByParentTableAsync(table.Id, ct))
                .Where(r => r.DisplayKeyFieldId is null);
            foreach (var affectedRel in affectedRelationships)
            {
                // An unlinked reference reads nothing from the parent: a lookup through it would be blank forever (the blanker below handles it).
                if (ReferenceLinkState.IsUnlinked(await _fieldRepo.ListByTableAsync(affectedRel.ChildTableId, ct), affectedRel.ReferenceFid))
                    continue;
                var childTable = await _tableRepo.GetByIdAsync(affectedRel.ChildTableId, ct);
                var result = await _carryOver.ApplyAsync(affectedRel, table, childTable, effectiveOldKeyField, effectiveNewKeyField, ct);
                if (result.CarriedOverLabel is not null || result.RemovedLabel is not null)
                    updatedRelationshipCount++;
            }
        }

        // A Reference made as a new field is shown as the type of the key it shows: Department Name (Text) now, not
        // Record ID# (Number). One converted from an existing field keeps its own type (see ReferenceResultTypeRefresher).
        table.KeyFieldId = newKeyField?.Id;   // as saved by SetKeyFieldAsync above
        await ReferenceResultTypeRefresher.RefreshForParentAsync(table, _relRepo, _fieldRepo, ct);

        // Usage tab: a relationship without a display key of its own matches on this table's key, so its key-field row moved.
        foreach (var parentRel in await _relRepo.ListByParentTableAsync(table.Id, ct))
            await _refIndexer.ReindexRelationshipAsync(parentRel.PublicId, ct);

        var auditMessage = newKeyField is not null
            ? $"Key field for '{table.Name}' changed to '{newKeyField.Name}'"
            : $"Key field for '{table.Name}' reset to Record ID#";
        if (updatedRelationshipCount > 0)
            auditMessage += $" ({updatedRelationshipCount} relationship{(updatedRelationshipCount == 1 ? "" : "s")} updated)";
        await _auditRepo.LogActivityAsync(
            AuditActions.SchemaChanged, AuditEntityTypes.AppField, table.PublicId.ToString(),
            auditMessage, appId: table.AppId, ct: ct, tableId: table.Id);

        // Quickbase: an unlinked reference (its type was changed away from Reference) of a relationship that follows this key ends up
        // blank. A relationship with its own display key didn't change; linked references hold row ids and are untouched.
        // Last, after the reindex and the audit above, and best effort per field: the key change is saved and a retry would be a no-op,
        // so a failure is logged and audited (second entry) instead of failing the request.
        if (keyChanged)
        {
            var blank = await UnlinkedReferenceBlanker.BlankForParentAsync(
                table, (await _relRepo.ListByParentTableAsync(table.Id, ct)).Where(r => r.DisplayKeyFieldId is null),
                _tableRepo, _fieldRepo, _fieldTypes, _schemaEngine, _columns, _searchRefresher, ct);
            foreach (var failure in blank.Failed)
                _logger?.LogError(failure.Error, "Could not blank unlinked reference field {Field} after the key of table {Table} changed.", failure.FieldLabel, table.Id);
            if (blank.AuditText() is { } blankText)
                await _auditRepo.LogActivityAsync(
                    AuditActions.SchemaChanged, AuditEntityTypes.AppField, table.PublicId.ToString(),
                    $"{blankText} (key field of '{table.Name}' changed)", appId: table.AppId, ct: ct, tableId: table.Id);
        }
    }
}
