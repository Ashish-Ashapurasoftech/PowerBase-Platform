using System.Text.Json.Nodes;
using FluentAssertions;
using PowerBase.API.Pipelines;
using PowerBase.Application.Pipelines;
using PowerBase.Application.Pipelines.Outlook;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>
/// Quickbase "Microsoft Outlook" Calendar Event steps. Expected values are what the live Quickbase pipelines "Calendar Event Actions"
/// and "Calendar Event Created / Deleted Alert" (ysl realm, 2026-12-04) produced — see test-data/outlook/qb-outlook-reference.md.
/// </summary>
public class OutlookCalendarTests
{
    private static JsonObject GraphEvent(bool withAddress = true) => JsonNode.Parse($$"""
    {
      "id": "AQMk-event-1=",
      "subject": "Team Sync",
      "attendees": [ { "type": "required", "status": { "response": "none", "time": "0001-01-01T00:00:00Z" },
                       "emailAddress": { "name": "meet", "address": "meet@kristatech.com" } } ],
      "bodyPreview": "Agenda line 1\r\n\r\nLine 2",
      "body": { "contentType": "html", "content": "<html><body><p>Agenda line 1</p></body></html>" },
      "importance": "high", "isAllDay": false,
      "start": { "dateTime": "2026-12-10T04:30:00.0000000", "timeZone": "UTC" },
      "end": { "dateTime": "2026-12-10T05:00:00.0000000", "timeZone": "UTC" },
      "isReminderOn": true, "reminderMinutesBeforeStart": 20,
      "location": {{(withAddress
          ? """{ "displayName": "Room 4", "locationUri": "", "locationType": "default", "address": { "city": "Ahmedabad", "street": "" } }"""
          : """{ "displayName": "", "locationType": "default", "uniqueIdType": "unknown", "address": {}, "coordinates": {} }""")}},
      "locations": [],
      "isOnlineMeeting": false, "onlineMeetingProvider": "unknown", "onlineMeetingUrl": null, "onlineMeeting": null,
      "organizer": { "emailAddress": { "name": "Dipak Rathod", "address": "outlook_9A42D51AF13D176E@outlook.com" } },
      "createdDateTime": "2026-12-04T13:44:36.9325606Z",
      "lastModifiedDateTime": "2026-12-04T13:44:38.0333343Z"
    }
    """)!.AsObject();

    [Fact]
    public void MapEvent_GraphEvent_HasQuickbaseCalendarEventShape()
    {
        var mapped = OutlookCalendarMapper.MapEvent(GraphEvent(withAddress: false));

        mapped.Select(kv => kv.Key).Should().Equal("id", "subject", "attendees", "body_preview", "body", "body_content_type", "importance",
            "is_all_day", "start", "end", "time_zone", "is_reminder_on", "reminder_minutes_before_start", "location", "locations",
            "is_online_meeting", "online_meeting_provider", "organizer", "created_at", "updated_at");
        mapped["start"]!.GetValue<string>().Should().Be("2026-12-10T04:30:00+00:00");
        mapped["end"]!.GetValue<string>().Should().Be("2026-12-10T05:00:00+00:00");
        mapped["time_zone"]!.GetValue<string>().Should().Be("UTC");
        mapped["reminder_minutes_before_start"]!.GetValue<int>().Should().Be(20);
        mapped["attendees"]![0]!.ToJsonString().Should().Be(
            """{"type":true,"status":{"response":"none","time":"0001-01-01T00:00:00Z"},"email_address":{"name":"meet","address":"meet@kristatech.com"}}""");
        mapped["organizer"]!.ToJsonString().Should().Be(
            """{"email_address":{"name":"Dipak Rathod","address":"outlook_9A42D51AF13D176E@outlook.com"}}""");
        mapped["location"]!.ToJsonString().Should().Be("""{"display_name":null,"location_type":"default"}""");
    }

    [Fact]
    public void MapLocation_WithAddress_UsesQuickbaseKeyOrderAndNullFill()
    {
        var mapped = OutlookCalendarMapper.MapEvent(GraphEvent(withAddress: true));

        mapped["location"]!.ToJsonString().Should().Be(
            """{"display_name":"Room 4","location_uri":null,"location_type":"default","city":"Ahmedabad","country_or_region":null,"postal_code":null,"state":null,"street":null}""");
    }

    [Theory]
    [InlineData("""{"displayName":"Room","locationType":"default","locationEmailAddress":"r@x.com","address":{}}""",
        """{"display_name":"Room","location_type":"default"}""")]
    [InlineData("""{"displayName":"","locationType":"default"}""", """{"display_name":null,"location_type":"default"}""")]
    [InlineData("""{"displayName":"Hall","locationUri":"http://u","locationType":"default"}""",
        """{"display_name":"Hall","location_uri":"http://u","location_type":"default","city":null,"country_or_region":null,"postal_code":null,"state":null,"street":null}""")]
    [InlineData("""{"displayName":"","locationType":"default","coordinates":{"latitude":23.02,"longitude":72.57}}""",
        """{"display_name":null,"location_uri":null,"location_type":"default","city":null,"country_or_region":null,"postal_code":null,"state":null,"street":null,"latitude":23.02,"longitude":72.57}""")]
    public void MapLocation_MatchesQuickbase(string graph, string expected) =>
        OutlookCalendarMapper.MapLocation(System.Text.Json.Nodes.JsonNode.Parse(graph) as System.Text.Json.Nodes.JsonObject).ToJsonString().Should().Be(expected);

    [Fact]
    public void MapEvent_NoOnlineMeeting_LeavesOutOnlineMeetingKeys()
    {
        var mapped = OutlookCalendarMapper.MapEvent(GraphEvent());
        mapped.ContainsKey("online_meeting").Should().BeFalse();
        mapped.ContainsKey("online_meeting_url").Should().BeFalse();
    }

    private static OutlookCalendarMapper.EventValues Values(string? subject = "Team Sync", string? body = "<p>x</p>", string? start = "2026-12-10T10:00:00+05:30",
        string? end = "2026-12-10T10:30:00+05:30", string? isAllDay = null, string? reminder = null) =>
        new(subject, null, body, "HTML", "high", isAllDay, start, end, null, "true", reminder,
            new OutlookCalendarMapper.LocationValues("Room 4", null, null, "conferenceRoom", "Ahmedabad", null, null, null, null, null, null, null, null, null),
            null, null);

    [Fact]
    public void BuildGraphEvent_Create_MissingRequired_ThrowsQuickbaseValidationError()
    {
        var act = () => OutlookCalendarMapper.BuildGraphEvent(Values(subject: "", body: null, start: null), isCreate: true);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("Validation error: {'subject': 'required field', 'body': 'required field', 'start': 'required field'}");
    }

    [Fact]
    public void BuildGraphEvent_Create_MapsValues()
    {
        var e = OutlookCalendarMapper.BuildGraphEvent(Values(isAllDay: "false", reminder: "20"), isCreate: true);

        e["subject"]!.GetValue<string>().Should().Be("Team Sync");
        e["body"]!["contentType"]!.GetValue<string>().Should().Be("html");
        e["importance"]!.GetValue<string>().Should().Be("high");
        e["isAllDay"]!.GetValue<bool>().Should().BeFalse();
        e["isReminderOn"]!.GetValue<bool>().Should().BeTrue();
        e["reminderMinutesBeforeStart"]!.GetValue<int>().Should().Be(20);
        e["location"]!["displayName"]!.GetValue<string>().Should().Be("Room 4");
        e["location"]!["address"]!["city"]!.GetValue<string>().Should().Be("Ahmedabad");
    }

    [Fact]
    public void BuildGraphEvent_Update_SendsOnlyMappedFields()
    {
        var empty = new OutlookCalendarMapper.LocationValues(null, null, null, null, null, null, null, null, null, null, null, null, null, null);
        var e = OutlookCalendarMapper.BuildGraphEvent(
            new OutlookCalendarMapper.EventValues("Team Sync Updated", null, null, null, "low", null, null, null, null, null, null, empty, null, null), isCreate: false);

        e.Select(kv => kv.Key).Should().BeEquivalentTo("subject", "importance");
    }

    [Fact]
    public void BuildGraphEvent_BadBoolean_IsFalseLikeQuickbase() =>
        OutlookCalendarMapper.BuildGraphEvent(Values(isAllDay: "maybe"), isCreate: true)["isAllDay"]!.GetValue<bool>().Should().BeFalse();

    [Fact]
    public void BuildGraphEvent_BadReminder_ThrowsIntegerError()
    {
        var act = () => OutlookCalendarMapper.BuildGraphEvent(Values(reminder: "soon"), isCreate: true);
        act.Should().Throw<InvalidOperationException>().WithMessage("*reminder_minutes_before_start*integer*");
    }

    [Theory]
    [InlineData(OutlookCalendarStepTypes.EVENT_CREATED, "created")]
    [InlineData(OutlookCalendarStepTypes.EVENT_UPDATED, "updated")]
    [InlineData(OutlookCalendarStepTypes.EVENT_DELETED, "deleted")]
    public void ChangeType_Trigger_MapsToGraphChangeType(string subtype, string expected) =>
        OutlookCalendarStepTypes.ChangeType(subtype).Should().Be(expected);

    [Theory]
    [InlineData(null, "me/events")]
    [InlineData("", "me/events")]
    [InlineData("AQMk-cal=", "me/calendars('AQMk-cal=')/events")]
    public void Resource_Calendar_IsGraphEventsResource(string? calendarId, string expected) =>
        OutlookCalendarTriggerWorker.Resource(calendarId).Should().Be(expected);

    [Fact]
    public void MessageId_SameChange_IsStable_DifferentVersion_Differs()
    {
        var step = Guid.NewGuid();
        OutlookCalendarTriggerWorker.MessageId(step, "e1", "v1").Should().Be(OutlookCalendarTriggerWorker.MessageId(step, "e1", "v1"));
        OutlookCalendarTriggerWorker.MessageId(step, "e1", "v1").Should().NotBe(OutlookCalendarTriggerWorker.MessageId(step, "e1", "v2"));
    }

    [Theory]
    [InlineData(OutlookCalendarStepTypes.SEARCH, 0, "Found no Calendar Events")]
    [InlineData(OutlookCalendarStepTypes.SEARCH, 1, "Found a Calendar Event")]
    [InlineData(OutlookCalendarStepTypes.SEARCH, 2, "Found 2 Calendar Events")]
    [InlineData(OutlookCalendarStepTypes.CREATE, null, "Create a Calendar Event")]
    [InlineData(OutlookCalendarStepTypes.FETCH_LINK, null, "Fetched a Linked Calendar Event")]
    [InlineData(OutlookCalendarStepTypes.EVENT_DELETED, null, "Calendar Event Deleted")]
    [InlineData("outlook-search-emails", 1, "Found an Email")]
    public void OutlookActivity_CalendarSteps_UseQuickbaseWording(string subtype, int? count, string expected) =>
        PipelineAuditFormatter.OutlookActivity(subtype, count)!.Value.Action.Should().Be(expected);

    // Live Quickbase, 2026-12-07: what each mapped value turns into, or the error it stops with.
    [Theory]
    [InlineData("yes", true)] [InlineData("1", true)] [InlineData("True", true)] [InlineData("y", true)] [InlineData(" true ", true)]
    [InlineData("on", false)] [InlineData("no", false)] [InlineData("0", false)] [InlineData("FALSE", false)] [InlineData("t", false)]
    [InlineData("2", false)] [InlineData("maybe", false)]
    public void Flag_CoercesLikeQuickbase(string value, bool expected) =>
        OutlookCalendarMapper.Flag(value, "is_reminder_on").Should().Be(expected);

    [Fact]
    public void BuildGraphEvent_InvalidDate_UsesQuickbaseMessage()
    {
        var act = () => OutlookCalendarMapper.BuildGraphEvent(Values(start: "not a date"), isCreate: true);
        act.Should().Throw<InvalidOperationException>().WithMessage("Validation error: in field **start**: Validation error: Invalid date/time value: not a date");
    }

    [Fact]
    public void BuildGraphEvent_ReminderMinutes_AcceptsWholeFloatAndRejectsText()
    {
        OutlookCalendarMapper.BuildGraphEvent(Values(reminder: "15.0"), isCreate: true)["reminderMinutesBeforeStart"]!.GetValue<int>().Should().Be(15);
        var act = () => OutlookCalendarMapper.BuildGraphEvent(Values(reminder: "abc"), isCreate: true);
        act.Should().Throw<InvalidOperationException>().WithMessage(
            "Validation error: in field **reminder_minutes_before_start**: field 'reminder_minutes_before_start' could not be coerced; must be of integer type");
    }

    [Fact]
    public void BuildGraphEvent_InvalidLatitude_UsesQuickbaseMessage()
    {
        var v = Values() with { Location = new OutlookCalendarMapper.LocationValues("L", null, null, null, null, null, null, null, null, null, null, null, "abc", null) };
        var act = () => OutlookCalendarMapper.BuildGraphEvent(v, isCreate: true);
        act.Should().Throw<InvalidOperationException>().WithMessage("Validation error: in field **latitude**: not a valid number");
    }

    [Fact]
    public void BuildGraphEvent_UnknownBodyContentType_IsPassedOn() =>
        OutlookCalendarMapper.BuildGraphEvent(Values() with { BodyContentType = "markdown" }, isCreate: true)["body"]!["contentType"]!.GetValue<string>().Should().Be("markdown");
}
