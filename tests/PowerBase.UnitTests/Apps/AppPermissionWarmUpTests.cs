using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Apps.Permissions;
using PowerBase.Application.Apps.Queries.GetAppPermissions;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Apps;

/// <summary>
/// Opening an app loads, for that user and that app only, everything their permission checks will read: the app-level permission answer and
/// navigation, then every table's access (field level, record rules) and report visibility. The load is one marker entry in the Access
/// group, so it runs again only after a permission write; it does nothing for a Super Admin's tables, while nothing is stored, or without a
/// user; a table that fails leaves no marker; and at most the configured number of tables load at once.
/// </summary>
public class AppPermissionWarmUpTests
{
    private const long Tenant = 7;
    private const long User = 3;
    private const long AppId = 5;
    private readonly Guid _appPublicId = Guid.NewGuid();

    /// <summary>Runs the factory once per key (like the real cache for a hit) and drops a whole group on Invalidate.</summary>
    private sealed class FakeCache : IMetadataCache
    {
        private readonly Dictionary<string, object> _entries = new();
        public bool StoresEntries { get; set; } = true;

        public async Task<T> GetOrAddAsync<T>(long tenantId, string group, string key, Func<Task<T>> factory) where T : class
        {
            var k = $"{tenantId}|{group}|{key}";
            if (_entries.TryGetValue(k, out var hit)) return (T)hit;
            var value = await factory();
            _entries[k] = value;
            return value;
        }

        public void Invalidate(long tenantId, string group, bool inTransaction = false)
        {
            foreach (var k in _entries.Keys.Where(k => k.StartsWith($"{tenantId}|{group}|", StringComparison.Ordinal)).ToList()) _entries.Remove(k);
        }

        public void FlushTenant(long tenantId) => _entries.Clear();
        public bool Has(string group, string key) => _entries.ContainsKey($"{Tenant}|{group}|{key}");
    }

    private readonly FakeCache _cache = new();
    private readonly IQueryContext _ctx = Substitute.For<IQueryContext>();
    private readonly IAppRepository _apps = Substitute.For<IAppRepository>();
    private readonly IAppUserRepository _appUsers = Substitute.For<IAppUserRepository>();
    private readonly IAppTableRepository _tables = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fields = Substitute.For<IAppFieldRepository>();
    private readonly IPageRepository _pages = Substitute.For<IPageRepository>();
    private readonly IReportRepository _reports = Substitute.For<IReportRepository>();
    private readonly IRolePermissionEnforcer _enforcer = Substitute.For<IRolePermissionEnforcer>();
    private readonly List<AppTable> _tableRows = [];
    private int _parallelism = 4;

    public AppPermissionWarmUpTests()
    {
        _ctx.TenantId.Returns(Tenant);
        _ctx.UserId.Returns(User);
        _apps.GetIdByPublicIdAsync(_appPublicId, Arg.Any<CancellationToken>()).Returns(AppId);

        // The user holds no role: the /permissions answer is the short one, which is all this class needs from the handler.
        _appUsers.GetUserAppRoleIdsAsync(AppId, User, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<long>)new List<long>());
        _appUsers.GetUserAppPermissionsAsync(AppId, User, Arg.Any<CancellationToken>()).Returns((IReadOnlySet<string>)new HashSet<string>());
        _appUsers.GetUserRoleNameAsync(AppId, User, Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>(null));
        _appUsers.GetUserRolePublicIdAsync(AppId, User, Arg.Any<CancellationToken>()).Returns(Task.FromResult<Guid?>(null));
        _appUsers.GetUserAppRoleNamesAsync(AppId, User, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<string>)new List<string>());
        _pages.ListNavPagesAsync(AppId, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<Page>)new List<Page>());

        _tables.ListNavByAppAsync(AppId, Arg.Any<CancellationToken>()).Returns(_ =>
            (IReadOnlyList<AppTableNavItemDto>)_tableRows.Select(t => new AppTableNavItemDto { PublicId = t.PublicId, Name = t.Name }).ToList());
        _tables.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ci => _tableRows.First(t => t.PublicId == ci.Arg<Guid>()));
        _fields.ListByTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<AppField>)new List<AppField>());
        _enforcer.GetTableAccessAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>()).Returns(new TableAccessContext());
        _reports.GetFirstVisibleReportByTableAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Report?>(null));
    }

    private void AddTables(int count) =>
        _tableRows.AddRange(Enumerable.Range(1, count).Select(i => new AppTable { Id = 100 + i, PublicId = Guid.NewGuid(), AppId = AppId, Name = $"T{i}" }));

    private AppPermissionWarmUp Sut()
    {
        var tenants = Substitute.For<ITenantRepository>();
        tenants.GetByIdAsync(Tenant, Arg.Any<CancellationToken>()).Returns(new Tenant { Id = Tenant });
        var users = Substitute.For<IUserRepository>();
        users.GetPublicIdsByIdsAsync(Arg.Any<IEnumerable<long>>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyDictionary<long, Guid>)new Dictionary<long, Guid>());
        var handler = new GetAppPermissionsQueryHandler(_apps, _appUsers, Substitute.For<IAppRolePermissionRepository>(), users, tenants, _ctx,
            Substitute.For<IAppRoleRepository>());
        return new AppPermissionWarmUp(_ctx, _cache, _apps, _appUsers, _tables, _fields, _pages, _reports, _enforcer, handler,
            Options.Create(new MetadataCacheOptions { WarmAppPermissionsParallelism = _parallelism }), NullLogger<AppPermissionWarmUp>.Instance);
    }

    private Task ReceivedTableAccess(int times) =>
        _enforcer.Received(times).GetTableAccessAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>());

    [Fact]
    public async Task Run_LoadsTheAppAndEveryTable_ThenSkipsWhileTheMarkerStands()
    {
        AddTables(3);
        var sut = Sut();

        (await sut.RunAsync(_appPublicId)).Should().BeTrue();

        // App level
        await _appUsers.Received(1).GetUserAppPermissionsAsync(AppId, User, Arg.Any<CancellationToken>());
        await _appUsers.Received(1).GetUserRolePublicIdAsync(AppId, User, Arg.Any<CancellationToken>());
        await _appUsers.Received(1).GetUserAppRoleNamesAsync(AppId, User, Arg.Any<CancellationToken>());
        await _pages.Received(1).ListNavPagesAsync(AppId, Arg.Any<CancellationToken>());
        await _tables.Received(1).ListNavByAppAsync(AppId, Arg.Any<CancellationToken>());
        // Table level: every table's access (field level, record rules) and the report the user lands on
        await ReceivedTableAccess(3);
        await _fields.Received(3).ListByTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _reports.Received(3).GetFirstVisibleReportByTableAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        _cache.Has(MetadataCacheGroups.Access, $"warmed:{AppId}:u{User}").Should().BeTrue();

        // The second app entry finds the marker: nothing is read again.
        (await sut.RunAsync(_appPublicId)).Should().BeFalse();
        await ReceivedTableAccess(3);
        await _appUsers.Received(1).GetUserAppPermissionsAsync(AppId, User, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_AfterAPermissionWrite_LoadsAgain()
    {
        AddTables(2);
        var sut = Sut();
        await sut.RunAsync(_appPublicId);

        _cache.Invalidate(Tenant, MetadataCacheGroups.Access);   // what every permission write does first

        (await sut.RunAsync(_appPublicId)).Should().BeTrue();
        await ReceivedTableAccess(4);
    }

    [Fact]
    public async Task Run_ForASuperAdmin_LoadsTheAppOnly()
    {
        AddTables(3);
        _ctx.IsSuperAdmin.Returns(true);

        (await Sut().RunAsync(_appPublicId)).Should().BeTrue();

        await _tables.Received(1).ListNavByAppAsync(AppId, Arg.Any<CancellationToken>());
        await ReceivedTableAccess(0);
        await _reports.DidNotReceiveWithAnyArgs().GetFirstVisibleReportByTableAsync(default, default);
    }

    [Fact]
    public async Task Run_WhenATableFails_ThrowsAfterTryingTheOthers_AndLeavesNoMarker()
    {
        AddTables(3);
        var failing = _tableRows[1].Id;
        _enforcer.GetTableAccessAsync(Arg.Is<AppTable>(t => t.Id == failing), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns<Task<TableAccessContext>>(_ => throw new InvalidOperationException("boom"));
        var sut = Sut();

        var act = () => sut.RunAsync(_appPublicId);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*1 of 3 tables*");
        await ReceivedTableAccess(3);   // the other two were still loaded
        _cache.Has(MetadataCacheGroups.Access, $"warmed:{AppId}:u{User}").Should().BeFalse();

        // The next app entry tries again (and now finishes).
        _enforcer.GetTableAccessAsync(Arg.Is<AppTable>(t => t.Id == failing), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext());
        (await sut.RunAsync(_appPublicId)).Should().BeTrue();
        _cache.Has(MetadataCacheGroups.Access, $"warmed:{AppId}:u{User}").Should().BeTrue();
    }

    [Fact]
    public async Task Run_WhenCancelled_Throws_AndLeavesNoMarker()
    {
        AddTables(2);
        var sut = Sut();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => sut.RunAsync(_appPublicId, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _cache.Has(MetadataCacheGroups.Access, $"warmed:{AppId}:u{User}").Should().BeFalse();
        (await sut.RunAsync(_appPublicId)).Should().BeTrue();
    }

    [Fact]
    public async Task Run_LoadsNoMoreTablesAtOnceThanConfigured()
    {
        AddTables(8);
        _parallelism = 2;
        int active = 0, peak = 0;
        var sync = new object();
        _enforcer.GetTableAccessAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            lock (sync) { active++; peak = Math.Max(peak, active); }
            await Task.Delay(25);
            lock (sync) active--;
            return new TableAccessContext();
        });

        await Sut().RunAsync(_appPublicId);

        await ReceivedTableAccess(8);
        peak.Should().BeInRange(1, 2);
    }

    [Fact]
    public async Task Run_WhileNothingIsStored_DoesNothing()
    {
        AddTables(2);
        _cache.StoresEntries = false;

        (await Sut().RunAsync(_appPublicId)).Should().BeFalse();

        await _apps.DidNotReceiveWithAnyArgs().GetIdByPublicIdAsync(default, default);
        await ReceivedTableAccess(0);
    }

    [Theory]
    [InlineData(0L, 3L)]
    [InlineData(7L, 0L)]
    public async Task Run_WithoutATenantOrAUser_DoesNothing(long tenantId, long userId)
    {
        AddTables(2);
        _ctx.TenantId.Returns(tenantId);
        _ctx.UserId.Returns(userId);

        (await Sut().RunAsync(_appPublicId)).Should().BeFalse();

        await _apps.DidNotReceiveWithAnyArgs().GetIdByPublicIdAsync(default, default);
    }

    [Fact]
    public async Task Run_AnAppThatNoLongerExists_ThrowsNotFound_AndStoresNothing()
    {
        _apps.GetIdByPublicIdAsync(_appPublicId, Arg.Any<CancellationToken>())
            .Returns<Task<long>>(_ => throw new PowerBase.Domain.Exceptions.NotFoundException("App", _appPublicId));

        var act = () => Sut().RunAsync(_appPublicId);

        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.NotFoundException>();
        _cache.Has(MetadataCacheGroups.Access, $"warmed:{AppId}:u{User}").Should().BeFalse();
    }
}
