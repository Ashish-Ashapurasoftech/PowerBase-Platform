using System.Data;
using System.Text.Json;
using Dapper;
using PowerBase.Application.Compute;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Infrastructure.Compute;

/// <summary>
/// A stored (unique) formula that reads a Reference whose parent has a custom key sees the parent's key value, as the report projection does
/// (RelationalProjector: KeyFieldResolver.FormatForSubmit of the live parent's key). The save, the "Check existing entries" scan and the
/// worker all read the rows, then call <see cref="ApplyAsync"/>, so the three work the formula out from the same values.
/// PLAN_Unique_Formula_Reference_Key.md.
/// </summary>
public static class ParentKeyValues
{
    /// <summary>Decrypts the key column of parent rows read for <paramref name="read"/> (rows keyed by <see cref="ParentKeyRead.KeyColumn"/>).</summary>
    public delegate Task DecryptKeys(ParentKeyRead read, IReadOnlyList<IDictionary<string, object?>> parentRows, CancellationToken ct);

    /// <summary>
    /// Replaces, in each row, the Reference column of every <paramref name="reads"/> (the parent Id) with the live parent's key value. A row
    /// whose parent is missing, deleted or has no key value keeps the Id, exactly as the projection leaves it.
    /// </summary>
    public static async Task ApplyAsync(IDbConnection connection, IDbTransaction? transaction, IReadOnlyList<ParentKeyRead> reads,
        IReadOnlyList<IDictionary<string, object?>> rows, DecryptKeys? decrypt, CancellationToken ct)
    {
        if (reads.Count == 0 || rows.Count == 0) return;
        foreach (var read in reads)
        {
            var parentIds = rows.Select(r => r.TryGetValue(read.ReferenceColumn, out var v) ? ToId(v) : null).OfType<long>().Distinct().ToList();
            if (parentIds.Count == 0) continue;
            var keys = new Dictionary<long, object?>();
            foreach (var chunk in parentIds.Chunk(2000))
            {
                var parentRows = (await connection.QueryAsync(new CommandDefinition($"""
                        SELECT p.Id, p.{read.KeyColumn}
                        FROM {PhysicalNaming.FullTableName(read.ParentTableId)} p
                        WHERE p.IsDeleted = 0 AND p.Id IN (SELECT k FROM OPENJSON(@ids) WITH (k BIGINT '$'))
                        """, new { ids = JsonSerializer.Serialize(chunk) }, transaction, commandTimeout: 300, cancellationToken: ct)))
                    .Select(r => (IDictionary<string, object?>)((IDictionary<string, object?>)r).ToDictionary(kv => kv.Key, kv => kv.Value is DBNull ? null : kv.Value))
                    .ToList();
                if (decrypt is not null && read.DecryptAppId is not null) await decrypt(read, parentRows, ct);
                foreach (var p in parentRows) keys[Convert.ToInt64(p["Id"])] = p[read.KeyColumn];
            }
            foreach (var row in rows)
                if (row.TryGetValue(read.ReferenceColumn, out var v) && ToId(v) is long id && keys.TryGetValue(id, out var key) && key is not null)
                    row[read.ReferenceColumn] = KeyFieldResolver.FormatForSubmit(key);
        }
    }

    /// <summary>
    /// The <see cref="ParentKeyRead"/>s of a formula reading <paramref name="reads"/> on <paramref name="tableFields"/>, for a caller with no
    /// ComputeSchema (the save): References whose parent's key (ReferenceFormulaValue.Sources) is a field other than Record ID#.
    /// The key may hold ciphertext of the parent's app: the caller's decrypt decides (it is a no-op for a plain field).
    /// </summary>
    public static async Task<IReadOnlyList<ParentKeyRead>> ResolveAsync(IDbConnection connection, IDbTransaction? transaction,
        IReadOnlyList<AppField> tableFields, IEnumerable<int> reads, CancellationToken ct)
    {
        var references = reads.Distinct().Select(r => tableFields.FirstOrDefault(f => f.Fid == r)).OfType<AppField>()
            .Where(f => f.TypeCode == "Reference").ToList();
        if (references.Count == 0) return [];
        var parentIds = references.Select(f => ReferenceFormulaValue.ParentTableOf(f.Settings)).OfType<long>().Distinct().ToList();
        if (parentIds.Count == 0) return [];
        var childTableId = references[0].AppTableId;

        using var grid = await connection.QueryMultipleAsync(new CommandDefinition("""
            SELECT r.Id, r.ParentTableId, r.ChildTableId, r.ReferenceFid, r.DisplayKeyFieldId
            FROM meta.Relationship r
            WHERE r.ChildTableId = @childTableId AND r.IsDeleted = 0;

            SELECT t.Id, t.AppId, t.KeyFieldId
            FROM meta.AppTable t
            WHERE t.Id IN @parentIds AND t.IsDeleted = 0;

            SELECT af.Id, af.AppTableId, ft.Code AS TypeCode, af.Fid, af.Name, af.Label, af.Settings, af.IsEncrypted, af.IsSystem, af.PhysicalColumnName,
                   af.IsUnique
            FROM meta.AppField af
            JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
            WHERE af.AppTableId IN @parentIds AND af.IsDeleted = 0;
            """, new { childTableId, parentIds }, transaction, cancellationToken: ct));
        var relationships = (await grid.ReadAsync<Relationship>()).AsList();
        var parents = (await grid.ReadAsync<AppTable>()).ToDictionary(t => t.Id);
        var parentFields = (await grid.ReadAsync<AppField>()).GroupBy(f => f.AppTableId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<AppField>)g.ToList());

        var sources = ReferenceFormulaValue.Sources(references, relationships, parents, parentFields);
        var result = new List<ParentKeyRead>();
        foreach (var reference in references)
            if (sources.GetValueOrDefault(new FieldKey(reference.AppTableId, reference.Fid!.Value)) is { KeyField: { } key } source)
                result.Add(new ParentKeyRead(reference.Fid!.Value, reference.PhysicalColumnName ?? PhysicalNaming.ColumnName(reference.Fid!.Value),
                    source.ParentTableId, key, parents[source.ParentTableId].AppId));
        return result;
    }

    private static long? ToId(object? value) => value switch
    {
        null => null,
        long l => l,
        int i => i,
        decimal d => (long)d,
        _ => long.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), out var p) ? p : null
    };
}
