using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace PowerBase.Application.Common.Diagnostics;

/// <summary>
/// Permanent timing of report runs, published on the <see cref="MeterName"/> meter (Application Insights picks it up through
/// OpenTelemetry, like <c>CacheMetrics</c>). Unlike <c>StageProfile</c>, which is an opt-in console profiler, these are always on: a few
/// histogram records per batch of 500 rows, so the cost is negligible. They answer, for any run in production, where the time went
/// (waiting for SQL, projecting lookups, evaluating formulas, grouping) and how many rows and batches it took.
/// </summary>
public static class ReportMetrics
{
    public const string MeterName = "PowerBase.Reports";

    /// <summary>The stage names, as the <c>stage</c> tag carries them.</summary>
    public static class Stage
    {
        /// <summary>Time the loop waited for the next batch from SQL (what is left after the read overlapped with processing).</summary>
        public const string ReadWait = "read_wait";
        public const string Relational = "relational";
        public const string Formulas = "formulas";
        public const string Accumulate = "accumulate";
    }

    private static readonly Meter Meter = new(MeterName);
    private static readonly Histogram<double> StageDuration = Meter.CreateHistogram<double>("pb.report.stage_duration", unit: "ms",
        description: "Time one batch of a report run spent in a stage");
    private static readonly Histogram<double> RunDuration = Meter.CreateHistogram<double>("pb.report.run_duration", unit: "ms",
        description: "Wall-clock time of a whole in-memory summary run, by outcome");
    private static readonly Counter<long> Rows = Meter.CreateCounter<long>("pb.report.rows", description: "Rows read by in-memory summary runs");
    private static readonly Counter<long> Batches = Meter.CreateCounter<long>("pb.report.batches", description: "Batches read by in-memory summary runs");
    private static readonly Counter<long> SlowRuns = Meter.CreateCounter<long>("pb.report.slow_runs", description: "Runs that took longer than the slow-run threshold");

    private static readonly Counter<long> GuardWouldRefuse = Meter.CreateCounter<long>("pb.guard.would_refuse",
        description: "Interactive requests the query guard (Observe mode) saw stream a table above QueryGuard:MaxInteractiveRows and let through");
    private static readonly Counter<long> GuardRefused = Meter.CreateCounter<long>("pb.guard.refused",
        description: "Interactive requests the query guard (Enforce mode) refused for streaming a table above QueryGuard:MaxInteractiveRows");

    /// <summary>One request the query guard found streaming a too-big table: <c>pb.guard.would_refuse</c> (Observe, the request ran) or
    /// <c>pb.guard.refused</c> (Enforce). <paramref name="entry"/> is the entry point (list_records, run_report, export, viewable_rows).</summary>
    public static void RecordGuard(string entry, bool refused) =>
        (refused ? GuardRefused : GuardWouldRefuse).Add(1, new KeyValuePair<string, object?>("entry", entry));

    public static void RecordStage(string kind, string stage, long startTimestamp) =>
        StageDuration.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
            new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("stage", stage));

    public static void RecordRun(string kind, string outcome, TimeSpan elapsed, long rows, long batches, int workers, bool slow)
    {
        RunDuration.Record(elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("workers", workers));
        Rows.Add(rows, new KeyValuePair<string, object?>("kind", kind));
        Batches.Add(batches, new KeyValuePair<string, object?>("kind", kind));
        if (slow) SlowRuns.Add(1, new KeyValuePair<string, object?>("kind", kind));
    }
}
