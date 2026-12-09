namespace PowerBase.API.Models.Apps;

/// <summary>PUT /apps/{id}/timezone. <paramref name="TimeZoneId"/> is an IANA id from GET /api/v1/timezones.</summary>
public record ChangeAppTimeZoneRequest(string TimeZoneId);

/// <summary>The zone now in force and the one before it; <paramref name="Changed"/> is false when the app already had that zone.</summary>
public record ChangeAppTimeZoneResponse(string TimeZoneId, string PreviousTimeZoneId, bool Changed);
