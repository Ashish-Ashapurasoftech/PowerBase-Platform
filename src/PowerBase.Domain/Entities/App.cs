namespace PowerBase.Domain.Entities;

public class App
{
    public long Id { get; set; }
    public Guid PublicId { get; set; }
    public long OwnerId { get; set; }
    public string? OwnerName { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Icon { get; set; }
    public string? Color { get; set; }
    public string Status { get; set; } = "Active";
    public bool IsEncrypted { get; set; }
    public string? Formatting { get; set; }

    /// <summary>The app's time zone, an IANA id ("America/New_York"; "UTC" until one is chosen). The one source of truth: the
    /// <c>Date.TimeZone</c> in <see cref="Formatting"/> only mirrors it. Read it through <see cref="ValueObjects.AppTimeZone"/>
    /// (migration 109).</summary>
    public string TimeZoneId { get; set; } = ValueObjects.AppTimeZone.DefaultId;

    public string? SecurityOptions { get; set; }
    public string? Branding { get; set; }
    public string? LayoutSettings { get; set; }
    public long? DefaultAppRoleId { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime CreatedOn { get; set; }
    public long CreatedBy { get; set; }
    public DateTime? ModifiedOn { get; set; }
    public long? ModifiedBy { get; set; }
    public DateTime? DeletedOn { get; set; }
    public long? DeletedBy { get; set; }
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    /// <summary>Quickbase app id (e.g. <c>bunx343v9</c>) this app was imported from. Set by the app import only (migration 098).</summary>
    public string? QBAppID { get; set; }

    /// <summary>The app's logical id in the imported QBL file (e.g. <c>$App_HIH_Archive</c>).</summary>
    public string? QBAppLogicalID { get; set; }

    /// <summary>A copy the caller may change: the metadata cache hands the same stored app to every request.</summary>
    public App Clone() => (App)MemberwiseClone();
}
