using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.Formulas;
using PowerBase.Application.Records;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.RuntimeCache;

/// <summary>
/// PLAN_Runtime_Field_Cache.md, phases P5 + P6: works out the runtime fields an app's reports filter or group on, for every record, with the
/// API's own read code (the value cached IS the value shown), writes them to rt.RuntimeFieldValue in batches (P5), and keeps them in step
/// with record changes (P6, decision D1). Kind Shared is built once for everyone (CacheKey 0); kind UserPerRecord for the user the caller
/// runs as (CacheKey = user id). UserConstant (folded into SQL, P4) and Volatile (never cached, D4) are skipped.
/// </summary>
public sealed class RuntimeCacheBuilder(
    IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IReportRepository reportRepo, IRecordRepository recordRepo,
    IRelationalProjector relationalProjector, IFormulaProjector formulaProjector, IMaterializedFieldState materialized,
    IRuntimeFieldCacheStore store, IOptions<RuntimeCacheOptions> options, ILogger<RuntimeCacheBuilder> logger,
    IReportWorkerFactory? workers = null, ISummaryResourceMonitor? monitor = null, IOptions<ReportSummaryOptions>? summaryOptions = null,
    IQueryContext? queryContext = null, RuntimeBuildLimiter? limiter = null)
{
    /// <summary>Changes taken from the outbox per refresh round.</summary>
    public const int RefreshBatch = 5000;

    /// <summary>Builds every missing cache of the app for <paramref name="userId"/>, or only the fields <paramref name="reportId"/> filters or
    /// groups on (a priority job: a report that is waiting for them). Returns how many fields were built.</summary>
    public async Task<int> WarmAppAsync(long appId, long userId, long? reportId = null, CancellationToken ct = default)
    {
        if (!options.Value.Enabled) return 0;
        var tables = await tableRepo.ListByAppAsync(appId, ct);
        var runtimeIds = await materialized.RuntimeFieldIdsAsync(ct);
        if (runtimeIds.Count == 0 || tables.Count == 0) return 0;

        var fieldsByTable = new Dictionary<long, IReadOnlyList<AppField>>();
        foreach (var t in tables)
            fieldsByTable[t.Id] = (await fieldRepo.ListByTableAsync(t.Id, ct))
                .Select(f => runtimeIds.Contains(f.Id) ? WithMode(f, MaterializeModes.NotAllowed) : f).ToList();
        var schema = new ComputeSchema(fieldsByTable.Values.SelectMany(f => f).ToList(), tables.ToDictionary(t => t.Id, t => appId), new HashSet<long>());
        var reports = (await reportRepo.ListAllByAppAsync(appId, ct)).Where(r => reportId is null || r.Id == reportId).ToList();
        var scan = RuntimeFieldUsageScanner.Scan(schema, reports);

        var built = 0;
        foreach (var use in scan.Group1)
        {
            var cacheKey = use.Field.Kind switch
            {
                RuntimeFieldKind.Shared => 0L,
                RuntimeFieldKind.UserPerRecord => userId,
                _ => -1L
            };
            if (cacheKey < 0) continue;
            var table = tables.First(t => t.Id == use.Field.Key.TableId);
            var states = await store.StatesAsync(table.Id, [cacheKey], ct);
            // Only a Ready field is left alone. A Building row may belong to a build that died (its instance was killed or scaled in): it
            // stays Building for ever and every report waits for it. TryStartAsync decides: it refuses while a live builder has the field and
            // takes it over once the row has had no progress for StaleBuildMinutes.
            if (states.TryGetValue((cacheKey, use.Field.Key.Fid), out var status) && status is RuntimeCacheStatus.Ready) continue;
            var field = fieldsByTable[table.Id].First(f => f.Fid == use.Field.Key.Fid);
            if (await BuildFieldAsync(table, fieldsByTable[table.Id], field, cacheKey, use.Field, ct)) built++;
        }
        return built;
    }

    /// <summary>Names this API process in the ranges it claims (the ledger says who is working on which).</summary>
    public static readonly string Owner = $"{Environment.MachineName}/{Environment.ProcessId}";

    private ReportSummaryOptions SummarySettings => (summaryOptions?.Value ?? new ReportSummaryOptions()).WithWorkerCap(options.Value.MaxWorkers);

    /// <summary>What a worker needs to work out one field for a range of records.</summary>
    private sealed record FieldRun(AppTable Table, IReadOnlyList<AppField> AllFields, AppField Field, int Fid, string Column, long CacheKey,
        IReadOnlyList<AppField> ReadFields, IReadOnlyList<AppField> ProjectFields, IReadOnlyList<AppField> FormulaFields, int BatchSize);

    /// <summary>A range this instance has taken, with the slot of the process-wide limiter it holds while the range is worked out.</summary>
    private sealed record ClaimedRange(RuntimeBuildRange Range, IDisposable? Slot);

    private FieldRun? Prepare(AppTable table, IReadOnlyList<AppField> allFields, AppField field, long cacheKey)
    {
        if (field.Fid is not int fid || RuntimeCacheValues.Column(RuntimeCacheValues.ValueType(field)) is not { } column) return null;
        var used = Used(allFields, field, fid);
        // The builder's memory is watched: at most RuntimeCache:MaxWorkers ranges at a time in the whole process (the limiter, which also
        // holds a further range back while the container's memory is high), and automatic mode adds or takes away workers with the load.
        // A build that outgrows the API's memory gets the whole container killed.
        var cacheOptions = options.Value;
        var parallel = workers is not null && SummarySettings.ParallelWorkers != 1;
        var batchSize = Math.Max(100, parallel && cacheOptions.ParallelBatchSize > 0 ? Math.Min(cacheOptions.BatchSize, cacheOptions.ParallelBatchSize) : cacheOptions.BatchSize);
        return new FieldRun(table, allFields, field, fid, column, cacheKey,
            ReportFieldPruning.FieldsToRead(allFields, used), ReportFieldPruning.FieldsToProject(allFields, used), ReportFieldPruning.FieldsForFormulas(allFields, used), batchSize);
    }

    /// <summary>Works one field out for every record of its table and caches it. False when another builder has it or it failed.</summary>
    /// <param name="info">Its kind and read tables (recorded so a waiting change on one keeps reports off the cache); null keeps the
    /// read tables recorded by an earlier build.</param>
    public async Task<bool> BuildFieldAsync(AppTable table, IReadOnlyList<AppField> allFields, AppField field, long cacheKey,
        RuntimeFieldInfo? info = null, CancellationToken ct = default)
    {
        if (field.Fid is not int fid || RuntimeCacheValues.Column(RuntimeCacheValues.ValueType(field)) is null) return false;
        if (!await store.TryStartAsync(cacheKey, table.Id, fid, field.Id, ct)) return false;
        var done = 0;
        try
        {
            if (info is not null)
                await store.SetReadsAsync(cacheKey, table.Id, fid, info.ReadsUnlistedTables ? [0L] : info.ReadsTables.ToList(), ct);
            var run = Prepare(table, allFields, field, cacheKey)!;

            // Shared build: the id ranges go into the database and every API instance takes ranges from there, this one included. More
            // instances (autoscale) therefore finish the field sooner, and one that is killed or scaled in only loses the ranges it holds.
            if (store.SharesRanges && await PlanSharedAsync(run, ct))
                return await WorkRangesAsync(run, first: null, waitForOthers: true, ct);

            // One process: several workers over id ranges, as many as the load allows (Reports:Summary:ParallelWorkers; 0 = automatic).
            var cacheOptions = options.Value;
            var summary = SummarySettings;

            async Task GuardedAsync(Func<Task> work, CancellationToken token)
            {
                IDisposable? lease = limiter is null ? null : await limiter.AcquireAsync(cacheOptions.MaxWorkers, cacheOptions.HighMemoryPercent, token);
                using (lease) await work();
            }

            // Works out and writes the records of one id range (the whole table when upToId is null) with the given repository and projectors.
            async Task StreamAsync(IRecordRepository records, IRelationalProjector relational, IFormulaProjector formulas, long afterId, long? upToId, CancellationToken token)
            {
                await foreach (var batch in MatchStream.MatchesAsync(records, relational, formulas, run.Table, run.AllFields, run.ReadFields, run.ProjectFields, run.FormulaFields,
                                   null, null, null, token, batchSize: run.BatchSize, startAfterId: afterId, upToId: upToId))
                {
                    var values = batch.Select(p => RuntimeCacheValues.ToValue(Convert.ToInt64(p.Row["Id"]), p.Computed.GetValueOrDefault(run.Fid), run.Column)).ToList();
                    var total = Interlocked.Add(ref done, values.Count);
                    await store.WriteAsync(cacheKey, table.Id, fid, values, total, token);
                }
            }

            // The same code and limits as a summary run. One worker, no worker factory or a small table: the sequential read, as before.
            var parts = await RangeWorkers.RunAsync<object?>(recordRepo, table, workers, summary, monitor,
                queryContext?.TenantId ?? 0, run.BatchSize, () => null,
                (worker, _, afterId, upToId, token) => GuardedAsync(() => StreamAsync(worker.Records, worker.Relational, worker.Formulas, afterId, upToId, token), token),
                null, ct);
            if (parts is null) await GuardedAsync(() => StreamAsync(recordRepo, relationalProjector, formulaProjector, 0, null, ct), ct);
            await store.FinishAsync(cacheKey, table.Id, fid, true, null, ct);
            logger.LogInformation("Runtime cache: built table {TableId} field {Fid} (key {CacheKey}), {Count} records.", table.Id, fid, cacheKey, done);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Runtime cache: build of table {TableId} field {Fid} (key {CacheKey}) failed after {Count} records.", table.Id, fid, cacheKey, done);
            await store.FinishAsync(cacheKey, table.Id, fid, false, ex.Message.Length > 400 ? ex.Message[..400] : ex.Message, CancellationToken.None);
            return false;
        }
    }

    // ── Shared build ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Splits the table's ids into ranges and puts them in the database. False (nothing planned) when the table has no known id
    /// bounds or the ledger table does not exist yet: the caller builds in one process then.</summary>
    private async Task<bool> PlanSharedAsync(FieldRun run, CancellationToken ct)
    {
        if (await recordRepo.GetIdBoundsAsync(run.Table, ct) is not { } bounds) return false;
        var rangeIds = Math.Max(run.BatchSize, SummarySettings.RangeIds);
        var ranges = new List<(long After, long UpTo)>();
        for (var lo = bounds.Min; lo <= bounds.Max; lo += rangeIds)
            ranges.Add((lo - 1, lo + rangeIds > bounds.Max ? long.MaxValue : lo + rangeIds - 1));   // the last range also takes records added since
        return ranges.Count > 0 && await store.PlanRangesAsync(run.CacheKey, run.Table.Id, run.Fid, queryContext?.UserId ?? 0, ranges, ct);
    }

    /// <summary>
    /// Works through the ranges of one field's build, in as many workers as the load allows, taking ranges from the database until none is
    /// left to take. Whoever completes the last range marks the field Ready (or Failed). With <paramref name="waitForOthers"/> (the instance
    /// that started the build) it then waits for ranges other instances still hold, and takes over any whose lease runs out. True when the
    /// field ended up Ready.
    /// </summary>
    private async Task<bool> WorkRangesAsync(FieldRun run, RuntimeBuildRange? first, bool waitForOthers, CancellationToken ct)
    {
        var cacheOptions = options.Value;
        var lease = TimeSpan.FromMinutes(Math.Max(1, cacheOptions.RangeLeaseMinutes));
        var attempts = Math.Max(1, cacheOptions.MaxRangeAttempts);
        var only = (run.CacheKey, run.Table.Id, run.Fid);
        var (workerCount, auto) = RangeWorkers.Plan(SummarySettings, workers);
        var pending = first;

        // A slot of the process-wide limiter is taken before a range, so a range never waits for memory while it holds a lease.
        async Task<ClaimedRange?> ClaimAsync(CancellationToken token)
        {
            IDisposable? slot = limiter is null ? null : await limiter.AcquireAsync(cacheOptions.MaxWorkers, cacheOptions.HighMemoryPercent, token);
            var range = Interlocked.Exchange(ref pending, null) ?? await store.ClaimRangeAsync(Owner, lease, attempts, only, token);
            if (range is null)
            {
                slot?.Dispose();
                return null;
            }
            return new ClaimedRange(range, slot);
        }

        async Task ProcessAsync(SummaryWorker worker, ClaimedRange claimed, CancellationToken token)
        {
            var range = claimed.Range;
            using (claimed.Slot)
            {
                try
                {
                    await store.ClearRangeAsync(range, token);
                    var records = 0;
                    await foreach (var batch in MatchStream.MatchesAsync(worker.Records, worker.Relational, worker.Formulas, run.Table, run.AllFields, run.ReadFields,
                                       run.ProjectFields, run.FormulaFields, null, null, null, token, batchSize: run.BatchSize, startAfterId: range.After, upToId: range.UpTo))
                    {
                        var values = batch.Select(p => RuntimeCacheValues.ToValue(Convert.ToInt64(p.Row["Id"]), p.Computed.GetValueOrDefault(run.Fid), run.Column)).ToList();
                        records += values.Count;
                        await store.WriteAsync(run.CacheKey, run.Table.Id, run.Fid, values, 0, token);   // 0: the running total is the ledger's
                    }
                    await FinishIfDoneAsync(run, await store.CompleteRangeAsync(range, Owner, records, attempts, token), token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Runtime cache: range {After}-{UpTo} of table {TableId} field {Fid} failed (try {Attempt}).", range.After, range.UpTo, range.TableId, range.Fid, range.Attempts);
                    var message = ex.Message.Length > 400 ? ex.Message[..400] : ex.Message;
                    await FinishIfDoneAsync(run, await store.FailRangeAsync(range, Owner, message, attempts, CancellationToken.None), CancellationToken.None);
                }
            }
        }

        async Task WorkAsync()
        {
            if (workerCount <= 1 || workers is null)
            {
                using var single = new SummaryWorker(recordRepo, relationalProjector, formulaProjector);
                while (await ClaimAsync(ct) is { } claimed) await ProcessAsync(single, claimed, ct);
            }
            else
                await RangeWorkers.RunClaimedAsync(workers, workerCount, auto, monitor, queryContext?.TenantId ?? 0, ClaimAsync, ProcessAsync, null, ct);
        }

        await WorkAsync();
        if (!waitForOthers) return true;

        // Ranges that other instances hold: wait for them, and take over any whose lease runs out (the instance was killed or scaled in).
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var progress = await store.RangeProgressAsync(run.CacheKey, run.Table.Id, run.Fid, attempts, ct);
            if (progress.Status != RuntimeCacheStatus.Building) return progress.Status == RuntimeCacheStatus.Ready;   // finished, failed or reset by someone
            if (await FinishIfDoneAsync(run, progress, ct)) return progress.AllDone;
            if (progress.Pending + progress.Claimed + progress.Done + progress.Failed == 0)
            {
                // The ledger of this build is gone (re-planned or removed by someone else): nothing is left to wait for.
                await store.FinishAsync(run.CacheKey, run.Table.Id, run.Fid, false, "The ranges of the build disappeared.", ct);
                return false;
            }
            if (progress.Pending > 0 || progress.Claimed > 0)
                await WorkAsync();   // takes whatever can be taken now (a pending range, an expired lease); returns at once when nothing can
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    /// <summary>When every range is done the field is Ready; when one is out of attempts it is Failed. True when it did either.</summary>
    private async Task<bool> FinishIfDoneAsync(FieldRun run, RuntimeBuildProgress progress, CancellationToken ct)
    {
        if (progress.Failed > 0)
        {
            var error = string.IsNullOrWhiteSpace(progress.Error) ? "A range of the build failed after several tries." : progress.Error!;
            await store.FinishAsync(run.CacheKey, run.Table.Id, run.Fid, false, error, ct);
            logger.LogWarning("Runtime cache: build of table {TableId} field {Fid} (key {CacheKey}) failed: {Error}", run.Table.Id, run.Fid, run.CacheKey, error);
            return true;
        }
        if (!progress.AllDone) return false;
        await store.FinishAsync(run.CacheKey, run.Table.Id, run.Fid, true, null, ct);
        logger.LogInformation("Runtime cache: built table {TableId} field {Fid} (key {CacheKey}), {Count} records.", run.Table.Id, run.Fid, run.CacheKey, progress.Records);
        return true;
    }

    /// <summary>
    /// Takes part in a build another instance started: works out <paramref name="first"/> (already claimed by the caller, who runs as the
    /// user the build runs as) and then every other range of that field that can be taken. The field is marked Ready by whoever completes
    /// the last range, so a build does not depend on the instance that started it staying alive.
    /// </summary>
    public async Task HelpAsync(RuntimeBuildRange first, CancellationToken ct = default)
    {
        FieldRun? run = null;
        try
        {
            var table = await tableRepo.GetByIdAsync(first.TableId, ct);
            var runtimeIds = await materialized.RuntimeFieldIdsAsync(ct);
            var all = (await fieldRepo.ListByTableAsync(first.TableId, ct))
                .Select(f => runtimeIds.Contains(f.Id) ? WithMode(f, MaterializeModes.NotAllowed) : f).ToList();
            var field = all.FirstOrDefault(f => f.Fid == first.Fid);
            run = field is null ? null : Prepare(table, all, field, first.CacheKey);
            if (run is null) throw new InvalidOperationException("The field is gone or cannot be cached.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Runtime cache: could not help with table {TableId} field {Fid}.", first.TableId, first.Fid);
            var attempts = Math.Max(1, options.Value.MaxRangeAttempts);
            var progress = await store.FailRangeAsync(first, Owner, ex.Message.Length > 400 ? ex.Message[..400] : ex.Message, attempts, CancellationToken.None);
            if (progress.Failed > 0)
                await store.FinishAsync(first.CacheKey, first.TableId, first.Fid, false, progress.Error ?? ex.Message, CancellationToken.None);
            return;
        }
        await WorkRangesAsync(run, first, waitForOthers: false, ct);
    }

    // ── P6: data update → cache update ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// One refresh round: takes waiting record changes, recomputes the cached values they affect — the changed records themselves, the
    /// children of a changed parent for a direct Lookup, the old and new parents of a changed child for a direct Summary — and removes the
    /// changes. Anything else (a whole-table change, a deeper chain, a per-user value, a field being built) marks the field for a full
    /// rebuild; shared ones are rebuilt here. Until then reports simply do not read it. Returns how many changes were handled.
    /// </summary>
    public async Task<int> RefreshAsync(CancellationToken ct = default)
    {
        if (!options.Value.Enabled) return 0;
        var changes = await store.PendingChangesAsync(RefreshBatch, ct);
        if (changes.Count == 0) return 0;

        var rebuild = new List<(AppTable Table, IReadOnlyList<AppField> Fields, AppField Field)>();
        foreach (var group in (await store.FieldsReadingAsync(changes.Select(c => c.TableId).Distinct().ToList(), ct)).GroupBy(f => f.TableId))
        {
            var table = await tableRepo.GetByIdAsync(group.Key, ct);
            var allFields = await fieldRepo.ListByTableAsync(group.Key, ct);
            foreach (var cached in group)
            {
                var field = allFields.FirstOrDefault(f => f.Fid == cached.Fid && f.Id == cached.FieldId);
                var ids = field is not null && cached.CacheKey == 0 && cached.Status == RuntimeCacheStatus.Ready
                    ? await AffectedIdsAsync(table, field, changes, ct)
                    : null;
                if (ids is null)
                {
                    await store.MarkStaleAsync(cached.CacheKey, cached.TableId, cached.Fid, ct);
                    if (field is not null && cached.CacheKey == 0 && cached.Status == RuntimeCacheStatus.Ready) rebuild.Add((table, allFields, field));
                    continue;
                }
                await RecomputeAsync(table, allFields, field!, cached.CacheKey, ids, ct);
            }
        }
        await store.DeleteChangesAsync(changes.Select(c => c.Id).ToList(), ct);
        foreach (var (table, fields, field) in rebuild)
            await BuildFieldAsync(table, fields, field, 0, null, ct);
        return changes.Count;
    }

    /// <summary>The records of <paramref name="table"/> whose cached <paramref name="field"/> the changes affect; null = cannot tell
    /// (rebuild the whole field).</summary>
    internal async Task<HashSet<long>?> AffectedIdsAsync(AppTable table, AppField field, IReadOnlyList<RuntimeCacheChange> changes, CancellationToken ct)
    {
        var ids = new HashSet<long>();
        foreach (var group in changes.GroupBy(c => c.TableId))
        {
            if (group.Any(c => c.RecordId is null)) return null;   // a whole-table change, or a record that no longer resolves
            var changed = group.Select(c => c.RecordId!.Value).ToHashSet();
            if (group.Key == table.Id) { ids.UnionWith(changed); continue; }

            if (field.TypeCode == "Lookup"
                && FormulaTypeMap.ParseLookupSettings(field.Settings) is { SourceTableId: long parent, ReferenceFid: int lookupRef } && parent == group.Key)
            {
                ids.UnionWith(await store.IdsWhereAsync(table.Id, lookupRef, changed, ct));   // the children of the changed parents
                continue;
            }
            if (field.TypeCode == "Summary"
                && FormulaTypeMap.ParseSummarySettings(field.Settings) is { ChildTableId: long child, ReferenceFid: int summaryRef } && child == group.Key)
            {
                ids.UnionWith(await store.ColumnValuesAsync(child, summaryRef, changed, ct));   // their parents now
                foreach (var c in group)                                                       // and before a move
                    if (c.OldRefs?.GetValueOrDefault(summaryRef) is long oldParent) ids.Add(oldParent);
                continue;
            }
            return null;   // a deeper chain: rebuild
        }
        return ids;
    }

    private async Task RecomputeAsync(AppTable table, IReadOnlyList<AppField> allFields, AppField field, long cacheKey, HashSet<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0 || field.Fid is not int fid || RuntimeCacheValues.Column(RuntimeCacheValues.ValueType(field)) is not { } column) return;
        var used = Used(allFields, field, fid);
        var read = ReportFieldPruning.FieldsToRead(allFields, used);
        foreach (var chunk in ids.Chunk(Math.Max(100, options.Value.BatchSize)))
        {
            var rows = (await recordRepo.GetRowsByIdsAsync(table, read, chunk, ct)).Values.ToList();   // a deleted record is not returned
            var relational = ReferenceOriginalFallback.Apply(allFields, rows,
                await relationalProjector.ProjectAsync(table, ReportFieldPruning.FieldsToProject(allFields, used), rows, ct));
            var computed = formulaProjector.Project(ReportFieldPruning.FieldsForFormulas(allFields, used), rows, relational, table);
            var values = rows.Select((r, i) => RuntimeCacheValues.ToValue(Convert.ToInt64(r["Id"]), computed[i].GetValueOrDefault(fid), column)).ToList();
            await store.ReplaceAsync(cacheKey, table.Id, fid, chunk, values, ct);
        }
    }

    /// <summary>The field and what it reads; null when its reads cannot be listed (then everything, as the read path does).</summary>
    private HashSet<long>? Used(IReadOnlyList<AppField> allFields, AppField field, int fid)
    {
        HashSet<long> used = [fid];
        if (!FormulaTypeMap.IsFormulaComputed(field.TypeCode, field.Settings)) return used;
        var deps = formulaProjector.GetFormulaDependencies(allFields, [fid]);
        if (deps is null) return null;
        used.UnionWith(deps);
        return used;
    }

    private static AppField WithMode(AppField f, byte mode)
    {
        var copy = f.Clone();
        copy.MaterializeMode = mode;
        return copy;
    }
}
