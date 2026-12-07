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
using PowerBase.Infrastructure.Diagnostics;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// Which metadata groups the version stamp of the report result cache stands on. Forms, Ids and ConnectedTables are read by no cached
/// report answer, so their writes (a form or rule edit, a page, a connected table) must not drop every report's pages; the record
/// picker's answers do read Forms and ask for it back. Everything a report answer can depend on still moves the stamp.
/// </summary>
public class VersionStampGroupsTests
{
    private const long Tenant = 45;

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

    private static async Task<string?> Stamp(MetadataCache instance, params string[] also)
    {
        using var _ = CacheVersionScope.Begin();
        return also.Length == 0 ? await instance.VersionStampAsync(Tenant) : await instance.VersionStampAsync(Tenant, also);
    }

    [Theory]
    [InlineData(MetadataCacheGroups.Forms)]
    [InlineData(MetadataCacheGroups.Ids)]
    [InlineData(MetadataCacheGroups.ConnectedTables)]
    public async Task A_write_to_a_group_no_report_answer_reads_does_not_move_the_stamp_nor_hold_it_back(string group)
    {
        var versions = new SharedVersions();
        var writer = Instance(versions, quarantineSeconds: 30);
        var reader = Instance(versions, quarantineSeconds: 30);
        var before = await Stamp(reader);
        before.Should().NotBeNull();

        writer.Invalidate(Tenant, group);   // a form / rule / page write, a delete, a connected table

        var after = await Stamp(reader);
        after.Should().NotBeNull("a write to {0} may be open, but no report answer depends on it", group);
        after.Should().Be(before, "{0} is outside the stamp", group);
    }

    [Theory]
    [InlineData(MetadataCacheGroups.Fields)]
    [InlineData(MetadataCacheGroups.Tables)]
    [InlineData(MetadataCacheGroups.Apps)]
    [InlineData(MetadataCacheGroups.Relationships)]
    [InlineData(MetadataCacheGroups.Variables)]
    [InlineData(MetadataCacheGroups.FieldTypes)]
    [InlineData(MetadataCacheGroups.Access)]
    public async Task What_a_report_answer_can_depend_on_still_moves_the_stamp(string group)
    {
        var versions = new SharedVersions();
        var writer = Instance(versions);
        var reader = Instance(versions);
        var before = await Stamp(reader);

        writer.Invalidate(Tenant, group);

        (await Stamp(reader)).Should().NotBe(before, "{0} can change a report answer", group);
    }

    [Fact]
    public async Task A_stamp_that_asks_for_Forms_moves_with_Forms_and_is_withheld_while_Forms_just_moved()
    {
        var versions = new SharedVersions();
        var writer = Instance(versions, quarantineSeconds: 30);
        var reader = Instance(versions, quarantineSeconds: 30);

        var plain = await Stamp(reader);
        var withForms = await Stamp(reader, MetadataCacheGroups.Forms);
        plain.Should().NotBeNull();
        withForms.Should().NotBeNull();

        writer.Invalidate(Tenant, MetadataCacheGroups.Forms);

        (await Stamp(reader)).Should().Be(plain, "the report stamp does not see Forms");
        (await Stamp(reader, MetadataCacheGroups.Forms)).Should().BeNull("a form write may still be open for the answers that read forms");
    }

    [Fact]
    public async Task A_settled_Forms_write_gives_the_picker_a_new_stamp()
    {
        var versions = new SharedVersions();
        var writer = Instance(versions);
        var reader = Instance(versions);
        var before = await Stamp(reader, MetadataCacheGroups.Forms);

        writer.Invalidate(Tenant, MetadataCacheGroups.Forms);

        var after = await Stamp(reader, MetadataCacheGroups.Forms);
        after.Should().NotBeNull().And.NotBe(before);
        after.Should().Contain($"{MetadataCacheGroups.Forms}=1");
    }

    [Fact]
    public async Task An_implementation_that_cannot_stamp_caches_nothing()
    {
        IMetadataCache cache = new NoStamp();
        (await cache.VersionStampAsync(Tenant, [MetadataCacheGroups.Forms])).Should().BeNull();
    }

    private sealed class NoStamp : IMetadataCache
    {
        public Task<T> GetOrAddAsync<T>(long tenantId, string group, string key, Func<Task<T>> factory) where T : class => factory();
        public void Invalidate(long tenantId, string group, bool inTransaction = false) { }
        public void FlushTenant(long tenantId) { }
    }
}

/// <summary>The picker / distinct-values answers ask for the Forms group; the report answers do not.</summary>
[Collection("ReportResultCache")]
public class DataAnswerStampRequestTests : IDisposable
{
    public void Dispose() => ReportResultCache.ResetForTests();

    private sealed class NoDatabase : ITenantConnectionFactory
    {
        public Task<SqlConnection> CreateAsync(CancellationToken ct = default) => throw new InvalidOperationException("no database in this test");
    }

    public DataAnswerStampRequestTests()
    {
        ReportResultCache.ResetForTests();
        SqlReadTracker.Start();
    }

    private static ReportResultCache Cache(IMetadataCache metadata)
    {
        var qc = Substitute.For<IQueryContext>();
        qc.TenantId.Returns(45L);
        qc.UserId.Returns(7L);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ReadReplica:Enabled"] = "false" }).Build();
        return new ReportResultCache(new NoDatabase(), qc, metadata,
            new ResultCacheOptions { Enabled = true, Scope = ResultCacheOptions.TableScope, WriteQuarantineMs = 1500, TtlSeconds = 60, StableTtlSeconds = 60 },
            config, NullLogger<ReportResultCache>.Instance, Substitute.For<IReportRepository>(),
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())))
        {
            TableVersionProbe = (tables, _) => Task.FromResult<TableVersions?>(ReportResultCache.Combine(tables,
                tables.Select(t => (t, (string?)"2026-12-03 10:00:00.000", (long?)60_000, (string?)"2026-12-01 00:00:00.000")))),
        };
    }

    // In table scope a data answer is keyed on the table-scoped stamp (what a write to one table or app does not move); the full stamp
    // is only the fallback when the database cannot report per-table write times.

    private static bool OnlyForms(IReadOnlyCollection<string>? groups) => groups is { Count: 1 } && groups.Single() == MetadataCacheGroups.Forms;

    [Fact]
    public async Task A_data_answer_lookup_asks_for_the_Forms_stamp()
    {
        var metadata = Substitute.For<IMetadataCache>();
        metadata.TableScopedStampAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>?>()).Returns("fields=1|forms=1");
        var cache = Cache(metadata);

        var lookup = await ((IDataAnswerCache)cache).LookupAsync("parent-options", Guid.NewGuid(), "q", "s");

        lookup.DependencyKey.Should().NotBeNull("the stamp was available, so the lookup went on to learn the answer's tables");
        await metadata.Received(1).TableScopedStampAsync(45L, Arg.Is<IReadOnlyCollection<string>?>(g => OnlyForms(g)));
        await metadata.DidNotReceive().VersionStampAsync(Arg.Any<long>());
        await metadata.DidNotReceive().VersionStampAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>>());
    }

    [Fact]
    public async Task The_values_behind_a_report_filter_use_the_report_stamp_and_ignore_Forms()
    {
        var metadata = Substitute.For<IMetadataCache>();
        metadata.TableScopedStampAsync(Arg.Any<long>(), Arg.Is<IReadOnlyCollection<string>?>(g => g == null)).Returns("fields=1");
        metadata.TableScopedStampAsync(Arg.Any<long>(), Arg.Is<IReadOnlyCollection<string>?>(g => g != null)).Returns((string?)null);   // a form write just happened
        var cache = Cache(metadata);

        var lookup = await ((IDataAnswerCache)cache).LookupAsync("distinct", Guid.NewGuid(), "q", "s");

        lookup.DependencyKey.Should().NotBeNull("a form write does not touch the values of a filter dropdown, so its lookup goes on");
        await metadata.Received(1).TableScopedStampAsync(45L, null);
        await metadata.DidNotReceive().TableScopedStampAsync(Arg.Any<long>(), Arg.Is<IReadOnlyCollection<string>?>(g => g != null));
    }

    [Fact]
    public async Task A_kind_not_known_to_skip_Forms_asks_for_the_Forms_stamp()
    {
        var metadata = Substitute.For<IMetadataCache>();
        metadata.TableScopedStampAsync(Arg.Any<long>(), Arg.Is<IReadOnlyCollection<string>?>(g => g == null)).Returns("fields=1");
        metadata.TableScopedStampAsync(Arg.Any<long>(), Arg.Is<IReadOnlyCollection<string>?>(g => g != null)).Returns((string?)null);   // a form write just happened
        var cache = Cache(metadata);

        var lookup = await ((IDataAnswerCache)cache).LookupAsync("a-kind-added-later", Guid.NewGuid(), "q", "s");

        lookup.Key.Should().BeNull("an unknown kind is stamped with Forms too, so a form write withholds it");
        lookup.DependencyKey.Should().BeNull();
        await metadata.DidNotReceive().TableScopedStampAsync(Arg.Any<long>(), Arg.Is<IReadOnlyCollection<string>?>(g => g == null));
    }

    [Fact]
    public async Task No_Forms_stamp_means_no_cached_data_answer()
    {
        var metadata = Substitute.For<IMetadataCache>();
        metadata.TableScopedStampAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>?>()).Returns((string?)null);   // a form write just happened
        var cache = Cache(metadata);

        var lookup = await ((IDataAnswerCache)cache).LookupAsync("parent-options", Guid.NewGuid(), "q", "s");

        lookup.Key.Should().BeNull();
        lookup.DependencyKey.Should().BeNull();
    }

    [Fact]
    public async Task When_the_database_cannot_report_table_writes_the_full_stamp_is_the_fallback()
    {
        var metadata = Substitute.For<IMetadataCache>();
        metadata.TableScopedStampAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>?>()).Returns("fields=1");
        metadata.VersionStampAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>>()).Returns("fields=1|forms=1");
        var cache = Cache(metadata);

        // The first ask learns which tables the answer reads (nothing to key on yet).
        var subject = Guid.NewGuid();
        var learn = await ((IDataAnswerCache)cache).LookupAsync("parent-options", subject, "q", "s");
        using (ReportReadScope.Begin())
        {
            ReportReadScope.Note("data.t_1");
            cache.Store(learn, "{}"u8.ToArray());
        }
        cache.TableVersionProbe = (_, _) => Task.FromResult<TableVersions?>(null);   // the database cannot tell per-table write times now
        metadata.ClearReceivedCalls();

        // The tenant-scope path reads the data version from the (absent) database: reaching it proves the fallback ran.
        Func<Task> lookup = () => ((IDataAnswerCache)cache).LookupAsync("parent-options", subject, "q", "s");
        await lookup.Should().ThrowAsync<InvalidOperationException>().WithMessage("no database in this test");
        await metadata.Received(1).VersionStampAsync(45L, Arg.Is<IReadOnlyCollection<string>>(g => g.Single() == MetadataCacheGroups.Forms));
    }
}
