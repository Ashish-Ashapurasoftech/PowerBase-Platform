using FluentAssertions;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Infrastructure;

public class DdlRetryTests
{
    private sealed class FakeSqlError(int number) : Exception($"sql {number}")
    {
        public int Number { get; } = number;
    }

    private static int? NumberOf(Exception ex) => ex is FakeSqlError f ? f.Number : null;

    /// <summary>A clock that moves only when the runner pauses.</summary>
    private sealed class FakeClock
    {
        public TimeSpan Now { get; private set; }
        public List<TimeSpan> Pauses { get; } = [];
        public Task Delay(TimeSpan pause, CancellationToken _) { Pauses.Add(pause); Now += pause; return Task.CompletedTask; }
    }

    private static Task<T> Run<T>(Func<int, Task<T>> attempt, FakeClock clock, TimeSpan budget, List<int>? retried = null, CancellationToken ct = default) =>
        DdlRetry.RunAsync(attempt, NumberOf, budget, () => clock.Now, clock.Delay,
            (n, _) => { retried?.Add(n); return Task.CompletedTask; }, () => 0.5, ct);

    [Theory]
    [InlineData(1222)]
    [InlineData(-2)]
    [InlineData(1205)]
    [InlineData(DdlRetry.TableLockBusyNumber)]
    public void IsRetryable_LockAndTimeoutErrors_True(int number) => DdlRetry.IsRetryable(number).Should().BeTrue();

    [Theory]
    [InlineData(207)]
    [InlineData(2705)]
    [InlineData(1913)]
    public void IsRetryable_OtherErrors_False(int number) => DdlRetry.IsRetryable(number).Should().BeFalse();

    [Fact]
    public void Delay_GrowsAndIsCapped()
    {
        DdlRetry.Delay(1, 0.5).Should().Be(TimeSpan.FromMilliseconds(500));
        DdlRetry.Delay(2, 0.5).Should().Be(TimeSpan.FromSeconds(1));
        DdlRetry.Delay(4, 0.5).Should().Be(TimeSpan.FromSeconds(4));
        DdlRetry.Delay(10, 0.5).Should().Be(TimeSpan.FromSeconds(8));
        DdlRetry.Delay(1, 0).Should().Be(TimeSpan.FromMilliseconds(250));
        DdlRetry.Delay(1, 1).Should().Be(TimeSpan.FromMilliseconds(750));
    }

    [Fact]
    public async Task RunAsync_LockTimeoutThenSuccess_RetriesAndReturns()
    {
        var clock = new FakeClock();
        var retried = new List<int>();
        var result = await Run(n => n < 3 ? throw new FakeSqlError(1222) : Task.FromResult(42), clock, TimeSpan.FromSeconds(90), retried);

        result.Should().Be(42);
        retried.Should().Equal(1, 2);
        clock.Pauses.Should().Equal(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task RunAsync_NonRetryableError_ThrowsAtOnce()
    {
        var clock = new FakeClock();
        var calls = 0;
        var act = () => Run<int>(_ => { calls++; throw new FakeSqlError(2705); }, clock, TimeSpan.FromSeconds(90));

        await act.Should().ThrowAsync<FakeSqlError>();
        calls.Should().Be(1);
        clock.Pauses.Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_BusyUntilBudgetSpent_ThrowsBudgetExceededWithLastError()
    {
        var clock = new FakeClock();
        var act = () => Run<int>(_ => throw new FakeSqlError(1222), clock, TimeSpan.FromSeconds(10));

        var ex = (await act.Should().ThrowAsync<DdlBudgetExceededException>()).Which;
        ex.InnerException.Should().BeOfType<FakeSqlError>();
        ex.Attempts.Should().BeGreaterThan(1);
        clock.Now.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    // A data rewrite (unique index, Convert to Reference, Change Type...) that times out is slow, not blocked: running it again would
    // redo minutes of work and hold the table again, so the timeout goes straight up ("took too long").
    [Fact]
    public async Task RunAsync_DataRewriteCommandTimeout_IsNotRetried()
    {
        var clock = new FakeClock();
        var calls = 0;
        var act = () => DdlRetry.RunAsync<int>(_ => { calls++; throw new FakeSqlError(-2); }, NumberOf, TimeSpan.FromSeconds(90),
            () => clock.Now, clock.Delay, (_, _) => Task.CompletedTask, () => 0.5, CancellationToken.None, retryCommandTimeout: false);

        (await act.Should().ThrowAsync<FakeSqlError>()).Which.Number.Should().Be(-2);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task RunAsync_DataRewriteLockTimeout_IsStillRetried()
    {
        var clock = new FakeClock();
        var result = await DdlRetry.RunAsync(n => n == 1 ? throw new FakeSqlError(1222) : Task.FromResult(1), NumberOf, TimeSpan.FromSeconds(90),
            () => clock.Now, clock.Delay, (_, _) => Task.CompletedTask, () => 0.5, CancellationToken.None, retryCommandTimeout: false);

        result.Should().Be(1);
        clock.Pauses.Should().HaveCount(1);
    }

    [Fact]
    public async Task RunAsync_Cancelled_DoesNotRetry()
    {
        using var cts = new CancellationTokenSource();
        var clock = new FakeClock();
        var calls = 0;
        var act = () => Run<int>(_ => { calls++; cts.Cancel(); throw new FakeSqlError(-2); }, clock, TimeSpan.FromSeconds(90), ct: cts.Token);

        await act.Should().ThrowAsync<FakeSqlError>();
        calls.Should().Be(1);
    }
}
