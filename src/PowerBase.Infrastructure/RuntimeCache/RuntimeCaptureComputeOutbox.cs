using System.Data;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.RuntimeCache;
using PowerBase.Infrastructure.Compute;

namespace PowerBase.Infrastructure.RuntimeCache;

/// <summary>
/// Runtime field cache, P6 (decision D1): wraps the stored-column outbox so that EVERY write path that records a change for stored columns
/// (form / grid saves, mass updates, deletes, relinks, imports, copies) also records it for the runtime cache — in the same transaction,
/// with no change to any write path. Change capture is on when either feature is on; what the stored-column outbox writes and publishes is
/// exactly as before (its own switch still decides). Registered in the API only.
/// </summary>
public sealed class RuntimeCaptureComputeOutbox(
    ComputeOutboxRepository inner, IRuntimeFieldCacheStore cache, IRuntimeCacheQueue queue, IQueryContext queryContext,
    IOptions<RuntimeCacheOptions> options) : IComputeOutbox
{
    public async Task<bool> AddAsync(IReadOnlyCollection<ComputeChange> changes, IDbTransaction? transaction, CancellationToken ct = default)
    {
        if (options.Value.Enabled && changes.Count > 0)
        {
            await cache.AddChangesAsync(changes, transaction, ct);
            queue.NotifyChanged(queryContext.TenantId);
        }
        return await inner.AddAsync(changes, transaction, ct);
    }

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) => options.Value.Enabled || await inner.IsEnabledAsync(ct);

    public Task<IReadOnlyList<ComputeOutboxEntry>> ClaimDueAsync(int max, TimeSpan grace, TimeSpan retryAfter, int maxAttempts, CancellationToken ct = default) =>
        inner.ClaimDueAsync(max, grace, retryAfter, maxAttempts, ct);
    public Task RecordFailureAsync(IReadOnlyCollection<long> ids, string error, CancellationToken ct = default) => inner.RecordFailureAsync(ids, error, ct);
    public Task<IReadOnlyDictionary<long, long>> CountPendingByTableAsync(CancellationToken ct = default) => inner.CountPendingByTableAsync(ct);
    public Task<long> CountPendingAsync(long tableId, CancellationToken ct = default) => inner.CountPendingAsync(tableId, ct);
    public Task<ComputeOutboxStats> GetStatsAsync(int maxAttempts, CancellationToken ct = default) => inner.GetStatsAsync(maxAttempts, ct);
    public Task<int> ReleaseParkedAsync(int maxAttempts, CancellationToken ct = default) => inner.ReleaseParkedAsync(maxAttempts, ct);
    public Task<int> PurgeOlderThanAsync(TimeSpan olderThan, CancellationToken ct = default) => inner.PurgeOlderThanAsync(olderThan, ct);
}
