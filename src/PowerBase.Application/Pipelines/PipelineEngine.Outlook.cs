using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines.Outlook;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Pipelines;

/// <summary>
/// Microsoft Outlook channel steps (Quickbase parity): Reply to an email, Look Up an Email, Search Emails,
/// Send an Email with Attachments and Search Attachments. Outputs use Quickbase's export names and values.
/// </summary>
public partial class PipelineEngine
{
    private static readonly JsonSerializerOptions OutlookJson = new() { PropertyNameCaseInsensitive = true };

    internal static OutlookStepConfig ReadOutlookConfig(string? json) =>
        JsonSerializer.Deserialize<OutlookStepConfig>(string.IsNullOrWhiteSpace(json) ? "{}" : json, OutlookJson) ?? new OutlookStepConfig();

    /// <summary>
    /// Quickbase stops on a permanent Outlook error (bad id, missing target, 4xx, invalid value) without running the pipeline again,
    /// so those failures are non-retryable here too — a retry would send the emails of the earlier steps a second time.
    /// Throttling (429) and Microsoft server errors (5xx) stay retryable.
    /// </summary>
    private async Task<string> ExecuteOutlookStepAsync(PipelineStep step, string subtype, string payloadJson, string executionPath,
        List<PipelineStep> allSteps, Dictionary<string, object> contextDict, PipelineStepRun stepRun, IFileStorageService fileStorageService, CancellationToken ct)
    {
        try
        {
            return await RunOutlookStepAsync(step, subtype, payloadJson, executionPath, allSteps, contextDict, stepRun, fileStorageService, ct);
        }
        catch (OutlookRemoteException ex) when (ex.StatusCode == 429 || ex.StatusCode >= 500)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException(ex.Message);
        }
    }

    private async Task<string> RunOutlookStepAsync(PipelineStep step, string subtype, string payloadJson, string executionPath,
        List<PipelineStep> allSteps, Dictionary<string, object> contextDict, PipelineStepRun stepRun, IFileStorageService fileStorageService, CancellationToken ct)
    {
        var config = ReadOutlookConfig(step.ConfigJson);
        string Eval(string? value) => EvaluateTokens(value, payloadJson, executionPath, allSteps);
        var owner = contextDict.GetValueOrDefault("_CreatedBy") is long ownerId ? ownerId : _queryContext.UserId;
        var connectionId = config.ConnectionGuid
            ?? throw new InvalidOperationException("Select a Microsoft Outlook account in the step's Connection section.");
        var tokens = _serviceProvider.GetService(typeof(IOutlookAccountTokens)) as IOutlookAccountTokens
            ?? throw new InvalidOperationException("Microsoft Outlook is not available on this server.");
        var mail = _serviceProvider.GetService(typeof(IOutlookMailClient)) as IOutlookMailClient
            ?? throw new InvalidOperationException("Microsoft Outlook is not available on this server.");
        async Task<string> Token() => await tokens.GetAccessTokenAsync(connectionId, owner, ct);
        var mailbox = NullIfBlank(Eval(config.SharedMailbox));

        var c = new OutlookStepContext(step, stepRun, config, Eval, mail, tokens, Token, owner, connectionId, mailbox, payloadJson, executionPath, allSteps, fileStorageService, ct);
        return subtype switch
        {
            OutlookStepTypes.LOOKUP_EMAIL => await RunOutlookLookUpEmailAsync(c),
            OutlookStepTypes.SEARCH_EMAILS => await RunOutlookSearchEmailsAsync(c),
            OutlookStepTypes.SEARCH_ATTACHMENTS => await RunOutlookSearchAttachmentsAsync(c),
            OutlookStepTypes.SEND_EMAIL_ATTACHMENTS => await RunOutlookSendEmailAttachmentsAsync(c),
            OutlookStepTypes.REPLY_EMAIL => await RunOutlookReplyEmailAsync(c),
            OutlookCalendarStepTypes.CREATE => await RunOutlookCreateCalendarEventAsync(c),
            OutlookCalendarStepTypes.UPDATE => await RunOutlookUpdateCalendarEventAsync(c),
            OutlookCalendarStepTypes.DELETE => await RunOutlookDeleteCalendarEventAsync(c),
            OutlookCalendarStepTypes.LOOKUP => await RunOutlookLookUpCalendarEventAsync(c),
            OutlookCalendarStepTypes.FETCH_LINK => await RunOutlookFetchCalendarEventAsync(c),
            OutlookCalendarStepTypes.SEARCH => await RunOutlookSearchCalendarEventsAsync(c),
            _ => throw new InvalidOperationException($"Unsupported Microsoft Outlook step '{subtype}'.")
        };
    }

    /// <summary>What every Outlook step handler works with: the step, its config, the account and the mailbox.</summary>
    private sealed record OutlookStepContext(PipelineStep Step, PipelineStepRun StepRun, OutlookStepConfig Config, Func<string?, string> Eval,
        IOutlookMailClient Mail, IOutlookAccountTokens Tokens, Func<Task<string>> Token, long Owner, Guid ConnectionId, string? Mailbox,
        string PayloadJson, string ExecutionPath, List<PipelineStep> AllSteps, IFileStorageService FileStorageService, CancellationToken Ct);

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static JsonElement Element(JsonObject value)
    {
        using var document = JsonDocument.Parse(value.ToJsonString());
        return document.RootElement.Clone();
    }

    /// <summary>A search's output: its items (what a loop iterates and {{ref}} lists) plus Quickbase's batch Metadata.</summary>
    private static string OutlookList(List<JsonObject> items) => new JsonObject
    {
        ["records"] = new JsonArray(items.Select(i => (JsonNode)i).ToArray()),
        ["count"] = items.Count,
        ["_metadata"] = JsonSerializer.SerializeToNode(SearchMetadata(items.Count))
    }.ToJsonString();

    /// <summary>
    /// Quickbase's file-transfer Metadata of Reply to an email / Send an Email with Attachments ({{metadata.&lt;ref&gt;.stats.n_files}}):
    /// the number of files sent, the largest one and the bytes of all of them; 0 / 0 / 0 without attachments (live, 2026-12-02).
    /// </summary>
    internal static JsonObject OutlookFileTransferMetadata(IReadOnlyCollection<PipelineEmailContentAttachment> files) => new()
    {
        ["stats"] = new JsonObject
        {
            ["max_file_size"] = files.Count == 0 ? 0 : files.Max(f => (long)f.Content.Length),
            ["n_files"] = files.Count,
            ["total_bytes_streamed"] = files.Sum(f => (long)f.Content.Length)
        }
    };

    /// <summary>The step's FILTERS with each value that references an earlier step or holds a formula filled in (the same evaluation
    /// as the step's other fields), so "Subject is equal to {{a.subject}}" compares with the trigger email's subject.</summary>
    /// <summary>
    /// The search's FILTERS as its history Input shows them (Quickbase lists them as the step's mapping, live 2026-12-07):
    /// one list of {field, operator, value} rules per group, the advanced Jinja expression, or null without filters.
    /// </summary>
    private static object? OutlookFilterInput(PipelineStep step)
    {
        if (OutlookFilters.Read(step.ConfigJson) == null) return null;
        var root = JsonNode.Parse(step.ConfigJson!) as JsonObject;
        if (root?["isSimpleFilter"] is JsonValue simple && simple.TryGetValue<bool>(out var isSimple) && !isSimple)
            return root["advancedQuery"]?.GetValue<string>();
        return new JsonArray((root?["filterGroups"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(g => (JsonNode)new JsonArray((g["rules"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .Select(r => (JsonNode)new JsonObject { ["field"] = r["field"]?.DeepClone(), ["operator"] = r["operator"]?.DeepClone(), ["value"] = r["value"]?.DeepClone() })
                .ToArray())).ToArray());
    }

    private static IncomingWebhookConfig? OutlookFilter(PipelineStep step, Func<string?, string> eval) =>
        OutlookFilters.Read(step.ConfigJson)?.ResolveValues(value => eval(value));

    /// <summary>What Quickbase records for a sent email / reply: the mapped values that are set, plus the defaults.</summary>
    private static JsonObject OutlookSentValues(OutlookStepConfig config, Func<string?, string> eval, bool includeImportance, bool includeSaveToSent)
    {
        var output = new JsonObject();
        void Add(string key, string? template)
        {
            var value = eval(template);
            if (!string.IsNullOrWhiteSpace(value)) output[key] = key == "body" ? OutlookEmailMapper.FormatHtmlField(value) : value.Trim();
        }
        Add("from_address", config.FromAddress);
        Add("cc_addresses", config.CcAddresses);
        Add("bcc_addresses", config.BccAddresses);
        var contentType = eval(config.ContentType).Trim();
        output["content_type"] = contentType.Length == 0 ? "HTML" : contentType.Equals("text", StringComparison.OrdinalIgnoreCase) || contentType.Equals("Plain Text", StringComparison.OrdinalIgnoreCase) ? "text" : contentType.Equals("html", StringComparison.OrdinalIgnoreCase) ? "HTML" : contentType;
        Add("to_addresses", config.ToAddresses);
        if (includeImportance)
        {
            var importance = eval(config.Importance).Trim();
            output["importance"] = importance.Length == 0 ? "Normal" : importance;
        }
        Add("subject", config.Subject);
        if (includeSaveToSent)
        {
            var save = eval(config.SaveToSentItems).Trim();
            output["save_to_sent_items"] = !(save.Equals("No", StringComparison.OrdinalIgnoreCase) || save.Equals("false", StringComparison.OrdinalIgnoreCase));
        }
        Add("body", config.Body);
        return output;
    }

    /// <summary>
    /// The email a Reply acts on. Quickbase offers Look Up an Email, Reply to an email, Send an Email (with Attachments)
    /// and a Search Emails loop item; the send/reply steps keep no email id, so replying to them fails exactly as there.
    /// </summary>
    private (string Id, string? Mailbox) ResolveReplyTarget(OutlookStepConfig config, string payloadJson, string executionPath, List<PipelineStep> allSteps)
    {
        var target = allSteps.FirstOrDefault(s => !string.IsNullOrWhiteSpace(config.TargetStepId) &&
            (string.Equals(s.RefId, config.TargetStepId, StringComparison.OrdinalIgnoreCase) || string.Equals(s.Id.ToString(), config.TargetStepId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(s.PublicId.ToString(), config.TargetStepId, StringComparison.OrdinalIgnoreCase)));
        if (target?.Type == "loop")
        {
            var loopOver = ReadOutlookLoopSource(target.ConfigJson);
            target = allSteps.FirstOrDefault(s => s.RefId == loopOver || s.Id.ToString() == loopOver);
        }
        if (target == null || target.Subtype is OutlookStepTypes.SEND_EMAIL or "send-email")
            throw new InvalidOperationException("Validation error: Missing target resource");
        var id = target.Subtype is OutlookStepTypes.LOOKUP_EMAIL or OutlookStepTypes.SEARCH_EMAILS or OutlookStepTypes.NEW_EMAIL
            ? EvaluateTokens("{{" + target.RefId + ".id}}", payloadJson, executionPath, allSteps).Trim()
            : "";
        if (id.Length == 0 || id.StartsWith("{{", StringComparison.Ordinal))
            throw new OutlookRemoteException("Remote service reported an error: Resource not found for the segment 'replyAll'.");
        var mailbox = target.Subtype is OutlookStepTypes.LOOKUP_EMAIL or OutlookStepTypes.SEARCH_EMAILS or OutlookStepTypes.NEW_EMAIL
            ? NullIfBlank(EvaluateTokens(ReadOutlookConfig(target.ConfigJson).SharedMailbox, payloadJson, executionPath, allSteps))
            : null;
        return (id, mailbox);
    }

    private static string? ReadOutlookLoopSource(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return document.RootElement.TryGetProperty("loopOverStepId", out var v) ? v.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Splits the attachment lines into downloadable URLs and file contents read now: an Outlook attachment's file transfer handle
    /// (through the account that found it) or a stored file ("/files/…" or this app's download link).
    /// </summary>
    private async Task<(List<PipelineEmailAttachment> Urls, List<PipelineEmailContentAttachment> Contents)> OutlookAttachmentFilesAsync(
        IReadOnlyList<(string? Name, string Url)> files, IOutlookMailClient mail, IOutlookAccountTokens tokens, long owner,
        IFileStorageService fileStorageService, CancellationToken ct)
    {
        var urls = new List<PipelineEmailAttachment>();
        var contents = new List<PipelineEmailContentAttachment>();
        foreach (var (name, url) in files)
        {
            if (OutlookAttachmentHandle.IsHandle(url))
            {
                var handle = OutlookAttachmentHandle.Parse(url);
                if (handle.OwnerUserId != owner) throw new InvalidOperationException("Validation error: Invalid file transfer handle");
                var token = await tokens.GetAccessTokenAsync(handle.ConnectionId, owner, ct);
                var file = await mail.GetAttachmentContentAsync(token, handle.Mailbox, handle.MessageId, handle.AttachmentId, ct);
                contents.Add(new PipelineEmailContentAttachment(name ?? file.Name, file.ContentType, file.Content));
                continue;
            }
            var stored = PipelineFileFieldParts.StoredPathOfDownloadUrl(url) ?? (url.StartsWith("/files/", StringComparison.OrdinalIgnoreCase) ? url : null);
            if (stored != null)
            {
                if (fileStorageService is not IFileStorageReadService readable)
                    throw new InvalidOperationException("The configured file storage provider cannot read a File Transfer Handle.");
                await using var stream = await readable.OpenReadAsync(stored, ct);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                contents.Add(new PipelineEmailContentAttachment(name ?? Path.GetFileName(stored), null, buffer.ToArray()));
                continue;
            }
            urls.Add(new PipelineEmailAttachment(url, name));
        }
        return (urls, contents);
    }

    /// <summary>
    /// Quickbase's error for an attachment URL that does not answer 2xx (live, 2026-12-02, three 404s):
    /// no body → "HTTP status code 404 for URL &lt;url&gt;"; an HTML page → "Remote service responded with HTTP status code 404";
    /// a text body → the body itself ("404 - Not found").
    /// </summary>
    public static string OutlookDownloadError(int status, string url, string? mediaType, string? body)
    {
        var text = (body ?? "").Trim();
        var isHtml = (mediaType ?? "").Contains("html", StringComparison.OrdinalIgnoreCase)
                     || text.StartsWith("<", StringComparison.Ordinal);
        if (text.Length == 0) return $"Remote service reported an error: HTTP status code {status} for URL {url}";
        if (isHtml) return $"Remote service reported an error: Remote service responded with HTTP status code {status}";
        return "Remote service reported an error: " + text;
    }

    /// <summary>Reply attachments given as URLs (the reply is built from a draft, so files are read here).</summary>
    private async Task<List<PipelineEmailContentAttachment>> DownloadUrlAttachmentsAsync(IReadOnlyList<PipelineEmailAttachment> urls, CancellationToken ct)
    {
        var result = new List<PipelineEmailContentAttachment>();
        var client = _httpClientFactory.CreateClient();
        foreach (var item in urls)
        {
            if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new OutlookRemoteException("Remote service reported an error: Invalid URL '" + item.Url + "'");
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                string body;
                try { body = await response.Content.ReadAsStringAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { body = ""; }
                throw new OutlookRemoteException(OutlookDownloadError((int)response.StatusCode, item.Url, response.Content.Headers.ContentType?.MediaType, body));
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length > PipelineEmailLimits.OUTLOOK_MAX_ATTACHMENT_BYTES)
                throw new InvalidOperationException(PipelineEmailLimits.TooLargeMessage(PipelineEmailLimits.OUTLOOK_MAX_ATTACHMENT_BYTES));
            var name = item.FileName ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? Path.GetFileName(uri.AbsolutePath);
            result.Add(new PipelineEmailContentAttachment(string.IsNullOrWhiteSpace(name) ? "attachment" : name,
                response.Content.Headers.ContentType?.MediaType, bytes));
        }
        return result;
    }
}
