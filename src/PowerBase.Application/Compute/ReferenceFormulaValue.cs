using System;
using System.Collections.Generic;
using System.Linq;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Compute;

/// <summary>Where a stored formula reads a Reference from. <paramref name="KeyField"/> null: the parent's key is Record ID#, so the formula
/// sees the reference's own stored value (the parent Id). Otherwise the formula sees that parent key field's value, read from the parent row.</summary>
public sealed record ReferenceKeySource(long ParentTableId, AppField? KeyField)
{
    public bool IsRecordId => KeyField is null;
}

/// <summary>
/// Which Reference fields a stored formula may read, and how. A formula sees a Reference as the related record's key (FormulaTypeMap.FieldType):
/// the stored parent Record ID# when the parent's key is Record ID#, otherwise the parent's key field, which the report projection reads from
/// the parent row (RelationalProjector, KeyFieldResolver.FormatForSubmit). The stored path reads the same value from the parent row
/// (ParentKeyValues), so the stored value is the one shown. PLAN_Unique_Formula_Reference_Key.md.
/// </summary>
public static class ReferenceFormulaValue
{
    private const int RecordIdFid = 3;

    /// <summary>
    /// The source of each Reference among <paramref name="fields"/> that a stored formula may read, by (table, fid). A Reference missing from
    /// the result may not be read: a calculated Reference, one converted from another field (OriginalFid: a row with no parent shows the
    /// original value in a report), or one whose parent key is itself calculated or Rich Text.
    /// <paramref name="relationships"/> are the relationships whose child table holds those fields; <paramref name="parentTables"/> and
    /// <paramref name="parentFields"/> their parent tables and those tables' fields.
    /// </summary>
    public static IReadOnlyDictionary<FieldKey, ReferenceKeySource> Sources(IEnumerable<AppField> fields, IEnumerable<Relationship> relationships,
        IReadOnlyDictionary<long, AppTable> parentTables, IReadOnlyDictionary<long, IReadOnlyList<AppField>> parentFields)
    {
        var rels = relationships.Where(r => !r.IsDeleted).ToList();
        var result = new Dictionary<FieldKey, ReferenceKeySource>();
        foreach (var field in fields)
        {
            if (field.TypeCode != "Reference" || field.Fid is not int fid) continue;
            if (FormulaTypeMap.ParseReferenceSettings(field.Settings) is not { ParentTableId: long parentId } settings) continue;
            if (IsCalculated(settings) || settings.OriginalFid is not null) continue;
            if (!parentTables.TryGetValue(parentId, out var parent)) continue;
            var rel = settings.RelationshipId is long relId ? rels.FirstOrDefault(r => r.Id == relId) : null;
            rel ??= rels.FirstOrDefault(r => r.ChildTableId == field.AppTableId && r.ReferenceFid == fid);
            var display = Relationships.KeyFieldResolver.ResolveDisplayKey(rel, parent, parentFields.GetValueOrDefault(parentId) ?? []);
            if (display is null || display is { IsSystem: true, Fid: RecordIdFid })
                result[new FieldKey(field.AppTableId, fid)] = new ReferenceKeySource(parentId, null);
            else if (display.Fid is not null && !PhysicalNaming.IsComputedTypeCode(display.TypeCode) && display.TypeCode != "RichText")
                result[new FieldKey(field.AppTableId, fid)] = new ReferenceKeySource(parentId, display);
        }
        return result;
    }

    /// <summary>The keys (table, fid) of the References a formula reads as their stored Record ID# (see <see cref="Sources"/>).</summary>
    public static IReadOnlySet<FieldKey> RecordIdValued(IEnumerable<AppField> fields, IEnumerable<Relationship> relationships,
        IReadOnlyDictionary<long, AppTable> parentTables, IReadOnlyDictionary<long, IReadOnlyList<AppField>> parentFields) =>
        Sources(fields, relationships, parentTables, parentFields).Where(kv => kv.Value.IsRecordId).Select(kv => kv.Key).ToHashSet();

    /// <summary>The Reference's parent table, from its settings.</summary>
    public static long? ParentTableOf(string? referenceSettings) => FormulaTypeMap.ParseReferenceSettings(referenceSettings)?.ParentTableId;

    /// <summary>The parent is worked out per save (a reference formula, or a Lookup used as the reference), not picked by the user.</summary>
    public static bool IsCalculated(string? referenceSettings) =>
        FormulaTypeMap.ParseReferenceSettings(referenceSettings) is { } s && IsCalculated(s);

    /// <summary>Converted from another field: a row without a parent shows the original value in a report.</summary>
    public static bool HasOriginal(string? referenceSettings) =>
        FormulaTypeMap.ParseReferenceSettings(referenceSettings) is { OriginalFid: not null };

    private static bool IsCalculated(Domain.FieldSettings.ReferenceSettings s) =>
        !string.IsNullOrWhiteSpace(s.FormulaExpression) || s.SourceLookupFid is not null;
}
