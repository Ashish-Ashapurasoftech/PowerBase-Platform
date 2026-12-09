using System.Data;
using System.Text.Json;
using Dapper;
using PowerBase.Application.Compute;
using PowerBase.Domain.Constants;

namespace PowerBase.Infrastructure.Compute;

/// <summary>
/// The parent values of the text Lookups a stored formula reads (<see cref="FormulaPlan.LookupReads"/>): for each row, the live parent's
/// source column through the row's Reference, decrypted when the parent app is encrypted, put in the row under
/// <see cref="LookupParentRead.RowKey"/>. A row with no parent, or whose parent is deleted or missing, gets NULL — what the report shows.
/// Must run before <see cref="ParentKeyValues.ApplyAsync"/>, which replaces a Reference column's parent Id by the parent's key.
/// </summary>
public static class LookupParentValues
{
    /// <summary>Decrypts one value of <paramref name="read"/>'s source column (a no-op for a plain value).</summary>
    public delegate Task<object?> DecryptValue(LookupParentRead read, string cipher, CancellationToken ct);

    public static async Task ApplyAsync(IDbConnection connection, IReadOnlyList<LookupParentRead> reads, IReadOnlyList<IDictionary<string, object?>> rows,
        DecryptValue? decrypt, CancellationToken ct)
    {
        if (reads.Count == 0 || rows.Count == 0) return;
        foreach (var read in reads)
        {
            var parentIds = rows.Select(r => r.TryGetValue(read.ReferenceColumn, out var v) ? ToId(v) : null).OfType<long>().Distinct().ToList();
            var values = new Dictionary<long, object?>();
            foreach (var chunk in parentIds.Chunk(2000))
            {
                var parentRows = await connection.QueryAsync(new CommandDefinition($"""
                        DECLARE @p TABLE (k BIGINT NOT NULL PRIMARY KEY);
                        INSERT INTO @p (k) SELECT DISTINCT k FROM OPENJSON(@ids) WITH (k BIGINT '$');
                        SELECT p.Id, p.{read.SourceColumn} AS v
                        FROM {PhysicalNaming.FullTableName(read.ParentTableId)} p
                        JOIN @p k ON k.k = p.Id
                        WHERE p.IsDeleted = 0
                        """, new { ids = JsonSerializer.Serialize(chunk) }, commandTimeout: 300, cancellationToken: ct));
                foreach (IDictionary<string, object?> p in parentRows)
                {
                    var value = p["v"] is DBNull ? null : p["v"];
                    if (value is string cipher && read.DecryptAppId is not null && decrypt is not null) value = await decrypt(read, cipher, ct);
                    values[Convert.ToInt64(p["Id"])] = value;
                }
            }
            foreach (var row in rows)
                row[read.RowKey] = row.TryGetValue(read.ReferenceColumn, out var v) && ToId(v) is long id ? values.GetValueOrDefault(id) : null;
        }
    }

    private static long? ToId(object? value) => value switch
    {
        null or DBNull => null,
        long l => l,
        int i => i,
        decimal d => (long)d,
        _ => long.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), out var p) ? p : null
    };
}
