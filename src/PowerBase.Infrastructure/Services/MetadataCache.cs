using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Diagnostics;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// Metadata cache supporting configurable backing stores via <see cref="MetadataCacheOptions.Provider"/>:
/// <c>InMemory</c> (process-local <see cref="IMemoryCache"/>), <c>Redis</c> (L1 memory + Redis L2), or
/// <c>AzureCache</c> (L1 memory + Azure Cache for Redis over TLS). Shared versions in SQL (<see cref="ICacheVersionStore"/>)
/// reach every API instance (ARC-01). Security groups (<see cref="MetadataCacheGroups.IsSecurityRelevant"/>) are never served
/// from cache when shared versions cannot be read.
/// </summary>
public sealed class MetadataCache : IMetadataCache
{
    private sealed class GroupState
    {
        public CancellationTokenSource Cts = new();
        public long Version;
        public long SharedVersion;
        public long QuarantineUntilTicks;
    }

    /// <summary>What this process last saw of a tenant's shared versions.</summary>
    private sealed class TenantVersions
    {
        public readonly Dictionary<string, long> Seen = new(StringComparer.Ordinal);
        /// <summary>When the version in <see cref="Seen"/> is older than the transaction quarantine (local clock), so the write it
        /// announced has committed: only from then on may a value read from SQL be shared through L2 under that version.</summary>
        public readonly Dictionary<string, long> SettledAtTicks = new(StringComparer.Ordinal);
        public long CheckedAtTicks;
        public bool Available;
        public bool EverRead;
    }

    private static readonly string[] TenantGroups =
        [MetadataCacheGroups.Fields, MetadataCacheGroups.Tables, MetadataCacheGroups.Apps, MetadataCacheGroups.Relationships, MetadataCacheGroups.Access, MetadataCacheGroups.Ids,
         MetadataCacheGroups.Forms, MetadataCacheGroups.Variables, MetadataCacheGroups.FieldTypes, MetadataCacheGroups.ConnectedTables, MetadataCacheGroups.ImportRuns,
         MetadataCacheGroups.AccessStamp, MetadataCacheGroups.FieldsStamp, MetadataCacheGroups.TablesStamp, MetadataCacheGroups.RelationshipsStamp,
         MetadataCacheGroups.AppsStamp, MetadataCacheGroups.VariablesStamp, MetadataCacheGroups.AccessScopedStamp];

    /// <summary>Groups that no report, form or permission answer depends on. Their writes must not move <see cref="VersionStampAsync"/>,
    /// which is part of every result-cache key: a scheduled import creating a run every few minutes would otherwise drop every cached
    /// report answer of the tenant each time. The global ones (Sessions, UserTokens, UserPreferences) are worse: one logout, token write or
    /// sidebar toggle by any user would drop the cached answers of EVERY tenant. Sessions and UserTokens only decide whether a request is
    /// let in, which happens before any answer is looked up; preferences are not part of any answer. The groups themselves still have their
    /// own versions, so their own cached values drop as before.</summary>
    /// <remarks>Access is out too, and <see cref="MetadataCacheGroups.AccessStamp"/> stands in for it: Access is bumped by every report
    /// definition write (create, edit, delete) to drop the cached copies of the report, and a report answer is keyed on its own report's
    /// last-modified time, so one report edit must not move the stamp of every other report. <see cref="Invalidate"/> bumps AccessStamp with
    /// Access, so every other Access write (roles, permissions, field access, record rules) still moves the stamp as before.
    /// Forms, Ids and ConnectedTables are out as well, because no cached REPORT answer reads them (checked against the run path: the run
    /// handler, the formula and relational projectors and the repositories behind them): form, layout, rule and page writes (which also
    /// bump Ids), report and form deletes, and connecting a table must not drop every report's pages. Ids holds public id → id maps that
    /// only a delete changes; a deleted table or app also moves Tables / Apps (still in), a deleted report is refused by the visible-report
    /// check before any lookup. The answers that DO read Forms (the record picker's element, see ReportResultCache.DataAnswers) ask for
    /// it back with <see cref="VersionStampAsync(long, IReadOnlyCollection{string})"/>. Variables stays in: report formulas read them.</remarks>
    private static readonly HashSet<string> OutsideVersionStamp = new(StringComparer.Ordinal)
    {
        MetadataCacheGroups.ImportRuns, MetadataCacheGroups.Sessions, MetadataCacheGroups.UserTokens, MetadataCacheGroups.UserPreferences,
        MetadataCacheGroups.Access, MetadataCacheGroups.Forms, MetadataCacheGroups.Ids, MetadataCacheGroups.ConnectedTables,
    };
    /// <summary>The full stamp (every answer that is not keyed on scoped versions) leaves out the tenant-wide stand-ins of the scopable groups:
    /// the groups themselves move with every write, scoped or not, which is what such an answer needs.</summary>
    private static readonly HashSet<string> StandInsLeftOut = new(StringComparer.Ordinal)
    {
        MetadataCacheGroups.FieldsStamp, MetadataCacheGroups.TablesStamp, MetadataCacheGroups.RelationshipsStamp,
        MetadataCacheGroups.AppsStamp, MetadataCacheGroups.VariablesStamp,
    };

    /// <summary>The table-scoped stamp leaves out the scopable groups themselves and holds their stand-ins, which move only with a write
    /// made without a scope; a scoped write moves the rows of its tables or app, which the answer's key holds for the tables it read.</summary>
    private static readonly HashSet<string> TableScopedLeftOut = new(StringComparer.Ordinal)
    {
        MetadataCacheGroups.Fields, MetadataCacheGroups.Tables, MetadataCacheGroups.Relationships,
        MetadataCacheGroups.Apps, MetadataCacheGroups.Variables, MetadataCacheGroups.AccessScopedStamp,
    };

    private static readonly string[] GlobalGroups =
        [MetadataCacheGroups.UserPermissions, MetadataCacheGroups.Sessions, MetadataCacheGroups.Users, MetadataCacheGroups.Tenants,
         MetadataCacheGroups.UserTokens, MetadataCacheGroups.UserPreferences];
    private static readonly JsonSerializerOptions RedisJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly IMemoryCache _cache;
    private readonly MetadataCacheOptions _options;
    private readonly ILogger<MetadataCache> _logger;
    private readonly ICacheVersionStore? _versions;
    private readonly CacheProviderKind _provider;
    private readonly string? _distributedConn;
    private readonly ConcurrentDictionary<(long Tenant, string Group), GroupState> _groups = new();
    private readonly ConcurrentDictionary<long, TenantVersions> _tenantVersions = new();

    /// <summary>Loads in flight by cache key: concurrent misses of one key share one factory call (no stampede at morning start-up).</summary>
    private readonly ConcurrentDictionary<string, Lazy<Task<object?>>> _inflight = new(StringComparer.Ordinal);

    /// <summary>Optional L2 (Azure Managed Redis): shared between instances so a new or restarted instance does not reload every
    /// definition from SQL. Only non-security groups, keyed by the group's shared SQL version (a moved version = a different key, so a
    /// stale entry is never read). Never trusted for permissions: those stay L1 + SQL.</summary>
    private readonly IDistributedCache? _l2;
    private long _l2DownUntilTicks;
    /// <summary>How the start-up connect to Redis ended, for the failure log (see <see cref="ConnectL2Async"/>).</summary>
    private volatile string _l2Connect = "not run";
    private static readonly DateTime Created = DateTime.UtcNow;
    /// <summary>The wait for an L2 write (which no request waits for).</summary>
    private const int L2WriteBudgetMs = 2000;
    /// <summary>Groups whose version bump failed here: their L2 entries (keyed by the unmoved version) may hold the old value, so this
    /// instance does not use L2 for them for a whole TTL. Other instances behave as without L2 (they too see the change only at TTL).</summary>
    private readonly ConcurrentDictionary<(long Tenant, string Group), long> _l2BlockedUntilTicks = new();
    private static readonly System.Text.Json.JsonSerializerOptions L2Json = new(System.Text.Json.JsonSerializerDefaults.General);
    /// <summary>
    /// Every group may use L2, the security groups too (multi-instance with MetadataCache:UseInMemoryCache = false would otherwise read
    /// permissions from SQL on every request). Safe for them because a security group is only ever read from any cache after this
    /// request read its shared versions from SQL (fail closed when they cannot be read, see GetOrAddAsync), the key carries that version,
    /// a value is shared only once its version has settled, and a failed bump blocks L2 for the group here.
    /// </summary>
    private static readonly HashSet<string> L2Groups = new(StringComparer.Ordinal)
    {
        MetadataCacheGroups.Fields, MetadataCacheGroups.Tables, MetadataCacheGroups.Apps, MetadataCacheGroups.Relationships, MetadataCacheGroups.Ids,
        MetadataCacheGroups.Access, MetadataCacheGroups.UserPermissions, MetadataCacheGroups.Sessions,
        MetadataCacheGroups.Forms, MetadataCacheGroups.Variables,
        MetadataCacheGroups.Users, MetadataCacheGroups.Tenants, MetadataCacheGroups.UserTokens, MetadataCacheGroups.FieldTypes,
        MetadataCacheGroups.ConnectedTables, MetadataCacheGroups.ImportRuns, MetadataCacheGroups.UserPreferences,
    };

    public MetadataCache(IMemoryCache cache, IOptions<MetadataCacheOptions> options, ILogger<MetadataCache> logger, ICacheVersionStore? versions = null,
        IDistributedCache? l2 = null)
    {
        _options = options.Value;
        _l2 = _options.SharedVersions && versions is not null ? l2 : null;   // L2 keys need the shared versions
        // Bounded memory: its own cache with a size limit (entries of 1 unit each). Not the shared IMemoryCache, whose other users set
        // no entry sizes (a size-limited cache refuses those).
        _cache = _options.SizeLimitEntries > 0
            ? new MemoryCache(new MemoryCacheOptions { SizeLimit = _options.SizeLimitEntries, CompactionPercentage = 0.2 })
            : cache;
        _logger = logger;
        _versions = _options.SharedVersions ? versions : null;
        _provider = _options.ResolveProvider();
        _distributedConn = _options.ResolveDistributedConnectionString();
    }

    public bool StoresEntries => _options.Enabled && (_options.UseInMemoryCache || _l2 is not null);

    public CacheProviderKind ActiveProvider =>
        _provider != CacheProviderKind.InMemory && !string.IsNullOrWhiteSpace(_distributedConn) ? _provider : CacheProviderKind.InMemory;

    public async Task<T> GetOrAddAsync<T>(long tenantId, string group, string key, Func<Task<T>> factory) where T : class
    {
        if (CacheMetrics.SummaryDue())
            _logger.LogInformation("Cache metrics since start: {Metrics}", string.Join(", ", CacheMetrics.Snapshot().Select(m => $"{m.Key}={m.Value}")));
        if (!_options.Enabled)
        {
            CacheMetrics.Lookup(group, CacheMetrics.Source.Bypass);
            CacheRequestStats.Bypass();
            return await FromSqlAsync(factory);
        }

        // Other instances' writes first: a moved version drops the group here before it is read. Without readable versions a
        // security group is answered from SQL every time (fail closed); other groups keep the local behaviour.
        if (_versions is not null && !await SyncAsync(tenantId) && MetadataCacheGroups.IsSecurityRelevant(group))
        {
            CacheMetrics.Lookup(group, CacheMetrics.Source.Bypass);
            CacheRequestStats.Bypass();
            return await FromSqlAsync(factory);
        }

        var state = _groups.GetOrAdd((tenantId, group), _ => new GroupState());
        var cacheKey = $"mc:{tenantId}:{group}:{key}";
        if (_options.UseInMemoryCache && _cache.TryGetValue(cacheKey, out T? hit) && hit is not null)
        {
            _logger.LogDebug("Metadata cache L1 hit {Key}", cacheKey);
            CacheMetrics.Lookup(group, CacheMetrics.Source.L1);
            CacheRequestStats.L1Hit();
            return hit;
        }

        long version;
        long sharedVersion;
        CancellationToken token;
        bool quarantined;
        lock (state)
        {
            version = state.Version;
            sharedVersion = state.SharedVersion;
            token = state.Cts.Token;
            quarantined = DateTime.UtcNow.Ticks < state.QuarantineUntilTicks;
        }

        T? value;
        if (quarantined)
        {
            CacheMetrics.Lookup(group, CacheMetrics.Source.Bypass);
            CacheRequestStats.Bypass();
            value = await FromSqlAsync(factory);   // not stored anyway: no point sharing the load
        }
        else
        {
            var mine = new Lazy<Task<object?>>(async () => await LoadAsync(tenantId, group, sharedVersion, key, factory));
            var load = _inflight.GetOrAdd(cacheKey, mine);
            // The loading request counts where it was answered (L2 or SQL, inside LoadAsync); the others waited for it.
            if (!ReferenceEquals(load, mine)) CacheMetrics.Lookup(group, CacheMetrics.Source.Shared);
            try { value = (T?)await load.Value; }
            finally { _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<object?>>>(cacheKey, load)); }
        }
        _logger.LogDebug("Metadata cache miss {Key} (provider={Provider})", cacheKey, ActiveProvider);
        if (value is null || quarantined || !_options.UseInMemoryCache) return value!;

        lock (state)
        {
            // A write started while the factory ran: what it read may already be out of date.
            if (state.Version != version) return value;
        }

        // The entry hangs on the group's token, so a write that lands right after the check above still evicts it.
        var entry = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(Math.Max(1, _options.TtlHours)) }
            .AddExpirationToken(new CancellationChangeToken(token));
        // A size-limited IMemoryCache (CacheMemory:SizeLimitEntries) needs a size on every entry; one entry = one unit.
        entry.Size = 1;
        _cache.Set(cacheKey, value, entry);
        return value;
    }

    /// <summary>The factory (a SQL read), timed for the request's Server-Timing (<see cref="CacheRequestStats"/>).</summary>
    private static async Task<T> FromSqlAsync<T>(Func<Task<T>> factory)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return await factory(); }
        finally { CacheRequestStats.Sql(start); }
    }

    /// <summary>L1 miss: the shared L2 first (when on and healthy), then SQL — whose answer is also put in L2 for the other instances.</summary>
    private async Task<object?> LoadAsync<T>(long tenantId, string group, long sharedVersion, string key, Func<Task<T>> factory) where T : class
    {
        var (l2Key, mayShare) = L2Key(tenantId, group, key);
        if (l2Key is not null)
        {
            var l2Start = System.Diagnostics.Stopwatch.GetTimestamp();   // also read by the failure log below
            var l2BudgetMs = Math.Max(10, _options.L2TimeoutMs);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(l2BudgetMs));
                using var l2Scope = StageProfile.Begin("cache.L2 Redis read + decode");
                byte[]? bytes;
                try { bytes = await _l2!.GetAsync(l2Key, timeout.Token); }
                finally { CacheRequestStats.L2Read(l2Start); }
                var fromL2 = bytes is { Length: > 0 } ? FromL2<T>(bytes) : null;
                CacheRequestStats.L2Outcome(fromL2 is not null);
                if (fromL2 is not null)
                {
                    CacheMetrics.Lookup(group, CacheMetrics.Source.L2);
                    return fromL2;
                }
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
            {
                // An entry this type cannot be read back from (written by another build): a miss, not a Redis outage.
                _logger.LogDebug(ex, "Metadata L2 entry {Key} could not be read; using SQL", l2Key);
            }
            catch (Exception ex)
            {
                L2Down(ex, "Read", group, l2Start, l2BudgetMs);
                l2Key = null;
            }
        }

        CacheMetrics.Lookup(group, CacheMetrics.Source.Sql);
        var value = await StageProfile.TimeAsync("cache.SQL metadata load (no Redis or miss)", () => FromSqlAsync(factory));
        // Decided before the SQL read started: a version that moved less than the quarantine ago may announce a write still open, and
        // what SQL returned may be the old value — shared under the new version it would be served to every instance for hours.
        if (l2Key is not null && mayShare && value is not null)
        {
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value, L2Json);
            // Not awaited by the request: L2 is a shared speed-up, never on the critical path.
            _ = Task.Run(async () =>
            {
                var writeStart = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(L2WriteBudgetMs));
                    await _l2!.SetAsync(l2Key, bytes, new DistributedCacheEntryOptions
                        { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(Math.Max(1, _options.TtlHours)) }, timeout.Token);
                    CacheMetrics.L2BytesWritten(group, bytes.Length);
                }
                catch (Exception ex) { L2Down(ex, "Write", group, writeStart, L2WriteBudgetMs); }
            });
        }
        return value;
    }

    /// <summary>Reads an L2 entry back. Interfaces System.Text.Json cannot build (IReadOnlySet&lt;T&gt;: permission codes) are read as their
    /// concrete type.</summary>
    internal static T? FromL2<T>(byte[] bytes) where T : class
    {
        var t = typeof(T);
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IReadOnlySet<>))
            return (T?)System.Text.Json.JsonSerializer.Deserialize(bytes, typeof(HashSet<>).MakeGenericType(t.GetGenericArguments()), L2Json);
        return System.Text.Json.JsonSerializer.Deserialize<T>(bytes, L2Json);
    }

    /// <summary>
    /// The L2 key, or null when L2 must not be used: off, down, a security group, the group's shared version unknown, or its bump failed
    /// here. <c>MayShare</c>: a value read from SQL now may be written under that key (the version has settled, see
    /// <see cref="TenantVersions.SettledAtTicks"/>). Reading is always allowed: no value is ever written for an unsettled version.
    /// </summary>
    private (string? Key, bool MayShare) L2Key(long tenantId, string group, string key)
    {
        var now = DateTime.UtcNow.Ticks;
        if (_l2 is null || !L2Groups.Contains(group) || now < Interlocked.Read(ref _l2DownUntilTicks)) return (null, false);
        if (_l2BlockedUntilTicks.TryGetValue((tenantId, group), out var blockedUntil) && now < blockedUntil) return (null, false);
        if (!_tenantVersions.TryGetValue(tenantId, out var tv)) return (null, false);
        long version;
        bool settled;
        lock (tv)
        {
            if (!tv.Available) return (null, false);
            version = tv.Seen.TryGetValue(group, out var v) ? v : 0;
            settled = !tv.SettledAtTicks.TryGetValue(group, out var at) || now >= at;
        }
        return (L2KeyFor(_options.L2KeyPrefix, tenantId, group, version, key), settled);
    }

    /// <summary>The only place an L2 key is built: tenant first, then group and its shared version (doc 23 §4).</summary>
    internal static string L2KeyFor(string prefix, long tenantId, string group, long version, string key) =>
        $"{prefix}:t{tenantId}:{group}:v{version}:{key}";

    /// <summary>
    /// Opens the Redis connection before the first request. The Redis client connects inside its first command and waits for the
    /// connection without looking at that command's cancellation token, so the bound is put on the wait here; a connect that outlives it
    /// carries on in the background and is used by whatever comes after. A failure here does not open the 30 s circuit: nothing was
    /// asked of Redis on behalf of a request.
    /// </summary>
    public async Task<bool> ConnectL2Async(CancellationToken ct = default)
    {
        if (_l2 is null || !_options.Enabled) return true;
        var budgetMs = Math.Max(100, _options.L2ConnectBudgetMs);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        Task<byte[]?>? probe = null;
        try
        {
            // A read of a key that is never written: one round trip, nothing stored.
            probe = _l2.GetAsync($"{_options.L2KeyPrefix}:connect-probe", CancellationToken.None);
            // If the wait below gives up and the probe fails later, nobody is left to observe it.
            _ = probe.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            await probe.WaitAsync(TimeSpan.FromMilliseconds(budgetMs), ct);
            var ms = (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _l2Connect = $"ok in {ms} ms";
            _logger.LogInformation("Metadata L2 cache (Redis) connected in {Ms} ms before the first request", ms);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _l2Connect = "cancelled";
            return false;
        }
        // Only our own wait running out: the Redis client's own timeout (a TimeoutException too) comes from a probe that has completed.
        catch (TimeoutException) when (probe is { IsCompleted: false })
        {
            _l2Connect = $"not done after {budgetMs} ms";
            _logger.LogWarning("Metadata L2 cache (Redis) did not connect within {BudgetMs} ms; the instance takes traffic anyway and the connect carries on in the background", budgetMs);
            return false;
        }
        catch (Exception ex)
        {
            _l2Connect = $"failed ({ex.GetType().Name})";
            _logger.LogWarning(ex, "Metadata L2 cache (Redis) could not connect after {Ms} ms; reads go to SQL until it can",
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return false;
        }
    }

    /// <summary>
    /// A Redis call failed or ran out of its budget: skip L2 for 30 s. The warning says which call, how long it had waited against which
    /// budget, whether the start-up connect had finished, how old this process is and what the thread pool and the GC were doing, so a
    /// stall of Redis itself can be told from one of this process. The text starts as it always did (alerts and queries look for it).
    /// </summary>
    private void L2Down(Exception ex, string operation, string group, long startTimestamp, int budgetMs)
    {
        Interlocked.Exchange(ref _l2DownUntilTicks, (DateTime.UtcNow + TimeSpan.FromSeconds(30)).Ticks);
        CacheMetrics.L2Error();
        var elapsedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        var outcome = ex is OperationCanceledException ? "ran out of its budget" : $"failed ({ex.GetType().Name})";
        _logger.LogWarning(ex,
            "Metadata L2 cache (Redis) unavailable; using SQL for 30 s. {Operation} of group {Group} {Outcome} after {ElapsedMs} ms (budget {BudgetMs} ms); " +
            "start-up connect: {StartupConnect}; cache created {UptimeSec} s ago; thread pool {PoolThreads} threads, {PoolQueued} queued; gen2 GCs {Gen2Collections}",
            operation, group, outcome, elapsedMs, budgetMs, _l2Connect, (long)(DateTime.UtcNow - Created).TotalSeconds,
            ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount, GC.CollectionCount(2));
    }

    public void Invalidate(long tenantId, string group, bool inTransaction = false)
    {
        if (!_options.Enabled) return;
        InvalidateGroup(tenantId, group, inTransaction);
        // What the result cache's stamp stands on for the group: Access (the group itself is outside the stamp, see OutsideVersionStamp)
        // and the groups that writes can be scoped on, whose tenant-wide part moves with every write made without a scope.
        if (MetadataCacheGroups.StampOf(group) is { } stand) InvalidateGroup(tenantId, stand, inTransaction);
    }

    public void Invalidate(long tenantId, string group, CacheScope scope, bool inTransaction = false)
    {
        if (!_options.Enabled) return;
        var rows = MetadataCacheGroups.ScopedRows(group, scope);
        if (rows.Count == 0 || _versions is null)
        {
            // Nothing to scope on (or no shared versions to put a scoped row in): an ordinary write.
            Invalidate(tenantId, group, inTransaction);
            return;
        }

        // The cached entries of the group go as for any write (every instance drops the group), and the group's own version moves, so a
        // tenant-scope answer (Summary, Chart, a fallback) that is keyed on the whole stamp still leaves. The scoped rows are what a
        // table-scoped answer is keyed on; the tenant-wide stand-in is NOT moved.
        InvalidateGroup(tenantId, group, inTransaction);
        // Access is outside the stamp and AccessStamp (unscoped writes only) stands in for it; a scoped write must still move the full stamp.
        if (group == MetadataCacheGroups.Access) InvalidateGroup(tenantId, MetadataCacheGroups.AccessScopedStamp, inTransaction);
        foreach (var row in rows)
        {
            if (_versions.Bump(tenantId, row)) continue;
            // The row could not be moved: fall back to moving what every answer is keyed on, so nothing stays cached on an old version.
            if (MetadataCacheGroups.StampOf(group) is { } stand) InvalidateGroup(tenantId, stand, inTransaction);
            break;
        }
    }

    public void InvalidateReportDefinitions(long tenantId, bool inTransaction = false)
    {
        if (!_options.Enabled) return;
        // The cached entries go like for any Access write; the stamp stays where it is (the answers are keyed on the report's own row).
        InvalidateGroup(tenantId, MetadataCacheGroups.Access, inTransaction);
    }

    private void InvalidateGroup(long tenantId, string group, bool inTransaction)
    {
        InvalidateLocal(tenantId, group, inTransaction);
        // Every other instance: the shared version moves now (before the write), so they stop caching the group on their next request.
        if (_versions is not null && !_versions.Bump(tenantId, group) && _l2 is not null)
            _l2BlockedUntilTicks[(tenantId, group)] = (DateTime.UtcNow + TimeSpan.FromHours(Math.Max(1, _options.TtlHours))).Ticks;
    }

    public Task<string?> VersionStampAsync(long tenantId) => StampAsync(tenantId, null, tableScoped: false);

    public Task<string?> VersionStampAsync(long tenantId, IReadOnlyCollection<string> alsoGroups) => StampAsync(tenantId, alsoGroups, tableScoped: false);

    public Task<string?> TableScopedStampAsync(long tenantId, IReadOnlyCollection<string>? alsoGroups = null) => StampAsync(tenantId, alsoGroups, tableScoped: true);

    private async Task<string?> StampAsync(long tenantId, IReadOnlyCollection<string>? alsoGroups, bool tableScoped)
    {
        if (!_options.Enabled || _versions is null) return null;
        if (!await SyncAsync(tenantId) || !await SyncAsync(MetadataCacheGroups.GlobalTenant)) return null;
        var now = DateTime.UtcNow.Ticks;
        // Left out of the stamp, unless this answer asked for the group back. The full stamp holds the groups themselves (every write moves
        // them, scoped or not) and leaves out their tenant-wide stand-ins; the table-scoped one holds the stand-ins instead.
        var left = tableScoped ? TableScopedLeftOut : StandInsLeftOut;
        bool Outside(string group) => (OutsideVersionStamp.Contains(group) || left.Contains(group)) && alsoGroups?.Contains(group) != true;
        string? Part(long t)
        {
            if (!_tenantVersions.TryGetValue(t, out var tv)) return null;
            lock (tv)
            {
                if (!tv.Available) return null;
                // A version younger than the quarantine (age unknown counts as "just moved") may announce a write still open.
                if (tv.SettledAtTicks.Any(g => !Outside(g.Key) && now < g.Value)) return null;
                return string.Join(",", tv.Seen.Where(g => !Outside(g.Key))
                    .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}={g.Value}"));
            }
        }
        var tenant = Part(tenantId);
        var global = Part(MetadataCacheGroups.GlobalTenant);
        return tenant is null || global is null ? null : $"{tenant}|{global}";
    }

    public void FlushTenant(long tenantId)
    {
        var groups = tenantId == MetadataCacheGroups.GlobalTenant ? GlobalGroups : TenantGroups;
        foreach (var group in groups.Union(_groups.Keys.Where(k => k.Tenant == tenantId).Select(k => k.Group)).ToList())
            Invalidate(tenantId, group);
    }

    private void InvalidateLocal(long tenantId, string group, bool inTransaction)
    {
        var state = _groups.GetOrAdd((tenantId, group), _ => new GroupState());
        var quarantine = TimeSpan.FromSeconds(inTransaction ? _options.TransactionQuarantineSeconds : _options.WriteQuarantineSeconds);
        CancellationTokenSource old;
        lock (state)
        {
            state.Version++;
            state.SharedVersion++;
            state.QuarantineUntilTicks = Math.Max(state.QuarantineUntilTicks, (DateTime.UtcNow + quarantine).Ticks);
            old = state.Cts;
            state.Cts = new CancellationTokenSource();
        }
        old.Cancel();
    }

    /// <summary>Reads the tenant's shared versions when due and drops every group whose version moved since this process last looked.
    /// Returns whether the versions are known (false = unreadable: security groups must bypass the cache).</summary>
    private async Task<bool> SyncAsync(long tenantId)
    {
        var tv = _tenantVersions.GetOrAdd(tenantId, _ => new TenantVersions());
        var scope = CacheVersionScope.Current;
        // In a request: once per tenant, and every cache use of the request waits for that one read — also uses running in parallel
        // (Task.WhenAll in a handler), which must not answer from versions older than the request.
        if (scope is not null)
            return await scope.SyncOnceAsync(tenantId, () => ReadVersionsAsync(tenantId, tv));

        bool due;
        lock (tv)
            due = DateTime.UtcNow.Ticks - tv.CheckedAtTicks >= TimeSpan.FromMilliseconds(Math.Max(0, _options.VersionCheckIntervalMs)).Ticks;
        if (!due)
        {
            lock (tv) return tv.Available;
        }
        return await ReadVersionsAsync(tenantId, tv);
    }

    private async Task<bool> ReadVersionsAsync(long tenantId, TenantVersions tv)
    {
        // With L2 on, the ages too (one query either way): they say when a version has settled. Without them, "just moved".
        var syncStart = System.Diagnostics.Stopwatch.GetTimestamp();
        IReadOnlyDictionary<string, CacheGroupVersion>? withAge = _l2 is null ? null : await _versions!.ReadWithAgeAsync(tenantId);
        var remote = withAge?.ToDictionary(r => r.Key, r => r.Value.Version, StringComparer.Ordinal) ?? await _versions!.ReadAsync(tenantId);
        CacheRequestStats.Sync(syncStart);
        var moved = new List<string>();
        lock (tv)
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            tv.CheckedAtTicks = nowTicks;
            if (remote is null)
            {
                tv.Available = false;
                return false;
            }
            var quarantineTicks = TimeSpan.FromSeconds(Math.Max(_options.TransactionQuarantineSeconds, _options.WriteQuarantineSeconds)).Ticks;
            var groups = remote.Keys.Union(tv.Seen.Keys).ToList();
            foreach (var group in groups)
            {
                var now = remote.TryGetValue(group, out var v) ? v : 0;
                var known = tv.Seen.TryGetValue(group, out var before);
                // First read of this tenant: nothing is cached for it yet (every cache use syncs first), so nothing moved.
                if (tv.EverRead && (known ? before : 0) != now) moved.Add(group);
                if (!known || before != now)
                {
                    // A group never bumped (no row) has nothing in flight. Otherwise: settled once its age passes the quarantine; an
                    // unknown age counts as "moved just now".
                    var ageTicks = withAge is not null && withAge.TryGetValue(group, out var gv) ? TimeSpan.FromMilliseconds(gv.AgeMs).Ticks : 0;
                    tv.SettledAtTicks[group] = remote.ContainsKey(group) ? nowTicks + Math.Max(0, quarantineTicks - ageTicks) : 0;
                }
                tv.Seen[group] = now;
            }
            // Versions were unreadable until now: groups cached meanwhile (non-security ones may be) could be stale — drop them all once.
            if (!tv.Available)
                moved.AddRange(_groups.Keys.Where(k => k.Tenant == tenantId).Select(k => k.Group));
            tv.EverRead = true;
            tv.Available = true;
            foreach (var group in groups)
            {
                if (_groups.TryGetValue((tenantId, group), out var gs))
                    lock (gs) gs.SharedVersion = tv.Seen.TryGetValue(group, out var sv) ? sv : 0;
            }
        }
        foreach (var group in moved.Distinct())
        {
            // Another instance's write: its transaction may still be open, so the group stays uncached for the transaction quarantine.
            _logger.LogDebug("Metadata cache group {Group} of tenant {TenantId} changed on another instance", group, tenantId);
            InvalidateLocal(tenantId, group, inTransaction: true);
        }
        return true;
    }
}
