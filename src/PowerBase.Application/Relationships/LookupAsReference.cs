using System.Text.Json.Nodes;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Relationships;

/// <summary>
/// A child Lookup field used as the reference field of another relationship (Quickbase lets a lookup be the reference). The Lookup
/// stays a Lookup; the relationship gets a hidden calculated Reference (<c>ReferenceSettings.SourceLookupFid</c>) that holds the
/// parent's Record ID, worked out from the Lookup's value (<see cref="CalculatedReferenceResolver"/>), and the Lookup's settings
/// point back to it (<c>LookupSettings.UsedAsReferenceFid</c>).
/// </summary>
public static class LookupAsReference
{
    /// <summary>The value type a Lookup shows (its result type, else its source's type), as a field type code.</summary>
    public static string? ValueTypeCode(AppField lookup)
    {
        var s = FormulaTypeMap.ParseLookupSettings(lookup.Settings);
        return s?.ResultTypeCode ?? s?.SourceTypeCode;
    }

    /// <summary>Why <paramref name="lookup"/> can't be the reference of a relationship whose parent key is <paramref name="keyTypeCode"/>,
    /// or null when it can. The Lookup has to pull a stored field (not a Formula, Summary or another Lookup) through a Reference the
    /// user picks (not a calculated one), its value type has to suit the key, and it can be the reference of one relationship only.</summary>
    public static async Task<string?> FindProblemAsync(
        AppField lookup, IReadOnlyList<AppField> childFields, string keyTypeCode, IAppFieldRepository fieldRepo, CancellationToken ct)
    {
        var s = FormulaTypeMap.ParseLookupSettings(lookup.Settings);
        if (s?.ReferenceFid is not int refFid || s.SourceFid is not int sourceFid || s.SourceTableId is not long sourceTableId)
            return "The lookup field is not complete.";
        if (s.UsedAsReferenceFid is not null)
            return "That lookup field is already the reference of a relationship.";
        var reference = childFields.FirstOrDefault(f => f.Fid == refFid && f.TypeCode == "Reference" && !f.IsDeleted);
        if (reference is null)
            return "The lookup field's relationship no longer exists.";
        if (CalculatedReferenceResolver.IsCalculatedField(reference))
            return "The lookup field pulls through a calculated reference, so it can't decide a parent.";
        var source = (await fieldRepo.ListByTableAsync(sourceTableId, ct)).FirstOrDefault(f => f.Fid == sourceFid && !f.IsDeleted);
        if (source is null || PhysicalNaming.IsComputedTypeCode(source.TypeCode) || source.TypeCode == "Reference")
            return "The lookup field must show a field that holds what the user types (not a formula, summary, lookup or reference).";
        var valueType = ValueTypeCode(lookup) ?? source.TypeCode;
        if (!ReferenceFieldCompatibility.IsAllowed(keyTypeCode, valueType))
            return $"The lookup field's type ({valueType}) does not match the parent's key field ({keyTypeCode}).";
        return null;
    }

    private static string DisplayName(AppField field) => string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label;

    /// <summary>Why <paramref name="field"/> (one of <paramref name="tableFields"/>) can't change type at all, whatever the new type, because of Lookups used as reference fields,
    /// or null: it is such a Lookup, it is the hidden Reference worked out from one, or it is the upstream Reference a Lookup used as a
    /// reference pulls through (deleting the other relationship releases it).</summary>
    public static string? FindReferenceLock(IReadOnlyList<AppField> tableFields, AppField field)
    {
        var name = DisplayName(field);
        if (field.TypeCode == "Lookup" && FormulaTypeMap.ParseLookupSettings(field.Settings)?.UsedAsReferenceFid is not null)
            return $"'{name}' is the reference field of a relationship. Delete that relationship before changing its type.";
        if (field.TypeCode == "Reference" && FormulaTypeMap.ParseReferenceSettings(field.Settings)?.SourceLookupFid is not null)
            return $"'{name}' is worked out from a lookup field used as a reference; its type can't be changed.";
        if (field.Fid is not int fid) return null;

        // The upstream reference can be a Reference or, once its relationship was unlinked, a field of another type.
        var usedByALookupAsReference = tableFields.Any(f =>
            f.TypeCode == "Lookup" && !f.IsDeleted && FormulaTypeMap.ParseLookupSettings(f.Settings) is { } ls
            && ls.ReferenceFid == fid && ls.UsedAsReferenceFid is not null);
        return usedByALookupAsReference
            ? $"'{name}' is used by a lookup field that is the reference of another relationship. Delete that relationship before changing its type."
            : null;
    }

    /// <summary>Why <paramref name="field"/> can't become <paramref name="newTypeCode"/>, or null when it can, as far as Lookups used as
    /// reference fields go: the field is such a Lookup (or its hidden Reference), or a Lookup used as a reference shows it and the new
    /// type no longer suits that relationship's parent key (or has no stored value the Lookup could match).</summary>
    public static async Task<string?> FindTypeChangeProblemAsync(
        AppTable table, AppField field, string newTypeCode,
        IRelationshipRepository relRepo, IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, CancellationToken ct)
    {
        if (string.Equals(field.TypeCode, newTypeCode, StringComparison.OrdinalIgnoreCase)) return null;
        if (FindReferenceLock(await fieldRepo.ListByTableAsync(table.Id, ct), field) is { } locked) return locked;
        var name = DisplayName(field);
        if (field.Fid is not int fid) return null;

        foreach (var childTableId in (await relRepo.ListByParentTableAsync(table.Id, ct)).Where(r => !r.IsDeleted).Select(r => r.ChildTableId).Distinct())
        {
            var childFields = await fieldRepo.ListByTableAsync(childTableId, ct);
            foreach (var lookup in childFields.Where(f => f.TypeCode == "Lookup" && !f.IsDeleted))
            {
                var ls = FormulaTypeMap.ParseLookupSettings(lookup.Settings);
                if (ls?.UsedAsReferenceFid is not int hiddenFid || ls.SourceTableId != table.Id || ls.SourceFid != fid) continue;
                var hidden = childFields.FirstOrDefault(f => f.Fid == hiddenFid && f.TypeCode == "Reference" && !f.IsDeleted);
                if (FormulaTypeMap.ParseReferenceSettings(hidden?.Settings)?.RelationshipId is not long relId) continue;
                var rel = await relRepo.GetByIdAsync(relId, ct);
                if (rel is null || rel.IsDeleted) continue;
                var parent = await tableRepo.GetByIdAsync(rel.ParentTableId, ct);
                var key = KeyFieldResolver.ResolveDisplayKey(rel, parent, await fieldRepo.ListByTableAsync(parent.Id, ct));
                var keyTypeCode = key is null || key.Fid == 3 ? "Number" : key.TypeCode;
                var lookupName = string.IsNullOrWhiteSpace(lookup.Label) ? lookup.Name : lookup.Label;
                if (PhysicalNaming.IsComputedTypeCode(newTypeCode) || newTypeCode == "Reference"
                    || !ReferenceFieldCompatibility.IsAllowed(keyTypeCode, newTypeCode))
                    return $"The lookup field '{lookupName}' shows '{name}' and is the reference field of the {parent.Name} relationship, " +
                           $"whose key is {keyTypeCode}. Delete that relationship before changing '{name}' to {newTypeCode}.";
            }
        }
        return null;
    }

    /// <summary>Sets (or, with null, clears) <c>LookupSettings.UsedAsReferenceFid</c> on <paramref name="lookup"/>, keeping every other setting.</summary>
    public static async Task SetUsedAsReferenceAsync(IAppFieldRepository fieldRepo, AppField lookup, int? referenceFid, CancellationToken ct)
    {
        var node = (string.IsNullOrWhiteSpace(lookup.Settings) ? null : JsonNode.Parse(lookup.Settings) as JsonObject) ?? new JsonObject();
        // Settings are camelCase; drop any other casing of the key so only one copy is left.
        foreach (var key in node.Select(p => p.Key).Where(k => string.Equals(k, "usedAsReferenceFid", StringComparison.OrdinalIgnoreCase)).ToList())
            node.Remove(key);
        if (referenceFid is int fid) node["usedAsReferenceFid"] = fid;
        lookup.Settings = node.ToJsonString();
        await fieldRepo.UpdateSettingsAsync(lookup.Id, lookup.Settings, ct);
    }
}
