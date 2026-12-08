using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Repositories;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// Step 3 of the result-cache work, the write sites: a metadata write that knows its table, tables or app says so (so the cached report
/// answers that read other tables and apps keep their keys), one that does not stays an ordinary write that drops every answer of the tenant.
/// A site that wrongly stays unscoped only costs cache hits; one that is wrongly scoped would leave a stale answer, so each scope below is
/// what the write really touches.
/// </summary>
public class ScopedWriteSiteTests
{
    private const long Tenant = 45;

    private sealed record Call(string Group, long[] Tables, long[] Apps, bool InTransaction)
    {
        public bool IsScoped => Tables.Length + Apps.Length > 0;
    }

    private sealed class Recording : IMetadataCache
    {
        public readonly List<Call> Calls = [];

        public Task<T> GetOrAddAsync<T>(long tenantId, string group, string key, Func<Task<T>> factory) where T : class => factory();
        public void Invalidate(long tenantId, string group, bool inTransaction = false) => Calls.Add(new Call(group, [], [], inTransaction));

        public void Invalidate(long tenantId, string group, CacheScope scope, bool inTransaction = false) =>
            Calls.Add(new Call(group, scope.TableIds?.ToArray() ?? [], scope.AppIds?.ToArray() ?? [], inTransaction));

        public void FlushTenant(long tenantId) { }
    }

    private static IQueryContext Context()
    {
        var ctx = Substitute.For<IQueryContext>();
        ctx.TenantId.Returns(Tenant);
        ctx.UserId.Returns(3L);
        return ctx;
    }

    private static ITenantConnectionFactory NoDatabase()
    {
        var f = Substitute.For<ITenantConnectionFactory>();
        f.CreateAsync(Arg.Any<CancellationToken>()).Returns<Task<SqlConnection>>(_ => throw new InvalidOperationException("no database"));
        return f;
    }

    private sealed class RealTenant(string cs) : ITenantConnectionFactory
    {
        public Task<SqlConnection> CreateAsync(CancellationToken ct = default) => Task.FromResult(new SqlConnection(cs));
    }

    /// <summary>The write drops its cache groups first and then fails (there is no usable database), as the other write-site tests do.</summary>
    private static async Task<Recording> Written(Func<Recording, Task> write)
    {
        var cache = new Recording();
        try { await write(cache); } catch (Exception) { /* the statement itself is not what is tested */ }
        return cache;
    }

    private static void ScopedTo(Recording cache, string group, long[]? tables = null, long[]? apps = null) =>
        cache.Calls.Should().Contain(c => c.Group == group && c.Tables.SequenceEqual(tables ?? Array.Empty<long>()) && c.Apps.SequenceEqual(apps ?? Array.Empty<long>()),
            "{0} must be scoped to tables [{1}] apps [{2}]; calls were: {3}", group, string.Join(",", tables ?? []), string.Join(",", apps ?? []),
            string.Join("; ", cache.Calls.Select(c => $"{c.Group}(t:{string.Join(",", c.Tables)} a:{string.Join(",", c.Apps)})")));

    private static void Unscoped(Recording cache, string group) =>
        cache.Calls.Should().Contain(c => c.Group == group && !c.IsScoped, "{0} must stay an ordinary write", group);

    // ---- fields ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_field_write_that_names_its_table_scopes_Fields_Relationships_and_Access_to_it_and_leaves_Forms_ordinary()
    {
        var cache = await Written(c => new AppFieldRepository(NoDatabase(), Context(), c).DeleteAsync(Guid.NewGuid(), 7));

        ScopedTo(cache, MetadataCacheGroups.Fields, tables: [7]);
        ScopedTo(cache, MetadataCacheGroups.Relationships, tables: [7]);
        ScopedTo(cache, MetadataCacheGroups.Access, tables: [7]);
        Unscoped(cache, MetadataCacheGroups.Forms);   // the record picker reads it and is keyed on the form's table, not the table it reads
    }

    [Fact]
    public async Task Creating_a_field_is_scoped_to_the_fields_table()
    {
        var cache = await Written(c => new AppFieldRepository(NoDatabase(), Context(), c).CreateAsync(new AppField { AppTableId = 12 }));

        ScopedTo(cache, MetadataCacheGroups.Fields, tables: [12]);
        ScopedTo(cache, MetadataCacheGroups.Access, tables: [12]);
    }

    [Fact]
    public async Task A_field_write_that_cannot_name_a_table_is_an_ordinary_write()
    {
        var cache = await Written(c => new AppFieldRepository(NoDatabase(), Context(), c).CreateAsync(new AppField { AppTableId = 0 }));

        foreach (var group in new[] { MetadataCacheGroups.Fields, MetadataCacheGroups.Relationships, MetadataCacheGroups.Access, MetadataCacheGroups.Forms })
            Unscoped(cache, group);
    }

    [Fact]
    public async Task Shared_values_are_read_across_tables_so_that_write_stays_ordinary()
    {
        var cache = await Written(c => new AppFieldRepository(NoDatabase(), Context(), c).SetSharedValuesAsync(4, true));

        foreach (var group in new[] { MetadataCacheGroups.Fields, MetadataCacheGroups.Relationships, MetadataCacheGroups.Access, MetadataCacheGroups.Forms })
            Unscoped(cache, group);
    }

    [Fact]
    public async Task A_write_in_a_transaction_keeps_its_transaction_flag_with_its_scope()
    {
        var cache = await Written(c => new AppFieldRepository(NoDatabase(), Context(), c).EnsureSearchSlotsAsync(9));

        cache.Calls.Should().Contain(c => c.Group == MetadataCacheGroups.Fields && c.Tables.SequenceEqual(new long[] { 9 }) && c.InTransaction);
    }

    // ---- tables ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_table_write_that_names_its_table_scopes_Tables_Relationships_and_Access_to_it()
    {
        var cache = await Written(c => new AppTableRepository(NoDatabase(), Context(), c).SetKeyFieldAsync(9, 3));

        ScopedTo(cache, MetadataCacheGroups.Tables, tables: [9]);
        ScopedTo(cache, MetadataCacheGroups.Relationships, tables: [9]);
        ScopedTo(cache, MetadataCacheGroups.Access, tables: [9]);
        Unscoped(cache, MetadataCacheGroups.Forms);
    }

    [Fact]
    public async Task Creating_a_table_is_an_ordinary_write_because_its_id_is_not_known_before_the_insert()
    {
        var cache = await Written(c => new AppTableRepository(NoDatabase(), Context(), c).CreateAsync(new AppTable { AppId = 1, Name = "T" }));

        foreach (var group in new[] { MetadataCacheGroups.Tables, MetadataCacheGroups.Relationships, MetadataCacheGroups.Access, MetadataCacheGroups.Forms })
            Unscoped(cache, group);
    }

    // ---- relationships --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_relationship_write_is_scoped_to_both_its_tables()
    {
        var cache = await Written(c => new RelationshipRepository(NoDatabase(), Context(), c)
            .CreateAsync(new Relationship { ParentTableId = 3, ChildTableId = 4 }));

        ScopedTo(cache, MetadataCacheGroups.Relationships, tables: [3, 4]);
    }

    // ---- apps and variables ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_variable_write_is_scoped_to_its_app()
    {
        foreach (var write in new Func<AppVariableRepository, Task>[]
                 {
                     r => r.CreateAsync(new AppVariable { AppId = 5, Name = "n", Value = "v" }),
                     r => r.UpdateAsync(5, Guid.NewGuid(), "n", "v", null),
                     r => r.DeleteAsync(5, Guid.NewGuid()),
                 })
        {
            var cache = await Written(c => write(new AppVariableRepository(NoDatabase(), Context(), c)));
            ScopedTo(cache, MetadataCacheGroups.Variables, apps: [5]);
        }
    }

    [Fact]
    public async Task An_app_write_that_names_its_app_is_scoped_to_it_and_creating_an_app_is_ordinary()
    {
        AppRepository Repo(Recording c) => new(NoDatabase(), Context(), new ConfigurationBuilder().Build(), Substitute.For<IEncryptionService>(), c);

        ScopedTo(await Written(c => Repo(c).SetDefaultRoleAsync(2, 6)), MetadataCacheGroups.Apps, apps: [2]);
        Unscoped(await Written(c => Repo(c).CreateAsync(new App { Name = "A" })), MetadataCacheGroups.Apps);
    }

    // ---- writes that are given only an id: the table or app is read first (needs a database) -----------------------------------

    [Fact]
    public async Task On_a_real_database_a_write_given_only_an_id_finds_its_table_or_app()
    {
        var server = Environment.GetEnvironmentVariable("POWERBASE_TEST_SQL_CONNECTION");
        if (string.IsNullOrWhiteSpace(server)) return;

        var dbName = "PbScopedWrites_" + Guid.NewGuid().ToString("N")[..8];
        await using (var master = new SqlConnection(server)) await master.ExecuteAsync($"CREATE DATABASE [{dbName}]");
        var cs = new SqlConnectionStringBuilder(server) { InitialCatalog = dbName }.ConnectionString;
        try
        {
            var tablePublicId = Guid.NewGuid();
            var appPublicId = Guid.NewGuid();
            await using (var db = new SqlConnection(cs))
            {
                // Only what the scope lookups read: the statements that follow them fail, which is all these tests need.
                await db.ExecuteAsync("""
                    EXEC('CREATE SCHEMA meta');
                    EXEC('CREATE TABLE meta.AppField (Id BIGINT NOT NULL PRIMARY KEY, AppTableId BIGINT NOT NULL)');
                    EXEC('CREATE TABLE meta.AppTable (Id BIGINT NOT NULL PRIMARY KEY, PublicId UNIQUEIDENTIFIER NOT NULL, AppId BIGINT NOT NULL, IsDeleted BIT NOT NULL DEFAULT 0)');
                    EXEC('CREATE TABLE meta.App (Id BIGINT NOT NULL PRIMARY KEY, PublicId UNIQUEIDENTIFIER NOT NULL, IsDeleted BIT NOT NULL DEFAULT 0)');
                    INSERT meta.AppField (Id, AppTableId) VALUES (31, 7);
                    """);
                await db.ExecuteAsync("INSERT meta.AppTable (Id, PublicId, AppId) VALUES (7, @tablePublicId, 2); INSERT meta.App (Id, PublicId) VALUES (2, @appPublicId)",
                    new { tablePublicId, appPublicId });
            }
            var factory = new RealTenant(cs);

            // a field given by id: its table
            var fieldWrite = await Written(c => new AppFieldRepository(factory, Context(), c).UpdateSettingsAsync(31, "{}"));
            ScopedTo(fieldWrite, MetadataCacheGroups.Fields, tables: [7]);
            ScopedTo(fieldWrite, MetadataCacheGroups.Access, tables: [7]);

            // a field that does not exist: an ordinary write
            Unscoped(await Written(c => new AppFieldRepository(factory, Context(), c).UpdateSettingsAsync(99, "{}")), MetadataCacheGroups.Fields);

            // a table given by public id (and a missing one)
            var tableWrite = await Written(c => new AppTableRepository(factory, Context(), c).UpdateCustomDataRuleAsync(tablePublicId, null, false));
            ScopedTo(tableWrite, MetadataCacheGroups.Tables, tables: [7]);
            ScopedTo(tableWrite, MetadataCacheGroups.Access, tables: [7]);
            Unscoped(await Written(c => new AppTableRepository(factory, Context(), c).UpdateCustomDataRuleAsync(Guid.NewGuid(), null, false)), MetadataCacheGroups.Tables);

            // an app given by public id: the app time zone, the write that matters most for the answers
            var appWrite = await Written(c => new AppRepository(factory, Context(), new ConfigurationBuilder().Build(), Substitute.For<IEncryptionService>(), c)
                .UpdateTimeZoneAsync(appPublicId, "America/New_York"));
            ScopedTo(appWrite, MetadataCacheGroups.Apps, apps: [2]);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(server);
            await master.ExecuteAsync($"ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{dbName}]");
        }
    }
}
