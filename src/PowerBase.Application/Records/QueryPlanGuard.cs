using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Diagnostics;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Records;

/// <summary>The places an interactive request can start streaming a whole table through the API (the <c>entry</c> tag of the guard's metrics).</summary>
public static class QueryGuardEntry
{
    public const string ListRecords = "list_records";
    public const string RunReport = "run_report";
    public const string Export = "export";
    public const string ViewableRows = "viewable_rows";
}

/// <summary>Consulted right before a request streams a table (<see cref="MatchStream"/>). Returns when the request may go on.</summary>
public interface IQueryPlanGuard
{
    /// <summary>
    /// Says whether <paramref name="table"/> is too big for the request to stream it. <paramref name="subject"/> is what the
    /// request is for (a report's public id); the user is used when it is null. In Observe mode it records and returns; in Enforce mode
    /// it throws a <see cref="BadRequestException"/> (HTTP 400). An unknown table size always allows.
    /// </summary>
    Task EnsureMayStreamAsync(AppTable table, string entry, string? subject = null, CancellationToken ct = default);
}

/// <summary>
/// The interactive cost guard (T-02). A request that sorts or filters by a field with no stored column streams every row of the table
/// through <see cref="MatchStream"/> — O(table) work per click. This asks how big the table is (a cached catalog estimate, see
/// <see cref="ITableRowEstimator"/>) and, above <see cref="QueryGuardOptions.MaxInteractiveRows"/>, either records what it would refuse
/// (<see cref="QueryGuardMode.Observe"/>, the default: a warning per table and report or user per minute, and the
/// <c>pb.guard.would_refuse</c> counter) or refuses it (<see cref="QueryGuardMode.Enforce"/>). It never makes a request fail for any
/// other reason: an estimate that cannot be read allows the request.
/// </summary>
public sealed class QueryPlanGuard : IQueryPlanGuard
{
    /// <summary>How often the same table and report or user is logged about.</summary>
    public static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    // One log line per (tenant, table, subject) per minute for the whole process; the guard itself is per request.
    private static readonly ConcurrentDictionary<(long Tenant, long Table, string Subject), long> LastLogged = new();

    private readonly QueryGuardOptions _options;
    private readonly ITableRowEstimator _estimator;
    private readonly IQueryContext _queryContext;
    private readonly ILogger<QueryPlanGuard>? _logger;
    private readonly TimeProvider _time;

    public QueryPlanGuard(IOptions<QueryGuardOptions> options, ITableRowEstimator estimator, IQueryContext queryContext,
        ILogger<QueryPlanGuard>? logger = null, TimeProvider? timeProvider = null)
    {
        _options = options.Value;
        _estimator = estimator;
        _queryContext = queryContext;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Forgets what was logged (tests).</summary>
    internal static void ResetLogThrottle() => LastLogged.Clear();

    public async Task EnsureMayStreamAsync(AppTable table, string entry, string? subject = null, CancellationToken ct = default)
    {
        var mode = _options.Mode;
        if (mode == QueryGuardMode.Off) return;

        var limit = _options.MaxInteractiveRows > 0 ? _options.MaxInteractiveRows : QueryGuardOptions.DefaultMaxInteractiveRows;

        long? rows;
        try { rows = await _estimator.EstimateRowsAsync(table.Id, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "[QueryGuard] the size of table {TableId} could not be estimated: the request is allowed", table.Id);
            return;
        }
        if (rows is not { } estimated || estimated <= limit) return;       // unknown, or small enough to stream

        var who = subject ?? _queryContext.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ReportMetrics.RecordGuard(entry, mode == QueryGuardMode.Enforce);
        LogOnce(mode, entry, table.Id, estimated, limit, who);

        if (mode == QueryGuardMode.Enforce)
            throw new BadRequestException(ErrorCode,
                $"This request needs every row of the table read and calculated in memory (about {estimated.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} rows; " +
                $"the limit is {limit.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}), because it sorts or filters by a " +
                "calculated or encrypted field that is not stored or indexed. Store or index the field, add a filter on a stored field to narrow the records, or run it in the background.");
    }

    public const string ErrorCode = "QUERY_NEEDS_STORED_FIELD";

    private void LogOnce(QueryGuardMode mode, string entry, long tableId, long rows, int limit, string who)
    {
        if (_logger is null) return;
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var key = (_queryContext.TenantId, tableId, who);
        if (LastLogged.TryGetValue(key, out var last) && now - last < (long)LogInterval.TotalMilliseconds) return;
        LastLogged[key] = now;
        if (LastLogged.Count > 10_000) Prune(now);

        _logger.LogWarning(
            "[QueryGuard] {Mode}: {Entry} on table {TableId} (about {Rows} rows, limit {Limit}) for {Subject} sorts or filters by a field with no stored column, so it streams the whole table. {Outcome}",
            mode, entry, tableId, rows, limit, who, mode == QueryGuardMode.Enforce ? "Refused." : "Would be refused in Enforce mode.");
    }

    private static void Prune(long now)
    {
        foreach (var (key, at) in LastLogged)
            if (now - at >= (long)LogInterval.TotalMilliseconds) LastLogged.TryRemove(key, out _);
    }
}
