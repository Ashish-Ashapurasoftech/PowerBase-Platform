using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>
/// Change Type → Lookup (spec 2026-12-09-change-type-to-lookup §5.2): the relationships a regular field's table is the child of
/// (reference linked) and, for each, the parent fields of the same type the field could look up. Same option rules as a Lookup's
/// "Lookup field options" (GetLookupSourceOptionsQueryHandler), for a field that isn't a lookup yet. Read-only.
/// </summary>
public static class LookupTargetSources
{
    public const string NoRelationshipMessage = "This table isn't the child of a linked relationship, so there is nothing to look up.";
    public const string NoSameTypeFieldMessage = "No field of the same type on a parent table to look up.";

    /// <summary>One entry per linked relationship this table is the child of, with the same-type parent fields (may be empty).</summary>
    public static Task<IReadOnlyList<LookupReferenceOption>> ListAsync(
        AppTable table, AppField field, IRelationshipRepository rels, IAppTableRepository tables, IAppFieldRepository fields,
        CancellationToken ct) => ListAsync(table, field, rels, tables, fields, firstOnly: false, ct);

    /// <param name="firstOnly">Stop at the first same-type parent field (enough to know "Lookup" can be offered).</param>
    private static async Task<IReadOnlyList<LookupReferenceOption>> ListAsync(
        AppTable table, AppField field, IRelationshipRepository rels, IAppTableRepository tables, IAppFieldRepository fields,
        bool firstOnly, CancellationToken ct)
    {
        var fieldType = FieldValueTypes.Of(field);
        var childFields = await fields.ListByTableAsync(table.Id, ct);
        var references = new List<LookupReferenceOption>();
        foreach (var rel in await rels.ListByChildTableAsync(table.Id, ct))
        {
            var reference = childFields.FirstOrDefault(f => f.Id == rel.ReferenceFieldId && !f.IsDeleted);
            if (reference is null || !ReferenceLinkState.IsLinked(childFields, rel.ReferenceFid)) continue;
            AppTable parent;
            try
            {
                parent = await tables.GetByIdAsync(rel.ParentTableId, ct);
            }
            catch (NotFoundException)
            {
                continue;   // a relationship whose parent table is gone has nothing to look up
            }
            var values = new List<LookupValueFieldOption>();
            foreach (var source in await fields.ListByTableAsync(parent.Id, ct))
            {
                if (source.IsDeleted || !LookupSourceCompatibility.CanBeSource(source) || source.Id == field.Id) continue;
                if (await ResultTypeAsync(source, field, fields, ct) is not { } resultType) continue;
                if (!LookupSourceCompatibility.IsCompatible(fieldType, resultType)) continue;
                values.Add(new LookupValueFieldOption(source.Fid!.Value, Display(source), source.TypeCode, resultType));
                if (firstOnly) break;
            }
            references.Add(new LookupReferenceOption(
                rel.PublicId, rel.ReferenceFid,
                // A hidden Reference made from a Lookup is shown as that Lookup (the reference field the user picked).
                FormulaTypeMap.ParseReferenceSettings(reference.Settings)?.SourceLookupFid is int lookupFid
                    && childFields.FirstOrDefault(f => f.Fid == lookupFid && !f.IsDeleted) is { } usedLookup ? Display(usedLookup) : Display(reference),
                parent.PublicId, parent.Name,
                values.OrderBy(v => v.Label, StringComparer.OrdinalIgnoreCase).ToList()));
            if (firstOnly && values.Count > 0) break;
        }
        return references.OrderBy(r => r.ReferenceFieldLabel, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Sets <see cref="FieldConversionConstraints.CanBecomeLookup"/> (and the reason when not) for a regular field.
    /// Relationship fields and system fields are returned unchanged: the matrix refuses them anyway.</summary>
    public static async Task<FieldConversionConstraints> ApplyAsync(
        FieldConversionConstraints constraints, AppTable table, AppField field,
        IRelationshipRepository rels, IAppTableRepository tables, IAppFieldRepository fields, CancellationToken ct)
    {
        if (constraints.Role != RelationshipRole.None || constraints.IsSystemField || field.IsSystem) return constraints;
        // A key (or a unique-locked field) is refused by the matrix anyway: don't read the parent tables for it.
        if (constraints.IsRelationshipKey || constraints.IsUniqueLocked) return constraints with { CanBecomeLookup = false };
        var options = await ListAsync(table, field, rels, tables, fields, firstOnly: true, ct);
        if (options.Count == 0) return constraints with { CanBecomeLookup = false, LookupBlockedReason = NoRelationshipMessage };
        return options.Any(o => o.ValueFields.Count > 0)
            ? constraints with { CanBecomeLookup = true, LookupBlockedReason = null }
            : constraints with { CanBecomeLookup = false, LookupBlockedReason = NoSameTypeFieldMessage };
    }

    /// <summary>The type of value a lookup of <paramref name="source"/> would show, or null when it can't be the source (its chain
    /// reaches <paramref name="field"/>, or is too long).</summary>
    private static async Task<string?> ResultTypeAsync(AppField source, AppField field, IAppFieldRepository fields, CancellationToken ct)
    {
        if (await LookupSourceRules.ChainReachesAsync(source, field.Id, fields, ct)) return null;
        try
        {
            return (await LookupChain.ResolveForNewLookupAsync(source, null, fields, ct)).ResultTypeCode;
        }
        catch (ValidationException)
        {
            return null;
        }
    }

    private static string Display(AppField f) => string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label!;
}
