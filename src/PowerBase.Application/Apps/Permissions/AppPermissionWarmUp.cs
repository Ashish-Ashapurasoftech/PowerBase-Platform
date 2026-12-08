using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PowerBase.Application.Apps.Queries.GetAppPermissions;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.Application.Apps.Permissions;

/// <summary>
/// Reads, for the current user and one app, everything their permission checks there will read — the same calls the pages make — so the
/// answers are stored in the metadata cache (Redis) before the user needs them:
/// <list type="bullet">
/// <item><b>App level:</b> the whole <c>/apps/{id}/permissions</c> answer (role, permission codes, every role's table / field / record-rule lists,
/// table-scope denials, interface settings), the user's role names, the page navigation and the table navigation.</item>
/// <item><b>Table level, for every table of the app:</b> the table and its fields, the user's access to it (view / modify scope, Custom Rules,
/// field access per role: the checks every record read, report run and form makes) and the report they land on.</item>
/// </list>
/// Entries are shared by everyone with the same role, so for the second user of a role most of this is a cache hit. The load is one
/// cache entry itself (<c>warmed:{app}:u{user}</c>, Access group): it is skipped while that entry stands, and any permission write drops
/// the Access group and with it the marker, so the next app entry loads again. A failed or interrupted load leaves no marker.
/// </summary>
public sealed class AppPermissionWarmUp(
    IQueryContext queryContext,
    IMetadataCache cache,
    IAppRepository appRepo,
    IAppUserRepository appUserRepo,
    IAppTableRepository tableRepo,
    IAppFieldRepository fieldRepo,
    IPageRepository pageRepo,
    IReportRepository reportRepo,
    IRolePermissionEnforcer enforcer,
    GetAppPermissionsQueryHandler permissionsHandler,
    IOptions<MetadataCacheOptions> options,
    ILogger<AppPermissionWarmUp> logger)
{
    /// <summary>"This user's entries for this app were loaded since the last permission change." Round-trips through Redis as JSON.</summary>
    internal sealed record WarmMarker(bool Done);

    /// <summary>Loads the app for the current user unless that was already done. True when this call did the loading.</summary>
    public async Task<bool> RunAsync(Guid appPublicId, CancellationToken ct = default)
    {
        var tenantId = queryContext.TenantId;
        var userId = queryContext.UserId;
        if (tenantId <= 0 || userId <= 0 || !cache.StoresEntries) return false;

        var appId = await appRepo.GetIdByPublicIdAsync(appPublicId, ct);
        var loaded = false;
        await cache.GetOrAddAsync(tenantId, MetadataCacheGroups.Access, $"warmed:{appId}:u{userId}", async () =>
        {
            loaded = true;
            await LoadAsync(appPublicId, appId, ct);
            return new WarmMarker(true);
        });
        return loaded;
    }

    private async Task LoadAsync(Guid appPublicId, long appId, CancellationToken ct)
    {
        var userId = queryContext.UserId;

        // App level: the call every app entry makes, then what the app shell shows next.
        await permissionsHandler.HandleAsync(new GetAppPermissionsQuery(appPublicId), ct);
        await Task.WhenAll(
            appUserRepo.GetUserRolePublicIdAsync(appId, userId, ct),
            appUserRepo.GetUserAppRoleNamesAsync(appId, userId, ct),
            pageRepo.ListNavPagesAsync(appId, ct));
        var tables = await tableRepo.ListNavByAppAsync(appId, ct);

        // A Super Admin is not narrowed by any table rule: nothing more to read.
        if (queryContext.IsSuperAdmin || tables.Count == 0) return;

        // Table level: a few tables at a time. One table failing does not stop the others, but the load then counts as unfinished (no marker).
        using var gate = new SemaphoreSlim(Math.Max(1, options.Value.WarmAppPermissionsParallelism));
        var failed = 0;
        await Task.WhenAll(tables.Select(async nav =>
        {
            await gate.WaitAsync(ct);
            try { await LoadTableAsync(nav.PublicId, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                logger.LogDebug(ex, "Permission warm-up: table {TablePublicId} of app {AppId} could not be loaded.", nav.PublicId, appId);
            }
            finally { gate.Release(); }
        }));

        if (failed > 0)
            throw new InvalidOperationException($"Permission warm-up of app {appId}: {failed} of {tables.Count} tables could not be loaded.");
    }

    private async Task LoadTableAsync(Guid tablePublicId, CancellationToken ct)
    {
        var table = await tableRepo.GetByPublicIdAsync(tablePublicId, ct);
        var fields = await fieldRepo.ListByTableAsync(table.Id, ct);
        // View / modify scope, Custom Rules and field access for every role of the user (tableperm2, recordfilter2, fieldperm entries).
        await enforcer.GetTableAccessAsync(table, fields, ct);
        // The report the user lands on when the table is opened and their default is not visible to them (per user).
        await reportRepo.GetFirstVisibleReportByTableAsync(tablePublicId, ct);
    }
}
