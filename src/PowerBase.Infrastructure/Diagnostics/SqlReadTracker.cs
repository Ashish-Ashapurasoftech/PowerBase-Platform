using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using PowerBase.Application.Common.Caching;

namespace PowerBase.Infrastructure.Diagnostics;

/// <summary>
/// Tells <see cref="ReportReadScope"/> which data tables a report run touches. It listens to SqlClient's command events (the same source
/// <see cref="SqlProfiler"/> uses, so no repository, Dapper call or background task has to cooperate) and, only while a scope is open on
/// the calling async flow, adds every <c>data.*</c> table the command text names. The <c>rt.*</c> runtime field cache tables are NOT
/// tracked: they are bookkeeping every report run reads and every record write touches (an outbox row per change), so as dependencies
/// they would tie each report to every write in the tenant. The runtime cache names the real source tables instead
/// (<c>RuntimeFieldCacheStore.ReadyFieldsAsync</c>). Started only when the report result cache works per table
/// (<c>ResultCache:Scope = Table</c>); otherwise nothing is subscribed.
/// </summary>
public static class SqlReadTracker
{
    private const string ListenerName = "SqlClientDiagnosticListener";
    private const string CommandBefore = "Microsoft.Data.SqlClient.WriteCommandBefore";
    private const int MaxCachedStatements = 5_000;

    // data.t_12 / [data].[t_12]. The data schema holds the record tables. meta and core are covered by the metadata versions, not by
    // table versions; rt (runtime field cache bookkeeping) is deliberately left out, see the class comment.
    private static readonly Regex TableRef = new(@"(?<![\w.\]])\[?(data)\]?\.\[?([A-Za-z_][A-Za-z0-9_]*)\]?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly ConcurrentDictionary<Type, PropertyInfo?> CommandProps = new();
    private static readonly ConcurrentDictionary<string, string[]> Parsed = new(StringComparer.Ordinal);
    private static int _started;

    /// <summary>True once the listener is subscribed (the result cache only learns dependencies when it is).</summary>
    public static bool Started => Volatile.Read(ref _started) == 1;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        DiagnosticListener.AllListeners.Subscribe(new ListenerObserver());
    }

    /// <summary>The tables a statement names, lower case (<c>data.t_12</c>), in order of first appearance, each once.</summary>
    public static string[] TablesIn(string? sql)
    {
        if (string.IsNullOrEmpty(sql)) return [];
        if (Parsed.TryGetValue(sql, out var cached)) return cached;
        var found = new List<string>();
        foreach (Match m in TableRef.Matches(sql))
        {
            var name = $"{m.Groups[1].Value}.{m.Groups[2].Value}".ToLowerInvariant();
            if (!found.Contains(name)) found.Add(name);
        }
        var result = found.ToArray();
        if (Parsed.Count >= MaxCachedStatements) Parsed.Clear();
        Parsed[sql] = result;
        return result;
    }

    private sealed class ListenerObserver : IObserver<DiagnosticListener>
    {
        public void OnNext(DiagnosticListener listener)
        {
            // Only the "command about to run" event is asked for, so SqlClient builds no payload for the other events.
            if (listener.Name == ListenerName) listener.Subscribe(new CommandObserver(), static name => name == CommandBefore);
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private sealed class CommandObserver : IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(KeyValuePair<string, object?> e)
        {
            try
            {
                if (e.Key != CommandBefore || ReportReadScope.Current is not { } set || e.Value is null) return;
                if (CommandProps.GetOrAdd(e.Value.GetType(), t => t.GetProperty("Command"))?.GetValue(e.Value) is not SqlCommand command)
                {
                    set.MarkIncomplete("sql-payload-unknown");   // a payload this code does not understand: do not trust the set
                    return;
                }
                foreach (var table in TablesIn(command.CommandText)) set.Add(table);
            }
            catch
            {
                // Tracking must never disturb the statement it observes; but a statement that could not be read may have named a table,
                // so the set can no longer be trusted and the answer is not cached.
                ReportReadScope.Current?.MarkIncomplete("sql-statement-unreadable");
            }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
}
