using PowerBase.Domain.ValueObjects;

namespace PowerBase.Application.Apps.Commands.UpdateApp;

public record UpdateAppCommand(Guid AppPublicId, string Name, string? Description, string? Icon, string? Color, AppFormattingSettings? Formatting, AppSecurityOptionsSettings? SecurityOptions, bool IsEncrypted = false, string? TimeZoneId = null);

// TimeZoneId is set only by an import that carries the source app's zone; a screen's save leaves it null, and the app keeps the zone it has
// (what stopped Save App Properties from resetting it to UTC). Changing it on purpose goes through ChangeAppTimeZoneCommand.
