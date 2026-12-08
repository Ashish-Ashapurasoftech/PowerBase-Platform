using System.Collections.Concurrent;

namespace PowerBase.Application.Common.Caching;

/// <summary>
/// The data tables one report run read, as seen by the SQL layer: <c>data.t_12</c>… (lower case; the runtime field cache adds the source
/// tables its ready fields read, see <c>RuntimeFieldCacheStore.ReadyFieldsAsync</c>). Filled by the SqlClient command listener while a
/// <see cref="ReportReadScope"/> is open and read by the report result cache
/// (<c>ResultCache:Scope = Table</c>) to learn which tables an answer depends on.
/// </summary>
public sealed class ReportReadSet
{
    private readonly ConcurrentDictionary<string, byte> _tables = new(StringComparer.Ordinal);

    private volatile bool _incomplete;
    private volatile bool _shortLived;

    public void Add(string table) => _tables.TryAdd(table, 0);

    /// <summary>True when the run read the clock (<c>Now()</c>, <c>Today()</c>, a relative-date filter): the answer moves with time, so the
    /// result cache keeps it only for the short time (<c>ResultCache:TtlSeconds</c>), however long it keeps the others.</summary>
    public bool ShortLived => _shortLived;

    public void MarkShortLived() => _shortLived = true;

    /// <summary>True when a statement could not be read: the set may miss a table and must not be used to cache an answer.</summary>
    public bool Incomplete => _incomplete;

    private string? _incompleteReason;

    /// <summary>Why the set cannot be trusted (the first reason given), for the <c>Server-Timing</c> header and the logs; null when none was given.</summary>
    public string? IncompleteReason => _incompleteReason;

    /// <param name="reason">A short token saying why (kebab-case, no spaces): only the first one is kept.</param>
    public void MarkIncomplete(string? reason = null)
    {
        _incomplete = true;
        if (reason is not null) Interlocked.CompareExchange(ref _incompleteReason, reason, null);
    }

    /// <summary>A snapshot, sorted, so the same reads always give the same list.</summary>
    public IReadOnlyList<string> Tables => [.. _tables.Keys.Order(StringComparer.Ordinal)];
}

/// <summary>
/// Ambient (async-flow) record of the tables a report run reads. <see cref="Begin"/> opens it around the run; every SQL command issued
/// anywhere below it (handlers, repositories, parallel tasks started from them) adds the tables its text names. Nothing is recorded
/// outside a scope, so the listener costs one ambient-value read per command for everything else.
/// </summary>
public static class ReportReadScope
{
    private static readonly AsyncLocal<ReportReadSet?> CurrentSet = new();

    // The first use of the scope (the controller opens one before every cacheable run) connects the formula engine's clock reads to it, so
    // a Now() / Today() anywhere below marks the open scope; outside a scope the call does nothing.
    static ReportReadScope() => PowerBase.Formula.Evaluation.EvaluationOptions.ClockObserver = MarkShortLived;

    /// <summary>The open scope's set, or null.</summary>
    public static ReportReadSet? Current => CurrentSet.Value;

    /// <summary>Opens a scope. Dispose it (a <c>using</c>) to return to the enclosing one.</summary>
    public static IDisposable Begin()
    {
        var previous = CurrentSet.Value;
        CurrentSet.Value = new ReportReadSet();
        return new Scope(previous);
    }

    /// <summary>Records one table for the open scope, if any.</summary>
    public static void Note(string table) => CurrentSet.Value?.Add(table);

    /// <summary>Records for the open scope, if any, that the run read the clock (see <see cref="ReportReadSet.ShortLived"/>).</summary>
    public static void MarkShortLived() => CurrentSet.Value?.MarkShortLived();

    private sealed class Scope(ReportReadSet? previous) : IDisposable
    {
        public void Dispose() => CurrentSet.Value = previous;
    }
}
