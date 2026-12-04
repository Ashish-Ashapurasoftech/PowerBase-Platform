using System.Text.Json;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.Application.Apps.Commands.ChangeAppTimeZone;

/// <summary>
/// The only way to change an app's time zone after it exists (docs/timezone-per-app-plan.md, D10): an app administrator, an id that
/// names a known zone, and an audit entry with the zone before and after. A stored Date/Time value is an instant and does not move;
/// what changes is how it is shown, typed and read by formulas. Writing the zone drops the cached apps (the repository does that
/// before the write), which moves the version every cached report answer is keyed on.
/// </summary>
public class ChangeAppTimeZoneCommandHandler
{
    private const string ADMINISTRATOR_ROLE = "Administrator";

    private readonly IAppRepository _appRepo;
    private readonly IAppAccessService _appAccessService;
    private readonly IAuditRepository _auditRepo;

    public ChangeAppTimeZoneCommandHandler(IAppRepository appRepo, IAppAccessService appAccessService, IAuditRepository auditRepo)
    {
        _appRepo = appRepo;
        _appAccessService = appAccessService;
        _auditRepo = auditRepo;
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

        return new ChangeAppTimeZoneResult(zone, previous, Changed: true);
    }
}
