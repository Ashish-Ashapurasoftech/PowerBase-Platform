using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Apps.Permissions;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Repositories;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// The permission reads of the role / table-scope / UI-settings work (Roles > Advanced Permissions, scoped role permissions) go through
/// the metadata cache (Redis L2 when configured) instead of straight to SQL: each read uses the expected Access / Ids key, the rules
/// evaluated from the cached lists give the answers the SQL used to give, "none" answers are cached (the cache stores no null), the one
/// write that did not drop Access now does, and every newly cached type survives the L2's JSON round trip.
/// </summary>
public class PermissionRedisCacheTests
{
    private const long Tenant = 7;
    private const long User = 3;

    /// <summary>Answers a read from <see cref="Answers"/> by key (an unexpected key fails the test: no read may slip past unnoticed) and
    /// records every read and invalidation. Never calls the factory, so a read answered here never reaches the database.</summary>
    private sealed class KeyedCache : IMetadataCache
    {
        public readonly Dictionary<string, object> Answers = new();
        public readonly ConcurrentQueue<(long Tenant, string Group, string Key)> Reads = new();
        public readonly ConcurrentQueue<(long Tenant, string Group, bool InTransaction)> Invalidations = new();
        public Func<string, object>? Fallback;

        public Task<T> GetOrAddAsync<T>(long tenantId, string group, string key, Func<Task<T>> factory) where T : class
        {
            Reads.Enqueue((tenantId, group, key));
            if (Answers.TryGetValue(key, out var answer)) return Task.FromResult((T)answer);
            if (Fallback is not null) return Task.FromResult((T)Fallback(key));
            throw new InvalidOperationException($"Unexpected cache read '{key}'");
        }

        public void Invalidate(long tenantId, string group, bool inTransaction = false) => Invalidations.Enqueue((tenantId, group, inTransaction));
        public void FlushTenant(long tenantId) { }

        public IEnumerable<string> Keys => Reads.Select(r => r.Key).OrderBy(k => k);
    }

    private static IQueryContext Context()
    {
        var ctx = Substitute.For<IQueryContext>();
        ctx.TenantId.Returns(Tenant);
        ctx.UserId.Returns(User);
        return ctx;
    }

    /// <summary>A database that must not be reached: a read answered by the cache never gets here, a write gets here only after it
    /// dropped its cache group.</summary>
    private static ITenantConnectionFactory NoTenantDb()
    {
        var f = Substitute.For<ITenantConnectionFactory>();
        f.CreateAsync(Arg.Any<CancellationToken>()).Returns<Task<SqlConnection>>(_ => throw new InvalidOperationException("no database"));
        return f;
    }

    private static AppRolePermissionRepository PermRepo(KeyedCache cache) => new(NoTenantDb(), Context(), cache);

    private static void Role(KeyedCache cache, long roleId, string[] codes, params RoleExclusion[] exclusions)
    {
        cache.Answers[$"rolecodes:{roleId}"] = (IReadOnlyList<string>)codes.ToList();
        cache.Answers[$"roleexcl:{roleId}"] = (IReadOnlyList<RoleExclusion>)exclusions.ToList();
    }

    private static RoleExclusion Excl(string code, long tableId, bool tableDeleted = false) => new(code, tableId, Guid.NewGuid(), tableDeleted);

    // ── HasTablePermissionAsync: the old SQL rule, evaluated from the cached per-role lists ─────────────────────────

    [Fact]
    public async Task HasTablePermission_RoleHoldsTheCode_AndDoesNotExcludeTheTable_IsTrue()
    {
        var cache = new KeyedCache();
        Role(cache, 1, ["fields:update", "tables:read"]);

        (await PermRepo(cache).HasTablePermissionAsync([1], "fields:update", 40)).Should().BeTrue();

        cache.Reads.Should().OnlyContain(r => r.Tenant == Tenant && r.Group == MetadataCacheGroups.Access);
        cache.Keys.Should().Equal("rolecodes:1", "roleexcl:1");
    }

    [Fact]
    public async Task HasTablePermission_RoleExcludesTheTable_IsFalse()
    {
        var cache = new KeyedCache();
        Role(cache, 1, ["fields:update"], Excl("fields:update", 40));

        (await PermRepo(cache).HasTablePermissionAsync([1], "fields:update", 40)).Should().BeFalse();
    }

    [Fact]
    public async Task HasTablePermission_AnExclusionOfAnotherTableOrAnotherCode_DoesNotBlock()
    {
        var cache = new KeyedCache();
        Role(cache, 1, ["fields:update", "fields:create"], Excl("fields:update", 41), Excl("fields:create", 40));

        (await PermRepo(cache).HasTablePermissionAsync([1], "fields:update", 40)).Should().BeTrue();
    }

    [Fact]
    public async Task HasTablePermission_RoleLacksTheCode_IsFalse()
    {
        var cache = new KeyedCache();
        Role(cache, 1, ["tables:read"]);

        (await PermRepo(cache).HasTablePermissionAsync([1], "fields:update", 40)).Should().BeFalse();
    }

    [Fact]
    public async Task HasTablePermission_SeveralRoles_GrantsAddUp()
    {
        var cache = new KeyedCache();
        Role(cache, 1, ["fields:update"], Excl("fields:update", 40));   // excludes the table
        Role(cache, 2, ["fields:update"]);                              // holds it everywhere

        (await PermRepo(cache).HasTablePermissionAsync([1, 2], "fields:update", 40)).Should().BeTrue();
        cache.Keys.Should().Equal("rolecodes:1", "rolecodes:2", "roleexcl:1", "roleexcl:2");
    }

    [Fact]
    public async Task HasTablePermission_AnExclusionOfADeletedTable_StillExcludes_AsTheSqlDid()
    {
        var cache = new KeyedCache();
        Role(cache, 1, ["fields:update"], Excl("fields:update", 40, tableDeleted: true));

        (await PermRepo(cache).HasTablePermissionAsync([1], "fields:update", 40)).Should().BeFalse();
    }

    [Fact]
    public async Task HasTablePermission_CodesCompareCaseInsensitively_AsTheSqlColumnDid()
    {
        var cache = new KeyedCache();
        Role(cache, 1, ["Fields:Update"], Excl("FIELDS:UPDATE", 41));

        (await PermRepo(cache).HasTablePermissionAsync([1], "fields:update", 40)).Should().BeTrue();
        (await PermRepo(cache).HasTablePermissionAsync([1], "fields:update", 41)).Should().BeFalse();
    }

    [Fact]
    public async Task HasTablePermission_NoRoles_IsFalse_WithoutAnyRead()
    {
        var cache = new KeyedCache();
        (await PermRepo(cache).HasTablePermissionAsync([], "fields:update", 40)).Should().BeFalse();
        cache.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task HasTablePermission_ADuplicatedRoleId_IsReadOnce()
    {
        var cache = new KeyedCache();
        Role(cache, 1, ["fields:update"]);

        (await PermRepo(cache).HasTablePermissionAsync([1, 1], "fields:update", 40)).Should().BeTrue();
        cache.Keys.Should().Equal("rolecodes:1", "roleexcl:1");
    }

    // ── The two listings built from the same per-role entries ───────────────────────────────────────────────────────

    [Fact]
    public async Task GetTableExclusions_LeavesOutDeletedTables_AndCarriesTheRoleId()
    {
        var live = Guid.NewGuid();
        var cache = new KeyedCache();
        Role(cache, 1, ["fields:update"], new RoleExclusion("fields:update", 40, live, false), Excl("fields:update", 41, tableDeleted: true));
        Role(cache, 2, ["forms:update"], new RoleExclusion("forms:update", 40, live, false));

        var rows = await PermRepo(cache).GetTableExclusionsAsync([1, 2, 2]);

        rows.Should().BeEquivalentTo(new[]
        {
            new RoleTableExclusionRow(1, "fields:update", 40, live),
            new RoleTableExclusionRow(2, "forms:update", 40, live),
        });
        cache.Keys.Should().Equal("roleexcl:1", "roleexcl:2");
    }

    [Fact]
    public async Task GetRoleCodes_ReturnsOneRowPerRoleAndCode_FromThePerRoleEntries()
    {
        var cache = new KeyedCache();
        Role(cache, 1, ["a", "b"]);
        Role(cache, 2, ["b"]);

        var rows = await PermRepo(cache).GetRoleCodesAsync([1, 2]);

        rows.Should().BeEquivalentTo(new[] { new RolePermissionCodeRow(1, "a"), new RolePermissionCodeRow(1, "b"), new RolePermissionCodeRow(2, "b") });
        cache.Keys.Should().Equal("rolecodes:1", "rolecodes:2");
    }

    [Fact]
    public async Task ExclusionsAndCodes_ForNoRoles_AreEmpty_WithoutAnyRead()
    {
        var cache = new KeyedCache();
        (await PermRepo(cache).GetTableExclusionsAsync([])).Should().BeEmpty();
        (await PermRepo(cache).GetRoleCodesAsync([])).Should().BeEmpty();
        cache.Reads.Should().BeEmpty();
    }

    // ── Plain reads answered from the Access group, each caller getting its own list ─────────────────────────────

    [Fact]
    public async Task ListAppTables_AndFieldPermissionRows_AreAnsweredFromTheAccessGroup_AsCopies()
    {
        var tables = new List<AppTableRef> { new(1, Guid.NewGuid(), "Orders") };
        var fields = new List<FieldPermissionRow> { new(Guid.NewGuid(), "Total", "View") };
        var cache = new KeyedCache();
        cache.Answers["apptables:5"] = (IReadOnlyList<AppTableRef>)tables;
        cache.Answers["fieldpermrows:9:4"] = (IReadOnlyList<FieldPermissionRow>)fields;

        var gotTables = await PermRepo(cache).ListAppTablesAsync(5);
        var gotFields = await PermRepo(cache).GetFieldPermissionsAsync(9, 4);

        gotTables.Should().BeEquivalentTo(tables);
        gotFields.Should().BeEquivalentTo(fields);
        gotTables.Should().NotBeSameAs(tables);
        gotFields.Should().NotBeSameAs(fields);
        cache.Reads.Should().OnlyContain(r => r.Tenant == Tenant && r.Group == MetadataCacheGroups.Access);
    }

    // ── "None" answers are cached: the cache stores nothing for a null, so the value is wrapped ──────────────────

    [Fact]
    public async Task RecordFilters_NoRulesRow_IsAnsweredFromTheCache_UnderTheNewKeys()
    {
        var cache = new KeyedCache { Fallback = _ => new CachedValue<AppRoleRecordFilter?>(null) };
        var repo = PermRepo(cache);

        (await repo.GetRecordFilterAsync(9, 4)).Should().BeNull();
        (await repo.GetModifyRecordFilterAsync(9, 4)).Should().BeNull();

        cache.Reads.Select(r => (r.Group, r.Key)).Should().Equal(
            (MetadataCacheGroups.Access, "recordfilter2:View:9:4"), (MetadataCacheGroups.Access, "recordfilter2:Modify:9:4"));
    }

    [Fact]
    public async Task RecordFilters_ARow_IsHandedOutAsACopy()
    {
        var stored = new AppRoleRecordFilter { Id = 5, AppRoleId = 9, AppTableId = 4, Conjunction = "AND", FilterJson = """{"logic":"and"}""", Kind = "Modify" };
        var cache = new KeyedCache { Fallback = _ => new CachedValue<AppRoleRecordFilter?>(stored) };

        var got = await PermRepo(cache).GetModifyRecordFilterAsync(9, 4);

        got.Should().NotBeSameAs(stored);
        got.Should().BeEquivalentTo(stored);
    }

    [Fact]
    public async Task TablePermission_NoRow_IsAnsweredFromTheCache_UnderTheNewKey()
    {
        var cache = new KeyedCache { Fallback = _ => new CachedValue<AppRoleTablePermission?>(null) };

        (await PermRepo(cache).GetTablePermissionAsync(9, 4)).Should().BeNull();
        cache.Reads.Should().ContainSingle().Which.Should().Be((Tenant, MetadataCacheGroups.Access, "tableperm2:9:4"));
    }

    [Fact]
    public async Task TablePermission_ARow_IsHandedOutAsACopy()
    {
        var stored = AppRoleTablePermission.Default(9, 4);
        var cache = new KeyedCache { Fallback = _ => new CachedValue<AppRoleTablePermission?>(stored) };

        var got = await PermRepo(cache).GetTablePermissionAsync(9, 4);

        got.Should().NotBeSameAs(stored);
        got.Should().BeEquivalentTo(stored);
    }

    [Fact]
    public async Task GetByAppAndUser_AGroupOnlyMember_HasNoRow_AndThatIsCachedToo()
    {
        var cache = new KeyedCache { Fallback = _ => new CachedValue<AppUser?>(null) };

        (await new AppUserRepository(NoTenantDb(), Context(), cache).GetByAppAndUserAsync(5, User)).Should().BeNull();
        cache.Reads.Should().ContainSingle().Which.Should().Be((Tenant, MetadataCacheGroups.Access, "appuser2:5:3"));
    }

    [Fact]
    public async Task GetUserRolePublicId_IsAnsweredFromTheAccessGroup_AlsoWhenTheUserHasNoRole()
    {
        var role = Guid.NewGuid();
        var cache = new KeyedCache { Fallback = _ => new CachedValue<Guid?>(role) };
        var repo = new AppUserRepository(NoTenantDb(), Context(), cache);

        (await repo.GetUserRolePublicIdAsync(5, User)).Should().Be(role);
        cache.Answers["rolepublicid:5:3"] = new CachedValue<Guid?>(null);
        (await repo.GetUserRolePublicIdAsync(5, User)).Should().BeNull();

        cache.Reads.Should().OnlyContain(r => r.Tenant == Tenant && r.Group == MetadataCacheGroups.Access && r.Key == "rolepublicid:5:3");
    }

    [Fact]
    public async Task NullIsNeverCached_ButAWrappedNullIs()
    {
        // Why the wrappers above exist: this is the cache's own rule, in both tiers.
        var cache = new MetadataCache(new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new MetadataCacheOptions { UseInMemoryCache = true, SharedVersions = false, TransactionQuarantineSeconds = 0, WriteQuarantineSeconds = 0 }),
            NullLogger<MetadataCache>.Instance);
        var bare = 0;
        var wrapped = 0;

        for (var i = 0; i < 3; i++)
        {
            (await cache.GetOrAddAsync<AppRoleRecordFilter?>(Tenant, MetadataCacheGroups.Access, "bare", () => { bare++; return Task.FromResult<AppRoleRecordFilter?>(null); })).Should().BeNull();
            (await cache.GetOrAddAsync(Tenant, MetadataCacheGroups.Access, "wrapped", () => { wrapped++; return Task.FromResult(new CachedValue<AppRoleRecordFilter?>(null)); })).Value.Should().BeNull();
        }

        bare.Should().Be(3);
        wrapped.Should().Be(1);
    }

    // ── AppRoleRepository ───────────────────────────────────────────────────────────────────────────────────────────

    private static AppRoleRepository RoleRepo(KeyedCache cache) => new(NoTenantDb(), Context(), cache);

    [Fact]
    public async Task GetByPublicId_IsAnsweredFromTheAccessGroup_AsACopy()
    {
        var publicId = Guid.NewGuid();
        var stored = new AppRole { Id = 4, PublicId = publicId, AppId = 5, Name = "Editor", Rank = 2, IsDisabled = true };
        var cache = new KeyedCache();
        cache.Answers[$"role:{publicId}"] = stored;

        var got = await RoleRepo(cache).GetByPublicIdAsync(publicId);

        got.Should().NotBeSameAs(stored);
        got.Should().BeEquivalentTo(stored);
        cache.Reads.Should().ContainSingle().Which.Should().Be((Tenant, MetadataCacheGroups.Access, $"role:{publicId}"));
    }

    [Fact]
    public async Task ListDetailsAndManageableRoles_AreAnsweredFromTheAccessGroup_AsCopies()
    {
        var other = Guid.NewGuid();
        var details = new List<AppRoleDetail> { new(4, Guid.NewGuid(), 5, "Editor", true, false, ["tables:read"], "Manual", 2, [other], null, false) };
        var manageable = new List<Guid> { other };
        var cache = new KeyedCache();
        cache.Answers["roledetails:5"] = (IReadOnlyList<AppRoleDetail>)details;
        cache.Answers["manageable:4"] = (IReadOnlyList<Guid>)manageable;

        var gotDetails = await RoleRepo(cache).ListDetailsByAppIdAsync(5);
        var gotManageable = await RoleRepo(cache).GetManageableRolePublicIdsAsync(4);

        gotDetails.Should().BeEquivalentTo(details);
        gotDetails.Should().NotBeSameAs(details);
        gotManageable.Should().Equal(manageable);
        gotManageable.Should().NotBeSameAs(manageable);
    }

    [Fact]
    public async Task UiSettings_AreReadPerRole_AndRolesWithoutSettingsAreLeftOut()
    {
        var cache = new KeyedCache();
        cache.Answers["uisettings:1"] = new CachedValue<string?>("""{"hideTables":[]}""");
        cache.Answers["uisettings:2"] = new CachedValue<string?>(null);

        var all = await RoleRepo(cache).GetUiSettingsJsonsAsync([1, 2, 2]);
        var one = await RoleRepo(cache).GetUiSettingsJsonAsync(2);

        all.Should().BeEquivalentTo(new Dictionary<long, string> { [1] = """{"hideTables":[]}""" });
        one.Should().BeNull();
        cache.Reads.Should().OnlyContain(r => r.Tenant == Tenant && r.Group == MetadataCacheGroups.Access);
        cache.Reads.Select(r => r.Key).Should().Equal("uisettings:1", "uisettings:2", "uisettings:2");
    }

    [Fact]
    public async Task SavingUiSettings_DropsAccess_BeforeTheDatabase()
    {
        // It was the one write to meta.AppRole that did not: the cached settings would have outlived the save for up to 24 h.
        var cache = new KeyedCache();
        await FluentActions.Awaiting(() => RoleRepo(cache).SetUiSettingsJsonAsync(4, """{"hideTables":[]}"""))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("no database");

        cache.Invalidations.Should().Contain(i => i.Tenant == Tenant && i.Group == MetadataCacheGroups.Access);
    }

    // ── Table of a report / form, asked by the table-scoped permission check ────────────────────────────────────────

    [Fact]
    public async Task ReportAndFormTableIds_AreAnsweredFromTheIdsGroup()
    {
        var report = Guid.NewGuid();
        var cache = new KeyedCache();
        cache.Answers[$"reporttable:{report}"] = new CachedId(40);
        cache.Answers["formtable:12"] = new CachedId(41);

        (await new ReportRepository(NoTenantDb(), Context(), cache).GetAppTableIdByPublicIdAsync(report)).Should().Be(40);
        (await new FormRepository(NoTenantDb(), Context(), cache).GetTableIdByFormIdAsync(12)).Should().Be(41);
        cache.Reads.Should().OnlyContain(r => r.Tenant == Tenant && r.Group == MetadataCacheGroups.Ids);
    }

    [Fact]
    public async Task ReportAndFormTableIds_AMissingOne_AnswersNull_AsBefore()
    {
        // The cache lets the factory's NotFoundException through and stores nothing; the repositories turn it into the null they always returned.
        var cache = new KeyedCache { Fallback = key => throw new NotFoundException("X", key) };

        (await new ReportRepository(NoTenantDb(), Context(), cache).GetAppTableIdByPublicIdAsync(Guid.NewGuid())).Should().BeNull();
        (await new FormRepository(NoTenantDb(), Context(), cache).GetTableIdByFormIdAsync(12)).Should().BeNull();
    }

    // ── Report visibility (role-scoped reports) ────────────────────────────────────────────────────────────────────

    private static ReportRepository ReportRepo(KeyedCache cache) => new(NoTenantDb(), Context(), cache);

    [Fact]
    public async Task VisibleReport_IsPerUser_AndAnswersACopy()
    {
        var id = Guid.NewGuid();
        var stored = new Report { Id = 11, PublicId = id, AppTableId = 4, Name = "Open orders", Visibility = "SpecificRoles" };
        var cache = new KeyedCache();
        cache.Answers[$"visiblereport2:{id}:u{User}"] = new CachedValue<Report?>(stored);

        var report = await ReportRepo(cache).GetVisibleReportAsync(id);

        report.Should().NotBeNull();
        report.Should().NotBeSameAs(stored);
        report!.Name = "changed by the caller";
        stored.Name.Should().Be("Open orders");
        cache.Reads.Should().ContainSingle().Which.Should().Be((Tenant, MetadataCacheGroups.Access, $"visiblereport2:{id}:u{User}"));
    }

    [Fact]
    public async Task VisibleReport_AReportTheUserMayNotSee_IsCachedToo()
    {
        // The wrapped "no" is what keeps a hidden report from reaching SQL on every request (the cache stores no bare null).
        var id = Guid.NewGuid();
        var cache = new KeyedCache();
        cache.Answers[$"visiblereport2:{id}:u{User}"] = new CachedValue<Report?>(null);

        (await ReportRepo(cache).GetVisibleReportAsync(id)).Should().BeNull();
        cache.Reads.Should().ContainSingle().Which.Group.Should().Be(MetadataCacheGroups.Access);
    }

    [Fact]
    public async Task FirstVisibleReport_IsPerUserAndTable_AndNoneIsCachedToo()
    {
        var table = Guid.NewGuid();
        var stored = new Report { Id = 12, PublicId = Guid.NewGuid(), AppTableId = 4, Name = "All orders", Visibility = "Shared" };
        var cache = new KeyedCache();
        cache.Answers[$"firstvisiblereport:{table}:u{User}"] = new CachedValue<Report?>(stored);

        var first = await ReportRepo(cache).GetFirstVisibleReportByTableAsync(table);
        first.Should().NotBeNull().And.NotBeSameAs(stored);
        first!.PublicId.Should().Be(stored.PublicId);

        var none = new KeyedCache();
        none.Answers[$"firstvisiblereport:{table}:u{User}"] = new CachedValue<Report?>(null);
        (await ReportRepo(none).GetFirstVisibleReportByTableAsync(table)).Should().BeNull();
        none.Reads.Should().ContainSingle().Which.Should().Be((Tenant, MetadataCacheGroups.Access, $"firstvisiblereport:{table}:u{User}"));
    }

    [Fact]
    public async Task VisibleReport_AnotherUsersAnswer_IsNeverUsed()
    {
        // The key carries the user id: the cache holds an answer for user 99 only, so user 3 must not find it.
        var id = Guid.NewGuid();
        var cache = new KeyedCache();
        cache.Answers[$"visiblereport2:{id}:u99"] = new CachedValue<Report?>(new Report { PublicId = id });

        var act = () => ReportRepo(cache).GetVisibleReportAsync(id);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*visiblereport2:{id}:u{User}*");
    }

    // ── Every newly cached type survives the Redis L2 (JSON), read back as the type the repository asks for ───────────

    public static TheoryData<object, Type> CachedValues()
    {
        var filter = new AppRoleRecordFilter { Id = 5, AppRoleId = 9, AppTableId = 4, Conjunction = "AND", FilterJson = """{"logic":"and"}""", Kind = "View" };
        return new TheoryData<object, Type>
        {
            { new List<RoleExclusion> { new("fields:update", 40, Guid.NewGuid(), false), new("forms:update", 41, Guid.NewGuid(), true) }, typeof(IReadOnlyList<RoleExclusion>) },
            { new List<string> { "tables:read", "fields:update" }, typeof(IReadOnlyList<string>) },
            { new List<AppTableRef> { new(1, Guid.NewGuid(), "Orders") }, typeof(IReadOnlyList<AppTableRef>) },
            { new List<FieldPermissionRow> { new(Guid.NewGuid(), "Total", "None") }, typeof(IReadOnlyList<FieldPermissionRow>) },
            { new List<Guid> { Guid.NewGuid(), Guid.NewGuid() }, typeof(IReadOnlyList<Guid>) },
            { new List<AppRoleDetail> { new(4, Guid.NewGuid(), 5, "Editor", true, false, ["tables:read", "fields:update"], "Manual", 2, [Guid.NewGuid()], Guid.NewGuid(), true) }, typeof(IReadOnlyList<AppRoleDetail>) },
            { new AppRole { Id = 4, PublicId = Guid.NewGuid(), AppId = 5, Name = "Editor", IsDefault = true, IsDisabled = true, HomePageId = 8, ManageableRolesType = "Manual", Rank = 2, CreatedOn = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc), CreatedBy = 3 }, typeof(AppRole) },
            { new CachedValue<string?>("""{"hideTables":[]}"""), typeof(CachedValue<string?>) },
            { new CachedValue<string?>(null), typeof(CachedValue<string?>) },
            { new CachedValue<Guid?>(Guid.NewGuid()), typeof(CachedValue<Guid?>) },
            { new CachedValue<Guid?>(null), typeof(CachedValue<Guid?>) },
            { new CachedValue<AppRoleRecordFilter?>(filter), typeof(CachedValue<AppRoleRecordFilter?>) },
            { new CachedValue<AppRoleRecordFilter?>(null), typeof(CachedValue<AppRoleRecordFilter?>) },
            { new CachedValue<AppRoleTablePermission?>(AppRoleTablePermission.Default(9, 4)), typeof(CachedValue<AppRoleTablePermission?>) },
            { new CachedValue<AppRoleTablePermission?>(null), typeof(CachedValue<AppRoleTablePermission?>) },
            { new CachedValue<AppUser?>(new AppUser { Id = 2, AppId = 5, UserId = 3, AppRoleId = 4, Status = "Active", ShowInUserPickers = true }), typeof(CachedValue<AppUser?>) },
            { new CachedValue<AppUser?>(null), typeof(CachedValue<AppUser?>) },
            { new CachedId(40), typeof(CachedId) },
            { new CachedValue<Report?>(new Report { Id = 11, PublicId = Guid.NewGuid(), AppTableId = 4, OwnerId = 3, Name = "Open orders", ReportType = "Table", Visibility = "SpecificRoles", Definition = """{"columns":[1,2]}""", IsDefault = true, DisplayOrder = 2, CreatedOn = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc), CreatedBy = 3, ViewEditFormId = 8, ViewEditFormPublicId = Guid.NewGuid(), RowVersion = [1, 2, 3] }), typeof(CachedValue<Report?>) },
            { new CachedValue<Report?>(null), typeof(CachedValue<Report?>) },
            { new AppPermissionWarmUp.WarmMarker(true), typeof(AppPermissionWarmUp.WarmMarker) },
        };
    }

    [Theory]
    [MemberData(nameof(CachedValues))]
    public void CachedTypes_RoundTripThroughL2(object value, Type asType)
    {
        // Serialised as the cache does (by the static type it was asked for), read back with the L2's own reader.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, asType, new JsonSerializerOptions(JsonSerializerDefaults.General));
        var fromL2 = typeof(MetadataCache).GetMethod(nameof(MetadataCache.FromL2), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(asType).Invoke(null, [bytes]);

        fromL2.Should().NotBeNull();
        fromL2.Should().BeEquivalentTo(value, o => o.PreferringRuntimeMemberTypes());
    }
}
