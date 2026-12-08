using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PowerBase.Application.Compute;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.RuntimeCache;

/// <summary>
/// Phase P7 of PLAN_Runtime_Field_Cache.md: whether a report must wait for its runtime field cache ("Preparing the report, please wait…").
/// A report waits only for the fields the background warm-up builds for it (its saved filters / group levels, kinds Shared and
/// UserPerRecord, a cacheable value type), only while a build or this report's own job is running or was queued within
/// <see cref="WaitForQueuedJob"/>, and never for a failed build — so it ends when the job ends. Anything else runs at once on the dynamic path (always correct).
/// </summary>
public static class RuntimeReportReadiness
{
    /// <summary>How long a report waits for a queued warm-up that has not started any build yet.</summary>
    public static readonly TimeSpan WaitForQueuedJob = TimeSpan.FromMinutes(2);

    /// <summary>A warm-up queued less than this long ago is not queued again (the report runs on the dynamic path meanwhile).</summary>
    public static readonly TimeSpan RequeueAfter = TimeSpan.FromMinutes(10);

    /// <summary>Null = run the report now; otherwise the percentage of its cached fields that are ready (0–99).</summary>
    public static async Task<int?> PreparingPercentAsync(Report report, AppTable table, IReadOnlyList<AppField> allFields, long tenantId, long userId,
        IMaterializedFieldState materialized, IRuntimeFieldCacheStore store, IRuntimeCacheQueue queue, CancellationToken ct = default, DateTime? utcNow = null)
    {
        if (!store.IsEnabled) return null;
        var runtimeIds = await materialized.RuntimeFieldIdsAsync(ct);
        if (runtimeIds.Count == 0) return null;

        var fields = allFields.Where(f => f.AppTableId == table.Id)
            .Select(f => runtimeIds.Contains(f.Id) ? WithMode(f) : f).ToList();
        var scan = RuntimeFieldUsageScanner.Scan(
            new ComputeSchema(fields, new Dictionary<long, long> { [table.Id] = table.AppId }, new HashSet<long>()), [report]);
        var wanted = scan.Group1
            .Where(u => u.Field.Kind is RuntimeFieldKind.Shared or RuntimeFieldKind.UserPerRecord
                        && fields.FirstOrDefault(f => f.Fid == u.Field.Key.Fid) is { } f
                        && RuntimeCacheValues.Column(RuntimeCacheValues.ValueType(f)) is not null)
            .Select(u => u.Field.Key.Fid)
            .ToList();
        if (wanted.Count == 0) return null;

        var states = await store.StatesAsync(table.Id, [0L, userId], ct);
        RuntimeCacheStatus? StateOf(int fid, long key) => states.TryGetValue((key, fid), out var s) ? s : null;
        bool Has(int fid, RuntimeCacheStatus s) => StateOf(fid, 0) == s || StateOf(fid, userId) == s;

        var ready = wanted.Count(fid => Has(fid, RuntimeCacheStatus.Ready));
        var pending = wanted.Where(fid => !Has(fid, RuntimeCacheStatus.Ready) && !Has(fid, RuntimeCacheStatus.Failed)).ToList();
        if (pending.Count == 0) return null;

        var now = utcNow ?? DateTime.UtcNow;
        // A priority job for this report only: it runs beside the app-wide jobs, never behind them.
        var job = new RuntimeCacheJob(tenantId, userId, table.AppId, report.Id);
        var lastQueued = queue.LastQueuedUtc(job);
        var running = queue.IsRunning(job);
        // Queued again only when it is neither running (a second copy would only repeat its work) nor queued lately.
        if (!running && (lastQueued is null || now - lastQueued.Value > RequeueAfter))
        {
            queue.Enqueue(job);
            lastQueued = now;
        }
        lastQueued ??= now;
        // Waits while a field is being built, and while the job for this report is running (it may still be working out what to build, or be
        // between two fields): only a job that is merely queued, and has not started, is waited for just WaitForQueuedJob.
        var building = pending.Any(fid => Has(fid, RuntimeCacheStatus.Building)) || running;
        if (!building && now - lastQueued.Value > WaitForQueuedJob) return null;   // nothing is coming: do not keep the user waiting
        return Math.Min(99, ready * 100 / wanted.Count);
    }

    private static AppField WithMode(AppField f)
    {
        var copy = f.Clone();
        copy.MaterializeMode = MaterializeModes.NotAllowed;
        return copy;
    }
}
