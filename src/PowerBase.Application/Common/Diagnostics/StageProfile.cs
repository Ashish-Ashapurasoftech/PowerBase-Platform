using System.Collections.Concurrent;
using System.Diagnostics;

namespace PowerBase.Application.Common.Diagnostics;

/// <summary>
/// Temporary, opt-in timing of named stages for finding where a slow request spends its time. Off unless the environment variable
/// <c>PB_PROFILE=1</c> is set; when off, <see cref="Begin"/> returns an empty scope and costs next to nothing. Times are inclusive (a stage
/// that contains another counts the inner time too) and add up across parallel work, so they can exceed the wall clock.
/// Printed together with the SQL statement table by <c>SqlProfiler</c> (Infrastructure).
/// </summary>
public static class StageProfile
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("PB_PROFILE") == "1";

    private sealed class Stat
    {
        public long Count;
        public long Ticks;
    }

    private static readonly ConcurrentDictionary<string, Stat> Stats = new(StringComparer.Ordinal);

    public static Scope Begin(string stage) => Enabled ? new Scope(stage, Stopwatch.GetTimestamp()) : default;

    public static T Time<T>(string stage, Func<T> work)
    {
        using var scope = Begin(stage);
        return work();
    }

    /// <summary>Times <paramref name="work"/> from the moment it is called until it completes.</summary>
    public static async Task<T> TimeAsync<T>(string stage, Func<Task<T>> work)
    {
        using var scope = Begin(stage);
        return await work();
    }

    public readonly struct Scope : IDisposable
    {
        private readonly string? _stage;
        private readonly long _start;

        internal Scope(string stage, long start)
        {
            _stage = stage;
            _start = start;
        }

        public void Dispose()
        {
            if (_stage is null) return;
            var elapsed = Stopwatch.GetTimestamp() - _start;
            var stat = Stats.GetOrAdd(_stage, _ => new Stat());
            Interlocked.Increment(ref stat.Count);
            Interlocked.Add(ref stat.Ticks, elapsed);
        }
    }

    /// <summary>Stage, calls and total milliseconds since the process started (or the last <see cref="Reset"/>), longest total first.</summary>
    public static IReadOnlyList<(string Stage, long Count, double TotalMs)> Snapshot() =>
        Stats.Select(kv => (kv.Key, Interlocked.Read(ref kv.Value.Count), Interlocked.Read(ref kv.Value.Ticks) * 1000.0 / Stopwatch.Frequency))
            .OrderByDescending(s => s.Item3)
            .ToList();

    public static void Reset() => Stats.Clear();
}
