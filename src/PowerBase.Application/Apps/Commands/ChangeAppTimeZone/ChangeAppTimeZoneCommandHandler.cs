using System.Text.Json;
using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.Application.Apps.Commands.ChangeAppTimeZone;

/// <summary>
/// The only way to change an app's time zone after it exists (docs/timezone-per-app-plan.md, D10): an app administrator, an id that
/// names a known zone, and an audit entry with the zone before and after. A stored Date/Time value is an instant and does not move;
/// what changes is how it is shown, typed and read by formulas. Writing the zone drops the cached apps (the repository does that
/// before the write), which moves the version every cached report answer is keyed on.
///
/// <para>Stored columns that were worked out in the old zone (decision D9) stop being used and are rebuilt by the compute worker, along
/// with everything that reads them; the runtime cache of the app's tables is marked stale the same way a data change marks it. Quickbase
/// leaves such values on the old instant until each record is saved.</para>
/// </summary>
public class ChangeAppTimeZoneCommandHandler
{
    private const string ADMINISTRATOR_ROLE = "Administrator";

    private readonly IAppRepository _appRepo;
    private readonly IAppAccessService _appAccessService;
    private readonly IAuditRepository _auditRepo;
    private readonly IAppTableRepository? _tableRepo;
    private readonly IAppFieldRepository? _fieldRepo;
    private readonly IMaterializedFieldState? _materialized;
    private readonly IRuntimeFieldCacheStore? _runtimeCache;
    private readonly ILogger<ChangeAppTimeZoneCommandHandler>? _logger;

    public ChangeAppTimeZoneCommandHandler(IAppRepository appRepo, IAppAccessService appAccessService, IAuditRepository auditRepo,
        IAppTableRepository? tableRepo = null, IAppFieldRepository? fieldRepo = null, IMaterializedFieldState? materialized = null,
        IRuntimeFieldCacheStore? runtimeCache = null, ILogger<ChangeAppTimeZoneCommandHandler>? logger = null)
    {
        _appRepo = appRepo;
        _appAccessService = appAccessService;
        _auditRepo = auditRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _materialized = materialized;
        _runtimeCache = runtimeCache;
        _logger = logger;
    }

    public async Task<ChangeAppTimeZoneResult> HandleAsync(ChangeAppTimeZoneCommand command, CancellationToken ct = default)
    {
        await _appAccessService.RequireAppRoleAsync(command.AppPublicId, ADMINISTRATOR_ROLE, ct);

        if (!AppTimeZone.TryNormalize(command.TimeZoneId, out var zone))
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["timeZoneId"] = [$"'{command.TimeZoneId}' is not a known time zone. Pick one from the list."],
            });

        var app = await _appRepo.GetByPublicIdAsync(command.AppPublicId, ct);
        var previous = app.TimeZoneId;
        if (string.Equals(previous, zone, StringComparison.Ordinal))
            return new ChangeAppTimeZoneResult(zone, previous, Changed: false);

        var affected = await _appRepo.UpdateTimeZoneAsync(command.AppPublicId, zone, ct);
        if (affected == 0)
            throw new NotFoundException("App", command.AppPublicId);

        await _auditRepo.LogActivityAsync(
            AuditActions.Updated, AuditEntityTypes.App, command.AppPublicId.ToString(),
            $"Time zone changed from {previous} to {zone}",
            appId: app.Id,
            oldValues: JsonSerializer.Serialize(new { timeZone = previous }),
            newValues: JsonSerializer.Serialize(new { timeZone = zone }),
            ct: ct);

        await RebuildZoneDependentValuesAsync(app.Id, ct);

        return new ChangeAppTimeZoneResult(zone, previous, Changed: true);
    }

    /// <summary>
    /// Sends the app's zone-dependent stored columns (and what reads them) back to "not built" and marks the runtime cache of its tables
    /// stale. The zone itself is already saved, so nothing here can leave the app in the old zone: a failure is logged and the nightly
    /// stored-column re-check and the next write of each record still bring the values right.
    /// </summary>
    private async Task RebuildZoneDependentValuesAsync(long appId, CancellationToken ct)
    {
        if (_fieldRepo is null) return;
        try
        {
            var fields = await _fieldRepo.ListByAppAsync(appId, ct);
            var dependent = ZoneDependence.FieldIds(fields);
            if (dependent.Count > 0 && _materialized is not null)
                await _materialized.InvalidateAsync(dependent, transaction: null, ct);

            if (_runtimeCache is { IsEnabled: true } && _tableRepo is not null)
            {
                var tableIds = (await _tableRepo.ListByAppAsync(appId, ct)).Select(t => t.Id).ToList();
                if (tableIds.Count > 0)
                    foreach (var cached in await _runtimeCache.FieldsReadingAsync(tableIds, ct))
                        await _runtimeCache.MarkStaleAsync(cached.CacheKey, cached.TableId, cached.Fid, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Time zone change: the zone of app {AppId} was saved, but its stored values could not be queued for a rebuild.", appId);
        }
    }
}
