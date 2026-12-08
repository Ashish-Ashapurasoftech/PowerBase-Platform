using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.RuntimeCache;
using PowerBase.Infrastructure.Services;

namespace PowerBase.API.Workers;

/// <summary>
/// RuntimeCache:Where = Compute. The API no longer builds anything: a report or the app opening still queues a job in this process
/// (<see cref="RuntimeCacheQueue"/>, so a report knows whether one is waiting or running), and this writes it to rt.RuntimeCacheJob, where a
/// ComputeWorker replica claims it. The job stays "running" here while the row exists, so a report keeps waiting for a build that is under
/// way; a job nobody claims within RuntimeCache:JobUnclaimedMinutes (the ComputeWorker is down or not set up) stops holding the report.
/// </summary>
public sealed class RuntimeCacheJobForwarder(RuntimeCacheQueue queue, IServiceProvider services, IOptions<RuntimeCacheOptions> options,
    ILogger<RuntimeCacheJobForwarder> logger) : BackgroundService
{
    /// <summary>How often the state of a handed-over job is read.</summary>
    internal TimeSpan PollEvery { get; set; } = TimeSpan.FromSeconds(3);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(ForwardLoopAsync(queue.ReadAllAsync(stoppingToken), stoppingToken), ForwardLoopAsync(queue.ReadPriorityAsync(stoppingToken), stoppingToken));

    private async Task ForwardLoopAsync(IAsyncEnumerable<RuntimeCacheJob> jobs, CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in jobs.WithCancellation(stoppingToken))
            {
                if (!options.Value.Enabled)
                {
                    queue.Finished(job);
                    continue;
                }
                // Not awaited: the next job goes on while this one is built elsewhere.
                _ = Task.Run(() => ForwardAsync(job, stoppingToken), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>Writes the job and follows it until it is gone (done), nobody claims it, or the follow time is up. Always ends the job in the queue.</summary>
    internal async Task ForwardAsync(RuntimeCacheJob job, CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScope();
            ((QueryContext)scope.ServiceProvider.GetRequiredService<IQueryContext>()).SetTenantId(job.TenantId);
            var store = scope.ServiceProvider.GetRequiredService<IRuntimeFieldCacheStore>();
            if (!await store.EnqueueJobAsync(job, ct))
            {
                logger.LogWarning("Runtime cache: the job table does not exist (tenant migration 108); the build of app {AppId} was not handed to the ComputeWorker.", job.AppId);
                return;
            }
            await FollowAsync(store, job, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Runtime cache: could not hand the job for app {AppId} to the ComputeWorker.", job.AppId);
        }
        finally
        {
            queue.Finished(job);
        }
    }

    private async Task FollowAsync(IRuntimeFieldCacheStore store, RuntimeCacheJob job, CancellationToken ct)
    {
        var o = options.Value;
        var started = DateTime.UtcNow;
        var giveUp = TimeSpan.FromMinutes(Math.Max(1, o.JobFollowMinutes));
        var unclaimed = TimeSpan.FromMinutes(Math.Max(1, o.JobUnclaimedMinutes));
        while (DateTime.UtcNow - started < giveUp)
        {
            await Task.Delay(PollEvery, ct);
            var state = await store.JobStateAsync(job, ct);
            if (state.Status == RuntimeJobStatus.None) return;   // done
            if (state.Status == RuntimeJobStatus.Queued && state.RequestedOnUtc is { } at && DateTime.UtcNow - at > unclaimed)
            {
                logger.LogWarning("Runtime cache: nobody claimed the job for app {AppId} within {Minutes} minutes; is the ComputeWorker running with RuntimeCache:Enabled and Where = Compute?",
                    job.AppId, unclaimed.TotalMinutes);
                return;
            }
        }
    }
}
