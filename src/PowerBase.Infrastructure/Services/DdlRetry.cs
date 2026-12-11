namespace PowerBase.Infrastructure.Services;

/// <summary>
/// The retry rule of the schema engine's DDL runner, kept apart from SQL so it can be tested on its own: a lock timeout, a command
/// timeout, a deadlock or a busy table DDL lock is tried again after a growing, jittered pause, until the total budget is spent.
/// Every other error is thrown at once. Every statement the schema engine runs is guarded (IF NOT EXISTS / its own transaction), so
/// an attempt that failed on a lock left nothing behind and running it again is safe.
/// </summary>
public static class DdlRetry
{
    /// <summary>The error the runner raises itself when the table's DDL lock is not granted in time (sp_getapplock returned &lt; 0).</summary>
    public const int TableLockBusyNumber = 50002;

    /// <summary>1222 lock request time out (SET LOCK_TIMEOUT), -2 command timeout, 1205 deadlock victim, and the table DDL lock.</summary>
    public static bool IsRetryable(int sqlErrorNumber) => sqlErrorNumber is 1222 or -2 or 1205 or TableLockBusyNumber;

    /// <summary>500 ms, 1 s, 2 s, 4 s, then 8 s at most, each scaled by 0.5–1.5 (<paramref name="jitter01"/> is 0–1).</summary>
    public static TimeSpan Delay(int attempt, double jitter01)
    {
        var baseMs = Math.Min(500d * Math.Pow(2, Math.Max(0, attempt - 1)), 8_000d);
        return TimeSpan.FromMilliseconds(baseMs * (0.5 + Math.Clamp(jitter01, 0, 1)));
    }

    public static async Task<T> RunAsync<T>(
        Func<int, Task<T>> attempt,
        Func<Exception, int?> sqlErrorNumberOf,
        TimeSpan budget,
        Func<TimeSpan> elapsed,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<int, Exception, Task> onRetryableFailure,
        Func<double> jitter,
        CancellationToken ct,
        bool retryCommandTimeout = true)
    {
        for (var n = 1; ; n++)
        {
            try
            {
                return await attempt(n);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && sqlErrorNumberOf(ex) is int number && IsRetryable(number)
                                       && (retryCommandTimeout || number != -2))
            {
                await onRetryableFailure(n, ex);
                var pause = Delay(n, jitter());
                if (elapsed() + pause >= budget)
                    throw new DdlBudgetExceededException(n, elapsed(), ex);
                await delay(pause, ct);
            }
        }
    }
}

/// <summary>A schema change kept failing on locks/timeouts until its budget was spent. The schema engine turns it into a
/// "table is busy" conflict for the user; <see cref="Exception.InnerException"/> is the last SQL error.</summary>
public sealed class DdlBudgetExceededException(int attempts, TimeSpan elapsed, Exception last)
    : Exception($"Schema change gave up after {attempts} attempt(s) in {elapsed.TotalSeconds:0.#} s: {last.Message}", last)
{
    public int Attempts { get; } = attempts;
    public TimeSpan Elapsed { get; } = elapsed;
}
