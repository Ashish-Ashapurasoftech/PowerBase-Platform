using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.RuntimeCache;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.RuntimeCache;
using Xunit;

namespace PowerBase.IntegrationTests.RuntimeCache;

/// <summary>
/// Phase 2 of the cache plan against a throwaway SQL Server: every cleanup rule removes what it should and leaves everything else alone,
/// a dry run changes nothing, and a database without migration 117 (no LastReadOn) never makes a report or the sweep fail.
/// </summary>
public class RuntimeCacheCleanupSqlTests : IClassFixture<RuntimeCacheSqlFixture>
{
    private const long Table = 80;
    private readonly RuntimeCacheSqlFixture _fixture;
    private static long _nextTenant = 770_000;

    public RuntimeCacheCleanupSqlTests(RuntimeCacheSqlFixture fixture) => _fixture = fixture;

    private sealed class Factory(string connectionString) : ITenantConnectionFactory
    {
        public Task<SqlConnection> CreateAsync(CancellationToken ct = default) => Task.FromResult(new SqlConnection(connectionString));
    }

    private static RuntimeFieldCacheStore Store(string cs)
    {
        var context = Substitute.For<IQueryContext>();
        context.TenantId.Returns(Interlocked.Increment(ref _nextTenant));   // the read-time throttle is static and per tenant
        return new RuntimeFieldCacheStore(new Factory(cs), context, Options.Create(new RuntimeCacheOptions { Enabled = true }));
    }

    /// <summary>Only the rules named by a non-zero number run; the batch is small so a field takes several statements.</summary>
    private static RuntimeCacheSweepSettings Rules(bool dryRun = false, int stale = 0, int unused = 0, int idle = 0, bool orphans = false, double maxGiB = 0) =>
        new(dryRun, stale, unused, idle, orphans, maxGiB, BatchSize: 500, PauseMs: 0);

    private const byte Queued = 0, Building = 1, Ready = 2, Failed = 3;

    private static async Task SeedMetaAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        await conn.ExecuteAsync("""
            INSERT meta.App (Id, IsDeleted) VALUES (1, 0), (2, 1);
            INSERT meta.AppTable (Id, AppId, IsDeleted) VALUES (80, 1, 0), (82, 2, 0);
            INSERT meta.AppField (Id, IsDeleted) VALUES (9, 0), (10, 1);
            """);
    }

    /// <summary>One cached field: its state, <paramref name="rows"/> value rows, a read-table row and a build range.</summary>
    private static async Task AddFieldAsync(string cs, long key, int fid, byte status, int rows, int modifiedHoursAgo = 1, int? lastReadHoursAgo = null,
        long table = Table, long fieldId = 9, bool lastReadColumn = true, int builtHoursAgo = 1)
    {
        await using var conn = new SqlConnection(cs);
        await conn.ExecuteAsync("""
            INSERT rt.RuntimeFieldCacheState (CacheKey, TableId, Fid, FieldId, Status, Done, BuiltOn, ModifiedOn)
            VALUES (@key, @table, @fid, @fieldId, @status, @rows, DATEADD(HOUR, -@builtHoursAgo, SYSUTCDATETIME()), DATEADD(HOUR, -@modifiedHoursAgo, SYSUTCDATETIME()));
            INSERT rt.RuntimeFieldCacheRead (CacheKey, TableId, Fid, ReadTableId) VALUES (@key, @table, @fid, 80);
            INSERT rt.RuntimeFieldBuildRange (CacheKey, TableId, Fid, RangeStart, RangeEnd, UserId, Status) VALUES (@key, @table, @fid, 0, 100, 1, 2);
            """, new { key, table, fid, fieldId, status, rows, modifiedHoursAgo, builtHoursAgo });
        if (lastReadColumn && lastReadHoursAgo is { } ago)
            await conn.ExecuteAsync("UPDATE rt.RuntimeFieldCacheState SET LastReadOn = DATEADD(HOUR, -@ago, SYSUTCDATETIME()) WHERE CacheKey = @key AND TableId = @table AND Fid = @fid",
                new { ago, key, table, fid });
        else if (lastReadColumn)
            await conn.ExecuteAsync("UPDATE rt.RuntimeFieldCacheState SET LastReadOn = NULL WHERE CacheKey = @key AND TableId = @table AND Fid = @fid", new { key, table, fid });
        if (rows > 0)
            await conn.ExecuteAsync("""
                INSERT rt.RuntimeFieldValue (CacheKey, TableId, Fid, RecordId, ValueText)
                SELECT @key, @table, @fid, n, 'v' + CAST(n AS nvarchar(20))
                FROM (SELECT TOP (@rows) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns a CROSS JOIN sys.all_columns b) x
                """, new { key, table, fid, rows });
    }

    private static async Task<int> ValuesAsync(string cs, long key, int fid, long table = Table)
    {
        await using var conn = new SqlConnection(cs);
        return await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM rt.RuntimeFieldValue WHERE CacheKey = @key AND TableId = @table AND Fid = @fid", new { key, table, fid });
    }

    private static async Task<(byte Status, int Done)?> StateAsync(string cs, long key, int fid, long table = Table)
    {
        await using var conn = new SqlConnection(cs);
        var row = await conn.QuerySingleOrDefaultAsync<StateRow>("SELECT Status, Done FROM rt.RuntimeFieldCacheState WHERE CacheKey = @key AND TableId = @table AND Fid = @fid",
            new { key, table, fid });
        return row is null ? null : (row.Status, row.Done);
    }

    private sealed record StateRow(byte Status, int Done);

    private static async Task<int> BookkeepingAsync(string cs, long key, int fid, long table = Table)
    {
        await using var conn = new SqlConnection(cs);
        return await conn.ExecuteScalarAsync<int>("""
            SELECT (SELECT COUNT(*) FROM rt.RuntimeFieldCacheRead WHERE CacheKey = @key AND TableId = @table AND Fid = @fid)
                 + (SELECT COUNT(*) FROM rt.RuntimeFieldBuildRange WHERE CacheKey = @key AND TableId = @table AND Fid = @fid)
            """, new { key, table, fid });
    }

    private static RuntimeCacheSweepRule Rule(RuntimeCacheSweepResult r, string name) => r.Rules.Single(x => x.Rule == name);

    [Fact]
    public async Task Stale_OldQueuedAndFailedFieldsLoseTheirValues_TheirStateStays_ReadyAndBuildingAreNotTouched()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await AddFieldAsync(cs, 0, 1, Queued, 50, modifiedHoursAgo: 72);
        await AddFieldAsync(cs, 0, 2, Failed, 50, modifiedHoursAgo: 72);
        await AddFieldAsync(cs, 0, 3, Queued, 50, modifiedHoursAgo: 1);    // queued a moment ago: a report may be about to rebuild it
        await AddFieldAsync(cs, 0, 4, Ready, 50, modifiedHoursAgo: 72);    // Ready is read by reports
        await AddFieldAsync(cs, 0, 5, Building, 50, modifiedHoursAgo: 72); // a build owns it

        var result = await Store(cs).SweepAsync(Rules(stale: 24));

        (await ValuesAsync(cs, 0, 1)).Should().Be(0);
        (await ValuesAsync(cs, 0, 2)).Should().Be(0);
        (await ValuesAsync(cs, 0, 3)).Should().Be(50);
        (await ValuesAsync(cs, 0, 4)).Should().Be(50);
        (await ValuesAsync(cs, 0, 5)).Should().Be(50);
        (await StateAsync(cs, 0, 1)).Should().Be((Queued, 0));    // state kept, progress counter back to 0: it rebuilds on demand
        (await StateAsync(cs, 0, 2)).Should().Be((Failed, 0));
        (await StateAsync(cs, 0, 4)).Should().Be((Ready, 50));
        Rule(result, "stale").Should().Be(new RuntimeCacheSweepRule("stale", 2, 100));
    }

    [Fact]
    public async Task DryRun_ChangesNothing_ButSaysWhatItWouldRemove()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await SeedMetaAsync(cs);
        await AddFieldAsync(cs, 0, 1, Queued, 40, modifiedHoursAgo: 72);
        await AddFieldAsync(cs, 0, 2, Ready, 30, lastReadHoursAgo: 24 * 30);
        await AddFieldAsync(cs, 7, 3, Ready, 20, lastReadHoursAgo: 200);
        await AddFieldAsync(cs, 0, 4, Ready, 10, table: 81);   // table 81 does not exist

        var result = await Store(cs).SweepAsync(Rules(dryRun: true, stale: 24, unused: 14, idle: 72, orphans: true));

        (await ValuesAsync(cs, 0, 1)).Should().Be(40);
        (await ValuesAsync(cs, 0, 2)).Should().Be(30);
        (await ValuesAsync(cs, 7, 3)).Should().Be(20);
        (await ValuesAsync(cs, 0, 4, table: 81)).Should().Be(10);
        (await StateAsync(cs, 0, 2)).Should().NotBeNull();
        result.DryRun.Should().BeTrue();
        Rule(result, "orphans").Should().Be(new RuntimeCacheSweepRule("orphans", 1, 10));
        Rule(result, "stale").Should().Be(new RuntimeCacheSweepRule("stale", 1, 40));
        Rule(result, "unused").Should().Be(new RuntimeCacheSweepRule("unused", 1, 30));
        Rule(result, "idle-users").Should().Be(new RuntimeCacheSweepRule("idle-users", 1, 20));
        result.RowsRemoved.Should().Be(100);   // each field is counted by one rule only
    }

    [Fact]
    public async Task Unused_ASharedFieldNobodyReads_IsRetired_WithItsReadTablesAndBuildRanges()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await AddFieldAsync(cs, 0, 1, Ready, 20, lastReadHoursAgo: 24 * 30);
        await AddFieldAsync(cs, 0, 2, Ready, 20, lastReadHoursAgo: 24);
        await AddFieldAsync(cs, 0, 3, Building, 20, lastReadHoursAgo: 24 * 30);

        var result = await Store(cs).SweepAsync(Rules(unused: 14));

        (await StateAsync(cs, 0, 1)).Should().BeNull();
        (await ValuesAsync(cs, 0, 1)).Should().Be(0);
        (await BookkeepingAsync(cs, 0, 1)).Should().Be(0);
        (await StateAsync(cs, 0, 2)).Should().NotBeNull();
        (await ValuesAsync(cs, 0, 2)).Should().Be(20);
        (await BookkeepingAsync(cs, 0, 2)).Should().Be(2);
        (await StateAsync(cs, 0, 3)).Should().NotBeNull();   // Building is never retired
        (await ValuesAsync(cs, 0, 3)).Should().Be(20);
        Rule(result, "unused").Should().Be(new RuntimeCacheSweepRule("unused", 1, 20));
    }

    [Fact]
    public async Task IdleUsers_AUsersOwnCopyGoesWhenNobodyReadsIt_ButTheSharedCopyIsLeftToTheUnusedRule()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await AddFieldAsync(cs, 7, 1, Ready, 20, lastReadHoursAgo: 100);
        await AddFieldAsync(cs, 7, 2, Ready, 20, lastReadHoursAgo: 1);
        await AddFieldAsync(cs, 0, 3, Ready, 20, lastReadHoursAgo: 100);

        var result = await Store(cs).SweepAsync(Rules(idle: 72));

        (await StateAsync(cs, 7, 1)).Should().BeNull();
        (await ValuesAsync(cs, 7, 1)).Should().Be(0);
        (await StateAsync(cs, 7, 2)).Should().NotBeNull();
        (await ValuesAsync(cs, 7, 2)).Should().Be(20);
        (await ValuesAsync(cs, 0, 3)).Should().Be(20);
        Rule(result, "idle-users").Fields.Should().Be(1);
    }

    [Fact]
    public async Task Orphans_TheCacheOfDeletedFieldsTablesAndAppsGoes_LiveOnesAndBuildsStay()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await SeedMetaAsync(cs);
        await AddFieldAsync(cs, 0, 1, Ready, 10);                          // live app, table and field
        await AddFieldAsync(cs, 0, 1, Ready, 10, table: 81);               // table 81 does not exist
        await AddFieldAsync(cs, 0, 2, Ready, 10, fieldId: 10);             // field 10 is deleted
        await AddFieldAsync(cs, 0, 1, Ready, 10, table: 82);               // table 82 belongs to a deleted app
        await AddFieldAsync(cs, 0, 2, Building, 10, table: 81);            // an orphan, but a build owns it right now

        var result = await Store(cs).SweepAsync(Rules(orphans: true));

        (await ValuesAsync(cs, 0, 1)).Should().Be(10);
        (await StateAsync(cs, 0, 1)).Should().NotBeNull();
        foreach (var (fid, table) in new[] { (1, 81L), (2, 80L), (1, 82L) })
        {
            (await StateAsync(cs, 0, fid, table)).Should().BeNull($"fid {fid} of table {table} is an orphan");
            (await ValuesAsync(cs, 0, fid, table)).Should().Be(0);
            (await BookkeepingAsync(cs, 0, fid, table)).Should().Be(0);
        }
        (await ValuesAsync(cs, 0, 2, table: 81)).Should().Be(10);
        Rule(result, "orphans").Should().Be(new RuntimeCacheSweepRule("orphans", 3, 30));
    }

    private static async Task<double> UsedGiBAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        return await conn.ExecuteScalarAsync<double>("SELECT CAST(SUM(used_page_count) * 8.0 / 1048576 AS float) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID('rt.RuntimeFieldValue')");
    }

    [Fact]
    public async Task Budget_TheLeastRecentlyReadFieldsGoFirst_UntilTheCacheIsUnderTheBudget()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await AddFieldAsync(cs, 0, 1, Ready, 2000, lastReadHoursAgo: 300);
        await AddFieldAsync(cs, 0, 2, Ready, 2000, lastReadHoursAgo: 200);
        await AddFieldAsync(cs, 0, 3, Ready, 2000, lastReadHoursAgo: 100);
        var used = await UsedGiBAsync(cs);

        var result = await Store(cs).SweepAsync(Rules(maxGiB: used * 0.5));   // half of it has to go: two of the three fields

        (await ValuesAsync(cs, 0, 1)).Should().Be(0);
        (await ValuesAsync(cs, 0, 2)).Should().Be(0);
        (await ValuesAsync(cs, 0, 3)).Should().Be(2000);
        (await StateAsync(cs, 0, 1)).Should().BeNull();
        Rule(result, "budget").Should().Be(new RuntimeCacheSweepRule("budget", 2, 4000));
        result.UsedGiB.Should().BeApproximately(used, 1e-6);
    }

    [Fact]
    public async Task Budget_AFieldReportsDoNotReadGoesBeforeAReadyOne_EvenWhenItWasTouchedMoreRecently()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await AddFieldAsync(cs, 0, 1, Ready, 2000, lastReadHoursAgo: 300);
        await AddFieldAsync(cs, 0, 2, Queued, 2000, lastReadHoursAgo: 1);
        var used = await UsedGiBAsync(cs);

        await Store(cs).SweepAsync(Rules(maxGiB: used * 0.6));   // one field has to go

        (await ValuesAsync(cs, 0, 2)).Should().Be(0);
        (await ValuesAsync(cs, 0, 1)).Should().Be(2000);
    }

    [Fact]
    public async Task UnderTheBudget_NothingIsRemoved()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await AddFieldAsync(cs, 0, 1, Ready, 500, lastReadHoursAgo: 300);

        var result = await Store(cs).SweepAsync(Rules(maxGiB: 50));

        (await ValuesAsync(cs, 0, 1)).Should().Be(500);
        result.OverBudget.Should().BeFalse();
        result.Rules.Should().BeEmpty();
    }

    [Fact]
    public async Task WithoutTheLastReadColumn_TheUsageRulesStayOff_ButStaleAndOrphansStillWork()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: false);
        await SeedMetaAsync(cs);
        await AddFieldAsync(cs, 0, 1, Ready, 20, lastReadColumn: false, builtHoursAgo: 24 * 100);   // looks unused, but nobody records reads yet
        await AddFieldAsync(cs, 7, 2, Ready, 20, lastReadColumn: false, builtHoursAgo: 24 * 100);
        await AddFieldAsync(cs, 0, 3, Queued, 20, lastReadColumn: false, modifiedHoursAgo: 72);
        await AddFieldAsync(cs, 0, 4, Ready, 20, lastReadColumn: false, table: 81);

        var result = await Store(cs).SweepAsync(Rules(stale: 24, unused: 14, idle: 72, orphans: true));

        (await ValuesAsync(cs, 0, 1)).Should().Be(20);
        (await ValuesAsync(cs, 7, 2)).Should().Be(20);
        (await ValuesAsync(cs, 0, 3)).Should().Be(0);
        (await StateAsync(cs, 0, 4, 81)).Should().BeNull();
        result.Rules.Select(r => r.Rule).Should().BeEquivalentTo("orphans", "stale");
    }

    [Fact]
    public async Task WhileAnotherSweepRuns_ThisOneSkipsItsRound_AndRunsAgainOnceTheOtherIsDone()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await AddFieldAsync(cs, 0, 1, Queued, 30, modifiedHoursAgo: 72);

        await using (var other = new SqlConnection(cs))   // another replica is sweeping: it holds the lock
        {
            await other.OpenAsync();
            (await other.ExecuteScalarAsync<int>("DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'rt.RuntimeCacheCleanup', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 0; SELECT @r;")).Should().BeGreaterThanOrEqualTo(0);

            var skipped = await Store(cs).SweepAsync(Rules(stale: 24));

            skipped.Rules.Should().BeEmpty();
            (await ValuesAsync(cs, 0, 1)).Should().Be(30);
        }

        var ran = await Store(cs).SweepAsync(Rules(stale: 24));   // the lock is gone with the other connection... and released by this sweep too
        Rule(ran, "stale").Rows.Should().Be(30);
        var again = await Store(cs).SweepAsync(Rules(stale: 24));
        again.Rules.Single(r => r.Rule == "stale").Rows.Should().Be(0);
    }

    [Fact]
    public async Task ADatabaseWithoutTheCacheTables_IsSkipped()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await using (var conn = new SqlConnection(cs))
            await conn.ExecuteAsync("DROP TABLE rt.RuntimeFieldValue");

        var result = await Store(cs).SweepAsync(Rules(stale: 24, orphans: true));

        result.Rules.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadingAReadyField_NotesLastReadOn_AtMostOncePerHour()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: true);
        await AddFieldAsync(cs, 0, 1, Ready, 5, lastReadHoursAgo: 24 * 40);
        var store = Store(cs);

        (await store.ReadyFieldsAsync(Table, userId: 5)).Should().ContainKey(1);
        var first = await LastReadAsync(cs);
        first.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5));

        await using (var conn = new SqlConnection(cs))   // a second report right away: no second write
            await conn.ExecuteAsync("UPDATE rt.RuntimeFieldCacheState SET LastReadOn = DATEADD(DAY, -40, SYSUTCDATETIME())");
        (await store.ReadyFieldsAsync(Table, userId: 5)).Should().ContainKey(1);
        (await LastReadAsync(cs)).Should().BeBefore(DateTime.UtcNow.AddDays(-39));
    }

    [Fact]
    public async Task ReadingAReadyField_WorksWithoutTheColumn_AndKeepsReturningTheField()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: false);
        await AddFieldAsync(cs, 0, 1, Ready, 5, lastReadColumn: false);
        var store = Store(cs);

        (await store.ReadyFieldsAsync(Table, userId: 5)).Should().ContainKey(1);
        (await store.ReadyFieldsAsync(Table, userId: 5)).Should().ContainKey(1);
    }

    private static async Task<DateTime> LastReadAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        return await conn.ExecuteScalarAsync<DateTime>("SELECT LastReadOn FROM rt.RuntimeFieldCacheState WHERE Fid = 1");
    }

    [Fact]
    public async Task Migration117_AddsTheColumn_StartsEveryExistingRowAsReadNow_AndCanRunAgain()
    {
        var cs = await _fixture.NewCleanupDatabaseAsync(lastReadColumn: false);
        await AddFieldAsync(cs, 0, 1, Ready, 3, lastReadColumn: false, builtHoursAgo: 24 * 90);
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();

        await RuntimeCacheSqlFixture.RunScriptAsync(conn, "117_runtime_field_cache_last_read.sql");
        var after = await conn.ExecuteScalarAsync<DateTime>("SELECT LastReadOn FROM rt.RuntimeFieldCacheState WHERE Fid = 1");
        after.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5));   // the grace period: not unused on the day of the deployment

        await RuntimeCacheSqlFixture.RunScriptAsync(conn, "117_runtime_field_cache_last_read.sql");   // nothing to do the second time
        (await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('rt.RuntimeFieldCacheState') AND name = 'LastReadOn'")).Should().Be(1);
    }
}
