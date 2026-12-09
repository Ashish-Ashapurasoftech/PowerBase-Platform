using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PowerBase.Application.Apps.Permissions;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// Runs <see cref="AppPermissionWarmUp"/> after the response that opened the app, on a thread of its own and in a scope of its own, as
/// the same user and tenant (the request's scoped services end with the request, so only plain values are carried over). The request
/// never waits for it and never sees its failure: a warm-up that fails or runs out of time only means the first read of an entry
/// loads it, exactly as without a warm-up.
/// </summary>
public sealed class BackgroundAppPermissionWarmer(
    IServiceScopeFactory scopes,
    IQueryContext queryContext,
    IOptions<MetadataCacheOptions> options,
    ILogger<BackgroundAppPermissionWarmer> logger) : IAppPermissionWarmer
{
    /// <summary>A user who keeps opening the same app (a page reload, several tabs) starts one warm-up per this long, not one per call.</summary>
    internal const long MinIntervalMs = 10_000;
    private const int MaxTrackedStarts = 5_000;

    private static readonly object Gate = new();
    private static readonly Dictionary<(long Tenant, long User, Guid App), long> LastStart = new();

    public void QueueWarmUp(Guid appPublicId)
    {
        try
        {
            var settings = options.Value;
            if (!settings.Enabled || !settings.WarmAppPermissions) return;

            var tenantId = queryContext.TenantId;
            var userId = queryContext.UserId;
            // User tokens are integrations and PowerFlow runs are not people opening an app: no point loading ahead for them.
            if (tenantId <= 0 || userId <= 0 || queryContext.IsUserToken || queryContext.IsPipelineExecution) return;
            if (!StartAllowed((tenantId, userId, appPublicId), Environment.TickCount64)) return;

            var identity = new Identity(userId, queryContext.IsSuperAdmin, queryContext.UserName, queryContext.UserEmail,
                new HashSet<string>(queryContext.Permissions), queryContext.TenantRole);
            var budget = TimeSpan.FromSeconds(Math.Max(1, settings.WarmAppPermissionsBudgetSeconds));

            // Not flowing the request's execution context: its per-request cache-version scope belongs to a request that is over.
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(() => RunAsync(tenantId, identity, appPublicId, budget));
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Permission warm-up of app {AppPublicId} could not be started.", appPublicId);
        }
    }

    /// <summary>True (and recorded) when no warm-up of this user and app started within <see cref="MinIntervalMs"/>.</summary>
    internal static bool StartAllowed((long Tenant, long User, Guid App) key, long nowMs)
    {
        lock (Gate)
        {
            if (LastStart.TryGetValue(key, out var last) && nowMs - last < MinIntervalMs) return false;
            LastStart[key] = nowMs;
            if (LastStart.Count > MaxTrackedStarts)
                foreach (var stale in LastStart.Where(e => nowMs - e.Value > 10 * 60_000L).Select(e => e.Key).ToList())
                    LastStart.Remove(stale);
            return true;
        }
    }

    internal static void ResetThrottle() { lock (Gate) LastStart.Clear(); }

    private async Task RunAsync(long tenantId, Identity identity, Guid appPublicId, TimeSpan budget)
    {
        using var cts = new CancellationTokenSource(budget);
        try
        {
            using var scope = scopes.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<IQueryContext>();
            context.SetTenantId(tenantId);
            context.SetUserIdentity(identity.UserId, identity.IsSuperAdmin, identity.UserName, identity.UserEmail, identity.Permissions, identity.TenantRole);
            var loaded = await scope.ServiceProvider.GetRequiredService<AppPermissionWarmUp>().RunAsync(appPublicId, cts.Token);
            if (loaded) logger.LogDebug("Permission warm-up of app {AppPublicId} for user {UserId} (tenant {TenantId}) finished.", appPublicId, identity.UserId, tenantId);
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("Permission warm-up of app {AppPublicId} stopped after {Seconds} s; the rest loads on first use.", appPublicId, budget.TotalSeconds);
        }
        catch (NotFoundException)
        {
            // The app was deleted between the click and the warm-up: nothing to load.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Permission warm-up of app {AppPublicId} for user {UserId} (tenant {TenantId}) failed; entries load on first use.",
                appPublicId, identity.UserId, tenantId);
        }
    }

    private sealed record Identity(long UserId, bool IsSuperAdmin, string UserName, string UserEmail, IReadOnlySet<string> Permissions, string TenantRole);
}
