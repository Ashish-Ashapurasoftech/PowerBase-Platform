using PowerBase.Domain.ValueObjects;

namespace PowerBase.API.Models.Apps;

public class AppResponse
{
    public Guid PublicId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? Icon { get; init; }
    public string? Color { get; init; }
    public AppFormattingSettings? Formatting { get; init; }

    /// <summary>The app's time zone, an IANA id ("UTC" until one is chosen). Date/Time values are instants shown and typed in this zone.</summary>
    public string TimeZoneId { get; init; } = AppTimeZone.DefaultId;

    public AppSecurityOptionsSettings? SecurityOptions { get; init; }
    public string Status { get; init; } = string.Empty;
    public DateTime CreatedOn { get; init; }
    public string? OwnerName { get; init; }
    public bool IsEncrypted { get; init; }
}
