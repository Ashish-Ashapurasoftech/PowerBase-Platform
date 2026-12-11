using System.Collections.Concurrent;
using System.Threading.Channels;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Services;

namespace PowerBase.API.Workers;

/// <summary>In-process queue of runtime-cache work (PLAN_Runtime_Field_Cache.md, P5 / P6): warm jobs, and the tenants with new record
/// changes. Several API instances may each run one: a build is claimed in the database (rt.RuntimeFieldCacheState), so one field is never
/// built twice at once, and the outbox rows stay until handled.</summary>
public sealed class RuntimeCacheQueue : IRuntimeCacheQueue
{
    private readonly Channel<RuntimeCacheJob> _channel = Channel.CreateBounded<RuntimeCacheJob>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropWrite });
    // Priority jobs (a report asking for its own fields) have their own channel, read by their own loop, so one long app-wide build never
    // holds them back.
    private readonly Channel<RuntimeCacheJob> _priority = Channel.CreateBounded<RuntimeCacheJob>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ConcurrentDictionary<RuntimeCacheJob, byte> _waiting = new();
    private readonly ConcurrentDictionary<RuntimeCacheJob, byte> _running = new();
    private readonly ConcurrentDictionary<long, byte> _changed = new();
    private readonly ConcurrentDictionary<long, byte> _known = new();

    private readonly ConcurrentDictionary<RuntimeCacheJob, DateTime> _lastQueued = new();

    public bool Enqueue(RuntimeCacheJob job)
    {
        _known.TryAdd(job.TenantId, 0);
        _lastQueued[job] = DateTime.UtcNow;
        var channel = job.ReportId is null ? _channel : _priority;
        return _waiting.TryAdd(job, 0) && (channel.Writer.TryWrite(job) || !_waiting.TryRemove(job, out _));
    }

    public bool IsRunning(RuntimeCacheJob job) => _running.ContainsKey(job);

    /// <summary>The worker is done with the job (finished, failed or cancelled).</summary>
    internal void Finished(RuntimeCacheJob job) => _running.TryRemove(job, out _);

    public DateTime? LastQueuedUtc(RuntimeCacheJob job) => _lastQueued.TryGetValue(job, out var at) ? at : null;

    private readonly ConcurrentDictionary<(long TenantId, long UserId), byte> _loggedOut = new();

    public void UserLoggedOut(long tenantId, long userId)
    {
        if (tenantId <= 0 || userId <= 0) return;
        _known.TryAdd(tenantId, 0);
        _loggedOut.TryAdd((tenantId, userId), 0);
    }

    /// <summary>The logouts since the last call, by tenant.</summary>
    internal IReadOnlyList<long> KnownTenants() => _known.Keys.ToList();

    internal IReadOnlyDictionary<long, List<long>> TakeLogouts()
    {
        var taken = _loggedOut.Keys.ToList();
        foreach (var k in taken) _loggedOut.TryRemove(k, out _);
        return taken.GroupBy(k => k.TenantId).ToDictionary(g => g.Key, g => g.Select(k => k.UserId).ToList());
    }

    public void NotifyChanged(long tenantId)
    {
        if (tenantId <= 0) return;
        _known.TryAdd(tenantId, 0);
        _changed.TryAdd(tenantId, 0);
    }

    /// <summary>Tenants with new changes since the last call; with <paramref name="all"/>, every tenant this instance has seen (the sweep
    /// that picks up changes another instance or an earlier run left behind).</summary>
    internal IReadOnlyList<long> TakeTenantsToRefresh(bool all)
    {
        var tenants = (all ? _known.Keys : _changed.Keys).ToList();
        foreach (var t in tenants) _changed.TryRemove(t, out _);
        return tenants;
    }

    internal IAsyncEnumerable<RuntimeCacheJob> ReadAllAsync(CancellationToken ct) => Read(_channel, ct);

    /// <summary>The priority jobs: a report's own fields.</summary>
    internal IAsyncEnumerable<RuntimeCacheJob> ReadPriorityAsync(CancellationToken ct) => Read(_priority, ct);

    private async IAsyncEnumerable<RuntimeCacheJob> Read(Channel<RuntimeCacheJob> channel, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var job in channel.Reader.ReadAllAsync(ct))
        {
            _running[job] = 0;   // set before it leaves the waiting list, so a report never sees it as neither
            _waiting.TryRemove(job, out _);
            yield return job;
        }
    }
}

/// <summary>Builds the queued runtime caches one job at a time, as the tenant and the user who opened the app (User() and friends are
/// worked out for that user), and keeps them in step with record changes (P6: every second for tenants with new changes, every 30
/// seconds for every tenant seen). Does nothing while RuntimeCache:Enabled is off.</summary>
public sealed class RuntimeCacheWorker(RuntimeCacheQueue queue, IServiceProvider services, IOptions<RuntimeCacheOptions> options,
    ILogger<RuntimeCacheWorker> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshTick = TimeSpan.FromSeconds(1);
    private const int SweepEveryTicks = 30;
    private const int CleanupEveryTicks = 600;   // 10 minutes

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(WarmLoopAsync(queue.ReadAllAsync(stoppingToken), stoppingToken), WarmLoopAsync(queue.ReadPriorityAsync(stoppingToken), stoppingToken),
            RefreshLoopAsync(stoppingToken), HelpLoopAsync(stoppingToken));

    /// <summary>
    /// Lets every API instance share the builds of the others: the ranges of a field's build are kept in the database, so an instance that
    /// never saw the request (a new one, added by autoscale) finds them here and works through them with its own workers. Tenants where work
    /// was found are looked at every few seconds, every tenant now and then (a build may have started on another instance).
    /// </summary>
    private async Task HelpLoopAsync(CancellationToken stoppingToken)
    {
        var hot = new HashSet<long>();
        var lastSweep = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.HelpPollSeconds)), stoppingToken); }
            catch (OperationCanceledException) { return; }
            if (!options.Value.Enabled || !options.Value.ShareRanges) continue;

            var candidates = hot.ToList();
            if (DateTime.UtcNow - lastSweep >= TimeSpan.FromSeconds(Math.Max(5, options.Value.HelpSweepSeconds)))
            {
                lastSweep = DateTime.UtcNow;
                candidates = candidates.Union(await ListTenantsAsync(stoppingToken)).Distinct().ToList();
            }
            foreach (var tenantId in candidates)
            {
                try
                {
                    if (await HelpTenantAsync(tenantId, stoppingToken)) hot.Add(tenantId);
                    else hot.Remove(tenantId);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    hot.Remove(tenantId);
                    logger.LogWarning(ex, "Runtime cache: helping with the builds of tenant {TenantId} failed.", tenantId);
                }
            }
        }
    }

    private async Task<IReadOnlyList<long>> ListTenantsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScope();
            await using var connection = scope.ServiceProvider.GetRequiredService<IControlConnectionFactory>().Create();
            await connection.OpenAsync(ct);
            return (await connection.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM meta.Tenant WHERE IsDeleted = 0 AND ProvisioningState = 'Ready'", cancellationToken: ct))).AsList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Runtime cache: could not list the tenants to help.");
            return [];
        }
    }

    /// <summary>Takes a range of any build of the tenant that is waiting for hands and works through that field's ranges. False when there was none.</summary>
    private async Task<bool> HelpTenantAsync(long tenantId, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var context = (QueryContext)sp.GetRequiredService<IQueryContext>();
        context.SetTenantId(tenantId);
        var store = sp.GetRequiredService<IRuntimeFieldCacheStore>();
        if (!store.SharesRanges) return false;
        var o = options.Value;
        var attempts = Math.Max(1, o.MaxRangeAttempts);
        var range = await store.ClaimRangeAsync(RuntimeCacheBuilder.Owner, TimeSpan.FromMinutes(Math.Max(1, o.RangeLeaseMinutes)), attempts, null, ct);
        if (range is null) return false;

        // As the user whose job started the build (User() and friends are worked out for that user).
        Domain.Entities.User? user = null;
        try { user = await sp.GetRequiredService<IUserRepository>().GetByIdAsync(range.UserId, ct); }
        catch (NotFoundException) { }
        if (user is null)
        {
            var progress = await store.FailRangeAsync(range, RuntimeCacheBuilder.Owner, "The user the build runs as no longer exists.", attempts, CancellationToken.None);
            if (progress.Failed > 0)
                await store.FinishAsync(range.CacheKey, range.TableId, range.Fid, false, progress.Error, CancellationToken.None);
            return false;
        }
        context.SetUserIdentity(user.Id, user.SystemRoleCode == SystemRoleCodes.SuperAdmin, user.Name, user.Email, new HashSet<string>(), string.Empty);
        await sp.GetRequiredService<RuntimeCacheBuilder>().HelpAsync(range, ct);
        return true;
    }

    /// <summary>Works through one channel of jobs, one at a time. There are two of these loops: app-wide jobs, and priority jobs (a report's
    /// own fields), so a report waits for its fields only, never behind the whole app. A field is claimed in the database before it is built
    /// (rt.RuntimeFieldCacheState), so the two loops never build the same one twice.</summary>
    private async Task WarmLoopAsync(IAsyncEnumerable<RuntimeCacheJob> jobs, CancellationToken stoppingToken)
    {
        await foreach (var job in jobs.WithCancellation(stoppingToken))
        {
            try
            {
                if (!options.Value.Enabled) continue;
                using var scope = services.CreateScope();
                var sp = scope.ServiceProvider;
                var context = (QueryContext)sp.GetRequiredService<IQueryContext>();
                context.SetTenantId(job.TenantId);
                Domain.Entities.User? user = null;
                try { user = await sp.GetRequiredService<IUserRepository>().GetByIdAsync(job.UserId, stoppingToken); }
                catch (NotFoundException) { }
                if (user is null) continue;
                context.SetUserIdentity(user.Id, user.SystemRoleCode == SystemRoleCodes.SuperAdmin, user.Name, user.Email, new HashSet<string>(), string.Empty);
                await sp.GetRequiredService<RuntimeCacheBuilder>().WarmAppAsync(job.AppId, user.Id, job.ReportId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Runtime cache: warm job failed (tenant {TenantId}, user {UserId}, app {AppId}, report {ReportId}).", job.TenantId, job.UserId, job.AppId, job.ReportId);
            }
            finally
            {
                queue.Finished(job);
            }
        }
    }

    private async Task RefreshLoopAsync(CancellationToken stoppingToken)
    {
        var tick = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(RefreshTick, stoppingToken); }
            catch (OperationCanceledException) { break; }
            if (!options.Value.Enabled) continue;
            tick++;

            // P8: logouts at once; every 10 minutes, every user with a cache whose sessions all ended (expired without a logout).
            var logouts = queue.TakeLogouts();
            var sweepUsers = tick % CleanupEveryTicks == 0;
            foreach (var tenantId in sweepUsers ? queue.KnownTenants().Union(logouts.Keys).Distinct().ToList() : logouts.Keys.ToList())
            {
                try
                {
                    using var scope = services.CreateScope();
                    var sp = scope.ServiceProvider;
                    ((QueryContext)sp.GetRequiredService<IQueryContext>()).SetTenantId(tenantId);
                    var store = sp.GetRequiredService<IRuntimeFieldCacheStore>();
                    var candidates = sweepUsers ? await store.UserKeysAsync(stoppingToken) : logouts.GetValueOrDefault(tenantId) ?? [];
                    await RuntimeCacheCleanup.RemoveUsersWithoutSessionsAsync(tenantId, candidates, sp.GetRequiredService<IAuditRepository>(), store, stoppingToken);
                    // Phase 2: the cleanup rules run in the ComputeWorker when it builds the cache, here otherwise; off until RuntimeCache:Cleanup:Enabled.
                    if (sweepUsers && !options.Value.BuildsInCompute) await sp.GetRequiredService<RuntimeCacheJanitor>().RunAsync(tenantId, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Runtime cache: user cleanup failed for tenant {TenantId}.", tenantId);
                }
            }

            foreach (var tenantId in queue.TakeTenantsToRefresh(all: tick % SweepEveryTicks == 0))
            {
                try
                {
                    using var scope = services.CreateScope();
                    var sp = scope.ServiceProvider;
                    ((QueryContext)sp.GetRequiredService<IQueryContext>()).SetTenantId(tenantId);
                    var builder = sp.GetRequiredService<RuntimeCacheBuilder>();
                    // Drain: one round takes up to RefreshBatch changes.
                    while (await builder.RefreshAsync(stoppingToken) >= RuntimeCacheBuilder.RefreshBatch) { }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Runtime cache: refresh failed for tenant {TenantId}; reports keep the dynamic path for affected fields.", tenantId);
                }
            }
        }
    }
}
