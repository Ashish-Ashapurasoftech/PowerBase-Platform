using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PowerBase.Application.Compute;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.RuntimeCache;

/// <summary>Runtime field cache settings (PLAN_Runtime_Field_Cache.md). Defaults live here, not in appsettings: off until P6 keeps the
/// cache in step with data changes, so a deployment without the section behaves exactly as before.</summary>
public sealed class RuntimeCacheOptions
{
    public const string SectionName = "RuntimeCache";

    /// <summary>Reports read Ready cached values in SQL, and the background builder runs. Off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Records worked out and written per batch.</summary>
    public int BatchSize { get; set; } = 5000;

    /// <summary>A Building row with no progress for this long belongs to a stopped builder and may be taken over.</summary>
    public int StaleBuildMinutes { get; set; } = 10;

    /// <summary>The most id ranges the builder works out at the same time in this whole process, whichever job asks: the report's own job
    /// and the app-wide job share it (8 is also the ceiling of automatic mode, <c>Reports:Summary:MaxAutoWorkers</c>). How many of them work
    /// at a moment is decided by the load (<c>Reports:Summary:ParallelWorkers</c> = 0: database, CPU and memory), not by this number.</summary>
    public int MaxWorkers { get; set; } = 8;

    /// <summary>Records per batch when several workers run. 0 (the default) = the same <see cref="BatchSize"/> as a single worker; a smaller
    /// number keeps the memory of many workers lower at the price of more round trips.</summary>
    public int ParallelBatchSize { get; set; }

    /// <summary>A further range waits while the memory of this API's container is at or above this percent and another range is working.
    /// The first range never waits, so a build is slowed, never stopped.</summary>
    public int HighMemoryPercent { get; set; } = 80;

    /// <summary>Keep a field's id ranges in the database (rt.RuntimeFieldBuildRange, tenant migration 107) so every API instance can work on
    /// the same build: more instances, a sooner Ready. Off, or without the table: the build is worked out by one process, as before.</summary>
    public bool ShareRanges { get; set; } = true;

    /// <summary>How long a claimed range belongs to the instance that took it. After this a range that is not done is taken over by another
    /// instance (the first one was killed or scaled in). Must be longer than the slowest range.</summary>
    public int RangeLeaseMinutes { get; set; } = 3;

    /// <summary>A range that fails or expires this many times fails the whole build.</summary>
    public int MaxRangeAttempts { get; set; } = 3;

    /// <summary>Seconds between two looks of an instance for ranges planned by another one (only tenants that had work are looked at this often).</summary>
    public int HelpPollSeconds { get; set; } = 5;

    /// <summary>Seconds between two sweeps of every tenant for a build that started somewhere else.</summary>
    public int HelpSweepSeconds { get; set; } = 30;

    public const string WhereApi = "Api", WhereCompute = "Compute";

    /// <summary>Which process builds the cache: <c>Api</c> (the default: the API's own worker, as before) or <c>Compute</c> (the API only writes
    /// a job to rt.RuntimeCacheJob; the ComputeWorker builds, shares the ranges between its replicas, keeps the cache in step with record
    /// changes and cleans up). Needs tenant migration 108 and the same RuntimeCache / Reports:Summary settings on the ComputeWorker. Read at
    /// start: changing it restarts the API.</summary>
    public string Where { get; set; } = WhereApi;

    /// <summary>True when the ComputeWorker builds the cache.</summary>
    public bool BuildsInCompute => string.Equals(Where, WhereCompute, StringComparison.OrdinalIgnoreCase);

    /// <summary>Seconds between two looks of a ComputeWorker replica for jobs the API wrote.</summary>
    public int JobPollSeconds { get; set; } = 3;

    /// <summary>Seconds between two looks of a ComputeWorker replica at record changes waiting to be applied to the cache.</summary>
    public int RefreshPollSeconds { get; set; } = 3;

    /// <summary>How long a claimed job belongs to the replica that took it; renewed every minute while it runs.</summary>
    public int JobLeaseMinutes { get; set; } = 5;

    /// <summary>How long the API keeps a report waiting for a job nobody has claimed (the ComputeWorker is down or not set up).</summary>
    public int JobUnclaimedMinutes { get; set; } = 2;

    /// <summary>The longest the API follows a job it handed over.</summary>
    public int JobFollowMinutes { get; set; } = 90;

    /// <summary>Automatic cleanup of the cache (cache plan, phase 2). Off until <see cref="RuntimeCacheCleanupOptions.Enabled"/>; then it only
    /// logs what it would remove until <see cref="RuntimeCacheCleanupOptions.DryRun"/> is switched off.</summary>
    public RuntimeCacheCleanupOptions Cleanup { get; set; } = new();
}

/// <summary>
/// Rules that keep the runtime field cache from growing without limit (RuntimeCache:Cleanup). Every rule removes only cached VALUES (and the
/// bookkeeping of fields nobody reads); a removed field is simply rebuilt by the next report that needs it, and until then the report reads
/// live data, so no rule changes what a report returns. Setting a number to 0 switches that rule off.
/// </summary>
public sealed class RuntimeCacheCleanupOptions
{
    /// <summary>Master switch. Off by default: a deployment without the section behaves as before.</summary>
    public bool Enabled { get; set; }

    /// <summary>While true (the default) the sweep only counts and logs what it would remove. Switch off after reading a few log lines.</summary>
    public bool DryRun { get; set; } = true;

    /// <summary>Minutes between two sweeps of one tenant (the loops that call it tick every 10 minutes).</summary>
    public int EveryMinutes { get; set; } = 30;

    /// <summary>A field that is Queued or Failed (reports do not read it) for this long loses its values; its state stays so it rebuilds on demand.</summary>
    public int StaleRowsHours { get; set; } = 24;

    /// <summary>A shared field (cache key 0) that no report has read for this many days loses its values and its state.</summary>
    public int UnusedDays { get; set; } = 14;

    /// <summary>A user's own copy (cache key = user id) that no report has read for this many hours is removed, even while the user stays logged in.</summary>
    public int UserIdleHours { get; set; } = 72;

    /// <summary>Remove the cache of fields whose field, table or app was deleted.</summary>
    public bool Orphans { get; set; } = true;

    /// <summary>Budget of one tenant's cache table in GiB (0 = no budget). Over it, the least recently read fields go first (not-Ready ones before Ready ones).</summary>
    public double MaxGiB { get; set; }

    /// <summary>Rows per delete statement. Below the 5,000 locks per index where SQL Server escalates to a table lock that would block reports.</summary>
    public int BatchSize { get; set; } = 4000;

    /// <summary>Milliseconds between two delete statements.</summary>
    public int PauseMs { get; set; } = 50;
}

/// <summary>The numbers one sweep of the cleanup runs with (<see cref="RuntimeCacheCleanupOptions"/>, copied so a test can set them directly).</summary>
public sealed record RuntimeCacheSweepSettings(bool DryRun, int StaleRowsHours, int UnusedDays, int UserIdleHours, bool Orphans, double MaxGiB, int BatchSize, int PauseMs)
{
    public static RuntimeCacheSweepSettings From(RuntimeCacheCleanupOptions o) =>
        new(o.DryRun, o.StaleRowsHours, o.UnusedDays, o.UserIdleHours, o.Orphans, o.MaxGiB, Math.Clamp(o.BatchSize, 100, 4900), Math.Max(0, o.PauseMs));
}

/// <summary>What one rule of a sweep removed (or, in a dry run, would remove): fields and value rows.</summary>
public sealed record RuntimeCacheSweepRule(string Rule, int Fields, long Rows);

/// <summary>The outcome of one sweep of one tenant. <see cref="UsedGiB"/> / <see cref="TotalRows"/> are read before the sweep.</summary>
public sealed record RuntimeCacheSweepResult(bool DryRun, IReadOnlyList<RuntimeCacheSweepRule> Rules, double UsedGiB, long TotalRows, bool OverBudget)
{
    public long RowsRemoved => Rules.Sum(r => r.Rows);
    public int FieldsTouched => Rules.Sum(r => r.Fields);
    public static RuntimeCacheSweepResult Nothing(bool dryRun) => new(dryRun, [], 0, 0, false);
}

public enum RuntimeCacheStatus : byte { Queued = 0, Building = 1, Ready = 2, Failed = 3 }

/// <summary>One cached value, in the column its value type sorts and compares in.</summary>
public readonly record struct RuntimeCacheValue(long RecordId, string? Text, decimal? Num, DateTime? Date);

/// <summary>The rt.RuntimeFieldValue / rt.RuntimeFieldCacheState store of the tenant database.</summary>
public interface IRuntimeFieldCacheStore
{
    /// <summary>The Ready cached fields of a table a report run by <paramref name="userId"/> may read: Fid → CacheKey (the user's own entry
    /// when there is one, else the shared one, 0). Empty when the cache is switched off.</summary>
    Task<IReadOnlyDictionary<int, long>> ReadyFieldsAsync(long tableId, long userId, CancellationToken ct = default);

    /// <summary>RuntimeCache:Enabled.</summary>
    bool IsEnabled { get; }

    /// <summary>The state of every cached field of a table for these cache keys (for the "please wait" message and the warmer).</summary>
    Task<IReadOnlyDictionary<(long CacheKey, int Fid), RuntimeCacheStatus>> StatesAsync(long tableId, IReadOnlyCollection<long> cacheKeys,
        CancellationToken ct = default);

    /// <summary>Claims the build of one field (no other live builder has it), marks it Building and removes its old values.</summary>
    Task<bool> TryStartAsync(long cacheKey, long tableId, int fid, long fieldId, CancellationToken ct = default);

    /// <summary>Writes one batch of values and the running count. A value with nothing in it is not stored (see
    /// <see cref="RuntimeCacheValues.HasValue"/>), but it still counts in <paramref name="done"/>: that is the number of records worked out.</summary>
    Task WriteAsync(long cacheKey, long tableId, int fid, IReadOnlyList<RuntimeCacheValue> values, int done, CancellationToken ct = default);

    /// <summary>Marks the build Ready, or Failed with <paramref name="error"/>.</summary>
    Task FinishAsync(long cacheKey, long tableId, int fid, bool ok, string? error, CancellationToken ct = default);

    // ── Shared build: the id ranges of a build live in the database, so every API instance can take part (tenant migration 107) ──────────

    /// <summary>True when ranges are kept in the database (RuntimeCache:ShareRanges). False: the build is worked out by one process.</summary>
    bool SharesRanges { get; }

    /// <summary>Replaces the ranges of a field's build with these (records with Id &gt; After and Id &lt;= UpTo), all pending, to be worked out as
    /// <paramref name="userId"/>. False when the table of ranges does not exist yet (migration 107 not applied).</summary>
    Task<bool> PlanRangesAsync(long cacheKey, long tableId, int fid, long userId, IReadOnlyList<(long After, long UpTo)> ranges, CancellationToken ct = default);

    /// <summary>Takes the next range that is pending, or whose lease ran out (fewer than <paramref name="maxAttempts"/> tries so far), of a field
    /// that is Building: of the field in <paramref name="only"/>, or of any when it is null. Null when there is none.</summary>
    Task<RuntimeBuildRange?> ClaimRangeAsync(string owner, TimeSpan lease, int maxAttempts, (long CacheKey, long TableId, int Fid)? only, CancellationToken ct = default);

    /// <summary>Removes the cached values of a range before it is worked out (an earlier try may have written some of them).</summary>
    Task ClearRangeAsync(RuntimeBuildRange range, CancellationToken ct = default);

    /// <summary>The range is done with <paramref name="records"/> values. Returns where the whole build stands.</summary>
    Task<RuntimeBuildProgress> CompleteRangeAsync(RuntimeBuildRange range, string owner, int records, int maxAttempts, CancellationToken ct = default);

    /// <summary>The range failed: back to pending for another try, or Failed once it is out of attempts. Returns where the build stands.</summary>
    Task<RuntimeBuildProgress> FailRangeAsync(RuntimeBuildRange range, string owner, string error, int maxAttempts, CancellationToken ct = default);

    /// <summary>Where the build of one field stands.</summary>
    Task<RuntimeBuildProgress> RangeProgressAsync(long cacheKey, long tableId, int fid, int maxAttempts, CancellationToken ct = default);

    // ── Jobs handed from the API to the ComputeWorker (tenant migration 108) ──────────────────────────────────────────────────────────

    /// <summary>Writes the job for the current tenant unless it is already queued or running. False when the table does not exist (migration 108).</summary>
    Task<bool> EnqueueJobAsync(RuntimeCacheJob job, CancellationToken ct = default);

    /// <summary>Takes the oldest queued job (or one whose lease ran out) of the current tenant: a priority job (one report's fields) or an app-wide
    /// one. Null when there is none.</summary>
    Task<RuntimeCacheJob?> ClaimJobAsync(string owner, TimeSpan lease, bool priority, CancellationToken ct = default);

    /// <summary>Extends the lease of a job the owner is running.</summary>
    Task RenewJobAsync(RuntimeCacheJob job, string owner, TimeSpan lease, CancellationToken ct = default);

    /// <summary>The job is over (done or failed): removes it.</summary>
    Task CompleteJobAsync(RuntimeCacheJob job, CancellationToken ct = default);

    /// <summary>Whether the job is still waiting, running, or gone.</summary>
    Task<RuntimeJobState> JobStateAsync(RuntimeCacheJob job, CancellationToken ct = default);

    // ── P6: keeping the cache in step with data changes (decision D1) ─────────────────────────────────────────

    /// <summary>Records record changes in the data write's own transaction (no-op while the cache is off or before migration 106).</summary>
    Task AddChangesAsync(IReadOnlyCollection<ComputeChange> changes, System.Data.IDbTransaction? transaction, CancellationToken ct = default);

    /// <summary>The tables a cached field's value reads (0 = any table): a waiting change on one keeps reports off the cache for it.</summary>
    Task SetReadsAsync(long cacheKey, long tableId, int fid, IReadOnlyCollection<long> readTableIds, CancellationToken ct = default);

    /// <summary>Up to <paramref name="max"/> waiting changes, oldest first, with each record's Id resolved (null = the whole table).</summary>
    Task<IReadOnlyList<RuntimeCacheChange>> PendingChangesAsync(int max, CancellationToken ct = default);

    Task DeleteChangesAsync(IReadOnlyCollection<long> changeIds, CancellationToken ct = default);

    /// <summary>The Ready / Building cached fields whose value reads one of these tables (or any table).</summary>
    Task<IReadOnlyList<RuntimeCachedField>> FieldsReadingAsync(IReadOnlyCollection<long> tableIds, CancellationToken ct = default);

    /// <summary>Replaces the cached values of these records. A record missing from <paramref name="values"/> but in
    /// <paramref name="recordIds"/> was deleted, and a record whose new value is empty has nothing to store: either way its old row is removed.</summary>
    Task ReplaceAsync(long cacheKey, long tableId, int fid, IReadOnlyCollection<long> recordIds, IReadOnlyList<RuntimeCacheValue> values,
        CancellationToken ct = default);

    /// <summary>Marks a field for a full rebuild (Queued): reports stop reading it until it is Ready again.</summary>
    Task MarkStaleAsync(long cacheKey, long tableId, int fid, CancellationToken ct = default);

    /// <summary>Record Ids of <paramref name="tableId"/> whose <paramref name="column"/> (a reference column, f_{fid}) holds one of
    /// <paramref name="values"/> — deleted rows included (their old value still matters).</summary>
    Task<IReadOnlyList<long>> IdsWhereAsync(long tableId, int column, IReadOnlyCollection<long> values, CancellationToken ct = default);

    /// <summary>The value of a reference column (f_{fid}) of these records — deleted rows included.</summary>
    Task<IReadOnlyList<long>> ColumnValuesAsync(long tableId, int column, IReadOnlyCollection<long> recordIds, CancellationToken ct = default);

    // ── P8: logout ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The users that have their own cached values (CacheKey &gt; 0).</summary>
    Task<IReadOnlyList<long>> UserKeysAsync(CancellationToken ct = default);

    /// <summary>Removes everything cached for one user (values, states, read tables). The shared cache (CacheKey 0) is kept.</summary>
    Task DeleteUserAsync(long userId, CancellationToken ct = default);

    // ── Phase 2: automatic cleanup ────────────────────────────────────────────────────────────────────────

    /// <summary>One sweep of the tenant's cache by the cleanup rules (orphans, stale, unused, idle users, budget). With
    /// <see cref="RuntimeCacheSweepSettings.DryRun"/> nothing is changed. A field that starts building meanwhile is left alone.</summary>
    Task<RuntimeCacheSweepResult> SweepAsync(RuntimeCacheSweepSettings settings, CancellationToken ct = default);
}

/// <summary>A waiting record change. <see cref="RecordId"/> null = the whole table changed.</summary>
public sealed record RuntimeCacheChange(long Id, long TableId, long? RecordId, IReadOnlyDictionary<int, long?>? OldRefs);

/// <summary>A cached field the refresher looks after.</summary>
public sealed record RuntimeCachedField(long CacheKey, long TableId, int Fid, long FieldId, RuntimeCacheStatus Status);

/// <summary>Where a job handed to the ComputeWorker stands: None = not in the table (done, or never written).</summary>
public enum RuntimeJobStatus { None = 0, Queued = 1, Running = 2 }

/// <summary>The state of one job and when it was requested.</summary>
public sealed record RuntimeJobState(RuntimeJobStatus Status, DateTime? RequestedOnUtc);

/// <summary>One slice of a field's build that an API instance has claimed: the records with Id &gt; <paramref name="After"/> and Id &lt;=
/// <paramref name="UpTo"/>, worked out as <paramref name="UserId"/> (the user whose job started the build).</summary>
public sealed record RuntimeBuildRange(long CacheKey, long TableId, int Fid, long UserId, long After, long UpTo, int Attempts);

/// <summary>How many ranges of one build are pending, being worked on, done and failed, how many records are cached so far, and the state
/// of the field itself (null = no row).</summary>
public sealed record RuntimeBuildProgress(int Pending, int Claimed, int Done, int Failed, long Records, string? Error, RuntimeCacheStatus? Status)
{
    /// <summary>Every range is done (and there was at least one).</summary>
    public bool AllDone => Pending == 0 && Claimed == 0 && Failed == 0 && Done > 0;
}

/// <summary>How a cached value is written and read: the column of its value type, and the SQL stand-in a report filters through.</summary>
public static class RuntimeCacheValues
{
    public const string TextColumn = "ValueText", NumColumn = "ValueNum", DateColumn = "ValueDate";
    private const int TextLength = 450;

    /// <summary>The value type the field shows (what conditions compare), or null when it has none the cache can hold.</summary>
    public static string? ValueType(AppField field) => MaterializedReadFields.ValueTypeOf(field);

    public static string? Column(string? valueType) => valueType switch
    {
        null => null,
        // "Reference": a Lookup of a Reference (or of a Lookup of one) shows the parent's Record ID#, a whole number — kept in ValueNum.
        "Number" or "Currency" or "Percent" or "Rating" or "Duration" or "Boolean" or "Reference" => NumColumn,
        "Date" or "DateTime" => DateColumn,
        "Text" or "TextMultiLine" or "Email" or "Phone" or "Url" or "SingleSelect" or "MultiSelect" or "Time" => TextColumn,
        _ => null
    };

    /// <summary>True when the value holds something. A record whose value is empty is not stored at all: a report reads the cache through a
    /// scalar subquery on the record's Id (<see cref="StandIn"/>), so a missing row reads as NULL, exactly what a row of three NULLs read as.</summary>
    public static bool HasValue(RuntimeCacheValue value) => value.Text is not null || value.Num is not null || value.Date is not null;

    /// <summary>The stored form of a value worked out by the projectors.</summary>
    public static RuntimeCacheValue ToValue(long recordId, object? value, string column)
    {
        if (value is null) return new RuntimeCacheValue(recordId, null, null, null);
        switch (column)
        {
            case NumColumn:
                decimal? num = value switch
                {
                    bool b => b ? 1m : 0m,
                    TimeSpan t => (decimal)t.TotalSeconds,
                    IConvertible c when decimal.TryParse(Convert.ToString(c, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) => d,
                    _ => null
                };
                return new RuntimeCacheValue(recordId, null, num, null);
            case DateColumn:
                DateTime? date = value switch
                {
                    DateTime dt => dt,
                    DateTimeOffset dto => dto.UtcDateTime,
                    DateOnly d => d.ToDateTime(TimeOnly.MinValue),
                    string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var p) => p,
                    _ => null
                };
                return new RuntimeCacheValue(recordId, null, null, date);
            default:
                var text = value is IEnumerable<string> list ? string.Join(";", list) : Convert.ToString(value, CultureInfo.InvariantCulture);
                if (string.IsNullOrEmpty(text)) text = null;
                else if (text.Length > TextLength) text = text[..TextLength];
                return new RuntimeCacheValue(recordId, text, null, null);
        }
    }

    /// <summary>The copy of <paramref name="field"/> handed to SQL: its value type, read from the cache through a scalar subquery on the
    /// row's Id (every part is an integer the code controls). Null when the field has no cacheable value type.</summary>
    public static AppField? StandIn(AppField field, long cacheKey)
    {
        if (field.Fid is not int fid || ValueType(field) is not { } valueType || Column(valueType) is not { } column) return null;
        var s = field.Clone();
        s.TypeCode = valueType;
        s.IsSystem = true;   // the repository reads a system field from PhysicalColumnName and never SELECTs it as f_{fid}
        s.PhysicalColumnName = string.Create(CultureInfo.InvariantCulture,
            $"(SELECT rfv.{column} FROM rt.RuntimeFieldValue rfv WHERE rfv.CacheKey = {cacheKey} AND rfv.TableId = {field.AppTableId} AND rfv.Fid = {fid} AND rfv.RecordId = Id)");
        s.IsEncrypted = false;
        s.Settings = null;
        return s;
    }

    /// <summary>A Summary / Chart report's SQL fields, Rows levels and series with every Ready cached runtime field as its stand-in (P5b;
    /// the repository reads them through a derived table, since SQL Server cannot group by a subquery).</summary>
    public static SummarySqlFields ForSummary(SummarySqlFields sql, IReadOnlyDictionary<int, long> ready)
    {
        AppField Swap(AppField f) => f.Fid is int fid && ready.TryGetValue(fid, out var key) && StandIn(f, key) is { } s ? s : f;
        return new SummarySqlFields(
            Substitute(sql.Fields, ready),
            sql.RowGroups.Select(g => (Swap(g.Field), g.Mode)).ToList(),
            sql.Series is null ? null : Swap(sql.Series));
    }

    private const string StandInPrefix = "(SELECT rfv.";

    /// <summary>True for a stand-in made by <see cref="StandIn"/>: a subquery, so SQL may filter and count on it but not SUM / AVG it.</summary>
    public static bool IsStandIn(AppField field) => field.IsSystem && field.PhysicalColumnName?.StartsWith(StandInPrefix, StringComparison.Ordinal) == true;

    /// <summary>The fields with every Ready cached one replaced by its stand-in (<paramref name="ready"/>: Fid → CacheKey).</summary>
    public static IReadOnlyList<AppField> Substitute(IReadOnlyList<AppField> fields, IReadOnlyDictionary<int, long> ready)
    {
        if (ready.Count == 0 || !fields.Any(f => f.Fid is int fid && ready.ContainsKey(fid))) return fields;
        return fields.Select(f => f.Fid is int fid && ready.TryGetValue(fid, out var key) && StandIn(f, key) is { } s ? s : f).ToList();
    }
}

/// <summary>A request to warm one app's runtime field cache for one user (app open, P7). With <paramref name="ReportId"/> it is a priority job
/// for just the fields that report filters or groups on: a report that finds them missing asks for it, and it runs beside the app-wide jobs
/// instead of behind them.</summary>
public sealed record RuntimeCacheJob(long TenantId, long UserId, long AppId, long? ReportId = null);

/// <summary>The in-process queue the background builder reads (one entry per tenant / user / app at a time).</summary>
public interface IRuntimeCacheQueue
{
    /// <summary>Queues the job unless the same one is already waiting. False when it was not queued.</summary>
    bool Enqueue(RuntimeCacheJob job);

    /// <summary>A tenant has new record changes: the refresher looks at its outbox soon (P6).</summary>
    void NotifyChanged(long tenantId);

    /// <summary>When this job was last queued on this instance (null = never).</summary>
    DateTime? LastQueuedUtc(RuntimeCacheJob job);

    /// <summary>True while this instance is working on the job (it left the queue and has not finished). A report keeps waiting for a job that
    /// is running, however long it takes; one that is only queued is waited for a short while (<see cref="RuntimeReportReadiness.WaitForQueuedJob"/>).</summary>
    bool IsRunning(RuntimeCacheJob job);

    /// <summary>A user logged out of a tenant: their own cached values are removed soon, unless another session of theirs is live (P8).</summary>
    void UserLoggedOut(long tenantId, long userId);
}

