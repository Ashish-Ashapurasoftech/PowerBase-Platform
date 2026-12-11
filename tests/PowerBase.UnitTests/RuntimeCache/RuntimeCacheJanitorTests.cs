using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PowerBase.Application.RuntimeCache;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>Phase 2 of the cache plan: when the cleanup runs, with which numbers, and that it never breaks the loop that calls it.</summary>
public class RuntimeCacheJanitorTests
{
    // The throttle is per tenant and static: every test uses its own tenant id.
    private static long _nextTenant = 880_000;
    private static long Tenant() => Interlocked.Increment(ref _nextTenant);

    private static RuntimeCacheJanitor Janitor(IRuntimeFieldCacheStore store, bool cache = true, bool cleanup = true, Action<RuntimeCacheCleanupOptions>? tune = null)
    {
        var o = new RuntimeCacheOptions { Enabled = cache, Cleanup = new RuntimeCacheCleanupOptions { Enabled = cleanup } };
        tune?.Invoke(o.Cleanup);
        return new RuntimeCacheJanitor(store, Options.Create(o), NullLogger<RuntimeCacheJanitor>.Instance);
    }

    private static RuntimeCacheSweepResult Result(bool dryRun = true, long rows = 0) =>
        new(dryRun, [new RuntimeCacheSweepRule("stale", rows > 0 ? 1 : 0, rows)], 1.5, 1000, false);

    [Fact]
    public void TheDefaults_AreOff_AndLogOnlyOnceSwitchedOn()
    {
        var o = new RuntimeCacheOptions();
        o.Cleanup.Enabled.Should().BeFalse();
        o.Cleanup.DryRun.Should().BeTrue();
        o.Cleanup.StaleRowsHours.Should().Be(24);
        o.Cleanup.UnusedDays.Should().Be(14);
        o.Cleanup.UserIdleHours.Should().Be(72);
        o.Cleanup.Orphans.Should().BeTrue();
        o.Cleanup.MaxGiB.Should().Be(0);
        o.Cleanup.BatchSize.Should().BeLessThan(5000);   // below the 5,000 locks where SQL Server escalates to a table lock
    }

    [Fact]
    public async Task CleanupOff_DoesNothing()
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        (await Janitor(store, cleanup: false).RunAsync(Tenant())).Should().BeNull();
        await store.DidNotReceiveWithAnyArgs().SweepAsync(default!, default);
    }

    [Fact]
    public async Task CacheOff_DoesNothing_EvenWithCleanupOn()
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        (await Janitor(store, cache: false).RunAsync(Tenant())).Should().BeNull();
        await store.DidNotReceiveWithAnyArgs().SweepAsync(default!, default);
    }

    [Fact]
    public async Task On_SweepsWithTheConfiguredNumbers_AndStartsAsADryRun()
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        RuntimeCacheSweepSettings? seen = null;
        store.SweepAsync(Arg.Do<RuntimeCacheSweepSettings>(s => seen = s), Arg.Any<CancellationToken>()).Returns(Result());

        var result = await Janitor(store, tune: c => { c.StaleRowsHours = 6; c.UnusedDays = 3; c.UserIdleHours = 12; c.MaxGiB = 20; }).RunAsync(Tenant());

        result.Should().NotBeNull();
        seen.Should().NotBeNull();
        seen!.DryRun.Should().BeTrue();
        (seen.StaleRowsHours, seen.UnusedDays, seen.UserIdleHours, seen.MaxGiB).Should().Be((6, 3, 12, 20d));
    }

    [Fact]
    public async Task OnlyOneSweepPerTenantInTheInterval_ButEveryTenantGetsItsOwn()
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        store.SweepAsync(default!, default).ReturnsForAnyArgs(Result());
        var janitor = Janitor(store, tune: c => c.EveryMinutes = 30);
        var a = Tenant();
        var b = Tenant();

        (await janitor.RunAsync(a)).Should().NotBeNull();
        (await janitor.RunAsync(a)).Should().BeNull();       // 10 minutes later the loop asks again: too early
        (await janitor.RunAsync(b)).Should().NotBeNull();    // another tenant is its own slot

        await store.ReceivedWithAnyArgs(2).SweepAsync(default!, default);
    }

    [Fact]
    public async Task AFailedSweep_IsSwallowed_SoTheLoopKeepsGoing()
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        store.SweepAsync(default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("database busy"));

        (await Janitor(store).RunAsync(Tenant())).Should().BeNull();
    }

    [Fact]
    public async Task ACancelledSweep_StopsTheCaller()
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        store.SweepAsync(default!, default).ThrowsAsyncForAnyArgs(new OperationCanceledException());

        var act = async () => await Janitor(store).RunAsync(Tenant());

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(0, 100)]       // too small: raised, a batch of nothing would never end
    [InlineData(4000, 4000)]
    [InlineData(100_000, 4900)] // too big: kept under the lock-escalation threshold
    public void TheBatchSize_IsKeptInASafeRange(int configured, int used)
    {
        var s = RuntimeCacheSweepSettings.From(new RuntimeCacheCleanupOptions { BatchSize = configured, PauseMs = -5 });
        s.BatchSize.Should().Be(used);
        s.PauseMs.Should().Be(0);
    }

    [Fact]
    public void TheResult_AddsUpWhatTheRulesRemoved()
    {
        var r = new RuntimeCacheSweepResult(false, [new("stale", 2, 100), new("unused", 1, 50), new("budget", 0, 0)], 3, 999, false);
        r.RowsRemoved.Should().Be(150);
        r.FieldsTouched.Should().Be(3);
        RuntimeCacheSweepResult.Nothing(true).RowsRemoved.Should().Be(0);
    }
}
