using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Diagnostics;

namespace PowerBase.Infrastructure.Diagnostics;

/// <summary>
/// Temporary, opt-in profiler for finding where a slow request spends its time (environment variable <c>PB_PROFILE=1</c>; off otherwise,
/// and then nothing is subscribed). It listens to SqlClient's command events, groups the statements by database and shape (parameter and
/// IN-list names removed), and every <see cref="IntervalSeconds"/> seconds, while there was SQL activity, prints to the console:
/// the stage timings of <see cref="StageProfile"/>, the busiest SQL statements, and the metadata cache lookups by source.
/// Everything is counted since the process started, so restart it (or compare two prints) between experiments.
/// SQL durations overlap when commands run in parallel, so their sum can exceed the wall clock. No parameter values are recorded.
/// </summary>
public static class SqlProfiler
{
    private const int IntervalSeconds = 15;
    private const int TopStatements = 20;
    private const string ListenerName = "SqlClientDiagnosticListener";

    /// <summary>The file the tables are appended to as well (override with PB_PROFILE_FILE).</summary>
    private static readonly string LogPath = Environment.GetEnvironmentVariable("PB_PROFILE_FILE")
        ?? Path.Combine(Path.GetTempPath(), "pb-profile.log");

    private sealed class Stat
    {
        public long Count;
        public long Ticks;
        public long MaxTicks;
        public long Errors;
    }

    private static readonly ConcurrentDictionary<string, Stat> Stats = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Guid, (long Start, string Key)> Open = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> CommandProps = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> OperationProps = new();
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex ParameterList = new(@"@\w+(\s*,\s*@\w+)+", RegexOptions.Compiled);
    private static readonly Regex TableRef = new(@"\b(data\.t_\d+|meta\.\w+|core\.\w+|audit\.\w+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static long _totalCount;
    private static long _lastPrintedCount;
    private static int _started;

    public static void StartIfEnabled()
    {
        if (!StageProfile.Enabled || Interlocked.Exchange(ref _started, 1) == 1) return;
        DiagnosticListener.AllListeners.Subscribe(new ListenerObserver());
        _ = Task.Run(PrintLoopAsync);
        Console.WriteLine($"[PB-PROFILE] ON (PB_PROFILE=1). Stage, SQL and cache tables print every {IntervalSeconds} s while SQL is being used (also appended to {LogPath}). Counts are since process start.");
    }

    private sealed class ListenerObserver : IObserver<DiagnosticListener>
    {
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == ListenerName) listener.Subscribe(new EventObserver());
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private sealed class EventObserver : IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(KeyValuePair<string, object?> e)
        {
            try
            {
                switch (e.Key)
                {
                    case "Microsoft.Data.SqlClient.WriteCommandBefore":
                        Before(e.Value);
                        break;
                    case "Microsoft.Data.SqlClient.WriteCommandAfter":
                        After(e.Value, failed: false);
                        break;
                    case "Microsoft.Data.SqlClient.WriteCommandError":
                        After(e.Value, failed: true);
                        break;
                }
            }
            catch
            {
                // A profiler must never disturb the request it measures.
            }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private static void Before(object? payload)
    {
        if (payload is null) return;
        var command = CommandOf(payload);
        var operationId = OperationIdOf(payload);
        if (command is null || operationId is null) return;
        Open[operationId.Value] = (Stopwatch.GetTimestamp(), KeyOf(command));
    }

    private static void After(object? payload, bool failed)
    {
        if (payload is null) return;
        var operationId = OperationIdOf(payload);
        if (operationId is null || !Open.TryRemove(operationId.Value, out var started)) return;
        var elapsed = Stopwatch.GetTimestamp() - started.Start;
        var stat = Stats.GetOrAdd(started.Key, _ => new Stat());
        Interlocked.Increment(ref stat.Count);
        Interlocked.Add(ref stat.Ticks, elapsed);
        if (failed) Interlocked.Increment(ref stat.Errors);
        long max;
        while (elapsed > (max = Interlocked.Read(ref stat.MaxTicks)) && Interlocked.CompareExchange(ref stat.MaxTicks, elapsed, max) != max) { }
        Interlocked.Increment(ref _totalCount);
    }

    private static SqlCommand? CommandOf(object payload) =>
        CommandProps.GetOrAdd(payload.GetType(), t => t.GetProperty("Command"))?.GetValue(payload) as SqlCommand;

    private static Guid? OperationIdOf(object payload) =>
        OperationProps.GetOrAdd(payload.GetType(), t => t.GetProperty("OperationId"))?.GetValue(payload) as Guid?;

    /// <summary>Database, the start of the statement with whitespace collapsed and parameter lists folded, and the first table it names.</summary>
    private static string KeyOf(SqlCommand command)
    {
        var database = command.Connection?.Database ?? "?";
        var text = Whitespace.Replace(command.CommandText ?? string.Empty, " ").Trim();
        text = ParameterList.Replace(text, "@list");
        var table = TableRef.Match(text) is { Success: true } m ? m.Value : null;
        var head = text.Length > 110 ? text[..110] + "…" : text;
        return table is null ? $"{database} | {head}" : $"{database} | {head} [{table}]";
    }

    private static async Task PrintLoopAsync()
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(IntervalSeconds));
            try
            {
                var total = Interlocked.Read(ref _totalCount);
                if (total == _lastPrintedCount) continue;
                _lastPrintedCount = total;
                var text = Render();
                Console.WriteLine(text);
                // Also to a file so the output can be read without access to the console.
                try { File.AppendAllText(LogPath, text + Environment.NewLine); } catch { /* best effort */ }
            }
            catch
            {
                // Printing is best effort.
            }
        }
    }

    private static string Render()
    {
        var sb = new StringBuilder();
        sb.AppendLine().AppendLine($"[PB-PROFILE] {DateTime.Now:HH:mm:ss}  (counts since process start; times are summed, parallel work overlaps)");

        sb.AppendLine("-- Stages (inclusive): calls | total ms | avg ms");
        foreach (var (stage, count, totalMs) in StageProfile.Snapshot().Take(25))
            sb.AppendLine($"   {count,9:N0} | {totalMs,11:N0} | {totalMs / Math.Max(1, count),8:N2} | {stage}");

        var rows = Stats.Select(kv => (kv.Key, Count: Interlocked.Read(ref kv.Value.Count), Ms: Interlocked.Read(ref kv.Value.Ticks) * 1000.0 / Stopwatch.Frequency,
                MaxMs: Interlocked.Read(ref kv.Value.MaxTicks) * 1000.0 / Stopwatch.Frequency, Errors: Interlocked.Read(ref kv.Value.Errors)))
            .ToList();
        var allCount = rows.Sum(r => r.Count);
        var allMs = rows.Sum(r => r.Ms);
        sb.AppendLine($"-- SQL statements: {allCount:N0} commands, {allMs:N0} ms summed. Top {TopStatements} by total time: calls | total ms | avg ms | max ms | database | statement");
        foreach (var r in rows.OrderByDescending(r => r.Ms).Take(TopStatements))
            sb.AppendLine($"   {r.Count,9:N0} | {r.Ms,11:N0} | {r.Ms / Math.Max(1, r.Count),8:N2} | {r.MaxMs,8:N1} | {r.Key}{(r.Errors > 0 ? $"  (errors: {r.Errors})" : "")}");

        var lookups = CacheMetrics.Snapshot().Where(m => m.Key.StartsWith("lookup:", StringComparison.Ordinal)).ToList();
        if (lookups.Count > 0)
        {
            var bySource = lookups.GroupBy(m => m.Key[(m.Key.LastIndexOf(':') + 1)..]).ToDictionary(g => g.Key, g => g.Sum(m => m.Value));
            sb.AppendLine("-- Metadata cache lookups by source: " + string.Join(", ", bySource.OrderBy(s => s.Key).Select(s => $"{s.Key}={s.Value:N0}")));
        }
        return sb.ToString();
    }
}
