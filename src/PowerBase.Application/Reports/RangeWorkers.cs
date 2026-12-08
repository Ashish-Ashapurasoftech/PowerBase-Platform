using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Reports;

/// <summary>
/// Reads a table in id ranges with several workers at once (the in-memory summary run, and the runtime field cache builder). Each worker has
/// its own DI scope (<see cref="IReportWorkerFactory"/>) and its own state; they take the next free range of <c>Reports:Summary:RangeIds</c>
/// ids. How many work at a moment follows <c>Reports:Summary:ParallelWorkers</c>: 1 = none (the caller reads sequentially), 2 to 8 = that
/// many, 0 = automatic (up to <c>MaxAutoWorkers</c>, as many as <see cref="ISummaryResourceMonitor"/> allows right now, asked again before every
/// range). A worker held back starts no scope and waits; worker 0 never waits.
/// </summary>
internal static class RangeWorkers
{
    /// <summary>How long a worker that automatic mode holds back waits before it asks again.</summary>
    private const int WaitMilliseconds = 500;

    /// <summary>The most workers a run may use and whether automatic mode decides how many work at a moment. (1, false) = sequential.</summary>
    public static (int Workers, bool Auto) Plan(ReportSummaryOptions options, IReportWorkerFactory? factory)
    {
        if (factory is null) return (1, false);
        var auto = options.ParallelWorkers == 0;
        return (auto ? Math.Clamp(options.MaxAutoWorkers, 1, 8) : Math.Clamp(options.ParallelWorkers, 1, 8), auto);
    }

    /// <summary>
    /// Workers that each take the next piece of work from a shared ledger (<paramref name="claim"/>, which may be answered by another API
    /// instance's progress) until it has none: more workers when the load allows (automatic mode asks the monitor before each piece), and
    /// every worker gone once the ledger is drained. A piece that fails is the caller's to record: an exception that gets out stops them all.
    /// </summary>
    public static async Task RunClaimedAsync<TItem>(
        IReportWorkerFactory factory, int workers, bool auto, ISummaryResourceMonitor? monitor, long tenantId,
        Func<CancellationToken, Task<TItem?>> claim, Func<SummaryWorker, TItem, CancellationToken, Task> process,
        Action<int>? onActive, CancellationToken ct) where TItem : class
    {
        workers = Math.Clamp(workers, 1, 8);
        var drained = 0;
        var active = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int Allowed() => !auto ? workers : Math.Clamp(monitor?.AllowedWorkers(tenantId, workers) ?? Math.Min(2, workers), 1, workers);

        var tasks = Enumerable.Range(0, workers).Select(index => Task.Run(async () =>
        {
            SummaryWorker? worker = null;
            try
            {
                while (true)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    // A worker above the number the load allows waits (worker 0 never does) until the ledger is drained.
                    if (index > 0 && Volatile.Read(ref drained) == 0 && index >= Allowed())
                    {
                        await Task.Delay(WaitMilliseconds, stop.Token);
                        continue;
                    }
                    var item = await claim(stop.Token);
                    if (item is null)
                    {
                        Volatile.Write(ref drained, 1);
                        return;
                    }
                    worker ??= factory.Create();
                    onActive?.Invoke(Interlocked.Increment(ref active));
                    try { await process(worker, item, stop.Token); }
                    finally { Interlocked.Decrement(ref active); }
                }
            }
            catch
            {
                stop.Cancel();
                throw;
            }
            finally { worker?.Dispose(); }
        }, CancellationToken.None)).ToArray();

        await Task.WhenAll(tasks);
    }

    /// <param name="batchSize">The smallest range worth giving a worker: a range is at least this many ids.</param>
    /// <param name="processRange">Reads the ids after <c>afterId</c> up to and including <c>upToId</c> with the worker's own repository and projectors.</param>
    /// <param name="onActive">Called with the number of workers reading at that moment, each time a worker starts a range.</param>
    /// <returns>Each worker's own state, or null when the caller should read sequentially: one worker, no factory, or fewer than two ranges.</returns>
    public static async Task<IReadOnlyList<TLocal>?> RunAsync<TLocal>(
        IRecordRepository recordRepo, AppTable table, IReportWorkerFactory? factory, ReportSummaryOptions options,
        ISummaryResourceMonitor? monitor, long tenantId, int batchSize,
        Func<TLocal> newLocal,
        Func<SummaryWorker, TLocal, long, long, CancellationToken, Task> processRange,
        Action<int>? onActive, CancellationToken ct)
    {
        // 0 = automatic (as many workers as the live load allows, up to MaxAutoWorkers), 1 = sequential, 2-8 = that many, always.
        var auto = options.ParallelWorkers == 0 && factory is not null;
        var workers = auto ? Math.Clamp(options.MaxAutoWorkers, 1, 8) : Math.Clamp(options.ParallelWorkers, 1, 8);
        if (workers <= 1 || factory is null) return null;

        var rangeIds = Math.Max(batchSize, options.RangeIds);
        // Only worth splitting when there are at least two ranges; a small table is read by one worker.
        if (await recordRepo.GetIdBoundsAsync(table, ct) is not { } b || b.Max - b.Min + 1 <= rangeIds) return null;

        var rangeCount = (b.Max - b.Min) / rangeIds + 1;
        workers = (int)Math.Min(workers, rangeCount);
        long nextRange = -1;
        var active = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // How many workers may work now. Fixed modes: all of them. Automatic: what the monitor says (two without one).
        int Allowed() => !auto ? workers : Math.Clamp(monitor?.AllowedWorkers(tenantId, workers) ?? Math.Min(2, workers), 1, workers);

        var tasks = Enumerable.Range(0, workers).Select(index => Task.Run(async () =>
        {
            SummaryWorker? worker = null;
            try
            {
                var local = newLocal();
                while (true)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    // A worker above the number the live load allows waits and asks again (worker 0 never waits); the ranges it leaves
                    // are taken by the others. Once no range is left it falls through and ends.
                    if (index > 0 && Volatile.Read(ref nextRange) + 1 < rangeCount && index >= Allowed())
                    {
                        await Task.Delay(WaitMilliseconds, stop.Token);
                        continue;
                    }
                    var range = Interlocked.Increment(ref nextRange);
                    if (range >= rangeCount) return local;
                    worker ??= factory.Create();
                    // Ids [lo, hi]: the batch query takes Id > afterId, so afterId is one below the range.
                    var lo = b.Min + range * rangeIds;
                    onActive?.Invoke(Interlocked.Increment(ref active));
                    try
                    {
                        await processRange(worker, local, lo - 1, lo + rangeIds - 1, stop.Token);
                    }
                    finally { Interlocked.Decrement(ref active); }
                }
            }
            catch
            {
                stop.Cancel();   // one worker failed: the others stop reading instead of finishing a result nobody will use
                throw;
            }
            finally { worker?.Dispose(); }
        }, CancellationToken.None)).ToArray();

        return await Task.WhenAll(tasks);
    }
}
