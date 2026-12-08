using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// Step 3 of the result-cache work: a write that names its tables (or app) moves only the scoped version rows of those tables, the group
/// itself (for answers keyed on the whole stamp) and NOT the tenant-wide stand-in the table-scoped stamp holds, so an answer that read other
/// tables keeps its key. A write that names nothing moves everything, as before.
/// </summary>
public class ScopedVersionStampTests
{
    private const long Tenant = 45;

    private sealed class SharedVersions : ICacheVersionStore
    {
        public readonly ConcurrentDictionary<(long, string), long> Rows = new();
        public Func<string, bool> Fails = _ => false;

        public Task<IReadOnlyDictionary<string, long>?> ReadAsync(long tenantId, CancellationToken ct = default)
        {
            // The real store leaves the scoped rows out of the general read (see SqlCacheVersionStore.ReadSql).
            IReadOnlyDictionary<string, long> rows = Rows.Where(r => r.Key.Item1 == tenantId && !r.Key.Item2.Contains(MetadataCacheGroups.ScopeSign))
                .ToDictionary(r => r.Key.Item2, r => r.Value);
            return Task.FromResult<IReadOnlyDictionary<string, long>?>(rows);
        }

        public bool Bump(long tenantId, string group)
        {
            if (Fails(group)) return false;
            Rows.AddOrUpdate((tenantId, group), 1, (_, v) => v + 1);
            return true;
        }

        public IEnumerable<string> Moved => Rows.Where(r => r.Key.Item1 == Tenant).Select(r => r.Key.Item2).Order(StringComparer.Ordinal);
    }

    private static MetadataCache Instance(SharedVersions versions, int quarantineSeconds = 0) =>
        new(new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new MetadataCacheOptions { UseInMemoryCache = true, TransactionQuarantineSeconds = quarantineSeconds, WriteQuarantineSeconds = quarantineSeconds }),
            NullLogger<MetadataCache>.Instance, versions);

    private static async Task<string?> Full(MetadataCache instance)
    {
        using var _ = CacheVersionScope.Begin();
        return await instance.VersionStampAsync(Tenant);
    }

    private static async Task<string?> TableScoped(MetadataCache instance, params string[] also)
    {
        using var _ = CacheVersionScope.Begin();
        return await instance.TableScopedStampAsync(Tenant, also.Length == 0 ? null : also);
    }

    // ---- names -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Scoped_row_names_fit_the_Grp_column_and_stay_out_of_the_general_read()
    {
        MetadataCacheGroups.TableRow("fl", 1234).Should().Be("fl@t1234");
        MetadataCacheGroups.AppRow("vr", 9).Should().Be("vr@a9");
        MetadataCacheGroups.RowsOfTable(long.MaxValue).Should().OnlyContain(r => r.Length <= 32 && r.Contains('@'));
        MetadataCacheGroups.RowsOfApp(long.MaxValue).Should().OnlyContain(r => r.Length <= 32 && r.Contains('@'));
        MetadataCacheGroups.RowsOfTable(5).Should().BeEquivalentTo("fl@t5", "tb@t5", "rl@t5", "ac@t5");
        MetadataCacheGroups.RowsOfApp(5).Should().BeEquivalentTo("ap@a5", "vr@a5");

        var readSql = typeof(SqlCacheVersionStore).GetField("ReadSql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue() as string;
        readSql.Should().Contain("CHARINDEX(N'@', Grp) = 0", "a row per table ever written must not be read on every request");
    }

    [Fact]
    public void A_scope_names_only_rows_the_group_can_be_scoped_on()
    {
        MetadataCacheGroups.ScopedRows(MetadataCacheGroups.Fields, CacheScope.Tables(7, 7, 8)).Should().Equal("fl@t7", "fl@t8");
        MetadataCacheGroups.ScopedRows(MetadataCacheGroups.Variables, CacheScope.App(3)).Should().Equal("vr@a3");
        MetadataCacheGroups.ScopedRows(MetadataCacheGroups.Variables, CacheScope.Tables(7)).Should().BeEmpty("variables are scoped by app");
        MetadataCacheGroups.ScopedRows(MetadataCacheGroups.Fields, CacheScope.App(3)).Should().BeEmpty("fields are scoped by table");
        MetadataCacheGroups.ScopedRows(MetadataCacheGroups.Forms, CacheScope.Tables(7)).Should().BeEmpty("forms have no scoped rows");
        default(CacheScope).IsEmpty.Should().BeTrue();
    }

    // ---- what a scoped write moves ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(MetadataCacheGroups.Fields, MetadataCacheGroups.FieldsStamp, "fl@t7")]
    [InlineData(MetadataCacheGroups.Tables, MetadataCacheGroups.TablesStamp, "tb@t7")]
    [InlineData(MetadataCacheGroups.Relationships, MetadataCacheGroups.RelationshipsStamp, "rl@t7")]
    public async Task A_write_scoped_to_a_table_moves_the_group_and_the_table_row_but_not_the_stand_in(string group, string stand, string row)
    {
        var versions = new SharedVersions();
        var writer = Instance(versions);
        var reader = Instance(versions);
        var fullBefore = await Full(reader);
        var scopedBefore = await TableScoped(reader);

        writer.Invalidate(Tenant, group, CacheScope.Tables(7));

        versions.Moved.Should().Contain([group, row]).And.NotContain(stand);
        (await TableScoped(reader)).Should().Be(scopedBefore, "an answer that did not read table 7 keeps its stamp");
        (await Full(reader)).Should().NotBe(fullBefore, "an answer keyed on the whole stamp still leaves");
    }

    [Theory]
    [InlineData(MetadataCacheGroups.Fields)]
    [InlineData(MetadataCacheGroups.Tables)]
    [InlineData(MetadataCacheGroups.Relationships)]
    [InlineData(MetadataCacheGroups.Apps)]
    [InlineData(MetadataCacheGroups.Variables)]
    [InlineData(MetadataCacheGroups.Access)]
    public async Task A_write_without_a_scope_moves_both_stamps(string group)
    {
        var versions = new SharedVersions();
        var writer = Instance(versions);
        var reader = Instance(versions);
        var fullBefore = await Full(reader);
        var scopedBefore = await TableScoped(reader);

        writer.Invalidate(Tenant, group);

        (await TableScoped(reader)).Should().NotBe(scopedBefore, "a write that names no table could reach any answer");
        (await Full(reader)).Should().NotBe(fullBefore);
        versions.Moved.Should().Contain(MetadataCacheGroups.StampOf(group)!);
    }

    [Theory]
    [InlineData(MetadataCacheGroups.Apps, MetadataCacheGroups.AppsStamp, "ap@a3")]
    [InlineData(MetadataCacheGroups.Variables, MetadataCacheGroups.VariablesStamp, "vr@a3")]
    public async Task A_write_scoped_to_an_app_moves_the_group_and_the_app_row_but_not_the_stand_in(string group, string stand, string row)
    {
        var versions = new SharedVersions();
        var writer = Instance(versions);
        var reader = Instance(versions);
        var fullBefore = await Full(reader);
        var scopedBefore = await TableScoped(reader);

        writer.Invalidate(Tenant, group, CacheScope.App(3));

        versions.Moved.Should().Contain([group, row]).And.NotContain(stand);
        (await TableScoped(reader)).Should().Be(scopedBefore);
        (await Full(reader)).Should().NotBe(fullBefore);
    }

    [Fact]
    public async Task A_scoped_access_write_still_moves_the_full_stamp_and_never_the_tenant_wide_access_stand_in()
    {
        var versions = new SharedVersions();
        var writer = Instance(versions);
        var reader = Instance(versions);
        var fullBefore = await Full(reader);
        var scopedBefore = await TableScoped(reader);

        writer.Invalidate(Tenant, MetadataCacheGroups.Access, CacheScope.Tables(7));

        versions.Moved.Should().Contain([MetadataCacheGroups.Access, MetadataCacheGroups.AccessScopedStamp, "ac@t7"]).And.NotContain(MetadataCacheGroups.AccessStamp);
        (await Full(reader)).Should().NotBe(fullBefore, "Summary / Chart answers are keyed on the full stamp: a field access change must still reach them");
        (await TableScoped(reader)).Should().Be(scopedBefore);
    }

    [Fact]
    public async Task A_scoped_write_does_not_withhold_the_table_scoped_stamp_but_does_withhold_the_full_one()
    {
        var versions = new SharedVersions();
        var writer = Instance(versions, quarantineSeconds: 30);
        var reader = Instance(versions, quarantineSeconds: 30);
        (await Full(reader)).Should().NotBeNull();

        writer.Invalidate(Tenant, MetadataCacheGroups.Fields, CacheScope.Tables(7), inTransaction: true);

        (await TableScoped(reader)).Should().NotBeNull("the answers that read table 7 are held back by the scoped quarantine in their lookup, not here");
        (await Full(reader)).Should().BeNull("the group moved a moment ago and may still be open");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_empty_or_unfitting_scope_is_an_ordinary_write(bool unfitting)
    {
        var versions = new SharedVersions();
        var writer = Instance(versions);

        if (unfitting) writer.Invalidate(Tenant, MetadataCacheGroups.Fields, CacheScope.App(3));   // fields are scoped by table, not by app
        else writer.Invalidate(Tenant, MetadataCacheGroups.Fields, default);

        versions.Moved.Should().Contain([MetadataCacheGroups.Fields, MetadataCacheGroups.FieldsStamp]).And.NotContain(r => r.Contains('@'));
        await Task.CompletedTask;
    }

    [Fact]
    public void A_scoped_row_that_cannot_be_moved_falls_back_to_moving_the_stand_in()
    {
        var versions = new SharedVersions { Fails = g => g == "fl@t7" };
        var writer = Instance(versions);

        writer.Invalidate(Tenant, MetadataCacheGroups.Fields, CacheScope.Tables(7));

        versions.Moved.Should().Contain([MetadataCacheGroups.Fields, MetadataCacheGroups.FieldsStamp], "nothing may stay cached on an old version when the row could not be moved");
    }

    [Fact]
    public async Task A_second_instance_sees_the_same_table_scoped_stamp_until_an_unscoped_write()
    {
        var versions = new SharedVersions();
        var a = Instance(versions);
        var b = Instance(versions);
        var before = await TableScoped(b);

        a.Invalidate(Tenant, MetadataCacheGroups.Fields, CacheScope.Tables(1));
        a.Invalidate(Tenant, MetadataCacheGroups.Relationships, CacheScope.Tables(1, 2));
        (await TableScoped(b)).Should().Be(before);
        (await TableScoped(a)).Should().Be(before);

        a.Invalidate(Tenant, MetadataCacheGroups.Fields);
        (await TableScoped(b)).Should().NotBe(before);
    }

    [Fact]
    public async Task Flushing_a_tenant_moves_the_table_scoped_stamp()
    {
        var versions = new SharedVersions();
        var instance = Instance(versions);
        var before = await TableScoped(instance);

        instance.FlushTenant(Tenant);

        (await TableScoped(instance)).Should().NotBe(before);
    }

    // ---- the read of a table's scoped rows -----------------------------------------------------------------------------------

    [Fact]
    public void The_tables_of_a_learned_list_are_read_by_id_and_the_scoped_rows_combine_in_a_fixed_order()
    {
        ReportResultCache.TableIdsOf(["data.t_12", "[data].t_3", "DATA.T_12", "rt.RuntimeFieldValue", "data.t_", "data.t_x"]).Should().Equal(3, 12);

        var (stamp, age) = ReportResultCache.CombineScoped([("rl@t3", 2, 5_000), ("fl@t12", 1, 90_000)]);
        stamp.Should().Be("fl@t12=1|rl@t3=2|");
        age.Should().Be(5_000, "the newest move decides the quarantine");

        ReportResultCache.CombineScoped([]).Should().Be(("", long.MaxValue));   // nothing ever scoped-written: no stamp part, no quarantine
    }
}
