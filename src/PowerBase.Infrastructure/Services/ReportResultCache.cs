using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Infrastructure.Diagnostics;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Repositories;

namespace PowerBase.Infrastructure.Services;

/// <summary>Settings of the report result cache ("ResultCache"). Off unless Enabled.</summary>
public sealed class ResultCacheOptions
{
    public const string SectionName = "ResultCache";
    public const string TenantScope = "Tenant";
    public const string TableScope = "Table";

    public bool Enabled { get; set; }
    /// <summary>
    /// The short lifetime (seconds): for an answer that moves with the clock (<c>Now()</c>, <c>Today()</c>, a relative-date filter) and for every
    /// answer under Tenant scope. Default 60. The app setting decides; the code only keeps it at 1 s or more.
    /// </summary>
    public int TtlSeconds { get; set; } = 60;
    /// <summary>Larger answers are not stored (a summary with thousands of groups is cheap to send again, costly to keep).</summary>
    public int MaxBodyBytes { get; set; } = 1_000_000;
    /// <summary>
    /// What makes a Table report answer out of date. Summary and Chart always use tenant scope.
    /// <c>Tenant</c>: any data write in the tenant database (its rowversion counter), which
    /// on a busy tenant is every few milliseconds. <c>Table</c>: only a write to a table the report actually reads — the report's table and
    /// the tables behind its references, lookups, summaries and formulas, learned from the SQL a run issues. Falls back to <c>Tenant</c>
    /// when the database will not tell per-table write times.
    /// </summary>
    public string Scope { get; set; } = TenantScope;
    /// <summary>Table scope: an answer is stored only when none of its tables was written in the last this many milliseconds, so a write that
    /// is still being committed cannot leave an old answer under the new version.</summary>
    public int WriteQuarantineMs { get; set; } = 1500;
    /// <summary>Table scope: an answer is read or stored only when none of the scoped metadata versions of its tables and apps moved in the
    /// last this many milliseconds (database clock): the write it announced may still be open. Default 30 s, the metadata cache's
    /// transaction quarantine; only the answers that read the table or app wait, nothing else does.</summary>
    public int ScopedQuarantineMs { get; set; } = 30_000;
    /// <summary>Table scope: how long the learned table list of a report question is remembered (minutes).</summary>
    public int DependencyTtlMinutes { get; set; } = 10;
    /// <summary>
    /// Table scope: how long (seconds) an answer is kept when nothing in it moves with time. Default 60 (= <see cref="TtlSeconds"/>, no change).
    /// The app setting decides (1 hour = 3600, 30 minutes = 1800); the code only keeps it at 1 s or more and ties it to nothing else. A write to
    /// any table the answer reads makes it unreachable at once, whatever this says. What a longer time can show late is only what no version
    /// sees: a renamed user, a permission edit. Answers that read the clock keep <see cref="TtlSeconds"/>, and no answer outlives the next UTC
    /// midnight (the day <c>Today()</c> and the daily rebuild of stored and cached fields move on).
    /// </summary>
    public int StableTtlSeconds { get; set; } = 60;
    /// <summary>Next-page prefetch of Table and paged Summary reports ("ResultCache:Prefetch"), off by default. See <see cref="ReportPrefetchOptions"/>.</summary>
    public ReportPrefetchOptions Prefetch { get; set; } = new();

    public bool IsTableScope => string.Equals(Scope, TableScope, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the database says about the tables of one answer: a stamp that changes when any of them is written, and how long ago the
/// newest write was (<see cref="long.MaxValue"/> = none seen since the database process started). The scoped part is the metadata side:
/// the versions of the scoped rows of those tables and of their apps (a field, relationship, table or access write to one of the tables,
/// a variable or app-setting write to one of the apps) and how long ago the newest of them moved (<see cref="long.MaxValue"/> = none).</summary>
internal readonly record struct TableVersions(string Stamp, long NewestWriteAgeMs, string ScopedStamp = "", long ScopedNewestAgeMs = long.MaxValue);

/// <summary>
/// See <see cref="IReportResultCache"/>. Two ways to know the data of an answer has not changed:
/// <para><b>Tenant scope</b> — the tenant database's rowversion counter (<c>@@DBTS</c>): every data table and most meta tables carry a
/// ROWVERSION, so ANY insert, update or soft delete there — from the API, imports, delete jobs, pipelines or the compute worker — moves
/// it, with no bump to remember in each write path. Commit does not move it, so an answer is stored only when
/// <c>MIN_ACTIVE_ROWVERSION() = @@DBTS + 1</c> (no write open as the question was read).</para>
/// <para><b>Table scope</b> — the same idea per table, for tenants where something writes all the time: the answer depends on the tables
/// its SQL named (<see cref="ReportReadScope"/>, learned on the first run of a question and remembered), and the key holds those tables'
/// last-write stamps (<c>sys.dm_db_index_usage_stats</c>, which every writer moves, with no bump in any write path). Such a write moves
/// the stamp when the statement runs, not when it commits, so an answer is stored only when no table was written for
/// <see cref="ResultCacheOptions.WriteQuarantineMs"/>; and the run's own reads must stay inside the remembered tables.</para>
/// The rest — field definitions, relationships, role rules, user permissions — is covered by the metadata versions. Keys hold ids and
/// hashes only.
/// </summary>
public sealed partial class ReportResultCache : TenantRepositoryBase, IReportResultCache
{
    private const string DataVersionSql = """
        SELECT CONVERT(BIGINT, @@DBTS) AS Dbts,
               CASE WHEN CONVERT(BIGINT, MIN_ACTIVE_ROWVERSION()) = CONVERT(BIGINT, @@DBTS) + 1 THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS Quiet
        """;

    // Per table: the newest user write (any index) since the database process started, on the database clock. The process start is part
    // of the stamp, so a restart or failover (which empties the view) cannot make an old stamp come back.
    private const string TableVersionSql = """
        SELECT sc.name + N'.' + o.name AS Name,
               CONVERT(varchar(30), MAX(s.last_user_update), 121) AS LastWrite,
               DATEDIFF_BIG(MILLISECOND, MAX(s.last_user_update), GETDATE()) AS AgeMs,
               CONVERT(varchar(30), (SELECT sqlserver_start_time FROM sys.dm_os_sys_info), 121) AS StartedAt
        FROM sys.objects o
        JOIN sys.schemas sc ON sc.schema_id = o.schema_id
        LEFT JOIN sys.dm_db_index_usage_stats s ON s.object_id = o.object_id AND s.database_id = DB_ID()
        WHERE o.name IN @names AND sc.name = N'data'
        GROUP BY sc.name, o.name
        """;

    // The scoped metadata versions (meta.CacheVersion rows named by MetadataCacheGroups.TableRow / AppRow) of the answer's tables and of the
    // apps those tables belong to, in the same round trip as the table write times. The app rows are named in SQL from the tables' apps.
    // Two primary-key seeks on meta.CacheVersion (one row per table and app ever scoped-written must not be scanned on every lookup).
    private static readonly string ScopedVersionSql = $"""
        SELECT cv.Grp, cv.V, DATEDIFF_BIG(MILLISECOND, cv.ChangedOn, SYSUTCDATETIME()) AS AgeMs
        FROM meta.CacheVersion cv
        WHERE cv.Grp IN @rows
        UNION ALL
        SELECT cv.Grp, cv.V, DATEDIFF_BIG(MILLISECOND, cv.ChangedOn, SYSUTCDATETIME()) AS AgeMs
        FROM (SELECT DISTINCT k.Prefix + CONVERT(nvarchar(20), t.AppId) AS Grp
              FROM meta.AppTable t
              CROSS JOIN (VALUES {string.Join(", ", MetadataCacheGroups.AppScoped.Values.Select(p => $"(N'{p}{MetadataCacheGroups.ScopeSign}a')"))}) k(Prefix)
              WHERE t.Id IN @tableIds) apps
        JOIN meta.CacheVersion cv ON cv.Grp = apps.Grp
        """;

    /// <summary>More tables than this in one answer: its scoped rows are not read (the query would pass too many parameters), and the answer
    /// is keyed on the tenant-wide stamp instead.</summary>
    private const int MaxScopedTables = 150;

    private static readonly ConcurrentDictionary<Guid, long> NotCacheableUntil = new();
    private static readonly ConcurrentDictionary<string, (string[] Tables, long UntilTicks)> Dependencies = new(StringComparer.Ordinal);
    private static long _downUntilTicks;
    private static long _tableVersionsDownUntilTicks;
    private static readonly TimeSpan NotCacheableFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TableVersionsRetryAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromMilliseconds(100);
    private const int MaxDependencies = 50_000;

    private readonly IDistributedCache? _l2;
    private readonly IMetadataCache _metadata;
    private readonly IReportRepository _reports;
    private readonly ResultCacheOptions _options;
    private readonly bool _replicasOn;
    private readonly ILogger<ReportResultCache> _logger;

    /// <summary>Tests: answers the table versions without a database. Null = ask the tenant database.</summary>
    internal Func<IReadOnlyList<string>, CancellationToken, Task<TableVersions?>>? TableVersionProbe { get; set; }

    public ReportResultCache(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IMetadataCache metadata,
        ResultCacheOptions options, IConfiguration configuration, ILogger<ReportResultCache> logger,
        IReportRepository reports, IDistributedCache? l2 = null)
        : base(connectionFactory, queryContext)
    {
        _metadata = metadata;
        _reports = reports;
        _options = options;
        _l2 = l2;
        _logger = logger;
        // A summary may be read from a replica that is behind the primary's counter: the answer could be older than its key.
        _replicasOn = configuration.GetValue("ReadReplica:Enabled", false);
    }

    private bool On => _options.Enabled && _l2 is not null && !_replicasOn;

    /// <summary>Table scope is asked for, the SQL listener that learns the tables is running, and the database has not just refused to
    /// tell per-table write times.</summary>
    private bool TableScopeActive => _options.IsTableScope && SqlReadTracker.Started && DateTime.UtcNow.Ticks >= Interlocked.Read(ref _tableVersionsDownUntilTicks);

    public int MaxBodyBytes => _options.MaxBodyBytes;

    public async Task<ReportResultLookup> LookupAsync(Guid reportPublicId, string question, string? shape = null, CancellationToken ct = default)
    {
        // No tenant or user yet (an unauthenticated call the authorization filters will refuse): nothing to look up.
        if (!On || QueryContext.TenantId <= 0 || QueryContext.UserId <= 0) return ReportResultLookup.None;
        var now = DateTime.UtcNow.Ticks;
        if (NotCacheableUntil.TryGetValue(reportPublicId, out var until) && now < until) return ReportResultLookup.None;
        if (now < Interlocked.Read(ref _downUntilTicks)) { CacheMetrics.ResultCache("skip-down"); return ReportResultLookup.None; }

        // The report's own row is part of the question: a write to one report moves only ITS key (the tenant stamp no longer moves for it, see
        // IMetadataCache.InvalidateReportDefinitions), so creating or editing a report leaves every other report's cached pages alone. The same
        // read is the visibility check a cached answer must not skip: report roles are not in the stamp. The entry is a cached one, and
        // the run reads the same one right after.
        var report = await _reports.GetVisibleReportAsync(reportPublicId, ct);
        if (report is null) return ReportResultLookup.None;
        var reportStamp = string.Concat("|r", ReportStampOf(report));

        if (shape is not null && TableScopeActive && report.ReportType == "Table")
        {
            // Keyed on the tables the answer read: the stamp holds only what a write to ONE table or app does not move (see
            // IMetadataCache.TableScopedStampAsync), and the key holds the versions of the tables and apps this answer read.
            var tableStamp = await _metadata.TableScopedStampAsync(QueryContext.TenantId);
            if (tableStamp is null) { CacheMetrics.ResultCache("skip-versions"); return ReportResultLookup.None; }
            var scoped = await LookupByTablesAsync(reportPublicId, question, shape, string.Concat(tableStamp, reportStamp), ct);
            if (scoped is not null) return scoped;
            // Fall back to tenant scope if the database cannot report per-table write times.
        }

        var stamp = await _metadata.VersionStampAsync(QueryContext.TenantId);
        if (stamp is null) { CacheMetrics.ResultCache("skip-versions"); return ReportResultLookup.None; }
        stamp = string.Concat(stamp, reportStamp);

        (long Dbts, bool Quiet) version;
        await using (var connection = await OpenConnectionAsync(ct))
            version = await connection.QuerySingleAsync<(long, bool)>(new CommandDefinition(DataVersionSql, cancellationToken: ct));
        if (!version.Quiet) { CacheMetrics.ResultCache("skip-write-open"); return ReportResultLookup.None; }

        var key = KeyFor(QueryContext.TenantId, QueryContext.UserId, stamp, version.Dbts, reportPublicId, question);
        return await ReadBodyAsync(key, null, null, ct);
    }

    /// <summary>Table scope. Null = per-table versions are not available (use the tenant-wide key).</summary>
    private async Task<ReportResultLookup?> LookupByTablesAsync(Guid reportPublicId, string question, string shape, string stamp, CancellationToken ct)
    {
        var dependencyKey = DependencyKeyFor(QueryContext.TenantId, QueryContext.UserId, stamp, reportPublicId, shape);
        string[]? tables;
        try
        {
            tables = await ReadDependenciesAsync(dependencyKey, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Down(ex);
            return ReportResultLookup.None;
        }

        // First time this question is asked (or the list expired): nothing can be keyed yet. The run reports the tables it reads,
        // and from the next run on the question has a key.
        if (tables is null)
        {
            CacheMetrics.ResultCache("table-learn");
            return new ReportResultLookup(null, null, dependencyKey, null);
        }

        TableVersions? versions;
        try
        {
            versions = await ReadTableVersionsAsync(tables, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            TableVersionsUnavailable(ex);
            return null;
        }
        if (versions is null) return null;

        // A table was written a moment ago: that write may not be committed yet, and an answer read now could miss it.
        if (versions.Value.NewestWriteAgeMs < Math.Max(0, _options.WriteQuarantineMs))
        {
            CacheMetrics.ResultCache("skip-recent-write");
            return new ReportResultLookup(null, null, dependencyKey, tables);
        }

        // A table or app of the answer had a metadata write (a field, a relationship, a variable...) a moment ago, which may still be open.
        if (versions.Value.ScopedNewestAgeMs < Math.Max(0, _options.ScopedQuarantineMs))
        {
            CacheMetrics.ResultCache("skip-scope-write");
            return new ReportResultLookup(null, null, dependencyKey, tables);
        }

        var tableVersions = versions.Value.ScopedStamp.Length == 0 ? versions.Value.Stamp : string.Concat(versions.Value.Stamp, "|", versions.Value.ScopedStamp);
        var key = KeyForTables(QueryContext.TenantId, QueryContext.UserId, stamp, tableVersions, reportPublicId, question);
        return await ReadBodyAsync(key, dependencyKey, tables, ct);
    }

    private async Task<ReportResultLookup> ReadBodyAsync(string key, string? dependencyKey, string[]? tables, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ReadTimeout);
            var body = await _l2!.GetAsync(key, timeout.Token);
            CacheMetrics.ResultCache(body is { Length: > 0 } ? "hit" : "miss");
            return new ReportResultLookup(key, body is { Length: > 0 } ? body : null, dependencyKey, tables);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Down(ex);
            return ReportResultLookup.None;
        }
    }

    public void Store(ReportResultLookup lookup, byte[] body)
    {
        if (!On) return;

        // Table scope: the run that just finished tells which tables it read.
        if (lookup.DependencyKey is not null)
        {
            var read = ReportReadScope.Current;
            // Nothing observed, or a statement could not be read: the answer cannot be tied to tables, so it is neither kept nor learned from.
            // skip-read-incomplete: a statement or a ready cached field could not be tied to tables (the reason goes to the Server-Timing header);
            // skip-read-set: the run read no data table at all (answered from the search index, or nothing was observed).
            if (read is { Incomplete: true }) { CacheMetrics.ResultCache("skip-read-incomplete", read.IncompleteReason); return; }
            if (read is null || read.Tables.Count == 0) { CacheMetrics.ResultCache("skip-read-set"); return; }
            var seen = read.Tables;
            var known = lookup.Tables;
            if (known is null || !seen.All(t => known.Contains(t)))
            {
                // The list was missing or too short: remember the union. This answer was keyed on fewer tables than it read, so it is not kept.
                RememberDependencies(lookup.DependencyKey, known is null ? [.. seen] : [.. known.Union(seen, StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
                CacheMetrics.ResultCache(known is null ? "table-learned" : "table-grown");
                return;
            }
        }

        if (lookup.Key is null || body.Length > _options.MaxBodyBytes) return;
        var key = lookup.Key;
        var ttl = TtlFor(ReportReadScope.Current, tableScope: lookup.DependencyKey is not null);
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _l2!.SetAsync(key, body, new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl }, timeout.Token);
                CacheMetrics.ResultCacheBytes(body.Length);
            }
            catch (Exception ex) { Down(ex); }
        });
    }

    /// <summary>
    /// How long a stored answer is kept. Tenant scope, and any answer that read the clock: <see cref="ResultCacheOptions.TtlSeconds"/>.
    /// Table scope, nothing time-based: <see cref="ResultCacheOptions.StableTtlSeconds"/>, but never past the next UTC midnight — the day
    /// <c>Today()</c> and relative-date filters move on, and the day stored and cached fields that use them are rebuilt. Both times are what
    /// the app settings say (at least 1 s); there is no ceiling in code.
    /// </summary>
    internal TimeSpan TtlFor(ReportReadSet? read, bool tableScope)
    {
        var shortSeconds = Math.Max(1, _options.TtlSeconds);
        if (!tableScope || read is null || read.ShortLived) return TimeSpan.FromSeconds(shortSeconds);

        var stableSeconds = Math.Max(1, _options.StableTtlSeconds);
        var now = Clock();
        var untilMidnight = (long)Math.Ceiling((now.Date.AddDays(1) - now).TotalSeconds);
        return TimeSpan.FromSeconds(Math.Max(1, Math.Min(stableSeconds, untilMidnight)));
    }

    /// <summary>The UTC clock; tests set it.</summary>
    internal static Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public void MarkNotCacheable(Guid reportPublicId)
    {
        if (!On) return;
        if (NotCacheableUntil.Count > 50_000) NotCacheableUntil.Clear();
        NotCacheableUntil[reportPublicId] = (DateTime.UtcNow + NotCacheableFor).Ticks;
    }

    // ---- table scope: what a question depends on ---------------------------------------------------------------------------------

    private TimeSpan DependencyTtl => TimeSpan.FromMinutes(Math.Clamp(_options.DependencyTtlMinutes, 1, 60));

    /// <summary>The tables a question was last seen to read: this process's copy, else Redis. Null = not learned (yet).</summary>
    private async Task<string[]?> ReadDependenciesAsync(string dependencyKey, CancellationToken ct)
    {
        if (Dependencies.TryGetValue(dependencyKey, out var known) && DateTime.UtcNow.Ticks < known.UntilTicks) return known.Tables;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ReadTimeout);
        var raw = await _l2!.GetAsync(dependencyKey, timeout.Token);
        if (raw is not { Length: > 0 }) return null;
        var tables = Encoding.UTF8.GetString(raw).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (tables.Length == 0) return null;
        RememberLocally(dependencyKey, tables);
        return tables;
    }

    private void RememberDependencies(string dependencyKey, string[] tables)
    {
        RememberLocally(dependencyKey, tables);
        var raw = Encoding.UTF8.GetBytes(string.Join('\n', tables));
        var ttl = DependencyTtl;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _l2!.SetAsync(dependencyKey, raw, new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl }, timeout.Token);
            }
            catch (Exception ex) { Down(ex); }
        });
    }

    private void RememberLocally(string dependencyKey, string[] tables)
    {
        if (Dependencies.Count >= MaxDependencies) Dependencies.Clear();
        Dependencies[dependencyKey] = (tables, (DateTime.UtcNow + DependencyTtl).Ticks);
    }

    private async Task<TableVersions?> ReadTableVersionsAsync(IReadOnlyList<string> tables, CancellationToken ct)
    {
        if (TableVersionProbe is { } probe) return await probe(tables, ct);

        var names = tables.Select(t => t[(t.IndexOf('.') + 1)..]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var tableIds = TableIdsOf(tables);
        // Too many tables for the scoped read: not an error, this answer is then keyed on the tenant-wide stamp.
        if (tableIds.Length > MaxScopedTables) return null;

        IReadOnlyList<(string Name, string? LastWrite, long? AgeMs, string? StartedAt)> rows;
        IReadOnlyList<(string Grp, long V, long AgeMs)> scoped = [];
        await using (var connection = await OpenConnectionAsync(ct))
        {
            if (tableIds.Length == 0)
                rows = (await connection.QueryAsync<(string, string?, long?, string?)>(new CommandDefinition(TableVersionSql, new { names }, cancellationToken: ct))).ToList();
            else
            {
                // One round trip for both: the tables' write times and the scoped metadata versions of the tables and their apps.
                var scopedRows = tableIds.SelectMany(MetadataCacheGroups.RowsOfTable).ToArray();
                using var multi = await connection.QueryMultipleAsync(new CommandDefinition(
                    string.Concat(TableVersionSql, ";\n", ScopedVersionSql), new { names, rows = scopedRows, tableIds }, cancellationToken: ct));
                rows = (await multi.ReadAsync<(string, string?, long?, string?)>()).ToList();
                scoped = (await multi.ReadAsync<(string, long, long)>()).ToList();
            }
        }
        var (scopedStamp, scopedAge) = CombineScoped(scoped);
        return Combine(tables, rows) with { ScopedStamp = scopedStamp, ScopedNewestAgeMs = scopedAge };
    }

    /// <summary>The ids of the tables of a learned list (<c>data.t_12</c> is table 12); names that are not record tables are left out.</summary>
    internal static long[] TableIdsOf(IEnumerable<string> tables) =>
        tables.Select(t => t[(t.IndexOf('.') + 1)..])
            .Where(n => n.Length > 2 && n.StartsWith("t_", StringComparison.OrdinalIgnoreCase) && long.TryParse(n.AsSpan(2), out _))
            .Select(n => long.Parse(n.AsSpan(2)))
            .Distinct().Order().ToArray();

    /// <summary>The stamp and newest-move age of the scoped version rows that exist (a row never written is not there: a table or app nobody
    /// has scoped-written to contributes nothing, and the first such write adds its row, which changes the stamp).</summary>
    internal static (string Stamp, long NewestAgeMs) CombineScoped(IEnumerable<(string Grp, long V, long AgeMs)> rows)
    {
        var newest = long.MaxValue;
        var sb = new StringBuilder();
        foreach (var row in rows.OrderBy(r => r.Grp, StringComparer.Ordinal))
        {
            sb.Append(row.Grp).Append('=').Append(row.V).Append('|');
            newest = Math.Min(newest, Math.Max(0, row.AgeMs));
        }
        return (sb.ToString(), newest);
    }

    /// <summary>The stamp and newest-write age of a list of tables from the rows the database returned. A table the database does not know
    /// is part of the stamp as <c>?</c> (a dropped table is a change).</summary>
    internal static TableVersions Combine(IReadOnlyList<string> tables, IEnumerable<(string Name, string? LastWrite, long? AgeMs, string? StartedAt)> rows)
    {
        var byName = rows.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var newest = long.MaxValue;
        var started = byName.Values.Select(r => r.StartedAt).FirstOrDefault(s => s is not null) ?? "?";
        var sb = new StringBuilder();
        foreach (var table in tables.Order(StringComparer.Ordinal))
        {
            if (!byName.TryGetValue(table, out var row)) { sb.Append(table).Append("=?|"); continue; }
            sb.Append(table).Append('=').Append(row.LastWrite ?? "-").Append('|');
            if (row.AgeMs is { } age) newest = Math.Min(newest, Math.Max(0, age));
        }
        sb.Append("start=").Append(started);
        return new TableVersions(sb.ToString(), newest);
    }

    private void TableVersionsUnavailable(Exception ex)
    {
        Interlocked.Exchange(ref _tableVersionsDownUntilTicks, (DateTime.UtcNow + TableVersionsRetryAfter).Ticks);
        CacheMetrics.ResultCache("skip-table-versions");
        _logger.LogWarning(ex, "Report result cache: the database would not tell per-table write times (sys.dm_db_index_usage_stats / VIEW DATABASE STATE); using the tenant-wide data version for the next 5 minutes");
    }

    // ---- keys --------------------------------------------------------------------------------------------------------------------

    /// <summary>The report row's version as part of the question: its creation and last-modified times (every SQL that writes a report row
    /// through the report repository sets ModifiedOn). Hashed with the rest, so it never shows in a key.</summary>
    internal static string ReportStampOf(PowerBase.Domain.Entities.Report report) =>
        string.Concat(report.CreatedOn.Ticks.ToString("x"), ".", (report.ModifiedOn?.Ticks ?? 0).ToString("x"));

    /// <summary>The only place a result key is built: tenant first, then user, the hashed versions and question (doc 23 §4).</summary>
    internal static string KeyFor(long tenantId, long userId, string stamp, long dbts, Guid reportPublicId, string question)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(stamp, "\u0001", question))));
        return $"rr:t{tenantId}:u{userId}:d{dbts}:r{reportPublicId:N}:{hash}";
    }

    /// <summary>Table scope key: the same parts, with the hashed last-write stamps of the answer's tables in place of the tenant-wide counter.</summary>
    internal static string KeyForTables(long tenantId, long userId, string stamp, string tableVersions, Guid reportPublicId, string question)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(stamp, "\u0001", question))));
        var versions = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tableVersions)))[..16];
        return $"rr:t{tenantId}:u{userId}:s{versions}:r{reportPublicId:N}:{hash}";
    }

    /// <summary>Where the table list of a question lives: the same user, report and metadata versions as the answer, and the question
    /// with its page and "paging only" flags removed (every page of one list reads the same tables).</summary>
    internal static string DependencyKeyFor(long tenantId, long userId, string stamp, Guid reportPublicId, string shape)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(stamp, "\u0001", shape))));
        return $"rrd:t{tenantId}:u{userId}:r{reportPublicId:N}:{hash}";
    }

    private void Down(Exception ex)
    {
        Interlocked.Exchange(ref _downUntilTicks, (DateTime.UtcNow + TimeSpan.FromSeconds(30)).Ticks);
        CacheMetrics.ResultCache("error");
        _logger.LogWarning(ex, "Report result cache (Redis) unavailable; reports run without it for 30 s");
    }

    internal static void ResetForTests()
    {
        NotCacheableUntil.Clear();
        Dependencies.Clear();
        Interlocked.Exchange(ref _downUntilTicks, 0);
        Interlocked.Exchange(ref _tableVersionsDownUntilTicks, 0);
        Clock = () => DateTime.UtcNow;
    }
}
