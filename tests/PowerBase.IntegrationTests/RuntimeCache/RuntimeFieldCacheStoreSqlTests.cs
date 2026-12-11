using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.RuntimeCache;
using Testcontainers.MsSql;
using Xunit;

namespace PowerBase.IntegrationTests.RuntimeCache;

/// <summary>
/// A throwaway SQL Server for the runtime field cache store. Testcontainers by default; where Docker is not available,
/// POWERBASE_TEST_SQL_CONNECTION points at a THROWAWAY server (for example SQL Express or LocalDB) and uniquely named databases are
/// created there and dropped afterwards (same switch as ComputeSqlFixture and PowerBaseWebApplicationFactory).
/// </summary>
public sealed class RuntimeCacheSqlFixture : IAsyncLifetime
{
    private readonly string? _external = Environment.GetEnvironmentVariable("POWERBASE_TEST_SQL_CONNECTION");
    private MsSqlContainer? _container;
    private string _server = string.Empty;
    private readonly List<string> _databases = [];

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>A new database with the cache tables of tenant migration 105 and, with <paramref name="filteredIndexes"/>, migration 116.
    /// It also has data.t_80 (Id, f_1) for reading the cache through the report's stand-in subquery.</summary>
    public async Task<string> NewDatabaseAsync(bool filteredIndexes)
    {
        var connectionString = await CreateEmptyDatabaseAsync();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("EXEC('CREATE SCHEMA data');");
        await conn.ExecuteAsync("CREATE TABLE data.t_80 (Id BIGINT NOT NULL PRIMARY KEY, IsDeleted BIT NOT NULL DEFAULT 0, f_1 NVARCHAR(50) NULL);");
        await RunScriptAsync(conn, "105_create_runtime_field_cache.sql");
        if (filteredIndexes) await RunScriptAsync(conn, "116_runtime_field_cache_filtered_indexes.sql");
        return connectionString;
    }

    /// <summary>A new database with every cache table (migrations 105-108), a minimal meta.App / AppTable / AppField (what the orphan rule
    /// looks at) and, with <paramref name="lastReadColumn"/>, migration 117 (rt.RuntimeFieldCacheState.LastReadOn).</summary>
    public async Task<string> NewCleanupDatabaseAsync(bool lastReadColumn)
    {
        var connectionString = await CreateEmptyDatabaseAsync();
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("EXEC('CREATE SCHEMA data'); EXEC('CREATE SCHEMA meta');");
        await conn.ExecuteAsync("CREATE TABLE data.t_80 (Id BIGINT NOT NULL PRIMARY KEY, IsDeleted BIT NOT NULL DEFAULT 0, f_1 NVARCHAR(50) NULL);");
        await conn.ExecuteAsync("""
            CREATE TABLE meta.App (Id BIGINT NOT NULL PRIMARY KEY, IsDeleted BIT NOT NULL DEFAULT 0);
            CREATE TABLE meta.AppTable (Id BIGINT NOT NULL PRIMARY KEY, AppId BIGINT NOT NULL, IsDeleted BIT NOT NULL DEFAULT 0);
            CREATE TABLE meta.AppField (Id BIGINT NOT NULL PRIMARY KEY, IsDeleted BIT NOT NULL DEFAULT 0);
            """);
        foreach (var file in new[] { "105_create_runtime_field_cache.sql", "106_runtime_field_cache_outbox.sql", "107_runtime_field_build_ranges.sql", "108_runtime_cache_jobs.sql" })
            await RunScriptAsync(conn, file);
        if (lastReadColumn) await RunScriptAsync(conn, "117_runtime_field_cache_last_read.sql");
        return connectionString;
    }

    private async Task<string> CreateEmptyDatabaseAsync()
    {
        if (_server.Length == 0)
        {
            if (string.IsNullOrWhiteSpace(_external))
            {
                _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
                await _container.StartAsync();
                _server = _container.GetConnectionString();
            }
            else _server = _external;
        }

        var database = $"pbrtcache_{Guid.NewGuid():N}";
        await using (var master = new SqlConnection(_server))
        {
            await master.OpenAsync();
            await master.ExecuteAsync($"CREATE DATABASE [{database}]");
        }
        _databases.Add(database);
        return new SqlConnectionStringBuilder(_server) { InitialCatalog = database }.ToString();
    }

    public static async Task RunScriptAsync(SqlConnection conn, string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "database", "migrations", "tenant"))) dir = dir.Parent;
        if (dir == null) throw new InvalidOperationException("database/migrations/tenant not found above the test output folder.");
        var sql = await File.ReadAllTextAsync(Path.Combine(dir.FullName, "database", "migrations", "tenant", file));
        foreach (var batch in Regex.Split(sql, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await conn.ExecuteAsync(batch);
    }

    public async Task DisposeAsync()
    {
        if (_container != null)
        {
            await _container.DisposeAsync();
            return;
        }
        if (_databases.Count == 0) return;
        SqlConnection.ClearAllPools();
        await using var master = new SqlConnection(_external);
        await master.OpenAsync();
        foreach (var database in _databases)
            await master.ExecuteAsync($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
    }
}

/// <summary>
/// Phase 1 of the cache plan: the store writes no row for an empty value, a report still reads that record as NULL (the stand-in
/// subquery), and the three value indexes are filtered.
/// </summary>
public class RuntimeFieldCacheStoreSqlTests : IClassFixture<RuntimeCacheSqlFixture>
{
    private const long TableId = 80;
    private const int Fid = 14;
    private readonly RuntimeCacheSqlFixture _fixture;

    public RuntimeFieldCacheStoreSqlTests(RuntimeCacheSqlFixture fixture) => _fixture = fixture;

    private sealed class Factory(string connectionString) : ITenantConnectionFactory
    {
        public Task<SqlConnection> CreateAsync(CancellationToken ct = default) => Task.FromResult(new SqlConnection(connectionString));
    }

    private static RuntimeFieldCacheStore Store(string connectionString)
    {
        var context = Substitute.For<IQueryContext>();
        context.TenantId.Returns(1);
        return new RuntimeFieldCacheStore(new Factory(connectionString), context, Options.Create(new RuntimeCacheOptions { Enabled = true }));
    }

    private static async Task<List<long>> StoredRecordIdsAsync(string connectionString, int fid = Fid)
    {
        await using var conn = new SqlConnection(connectionString);
        return (await conn.QueryAsync<long>("SELECT RecordId FROM rt.RuntimeFieldValue WHERE CacheKey = 0 AND TableId = @TableId AND Fid = @fid ORDER BY RecordId",
            new { TableId, fid })).ToList();
    }

    private static RuntimeCacheValue Text(long id, string? text) => new(id, text, null, null);

    [Fact]
    public async Task Write_StoresOnlyValuesThatHoldSomething_ButTheProgressCountsEveryRecord()
    {
        var cs = await _fixture.NewDatabaseAsync(filteredIndexes: true);
        var store = Store(cs);
        (await store.TryStartAsync(0, TableId, Fid, fieldId: 9)).Should().BeTrue();

        await store.WriteAsync(0, TableId, Fid, [Text(1, "a"), Text(2, null), new(3, null, 0m, null), Text(4, null), new(5, null, null, new DateTime(2026, 12, 1))], done: 5);

        (await StoredRecordIdsAsync(cs)).Should().Equal(1, 3, 5);   // a zero is a value; only the empty ones (2, 4) are not stored
        await using var conn = new SqlConnection(cs);
        (await conn.ExecuteScalarAsync<int>("SELECT Done FROM rt.RuntimeFieldCacheState WHERE CacheKey = 0 AND TableId = @TableId AND Fid = @Fid", new { TableId, Fid })).Should().Be(5);
    }

    [Fact]
    public async Task Write_OnlyEmptyValues_StoresNothingAndStillRecordsTheProgress()
    {
        var cs = await _fixture.NewDatabaseAsync(filteredIndexes: true);
        var store = Store(cs);
        await store.TryStartAsync(0, TableId, Fid, fieldId: 9);

        await store.WriteAsync(0, TableId, Fid, [Text(1, null), Text(2, null)], done: 2);

        (await StoredRecordIdsAsync(cs)).Should().BeEmpty();
        await using var conn = new SqlConnection(cs);
        (await conn.ExecuteScalarAsync<int>("SELECT Done FROM rt.RuntimeFieldCacheState WHERE Fid = @Fid", new { Fid })).Should().Be(2);
    }

    [Fact]
    public async Task Replace_AValueThatBecomesEmpty_RemovesItsRow_AndANewValueIsInserted()
    {
        var cs = await _fixture.NewDatabaseAsync(filteredIndexes: true);
        var store = Store(cs);
        await store.TryStartAsync(0, TableId, Fid, fieldId: 9);
        await store.WriteAsync(0, TableId, Fid, [Text(1, "a"), Text(2, "b"), Text(3, "c")], done: 3);

        // 1 became empty, 2 changed, 3 was deleted (not in values), 4 is new.
        await store.ReplaceAsync(0, TableId, Fid, [1, 2, 3, 4], [Text(1, null), Text(2, "b2"), Text(4, "d")]);

        (await StoredRecordIdsAsync(cs)).Should().Equal(2, 4);
        await using var conn = new SqlConnection(cs);
        (await conn.ExecuteScalarAsync<string>("SELECT ValueText FROM rt.RuntimeFieldValue WHERE Fid = @Fid AND RecordId = 2", new { Fid })).Should().Be("b2");
    }

    [Fact]
    public async Task Replace_OnlyEmptyValues_RemovesTheRowsAndInsertsNothing()
    {
        var cs = await _fixture.NewDatabaseAsync(filteredIndexes: true);
        var store = Store(cs);
        await store.TryStartAsync(0, TableId, Fid, fieldId: 9);
        await store.WriteAsync(0, TableId, Fid, [Text(1, "a"), Text(2, "b")], done: 2);

        await store.ReplaceAsync(0, TableId, Fid, [1, 2], [Text(1, null), Text(2, null)]);

        (await StoredRecordIdsAsync(cs)).Should().BeEmpty();
    }

    [Fact]
    public async Task AMissingRow_ReadsAsNull_ThroughTheReportsStandInSubquery_LikeARowOfNulls()
    {
        var cs = await _fixture.NewDatabaseAsync(filteredIndexes: true);
        var store = Store(cs);
        await store.TryStartAsync(0, TableId, Fid, fieldId: 9);
        await using var conn = new SqlConnection(cs);
        await conn.ExecuteAsync("INSERT data.t_80 (Id) VALUES (1), (2), (3), (4)");
        await store.WriteAsync(0, TableId, Fid, [Text(1, "x"), Text(2, null), Text(3, "y"), Text(4, null)], done: 4);

        var field = new AppField
        {
            Id = 9, AppTableId = TableId, Fid = Fid, TypeCode = "Lookup", Name = "F14",
            Settings = System.Text.Json.JsonSerializer.Serialize(new { SourceTableId = 99, ReferenceFid = 6, SourceFid = 7, SourceTypeCode = "Text", ResultTypeCode = "Text" })
        };
        var read = RuntimeCacheValues.StandIn(field, cacheKey: 0)!.PhysicalColumnName!;

        var nulls = (await conn.QueryAsync<long>($"SELECT Id FROM data.t_80 WHERE {read} IS NULL ORDER BY Id")).ToList();
        var notEqual = (await conn.QueryAsync<long>($"SELECT Id FROM data.t_80 WHERE {read} <> @v ORDER BY Id", new { v = "x" })).ToList();
        var equal = (await conn.QueryAsync<long>($"SELECT Id FROM data.t_80 WHERE {read} = @v ORDER BY Id", new { v = "y" })).ToList();
        var groups = (await conn.QueryAsync<(string? Value, int Count)>($"SELECT c AS Value, COUNT(*) AS Count FROM (SELECT {read} AS c FROM data.t_80) q GROUP BY c ORDER BY c")).ToList();

        nulls.Should().Equal(2, 4);
        notEqual.Should().Equal(3);        // NULL <> 'x' is not true, in either form
        equal.Should().Equal(3);
        groups.Should().Equal([(null, 2), ("x", 1), ("y", 1)]);
    }

    // ── migration 116 ───────────────────────────────────────────────────────────────────────────────────

    private static readonly string[] ValueIndexes = ["IX_RuntimeFieldValue_Text", "IX_RuntimeFieldValue_Num", "IX_RuntimeFieldValue_Date"];

    private static async Task<Dictionary<string, (bool Filtered, string? Definition)>> IndexesAsync(SqlConnection conn) =>
        (await conn.QueryAsync<(string Name, bool Filtered, string? Definition)>(
            "SELECT name, has_filter, filter_definition FROM sys.indexes WHERE object_id = OBJECT_ID('rt.RuntimeFieldValue') AND name LIKE 'IX[_]RuntimeFieldValue[_]%'"))
        .ToDictionary(i => i.Name, i => (i.Filtered, i.Definition));

    [Fact]
    public async Task Migration116_MakesTheThreeValueIndexesFiltered_KeepsTheRows_AndCanRunAgain()
    {
        var cs = await _fixture.NewDatabaseAsync(filteredIndexes: false);
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            INSERT rt.RuntimeFieldValue (CacheKey, TableId, Fid, RecordId, ValueText, ValueNum) VALUES (0, 80, 14, 1, 'a', NULL), (0, 80, 14, 2, NULL, NULL), (0, 80, 15, 1, NULL, 5)
            """);
        (await IndexesAsync(conn)).Values.Should().OnlyContain(i => !i.Filtered, "migration 105 builds them full");

        await RuntimeCacheSqlFixture.RunScriptAsync(conn, "116_runtime_field_cache_filtered_indexes.sql");
        var indexes = await IndexesAsync(conn);

        indexes.Keys.Should().BeEquivalentTo(ValueIndexes);
        indexes["IX_RuntimeFieldValue_Text"].Definition.Should().Contain("ValueText] IS NOT NULL");
        indexes["IX_RuntimeFieldValue_Num"].Definition.Should().Contain("ValueNum] IS NOT NULL");
        indexes["IX_RuntimeFieldValue_Date"].Definition.Should().Contain("ValueDate] IS NOT NULL");
        indexes.Values.Should().OnlyContain(i => i.Filtered);
        (await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM rt.RuntimeFieldValue")).Should().Be(3);

        await RuntimeCacheSqlFixture.RunScriptAsync(conn, "116_runtime_field_cache_filtered_indexes.sql");   // nothing to do the second time
        (await IndexesAsync(conn)).Values.Should().OnlyContain(i => i.Filtered);
    }

    [Fact]
    public async Task Migration116_ABigTable_IsLeftAlone_UntilTheLimitIsRaised()
    {
        var cs = await _fixture.NewDatabaseAsync(filteredIndexes: false);
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        await conn.ExecuteAsync("INSERT rt.RuntimeFieldValue (CacheKey, TableId, Fid, RecordId, ValueText) VALUES (0, 80, 14, 1, 'a'), (0, 80, 14, 2, 'b'), (0, 80, 14, 3, 'c')");

        await conn.ExecuteAsync("EXEC sp_set_session_context N'RuntimeCacheIndexMaxRows', 2");   // the table holds 3 rows: over the limit
        await RuntimeCacheSqlFixture.RunScriptAsync(conn, "116_runtime_field_cache_filtered_indexes.sql");
        (await IndexesAsync(conn)).Values.Should().OnlyContain(i => !i.Filtered);

        await conn.ExecuteAsync("EXEC sp_set_session_context N'RuntimeCacheIndexMaxRows', 3");
        await RuntimeCacheSqlFixture.RunScriptAsync(conn, "116_runtime_field_cache_filtered_indexes.sql");
        (await IndexesAsync(conn)).Values.Should().OnlyContain(i => i.Filtered);
    }

    [Fact]
    public async Task Writes_WorkOnTheFilteredIndexes_ThroughBulkCopyAndInsert_AndAValueQueryUsesThem()
    {
        var cs = await _fixture.NewDatabaseAsync(filteredIndexes: true);
        var store = Store(cs);
        await store.TryStartAsync(0, TableId, Fid, fieldId: 9);
        var values = Enumerable.Range(1, 5000).Select(i => Text(i, i % 50 == 0 ? $"v{i % 7}" : null)).ToList();
        await store.WriteAsync(0, TableId, Fid, values, done: values.Count);   // the SqlBulkCopy path
        await store.ReplaceAsync(0, TableId, Fid, [50, 100], [Text(50, "changed")]);   // the DELETE + INSERT path

        await using var conn = new SqlConnection(cs);
        (await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM rt.RuntimeFieldValue")).Should().Be(99);   // 100 filled, one emptied (record 100)
        (await conn.ExecuteScalarAsync<string>("SELECT ValueText FROM rt.RuntimeFieldValue WHERE RecordId = 50")).Should().Be("changed");
        (await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM rt.RuntimeFieldValue WHERE CacheKey = 0 AND TableId = 80 AND Fid = 14 AND ValueText = @v", new { v = "changed" })).Should().Be(1);
    }
}
