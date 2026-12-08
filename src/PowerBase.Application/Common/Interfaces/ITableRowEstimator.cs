namespace PowerBase.Application.Common.Interfaces;

/// <summary>A cheap, approximate row count of a tenant data table, for decisions that only need its order of magnitude (the query guard).</summary>
public interface ITableRowEstimator
{
    /// <summary>
    /// About how many rows <c>data.t_{tableId}</c> holds (catalog row counts: no scan; soft-deleted rows are included, and the figure may
    /// be cached for up to a minute), or <c>null</c> when it cannot be told (no permission, no such table, a failure): callers treat
    /// unknown as "allow".
    /// </summary>
    Task<long?> EstimateRowsAsync(long tableId, CancellationToken ct = default);
}
