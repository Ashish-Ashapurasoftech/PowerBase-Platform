using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace PowerBase.Infrastructure.Diagnostics;

/// <summary>
/// Process-level gauges on the <see cref="MeterName"/> meter (Application Insights picks it up through OpenTelemetry): memory, garbage
/// collection, CPU and the thread pool. They show what a slow or memory-hungry report run does to the host: working set and managed
/// heap climbing while CPU stays idle, or a thread-pool queue that grows because blocking calls hold threads. Read only when the metric
/// is collected (about once a minute); nothing runs per request.
/// </summary>
public static class ProcessMetrics
{
    public const string MeterName = "PowerBase.Process";

    private static readonly Meter Meter = new(MeterName);
    private static int _registered;

    /// <summary>Creates the instruments; safe to call more than once.</summary>
    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1) return;

        Meter.CreateObservableGauge("pb.process.working_set", () => Environment.WorkingSet, unit: "By",
            description: "Physical memory the process holds");
        Meter.CreateObservableGauge("pb.process.gc_heap", () => GC.GetTotalMemory(forceFullCollection: false), unit: "By",
            description: "Managed heap size (last known, no forced collection)");
        Meter.CreateObservableGauge("pb.process.gc_committed", () => GC.GetGCMemoryInfo().TotalCommittedBytes, unit: "By",
            description: "Memory the garbage collector has committed");
        Meter.CreateObservableGauge("pb.process.gc_total_available", () => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, unit: "By",
            description: "Memory the garbage collector believes it may use (the container limit, or the host when no limit is seen)");
        Meter.CreateObservableCounter("pb.process.gc_gen0_collections", () => (long)GC.CollectionCount(0),
            description: "Gen 0 collections since start");
        Meter.CreateObservableCounter("pb.process.gc_gen1_collections", () => (long)GC.CollectionCount(1),
            description: "Gen 1 collections since start");
        Meter.CreateObservableCounter("pb.process.gc_gen2_collections", () => (long)GC.CollectionCount(2),
            description: "Gen 2 (full) collections since start");
        Meter.CreateObservableCounter("pb.process.gc_pause_ms", () => GC.GetTotalPauseDuration().TotalMilliseconds, unit: "ms",
            description: "Total time application threads were paused by garbage collection");
        Meter.CreateObservableCounter("pb.process.cpu_time", () =>
        {
            using var process = Process.GetCurrentProcess();
            return process.TotalProcessorTime.TotalSeconds;
        }, unit: "s", description: "CPU time the process has used");
        Meter.CreateObservableGauge("pb.process.threadpool_threads", () => (long)ThreadPool.ThreadCount,
            description: "Thread-pool threads now");
        Meter.CreateObservableGauge("pb.process.threadpool_queue", () => ThreadPool.PendingWorkItemCount,
            description: "Work items waiting for a thread-pool thread: grows when threads are held by blocking calls");
    }
}
