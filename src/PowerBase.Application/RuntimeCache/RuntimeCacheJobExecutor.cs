using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PowerBase.Application.RuntimeCache;

/// <summary>
/// Runs one job a ComputeWorker replica claimed (<see cref="IRuntimeFieldCacheStore.ClaimJobAsync"/>): builds the fields it asks for and removes
/// the job. The lease is renewed every minute while it runs, so a replica that dies only delays the job (another claims it when the lease
/// runs out). A job that fails is logged and removed: the next report or app open writes it again. A job that is cancelled because the
/// replica is shutting down is left in place for another replica.
/// </summary>
public sealed class RuntimeCacheJobExecutor(RuntimeCacheBuilder builder, IRuntimeFieldCacheStore store, IOptions<RuntimeCacheOptions> options,
    ILogger<RuntimeCacheJobExecutor> logger, TimeSpan? heartbeatEvery = null)
{
    private readonly TimeSpan _heartbeatEvery = heartbeatEvery ?? TimeSpan.FromMinutes(1);

    public async Task RunAsync(RuntimeCacheJob job, CancellationToken ct = default)
    {
        using var stopBeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var beat = HeartbeatAsync(job, stopBeat.Token);
        var shutdown = false;
        try
        {
            await builder.WarmAppAsync(job.AppId, job.UserId, job.ReportId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            shutdown = true;
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Runtime cache: job for app {AppId} (report {ReportId}) failed.", job.AppId, job.ReportId);
        }
        finally
        {
            stopBeat.Cancel();
            try { await beat; } catch { /* the heartbeat only renews a lease */ }
            if (!shutdown) await store.CompleteJobAsync(job, CancellationToken.None);
        }
    }

    private async Task HeartbeatAsync(RuntimeCacheJob job, CancellationToken token)
    {
        var lease = TimeSpan.FromMinutes(Math.Max(1, options.Value.JobLeaseMinutes));
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(_heartbeatEvery, token); }
            catch (OperationCanceledException) { return; }
            try { await store.RenewJobAsync(job, RuntimeCacheBuilder.Owner, lease, token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Runtime cache: could not renew the lease of the job for app {AppId}.", job.AppId);
            }
        }
    }
}
