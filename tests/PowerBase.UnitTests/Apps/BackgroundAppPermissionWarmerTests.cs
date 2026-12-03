using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Apps.Permissions;
using PowerBase.Application.Apps.Queries.GetAppPermissions;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Apps;

/// <summary>
/// The warm-up starts after the app is opened without making the request wait, in a scope of its own that carries the same tenant and user
/// identity as the request (the request's scoped services end with it), once per user and app per interval, and not at all for user tokens,
/// PowerFlow runs, a request without a tenant or user, or when switched off.
/// </summary>
public class BackgroundAppPermissionWarmerTests
{
    private sealed record Seen(long Tenant, long User, bool SuperAdmin, string TenantRole, string[] Permissions, IQueryContext Context);

    /// <summary>Stores nothing, so the warm-up that is built on it ends at once; what the tests look at is how it was started.</summary>
    private sealed class NothingStoredCache : IMetadataCache
    {
        public bool StoresEntries => false;
        public Task<T> GetOrAddAsync<T>(long tenantId, string group, string key, Func<Task<T>> factory) where T : class => factory();
        public void Invalidate(long tenantId, string group, bool inTransaction = false) { }
        public void FlushTenant(long tenantId) { }
    }

    private readonly TaskCompletionSource<Seen> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _created;
    private readonly ServiceProvider _provider;
    private readonly QueryContext _request = new()
    {
        TenantId = 7, UserId = 3, IsSuperAdmin = false, UserName = "Pat", UserEmail = "pat@example.test",
        Permissions = new HashSet<string> { PermissionCodes.AppsRead }, TenantRole = DefaultTenantRoles.Administrator,
    };

    public BackgroundAppPermissionWarmerTests()
    {
        var services = new ServiceCollection();
        services.AddScoped<IQueryContext, QueryContext>();
        services.AddScoped(sp =>
        {
            var ctx = sp.GetRequiredService<IQueryContext>();
            Interlocked.Increment(ref _created);
            _first.TrySetResult(new Seen(ctx.TenantId, ctx.UserId, ctx.IsSuperAdmin, ctx.TenantRole, ctx.Permissions.ToArray(), ctx));
            var handler = new GetAppPermissionsQueryHandler(Substitute.For<IAppRepository>(), Substitute.For<IAppUserRepository>(),
                Substitute.For<IAppRolePermissionRepository>(), Substitute.For<IUserRepository>(), Substitute.For<ITenantRepository>(), ctx,
                Substitute.For<IAppRoleRepository>());
            return new AppPermissionWarmUp(ctx, new NothingStoredCache(), Substitute.For<IAppRepository>(), Substitute.For<IAppUserRepository>(),
                Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IPageRepository>(),
                Substitute.For<IReportRepository>(), Substitute.For<IRolePermissionEnforcer>(), handler,
                Options.Create(new MetadataCacheOptions()), NullLogger<AppPermissionWarmUp>.Instance);
        });
        _provider = services.BuildServiceProvider();
    }

    private BackgroundAppPermissionWarmer Warmer(Action<MetadataCacheOptions>? configure = null)
    {
        var options = new MetadataCacheOptions();
        configure?.Invoke(options);
        return new BackgroundAppPermissionWarmer(_provider.GetRequiredService<IServiceScopeFactory>(), _request, Options.Create(options),
            NullLogger<BackgroundAppPermissionWarmer>.Instance);
    }

    [Fact]
    public async Task QueueWarmUp_RunsInAScopeOfItsOwn_AsTheSameTenantAndUser()
    {
        Warmer().QueueWarmUp(Guid.NewGuid());

        var seen = await _first.Task.WaitAsync(TimeSpan.FromSeconds(5));

        seen.Tenant.Should().Be(7);
        seen.User.Should().Be(3);
        seen.SuperAdmin.Should().BeFalse();
        seen.TenantRole.Should().Be(DefaultTenantRoles.Administrator);
        seen.Permissions.Should().BeEquivalentTo(PermissionCodes.AppsRead);
        seen.Context.Should().NotBeSameAs(_request);   // the request's own scoped services are not used after it ends
    }

    [Fact]
    public async Task QueueWarmUp_ForASuperAdmin_CarriesTheFlag()
    {
        _request.IsSuperAdmin = true;

        Warmer().QueueWarmUp(Guid.NewGuid());

        (await _first.Task.WaitAsync(TimeSpan.FromSeconds(5))).SuperAdmin.Should().BeTrue();
    }

    [Fact]
    public async Task QueueWarmUp_TheSameUserAndApp_StartsOncePerInterval()
    {
        var app = Guid.NewGuid();
        var warmer = Warmer();

        warmer.QueueWarmUp(app);
        warmer.QueueWarmUp(app);
        warmer.QueueWarmUp(app);
        await _first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(300);

        _created.Should().Be(1);
    }

    [Fact]
    public async Task QueueWarmUp_AnotherAppOfTheSameUser_StartsItsOwn()
    {
        var warmer = Warmer();

        warmer.QueueWarmUp(Guid.NewGuid());
        warmer.QueueWarmUp(Guid.NewGuid());
        await Task.Delay(500);

        _created.Should().Be(2);
    }

    [Fact]
    public async Task QueueWarmUp_ReturnsAtOnce_EvenWhenTheWarmUpIsSlow()
    {
        var gate = new ManualResetEventSlim(false);
        var services = new ServiceCollection();
        services.AddScoped<IQueryContext, QueryContext>();
        services.AddScoped<AppPermissionWarmUp>(_ =>
        {
            gate.Wait(TimeSpan.FromSeconds(10));   // the warm-up is "slow": it is still being built when the call returns
            throw new InvalidOperationException("never used");
        });
        await using var provider = services.BuildServiceProvider();
        var warmer = new BackgroundAppPermissionWarmer(provider.GetRequiredService<IServiceScopeFactory>(), _request,
            Options.Create(new MetadataCacheOptions()), NullLogger<BackgroundAppPermissionWarmer>.Instance);

        var started = System.Diagnostics.Stopwatch.StartNew();
        warmer.QueueWarmUp(Guid.NewGuid());
        started.Stop();
        gate.Set();

        started.ElapsedMilliseconds.Should().BeLessThan(1000);
    }

    public static TheoryData<string> NotStarted() => new() { "SwitchedOff", "CacheOff", "UserToken", "PipelineRun", "NoTenant", "NoUser" };

    [Theory]
    [MemberData(nameof(NotStarted))]
    public async Task QueueWarmUp_WhereItMakesNoSense_StartsNothing(string reason)
    {
        Action<MetadataCacheOptions>? configure = reason switch
        {
            "SwitchedOff" => o => o.WarmAppPermissions = false,
            "CacheOff" => o => o.Enabled = false,
            _ => null,
        };
        switch (reason)
        {
            case "UserToken": _request.IsUserToken = true; break;
            case "PipelineRun": _request.IsPipelineExecution = true; break;
            case "NoTenant": _request.TenantId = 0; break;
            case "NoUser": _request.UserId = 0; break;
        }

        Warmer(configure).QueueWarmUp(Guid.NewGuid());
        await Task.Delay(300);

        _created.Should().Be(0);
    }

    [Fact]
    public void StartAllowed_OnePerIntervalForEachTenantUserAndApp()
    {
        var app = Guid.NewGuid();
        var key = (Tenant: 7L, User: 3L, App: app);
        const long t0 = 1_000_000;

        BackgroundAppPermissionWarmer.StartAllowed(key, t0).Should().BeTrue();
        BackgroundAppPermissionWarmer.StartAllowed(key, t0 + BackgroundAppPermissionWarmer.MinIntervalMs - 1).Should().BeFalse();
        BackgroundAppPermissionWarmer.StartAllowed((8L, 3L, app), t0 + 1).Should().BeTrue();          // another tenant
        BackgroundAppPermissionWarmer.StartAllowed((7L, 4L, app), t0 + 1).Should().BeTrue();          // another user
        BackgroundAppPermissionWarmer.StartAllowed((7L, 3L, Guid.NewGuid()), t0 + 1).Should().BeTrue(); // another app
        BackgroundAppPermissionWarmer.StartAllowed(key, t0 + BackgroundAppPermissionWarmer.MinIntervalMs).Should().BeTrue();
    }
}
