using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// Redis is connected before an instance takes traffic (the Redis client connects inside its first command and ignores that command's
/// 100 ms budget while doing so), the wait is bounded and never throws, and a Redis call that fails or runs out of its budget is logged
/// with what it was waiting for so a stall of Redis can be told from a stall of this process.
/// </summary>
public class MetadataCacheL2ConnectTests
{
    private const long Tenant = 46;

    private sealed class Versions : ICacheVersionStore
    {
        public Task<IReadOnlyDictionary<string, long>?> ReadAsync(long tenantId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, long>?>(new Dictionary<string, long>());
        public bool Bump(long tenantId, string group) => true;
    }

    private sealed class Captured : ILogger<MetadataCache>
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Text, Exception? Error)> Entries = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }

    private static MetadataCache Cache(IDistributedCache? l2, ILogger<MetadataCache>? log = null, Action<MetadataCacheOptions>? configure = null)
    {
        var options = new MetadataCacheOptions { TransactionQuarantineSeconds = 0, WriteQuarantineSeconds = 0 };
        configure?.Invoke(options);
        return new MetadataCache(new MemoryCache(new MemoryCacheOptions()), Options.Create(options),
            log ?? NullLogger<MetadataCache>.Instance, new Versions(), l2);
    }

    private static async Task<IReadOnlyList<string>> Request(MetadataCache cache)
    {
        using var _ = CacheVersionScope.Begin();
        return await cache.GetOrAddAsync(Tenant, MetadataCacheGroups.Fields, "table:5", () => Task.FromResult<IReadOnlyList<string>>(["a"]));
    }

    /// <summary>A Redis whose read never answers by itself: it ends only when the caller's budget cancels it.</summary>
    private static IDistributedCache RedisThatStalls()
    {
        var l2 = Substitute.For<IDistributedCache>();
        l2.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(async ci =>
        {
            await Task.Delay(Timeout.Infinite, ci.Arg<CancellationToken>());
            return (byte[]?)null;
        });
        return l2;
    }

    [Fact]
    public async Task ConnectL2Async_WithoutRedis_IsTrueAndHasNothingToDo()
    {
        (await Cache(l2: null).ConnectL2Async()).Should().BeTrue();
    }

    [Fact]
    public async Task ConnectL2Async_WithRedis_ReadsAProbeKeyOnce_StoresNothing_AndLogsHowLongItTook()
    {
        var l2 = Substitute.For<IDistributedCache>();
        l2.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<byte[]?>(null));
        var log = new Captured();

        var connected = await Cache(l2, log).ConnectL2Async();

        connected.Should().BeTrue();
        await l2.Received(1).GetAsync("pb:connect-probe", Arg.Any<CancellationToken>());
        await l2.DidNotReceiveWithAnyArgs().SetAsync(default!, default!, default!, default);
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Information && e.Text.Contains("connected in"));
    }

    [Fact]
    public async Task ConnectL2Async_ARedisThatFails_IsFalse_WarnsAndDoesNotSwitchRedisOffForRequests()
    {
        var l2 = Substitute.For<IDistributedCache>();
        l2.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<byte[]?>(new TimeoutException("no connection")), _ => Task.FromResult<byte[]?>(null));
        var log = new Captured();
        var cache = Cache(l2, log);

        var connected = await cache.ConnectL2Async();
        await Request(cache);

        connected.Should().BeFalse();
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Text.Contains("could not connect"));
        await l2.Received(2).GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());   // the probe, then the request still asked Redis
    }

    [Fact]
    public async Task ConnectL2Async_ARedisThatNeverAnswers_GivesUpAtTheBudget_WithoutThrowing()
    {
        var never = new TaskCompletionSource<byte[]?>();
        var l2 = Substitute.For<IDistributedCache>();
        l2.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(never.Task);
        var log = new Captured();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var connected = await Cache(l2, log, o => o.L2ConnectBudgetMs = 150).ConnectL2Async();
        clock.Stop();
        never.SetException(new TimeoutException());   // a probe that fails after the wait gave up is observed quietly

        connected.Should().BeFalse();
        clock.ElapsedMilliseconds.Should().BeInRange(100, 5000);
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Text.Contains("did not connect within 150 ms"));
    }

    [Fact]
    public async Task ConnectL2Async_WhenTheHostStops_IsFalseWithoutThrowing()
    {
        using var stop = new CancellationTokenSource();
        var never = new TaskCompletionSource<byte[]?>();
        var l2 = Substitute.For<IDistributedCache>();
        l2.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(never.Task);

        var pending = Cache(l2).ConnectL2Async(stop.Token);
        stop.Cancel();

        (await pending).Should().BeFalse();
        never.SetResult(null);
    }

    [Fact]
    public async Task ARedisReadThatRunsOutOfItsBudget_IsLoggedWithWhatItWaitedFor_AndRedisIsSkippedForAWhile()
    {
        var l2 = RedisThatStalls();
        var log = new Captured();
        var cache = Cache(l2, log, o => o.L2TimeoutMs = 10);

        var first = await Request(cache);
        var second = await Request(cache);

        first.Should().Equal("a");   // the answer still comes, from SQL
        second.Should().Equal("a");
        var warning = log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
        warning.Text.Should().StartWith("Metadata L2 cache (Redis) unavailable; using SQL for 30 s.")
            .And.Contain("Read of group fields ran out of its budget after")
            .And.Contain("(budget 10 ms)")
            .And.Contain("start-up connect: not run")
            .And.Contain("cache created")
            .And.Contain("thread pool")
            .And.Contain("gen2 GCs");
        warning.Error.Should().BeAssignableTo<OperationCanceledException>();
        await l2.Received(1).GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());   // the circuit kept the second request off Redis
    }

    [Fact]
    public async Task TheFailureLog_SaysHowTheStartupConnectWent()
    {
        var l2 = Substitute.For<IDistributedCache>();
        l2.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult<byte[]?>(null),                        // the probe
            async ci => { await Task.Delay(Timeout.Infinite, ci.Arg<CancellationToken>()); return (byte[]?)null; });   // then a stall
        var log = new Captured();
        var cache = Cache(l2, log, o => o.L2TimeoutMs = 10);

        await cache.ConnectL2Async();
        await Request(cache);

        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Text.Contains("start-up connect: ok in"));
    }

    [Fact]
    public async Task ARedisWriteThatFails_IsLoggedAsAWrite()
    {
        var l2 = Substitute.For<IDistributedCache>();
        l2.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<byte[]?>(null));
        l2.SetAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new TimeoutException("write failed")));
        var log = new Captured();

        await Request(Cache(l2, log));
        for (var i = 0; i < 100 && !log.Entries.Any(e => e.Level == LogLevel.Warning); i++) await Task.Delay(20);   // the write is not awaited by the request

        var warning = log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
        warning.Text.Should().Contain("Write of group fields failed (TimeoutException) after").And.Contain("(budget 2000 ms)");
    }
}
