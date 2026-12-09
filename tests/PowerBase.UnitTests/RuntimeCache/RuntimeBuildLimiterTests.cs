using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.RuntimeCache;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>The builder's memory is bounded: a build that outgrows the API's memory gets the whole container killed (exit code 137).</summary>
public class RuntimeBuildLimiterTests
{
    private static RuntimeBuildLimiter Limiter(Func<double>? memory = null) => new(memory ?? (() => 10), TimeSpan.FromMilliseconds(10));

    [Fact]
    public async Task NeverMoreRangesAtOnceThanTheLimit_ForAnyNumberOfCallers()
    {
        var limiter = Limiter();
        var running = 0;
        var peak = 0;

        await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            using var lease = await limiter.AcquireAsync(3, 80, default);
            var now = Interlocked.Increment(ref running);
            int seen;
            while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
            await Task.Delay(30);
            Interlocked.Decrement(ref running);
        }));

        peak.Should().BeInRange(2, 3);
        limiter.Active.Should().Be(0);
    }

    [Fact]
    public async Task TheFirstRangeIsNeverHeldBack_EvenWhenMemoryIsFull()
    {
        var limiter = Limiter(() => 99);

        using var first = await limiter.AcquireAsync(3, 80, default).WaitAsync(TimeSpan.FromSeconds(2));

        limiter.Active.Should().Be(1, "a build is slowed down by a full memory, never stopped");
    }

    [Fact]
    public async Task AFurtherRangeWaitsWhileMemoryIsHigh_AndGoesOnceItDrops()
    {
        var memory = 95.0;
        var limiter = Limiter(() => Volatile.Read(ref memory));
        using var first = await limiter.AcquireAsync(3, 80, default);

        var second = limiter.AcquireAsync(3, 80, default);
        await Task.Delay(150);
        second.IsCompleted.Should().BeFalse("memory is above the limit and another range is working");

        Volatile.Write(ref memory, 40.0);
        using var lease = await second.WaitAsync(TimeSpan.FromSeconds(2));
        limiter.Active.Should().Be(2);
    }

    [Fact]
    public async Task AFurtherRangeTakesTheSlotThatIsFreed_WhenTheLimitWasReached()
    {
        var limiter = Limiter();
        var a = await limiter.AcquireAsync(1, 80, default);

        var b = limiter.AcquireAsync(1, 80, default);
        await Task.Delay(100);
        b.IsCompleted.Should().BeFalse();

        a.Dispose();
        using var lease = await b.WaitAsync(TimeSpan.FromSeconds(2));
        limiter.Active.Should().Be(1);
    }

    [Fact]
    public async Task ALeaseIsReleasedOnce_HoweverOftenItIsDisposed()
    {
        var limiter = Limiter();
        var lease = await limiter.AcquireAsync(2, 80, default);
        using var other = await limiter.AcquireAsync(2, 80, default);

        lease.Dispose();
        lease.Dispose();

        limiter.Active.Should().Be(1);
    }

    [Fact]
    public async Task WaitingCanBeCancelled_AndLeavesTheCountAlone()
    {
        var limiter = Limiter();
        using var first = await limiter.AcquireAsync(1, 80, default);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));

        var act = async () => await limiter.AcquireAsync(1, 80, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        limiter.Active.Should().Be(1);
    }
}

public class ReportSummaryOptionsWorkerCapTests
{
    [Theory]
    [InlineData(0, 8, 3, 0, 3)]   // automatic: the ceiling comes down to the cap
    [InlineData(8, 8, 3, 3, 3)]   // a fixed number above the cap comes down to it
    [InlineData(2, 8, 3, 2, 3)]   // a fixed number under the cap stays
    [InlineData(1, 8, 3, 1, 3)]   // sequential stays sequential
    [InlineData(0, 2, 3, 0, 2)]   // a lower ceiling is kept
    public void WithWorkerCap_LimitsAutomaticAndFixedModeAlike(int workers, int maxAuto, int cap, int expectedWorkers, int expectedMaxAuto)
    {
        var options = new ReportSummaryOptions { ParallelWorkers = workers, MaxAutoWorkers = maxAuto };

        var capped = options.WithWorkerCap(cap);

        capped.ParallelWorkers.Should().Be(expectedWorkers);
        capped.MaxAutoWorkers.Should().Be(expectedMaxAuto);
        options.ParallelWorkers.Should().Be(workers, "the shared settings object is left as it was");
        options.MaxAutoWorkers.Should().Be(maxAuto);
    }
}
