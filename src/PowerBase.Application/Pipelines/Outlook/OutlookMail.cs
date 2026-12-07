using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.Application.Pipelines.Outlook;

/// <summary>Step subtypes of the Microsoft Outlook channel (Quickbase "microsoft-outlook" parity).</summary>
public static class OutlookStepTypes
{
    public const string NEW_EMAIL = "outlook-new-email";
    public const string REPLY_EMAIL = "outlook-reply-email";
    public const string LOOKUP_EMAIL = "outlook-lookup-email";
    public const string SEARCH_EMAILS = "outlook-search-emails";
    public const string SEND_EMAIL_ATTACHMENTS = "outlook-send-email-attachments";
    public const string SEARCH_ATTACHMENTS = "outlook-search-attachments";
    public const string SEND_EMAIL = "send-email-outlook";

    public static bool IsOutlookStep(string? subtype) => subtype is NEW_EMAIL or REPLY_EMAIL or LOOKUP_EMAIL or SEARCH_EMAILS
        or SEND_EMAIL_ATTACHMENTS or SEARCH_ATTACHMENTS || OutlookCalendarStepTypes.IsStep(subtype);

    /// <summary>Steps whose output is an email (they can be the "Email" a Reply to an email acts on).</summary>
    public static bool IsSearch(string? subtype) => subtype is SEARCH_EMAILS or SEARCH_ATTACHMENTS or OutlookCalendarStepTypes.SEARCH;
}

/// <summary>Configuration shared by the Outlook steps (each step uses the keys it shows).</summary>
public sealed class OutlookStepConfig
{
    public string? OutlookConnectionId { get; set; }
    public Guid? ConnectionGuid => Guid.TryParse(OutlookConnectionId, out var id) ? id : null;
    public string? SharedMailbox { get; set; }
    public string? FolderId { get; set; }
    public string? FolderName { get; set; }
    public string? Query { get; set; }
    public string? EmailId { get; set; }
    public object? Limit { get; set; }
    /// <summary>Reply to an email: ref id (or step id) of the step whose email is answered.</summary>
    public string? TargetStepId { get; set; }
    /// <summary>Link (advanced): the step whose resource the event is linked to (Create / Update / Look Up a Calendar Event).</summary>
    public string? LinkStepId { get; set; }
    public string? ConversationHistory { get; set; }
    public string? AttachmentNames { get; set; }
    public string? AttachmentUrls { get; set; }
    public string? ToAddresses { get; set; }
    public string? CcAddresses { get; set; }
    public string? BccAddresses { get; set; }
    public string? FromAddress { get; set; }
    public string? Subject { get; set; }
    public string? Body { get; set; }
    public string? ContentType { get; set; }
    public string? Importance { get; set; }
    public string? SaveToSentItems { get; set; }
    public List<PipelineFilterGroup>? FilterGroups { get; set; }

    // Calendar Event steps (Quickbase calendar_event mapping / options).
    public string? CalendarId { get; set; }
    public string? CalendarName { get; set; }
    /// <summary>Look Up a Calendar Event: the event ID (usually {{ref.id}}).</summary>
    public string? EventId { get; set; }
    public string? Attendees { get; set; }
    public string? BodyContentType { get; set; }
    public string? IsAllDay { get; set; }
    public string? Start { get; set; }
    public string? End { get; set; }
    public string? TimeZone { get; set; }
    public string? TimeZoneName { get; set; }
    public string? IsReminderOn { get; set; }
    public string? ReminderMinutesBeforeStart { get; set; }
    public string? LocationDisplayName { get; set; }
    public string? LocationEmailAddress { get; set; }
    public string? LocationUri { get; set; }
    public string? LocationType { get; set; }
    public string? LocationCity { get; set; }
    public string? LocationCountryOrRegion { get; set; }
    public string? LocationPostalCode { get; set; }
    public string? LocationState { get; set; }
    public string? LocationStreet { get; set; }
    public string? LocationAccuracy { get; set; }
    public string? LocationAltitude { get; set; }
    public string? LocationAltitudeAccuracy { get; set; }
    public string? LocationLatitude { get; set; }
    public string? LocationLongitude { get; set; }
    public string? IsOnlineMeeting { get; set; }
    public string? OnlineMeetingProvider { get; set; }

    public int? LimitValue()
    {
        var text = Limit switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
            JsonElement { ValueKind: JsonValueKind.String } s => s.GetString(),
            _ => Limit.ToString()
        };
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
            throw new InvalidOperationException("Validation error: in field **limit**: must be a positive integer");
        return value;
    }
}

/// <summary>FILTERS of New Email / Search Emails / Search Attachments, saved by the pipeline filter editor as filterGroups.</summary>
public static class OutlookFilters
{
    /// <summary>The step's filters, or null when it has none. A rule on "from_address.email_address.address" reads that path.</summary>
    public static IncomingWebhookConfig? Read(string? configJson)
    {
        try
        {
            var root = JsonNode.Parse(string.IsNullOrWhiteSpace(configJson) ? "{}" : configJson) as JsonObject;
            // The shared FILTERS editor's advanced mode: one Jinja expression, evaluated like the Incoming Request's.
            if (root?["isSimpleFilter"] is JsonValue simple && simple.TryGetValue<bool>(out var isSimple) && !isSimple)
            {
                var advanced = IncomingWebhookConfig.Read(new JsonObject { ["isSimpleFilter"] = false, ["advancedQuery"] = root["advancedQuery"]?.DeepClone() }.ToJsonString());
                advanced.EmptyListHasNoValue = true;
                return advanced.Conditions.Count > 0 ? advanced : null;
            }
            if (root?["filterGroups"] is not JsonArray groups) return null;
            var copy = (JsonArray)groups.DeepClone();
            SplitPaths(copy);
            var filter = IncomingWebhookConfig.Read(new JsonObject { ["isSimpleFilter"] = true, ["filterGroups"] = copy }.ToJsonString());
            filter.EmptyListHasNoValue = true;
            return filter.Conditions.Any(g => g.Rules.Any(r => !r.IsBlank)) ? filter : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException("Validation error: invalid filters");
        }
    }

    private static void SplitPaths(JsonArray groups)
    {
        foreach (var group in groups.OfType<JsonObject>())
            foreach (var rule in (group["rules"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                if (rule["groups"] is JsonArray nested) SplitPaths(nested);
                if (rule["field"] is JsonValue f && f.TryGetValue<string>(out var field) && field.Contains('.'))
                {
                    var dot = field.IndexOf('.');
                    rule["field"] = field[..dot];
                    rule["path"] = field[(dot + 1)..];
                }
            }
    }
}

/// <summary>One filter rule of a Quickbase-style FILTERS section: [[{field, condition, value}]] (OR of ANDs).</summary>
public sealed class PipelineFilterRule
{
    public string? Field { get; set; }
    public string? Condition { get; set; }
    public string? Value { get; set; }
}

public sealed class PipelineFilterGroup
{
    public List<PipelineFilterRule> Rules { get; set; } = new();
}

/// <summary>Microsoft Graph mail operations used by the Outlook steps (delegated access token).</summary>
public interface IOutlookMailClient
{
    Task<JsonObject> GetMessageAsync(string accessToken, string? mailbox, string messageId, CancellationToken ct);
    Task<IReadOnlyList<JsonObject>> SearchMessagesAsync(string accessToken, string? mailbox, string? folderId, string query, int? limit, CancellationToken ct);
    /// <summary>Messages received at or after <paramref name="since"/> in the folder (the inbox when blank), oldest first.</summary>
    Task<IReadOnlyList<JsonObject>> ListNewMessagesAsync(string accessToken, string? mailbox, string? folderId, DateTimeOffset since, int max, CancellationToken ct);
    Task<IReadOnlyList<JsonObject>> ListAttachmentsAsync(string accessToken, string? mailbox, string messageId, int? limit, CancellationToken ct);
    Task<(string Name, string ContentType, byte[] Content)> GetAttachmentContentAsync(string accessToken, string? mailbox, string messageId, string attachmentId, CancellationToken ct);
    Task<IReadOnlyList<OutlookFolder>> ListFoldersAsync(string accessToken, string? mailbox, CancellationToken ct);
    Task ReplyAllAsync(string accessToken, string? mailbox, string messageId, OutlookReply reply, CancellationToken ct);
    Task SendWithAttachmentsAsync(string accessToken, PipelineEmailMessage message, CancellationToken ct);
    /// <summary>Graph change-notification subscriptions this app holds for the signed-in account.</summary>
    Task<IReadOnlyList<OutlookSubscription>> ListSubscriptionsAsync(string accessToken, CancellationToken ct);
    /// <summary>Subscribes <paramref name="notificationUrl"/> to new messages of <paramref name="resource"/> (Graph "created" changes).</summary>
    Task<OutlookSubscription> CreateSubscriptionAsync(string accessToken, string resource, string notificationUrl, string clientState, DateTimeOffset expiresAt, CancellationToken ct, string changeType = "created");
    Task<OutlookSubscription> RenewSubscriptionAsync(string accessToken, string subscriptionId, DateTimeOffset expiresAt, CancellationToken ct);
}

/// <summary>A Microsoft Graph subscription (Graph does not return its clientState when listed).</summary>
public sealed record OutlookSubscription(string Id, string Resource, string NotificationUrl, DateTimeOffset ExpiresAt);

public sealed record OutlookFolder(string Id, string Name, string? ParentFolderId, int ChildFolderCount, int UnreadItemCount, int TotalItemCount);

public sealed record OutlookReply(
    string Body, string ContentType, bool KeepHistory, string? To, string? Cc, string? Bcc, string? From, string? Subject,
    bool SaveToSentItems, IReadOnlyList<PipelineEmailContentAttachment> Attachments);

/// <summary>A Microsoft Graph request failed. <see cref="Message"/> is Quickbase's wording for it.</summary>
public sealed class OutlookRemoteException(string message, int statusCode = 0) : InvalidOperationException(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>Resolves Outlook accounts for pipeline steps.</summary>
public interface IOutlookAccountTokens
{
    Task<string> GetAccessTokenAsync(Guid connectionId, long ownerUserId, CancellationToken ct);
}

/// <summary>
/// Converts Microsoft Graph values into the exports Quickbase's Outlook channel gives (snake_case keys, Graph values as they are,
/// datetimes as Python prints them, attachments as [{name}] and only when the message has some).
/// </summary>
public static class OutlookEmailMapper
{
    public const string MessageSelect =
        "id,subject,bodyPreview,body,from,sender,toRecipients,ccRecipients,bccRecipients,replyTo,createdDateTime,sentDateTime," +
        "receivedDateTime,lastModifiedDateTime,importance,hasAttachments,isDeliveryReceiptRequested,isDraft,isRead,isReadReceiptRequested," +
        "parentFolderId,webLink";

    public static JsonObject MapMessage(JsonObject message)
    {
        string? Str(string name) => message[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        bool Bool(string name) => message[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        JsonNode? Recipient(JsonNode? node)
        {
            if (node is not JsonObject recipient || recipient["emailAddress"] is not JsonObject address) return null;
            return new JsonObject
            {
                ["email_address"] = new JsonObject
                {
                    ["name"] = address["name"]?.GetValue<string>(),
                    ["address"] = address["address"]?.GetValue<string>()
                }
            };
        }
        JsonArray Recipients(string name) => new((message[name] as JsonArray ?? new JsonArray()).Select(Recipient).Where(r => r != null).ToArray());

        var body = message["body"] as JsonObject;
        var result = new JsonObject
        {
            ["id"] = Str("id"),
            ["subject"] = Str("subject"),
            ["body_preview"] = Str("bodyPreview"),
            ["body"] = body?["content"]?.GetValue<string>(),
            ["body_content_type"] = body?["contentType"]?.GetValue<string>(),
            ["from_address"] = Recipient(message["from"]),
            ["sender_address"] = Recipient(message["sender"]),
            ["to_recipients"] = Recipients("toRecipients"),
            ["cc_recipients"] = Recipients("ccRecipients"),
            ["bcc_recipients"] = Recipients("bccRecipients"),
            ["reply_to"] = Recipients("replyTo"),
            ["created_date_time"] = IsoDateTime(Str("createdDateTime")),
            ["sent_date_time"] = IsoDateTime(Str("sentDateTime")),
            ["received_date_time"] = IsoDateTime(Str("receivedDateTime")),
            ["last_modified_date_time"] = IsoDateTime(Str("lastModifiedDateTime")),
            ["importance"] = Str("importance"),
            ["has_attachments"] = Bool("hasAttachments"),
            ["is_delivery_receipt_requested"] = Bool("isDeliveryReceiptRequested"),
            ["is_draft"] = Bool("isDraft"),
            ["is_read"] = Bool("isRead"),
            ["is_read_receipt_requested"] = Bool("isReadReceiptRequested"),
            ["parent_folder_id"] = Str("parentFolderId"),
            ["web_link"] = Str("webLink")
        };
        if (message["attachments"] is JsonArray attachments && attachments.Count > 0)
            result["attachments"] = new JsonArray(attachments.OfType<JsonObject>()
                .Select(a => (JsonNode)new JsonObject { ["name"] = a["name"]?.GetValue<string>() }).ToArray());
        return result;
    }

    /// <summary>Search Attachments item: name, message_id, content_type, is_inline, size, file_transfer_handle (+ content_id when set).</summary>
    public static JsonObject MapAttachment(JsonObject attachment, string messageId, string fileTransferHandle)
    {
        var result = new JsonObject
        {
            ["name"] = attachment["name"]?.GetValue<string>(),
            ["message_id"] = messageId,
            ["content_type"] = attachment["contentType"]?.GetValue<string>(),
            ["is_inline"] = attachment["isInline"] is JsonValue inline && inline.TryGetValue<bool>(out var isInline) && isInline,
            ["size"] = attachment["size"] is JsonValue size && size.TryGetValue<long>(out var bytes) ? bytes : 0,
            ["file_transfer_handle"] = fileTransferHandle
        };
        if (attachment["contentId"] is JsonValue cid && cid.TryGetValue<string>(out var contentId) && !string.IsNullOrEmpty(contentId))
            result["content_id"] = contentId;
        return result;
    }

    /// <summary>Graph "2026-12-01T14:17:00Z" → Quickbase's rendering "2026-12-01 14:17:00+00:00".</summary>
    /// <summary>Graph "2026-12-01T14:17:00Z" → what Quickbase stores as the step output: "2026-12-01T14:17:00+00:00".
    /// Templates print it the Python way (<see cref="PythonDateTime"/>), see OutlookTemplateValues.Wrap.</summary>
    public static string? IsoDateTime(string? value) => PythonDateTime(value) is { } text && text.Length > 10 && text[10] == ' '
        ? text[..10] + "T" + text[11..] : PythonDateTime(value);

    /// <summary>A stored Outlook date as Jinja prints it ("2026-12-01 14:17:00+00:00"); other text unchanged.</summary>
    public static string PrintedDateTime(string text) => StoredDate.IsMatch(text) ? text[..10] + " " + text[11..] : text;

    private static readonly Regex StoredDate = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{6})?\+00:00$", RegexOptions.Compiled);

    public static string? PythonDateTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return value;
        var text = parsed.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (parsed.Ticks % TimeSpan.TicksPerSecond != 0)
            text += "." + (parsed.Ticks % TimeSpan.TicksPerSecond / 10).ToString("D6", CultureInfo.InvariantCulture);
        return text + "+00:00";
    }

    /// <summary>
    /// What Quickbase sends for a mapped HTML-format field (an email or calendar event Body): the value rendered with Markdown
    /// (plain text becomes a paragraph, block HTML stays as it is, with a line break between adjacent blocks).
    /// </summary>
    public static string FormatHtmlField(string value) => QuickbaseMarkdown.ToHtml(value);

    /// <summary>Several files are given one per line in both Name and URL (Quickbase's attachment_upload).</summary>
    public static IReadOnlyList<(string? Name, string Url)> AttachmentLines(string? names, string? urls)
    {
        static string[] Lines(string? value) => (value ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.Trim()).ToArray();
        var urlLines = Lines(urls);
        var nameLines = Lines(names);
        var result = new List<(string?, string)>();
        for (var i = 0; i < urlLines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(urlLines[i])) continue;
            var name = i < nameLines.Length && !string.IsNullOrWhiteSpace(nameLines[i]) ? nameLines[i] : null;
            result.Add((name, urlLines[i]));
        }
        return result;
    }
}

/// <summary>
/// File transfer handle of an Outlook attachment: <c>pipelines://files/microsoft-outlook/&lt;token&gt;</c>, read by later steps
/// (Upload a File, Send an Email with Attachments, Reply to an email) through the account that found it.
/// </summary>
public static class OutlookAttachmentHandle
{
    public const string PREFIX = "pipelines://files/microsoft-outlook/";

    public sealed record Value(Guid ConnectionId, long OwnerUserId, string? Mailbox, string MessageId, string AttachmentId);

    public static string Create(Value value)
    {
        var json = JsonSerializer.Serialize(new object?[] { value.ConnectionId, value.OwnerUserId, value.Mailbox, value.MessageId, value.AttachmentId });
        return PREFIX + "." + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static bool IsHandle(string? text) => text?.Trim().StartsWith(PREFIX, StringComparison.Ordinal) == true;

    public static Value Parse(string text)
    {
        try
        {
            var token = text.Trim()[PREFIX.Length..].TrimStart('.').Replace('-', '+').Replace('_', '/');
            token = token.PadRight(token.Length + (4 - token.Length % 4) % 4, '=');
            using var json = JsonDocument.Parse(Convert.FromBase64String(token));
            var parts = json.RootElement;
            return new Value(parts[0].GetGuid(), parts[1].GetInt64(), parts[2].ValueKind == JsonValueKind.Null ? null : parts[2].GetString(),
                parts[3].GetString()!, parts[4].GetString()!);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new InvalidOperationException("Validation error: Invalid file transfer handle");
        }
    }
}
