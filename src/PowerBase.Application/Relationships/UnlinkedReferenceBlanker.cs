using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Relationships;

/// <summary>
/// Quickbase: when a parent's key changes, an unlinked reference field (a relationship's reference field whose type is no
/// longer Reference, see <see cref="ReferenceLinkState"/>) ends up blank — its stored values were key values of the old key and
/// mean nothing against the new one; nothing relinks them. Linked references hold parent row ids and are left alone.
/// </summary>
public static class UnlinkedReferenceBlanker
{
    /// <summary>Blanks the column of the unlinked reference field of each of <paramref name="relationships"/> (the caller
    /// passes the relationships of <paramref name="parent"/> whose key changed). The field keeps its type, settings (including
    /// the reserved <c>unlinkedReference</c> key) and flags; only the values go, and its search-index copies are refreshed. A field
    /// without a column (Report Link, formula) has nothing to blank. Best effort per field: one that fails is recorded in the result and
    /// the others still run (the key change is already saved and can't be retried).</summary>
    public static async Task<UnlinkedBlankResult> BlankForParentAsync(
        AppTable parent, IEnumerable<Relationship> relationships,
        IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IFieldTypeRepository fieldTypes,
        ISchemaEngineService schemaEngine, IFieldColumnConversionService columns, IFieldSearchRefresher searchRefresher,
        CancellationToken ct = default)
    {
        var blanked = new List<string>();
        var failed = new List<UnlinkedBlankFailure>();
        foreach (var rel in relationships.Where(r => r.ParentTableId == parent.Id))
        {
            AppField? field = null;
            try
            {
                var childFields = await fieldRepo.ListByTableAsync(rel.ChildTableId, ct);
                field = childFields.FirstOrDefault(f => f.Fid == rel.ReferenceFid);
                if (field is null || field.IsDeleted || ReferenceLinkState.IsLinked(field) || PhysicalNaming.IsComputedTypeCode(field.TypeCode)) continue;

                var childTable = await tableRepo.GetByIdAsync(rel.ChildTableId, ct);
                var type = childTable is null ? null : await fieldTypes.GetByCodeAsync(field.TypeCode, ct);
                if (childTable is null || type is null) continue;

                // Same type, settings and flags; every stored value becomes null (an encrypted column is rewritten with nothing in it).
                var metadata = new FieldTypeMetadata(type.Id, type.SqlDataType, field.Settings, field.DefaultValue, field.IsUnique, field.IsRequired, field.TypeCode);
                var result = await columns.ConvertAsync(childTable, field, metadata, raw => new ConvertedValue(null, !IsBlank(raw)), ct);
                blanked.Add(LabelOf(field));

                // The rewrite drops the column's indexes; a Unique one is rebuilt (an all-blank column can't repeat).
                if (field.IsUnique && result.DroppedIndexes.Count > 0)
                    await schemaEngine.SetUniqueAsync(childTable, field, true, ct);

                // Stored values changed, so their indexed copies are stale (never throws).
                if ((field.IsSearchable || field.IsFilterable) && field.Fid is int fid)
                    await searchRefresher.RefreshAsync(childTable, fid, field.TypeCode, null, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not yet counted as blanked when ConvertAsync itself threw; a later step (index rebuild) failing leaves it in "blanked" too.
                failed.Add(new UnlinkedBlankFailure(field is null ? $"field {rel.ReferenceFid}" : LabelOf(field), ex));
            }
        }
        return new UnlinkedBlankResult(blanked, failed);
    }

    private static string LabelOf(AppField field) => string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label!;

    private static bool IsBlank(object? raw) => raw is null || raw is string s && s.Length == 0;
}

/// <summary>Which unlinked reference fields were blanked and which could not be (with why).</summary>
public sealed record UnlinkedBlankResult(IReadOnlyList<string> Blanked, IReadOnlyList<UnlinkedBlankFailure> Failed)
{
    /// <summary>The audit text for what happened, or null when nothing was blanked or failed.</summary>
    public string? AuditText()
    {
        var parts = new List<string>();
        if (Blanked.Count > 0) parts.Add($"Blanked unlinked reference fields: {string.Join(", ", Blanked)}");
        if (Failed.Count > 0) parts.Add($"Could not blank: {string.Join(", ", Failed.Select(f => f.FieldLabel))}");
        return parts.Count == 0 ? null : string.Join(". ", parts);
    }
}

public sealed record UnlinkedBlankFailure(string FieldLabel, Exception Error);
