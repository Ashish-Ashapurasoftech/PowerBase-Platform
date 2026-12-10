using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>
/// Works out, for a Lookup / Summary / Report Link / Reference field, which role it plays, the type of value it
/// holds (or its parent key's type) and whether Change Type must refuse it — folded into the constraints the
/// <see cref="FieldTypeConversionMatrix"/> reads.
/// </summary>
public static class RelationshipFieldFacts
{
    public static async Task<FieldConversionConstraints> ApplyAsync(
        FieldConversionConstraints baseline, AppTable table, AppField field, IReadOnlyList<AppField> tableFields,
        IRelationshipRepository rels, IAppTableRepository tables, IAppFieldRepository fields, CancellationToken ct)
    {
        // A Lookup / Summary / Report Link / Reference reads as its own role; any other type (Text, a formula, Multi-select, ...)
        // may be a reference field that was unlinked.
        if (field.TypeCode is not ("Lookup" or "Summary" or "Reference") && !baseline.IsSystemField
            && await UnlinkedReferenceAsync(baseline, table, field, tableFields, rels, tables, fields, ct) is { } unlinked)
            return unlinked;

        switch (field.TypeCode)
        {
            case "Lookup":
            {
                var (root, encrypted) = await WalkLookupChainAsync(field, fields, ct);
                // A lookup without a saved result type reads as its root source's value type.
                var valueType = NormalizeOrNull(FieldValueTypes.Of(field) ?? (root is null ? null : FieldValueTypes.Of(root)));
                string? blocked;
                if (valueType == "MultiSelect")
                    blocked = "A multi-select lookup can't change type (Quickbase doesn't allow it either).";
                else if (encrypted)
                    blocked = "This lookup's source field is encrypted; its values can't be kept as plain data yet.";
                else if (valueType is null)
                    blocked = "This lookup's value type is unknown; it can't change type.";
                else
                    blocked = ValueTypeBlockedReason(valueType);
                return baseline with
                {
                    Role = RelationshipRole.Lookup, ValueTypeCode = valueType, RoleBlockedReason = blocked,
                    ValueSourceSettingsJson = root?.Settings,
                };
            }
            case "Summary":
            {
                var settings = FormulaTypeMap.ParseSummarySettings(field.Settings);
                var valueType = NormalizeOrNull(FieldValueTypes.Of(field));
                var blocked = SummaryFunctions.Normalize(settings?.Function) == SummaryFunctions.CombinedText
                    ? "A Combined Text summary can't change type."
                    : await SummarizesEncryptedValuesAsync(settings, fields, ct)
                        ? "This summary's field is encrypted; its values can't be kept as plain data yet."
                        : ValueTypeBlockedReason(valueType);
                return baseline with { Role = RelationshipRole.Summary, ValueTypeCode = valueType, RoleBlockedReason = blocked };
            }
            case "ReportLink":
            {
                var sourceFid = FormulaTypeMap.ParseReportLinkSettings(field.Settings)?.SourceFid;
                var source = sourceFid is null ? null : tableFields.FirstOrDefault(f => f.Fid == sourceFid && f.Id != field.Id);
                // The matched value comes from the source field; a lookup source's display settings are its root's.
                var (lookupRoot, lookupEncrypted) = source is not null && SummaryLookupSources.IsLookup(source)
                    ? await WalkLookupChainAsync(source, fields, ct)
                    : (null, false);
                var settingsField = source is not null && SummaryLookupSources.IsLookup(source) ? lookupRoot : source;
                // Freezing would copy decrypted values into a new column: refused, as for a lookup of an encrypted field.
                var sourceEncrypted = source is not null && (source.IsEncrypted || lookupEncrypted
                    || (source.TypeCode == "Summary"
                        && await SummarizesEncryptedValuesAsync(FormulaTypeMap.ParseSummarySettings(source.Settings), fields, ct)));
                var valueType = NormalizeOrNull(source is null
                    ? "Number"
                    : FieldValueTypes.Of(source)
                      ?? (SummaryLookupSources.IsLookup(source) ? (settingsField is null ? null : FieldValueTypes.Of(settingsField)) : source.TypeCode));
                var blocked = sourceEncrypted
                    ? "This report link's source field is encrypted; its values can't be kept as plain data yet."
                    : valueType is null
                        ? "This report link's value type is unknown; it can't change type."
                        : ValueTypeBlockedReason(valueType);
                return baseline with
                {
                    Role = RelationshipRole.ReportLink, ValueTypeCode = valueType, RoleBlockedReason = blocked,
                    ValueSourceSettingsJson = settingsField?.Settings,
                };
            }
            case "Reference":
            {
                var rel = (await rels.ListByChildTableAsync(table.Id, ct)).FirstOrDefault(r => r.ReferenceFid == field.Fid);
                if (rel is null)
                    return baseline with
                    {
                        Role = RelationshipRole.Reference,
                        RoleBlockedReason = "This reference's relationship is missing; it can't change type.",
                    };
                var keyType = await ReferenceKeyTypeAsync(rel, tables, fields, ct);
                // The hidden Reference of a Lookup used as a reference, or the upstream Reference such a Lookup pulls through.
                var locked = LookupAsReference.FindReferenceLock(tableFields, field);
                return baseline with { Role = RelationshipRole.Reference, ReferenceKeyTypeCode = keyType, RoleBlockedReason = locked };
            }
            default:
                return baseline;
        }
    }

    /// <summary>A field of another type that is still a relationship's reference field (its reference was changed to a type
    /// that doesn't link): the unlinked reference, with the parent's key type it would have to fit to link again. Null otherwise.</summary>
    private static async Task<FieldConversionConstraints?> UnlinkedReferenceAsync(
        FieldConversionConstraints baseline, AppTable table, AppField field, IReadOnlyList<AppField> tableFields,
        IRelationshipRepository rels, IAppTableRepository tables, IAppFieldRepository fields, CancellationToken ct)
    {
        var rel = (await rels.ListByChildTableAsync(table.Id, ct)).FirstOrDefault(r => !r.IsDeleted && r.ReferenceFieldId == field.Id);
        if (rel is null) return null;
        var keyType = await ReferenceKeyTypeAsync(rel, tables, fields, ct);
        var locked = LookupAsReference.FindReferenceLock(tableFields, field);
        return baseline with { Role = RelationshipRole.UnlinkedReference, ReferenceKeyTypeCode = keyType, RoleBlockedReason = locked };
    }

    private static string Normalize(string typeCode) => typeCode == "RecordId" ? "Number" : typeCode;

    private static string? NormalizeOrNull(string? typeCode) => typeCode is null ? null : Normalize(typeCode);

    /// <summary>Why a computed field holding <paramref name="valueType"/> values can't be frozen into a stored column:
    /// a list or compound value (MultiUser, Address, DateRange, NumericRange, MultiSelect, …) isn't a scalar the converter
    /// can read, so it would be kept as raw stored data (ids / JSON). Null when the value type is a supported scalar
    /// (or unknown — the caller decides).</summary>
    internal static string? ValueTypeBlockedReason(string? valueType) =>
        valueType is not null && (!FieldTypeConversionMatrix.IsSupported(valueType) || FieldTypeConversionMatrix.TargetOnlyTypes.Contains(valueType))
            ? $"This field's values ({valueType}) can't be kept as plain data."
            : null;

    /// <summary>The key type of the parent a Reference points at: its display key field, else the parent's key field,
    /// else Record ID# (as Number).</summary>
    private static async Task<string> ReferenceKeyTypeAsync(
        Relationship rel, IAppTableRepository tables, IAppFieldRepository fields, CancellationToken ct)
    {
        var keyFieldId = rel.DisplayKeyFieldId;
        if (keyFieldId is null)
            keyFieldId = (await tables.GetByIdAsync(rel.ParentTableId, ct))?.KeyFieldId;
        if (keyFieldId is null) return "Number";

        var key = await fields.GetByIdInTableAsync(keyFieldId.Value, rel.ParentTableId, ct);
        return key is null ? "Number" : Normalize(FieldValueTypes.Of(key) ?? key.TypeCode);
    }

    /// <summary>True when a summary's value is worked out from an encrypted field's values (its summarized field, or the
    /// field a lookup it summarizes reaches, is encrypted): freezing it would store a value derived from decrypted data
    /// (a Max/Min copies one outright). A Count, Exists or Distinct Count reveals no value and isn't counted.</summary>
    private static async Task<bool> SummarizesEncryptedValuesAsync(SummarySettings? settings, IAppFieldRepository fields, CancellationToken ct)
    {
        if (settings?.ChildTableId is not long tableId || settings.TargetFid is not int fid) return false;
        if (SummaryFunctions.Normalize(settings.Function) is SummaryFunctions.Count or SummaryFunctions.Exists or SummaryFunctions.DistinctCount)
            return false;
        var target = await fields.GetByFidInTableAsync(tableId, fid, ct);
        if (target is null) return false;
        if (target.IsEncrypted) return true;
        return SummaryLookupSources.IsLookup(target) && (await WalkLookupChainAsync(target, fields, ct)).Encrypted;
    }

    /// <summary>The lookup's root source field (following lookup-of-lookup chains; null when a link in the chain is
    /// missing) and whether any source on the way is encrypted.</summary>
    private static async Task<(AppField? Root, bool Encrypted)> WalkLookupChainAsync(AppField lookup, IAppFieldRepository fields, CancellationToken ct)
    {
        var current = lookup;
        for (var depth = 0; depth < LookupChain.MaxLength; depth++)
        {
            var s = FormulaTypeMap.ParseLookupSettings(current.Settings);
            if (s?.SourceTableId is not long tableId || s.SourceFid is not int fid) return (null, false);
            var source = await fields.GetByFidInTableAsync(tableId, fid, ct);
            if (source is null) return (null, false);
            if (source.IsEncrypted) return (source, true);
            if (!SummaryLookupSources.IsLookup(source)) return (source, false);
            current = source;
        }
        return (null, false);
    }
}
