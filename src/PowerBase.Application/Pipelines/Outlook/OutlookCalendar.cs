using System.Globalization;
using System.Text.Json.Nodes;

namespace PowerBase.Application.Pipelines.Outlook;

/// <summary>Step subtypes of the Outlook "Calendar Event" resource (Quickbase microsoft-outlook / calendar_event parity).</summary>
public static class OutlookCalendarStepTypes
{
    public const string EVENT_CREATED = "outlook-calendar-event-created";
    public const string EVENT_UPDATED = "outlook-calendar-event-updated";
    public const string EVENT_DELETED = "outlook-calendar-event-deleted";
    public const string CREATE = "outlook-create-calendar-event";
    public const string UPDATE = "outlook-update-calendar-event";
    public const string DELETE = "outlook-delete-calendar-event";
    public const string SEARCH = "outlook-search-calendar-events";
    public const string FETCH_LINK = "outlook-fetch-calendar-event";
    public const string LOOKUP = "outlook-lookup-calendar-event";

    public static bool IsTrigger(string? subtype) => subtype is EVENT_CREATED or EVENT_UPDATED or EVENT_DELETED;

    public static bool IsStep(string? subtype) => subtype is CREATE or UPDATE or DELETE or SEARCH or FETCH_LINK or LOOKUP;

    /// <summary>Steps whose output is one calendar event: Update / Delete / Fetch a Linked Calendar Event can act on them.</summary>
    public static bool ExportsEvent(string? subtype) => subtype is CREATE or UPDATE or LOOKUP or EVENT_CREATED or EVENT_UPDATED or EVENT_DELETED;

    /// <summary>Graph change type of a calendar trigger.</summary>
    public static string ChangeType(string subtype) => subtype switch
    {
        EVENT_CREATED => "created",
        EVENT_UPDATED => "updated",
        EVENT_DELETED => "deleted",
        _ => throw new ArgumentOutOfRangeException(nameof(subtype))
    };
}

/// <summary>One Outlook calendar of the account (the Calendar select: label = name, value = id).</summary>
public sealed record OutlookCalendarInfo(string Id, string Name);

/// <summary>Microsoft Graph calendar operations used by the Calendar Event steps (delegated access token).</summary>
public interface IOutlookCalendarClient
{
    Task<IReadOnlyList<OutlookCalendarInfo>> ListCalendarsAsync(string accessToken, CancellationToken ct);
    /// <summary>Outlook's supported time zones (id = Windows name, name = display name).</summary>
    Task<IReadOnlyList<OutlookCalendarInfo>> ListTimeZonesAsync(string accessToken, CancellationToken ct);
    Task<JsonObject> GetEventAsync(string accessToken, string eventId, CancellationToken ct);
    Task<JsonObject> CreateEventAsync(string accessToken, string? calendarId, JsonObject graphEvent, CancellationToken ct);
    Task<JsonObject> UpdateEventAsync(string accessToken, string eventId, JsonObject changes, CancellationToken ct);
    Task DeleteEventAsync(string accessToken, string eventId, CancellationToken ct);
    /// <summary>Events whose subject contains <paramref name="subject"/> (all events when blank), in the calendar or the default one.</summary>
    Task<IReadOnlyList<JsonObject>> SearchEventsAsync(string accessToken, string? calendarId, string? subject, int? limit, CancellationToken ct);
}

/// <summary>
/// Converts Microsoft Graph events into Quickbase's calendar_event export (live run 2026-12-04, see
/// test-data/outlook/qb-outlook-reference.md) and builds the Graph event a Create / Update step sends.
/// </summary>
public static class OutlookCalendarMapper
{
    public const string EventSelect =
        "id,subject,attendees,bodyPreview,body,importance,isAllDay,start,end,isReminderOn,reminderMinutesBeforeStart,location,locations," +
        "isOnlineMeeting,onlineMeetingProvider,onlineMeetingUrl,onlineMeeting,organizer,createdDateTime,lastModifiedDateTime";

    public static JsonObject MapEvent(JsonObject e)
    {
        string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        bool Bool(string name) => e[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        JsonObject Address(JsonNode? node) => new()
        {
            ["name"] = Str((node as JsonObject)?["name"]),
            ["address"] = Str((node as JsonObject)?["address"])
        };

        var attendees = new JsonArray();
        foreach (var a in (e["attendees"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var status = a["status"] as JsonObject;
            attendees.Add(new JsonObject
            {
                // Quickbase's schema types it boolean: any attendee type ("required", "optional", "resource") prints True.
                ["type"] = !string.IsNullOrEmpty(Str(a["type"])),
                ["status"] = new JsonObject { ["response"] = Str(status?["response"]), ["time"] = Str(status?["time"]) },
                ["email_address"] = Address(a["emailAddress"])
            });
        }

        var body = e["body"] as JsonObject;
        var start = e["start"] as JsonObject;
        var result = new JsonObject
        {
            ["id"] = Str(e["id"]),
            ["subject"] = Str(e["subject"]),
            ["attendees"] = attendees,
            ["body_preview"] = Str(e["bodyPreview"]),
            ["body"] = Str(body?["content"]),
            ["body_content_type"] = Str(body?["contentType"]),
            ["importance"] = Str(e["importance"]),
            ["is_all_day"] = Bool("isAllDay"),
            ["start"] = EventTime(start),
            ["end"] = EventTime(e["end"] as JsonObject),
            ["time_zone"] = Str(start?["timeZone"]),
            ["is_reminder_on"] = Bool("isReminderOn"),
            ["reminder_minutes_before_start"] = e["reminderMinutesBeforeStart"] is JsonValue r && r.TryGetValue<int>(out var minutes) ? minutes : null,
            ["location"] = MapLocation(e["location"] as JsonObject),
            ["locations"] = new JsonArray((e["locations"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(l => (JsonNode)MapLocation(l)).ToArray()),
            ["is_online_meeting"] = Bool("isOnlineMeeting"),
            ["online_meeting_provider"] = Str(e["onlineMeetingProvider"])
        };
        if (Str(e["onlineMeetingUrl"]) is { Length: > 0 } meetingUrl) result["online_meeting_url"] = meetingUrl;
        if (e["organizer"] is JsonObject organizer) result["organizer"] = new JsonObject { ["email_address"] = Address(organizer["emailAddress"]) };
        if (e["onlineMeeting"] is JsonObject meeting && Str(meeting["joinUrl"]) is { Length: > 0 } joinUrl)
            result["online_meeting"] = new JsonObject { ["join_url"] = joinUrl };
        result["created_at"] = OutlookEmailMapper.IsoDateTime(Str(e["createdDateTime"]));
        result["updated_at"] = OutlookEmailMapper.IsoDateTime(Str(e["lastModifiedDateTime"]));
        return result;
    }

    /// <summary>Graph {dateTime, timeZone} (read in UTC) → "2026-12-10T04:30:00+00:00".</summary>
    internal static string? EventTime(JsonObject? time)
    {
        var text = time?["dateTime"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (string.IsNullOrWhiteSpace(text)) return null;
        var zone = time?["timeZone"] is JsonValue z && z.TryGetValue<string>(out var tz) ? tz : "UTC";
        if (!string.Equals(zone, "UTC", StringComparison.OrdinalIgnoreCase)) return text;
        return OutlookEmailMapper.IsoDateTime(text.EndsWith('Z') ? text : text + "Z");
    }

    /// <summary>
    /// Graph location → Quickbase calendar_event_location (live, 2026-12-07). Key order: display_name, location_uri, location_type,
    /// city, country_or_region, postal_code, state, street, then the coordinates that are set. When a URI, any address part or a
    /// coordinate is set, display_name, location_uri and the five address keys are always written (null when blank); otherwise
    /// only display_name (null when blank) and location_type.
    /// </summary>
    public static JsonObject MapLocation(JsonObject? l)
    {
        string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
        var address = l?["address"] as JsonObject;
        var coordinates = l?["coordinates"] as JsonObject;
        var coords = new List<(string Key, double Value)>();
        void AddNumber(string key, JsonNode? node) { if (node is JsonValue v && v.TryGetValue<double>(out var d)) coords.Add((key, d)); }
        AddNumber("accuracy", coordinates?["accuracy"]);
        AddNumber("altitude", coordinates?["altitude"]);
        AddNumber("altitude_accuracy", coordinates?["altitudeAccuracy"]);
        AddNumber("latitude", coordinates?["latitude"]);
        AddNumber("longitude", coordinates?["longitude"]);
        var uri = Str(l?["locationUri"]);
        var hasAddress = address != null && address.Any(kv => Str(kv.Value) != null);
        var result = new JsonObject { ["display_name"] = Str(l?["displayName"]) };
        if (uri == null && !hasAddress && coords.Count == 0)
        {
            result["location_type"] = Str(l?["locationType"]) ?? "default";
            return result;
        }
        result["location_uri"] = uri;
        result["location_type"] = Str(l?["locationType"]) ?? "default";
        result["city"] = Str(address?["city"]);
        result["country_or_region"] = Str(address?["countryOrRegion"]);
        result["postal_code"] = Str(address?["postalCode"]);
        result["state"] = Str(address?["state"]);
        result["street"] = Str(address?["street"]);
        foreach (var (key, value) in coords) result[key] = value;
        return result;
    }

    /// <summary>The values a Create / Update step maps (already rendered); blank ones are left out.</summary>
    public sealed record EventValues(
        string? Subject, string? Attendees, string? Body, string? BodyContentType, string? Importance, string? IsAllDay,
        string? Start, string? End, string? TimeZone, string? IsReminderOn, string? ReminderMinutes, LocationValues Location,
        string? IsOnlineMeeting, string? OnlineMeetingProvider);

    public sealed record LocationValues(
        string? DisplayName, string? EmailAddress, string? Uri, string? Type, string? City, string? CountryOrRegion, string? PostalCode,
        string? State, string? Street, string? Accuracy, string? Altitude, string? AltitudeAccuracy, string? Latitude, string? Longitude)
    {
        public bool IsEmpty => new[] { DisplayName, EmailAddress, Uri, Type, City, CountryOrRegion, PostalCode, State, Street, Accuracy, Altitude, AltitudeAccuracy, Latitude, Longitude }
            .All(string.IsNullOrWhiteSpace);
    }

    /// <summary>
    /// The Graph event for the mapped values. Create checks the required fields first (Quickbase: "Validation error: {'subject': 'required field'}").
    /// Without a Time zone the start / end keep their own offset (sent in UTC); with one, their offset is dropped and the clock time is read in that zone.
    /// </summary>
    public static JsonObject BuildGraphEvent(EventValues v, bool isCreate)
    {
        static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        if (isCreate)
        {
            var missing = new List<string>();
            if (Blank(v.Subject) == null) missing.Add("subject");
            if (Blank(v.Body) == null) missing.Add("body");
            if (Blank(v.Start) == null) missing.Add("start");
            if (Blank(v.End) == null) missing.Add("end");
            if (missing.Count > 0)
                throw new InvalidOperationException("Validation error: {" + string.Join(", ", missing.Select(m => $"'{m}': 'required field'")) + "}");
        }

        var e = new JsonObject();
        if (Blank(v.Subject) is { } subject) e["subject"] = subject;
        if (Blank(v.Attendees) is { } attendees)
            e["attendees"] = new JsonArray(attendees.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(a => (JsonNode)new JsonObject { ["emailAddress"] = new JsonObject { ["address"] = a }, ["type"] = "required" }).ToArray());
        if (v.Body != null && (isCreate || Blank(v.Body) != null))
        {
            var type = Blank(v.BodyContentType) ?? "HTML";
            e["body"] = new JsonObject
            {
                // Quickbase passes any other value on as it is (Graph: "Requested value 'markdown' was not found.", live 2026-12-07).
                ["contentType"] = type.Equals("text", StringComparison.OrdinalIgnoreCase) ? "text"
                    : type.Equals("html", StringComparison.OrdinalIgnoreCase) ? "html" : type,
                ["content"] = v.Body
            };
        }
        if (Blank(v.Importance) is { } importance) e["importance"] = Allowed(importance, "importance", "low", "normal", "high");
        if (Flag(v.IsAllDay, "is_all_day") is { } allDay) e["isAllDay"] = allDay;
        var zone = Blank(v.TimeZone);
        if (Blank(v.Start) is { } start) e["start"] = GraphTime(start, zone, "start");
        if (Blank(v.End) is { } end) e["end"] = GraphTime(end, zone, "end");
        if (Flag(v.IsReminderOn, "is_reminder_on") is { } reminder) e["isReminderOn"] = reminder;
        if (Blank(v.ReminderMinutes) is { } minutes)
            e["reminderMinutesBeforeStart"] = int.TryParse(minutes, NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m
                : double.TryParse(minutes, NumberStyles.Float, CultureInfo.InvariantCulture, out var dm) && dm == Math.Floor(dm) && Math.Abs(dm) < int.MaxValue ? (int)dm
                : throw new InvalidOperationException("Validation error: in field **reminder_minutes_before_start**: field 'reminder_minutes_before_start' could not be coerced; must be of integer type");
        if (!v.Location.IsEmpty) e["location"] = GraphLocation(v.Location);
        if (Flag(v.IsOnlineMeeting, "is_online_meeting") is { } online) e["isOnlineMeeting"] = online;
        if (Blank(v.OnlineMeetingProvider) is { } provider) e["onlineMeetingProvider"] = provider;
        return e;
    }

    private static string Allowed(string value, string field, params string[] allowed) =>
        allowed.FirstOrDefault(a => a.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? value;

    /// <summary>Quickbase's boolean coercion (live, 2026-12-07): true / yes / y / 1 (trimmed, any case) are true, anything else false, never an error.</summary>
    public static bool? Flag(string? value, string field)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        return text.ToLowerInvariant() is "true" or "yes" or "y" or "1";
    }

    internal static JsonObject GraphTime(string value, string? zone, string field)
    {
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            throw new InvalidOperationException($"Validation error: in field **{field}**: Validation error: Invalid date/time value: {value}");
        if (zone != null)
            return new JsonObject { ["dateTime"] = parsed.DateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), ["timeZone"] = zone };
        return new JsonObject { ["dateTime"] = parsed.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), ["timeZone"] = "UTC" };
    }

    private static JsonObject GraphLocation(LocationValues l)
    {
        static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        var location = new JsonObject();
        if (Blank(l.DisplayName) is { } name) location["displayName"] = name;
        if (Blank(l.EmailAddress) is { } email) location["locationEmailAddress"] = email;
        if (Blank(l.Uri) is { } uri) location["locationUri"] = uri;
        location["locationType"] = Blank(l.Type) ?? "default";
        var address = new JsonObject();
        if (Blank(l.City) is { } city) address["city"] = city;
        if (Blank(l.CountryOrRegion) is { } country) address["countryOrRegion"] = country;
        if (Blank(l.PostalCode) is { } postal) address["postalCode"] = postal;
        if (Blank(l.State) is { } state) address["state"] = state;
        if (Blank(l.Street) is { } street) address["street"] = street;
        if (address.Count > 0) location["address"] = address;
        var coordinates = new JsonObject();
        void Number(string key, string? value, string field)
        {
            if (Blank(value) is not { } text) return;
            coordinates[key] = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? d : throw new InvalidOperationException($"Validation error: in field **{field}**: not a valid number");
        }
        Number("accuracy", l.Accuracy, "accuracy");
        Number("altitude", l.Altitude, "altitude");
        Number("altitudeAccuracy", l.AltitudeAccuracy, "altitude_accuracy");
        Number("latitude", l.Latitude, "latitude");
        Number("longitude", l.Longitude, "longitude");
        if (coordinates.Count > 0) location["coordinates"] = coordinates;
        return location;
    }
}
