namespace PowerBase.Application.Apps.Commands.ChangeAppTimeZone;

/// <summary>Changes the app's time zone on purpose (App Properties). <paramref name="TimeZoneId"/> is an IANA id; a Windows id or a
/// Quickbase label is accepted too and stored as its IANA id.</summary>
public record ChangeAppTimeZoneCommand(Guid AppPublicId, string TimeZoneId);

/// <summary><see cref="Changed"/> is false when the app already had that zone (nothing was written or audited).</summary>
public record ChangeAppTimeZoneResult(string TimeZoneId, string PreviousTimeZoneId, bool Changed);
