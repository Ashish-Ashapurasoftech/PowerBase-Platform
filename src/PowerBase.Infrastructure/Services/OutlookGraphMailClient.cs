using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines.Outlook;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// Microsoft Graph mail reads and replies for the PowerFlows Outlook steps. Errors use Quickbase's wording
/// ("Remote service reported an error: …") so a failed step reads the same in both products.
/// </summary>
public sealed class OutlookGraphMailClient : IOutlookMailClient
{
    private readonly IHttpClientFactory _clients;
    private readonly IOutlookGraphMailSender _sender;
    private readonly string _graph;

    public OutlookGraphMailClient(IHttpClientFactory clients, IOutlookGraphMailSender sender, IConfiguration config)
    {
        _clients = clients;
        _sender = sender;
        _graph = (config["Microsoft:GraphBaseUrl"] ?? "https://graph.microsoft.com/v1.0").TrimEnd('/');
    }

    private string Mailbox(string? mailbox) => string.IsNullOrWhiteSpace(mailbox) ? $"{_graph}/me" : $"{_graph}/users/{Uri.EscapeDataString(mailbox.Trim())}";
    private static string Id(string id) => Uri.EscapeDataString(id);
    private const string AttachmentNames = "$expand=attachments($select=name)";

    public async Task<JsonObject> GetMessageAsync(string accessToken, string? mailbox, string messageId, CancellationToken ct)
    {
        var url = $"{Mailbox(mailbox)}/messages/{Id(messageId)}?$select={OutlookEmailMapper.MessageSelect}&{AttachmentNames}";
        return await SendAsync(accessToken, HttpMethod.Get, url, null, ct) as JsonObject
            ?? throw new OutlookRemoteException("Remote service reported an error: empty response");
    }

    public async Task<IReadOnlyList<JsonObject>> SearchMessagesAsync(string accessToken, string? mailbox, string? folderId, string query, int? limit, CancellationToken ct)
    {
        var source = string.IsNullOrWhiteSpace(folderId) ? $"{Mailbox(mailbox)}/messages" : $"{Mailbox(mailbox)}/mailFolders/{Id(folderId)}/messages";
        var search = "\"" + QuickbaseSearchValue(query).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var top = limit is > 0 and < 250 ? limit.Value : 250;
        var url = $"{source}?$search={Uri.EscapeDataString(search)}&$top={top}&$select={OutlookEmailMapper.MessageSelect}&{AttachmentNames}";
        return await PageAsync(accessToken, url, limit, ct);
    }

    /// <summary>
    /// Quickbase percent-encodes the Search Value once more before Graph receives it (Python <c>quote</c>: letters, digits,
    /// <c>_.-~/</c> stay). Measured live on 2026-12-02: "K300", "A100", "Follow-up" and "meet@kristatech.com" find emails, while
    /// "Order Inquiry", "Model K300 Relays" and "#6006" find none, also in the folder that holds them. Same input, same result.
    /// </summary>
    internal static string QuickbaseSearchValue(string query)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(query))
        {
            var c = (char)b;
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '.' or '-' or '~' or '/') builder.Append(c);
            else builder.Append('%').Append(b.ToString("X2"));
        }
        return builder.ToString();
    }

    public async Task<IReadOnlyList<JsonObject>> ListNewMessagesAsync(string accessToken, string? mailbox, string? folderId, DateTimeOffset since, int max, CancellationToken ct)
    {
        var folder = string.IsNullOrWhiteSpace(folderId) ? "inbox" : Id(folderId);
        var filter = Uri.EscapeDataString($"receivedDateTime ge {since.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}");
        var url = $"{Mailbox(mailbox)}/mailFolders/{folder}/messages?$filter={filter}&$orderby=receivedDateTime asc&$top={Math.Min(max, 100)}" +
                  $"&$select={OutlookEmailMapper.MessageSelect}&{AttachmentNames}";
        return await PageAsync(accessToken, url, max, ct);
    }

    public async Task<IReadOnlyList<JsonObject>> ListAttachmentsAsync(string accessToken, string? mailbox, string messageId, int? limit, CancellationToken ct)
    {
        var url = $"{Mailbox(mailbox)}/messages/{Id(messageId)}/attachments?$select=id,name,contentType,size,isInline";
        var items = await PageAsync(accessToken, url, limit, ct);
        // contentId is only on file attachments, so it cannot be selected on the list; read it where an attachment is inline.
        foreach (var item in items.Where(i => i["isInline"] is JsonValue v && v.TryGetValue<bool>(out var inline) && inline))
        {
            if (item["id"]?.GetValue<string>() is not { } attachmentId) continue;
            var detail = await SendAsync(accessToken, HttpMethod.Get,
                $"{Mailbox(mailbox)}/messages/{Id(messageId)}/attachments/{Id(attachmentId)}?$select=id,contentId", null, ct) as JsonObject;
            if (detail?["contentId"] is JsonNode contentId) item["contentId"] = contentId.DeepClone();
        }
        return items;
    }

    public async Task<(string Name, string ContentType, byte[] Content)> GetAttachmentContentAsync(string accessToken, string? mailbox, string messageId, string attachmentId, CancellationToken ct)
    {
        var meta = await SendAsync(accessToken, HttpMethod.Get, $"{Mailbox(mailbox)}/messages/{Id(messageId)}/attachments/{Id(attachmentId)}?$select=id,name,contentType", null, ct) as JsonObject;
        using var client = _clients.CreateClient(OutlookGraphMailSender.HTTP_CLIENT_NAME);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Mailbox(mailbox)}/messages/{Id(messageId)}/attachments/{Id(attachmentId)}/$value");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw await ErrorAsync(response, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return (meta?["name"]?.GetValue<string>() ?? "attachment", meta?["contentType"]?.GetValue<string>() ?? "application/octet-stream", bytes);
    }

    public async Task<IReadOnlyList<OutlookFolder>> ListFoldersAsync(string accessToken, string? mailbox, CancellationToken ct)
    {
        var result = new List<OutlookFolder>();
        var pending = new Queue<string>();
        pending.Enqueue($"{Mailbox(mailbox)}/mailFolders?$top=250&includeHiddenFolders=false");
        while (pending.Count > 0 && result.Count < 1000)
        {
            foreach (var folder in await PageAsync(accessToken, pending.Dequeue(), null, ct))
            {
                var id = folder["id"]?.GetValue<string>() ?? "";
                int Count(string name) => folder[name] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;
                var item = new OutlookFolder(id, folder["displayName"]?.GetValue<string>() ?? "", folder["parentFolderId"]?.GetValue<string>(),
                    Count("childFolderCount"), Count("unreadItemCount"), Count("totalItemCount"));
                result.Add(item);
                if (item.ChildFolderCount > 0) pending.Enqueue($"{Mailbox(mailbox)}/mailFolders/{Id(id)}/childFolders?$top=250");
            }
        }
        return result;
    }

    /// <summary>
    /// Quickbase replies with Graph's replyAll action (Mail.Send is enough): "Keep history" sends the body as the reply's comment above
    /// the quoted conversation; "Truncate history" sends it as the whole message body. To / Cc / Bcc / Subject / From replace the defaults.
    /// </summary>
    public async Task ReplyAllAsync(string accessToken, string? mailbox, string messageId, OutlookReply reply, CancellationToken ct)
    {
        var box = Mailbox(mailbox);
        var isHtml = !string.Equals(reply.ContentType, "text", StringComparison.OrdinalIgnoreCase);
        var message = new JsonObject();
        if (!string.IsNullOrWhiteSpace(reply.To)) message["toRecipients"] = Recipients(reply.To);
        if (!string.IsNullOrWhiteSpace(reply.Cc)) message["ccRecipients"] = Recipients(reply.Cc);
        if (!string.IsNullOrWhiteSpace(reply.Bcc)) message["bccRecipients"] = Recipients(reply.Bcc);
        if (!string.IsNullOrWhiteSpace(reply.Subject)) message["subject"] = reply.Subject;
        if (!string.IsNullOrWhiteSpace(reply.From)) message["from"] = new JsonObject { ["emailAddress"] = new JsonObject { ["address"] = reply.From.Trim() } };
        if (reply.Attachments.Count > 0)
            message["attachments"] = new JsonArray(reply.Attachments.Select(a => (JsonNode)new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.fileAttachment", ["name"] = a.FileName,
                ["contentType"] = string.IsNullOrWhiteSpace(a.MimeType) ? "application/octet-stream" : a.MimeType,
                ["contentBytes"] = Convert.ToBase64String(a.Content)
            }).ToArray());
        var request = new JsonObject();
        if (reply.KeepHistory) request["comment"] = reply.Body;
        else message["body"] = new JsonObject { ["contentType"] = isHtml ? "HTML" : "Text", ["content"] = reply.Body };
        if (message.Count > 0) request["message"] = message;

        // Save to Sent Items is recorded in the step output only: Quickbase's replyAll keeps the sent copy either way (verified live).
        await SendAsync(accessToken, HttpMethod.Post, $"{box}/messages/{Id(messageId)}/replyAll", request, ct);
    }

    public async Task SendWithAttachmentsAsync(string accessToken, PipelineEmailMessage message, CancellationToken ct)
    {
        try { await _sender.SendAsync(accessToken, message, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException && AsQuickbaseError(ex) is var mapped && !ReferenceEquals(mapped, ex))
        {
            throw mapped;
        }
    }

    public async Task<IReadOnlyList<OutlookSubscription>> ListSubscriptionsAsync(string accessToken, CancellationToken ct) =>
        (await PageAsync(accessToken, $"{_graph}/subscriptions", null, ct)).Select(ToSubscription).ToList();

    public async Task<OutlookSubscription> CreateSubscriptionAsync(string accessToken, string resource, string notificationUrl, string clientState,
        DateTimeOffset expiresAt, CancellationToken ct, string changeType = "created")
    {
        var body = new JsonObject
        {
            ["changeType"] = changeType,
            ["notificationUrl"] = notificationUrl,
            ["resource"] = resource,
            ["expirationDateTime"] = expiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["clientState"] = clientState
        };
        return ToSubscription(await SendAsync(accessToken, HttpMethod.Post, $"{_graph}/subscriptions", body, ct) as JsonObject
            ?? throw new OutlookRemoteException("Remote service reported an error: empty response"));
    }

    public async Task<OutlookSubscription> RenewSubscriptionAsync(string accessToken, string subscriptionId, DateTimeOffset expiresAt, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["expirationDateTime"] = expiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)
        };
        return ToSubscription(await SendAsync(accessToken, HttpMethod.Patch, $"{_graph}/subscriptions/{Id(subscriptionId)}", body, ct) as JsonObject
            ?? throw new OutlookRemoteException("Remote service reported an error: empty response"));
    }

    internal static OutlookSubscription ToSubscription(JsonObject item) => new(
        item["id"]?.GetValue<string>() ?? "",
        item["resource"]?.GetValue<string>() ?? "",
        item["notificationUrl"]?.GetValue<string>() ?? "",
        DateTimeOffset.TryParse(item["expirationDateTime"]?.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var expires) ? expires : DateTimeOffset.MinValue);

    internal static JsonArray Recipients(string addresses) => new(addresses
        .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(address => (JsonNode)new JsonObject { ["emailAddress"] = new JsonObject { ["address"] = address } }).ToArray());

    private async Task<IReadOnlyList<JsonObject>> PageAsync(string accessToken, string url, int? limit, CancellationToken ct)
    {
        var result = new List<JsonObject>();
        string? next = url;
        while (next != null && (limit is null || result.Count < limit))
        {
            var page = await SendAsync(accessToken, HttpMethod.Get, next, null, ct) as JsonObject;
            foreach (var item in (page?["value"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                if (limit is not null && result.Count >= limit) break;
                result.Add((JsonObject)item.DeepClone());
            }
            next = page?["@odata.nextLink"]?.GetValue<string>();
        }
        return result;
    }

    private async Task<JsonNode?> SendAsync(string accessToken, HttpMethod method, string url, JsonNode? body, CancellationToken ct)
    {
        using var client = _clients.CreateClient(OutlookGraphMailSender.HTTP_CLIENT_NAME);
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        else if (method == HttpMethod.Post) request.Content = new StringContent("", Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw await ErrorAsync(response, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    /// <summary>Quickbase shows Graph's own error message: "Remote service reported an error: &lt;message&gt;".</summary>
    internal static async Task<OutlookRemoteException> ErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? message = null, code = null;
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (json.RootElement.TryGetProperty("error", out var error))
            {
                if (error.TryGetProperty("message", out var m)) message = m.GetString();
                if (error.TryGetProperty("code", out var c)) code = c.GetString();
            }
        }
        catch (JsonException) { }
        return new OutlookRemoteException("Remote service reported an error: " +
            (string.IsNullOrWhiteSpace(message) ? $"Remote service responded with HTTP status code {(int)response.StatusCode}" : message),
            RetryableStatus(code, (int)response.StatusCode));
    }

    /// <summary>The mailbox's daily sending quota (HTTP 429 ErrorExceededMessageLimit) is not throttling: retrying the run would only
    /// send the earlier steps' emails again, so it fails at once like any permanent error.</summary>
    internal static int RetryableStatus(string? code, int status) => code == "ErrorExceededMessageLimit" ? 0 : status;

    private static readonly System.Text.RegularExpressions.Regex SenderError =
        new(@"^Microsoft Outlook rejected the email \(HTTP (?<status>\d+)\): (?:(?<code>[A-Za-z]+): )?(?<message>.+)$", System.Text.RegularExpressions.RegexOptions.Singleline);

    private static readonly System.Text.RegularExpressions.Regex SenderDetail =
        new(@"\((?:(?<code>[A-Za-z]+): )?(?<message>[^()]+)\)$", System.Text.RegularExpressions.RegexOptions.Singleline);

    /// <summary>
    /// The Send an Email sender words Graph failures its own way; Send an Email with Attachments shows them as Quickbase does,
    /// "Remote service reported an error: &lt;Graph message&gt;".
    /// </summary>
    internal static Exception AsQuickbaseError(Exception error)
    {
        var text = error.Message;
        if (SenderError.Match(text) is { Success: true } rejected)
            return new OutlookRemoteException("Remote service reported an error: " + rejected.Groups["message"].Value,
                RetryableStatus(rejected.Groups["code"].Value, int.Parse(rejected.Groups["status"].Value, System.Globalization.CultureInfo.InvariantCulture)));
        if (error is not OutlookRemoteException && !text.StartsWith("Attachment download failed", StringComparison.Ordinal)
            && SenderDetail.Match(text) is { Success: true } detail)
            return new OutlookRemoteException("Remote service reported an error: " + detail.Groups["message"].Value);
        return error;
    }
}
