using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Fields.Versioning;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>
/// A Reference field becoming a regular type that fits its parent's key (<see cref="ConversionKind.ReferenceRetype"/>).
/// Only the field's settings change: <c>ResultTypeCode</c> becomes the new type, and a calculated Reference loses its
/// formula ("formula → normal"). The field keeps TypeCode "Reference", its BIGINT column, every record's stored parent
/// and the relationship, so nothing is converted. Saved like <c>UpdateReferenceFormulaCommandHandler</c>: the field update
/// and its version in one unit of work, then the field-reference reindex and an audit entry.
/// </summary>
public sealed class ReferenceRetypeApplier
{
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRelationshipRepository? _relRepo;
    private readonly FieldVersionService _versionService;
    private readonly ITenantUnitOfWork _uow;
    private readonly IAuditRepository _auditRepo;
    private readonly IFieldReferenceIndexer _refIndexer;

    public ReferenceRetypeApplier(
        IAppFieldRepository fieldRepo, IRelationshipRepository? relRepo, FieldVersionService versionService,
        ITenantUnitOfWork uow, IAuditRepository auditRepo, IFieldReferenceIndexer refIndexer)
    {
        _fieldRepo = fieldRepo;
        _relRepo = relRepo;
        _versionService = versionService;
        _uow = uow;
        _auditRepo = auditRepo;
        _refIndexer = refIndexer;
    }

    public async Task<ChangeFieldTypeResultDto> ApplyAsync(FieldTypeChangePlan plan, string commitMessage, CancellationToken ct)
    {
        var field = plan.Field;
        var table = plan.Table;
        var settings = FormulaTypeMap.ParseReferenceSettings(field.Settings)
            ?? throw new ValidationException(new Dictionary<string, string[]> { ["fieldId"] = ["This reference field has no relationship."] });
        var rel = settings.RelationshipId is long relId && _relRepo is not null ? await _relRepo.GetByIdAsync(relId, ct) : null;

        var wasCalculated = !string.IsNullOrWhiteSpace(settings.FormulaExpression);
        settings.ResultTypeCode = plan.TargetTypeCode;
        settings.FormulaExpression = null;
        settings.FormulaResultType = null;

        var newSettings = RelationshipFieldFactory.Serialize(settings);
        var oldSettings = field.Settings;
        var before = FieldSnapshot.From(field);
        var after = before with { Settings = newSettings };

        await _uow.BeginAsync(ct);
        try
        {
            var affected = await _fieldRepo.UpdateAsync(
                field.PublicId, table.Id,
                field.Label, field.Description,
                field.IsRequired, field.DefaultValue,
                field.IsSearchable, field.IsSortable,
                field.IsFilterable, field.IsReportable, field.IsAuditable,
                field.IsUnique, field.IsEncrypted, field.IsAutoFill, newSettings, ct, _uow.Transaction);
            if (affected == 0) throw new NotFoundException("Reference field", field.PublicId);

            await _versionService.CreateVersionIfChangedAsync(
                field.Id, before, after, commitMessage,
                FieldVersionChangeType.Update, restoredFromVersion: null, _uow.Transaction!, ct);

            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }
        field.Settings = newSettings;

        await _refIndexer.ReindexFieldAsync(field.PublicId, ct);
        if (rel is not null) await _refIndexer.ReindexRelationshipAsync(rel.PublicId, ct);

        var label = string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label!;
        await _auditRepo.LogActivityAsync(
            AuditActions.SchemaChanged, AuditEntityTypes.AppField, field.PublicId.ToString(),
            $"Field type changed: {label} from {field.TypeCode} to {plan.TargetTypeCode} in TableName : {table.Name}"
            + (wasCalculated ? " (formula removed, parents kept)" : " (parents kept)"),
            appId: table.AppId,
            oldValues: System.Text.Json.JsonSerializer.Serialize(new { typeCode = field.TypeCode, settings = oldSettings }),
            newValues: System.Text.Json.JsonSerializer.Serialize(new { typeCode = field.TypeCode, resultTypeCode = plan.TargetTypeCode, settings = newSettings, reason = commitMessage }),
            ct: ct, tableId: table.Id);

        return new ChangeFieldTypeResultDto(field.TypeCode, plan.TargetTypeCode, 0, 0, 0, []);
    }
}
