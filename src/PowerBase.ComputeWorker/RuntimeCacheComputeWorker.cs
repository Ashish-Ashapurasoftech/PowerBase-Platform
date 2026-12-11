using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Services;

namespace PowerBase.ComputeWorker;

/// <summary>
/// RuntimeCache:Where = Compute: the runtime field cache is built here, not in the API, so a big build never takes memory, threads or database
/// connections from the servers that answer users. Four loops, in every replica (the work is claimed in the database, so replicas share it):
/// jobs the API wrote (a report's own fields first, then whole apps), ranges of builds another replica started (the ranges of a field are
/// shared), record changes waiting to be applied to the cache, and the cache of users who have no session left. Does nothing while
/// RuntimeCache:Enabled is off or Where is Api.
/// </summary>
public sealed class RuntimeCacheComputeWorker(IServiceProvider services, ComputeTenantDirectory tenants, IOptions<RuntimeCacheOptions> options,
    ILogger<RuntimeCacheComputeWorker> logger) : BackgroundService
{
    private const int CleanupEveryMinutes = 10;
    private readonly SemaphoreSlim _tenantsLock = new(1, 1);
    private IReadOnlyList<long> _tenants = [];
    private DateTime _tenantsAt = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> _lastLogged = new();

    private bool Active => options.Value.Enabled && options.Value.BuildsInCompute;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            JobLoopAsync(priority: true, stoppingToken), JobLoopAsync(priority: false, stoppingToken),
            HelpLoopAsync(stoppingToken), RefreshLoopAsync(stoppingToken), CleanupLoopAsync(stoppingToken));

    // ── tenants ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>The tenants that may have cached fields: every ready tenant, listed from the control database at most every 30 seconds.</summary>
    private async Task<IReadOnlyList<long>> TenantsAsync(CancellationToken ct)
    {
        await _tenantsLock.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow - _tenantsAt > TimeSpan.FromSeconds(30))
            {
                _tenants = await tenants.ListReadyTenantsAsync(ct);
                _tenantsAt = DateTime.UtcNow;
            }
            return _tenants;
        }
        finally { _tenantsLock.Release(); }
    }

    /// <summary>One line per loop and minute at most: a setup mistake would otherwise fill the log every few seconds for every tenant.</summary>
    private void Failed(string loop, long tenantId, Exception ex)
    {
        lock (_lastLogged)
        {
            if (_lastLogged.TryGetValue(loop, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(1)) return;
            _lastLogged[loop] = DateTime.UtcNow;
        }
        logger.LogWarning(ex, "Runtime cache ({Loop}): failed for tenant {TenantId}.", loop, tenantId);
    }

    private QueryContext Context(IServiceScope scope, long tenantId)
    {
        var context = (QueryContext)scope.ServiceProvider.GetRequiredService<IQueryContext>();
        context.SetTenantId(tenantId);
        return context;
    }

    private async Task PauseAsync(int seconds, CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, seconds)), ct); }
        catch (OperationCanceledException) { }
    }

    // ── jobs written by the API ──────────────────────────────────────────────────────────────────

    private async Task JobLoopAsync(bool priority, CancellationToken stoppingToken)
    {
        var name = priority ? "jobs (report)" : "jobs (app)";
        while (!stoppingToken.IsCancellationRequested)
        {
            await PauseAsync(options.Value.JobPollSeconds, stoppingToken);
            if (stoppingToken.IsCancellationRequested || !Active) continue;
            try
            {
                foreach (var tenantId in await TenantsAsync(stoppingToken))
                {
                    try
                    {
                        while (await RunNextJobAsync(tenantId, priority, stoppingToken)) { }
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                    catch (Exception ex) { Failed(name, tenantId, ex); }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { Failed(name, 0, ex); }
        }
    }

    /// <summary>Claims the next job of the tenant and runs it as the user whose app open or report asked for it. False when there was none.</summary>
    private async Task<bool> RunNextJobAsync(long tenantId, bool priority, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var context = Context(scope, tenantId);
        var store = sp.GetRequiredService<IRuntimeFieldCacheStore>();
        var lease = TimeSpan.FromMinutes(Math.Max(1, options.Value.JobLeaseMinutes));
        var job = await store.ClaimJobAsync(RuntimeCacheBuilder.Owner, lease, priority, ct);
        if (job is null) return false;

        Domain.Entities.User? user = null;
        try { user = await sp.GetRequiredService<IUserRepository>().GetByIdAsync(job.UserId, ct); }
        catch (NotFoundException) { }
        if (user is null)
        {
            await store.CompleteJobAsync(job, CancellationToken.None);   // the user is gone: nothing to build for
            return true;
        }
        context.SetUserIdentity(user.Id, user.SystemRoleCode == SystemRoleCodes.SuperAdmin, user.Name, user.Email, new HashSet<string>(), string.Empty);
        await sp.GetRequiredService<RuntimeCacheJobExecutor>().RunAsync(job, ct);
        return true;
    }

    // ── ranges of builds another replica started ───────────────────────────────────────────────────

    private async Task HelpLoopAsync(CancellationToken stoppingToken)
    {
        var hot = new HashSet<long>();
        var lastSweep = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            await PauseAsync(options.Value.HelpPollSeconds, stoppingToken);
            if (stoppingToken.IsCancellationRequested || !Active || !options.Value.ShareRanges) continue;
            try
            {
                var candidates = hot.ToList();
                if (DateTime.UtcNow - lastSweep >= TimeSpan.FromSeconds(Math.Max(5, options.Value.HelpSweepSeconds)))
                {
                    lastSweep = DateTime.UtcNow;
                    candidates = candidates.Union(await TenantsAsync(stoppingToken)).Distinct().ToList();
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
                        Failed("ranges", tenantId, ex);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { Failed("ranges", 0, ex); }
        }
    }

    /// <summary>Takes a range of any build of the tenant that waits for hands and works through that field's ranges. False when there was none.</summary>
    private async Task<bool> HelpTenantAsync(long tenantId, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var context = Context(scope, tenantId);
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

    // ── record changes → cache ───────────────────────────────────────────────────────────────────

    private async Task RefreshLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await PauseAsync(options.Value.RefreshPollSeconds, stoppingToken);
            if (stoppingToken.IsCancellationRequested || !Active) continue;
            try
            {
                foreach (var tenantId in await TenantsAsync(stoppingToken))
                {
                    try
                    {
                        using var scope = services.CreateScope();
                        Context(scope, tenantId);
                        var builder = scope.ServiceProvider.GetRequiredService<RuntimeCacheBuilder>();
                        // Drain: one round takes up to RefreshBatch changes (none: one cheap query).
                        while (await builder.RefreshAsync(stoppingToken) >= RuntimeCacheBuilder.RefreshBatch) { }
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                    catch (Exception ex) { Failed("refresh", tenantId, ex); }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { Failed("refresh", 0, ex); }
        }
    }

    // ── users without a session ─────────────────────────────────────────────────────────────────

    private async Task CleanupLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(CleanupEveryMinutes), stoppingToken); }
            catch (OperationCanceledException) { return; }
            if (!Active) continue;
            try
            {
                foreach (var tenantId in await TenantsAsync(stoppingToken))
                {
                    try
                    {
                        using var scope = services.CreateScope();
                        var sp = scope.ServiceProvider;
                        Context(scope, tenantId);
                        var store = sp.GetRequiredService<IRuntimeFieldCacheStore>();
                        var candidates = await store.UserKeysAsync(stoppingToken);
                        await RuntimeCacheCleanup.RemoveUsersWithoutSessionsAsync(tenantId, candidates, sp.GetRequiredService<IAuditRepository>(), store, stoppingToken);
                        // Phase 2: the cleanup rules (orphans, stale, unused, idle users, budget); off until RuntimeCache:Cleanup:Enabled.
                        await sp.GetRequiredService<RuntimeCacheJanitor>().RunAsync(tenantId, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                    catch (Exception ex) { Failed("cleanup", tenantId, ex); }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { Failed("cleanup", 0, ex); }
        }
    }
}
