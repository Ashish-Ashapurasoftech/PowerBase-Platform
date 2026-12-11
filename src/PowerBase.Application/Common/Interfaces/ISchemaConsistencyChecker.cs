namespace PowerBase.Application.Common.Interfaces;

/// <summary>A live field or table row whose physical storage is missing (see docs/incidents/ghost-field-2026-12-10).</summary>
public sealed record SchemaInconsistency(string Kind, long TableId, string? TableName, long? FieldId, int? Fid, string? FieldName, string? TypeCode);

/// <summary>
/// Read-only check of the current tenant database: field rows without their column (ghost fields, also range fields without their end
/// column) and table rows without their data table. It reports; it never repairs. Repairs follow the runbook after a person has looked.
/// </summary>
public interface ISchemaConsistencyChecker
{
    Task<IReadOnlyList<SchemaInconsistency>> CheckAsync(CancellationToken ct = default);
}
