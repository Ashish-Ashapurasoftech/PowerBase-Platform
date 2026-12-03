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
public class ReportResultCacheTableScopeTests
{
    private static readonly Guid Report = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private const string Shape = "list|all";

    private sealed class Tenant : ITenantConnectionFactory
    {
        // The table-scope path under test never opens a connection (the version probe is faked).
        public Task<SqlConnection> CreateAsync(CancellationToken ct = default) => throw new InvalidOperationException("no database in this test");
    }

    private readonly MemoryDistributedCache _redis = new(Options.Create(new MemoryDistributedCacheOptions()));
    private readonly Dictionary<string, string> _lastWrite = new() { ["data.t_1"] = "2026-12-03 10:00:00.000", ["data.t_2"] = "2026-12-03 10:00:00.000", ["data.t_3"] = "2026-12-03 10:00:00.000" };
    private long _ageMs = 60_000;

    public ReportResultCacheTableScopeTests()
    {
        ReportResultCache.ResetForTests();
        SqlReadTracker.Start();
    }

    private ReportResultCache Cache(int quarantineMs = 1500, string scope = ResultCacheOptions.TableScope, long tenant = 45, long user = 7, string stamp = "fields=1", string reportType = "Table")
    {
        var qc = Substitute.For<IQueryContext>();
        qc.TenantId.Returns(tenant);
        qc.UserId.Returns(user);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.VersionStampAsync(Arg.Any<long>()).Returns(stamp);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ReadReplica:Enabled"] = "false" }).Build();
        return new ReportResultCache(new Tenant(), qc, metadata, new ResultCacheOptions { Enabled = true, Scope = scope, WriteQuarantineMs = quarantineMs },
            config, NullLogger<ReportResultCache>.Instance, Reports(reportType), _redis)
        {
            TableVersionProbe = (tables, _) => Task.FromResult<TableVersions?>(ReportResultCache.Combine(tables,
                tables.Select(t => (t, _lastWrite.TryGetValue(t, out var w) ? w : null, (long?)_ageMs, (string?)"2026-12-01 00:00:00.000")))),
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
            (await Read("data.t_1")).Stamp.Should().NotBe(before.Stamp);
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
