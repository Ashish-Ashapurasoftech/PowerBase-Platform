using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>The Change Type → Lookup pickers: the field's own value type and, per linked relationship its table is the child of,
/// the parent fields of that type (spec 2026-12-09-change-type-to-lookup §5.2).</summary>
public sealed record LookupTargetOptionsDto(string? FieldValueTypeCode, IReadOnlyList<LookupReferenceOption> References);

public sealed class GetLookupTargetOptionsQueryHandler
{
    private readonly IRelationshipRepository _relRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;

    public GetLookupTargetOptionsQueryHandler(IRelationshipRepository relRepo, IAppTableRepository tableRepo, IAppFieldRepository fieldRepo)
    {
        _relRepo = relRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
    }

    public async Task<LookupTargetOptionsDto> HandleAsync(Guid tablePublicId, Guid fieldPublicId, CancellationToken ct = default)
    {
        var table = await _tableRepo.GetByPublicIdAsync(tablePublicId, ct);
        var field = await _fieldRepo.GetByPublicIdAsync(fieldPublicId, ct);
        if (field is null || field.IsDeleted || field.AppTableId != table.Id)
            throw new NotFoundException("Field", fieldPublicId);

        var valueType = FieldValueTypes.Of(field);
        // Relationship fields (a reference, linked or not, a lookup, summary or report link) and system fields can't become a lookup.
        var isRelationshipField = field.IsSystem
            || field.TypeCode is "Reference" or "Lookup" or "Summary" or "ReportLink"
            || (await _relRepo.ListByChildTableAsync(table.Id, ct)).Any(r => r.ReferenceFieldId == field.Id);
        if (isRelationshipField) return new LookupTargetOptionsDto(valueType, []);

        return new LookupTargetOptionsDto(valueType, await LookupTargetSources.ListAsync(table, field, _relRepo, _tableRepo, _fieldRepo, ct));
    }
}
