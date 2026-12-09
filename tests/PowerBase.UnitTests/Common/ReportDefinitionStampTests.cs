using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Diagnostics;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// A report write (create, edit, delete, who may see it) drops the cached copies of reports on every instance but does not move the version
/// stamp that every cached report answer of the tenant is keyed on; the answers of the edited report itself are keyed on its own row
/// (CreatedOn / ModifiedOn) and a report the user may no longer see is not answered from the cache. Every other access write still moves
/// the stamp.
/// </summary>
public class ReportDefinitionStampTests
{
    private const long Tenant = 45;

    /// <summary>meta.CacheVersion, shared by every instance.</summary>
    private sealed class SharedVersions : ICacheVersionStore
    {
        public readonly ConcurrentDictionary<(long, string), long> Rows = new();

        public Task<IReadOnlyDictionary<string, long>?> ReadAsync(long tenantId, CancellationToken ct = default)
        {
            IReadOnlyDictionary<string, long> rows = Rows.Where(r => r.Key.Item1 == tenantId).ToDictionary(r => r.Key.Item2, r => r.Value);
            return Task.FromResult<IReadOnlyDictionary<string, long>?>(rows);
        }

        public bool Bump(long tenantId, string group)
        {
            Rows.AddOrUpdate((tenantId, group), 1, (_, v) => v + 1);
            return true;
        }
    }

    private static MetadataCache Instance(SharedVersions versions, int quarantineSeconds = 0) =>
        new(new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new MetadataCacheOptions { UseInMemoryCache = true, TransactionQuarantineSeconds = quarantineSeconds, WriteQuarantineSeconds = quarantineSeconds }),
            NullLogger<MetadataCache>.Instance, versions);

    private static async Task<string?> Stamp(MetadataCache instance)
    {
        using var _ = CacheVersionScope.Begin();
        return await instance.VersionStampAsync(Tenant);
    }

    private static async Task<string> Read(MetadataCache instance, string group, Func<string> database)
    {
        using var _ = CacheVersionScope.Begin();
        return await instance.GetOrAddAsync(Tenant, group, "k", () => Task.FromResult(database()));
    }

    [Fact]
    public async Task A_report_write_drops_the_cached_reports_of_every_instance_but_leaves_the_stamp()
    {
        var versions = new SharedVersions();
        var a = Instance(versions);
        var b = Instance(versions);
        var definition = "filter v1";

        (await Read(b, MetadataCacheGroups.Access, () => definition)).Should().Be("filter v1");   // B has the report cached
        var before = await Stamp(b);
        before.Should().NotBeNull();

        a.InvalidateReportDefinitions(Tenant);   // A edits the report (bump before the write) ...
        definition = "filter v2";                // ... and writes

        (await Read(b, MetadataCacheGroups.Access, () => definition)).Should().Be("filter v2", "B's cached copy of the report is dropped like for any access write");
        (await Stamp(b)).Should().Be(before, "the stamp of every cached report answer must not move for one report's edit");
    }

    [Fact]
    public async Task Every_other_access_write_still_moves_the_stamp()
    {
        var versions = new SharedVersions();
        var a = Instance(versions);
        var b = Instance(versions);
        var before = await Stamp(b);

        a.Invalidate(Tenant, MetadataCacheGroups.Access);   // a role, permission, field access or record rule

        var after = await Stamp(b);
        after.Should().NotBeNull().And.NotBe(before);
        after.Should().Contain($"{MetadataCacheGroups.AccessStamp}=1").And.NotContain($",{MetadataCacheGroups.Access}=").And.NotStartWith($"{MetadataCacheGroups.Access}=");
    }

    [Fact]
    public async Task During_the_quarantine_a_report_write_does_not_hide_the_stamp_but_another_access_write_does()
    {
        var versions = new SharedVersions();
        var a = Instance(versions, quarantineSeconds: 30);
        var b = Instance(versions, quarantineSeconds: 30);
        (await Stamp(b)).Should().NotBeNull();

        a.InvalidateReportDefinitions(Tenant);
        (await Stamp(b)).Should().NotBeNull("a report write is no reason to stop caching report answers");

        a.Invalidate(Tenant, MetadataCacheGroups.Access);
        (await Stamp(b)).Should().BeNull("a permission-like write may still be open: nothing shared is cached under the stamp for the quarantine");
    }

    [Fact]
    public async Task Another_group_keeps_moving_the_stamp()
    {
        var versions = new SharedVersions();
        var a = Instance(versions);
        var b = Instance(versions);
        var before = await Stamp(b);

        a.Invalidate(Tenant, MetadataCacheGroups.Fields);

        (await Stamp(b)).Should().NotBe(before);
    }

    [Fact]
    public void An_implementation_without_a_stamp_drops_the_whole_access_group()
    {
        // The interface default: a cache that cannot keep a report out of the stamp falls back to the old, broader invalidation.
        var calls = new List<(long, string, bool)>();
        IMetadataCache cache = new RecordingCache(calls);

        cache.InvalidateReportDefinitions(Tenant, inTransaction: true);

        calls.Should().Equal((Tenant, MetadataCacheGroups.Access, true));
    }

    private sealed class RecordingCache(List<(long, string, bool)> calls) : IMetadataCache
    {
        public Task<T> GetOrAddAsync<T>(long tenantId, string group, string key, Func<Task<T>> factory) where T : class => factory();
        public void Invalidate(long tenantId, string group, bool inTransaction = false) => calls.Add((tenantId, group, inTransaction));
        public void FlushTenant(long tenantId) { }
    }
}

/// <summary>The report row as part of the answer's key (table scope, so no database is needed).</summary>
[Collection("ReportResultCache")]   // the learned lists and the circuit are process-wide
public class ReportKeyedOnItsRowTests : IDisposable
{
    public void Dispose() => ReportResultCache.ResetForTests();
    private static readonly Guid ReportId = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private const string Shape = "list|all";

    private sealed class NoDatabase : ITenantConnectionFactory
    {
        public Task<SqlConnection> CreateAsync(CancellationToken ct = default) => throw new InvalidOperationException("no database in this test");
    }

    private readonly MemoryDistributedCache _redis = new(Options.Create(new MemoryDistributedCacheOptions()));
    private Report _row = NewRow();
    private bool _visible = true;

    private static Report NewRow(string type = "Table") => new()
    {
        ReportType = type,
        CreatedOn = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
        ModifiedOn = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc),
    };

    public ReportKeyedOnItsRowTests()
    {
        ReportResultCache.ResetForTests();
        SqlReadTracker.Start();
    }

    private ReportResultCache Cache()
    {
        var qc = Substitute.For<IQueryContext>();
        qc.TenantId.Returns(45L);
        qc.UserId.Returns(7L);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.VersionStampAsync(Arg.Any<long>()).Returns("fields=1");
        var reports = Substitute.For<IReportRepository>();
        reports.GetVisibleReportAsync(ReportId, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<Report?>(_visible ? _row : null));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ReadReplica:Enabled"] = "false" }).Build();
        return new ReportResultCache(new NoDatabase(), qc, metadata,
            new ResultCacheOptions { Enabled = true, Scope = ResultCacheOptions.TableScope, WriteQuarantineMs = 1500, TtlSeconds = 60, StableTtlSeconds = 60 },
            config, NullLogger<ReportResultCache>.Instance, reports, _redis)
        {
            TableVersionProbe = (tables, _) => Task.FromResult<TableVersions?>(ReportResultCache.Combine(tables,
                tables.Select(t => (t, (string?)"2026-12-03 10:00:00.000", (long?)60_000, (string?)"2026-12-01 00:00:00.000")))),
        };
    }

    /// <summary>One run of the question that reads data.t_1, as the controller does it: lookup, run inside a read scope, store.</summary>
    private async Task<ReportResultLookup> RunAsync(ReportResultCache cache, string question)
    {
        var lookup = await cache.LookupAsync(ReportId, question, Shape);
        if (lookup.Body is not null) return lookup;
        using var scope = ReportReadScope.Begin();
        ReportReadScope.Note("data.t_1");
        cache.Store(lookup, "{\"rows\":1}"u8.ToArray());
        if (lookup.Key is not null)
            for (var i = 0; i < 50 && await _redis.GetAsync(lookup.Key) is null; i++) await Task.Delay(10);
        return lookup;
    }

    private async Task<ReportResultLookup> Cached(ReportResultCache cache)
    {
        await RunAsync(cache, "q");   // learns the tables
        await RunAsync(cache, "q");   // stores
        var hit = await cache.LookupAsync(ReportId, "q", Shape);
        hit.Body.Should().NotBeNull("the answer was stored");
        return hit;
    }

    [Fact]
    public async Task An_edit_of_the_report_gives_it_a_new_key_and_the_old_answer_is_not_served()
    {
        var cache = Cache();
        var hit = await Cached(cache);

        _row = NewRow();
        _row.ModifiedOn = _row.ModifiedOn!.Value.AddSeconds(5);   // UpdateReportSql sets ModifiedOn

        var after = await cache.LookupAsync(ReportId, "q", Shape);
        after.Body.Should().BeNull("the stored answer was computed from the old definition");
        after.Key.Should().NotBe(hit.Key);

        // ... and the edited report is cached again from its own next runs
        var again = await Cached(cache);
        again.Key.Should().NotBe(hit.Key);
    }

    [Fact]
    public async Task A_report_nobody_touched_keeps_its_answer()
    {
        var cache = Cache();
        var hit = await Cached(cache);

        _row = NewRow();   // a fresh copy of the same row, as the metadata cache hands out

        var again = await cache.LookupAsync(ReportId, "q", Shape);
        again.Body.Should().NotBeNull();
        again.Key.Should().Be(hit.Key);
    }

    [Fact]
    public async Task A_report_the_user_may_no_longer_see_is_not_answered_from_the_cache()
    {
        var cache = Cache();
        await Cached(cache);

        _visible = false;   // report roles changed: the stamp does not move for that, the lookup checks it

        var lookup = await cache.LookupAsync(ReportId, "q", Shape);
        lookup.Body.Should().BeNull();
        lookup.Key.Should().BeNull();
    }

    [Fact]
    public async Task A_hidden_summary_report_is_refused_before_any_database_is_asked()
    {
        _row = NewRow("Summary");
        _visible = false;

        var lookup = await Cache().LookupAsync(ReportId, "q", Shape);

        lookup.Key.Should().BeNull();   // without the check this path would open the (absent) database
    }

    [Fact]
    public void The_row_stamp_follows_the_row()
    {
        var row = NewRow();
        var stamp = ReportResultCache.ReportStampOf(row);

        ReportResultCache.ReportStampOf(NewRow()).Should().Be(stamp);
        row.ModifiedOn = row.ModifiedOn!.Value.AddTicks(1);
        ReportResultCache.ReportStampOf(row).Should().NotBe(stamp);
        row.ModifiedOn = null;   // never edited
        ReportResultCache.ReportStampOf(row).Should().NotBe(stamp).And.NotBeNullOrEmpty();
    }
}
