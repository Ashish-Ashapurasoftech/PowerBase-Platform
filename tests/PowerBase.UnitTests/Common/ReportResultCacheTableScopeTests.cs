using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.API.Controllers;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Infrastructure.Diagnostics;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.RuntimeCache;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// ResultCache:Scope = Table. A stored answer depends on the tables its SQL read (learned on the first run of a question, then remembered)
/// and not on the rest of the tenant database: a write to an unrelated table of a busy tenant leaves it alone, a write to one of its tables
/// (or one it started to read) drops it, a write a moment ago keeps it from being stored, and a run that cannot be tied to tables is never kept.
/// </summary>
[Collection("ReportResultCache")]   // the learned lists, the not-cacheable list and the circuit are process-wide
public class ReportResultCacheTableScopeTests : IDisposable
{
    public void Dispose() => ReportResultCache.ResetForTests();   // a test that moved the clock must not leave it moved
    private static readonly Guid Report = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private const string Shape = "list|all";

    private sealed class Tenant : ITenantConnectionFactory
    {
        // The table-scope path under test never opens a connection (the version probe is faked).
        public Task<SqlConnection> CreateAsync(CancellationToken ct = default) => throw new InvalidOperationException("no database in this test");
    }

    /// <summary>A Redis stand-in that also remembers how long each entry was asked to live.</summary>
    private sealed class RecordingCache(IDistributedCache inner) : IDistributedCache
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, TimeSpan?> Lifetimes { get; } = new();
        public byte[]? Get(string key) => inner.Get(key);
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => inner.GetAsync(key, token);
        public void Refresh(string key) => inner.Refresh(key);
        public Task RefreshAsync(string key, CancellationToken token = default) => inner.RefreshAsync(key, token);
        public void Remove(string key) => inner.Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default) => inner.RemoveAsync(key, token);
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) { Lifetimes[key] = options.AbsoluteExpirationRelativeToNow; inner.Set(key, value, options); }
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            Lifetimes[key] = options.AbsoluteExpirationRelativeToNow;
            return inner.SetAsync(key, value, options, token);
        }
    }

    private readonly RecordingCache _redis = new(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
    private readonly Dictionary<string, string> _lastWrite = new() { ["data.t_1"] = "2026-12-03 10:00:00.000", ["data.t_2"] = "2026-12-03 10:00:00.000", ["data.t_3"] = "2026-12-03 10:00:00.000" };
    private long _ageMs = 60_000;

    /// <summary>The scoped metadata version rows (<c>fl@t1</c>, <c>ap@a2</c>...) the fake database holds: version and age. Read for the tables of
    /// a learned list and for their apps, as the production query does (an app's rows come with each table through <see cref="_appOfTable"/>).</summary>
    private readonly Dictionary<string, (long V, long AgeMs)> _scopedRows = new();
    private readonly Dictionary<long, long> _appOfTable = new() { [1] = 100, [2] = 100, [3] = 200 };

    private TableVersions WithScoped(IReadOnlyList<string> tables, TableVersions versions)
    {
        var ids = ReportResultCache.TableIdsOf(tables);
        var names = ids.SelectMany(MetadataCacheGroups.RowsOfTable)
            .Concat(ids.Where(_appOfTable.ContainsKey).Select(id => _appOfTable[id]).Distinct().SelectMany(MetadataCacheGroups.RowsOfApp));
        var (stamp, age) = ReportResultCache.CombineScoped(names.Where(_scopedRows.ContainsKey).Select(n => (n, _scopedRows[n].V, _scopedRows[n].AgeMs)));
        return versions with { ScopedStamp = stamp, ScopedNewestAgeMs = age };
    }

    public ReportResultCacheTableScopeTests()
    {
        ReportResultCache.ResetForTests();
        SqlReadTracker.Start();
    }

    private ReportResultCache Cache(int quarantineMs = 1500, string scope = ResultCacheOptions.TableScope, long tenant = 45, long user = 7, string stamp = "fields=1", string reportType = "Table",
        int ttlSeconds = 60, int stableTtlSeconds = 60, int scopedQuarantineMs = 30_000)
    {
        var qc = Substitute.For<IQueryContext>();
        qc.TenantId.Returns(tenant);
        qc.UserId.Returns(user);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.VersionStampAsync(Arg.Any<long>()).Returns(stamp);
        metadata.TableScopedStampAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>?>()).Returns(stamp);   // the table-scope path asks for this one
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ReadReplica:Enabled"] = "false" }).Build();
        return new ReportResultCache(new Tenant(), qc, metadata, new ResultCacheOptions { Enabled = true, Scope = scope, WriteQuarantineMs = quarantineMs, TtlSeconds = ttlSeconds, StableTtlSeconds = stableTtlSeconds, ScopedQuarantineMs = scopedQuarantineMs },
            config, NullLogger<ReportResultCache>.Instance, Reports(reportType), _redis)
        {
            TableVersionProbe = (tables, _) => Task.FromResult<TableVersions?>(WithScoped(tables, ReportResultCache.Combine(tables,
                tables.Select(t => (t, _lastWrite.TryGetValue(t, out var w) ? w : null, (long?)_ageMs, (string?)"2026-12-01 00:00:00.000"))))),
        };
    }

    private static IReportRepository Reports(string reportType)
    {
        var reports = Substitute.For<IReportRepository>();
        reports.GetVisibleReportAsync(Report, Arg.Any<CancellationToken>())
            .Returns(new PowerBase.Domain.Entities.Report { ReportType = reportType });
        return reports;
    }

    [Theory]
    [InlineData("Summary")]
    [InlineData("Chart")]
    public async Task Aggregate_reports_use_tenant_versions_when_table_scope_is_enabled(string reportType)
    {
        var cache = Cache(reportType: reportType);
        // The fake connection fails if the tenant SQL path is used. Table scope would return a dependency key here.
        Func<Task> lookup = () => cache.LookupAsync(Report, "q", Shape);
        await lookup.Should().ThrowAsync<InvalidOperationException>().WithMessage("no database in this test");
    }

    /// <summary>One run of the question that reads <paramref name="tables"/>, as the controller does it: lookup, run inside a read scope, store.</summary>
    private async Task<ReportResultLookup> RunAsync(ReportResultCache cache, string question, params string[] tables)
    {
        var lookup = await cache.LookupAsync(Report, question, Shape);
        if (lookup.Body is not null) return lookup;
        using var scope = ReportReadScope.Begin();
        foreach (var table in tables) ReportReadScope.Note(table);
        cache.Store(lookup, "{\"rows\":1}"u8.ToArray());
        if (lookup.Key is not null) await StoredAsync(lookup.Key);
        return lookup;
    }

    private async Task StoredAsync(string key)
    {
        for (var i = 0; i < 50 && await _redis.GetAsync(key) is null; i++) await Task.Delay(10);
    }

    // ---- what a run reads ----------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("SELECT f_1 FROM data.t_12 WHERE Id = @id", "data.t_12")]
    [InlineData("SELECT * FROM [data].[t_5] a JOIN [data].[t_6] b ON a.Id = b.Id", "data.t_5,data.t_6")]
    [InlineData("SELECT v.Value FROM rt.RuntimeFieldValue v JOIN data.t_9 t ON t.Id = v.RecordId", "data.t_9")]   // rt = runtime cache bookkeeping: not a dependency
    [InlineData("SELECT 1 FROM rt.RuntimeFieldCacheState s JOIN rt.RuntimeCacheOutbox o ON o.TableId = s.TableId", "")]
    [InlineData("SELECT 1 FROM data.t_3 UNION ALL SELECT 1 FROM DATA.T_3", "data.t_3")]
    [InlineData("SELECT Name FROM meta.AppField WHERE TenantId = @t", "")]
    [InlineData("SELECT x.data.y, mydata.t_1 FROM core.User", "")]
    public void The_tables_a_statement_names_are_found(string sql, string expected) =>
        SqlReadTracker.TablesIn(sql).Should().Equal(expected.Length == 0 ? [] : expected.Split(','));

    [Fact]
    public async Task A_read_scope_collects_across_awaits_and_parallel_work_and_ends_with_its_using()
    {
        ReportReadScope.Note("data.t_1");   // no scope open: nothing happens
        ReportReadScope.Current.Should().BeNull();

        using (ReportReadScope.Begin())
        {
            ReportReadScope.Note("data.t_1");
            await Task.WhenAll(Task.Run(() => ReportReadScope.Note("data.t_2")), Task.Run(async () => { await Task.Yield(); ReportReadScope.Note("data.t_3"); }));
            await Task.Delay(1);
            ReportReadScope.Note("data.t_1");
            ReportReadScope.Current!.Tables.Should().Equal("data.t_1", "data.t_2", "data.t_3");
        }

        ReportReadScope.Current.Should().BeNull();
    }

    [Fact]
    public void The_source_tables_of_ready_runtime_fields_become_dependencies_and_any_table_makes_the_answer_uncacheable()
    {
        // Runtime cache on: a record write anywhere inserts an rt.RuntimeCacheOutbox row, so those tables must not be dependencies; the
        // tables the cached values were worked out from (data.t_<id>) are.
        using (ReportReadScope.Begin())
        {
            RuntimeFieldCacheStore.NoteReadTables([5L, 7L, 5L]);
            ReportReadScope.Current!.Tables.Should().Equal("data.t_5", "data.t_7");
            ReportReadScope.Current.Incomplete.Should().BeFalse();
        }

        using (ReportReadScope.Begin())
        {
            RuntimeFieldCacheStore.NoteReadTables([5L, 0L]);   // 0 = "reads any table"
            ReportReadScope.Current!.Incomplete.Should().BeTrue("the answer cannot be tied to tables");
        }

        RuntimeFieldCacheStore.NoteReadTables([5L, 0L]);   // no scope open (a request that is not a report run): nothing happens
    }

    [Fact]
    public async Task A_write_to_a_table_that_is_not_a_dependency_leaves_a_runtime_cache_report_alone()
    {
        var cache = Cache();
        // The report reads its own table, and (through ready runtime fields) the tables 2 and 3 - never the outbox of the cache.
        await RunAsync(cache, "q", "data.t_1");                       // learn
        var stored = await RunAsync(cache, "q", "data.t_1");          // stored
        stored.Key.Should().NotBeNull();

        _lastWrite["data.t_9"] = "2026-12-03 11:59:59.000";           // any other table of the tenant (here: what a record write touches besides)
        (await cache.LookupAsync(Report, "q", Shape)).Body.Should().NotBeNull("an unrelated table was written");

        _lastWrite["data.t_1"] = "2026-12-03 12:00:00.000";
        (await cache.LookupAsync(Report, "q", Shape)).Body.Should().BeNull("its own table was written");
    }

    // ---- why an answer was not kept (Server-Timing: result-cache) ------------------------------------------------------------------

    [Fact]
    public async Task A_run_that_cannot_be_tied_to_tables_says_why_in_the_requests_cache_outcomes()
    {
        var stats = CacheRequestStats.Begin();
        var cache = Cache();
        await RunAsync(cache, "why-1", "data.t_1");                                // table-learn, then table-learned (the list is per report and shape)
        var lookup = await cache.LookupAsync(Report, "why-2", Shape);              // the list is known now: a miss
        using (ReportReadScope.Begin())
        {
            ReportReadScope.Note("data.t_1");
            RuntimeFieldCacheStore.NoteReadTables([0L]);                           // a ready cached field that reads "any table"
            cache.Store(lookup, "{\"rows\":1}"u8.ToArray());
        }

        stats.ResultOutcomes.Should().Be("table-learn,table-learned,miss,skip-read-incomplete:runtime-field-reads-any-table");
    }

    [Fact]
    public async Task A_run_that_read_no_data_table_is_a_different_outcome_from_one_that_could_not_be_told()
    {
        var stats = CacheRequestStats.Begin();
        var cache = Cache();
        var lookup = await cache.LookupAsync(Report, "why-3", Shape);
        using (ReportReadScope.Begin()) cache.Store(lookup, "{\"rows\":1}"u8.ToArray());   // answered from the search index: no table read

        stats.ResultOutcomes.Should().Be("table-learn,skip-read-set");
    }

    [Fact]
    public void Only_the_first_reason_a_read_set_was_marked_incomplete_is_kept()
    {
        using (ReportReadScope.Begin())
        {
            ReportReadScope.Current!.IncompleteReason.Should().BeNull();
            ReportReadScope.Current.MarkIncomplete();
            ReportReadScope.Current.IncompleteReason.Should().BeNull("no reason was given");
            ReportReadScope.Current.MarkIncomplete("first");
            ReportReadScope.Current.MarkIncomplete("second");
            ReportReadScope.Current.IncompleteReason.Should().Be("first");
        }
    }

    [Fact]
    public void Read_ahead_outcomes_are_not_the_requests_and_the_header_carries_the_rest()
    {
        var stats = CacheRequestStats.Begin();
        CacheMetrics.ResultCache("prefetch-stored");
        stats.ResultOutcomes.Should().BeNull();

        CacheMetrics.ResultCache("hit");
        var timing = new ServerTiming();
        PowerBase.API.Middleware.ServerTimingMiddleware.AddCacheEntries(timing, stats);
        timing.ToHeaderValue().Should().Be("result-cache;dur=0.0;desc=\"hit\"");
    }

    [Fact]
    public void A_read_set_can_be_marked_incomplete_and_a_new_scope_starts_complete()
    {
        using (ReportReadScope.Begin())
        {
            ReportReadScope.Current!.Incomplete.Should().BeFalse();
            ReportReadScope.Current.MarkIncomplete();
            ReportReadScope.Current.Incomplete.Should().BeTrue();
            using (ReportReadScope.Begin()) ReportReadScope.Current!.Incomplete.Should().BeFalse("an inner scope is its own set");
            ReportReadScope.Current.Incomplete.Should().BeTrue("and the outer one is back after it");
        }
    }

    // ---- stamps and keys -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_stamp_moves_with_a_write_to_one_of_the_tables_and_with_nothing_else()
    {
        (string, string?, long?, string?) Row(string name, string? write, long? age = 5000) => (name, write, age, "S1");
        var tables = new[] { "data.t_2", "data.t_1" };

        var baseline = ReportResultCache.Combine(tables, [Row("data.t_1", "10:00"), Row("data.t_2", "10:01"), Row("data.t_3", "10:02")]);
        ReportResultCache.Combine(tables, [Row("data.t_2", "10:01"), Row("data.t_1", "10:00")]).Stamp.Should().Be(baseline.Stamp, "order and unrelated rows do not matter");
        ReportResultCache.Combine(tables, [Row("data.t_1", "10:00"), Row("data.t_2", "10:01"), Row("data.t_3", "11:59")]).Stamp.Should().Be(baseline.Stamp);
        ReportResultCache.Combine(tables, [Row("data.t_1", "10:00"), Row("data.t_2", "10:05")]).Stamp.Should().NotBe(baseline.Stamp);
        ReportResultCache.Combine(tables, [Row("data.t_1", "10:00")]).Stamp.Should().NotBe(baseline.Stamp, "a table the database no longer knows is a change");
        ReportResultCache.Combine(tables, [(("data.t_1"), (string?)"10:00", (long?)5000, (string?)"S2"), Row("data.t_2", "10:01")]).Stamp
            .Should().NotBe(baseline.Stamp, "a database restart empties the view: an old stamp must not come back");
    }

    [Fact]
    public void The_newest_write_age_is_the_youngest_table_and_none_means_quiet()
    {
        (string, string?, long?, string?) Row(string name, long? age) => (name, age is null ? null : "x", age, "S1");
        ReportResultCache.Combine(["data.t_1", "data.t_2"], [Row("data.t_1", 9000), Row("data.t_2", 400)]).NewestWriteAgeMs.Should().Be(400);
        ReportResultCache.Combine(["data.t_1"], [Row("data.t_1", null)]).NewestWriteAgeMs.Should().Be(long.MaxValue);
        ReportResultCache.Combine(["data.t_1"], []).NewestWriteAgeMs.Should().Be(long.MaxValue);
    }

    [Fact]
    public void Table_keys_keep_tenants_users_metadata_versions_and_questions_apart()
    {
        var baseKey = ReportResultCache.KeyForTables(45, 7, "fields=1", "data.t_1=a|start=1", Report, "q");
        baseKey.Should().StartWith("rr:t45:u7:").And.NotContain("data.t_1");
        ReportResultCache.KeyForTables(46, 7, "fields=1", "data.t_1=a|start=1", Report, "q").Should().NotBe(baseKey);
        ReportResultCache.KeyForTables(45, 8, "fields=1", "data.t_1=a|start=1", Report, "q").Should().NotBe(baseKey);
        ReportResultCache.KeyForTables(45, 7, "fields=2", "data.t_1=a|start=1", Report, "q").Should().NotBe(baseKey);
        ReportResultCache.KeyForTables(45, 7, "fields=1", "data.t_1=b|start=1", Report, "q").Should().NotBe(baseKey);
        ReportResultCache.KeyForTables(45, 7, "fields=1", "data.t_1=a|start=1", Report, "q2").Should().NotBe(baseKey);
        ReportResultCache.KeyForTables(45, 7, "fields=1", "data.t_1=a|start=1", Report, "q").Should().NotBe(ReportResultCache.KeyFor(45, 7, "fields=1", 1, Report, "q"));
    }

    [Fact]
    public void Every_page_of_a_list_shares_one_shape_and_another_list_does_not()
    {
        var page1 = new RunReportQuery(Report, 1, 10);
        var page4Paging = new RunReportQuery(Report, 4, 10, SkipCount: true, SkipTotals: true);
        ReportsController.ResultShape(page4Paging).Should().Be(ReportsController.ResultShape(page1));
        ReportsController.ResultQuestion(page4Paging).Should().NotBe(ReportsController.ResultQuestion(page1));
        ReportsController.ResultShape(new RunReportQuery(Report, 1, 25)).Should().NotBe(ReportsController.ResultShape(page1), "another page size is another list");
        ReportsController.ResultShape(new RunReportQuery(Report, 1, 10, QuickSearch: "abc")).Should().NotBe(ReportsController.ResultShape(page1));
    }

    // ---- the cache -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_first_run_learns_the_tables_and_the_second_is_stored_and_hit()
    {
        var cache = Cache();

        var first = await cache.LookupAsync(Report, "page 1", Shape);
        first.Key.Should().BeNull("nothing is known about the question yet");
        first.DependencyKey.Should().NotBeNull();
        first.Tables.Should().BeNull();

        var learned = await RunAsync(cache, "page 1", "data.t_1", "data.t_2");
        learned.Key.Should().BeNull();

        var second = await cache.LookupAsync(Report, "page 1", Shape);
        second.Key.Should().NotBeNull();
        second.Tables.Should().Equal("data.t_1", "data.t_2");
        second.Body.Should().BeNull();

        await RunAsync(cache, "page 1", "data.t_1", "data.t_2");   // stored
        (await cache.LookupAsync(Report, "page 1", Shape)).Body.Should().NotBeNull();
    }

    [Fact]
    public async Task Another_page_of_the_same_list_is_keyed_at_once_because_the_list_is_shared()
    {
        var cache = Cache();
        await RunAsync(cache, "page 1", "data.t_1");

        var page2 = await cache.LookupAsync(Report, "page 2", Shape);
        page2.Key.Should().NotBeNull("the tables were learned on page 1");
        page2.Body.Should().BeNull();
    }

    [Fact]
    public async Task A_write_to_a_table_the_answer_does_not_read_leaves_it_alone_and_a_write_to_one_it_reads_drops_it()
    {
        var cache = Cache();
        await RunAsync(cache, "q", "data.t_1");
        await RunAsync(cache, "q", "data.t_1");   // stored
        (await cache.LookupAsync(Report, "q", Shape)).Body.Should().NotBeNull();

        _lastWrite["data.t_2"] = "2026-12-03 10:00:07.000";   // a busy neighbour table
        _lastWrite["data.t_3"] = "2026-12-03 10:00:08.000";
        (await cache.LookupAsync(Report, "q", Shape)).Body.Should().NotBeNull("t_2 and t_3 are not what this answer reads");

        _lastWrite["data.t_1"] = "2026-12-03 10:00:09.000";   // its own table
        var after = await cache.LookupAsync(Report, "q", Shape);
        after.Key.Should().NotBeNull();
        after.Body.Should().BeNull();
    }

    [Fact]
    public async Task A_write_a_moment_ago_keeps_the_answer_from_being_stored_or_served()
    {
        var cache = Cache(quarantineMs: 1500);
        await RunAsync(cache, "q", "data.t_1");
        await RunAsync(cache, "q", "data.t_1");
        (await cache.LookupAsync(Report, "q", Shape)).Body.Should().NotBeNull();

        _ageMs = 200;   // the newest write to a table of the answer was 200 ms ago: it may not be committed
        var recent = await cache.LookupAsync(Report, "q", Shape);
        recent.Key.Should().BeNull();
        recent.Body.Should().BeNull();

        _ageMs = 1500;  // exactly the quarantine: quiet
        (await cache.LookupAsync(Report, "q", Shape)).Key.Should().NotBeNull();
    }

    // ---- metadata writes scoped to tables and apps (step 3) --------------------------------------------------------------------------

    [Fact]
    public async Task A_metadata_write_to_a_table_the_answer_does_not_read_leaves_it_alone_and_one_to_a_table_it_reads_drops_it()
    {
        var cache = Cache();
        await RunAsync(cache, "q", "data.t_1");
        await RunAsync(cache, "q", "data.t_1");   // stored
        (await cache.LookupAsync(Report, "q", Shape)).Body.Should().NotBeNull();

        _scopedRows["fl@t3"] = (1, 60_000);   // a field, a form rule or a relationship of ANOTHER table, settled
        _scopedRows["rl@t3"] = (4, 60_000);
        _scopedRows["ap@a200"] = (2, 60_000); // and another app's variable
        (await cache.LookupAsync(Report, "q", Shape)).Body.Should().NotBeNull("table 3 and its app are not what this answer reads");

        _scopedRows["fl@t1"] = (1, 60_000);   // a field of its own table
        var after = await cache.LookupAsync(Report, "q", Shape);
        after.Key.Should().NotBeNull();
        after.Body.Should().BeNull("a field of a table the answer reads changed");

        await RunAsync(cache, "q", "data.t_1");   // stored under the new version
        (await cache.LookupAsync(Report, "q", Shape)).Body.Should().NotBeNull();
    }

    [Theory]
    [InlineData("tb@t1")]
    [InlineData("rl@t2")]
    [InlineData("ac@t1")]
    [InlineData("ap@a100")]   // the app both tables belong to
    [InlineData("vr@a100")]
    public async Task Every_kind_of_scoped_row_of_a_read_table_or_its_app_changes_the_key(string row)
    {
        var cache = Cache();
        await RunAsync(cache, "q", "data.t_1", "data.t_2");
        await RunAsync(cache, "q", "data.t_1", "data.t_2");
        var before = await cache.LookupAsync(Report, "q", Shape);
        before.Body.Should().NotBeNull();

        _scopedRows[row] = (1, 60_000);

        var after = await cache.LookupAsync(Report, "q", Shape);
        after.Key.Should().NotBeNull().And.NotBe(before.Key);
        after.Body.Should().BeNull();
    }

    [Fact]
    public async Task A_scoped_write_a_moment_ago_keeps_the_answer_from_being_stored_or_served_until_it_settles()
    {
        var cache = Cache();
        await RunAsync(cache, "q", "data.t_1");
        await RunAsync(cache, "q", "data.t_1");
        (await cache.LookupAsync(Report, "q", Shape)).Body.Should().NotBeNull();

        _scopedRows["fl@t1"] = (1, 5_000);   // 5 s ago: the write may still be open
        var recent = await cache.LookupAsync(Report, "q", Shape);
        recent.Key.Should().BeNull();
        recent.Body.Should().BeNull();
        recent.DependencyKey.Should().NotBeNull("the learned list is kept, only this answer is withheld");
        recent.Tables.Should().Equal("data.t_1");

        _scopedRows["fl@t1"] = (1, 30_000);  // exactly the scoped quarantine: settled
        (await cache.LookupAsync(Report, "q", Shape)).Key.Should().NotBeNull();

        // another table's recent scoped write does not hold this answer back
        _scopedRows["fl@t1"] = (1, 60_000);
        _scopedRows["fl@t3"] = (1, 100);
        (await cache.LookupAsync(Report, "q", Shape)).Key.Should().NotBeNull();
    }

    [Fact]
    public async Task The_scoped_quarantine_follows_its_option()
    {
        await RunAsync(Cache(), "q", "data.t_1");
        _scopedRows["fl@t1"] = (1, 45_000);
        (await Cache(scopedQuarantineMs: 60_000).LookupAsync(Report, "q", Shape)).Key.Should().BeNull("45 s is inside a 60 s quarantine");
        (await Cache(scopedQuarantineMs: 30_000).LookupAsync(Report, "q", Shape)).Key.Should().NotBeNull();
        (await Cache(scopedQuarantineMs: 0).LookupAsync(Report, "q", Shape)).Key.Should().NotBeNull("0 switches the scoped quarantine off");
    }

    [Fact]
    public async Task A_data_answer_is_keyed_on_the_scoped_rows_of_the_tables_it_read_too()
    {
        var metadata = Substitute.For<IMetadataCache>();
        metadata.TableScopedStampAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>?>()).Returns("fields=1");
        var qc = Substitute.For<IQueryContext>();
        qc.TenantId.Returns(45L);
        qc.UserId.Returns(7L);
        var cache = new ReportResultCache(new Tenant(), qc, metadata,
            new ResultCacheOptions { Enabled = true, Scope = ResultCacheOptions.TableScope, WriteQuarantineMs = 1500, TtlSeconds = 60, StableTtlSeconds = 60 },
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ReadReplica:Enabled"] = "false" }).Build(),
            NullLogger<ReportResultCache>.Instance, Substitute.For<IReportRepository>(), _redis)
        {
            TableVersionProbe = (tables, _) => Task.FromResult<TableVersions?>(WithScoped(tables, ReportResultCache.Combine(tables,
                tables.Select(t => (t, (string?)"2026-12-03 10:00:00.000", (long?)60_000, (string?)"2026-12-01 00:00:00.000"))))),
        };
        var picker = (IDataAnswerCache)cache;
        var subject = Guid.NewGuid();

        var learn = await picker.LookupAsync("distinct", subject, "q", "s");
        using (ReportReadScope.Begin())
        {
            ReportReadScope.Note("data.t_1");
            cache.Store(learn, "{}"u8.ToArray());
        }
        var before = await picker.LookupAsync("distinct", subject, "q", "s");
        before.Key.Should().NotBeNull();

        _scopedRows["fl@t3"] = (1, 60_000);
        (await picker.LookupAsync("distinct", subject, "q", "s")).Key.Should().Be(before.Key, "another table's field is not what the values read");

        _scopedRows["fl@t1"] = (1, 60_000);
        (await picker.LookupAsync("distinct", subject, "q", "s")).Key.Should().NotBe(before.Key);

        _scopedRows["fl@t1"] = (2, 1_000);
        (await picker.LookupAsync("distinct", subject, "q", "s")).Key.Should().BeNull("a write a moment ago withholds the answer");
    }

    [Fact]
    public async Task A_run_that_reads_a_table_outside_the_learned_list_is_not_kept_and_widens_the_list()
    {
        var cache = Cache();
        await RunAsync(cache, "q", "data.t_1");
        (await cache.LookupAsync(Report, "q", Shape)).Tables.Should().Equal("data.t_1");

        var wider = await RunAsync(cache, "q", "data.t_1", "data.t_3");   // e.g. a formula started to read another table
        wider.Key.Should().NotBeNull();

        var after = await cache.LookupAsync(Report, "q", Shape);
        after.Tables.Should().Equal("data.t_1", "data.t_3");
        after.Body.Should().BeNull("the run was keyed on fewer tables than it read, so its answer was not kept");
    }

    [Fact]
    public async Task A_run_that_cannot_be_tied_to_tables_is_never_learned_or_kept()
    {
        var cache = Cache();

        // nothing observed (for instance served from the search index without SQL on a data table)
        var empty = await cache.LookupAsync(Report, "q", Shape);
        using (ReportReadScope.Begin()) cache.Store(empty, "{}"u8.ToArray());
        (await cache.LookupAsync(Report, "q", Shape)).Key.Should().BeNull();

        // a statement the listener could not read
        var broken = await cache.LookupAsync(Report, "q", Shape);
        using (ReportReadScope.Begin())
        {
            ReportReadScope.Note("data.t_1");
            ReportReadScope.Current!.MarkIncomplete();
            cache.Store(broken, "{}"u8.ToArray());
        }
        (await cache.LookupAsync(Report, "q", Shape)).Key.Should().BeNull();

        // no scope at all
        cache.Store(broken, "{}"u8.ToArray());
        (await cache.LookupAsync(Report, "q", Shape)).Key.Should().BeNull();
    }

    [Fact]
    public async Task A_table_list_is_per_user_per_metadata_version_and_per_shape()
    {
        await RunAsync(Cache(user: 7), "q", "data.t_1");
        (await Cache(user: 7).LookupAsync(Report, "q", Shape)).Key.Should().NotBeNull();
        (await Cache(user: 8).LookupAsync(Report, "q", Shape)).Key.Should().BeNull("another user has to learn their own list (record rules differ)");
        (await Cache(user: 7, stamp: "fields=2").LookupAsync(Report, "q", Shape)).Key.Should().BeNull("a field change forgets the list");
        (await Cache(user: 7).LookupAsync(Report, "q", Shape + "|filtered")).Key.Should().BeNull();
    }

    [Fact]
    public async Task The_list_is_shared_through_Redis_with_another_instance()
    {
        await RunAsync(Cache(), "q", "data.t_1");
        for (var i = 0; i < 100 && _redis.Get(ReportResultCache.DependencyKeyFor(45, 7, "fields=1", Report, Shape)) is null; i++) await Task.Delay(10);

        ReportResultCache.ResetForTests();   // another process: no local copy of the list
        (await Cache().LookupAsync(Report, "q", Shape)).Tables.Should().Equal("data.t_1");
    }

    [Fact]
    public async Task Without_a_shape_a_tenant_scope_or_the_listener_nothing_changes()
    {
        // No shape: the caller does not ask for table scope, so the tenant-wide path is taken (it needs the database, which this test has none of).
        var act = async () => await Cache().LookupAsync(Report, "q");
        await act.Should().ThrowAsync<InvalidOperationException>();

        // Tenant scope: the same.
        var tenantScope = async () => await Cache(scope: ResultCacheOptions.TenantScope).LookupAsync(Report, "q", Shape);
        await tenantScope.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_report_known_not_to_be_cacheable_is_still_skipped_with_table_scope()
    {
        var cache = Cache();
        cache.MarkNotCacheable(Report);
        (await cache.LookupAsync(Report, "q", Shape)).Should().Be(ReportResultLookup.None);
    }

    // ---- how long a stored answer lives -------------------------------------------------------------------------------------------

    private static void ClockAt(int hour, int minute, int second) =>
        ReportResultCache.Clock = () => new DateTime(2026, 12, 4, hour, minute, second, DateTimeKind.Utc);

    /// <summary>Learns the tables of a question with a first run, then runs it again as the controller does and stores that answer;
    /// <paramref name="inRun"/> is what the run does inside its read scope. Returns the key the answer was stored under.</summary>
    private async Task<string> StoredKeyAsync(ReportResultCache cache, Action? inRun = null)
    {
        await RunAsync(cache, "q", "data.t_1");
        var lookup = await cache.LookupAsync(Report, "q", Shape);
        using (ReportReadScope.Begin())
        {
            ReportReadScope.Note("data.t_1");
            inRun?.Invoke();
            cache.Store(lookup, "{\"rows\":1}"u8.ToArray());
        }
        lookup.Key.Should().NotBeNull();
        await StoredAsync(lookup.Key!);
        return lookup.Key!;
    }

    [Fact]
    public async Task An_answer_with_nothing_time_based_is_kept_for_the_stable_time()
    {
        ClockAt(10, 0, 0);
        var key = await StoredKeyAsync(Cache(ttlSeconds: 60, stableTtlSeconds: 300));
        _redis.Lifetimes[key].Should().Be(TimeSpan.FromSeconds(300));
    }

    [Fact]
    public async Task An_answer_that_read_the_clock_keeps_the_short_time()
    {
        ClockAt(10, 0, 0);
        var key = await StoredKeyAsync(Cache(ttlSeconds: 60, stableTtlSeconds: 300), inRun: ReportReadScope.MarkShortLived);
        _redis.Lifetimes[key].Should().Be(TimeSpan.FromSeconds(60));
    }

    [Theory]
    [InlineData(10, 0, 0, 300)]    // plenty of the day left
    [InlineData(23, 55, 0, 300)]   // exactly the stable time left
    [InlineData(23, 58, 0, 120)]   // the stable time would cross midnight: cut at midnight
    [InlineData(23, 59, 59, 1)]
    public async Task The_stable_time_never_goes_past_the_next_utc_midnight(int hour, int minute, int second, int expectedSeconds)
    {
        ClockAt(hour, minute, second);
        var key = await StoredKeyAsync(Cache(ttlSeconds: 60, stableTtlSeconds: 300));
        _redis.Lifetimes[key].Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public async Task The_short_time_is_not_cut_at_midnight()
    {
        ClockAt(23, 59, 50);
        var key = await StoredKeyAsync(Cache(ttlSeconds: 60, stableTtlSeconds: 300), inRun: ReportReadScope.MarkShortLived);
        _redis.Lifetimes[key].Should().Be(TimeSpan.FromSeconds(60));   // as before: the short time is what it always was
    }

    // The app settings decide both times: no ceiling in code (1800 = 30 min, 3600 = 1 hour, 86400 = a day), only a floor of 1 s.
    [Theory]
    [InlineData(1800, 1800)]
    [InlineData(3600, 3600)]
    [InlineData(86_400, 86_400)]
    [InlineData(10, 10)]    // shorter than the short time: used as set, the two settings are not tied together
    [InlineData(0, 1)]      // floor
    [InlineData(-5, 1)]
    public async Task The_stable_time_is_what_the_app_setting_says(int configured, int expectedSeconds)
    {
        ClockAt(0, 0, 0);   // right after midnight, so the midnight cut cannot be what is measured
        var key = await StoredKeyAsync(Cache(ttlSeconds: 60, stableTtlSeconds: configured));
        _redis.Lifetimes[key].Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Theory]
    [InlineData(300, 300)]   // above the old 60 s ceiling
    [InlineData(1800, 1800)]
    [InlineData(10, 10)]
    [InlineData(0, 1)]
    public async Task The_short_time_is_what_the_app_setting_says(int configured, int expectedSeconds)
    {
        ClockAt(10, 0, 0);
        var key = await StoredKeyAsync(Cache(ttlSeconds: configured, stableTtlSeconds: 3600), inRun: ReportReadScope.MarkShortLived);
        _redis.Lifetimes[key].Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public async Task A_long_stable_time_is_still_cut_at_the_next_utc_midnight()
    {
        ClockAt(23, 30, 0);   // 30 minutes of the day left, the setting says 1 hour
        var key = await StoredKeyAsync(Cache(ttlSeconds: 60, stableTtlSeconds: 3600));
        _redis.Lifetimes[key].Should().Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task Tenant_scope_keeps_the_short_time_whatever_the_stable_time_says()
    {
        ClockAt(10, 0, 0);
        var cache = Cache(scope: ResultCacheOptions.TenantScope, ttlSeconds: 90, stableTtlSeconds: 3600);
        cache.Store(new ReportResultLookup("rr:t45:u7:d1:r1:hash", null, null, null), "{\"rows\":1}"u8.ToArray());
        await StoredAsync("rr:t45:u7:d1:r1:hash");
        _redis.Lifetimes["rr:t45:u7:d1:r1:hash"].Should().Be(TimeSpan.FromSeconds(90));
    }

    // ---- against a real SQL Server (POWERBASE_TEST_SQL_CONNECTION) --------------------------------------------------------------------

    [Fact]
    public async Task On_a_real_database_only_a_write_to_a_table_of_the_answer_changes_its_version()
    {
        var server = Environment.GetEnvironmentVariable("POWERBASE_TEST_SQL_CONNECTION");
        if (string.IsNullOrWhiteSpace(server)) return;

        var dbName = "PbTableScopeTest_" + Guid.NewGuid().ToString("N")[..8];
        await using (var master = new SqlConnection(server)) await master.ExecuteAsync($"CREATE DATABASE [{dbName}]");
        var cs = new SqlConnectionStringBuilder(server) { InitialCatalog = dbName }.ConnectionString;
        try
        {
            await using var db = new SqlConnection(cs);
            await db.OpenAsync();
            await db.ExecuteAsync("EXEC('CREATE SCHEMA data'); EXEC('CREATE TABLE data.t_1 (Id INT IDENTITY PRIMARY KEY, Amount INT)'); EXEC('CREATE TABLE data.t_2 (Id INT IDENTITY PRIMARY KEY, Amount INT)');");
            // What the scoped version read needs: the shared versions and the tables' apps (tables 1 and 2 are in app 100, table 9 is in app 200).
            await db.ExecuteAsync("""
                EXEC('CREATE SCHEMA meta');
                EXEC('CREATE TABLE meta.CacheVersion (Grp NVARCHAR(32) NOT NULL PRIMARY KEY, V BIGINT NOT NULL DEFAULT 0, ChangedOn DATETIME2(3) NOT NULL DEFAULT SYSUTCDATETIME())');
                EXEC('CREATE TABLE meta.AppTable (Id BIGINT NOT NULL PRIMARY KEY, AppId BIGINT NOT NULL)');
                INSERT meta.AppTable (Id, AppId) VALUES (1, 100), (2, 100), (9, 200);
                """);

            // The SqlClient listener names the tables of a real command, inside a scope only.
            await db.ExecuteScalarAsync("SELECT COUNT(*) FROM data.t_2");
            using (ReportReadScope.Begin())
            {
                await db.ExecuteScalarAsync("SELECT COUNT(*) FROM data.t_1");
                ReportReadScope.Current!.Tables.Should().Equal("data.t_1");
                ReportReadScope.Current.Incomplete.Should().BeFalse();
            }

            async Task<(string Stamp, long Age)> Read(params string[] tables)
            {
                var qc = Substitute.For<IQueryContext>();
                qc.TenantId.Returns(45);
                qc.UserId.Returns(7);
                var metadata = Substitute.For<IMetadataCache>();
                metadata.VersionStampAsync(Arg.Any<long>()).Returns("fields=1");
                metadata.TableScopedStampAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>?>()).Returns("fields=1");
                var cache = new ReportResultCache(new RealTenant(cs), qc, metadata, new ResultCacheOptions { Enabled = true, Scope = ResultCacheOptions.TableScope },
                    new ConfigurationBuilder().Build(), NullLogger<ReportResultCache>.Instance, Reports("Table"), _redis);
                var lookup = await cache.LookupAsync(Report, "q", Shape);
                lookup.DependencyKey.Should().NotBeNull();
                using (ReportReadScope.Begin())
                {
                    foreach (var t in tables) ReportReadScope.Note(t);
                    cache.Store(lookup, "{}"u8.ToArray());
                }
                // Now keyed: the stamp is what the database says about the learned tables.
                var keyed = await cache.LookupAsync(Report, "q", Shape);
                return (keyed.Key ?? "none", 0);
            }

            ReportResultCache.ResetForTests();
            await db.ExecuteAsync("INSERT data.t_1 (Amount) VALUES (1)");
            await Task.Delay(1700);   // past the write quarantine
            var before = await Read("data.t_1");
            before.Stamp.Should().StartWith("rr:t45:u7:s");

            await db.ExecuteAsync("INSERT data.t_2 (Amount) VALUES (1)");   // another table
            await Task.Delay(1700);
            ReportResultCache.ResetForTests();
            (await Read("data.t_1")).Stamp.Should().Be(before.Stamp, "a write to t_2 is not a change of t_1");

            await db.ExecuteAsync("UPDATE data.t_1 SET Amount = 2");   // its own table
            await Task.Delay(1700);
            ReportResultCache.ResetForTests();
            var afterOwnWrite = await Read("data.t_1");
            afterOwnWrite.Stamp.Should().NotBe(before.Stamp);

            // Scoped metadata versions (settled 40 s ago): another table and another app leave the key alone; its own table and its own app move it.
            Task Settled(string grp) => db.ExecuteAsync("INSERT meta.CacheVersion (Grp, V, ChangedOn) VALUES (@grp, 1, DATEADD(SECOND, -40, SYSUTCDATETIME()))", new { grp });
            await Settled("fl@t9");
            await Settled("rl@t9");
            await Settled("ap@a200");
            await Settled("vr@a200");
            ReportResultCache.ResetForTests();
            (await Read("data.t_1")).Stamp.Should().Be(afterOwnWrite.Stamp, "table 9 and app 200 are not what this answer reads");

            await Settled("vr@a100");   // a variable of the app of table 1
            ReportResultCache.ResetForTests();
            var afterAppVariable = await Read("data.t_1");
            afterAppVariable.Stamp.Should().NotBe(afterOwnWrite.Stamp);

            await Settled("tb@t1");   // the table's own metadata
            ReportResultCache.ResetForTests();
            var afterTable = await Read("data.t_1");
            afterTable.Stamp.Should().NotBe(afterAppVariable.Stamp);

            // A scoped write a moment ago withholds the answer (it may still be open).
            await db.ExecuteAsync("INSERT meta.CacheVersion (Grp, V) VALUES (N'fl@t1', 1)");
            ReportResultCache.ResetForTests();
            (await Read("data.t_1")).Stamp.Should().Be("none");
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(server);
            await master.ExecuteAsync($"ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{dbName}]");
        }
    }

    private sealed class RealTenant(string cs) : ITenantConnectionFactory
    {
        public Task<SqlConnection> CreateAsync(CancellationToken ct = default) => Task.FromResult(new SqlConnection(cs));
    }
}
