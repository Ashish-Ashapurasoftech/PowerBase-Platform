using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Fields.TypeConversion;

public sealed record GetFieldTypeChangeTargetsQuery(Guid TablePublicId, Guid FieldPublicId);

/// <summary>The "to:" dropdown of the Change Type page: every type this field may become, in catalog order,
/// limited to types this tenant's catalog actually has.</summary>
public sealed class GetFieldTypeChangeTargetsQueryHandler
{
    private readonly FieldTypeChangePlanner _planner;
    private readonly FieldTypeChangeAnalyzer _analyzer;
    private readonly IFieldTypeRepository _fieldTypeRepo;

    public GetFieldTypeChangeTargetsQueryHandler(FieldTypeChangePlanner planner, FieldTypeChangeAnalyzer analyzer, IFieldTypeRepository fieldTypeRepo)
    {
        _planner = planner;
        _analyzer = analyzer;
        _fieldTypeRepo = fieldTypeRepo;
    }

    public async Task<FieldTypeChangeTargetsDto> HandleAsync(GetFieldTypeChangeTargetsQuery query, CancellationToken ct = default)
    {
        var (table, field) = await _planner.LoadFieldAsync(query.TablePublicId, query.FieldPublicId, ct);
        var constraints = await _analyzer.GetConstraintsAsync(table, field, ct);
        var catalog = await _fieldTypeRepo.ListAllAsync(ct);

        var targets = BuildTargets(field.TypeCode, constraints, catalog);

        var currentName = catalog.FirstOrDefault(t => t.Code == field.TypeCode)?.DisplayName ?? field.TypeCode;
        string? reason = null;
        if (!targets.Any(t => t.BlockedReason is null))
            reason = FieldTypeConversionMatrix.Check(field.TypeCode, "Text", constraints).BlockedReason
                     ?? "This field's type can't be changed.";

        return new FieldTypeChangeTargetsDto(field.TypeCode, currentName, targets.Any(t => t.BlockedReason is null), reason, targets);
    }

    /// <summary>The dropdown entries in catalog order. Most fields list only the types they may become; a relationship's
    /// reference field (linked or unlinked) lists every type the matrix checks, the ones it can't become carrying their reason.</summary>
    public static List<FieldTypeChangeTargetDto> BuildTargets(
        string sourceTypeCode, FieldConversionConstraints constraints, IEnumerable<FieldType> catalog)
    {
        var includeBlocked = constraints.Role is RelationshipRole.Reference or RelationshipRole.UnlinkedReference
            && !constraints.IsSystemField && constraints.RoleBlockedReason is null && sourceTypeCode != "MultiSelect";
        var checks = FieldTypeConversionMatrix.AllSupportedTypes
            .Select(t => FieldTypeConversionMatrix.Check(sourceTypeCode, t, constraints))
            // A reference field lists every type with its reason, but not "Lookup": it can never become one, and the list stays as before.
            .Where(c => c.IsAllowed || (includeBlocked && c.TargetTypeCode != FieldTypeConversionMatrix.LookupTypeCode))
            .ToDictionary(c => c.TargetTypeCode);
        return catalog
            .Where(t => checks.ContainsKey(t.Code))
            .Select(t =>
            {
                var c = checks[t.Code];
                return c.IsAllowed
                    ? new FieldTypeChangeTargetDto(t.Code, t.DisplayName, t.Category, t.Icon, c.Kind.ToString()!, c.Loss.ToString()!)
                    : new FieldTypeChangeTargetDto(t.Code, t.DisplayName, t.Category, t.Icon, "None", "None", c.BlockedReason);
            })
            .ToList();
    }
}
