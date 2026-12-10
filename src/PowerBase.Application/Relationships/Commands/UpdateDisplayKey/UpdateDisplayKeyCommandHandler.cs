using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Relationships.Commands.UpdateDisplayKey;

/// <summary>Changes an existing relationship's display key override (the field the reference
/// picker, grid, and filter show instead of Record ID#). Scoped to this one relationship —
/// see <see cref="Relationship.DisplayKeyFieldId"/>.</summary>
public class UpdateDisplayKeyCommandHandler
{
    private readonly IRelationshipRepository _relRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly RelationshipKeyCarryOverService _carryOver;
    private readonly RelationshipQueriesHandler _queries;
    private readonly IAuditRepository _auditRepo;
    private readonly IFieldReferenceIndexer _refIndexer;
    private readonly IFieldTypeRepository _fieldTypes;
    private readonly ISchemaEngineService _schemaEngine;
    private readonly IFieldColumnConversionService _columns;
    private readonly IFieldSearchRefresher _searchRefresher;
    private readonly ILogger<UpdateDisplayKeyCommandHandler>? _logger;

    public UpdateDisplayKeyCommandHandler(
        IRelationshipRepository relRepo,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        RelationshipKeyCarryOverService carryOver,
        RelationshipQueriesHandler queries,
        IAuditRepository auditRepo,
        IFieldTypeRepository fieldTypes,
        ISchemaEngineService schemaEngine,
        IFieldColumnConversionService columns,
        IFieldSearchRefresher searchRefresher,
        IFieldReferenceIndexer? refIndexer = null,
        ILogger<UpdateDisplayKeyCommandHandler>? logger = null)
    {
        _refIndexer = refIndexer ?? NullFieldReferenceIndexer.Instance;
        _relRepo = relRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _carryOver = carryOver;
        _queries = queries;
        _auditRepo = auditRepo;
        _fieldTypes = fieldTypes;
        _schemaEngine = schemaEngine;
        _columns = columns;
        _searchRefresher = searchRefresher;
        _logger = logger;
    }

    public async Task<RelationshipDto> HandleAsync(UpdateDisplayKeyCommand command, CancellationToken ct = default)
    {
        var rel = await _relRepo.GetByPublicIdAsync(command.RelationshipPublicId, ct)
            ?? throw new NotFoundException("Relationship", command.RelationshipPublicId);

        var parent = await _tableRepo.GetByIdAsync(rel.ParentTableId, ct);
        var child = await _tableRepo.GetByIdAsync(rel.ChildTableId, ct);
        var parentFields = await _fieldRepo.ListByTableAsync(parent.Id, ct);

        // Same rule as relationship creation (CreateRelationshipCommandHandler): only uniqueness is
        // required — any field type is eligible, this isn't restricted to Set Key's scalar-type allowlist.
        long? displayKeyFieldId = null;
        if (command.DisplayKeyFieldFid is int dkFid && dkFid != 3 /* 3 = Record ID# = standard */)
        {
            var dkField = parentFields.FirstOrDefault(f => f.Fid == dkFid)
                ?? throw new ValidationException(new Dictionary<string, string[]> { ["displayKeyFieldFid"] = [$"Field {dkFid} not found on the parent table."] });
            if (!dkField.IsUnique)
                throw new ValidationException(new Dictionary<string, string[]> { ["displayKeyFieldFid"] = ["The display key field must be unique across all parent records."] });
            displayKeyFieldId = dkField.Id;
        }

        // Resolve the effective key field before AND after this change the same way
        // KeyFieldResolver.ResolveDisplayKey does everywhere else (relationship override → parent's
        // global Set Key → Record ID#), so Standard key (Record ID#) is treated like any other field
        // by RelationshipKeyCarryOverService below instead of being a special case it doesn't know about.
        var oldKeyField = KeyFieldResolver.ResolveDisplayKey(rel, parent, parentFields)
            ?? parentFields.FirstOrDefault(f => f.IsSystem && f.Fid == 3)
            ?? parentFields.FirstOrDefault(f => f.Fid == 3);

        var keyAfter = displayKeyFieldId is long dk ? parentFields.FirstOrDefault(f => f.Id == dk)
            : KeyFieldResolver.ResolveDisplayKey(new Domain.Entities.Relationship { DisplayKeyFieldId = null }, parent, parentFields)
              ?? parentFields.FirstOrDefault(f => f.IsSystem && f.Fid == 3) ?? parentFields.FirstOrDefault(f => f.Fid == 3);
        if (keyAfter?.Id != oldKeyField?.Id)
            await Fields.Common.UniqueFormulaKeyGuard.EnsureKeyChangeAllowedAsync([rel], _fieldRepo, "displayKeyFieldFid", ct);

        await _relRepo.UpdateDisplayKeyFieldAsync(rel.Id, displayKeyFieldId, ct);
        rel.DisplayKeyFieldId = displayKeyFieldId; // keep rel in sync so ResolveDisplayKey reflects the new state
        await _refIndexer.ReindexRelationshipAsync(rel.PublicId, ct); // Usage tab: the relationship's key field changed

        var newKeyField = KeyFieldResolver.ResolveDisplayKey(rel, parent, parentFields)
            ?? parentFields.FirstOrDefault(f => f.IsSystem && f.Fid == 3)
            ?? parentFields.FirstOrDefault(f => f.Fid == 3);

        // An unlinked reference reads nothing from the parent: a lookup through it would be blank forever (the blanker below handles it).
        var carryOverResult = ReferenceLinkState.IsUnlinked(await _fieldRepo.ListByTableAsync(child.Id, ct), rel.ReferenceFid)
            ? default
            : await _carryOver.ApplyAsync(rel, parent, child, oldKeyField, newKeyField, ct);

        // A new-field Reference is shown as the type of the key it now shows (see ReferenceResultTypeRefresher).
        await ReferenceResultTypeRefresher.RefreshForParentAsync(parent, _relRepo, _fieldRepo, ct);

        var auditMessage = $"Display key changed for relationship {child.Name} → {parent.Name}";
        if (carryOverResult.CarriedOverLabel is not null)
            auditMessage += $" (kept '{carryOverResult.CarriedOverLabel}' as a lookup field on {child.Name})";
        if (carryOverResult.RemovedLabel is not null)
            auditMessage += $" (removed redundant '{carryOverResult.RemovedLabel}' lookup field on {child.Name})";
        await _auditRepo.LogActivityAsync(
            AuditActions.SchemaChanged, AuditEntityTypes.AppField, rel.Id.ToString(),
            auditMessage, appId: child.AppId, ct: ct, tableId: child.Id);

        // Quickbase: this relationship's unlinked reference (its type was changed away from Reference) ends up blank when the key it
        // matches on changes. Linked references hold row ids and are untouched. Last, after the audit above, and best effort per
        // field (the key change is saved and a retry would be a no-op): a failure is logged and audited (second entry), not thrown.
        if (keyAfter?.Id != oldKeyField?.Id)
        {
            var blank = await UnlinkedReferenceBlanker.BlankForParentAsync(
                parent, [rel], _tableRepo, _fieldRepo, _fieldTypes, _schemaEngine, _columns, _searchRefresher, ct);
            foreach (var failure in blank.Failed)
                _logger?.LogError(failure.Error, "Could not blank unlinked reference field {Field} after the display key of relationship {Relationship} changed.", failure.FieldLabel, rel.Id);
            if (blank.AuditText() is { } blankText)
                await _auditRepo.LogActivityAsync(
                    AuditActions.SchemaChanged, AuditEntityTypes.AppField, rel.Id.ToString(),
                    $"{blankText} (display key changed for relationship {child.Name} → {parent.Name})", appId: child.AppId, ct: ct, tableId: child.Id);
        }

        return await _queries.GetAsync(rel.PublicId, ct);
    }
}
