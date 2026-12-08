namespace PowerBase.API.Models.Fields;

/// <summary>Full detail for a single field (GET tables/{tableId}/fields/{fieldId}) — excludes
/// PhysicalColumnName, an internal storage detail not shown to API consumers.</summary>
public class FieldDetailResponse
{
    public long Id { get; init; }
    public Guid PublicId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Label { get; init; }
    public string? Description { get; init; }
    public string TypeCode { get; init; } = string.Empty;
    public string? DefaultValue { get; init; }
    public bool IsRequired { get; init; }
    public bool IsSearchable { get; init; }
    public bool IsSortable { get; init; }
    public bool IsFilterable { get; init; }
    public bool IsReportable { get; init; }
    public bool IsAuditable { get; init; }

    public bool IsUnique { get; init; }
    public bool IsSystem { get; init; }

    public bool IsEncrypted { get; init; }
    public bool IsAutoFill { get; init; }
    /// <summary>Snapshot field: Fid of the source field captured once at record creation; null when this is not a snapshot field.</summary>
    public int? SnapshotSourceFid { get; init; }
    public bool SnapshotEditable { get; init; }
    public bool IsSharedValues { get; init; }
    public int? Fid { get; init; }
    public string? Settings { get; init; }
    public DateTime CreatedOn { get; init; }

    /// <summary>True if this field's table has at least one non-deleted record. Drives whether the
    /// Encrypt-field toggle can still be changed on the Field Detail page — toggling encryption
    /// after data exists would leave the column in a mixed plaintext/ciphertext state.</summary>
    public bool HasRecords { get; init; }

    /// <summary>True if this is its table's key field (Set Key).</summary>
    public bool IsKeyField { get; init; }

    /// <summary>The relationships that use this field as their parent key, as "Employees → Department". Together
    /// with <see cref="IsKeyField"/> this says why Unique can't be turned off on the Field Detail page.</summary>
    public IReadOnlyList<string> RelationshipKeyUsages { get; init; } = [];

    /// <summary>Formula fields only (null otherwise): the stored column c_{fid} is built and Ready. A unique formula is checked on that column,
    /// so the Field Detail page offers Unique only once this is true (an already-unique formula stays editable).</summary>
    public bool? StoredReady { get; init; }
}
