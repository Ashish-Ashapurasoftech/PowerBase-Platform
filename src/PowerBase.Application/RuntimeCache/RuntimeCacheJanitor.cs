using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PowerBase.Application.RuntimeCache;

/// <summary>
/// Phase 2 of the cache plan: the automatic cleanup of the runtime field cache of one tenant (RuntimeCache:Cleanup). The loops that already
/// look after users without a session call <see cref="RunAsync"/> every 10 minutes; this class sweeps a tenant at most every
/// <see cref="RuntimeCacheCleanupOptions.EveryMinutes"/> and writes one log line per sweep that found something. The rules themselves
/// (orphans, stale, unused, idle users, budget) run in <see cref="IRuntimeFieldCacheStore.SweepAsync"/>.
/// </summary>
public sealed class RuntimeCacheJanitor(IRuntimeFieldCacheStore store, IOptions<RuntimeCacheOptions> options, ILogger<RuntimeCacheJanitor> logger)
{
    private static readonly Dictionary<long, DateTime> LastRun = new();

    /// <summary>Sweeps the tenant now unless the cleanup is off or the tenant was swept less than EveryMinutes ago. Null = nothing was run.
    /// A failure is logged and swallowed: the cleanup must never stop the loop that calls it.</summary>
    public async Task<RuntimeCacheSweepResult?> RunAsync(long tenantId, CancellationToken ct = default)
    {
        var o = options.Value;
        if (!o.Enabled || !o.Cleanup.Enabled) return null;
        var every = TimeSpan.FromMinutes(Math.Max(1, o.Cleanup.EveryMinutes));
        lock (LastRun)
        {
            if (LastRun.TryGetValue(tenantId, out var at) && DateTime.UtcNow - at < every) return null;
            LastRun[tenantId] = DateTime.UtcNow;
        }

        RuntimeCacheSweepResult result;
        try { result = await store.SweepAsync(RuntimeCacheSweepSettings.From(o.Cleanup), ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Runtime cache cleanup failed for tenant {TenantId}.", tenantId);
            return null;
        }

        var what = string.Join(", ", result.Rules.Where(r => r.Fields > 0 || r.Rows > 0).Select(r => $"{r.Rule}: {r.Fields} field(s), {r.Rows:N0} row(s)"));
        if (what.Length > 0)
            logger.LogInformation("Runtime cache cleanup{Mode} for tenant {TenantId}: {What}. Before the sweep the cache held {Rows:N0} rows, {UsedGiB:N2} GiB.",
                result.DryRun ? " (DRY RUN, nothing removed)" : string.Empty, tenantId, what, result.TotalRows, result.UsedGiB);
        else
            logger.LogDebug("Runtime cache cleanup for tenant {TenantId}: nothing to remove ({Rows:N0} rows, {UsedGiB:N2} GiB).", tenantId, result.TotalRows, result.UsedGiB);
        if (result.OverBudget)
            logger.LogWarning("Runtime cache of tenant {TenantId} is over its budget of {MaxGiB:N2} GiB ({UsedGiB:N2} GiB before this sweep) and the rules found nothing more to remove.",
                tenantId, o.Cleanup.MaxGiB, result.UsedGiB);
        return result;
    }
}
