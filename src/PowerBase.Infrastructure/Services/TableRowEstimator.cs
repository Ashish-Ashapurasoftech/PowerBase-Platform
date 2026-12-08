using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// <see cref="ITableRowEstimator"/> from the catalog: the clustered index / heap row count of <c>data.t_{id}</c> in <c>sys.partitions</c>
/// (no scan; visible to a tenant login, unlike <c>sys.dm_db_partition_stats</c>, which needs VIEW DATABASE STATE). Approximate —
/// soft-deleted rows are counted — and cached for a minute per tenant and table, so the guard costs a request one dictionary lookup.
/// Any failure, or a table the login cannot see, is "unknown" (null), which the guard reads as "allow".
/// </summary>
public sealed class TableRowEstimator : ITableRowEstimator
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);

    internal const string EstimateSql = """
        SELECT SUM(p.rows)
        FROM sys.partitions p
        WHERE p.object_id = OBJECT_ID(@tableName) AND p.index_id IN (0, 1)
        """;

    private sealed record Estimate(long? Rows);

    private readonly ITenantConnectionFactory _connections;
    private readonly IQueryContext _queryContext;
    private readonly IMemoryCache _cache;
    private readonly ILogger<TableRowEstimator>? _logger;

    public TableRowEstimator(ITenantConnectionFactory connections, IQueryContext queryContext, IMemoryCache cache, ILogger<TableRowEstimator>? logger = null)
    {
        _connections = connections;
        _queryContext = queryContext;
        _cache = cache;
        _logger = logger;
    }

    public async Task<long?> EstimateRowsAsync(long tableId, CancellationToken ct = default)
    {
        var key = $"qg:rows:{_queryContext.TenantId}:{tableId}";
        if (_cache.TryGetValue(key, out Estimate? hit) && hit is not null) return hit.Rows;

        long? rows = null;
        try
        {
            await using var connection = await _connections.CreateAsync(ct);
            rows = await connection.ExecuteScalarAsync<long?>(
                new CommandDefinition(EstimateSql, new { tableName = PhysicalNaming.FullTableName(tableId) }, commandTimeout: 5, cancellationToken: ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "[QueryGuard] row estimate of table {TableId} failed: unknown", tableId);
        }

        // Unknown is remembered too, so a login that cannot read the catalog is not asked on every request.
        _cache.Set(key, new Estimate(rows), CacheFor);
        return rows;
    }
}
