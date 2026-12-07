using System.Text.Json;
using System.Text.Json.Nodes;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines.Outlook;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Pipelines;

/// <summary>
/// Outlook Calendar Event steps (Quickbase parity, live 2026-12-04): Create / Update / Delete a Calendar Event, Search Calendar Events,
/// Look Up a Calendar Event and Fetch a Linked Calendar Event. Each event output has Quickbase's calendar_event shape.
/// </summary>
public partial class PipelineEngine
{
    private IOutlookCalendarClient Calendar() => _serviceProvider.GetService(typeof(IOutlookCalendarClient)) as IOutlookCalendarClient
        ?? throw new InvalidOperationException("Microsoft Outlook is not available on this server.");

    private static OutlookCalendarMapper.EventValues CalendarValues(OutlookStepConfig c, Func<string?, string> eval)
    {
        string? E(string? template) => template == null ? null : eval(template);
        return new OutlookCalendarMapper.EventValues(
            E(c.Subject), E(c.Attendees), c.Body == null ? null : OutlookEmailMapper.FormatHtmlField(eval(c.Body)), E(c.BodyContentType), E(c.Importance), E(c.IsAllDay), E(c.Start), E(c.End),
            E(c.TimeZone), E(c.IsReminderOn), E(c.ReminderMinutesBeforeStart),
            new OutlookCalendarMapper.LocationValues(E(c.LocationDisplayName), E(c.LocationEmailAddress), E(c.LocationUri), E(c.LocationType),
                E(c.LocationCity), E(c.LocationCountryOrRegion), E(c.LocationPostalCode), E(c.LocationState), E(c.LocationStreet),
                E(c.LocationAccuracy), E(c.LocationAltitude), E(c.LocationAltitudeAccuracy), E(c.LocationLatitude), E(c.LocationLongitude)),
            E(c.IsOnlineMeeting), E(c.OnlineMeetingProvider));
    }

    /// <summary>What Quickbase records as the step's input: the mapped values that are set (strings, as typed).</summary>
    /// <summary>
    /// The history Input of a Create / Update: the values as Quickbase coerces them before sending (live, 2026-12-07) — booleans as
    /// true / false, dates as "yyyy-MM-ddTHH:mm:ss+zz:zz" (no offset → +00:00), whole numbers and coordinates as numbers; a Create also
    /// lists the defaults it sends (importance "normal", is_all_day false, is_reminder_on false).
    /// </summary>
    private static Dictionary<string, object?> CalendarInput(OutlookCalendarMapper.EventValues v, string? calendar, bool isCreate = false)
    {
        var input = new Dictionary<string, object?>();
        static bool Has(string? value) => !string.IsNullOrWhiteSpace(value);
        void Add(string key, string? value) { if (Has(value)) input[key] = value!.Trim(); }
        void Bool(string key, string? value, bool? fallback) { if (Has(value)) input[key] = OutlookCalendarMapper.Flag(value, key); else if (fallback != null) input[key] = fallback; }
        void Date(string key, string? value)
        {
            if (!Has(value)) return;
            input[key] = DateTimeOffset.TryParse(value!.Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d)
                ? d.ToString("yyyy-MM-dd'T'HH:mm:ssK", System.Globalization.CultureInfo.InvariantCulture).Replace("Z", "+00:00") : value!.Trim();
        }
        object? Number(string? value) => double.TryParse(value?.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? (n == Math.Floor(n) && Math.Abs(n) < 1e15 ? (object)(long)n : n) : value?.Trim();
        Add("calendar", calendar);
        Add("subject", v.Subject); Add("attendees", v.Attendees);
        if (v.Body != null) input["body"] = v.Body;
        Add("body_content_type", v.BodyContentType);
        if (Has(v.Importance)) input["importance"] = v.Importance!.Trim(); else if (isCreate) input["importance"] = "normal";
        Bool("is_all_day", v.IsAllDay, isCreate ? false : null);
        Date("start", v.Start); Date("end", v.End); Add("time_zone", v.TimeZone);
        Bool("is_reminder_on", v.IsReminderOn, isCreate ? false : null);
        if (Has(v.ReminderMinutes)) input["reminder_minutes_before_start"] = Number(v.ReminderMinutes);
        if (!v.Location.IsEmpty)
        {
            var l = v.Location;
            var location = new Dictionary<string, object?>();
            void Text(string key, string? value) { if (Has(value)) location[key] = value!.Trim(); }
            void Coord(string key, string? value) { if (Has(value)) location[key] = Number(value); }
            Text("display_name", l.DisplayName); Text("location_email_address", l.EmailAddress); Text("location_uri", l.Uri);
            Text("location_type", l.Type); Text("city", l.City); Text("country_or_region", l.CountryOrRegion); Text("postal_code", l.PostalCode);
            Text("state", l.State); Text("street", l.Street);
            Coord("accuracy", l.Accuracy); Coord("altitude", l.Altitude); Coord("altitude_accuracy", l.AltitudeAccuracy);
            Coord("latitude", l.Latitude); Coord("longitude", l.Longitude);
            input["location"] = location;
        }
        Bool("is_online_meeting", v.IsOnlineMeeting, null); Add("online_meeting_provider", v.OnlineMeetingProvider);
        return input;
    }

    private async Task<string> RunOutlookCreateCalendarEventAsync(OutlookStepContext c)
    {
        var values = CalendarValues(c.Config, c.Eval);
        var calendar = NullIfBlank(c.Eval(c.Config.CalendarId));
        c.StepRun.InputContext = SerializeAndSanitizeAudit(CalendarInput(values, calendar, isCreate: true));
        var graphEvent = OutlookCalendarMapper.BuildGraphEvent(values, isCreate: true);
        var created = OutlookCalendarMapper.MapEvent(await Calendar().CreateEventAsync(await c.Token(), calendar, graphEvent, c.Ct));
        await LinkCalendarEventAsync(c, created);
        return created.ToJsonString();
    }

    private async Task<string> RunOutlookUpdateCalendarEventAsync(OutlookStepContext c)
    {
        var id = ResolveCalendarTarget(c, "Update a Calendar Event");
        var values = CalendarValues(c.Config, c.Eval);
        var input = CalendarInput(values, null);
        input["id"] = id;
        c.StepRun.InputContext = SerializeAndSanitizeAudit(input);
        var changes = OutlookCalendarMapper.BuildGraphEvent(values, isCreate: false);
        var token = await c.Token();
        var updated = OutlookCalendarMapper.MapEvent(changes.Count == 0 ? await Calendar().GetEventAsync(token, id, c.Ct) : await Calendar().UpdateEventAsync(token, id, changes, c.Ct));
        await LinkCalendarEventAsync(c, updated);
        return updated.ToJsonString();
    }

    private async Task<string> RunOutlookDeleteCalendarEventAsync(OutlookStepContext c)
    {
        var id = ResolveCalendarTarget(c, "Delete a Calendar Event");
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new Dictionary<string, object?> { ["id"] = id });
        await Calendar().DeleteEventAsync(await c.Token(), id, c.Ct);
        return "null";  // Quickbase's object_result of a delete is null (live, 2026-12-07)
    }

    private async Task<string> RunOutlookLookUpCalendarEventAsync(OutlookStepContext c)
    {
        var id = c.Eval(c.Config.EventId).Trim();
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new Dictionary<string, object?> { ["id"] = id });
        if (id.Length == 0) throw new InvalidOperationException("Validation error: {'id': 'required field'}");
        var found = OutlookCalendarMapper.MapEvent(await Calendar().GetEventAsync(await c.Token(), id, c.Ct));
        await LinkCalendarEventAsync(c, found);
        return found.ToJsonString();
    }

    /// <summary>
    /// Fetch a Linked Calendar Event (Quickbase parity, live 2026-12-04). Its "Calendar Event" select names a step:
    /// - a Create / Update / Look Up a Calendar Event step (or a calendar trigger): that event, read again;
    /// - a Search Calendar Events step or a loop over one: an empty output, without reading anything;
    /// - any other resource step (a record step, a loop over records): the event linked to that resource with "Link (advanced)",
    ///   in this or any earlier run of the tenant's PowerFlows (the newest link wins). No live linked event → an empty output.
    /// </summary>
    private async Task<string> RunOutlookFetchCalendarEventAsync(OutlookStepContext c)
    {
        var selected = SelectedStep(c, c.Config.TargetStepId);
        if (selected == null) throw new InvalidOperationException("Required link lookup resource is not specified");
        var target = CalendarTargetStep(c);
        if (target?.Subtype == OutlookCalendarStepTypes.SEARCH)
        {
            c.StepRun.InputContext = SerializeAndSanitizeAudit(new Dictionary<string, object?>());
            return new JsonObject().ToJsonString();
        }
        if (target != null && OutlookCalendarStepTypes.ExportsEvent(target.Subtype))
        {
            var id = ResolveCalendarTarget(c, "Fetch a Linked Calendar Event");
            c.StepRun.InputContext = SerializeAndSanitizeAudit(new Dictionary<string, object?> { ["id"] = id });
            return OutlookCalendarMapper.MapEvent(await Calendar().GetEventAsync(await c.Token(), id, c.Ct)).ToJsonString();
        }

        var from = LinkResource(c, selected);
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new Dictionary<string, object?>());
        if (from == null || Links() is not { } links) return new JsonObject().ToJsonString();
        var linked = await links.FindLinkedAsync(from, CALENDAR_CHANNEL, CALENDAR_RESOURCE, c.Ct);
        if (linked == null) return new JsonObject().ToJsonString();
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new Dictionary<string, object?> { ["id"] = linked.Id });
        try { return OutlookCalendarMapper.MapEvent(await Calendar().GetEventAsync(await c.Token(), linked.Id, c.Ct)).ToJsonString(); }
        catch (OutlookRemoteException) { return new JsonObject().ToJsonString(); }  // the linked event no longer exists
    }

    private const string CALENDAR_CHANNEL = "microsoft-outlook";
    private const string CALENDAR_RESOURCE = "calendar_event";
    private const string RECORD_CHANNEL = "powerbase";
    private const string RECORD_RESOURCE = "record";

    /// <summary>Record steps whose record "Link (advanced)" can point at (as the step picker lists them).</summary>
    internal static readonly HashSet<string> RecordResourceSubtypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "new-event", "record-added", "record-updated", "record-deleted", "new-bulk-event", "bulk", "search-records",
        "look-up-record", "create-record", "update-record"
    };

    private IPipelineResourceLinkRepository? Links() =>
        _serviceProvider.GetService(typeof(IPipelineResourceLinkRepository)) as IPipelineResourceLinkRepository;

    private static PipelineStep? SelectedStep(OutlookStepContext c, string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : c.AllSteps.FirstOrDefault(s => string.Equals(s.RefId, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.Id.ToString(), key, StringComparison.OrdinalIgnoreCase) || string.Equals(s.PublicId.ToString(), key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The resource instance a step holds in this run, as a link side: a record (its table and record id) or a calendar event.
    /// A loop stands for its current item. Null when the step has no such resource or it is not set.
    /// </summary>
    private PipelineResourceRef? LinkResource(OutlookStepContext c, PipelineStep step)
    {
        var source = step;
        if (step.Type == "loop")
        {
            var over = ReadOutlookLoopSource(step.ConfigJson);
            source = c.AllSteps.FirstOrDefault(s => s.RefId == over || s.Id.ToString() == over
                || string.Equals(s.PublicId.ToString(), over, StringComparison.OrdinalIgnoreCase)) ?? step;
        }
        string Value(string path)
        {
            var text = EvaluateTokens("{{" + step.RefId + "." + path + "}}", c.PayloadJson, c.ExecutionPath, c.AllSteps).Trim();
            return text.StartsWith("{{", StringComparison.Ordinal) ? "" : text;
        }
        if (OutlookCalendarStepTypes.ExportsEvent(source.Subtype) || source.Subtype == OutlookCalendarStepTypes.SEARCH)
            return Value("id") is { Length: > 0 } eventId ? new PipelineResourceRef(CALENDAR_CHANNEL, CALENDAR_RESOURCE, "", eventId) : null;
        if (!RecordResourceSubtypes.Contains(source.Subtype ?? "")) return null;
        Guid? table;
        try { using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(source.ConfigJson) ? "{}" : source.ConfigJson); table = ReadStepTableId(document.RootElement); }
        catch (JsonException) { table = null; }
        var recordId = Value("RecordPublicId") is { Length: > 0 } publicId ? publicId : Value("id");
        return table is Guid tableId && recordId.Length > 0
            ? new PipelineResourceRef(RECORD_CHANNEL, RECORD_RESOURCE, tableId.ToString("D"), recordId)
            : null;
    }

    /// <summary>Link (advanced) of Create / Update / Look Up a Calendar Event: the event becomes linked to the chosen step's resource.</summary>
    private async Task LinkCalendarEventAsync(OutlookStepContext c, JsonObject calendarEvent)
    {
        var linkStep = SelectedStep(c, c.Config.LinkStepId);
        if (linkStep == null || calendarEvent["id"]?.GetValue<string>() is not { Length: > 0 } eventId || Links() is not { } links) return;
        if (LinkResource(c, linkStep) is not { } other) return;
        await links.LinkAsync(new PipelineResourceRef(CALENDAR_CHANNEL, CALENDAR_RESOURCE, "", eventId), other, c.Ct);
        // Quickbase logs the link as its own "Linked Resources" entry (side_a the event, side_b the record; live 2026-12-04);
        // the history shows it beside the step's output.
        calendarEvent[LINKED_RESOURCES_KEY] = new JsonObject
        {
            ["side_a"] = new JsonObject { ["channel"] = CALENDAR_CHANNEL, ["resource"] = CALENDAR_RESOURCE, ["id"] = eventId },
            ["side_b"] = new JsonObject { ["channel"] = other.Channel, ["resource"] = other.Resource, ["id"] = other.Id }
        };
    }

    /// <summary>Output key that carries a step's "Linked Resources" to the history (not part of the event).</summary>
    public const string LINKED_RESOURCES_KEY = "_linked";

    private async Task<string> RunOutlookSearchCalendarEventsAsync(OutlookStepContext c)
    {
        var query = c.Eval(c.Config.Query).Trim();
        var calendar = NullIfBlank(c.Eval(c.Config.CalendarId));
        var limit = c.Config.LimitValue();
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new { Calendar = calendar, Subject = query, Limit = limit, Filters = OutlookFilterInput(c.Step) });
        var filter = OutlookFilter(c.Step, c.Eval);
        var found = limit == 0 ? [] : await Calendar().SearchEventsAsync(await c.Token(), calendar, query, filter == null ? limit : null, c.Ct);
        var items = found.Select(OutlookCalendarMapper.MapEvent).Where(item => filter == null || filter.Matches(Element(item), c.Step.RefId));
        if (filter != null && limit is > 0) items = items.Take(limit.Value);
        return OutlookList(items.ToList());
    }

    /// <summary>The step chosen in the "Calendar Event" select (a loop resolves to the search it goes over).</summary>
    private static PipelineStep? CalendarTargetStep(OutlookStepContext c)
    {
        var key = c.Config.TargetStepId;
        if (string.IsNullOrWhiteSpace(key)) return null;
        var target = c.AllSteps.FirstOrDefault(s => string.Equals(s.RefId, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.Id.ToString(), key, StringComparison.OrdinalIgnoreCase) || string.Equals(s.PublicId.ToString(), key, StringComparison.OrdinalIgnoreCase));
        if (target?.Type == "loop")
        {
            var source = ReadOutlookLoopSource(target.ConfigJson);
            target = c.AllSteps.FirstOrDefault(s => s.RefId == source || s.Id.ToString() == source
                || string.Equals(s.PublicId.ToString(), source, StringComparison.OrdinalIgnoreCase));
        }
        return target;
    }

    /// <summary>The event id of the step an Update / Delete / Fetch acts on; Quickbase's "Missing target resource" when there is none.</summary>
    private string ResolveCalendarTarget(OutlookStepContext c, string stepName)
    {
        var target = CalendarTargetStep(c);
        if (target == null || !(OutlookCalendarStepTypes.ExportsEvent(target.Subtype) || target.Subtype is OutlookCalendarStepTypes.SEARCH or OutlookCalendarStepTypes.FETCH_LINK))
            throw new InvalidOperationException("Validation error: Missing target resource");
        var id = EvaluateTokens("{{" + target.RefId + ".id}}", c.PayloadJson, c.ExecutionPath, c.AllSteps).Trim();
        if (id.Length == 0 || id.StartsWith("{{", StringComparison.Ordinal))
            // A Fetch a Linked Calendar Event that found nothing outputs {}: Quickbase's message for that target (live, 2026-12-07).
            throw new InvalidOperationException(target.Subtype == OutlookCalendarStepTypes.FETCH_LINK && !id.StartsWith("{{", StringComparison.Ordinal)
                ? "Validation error: This step requires a target, but the supplied one is an empty object"
                : "Validation error: Missing target resource");
        return id;
    }
}
