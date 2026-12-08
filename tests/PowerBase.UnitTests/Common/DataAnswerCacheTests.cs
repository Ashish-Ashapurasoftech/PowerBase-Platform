using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Infrastructure.Diagnostics;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// The shared answer cache for the distinct-values and Reference-picker reads (<see cref="IDataAnswerCache"/>): the report result cache's
/// machinery (versions, table write stamps, quarantine, lifetimes) asked about a (kind, subject) instead of a report. An answer is learned
/// on its first run, stored on the second, served from the third, and goes when a table it read is written.
/// </summary>
[Collection("ReportResultCache")]   // the learned lists and the circuit are process-wide
public class DataAnswerCacheTests : IDisposable
{
    public void Dispose() => ReportResultCache.ResetForTests();

    private static readonly Guid TableA = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid TableB = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private const string Question = "[\"a\",6,25,null]";

    private sealed class Tenant : ITenantConnectionFactory
    {
        public Task<SqlConnection> CreateAsync(CancellationToken ct = default) => throw new InvalidOperationException("no database in this test");
    }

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
    private readonly Dictionary<string, string> _lastWrite = new() { ["data.t_1"] = "2026-12-03 10:00:00.000", ["data.t_2"] = "2026-12-03 10:00:00.000" };

    public DataAnswerCacheTests()
    {
        ReportResultCache.ResetForTests();
        SqlReadTracker.Start();
    }

    private ReportResultCache Cache(bool enabled = true, string scope = ResultCacheOptions.TableScope, long user = 7, int ttlSeconds = 60, int stableTtlSeconds = 60)
    {
        var qc = Substitute.For<IQueryContext>();
        qc.TenantId.Returns(45L);
        qc.UserId.Returns(user);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.VersionStampAsync(Arg.Any<long>()).Returns("fields=1");
        // These answers read the form picker element, so they ask for the Forms group on top of the report stamp.
        metadata.VersionStampAsync(Arg.Any<long>(), Arg.Is<IReadOnlyCollection<string>>(g => g.Contains(MetadataCacheGroups.Forms))).Returns("fields=1|forms=1");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ReadReplica:Enabled"] = "false" }).Build();
        return new ReportResultCache(new Tenant(), qc, metadata,
            new ResultCacheOptions { Enabled = enabled, Scope = scope, WriteQuarantineMs = 1500, TtlSeconds = ttlSeconds, StableTtlSeconds = stableTtlSeconds },
            config, NullLogger<ReportResultCache>.Instance, Substitute.For<IReportRepository>(), _redis)
        {
            TableVersionProbe = (tables, _) => Task.FromResult<TableVersions?>(ReportResultCache.Combine(tables,
                tables.Select(t => (t, _lastWrite.TryGetValue(t, out var w) ? w : null, (long?)60_000, (string?)"2026-12-01 00:00:00.000")))),
        };
    }

    /// <summary>One call as the controller makes it: lookup, run inside a read scope (reading <paramref name="tables"/>), store.</summary>
    private async Task<ReportResultLookup> AskAsync(IDataAnswerCache cache, string kind, Guid subject, string question, string shape,
        string[] tables, Action<ReportReadSet>? during = null)
    {
        var lookup = await cache.LookupAsync(kind, subject, question, shape);
        if (lookup.Body is not null) return lookup;
        using var scope = ReportReadScope.Begin();
        foreach (var table in tables) ReportReadScope.Note(table);
        during?.Invoke(ReportReadScope.Current!);
        cache.Store(lookup, "{\"data\":1}"u8.ToArray());
        if (lookup.Key is not null) await StoredAsync(lookup.Key);
        return lookup;
    }

    private async Task StoredAsync(string key)
    {
        for (var i = 0; i < 50 && await _redis.GetAsync(key) is null; i++) await Task.Delay(10);
    }

    [Fact]
    public async Task An_answer_is_learned_on_the_first_run_stored_on_the_second_and_served_from_the_third()
    {
        var cache = Cache();

        var first = await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1"]);
        first.Key.Should().BeNull("the tables it reads are not known yet");
        first.DependencyKey.Should().NotBeNull();

        var second = await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1"]);
        second.Key.Should().NotBeNull();
        second.Body.Should().BeNull();

        var third = await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1"]);
        third.Body.Should().NotBeNull("the stored answer");
    }

    [Fact]
    public async Task A_write_to_a_table_the_answer_read_drops_it_and_a_write_elsewhere_does_not()
    {
        var cache = Cache();
        await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1"]);
        await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1"]);

        _lastWrite["data.t_2"] = "2026-12-03 12:00:00.000";   // another table of the tenant
        (await cache.LookupAsync("distinct", TableA, Question, Question)).Body.Should().NotBeNull();

        _lastWrite["data.t_1"] = "2026-12-03 12:00:01.000";   // the table it read
        (await cache.LookupAsync("distinct", TableA, Question, Question)).Body.Should().BeNull();
    }

    [Fact]
    public async Task Another_kind_another_subject_and_another_user_never_get_the_answer()
    {
        var cache = Cache();
        await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1"]);
        await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1"]);
        (await cache.LookupAsync("distinct", TableA, Question, Question)).Body.Should().NotBeNull();

        (await cache.LookupAsync("parent-options", TableA, Question, Question)).Body.Should().BeNull("another kind of answer about the same id");
        (await cache.LookupAsync("distinct", TableB, Question, Question)).Body.Should().BeNull("another table");
        (await cache.LookupAsync("distinct", TableA, Question + "x", Question + "x")).Body.Should().BeNull("another question");
        (await Cache(user: 8).LookupAsync("distinct", TableA, Question, Question)).Body.Should().BeNull("another user");
    }

    [Fact]
    public void The_subject_of_an_answer_is_not_the_id_of_anything_a_report_could_have()
    {
        ReportResultCache.SubjectId("distinct", TableA).Should().Be(ReportResultCache.SubjectId("distinct", TableA));
        ReportResultCache.SubjectId("distinct", TableA).Should().NotBe(ReportResultCache.SubjectId("parent-options", TableA));
        ReportResultCache.SubjectId("distinct", TableA).Should().NotBe(ReportResultCache.SubjectId("distinct", TableB));
        ReportResultCache.SubjectId("distinct", TableA).Should().NotBe(TableA);
    }

    [Fact]
    public async Task A_run_marked_incomplete_is_neither_stored_nor_learned_from()
    {
        var cache = Cache();
        for (var i = 0; i < 3; i++)
        {
            var lookup = await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1"], read => read.MarkIncomplete());
            lookup.Key.Should().BeNull("it is learned from no run, so it never gets a key");
            lookup.Body.Should().BeNull();
        }
    }

    [Fact]
    public async Task Calls_that_differ_only_in_what_the_shape_leaves_out_share_the_learned_tables()
    {
        var cache = Cache();
        const string shape = "list";
        await AskAsync(cache, "parent-options", TableA, "page 0", shape, ["data.t_1"]);   // learns the tables of "list"

        var otherPage = await AskAsync(cache, "parent-options", TableA, "page 1", shape, ["data.t_1"]);
        otherPage.Key.Should().NotBeNull("the tables are known from the first call, so this one is stored at once");
        (await cache.LookupAsync("parent-options", TableA, "page 1", shape)).Body.Should().NotBeNull();
        (await cache.LookupAsync("parent-options", TableA, "page 2", shape)).Body.Should().BeNull();
    }

    [Fact]
    public async Task A_run_that_read_a_table_outside_the_learned_list_is_not_stored_and_widens_the_list()
    {
        var cache = Cache();
        await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1"]);

        var grown = await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1", "data.t_2"]);
        grown.Key.Should().NotBeNull();
        (await cache.LookupAsync("distinct", TableA, Question, Question)).Body.Should().BeNull("that answer was keyed on fewer tables than it read");

        await AskAsync(cache, "distinct", TableA, Question, Question, ["data.t_1", "data.t_2"]);
        _lastWrite["data.t_2"] = "2026-12-03 12:00:00.000";
        (await cache.LookupAsync("distinct", TableA, Question, Question)).Body.Should().BeNull("the table it started to read was written");
    }

    [Fact]
    public async Task Nothing_is_looked_up_or_stored_when_the_cache_is_off()
    {
        var cache = Cache(enabled: false);
        var lookup = await cache.LookupAsync("distinct", TableA, Question, Question);
        lookup.Should().Be(ReportResultLookup.None);
        _redis.Lifetimes.Should().BeEmpty();
    }

    [Fact]
    public async Task Tenant_scope_uses_the_tenant_wide_data_version()
    {
        // The fake connection fails if the tenant SQL path is used; table scope would answer without it.
        Func<Task> lookup = () => Cache(scope: ResultCacheOptions.TenantScope).LookupAsync("distinct", TableA, Question, Question);
        await lookup.Should().ThrowAsync<InvalidOperationException>().WithMessage("no database in this test");
    }

    [Fact]
    public async Task A_list_that_reads_the_clock_or_user_names_keeps_only_the_short_lifetime()
    {
        ReportResultCache.Clock = () => new DateTime(2026, 12, 4, 6, 0, 0, DateTimeKind.Utc);
        var cache = Cache(ttlSeconds: 60, stableTtlSeconds: 3600);

        await AskAsync(cache, "distinct", TableA, "plain", "plain", ["data.t_1"]);
        var plain = await AskAsync(cache, "distinct", TableA, "plain", "plain", ["data.t_1"]);
        await AskAsync(cache, "distinct", TableB, "named", "named", ["data.t_1"], read => read.MarkShortLived());
        var named = await AskAsync(cache, "distinct", TableB, "named", "named", ["data.t_1"], read => read.MarkShortLived());

        _redis.Lifetimes[plain.Key!].Should().Be(TimeSpan.FromSeconds(3600));
        _redis.Lifetimes[named.Key!].Should().Be(TimeSpan.FromSeconds(60));
    }
}
