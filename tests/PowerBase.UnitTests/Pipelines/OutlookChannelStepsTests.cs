using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines;
using PowerBase.Application.Pipelines.Outlook;
using PowerBase.Application.Records;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>
/// Quickbase "Microsoft Outlook" channel parity. Expected values are the ones the live Quickbase pipelines
/// (ysl realm, 2026-12-01) produced for the same Graph data — see test-data/outlook/qb-outlook-reference.md.
/// </summary>
public class OutlookEmailMapperTests
{
    internal static JsonObject GraphMessage(bool withAttachments = true) => JsonNode.Parse("""
    {
      "id": "AQMkADAw-msg-1=",
      "subject": "Order Inquiry #3003 - Model X200 Controllers",
      "bodyPreview": "Dear Team,\r\n\r\nWe would like to place an order",
      "body": { "contentType": "html", "content": "<html><body><p>Dear Team,</p></body></html>" },
      "from": { "emailAddress": { "name": "Meet Jivani", "address": "meet@kristatech.com" } },
      "sender": { "emailAddress": { "name": "Meet Jivani", "address": "outlook_540BB9FBD310285B@outlook.com" } },
      "toRecipients": [ { "emailAddress": { "name": "meet@kristatech.com", "address": "meet@kristatech.com" } } ],
      "ccRecipients": [], "bccRecipients": [], "replyTo": [],
      "createdDateTime": "2026-12-01T14:17:00Z",
      "sentDateTime": "2026-12-01T14:17:03Z",
      "receivedDateTime": "2026-12-01T14:17:04Z",
      "lastModifiedDateTime": "2026-12-01T14:17:04Z",
      "importance": "high",
      "hasAttachments": true,
      "isDeliveryReceiptRequested": false, "isDraft": false, "isRead": true, "isReadReceiptRequested": false,
      "parentFolderId": "AQMkADAw-sent==",
      "webLink": "https://outlook.live.com/owa/?ItemID=x",
      "attachments": [ { "id": "att1", "name": "Requirement-Sheet.pdf" }, { "id": "att2", "name": "Terms.txt" } ]
    }
    """)!.AsObject() is var message && !withAttachments ? Without(message) : message;

    private static JsonObject Without(JsonObject message)
    {
        message.Remove("attachments");
        message["hasAttachments"] = false;
        return message;
    }

    [Fact]
    public void MapMessage_GivesQuickbaseExports()
    {
        var email = OutlookEmailMapper.MapMessage(GraphMessage());

        email.Select(p => p.Key).Should().Equal("id", "subject", "body_preview", "body", "body_content_type", "from_address", "sender_address",
            "to_recipients", "cc_recipients", "bcc_recipients", "reply_to", "created_date_time", "sent_date_time", "received_date_time",
            "last_modified_date_time", "importance", "has_attachments", "is_delivery_receipt_requested", "is_draft", "is_read",
            "is_read_receipt_requested", "parent_folder_id", "web_link", "attachments");
        email["body_content_type"]!.GetValue<string>().Should().Be("html");
        email["importance"]!.GetValue<string>().Should().Be("high");
        email["from_address"]!.ToJsonString().Should().Be("""{"email_address":{"name":"Meet Jivani","address":"meet@kristatech.com"}}""");
        email["to_recipients"]!.ToJsonString().Should().Be("""[{"email_address":{"name":"meet@kristatech.com","address":"meet@kristatech.com"}}]""");
        email["cc_recipients"]!.ToJsonString().Should().Be("[]");
        email["created_date_time"]!.GetValue<string>().Should().Be("2026-12-01T14:17:00+00:00");
        email["received_date_time"]!.GetValue<string>().Should().Be("2026-12-01T14:17:04+00:00");
        email["has_attachments"]!.GetValue<bool>().Should().BeTrue();
        email["attachments"]!.ToJsonString().Should().Be("""[{"name":"Requirement-Sheet.pdf"},{"name":"Terms.txt"}]""");
        email["parent_folder_id"]!.GetValue<string>().Should().Be("AQMkADAw-sent==");
    }

    [Fact]
    public void MapMessage_WithoutAttachments_LeavesAttachmentsOut()
    {
        var email = OutlookEmailMapper.MapMessage(GraphMessage(withAttachments: false));
        email.ContainsKey("attachments").Should().BeFalse();
        email["has_attachments"]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [InlineData("2026-12-01T13:34:23Z", "2026-12-01 13:34:23+00:00")]
    [InlineData("2026-12-01T13:34:23.5Z", "2026-12-01 13:34:23.500000+00:00")]
    [InlineData("2026-12-01T19:04:23+05:30", "2026-12-01 13:34:23+00:00")]
    [InlineData(null, null)]
    public void PythonDateTime_PrintsLikeQuickbase(string? graph, string? expected) =>
        OutlookEmailMapper.PythonDateTime(graph).Should().Be(expected);

    [Fact]
    public void MapAttachment_GivesSearchAttachmentsItem()
    {
        var item = OutlookEmailMapper.MapAttachment(JsonNode.Parse("""{"id":"a1","name":"Terms.txt","contentType":"text/plain","size":8172,"isInline":false}""")!.AsObject(),
            "msg-1", "pipelines://files/microsoft-outlook/.x");
        item.ToJsonString().Should().Be("""{"name":"Terms.txt","message_id":"msg-1","content_type":"text/plain","is_inline":false,"size":8172,"file_transfer_handle":"pipelines://files/microsoft-outlook/.x"}""");
        OutlookEmailMapper.MapAttachment(JsonNode.Parse("""{"id":"a2","name":"logo.png","contentType":"image/png","size":5,"isInline":true,"contentId":"logo@x"}""")!.AsObject(),
            "msg-1", "h")["content_id"]!.GetValue<string>().Should().Be("logo@x");
    }

    [Fact]
    public void FormatHtmlField_AddsLineBreakBetweenBlocksAndUsesLf() =>
        OutlookEmailMapper.FormatHtmlField("<p>Dear Kuldip,</p><p>Thanks</p>\r\n<p>Kind regards,<br>Meet</p>")
            .Should().Be("<p>Dear Kuldip,</p>\n<p>Thanks</p>\n<p>Kind regards,<br>Meet</p>");

    [Fact]
    public void AttachmentLines_PairsNamesAndUrlsLineByLine()
    {
        var files = OutlookEmailMapper.AttachmentLines("Quotation.pdf\nTerms.txt", "https://x/a.pdf\r\nhttps://x/b.txt\n\n");
        files.Should().Equal(("Quotation.pdf", "https://x/a.pdf"), ("Terms.txt", "https://x/b.txt"));
        OutlookEmailMapper.AttachmentLines("", "https://x/a.pdf").Should().Equal(((string?)null, "https://x/a.pdf"));
    }

    [Fact]
    public void AttachmentHandle_RoundTrips()
    {
        var value = new OutlookAttachmentHandle.Value(Guid.NewGuid(), 42, "shared@x.com", "msg=", "att/1");
        var handle = OutlookAttachmentHandle.Create(value);
        handle.Should().StartWith("pipelines://files/microsoft-outlook/.");
        OutlookAttachmentHandle.IsHandle(handle).Should().BeTrue();
        OutlookAttachmentHandle.Parse(handle).Should().Be(value);
        var bad = () => OutlookAttachmentHandle.Parse("pipelines://files/microsoft-outlook/.%%%");
        bad.Should().Throw<InvalidOperationException>().WithMessage("Validation error: Invalid file transfer handle");
    }

    [Fact]
    public void Filters_ReadDottedFieldsAsPaths()
    {
        var filter = OutlookFilters.Read("""{"filterGroups":[{"rules":[{"type":"rule","field":"subject","operator":"starts-with","value":"Order Inquiry"},{"type":"rule","field":"from_address.email_address.address","operator":"contains","value":"kristatech"}]}]}""")!;
        var email = OutlookEmailMapper.MapMessage(GraphMessage());
        using var doc = JsonDocument.Parse(email.ToJsonString());
        filter.Matches(doc.RootElement, "aa").Should().BeTrue();

        var other = OutlookFilters.Read("""{"filterGroups":[{"rules":[{"type":"rule","field":"subject","operator":"starts-with","value":"RE:"}]}]}""")!;
        other.Matches(doc.RootElement, "aa").Should().BeFalse();
        OutlookFilters.Read("""{"filterGroups":[]}""").Should().BeNull();
        OutlookFilters.Read("{}").Should().BeNull();
    }

    [Fact]
    public void SendWithAttachments_GraphFailures_ReadAsQuickbase_AndTheDailyQuotaIsNotRetried()
    {
        var quota = PowerBase.Infrastructure.Services.OutlookGraphMailClient.AsQuickbaseError(new InvalidOperationException(
            "Microsoft Outlook rejected the email (HTTP 429): ErrorExceededMessageLimit: Cannot send mail. Daily Message/Recipient limit exceeded."));
        quota.Should().BeOfType<OutlookRemoteException>();
        quota.Message.Should().Be("Remote service reported an error: Cannot send mail. Daily Message/Recipient limit exceeded.");
        ((OutlookRemoteException)quota).StatusCode.Should().Be(0);

        var throttled = (OutlookRemoteException)PowerBase.Infrastructure.Services.OutlookGraphMailClient.AsQuickbaseError(
            new InvalidOperationException("Microsoft Outlook rejected the email (HTTP 429): ApplicationThrottled: Too many requests."));
        throttled.StatusCode.Should().Be(429);

        var denied = PowerBase.Infrastructure.Services.OutlookGraphMailClient.AsQuickbaseError(new InvalidOperationException(
            "Microsoft Outlook denied the request: the connected account has not granted the permission this email needs. (ErrorAccessDenied: Access is denied. Check credentials and try again.)"));
        denied.Message.Should().Be("Remote service reported an error: Access is denied. Check credentials and try again.");

        var other = new InvalidOperationException("Attachment download failed (HTTP 404).");
        PowerBase.Infrastructure.Services.OutlookGraphMailClient.AsQuickbaseError(other).Should().BeSameAs(other);
    }

    [Theory]
    [InlineData("K300", "K300")]
    [InlineData("Follow-up", "Follow-up")]
    [InlineData("Order Inquiry", "Order%20Inquiry")]
    [InlineData("#6006", "%236006")]
    [InlineData("meet@kristatech.com", "meet%40kristatech.com")]
    [InlineData("a/b_c.d~e", "a/b_c.d~e")]
    [InlineData("é", "%C3%A9")]
    public void SearchValue_IsEncodedOnceMoreLikeQuickbase(string query, string expected)
    {
        PowerBase.Infrastructure.Services.OutlookGraphMailClient.QuickbaseSearchValue(query).Should().Be(expected);
    }

    [Theory]
    [InlineData("2026-12-01T14:17:00Z", "2026-12-01T14:17:00+00:00", "2026-12-01 14:17:00+00:00")]
    [InlineData("2026-12-02T06:21:06.1234567Z", "2026-12-02T06:21:06.123456+00:00", "2026-12-02 06:21:06.123456+00:00")]
    public void Dates_AreStoredAsQuickbaseStoresThem_AndPrintedAsJinjaPrintsThem(string graph, string stored, string printed)
    {
        OutlookEmailMapper.IsoDateTime(graph).Should().Be(stored);
        OutlookEmailMapper.PrintedDateTime(stored).Should().Be(printed);
        OutlookEmailMapper.PrintedDateTime("Order Inquiry 2026-12-01T14:17:00+00:00").Should().Be("Order Inquiry 2026-12-01T14:17:00+00:00");
    }

    [Fact]
    public void Filters_AdvancedMode_EvaluatesTheExpressionAgainstTheEmail()
    {
        var email = OutlookEmailMapper.MapMessage(GraphMessage());
        using var doc = JsonDocument.Parse(email.ToJsonString());
        var subject = email["subject"]!.GetValue<string>();
        OutlookFilters.Read($$"""{"isSimpleFilter":false,"advancedQuery":"aa.subject == '{{subject}}'","filterGroups":[{"rules":[{"type":"rule","field":"subject","operator":"is","value":"other"}]}]}""")!
            .Matches(doc.RootElement, "aa").Should().BeTrue();
        OutlookFilters.Read("""{"isSimpleFilter":false,"advancedQuery":"aa.subject == 'something else'"}""")!
            .Matches(doc.RootElement, "aa").Should().BeFalse();
        OutlookFilters.Read("""{"isSimpleFilter":false,"advancedQuery":"  "}""").Should().BeNull();
    }
}

public class OutlookTemplateValuesTests
{
    [Fact]
    public void Wrap_RendersLikeQuickbaseJinja()
    {
        var email = OutlookEmailMapper.MapMessage(OutlookEmailMapperTests.GraphMessage());
        using var doc = JsonDocument.Parse(email.ToJsonString());
        var value = (OutlookTemplateValues.QbObject)OutlookTemplateValues.Wrap(doc.RootElement)!;

        OutlookTemplateValues.ToText(value["from_address"]).Should().Be("None");
        OutlookTemplateValues.ToText(value["to_recipients"]).Should().Be("no-id");
        OutlookTemplateValues.ToText(value["cc_recipients"]).Should().Be("");
        OutlookTemplateValues.ToText(value["attachments"]).Should().Be("no-id, no-id");
        OutlookTemplateValues.ToText(value["has_attachments"]).Should().Be("True");
        OutlookTemplateValues.ToText(value["is_draft"]).Should().Be("False");
        value["received_date_time"].Should().Be("2026-12-01 14:17:04+00:00");
        OutlookTemplateValues.ToText("plain").Should().BeNull();
    }

    [Fact]
    public void OutlookRunMetadata_SearchOutsideLoop_ShowsOnlyBatchLikeQuickbaseActivity()
    {
        var metadata = new Dictionary<string, object?>
        {
            ["batch"] = new Dictionary<string, object?> { ["size"] = 0 },
            ["loop"] = new Dictionary<string, object?> { ["index"] = null }
        };

        var shown = (IDictionary<string, object?>)PipelineAuditFormatter.OutlookRunMetadata(metadata)!;

        shown.Keys.Should().BeEquivalentTo("batch");
    }

    [Theory]
    [InlineData("outlook-new-email", null, "Email Received", "Trigger", "on_create")]
    [InlineData("outlook-lookup-email", null, "Look Up an Email", "Action", "look_up")]
    [InlineData("outlook-reply-email", null, "Reply to an email", "Action", "reply_to_email")]
    [InlineData("outlook-send-email-attachments", null, "Send an Email with Attachments", "Action", "send_email_attachment")]
    [InlineData("send-email-outlook", null, "Send an Email", "Action", "send_email")]
    [InlineData("outlook-search-emails", 0, "Found no Emails", "Query", "search")]
    [InlineData("outlook-search-emails", 1, "Found an Email", "Query", "search")]
    [InlineData("outlook-search-emails", 3, "Found 3 Emails", "Query", "search")]
    [InlineData("outlook-search-attachments", 0, "Found no Attachments", "Query", "search")]
    [InlineData("outlook-search-attachments", 2, "Found 2 Attachments", "Query", "search")]
    [InlineData("outlook-search-emails", null, "Found an Email", "Query", "search")]
    public void OutlookActivity_IsQuickbasesActivityLine(string subtype, int? count, string action, string kind, string operation) =>
        PipelineAuditFormatter.OutlookActivity(subtype, count).Should().Be((action, kind, operation));

    [Theory]
    [InlineData("subject", "starts-with", "Acknowledgement", true)]
    [InlineData("subject", "starts-with", "acknowledgement", true)]
    [InlineData("subject", "not-starts-with", "Acknowledgement", false)]
    [InlineData("subject", "ends-with", "#9306", true)]
    [InlineData("subject", "not-ends-with", "#9306", false)]
    [InlineData("subject", "contains", "Order Inquiry", true)]
    [InlineData("subject", "not-contains", "Order Inquiry", false)]
    [InlineData("subject", "is", "Acknowledgement: Order Inquiry #9306", true)]
    [InlineData("subject", "is-not", "Acknowledgement: Order Inquiry #9306", false)]
    [InlineData("subject", "matches-regex", "^Ack.*#\\d+$", true)]
    [InlineData("subject", "not-matches-regex", "^Ack.*#\\d+$", false)]
    [InlineData("subject", "is-not-empty", "", true)]
    [InlineData("subject", "is-empty", "", false)]
    [InlineData("cc_recipients", "is-empty", "", true)]
    [InlineData("has_attachments", "is", "True", true)]
    [InlineData("has_attachments", "is", "true", true)]
    [InlineData("has_attachments", "is", "False", false)]
    [InlineData("from_address.email_address.address", "ends-with", "@kristatech.com", true)]
    public void OutlookFilters_EveryQuickbaseCondition(string field, string op, string value, bool expected)
    {
        var config = new JsonObject
        {
            ["filterGroups"] = new JsonArray(new JsonObject
            {
                ["logicalOp"] = "AND",
                ["rules"] = new JsonArray(new JsonObject { ["type"] = "rule", ["field"] = field, ["operator"] = op, ["value"] = value, ["logicalOp"] = "AND" })
            })
        };
        using var email = JsonDocument.Parse("""
            {"subject":"Acknowledgement: Order Inquiry #9306","cc_recipients":[],"has_attachments":true,
             "from_address":{"email_address":{"name":"Dipak","address":"dipakrathod@kristatech.com"}}}
            """);

        var filter = OutlookFilters.Read(config.ToJsonString());

        filter.Should().NotBeNull();
        filter!.Matches(email.RootElement, "ae").Should().Be(expected);
    }

    [Theory]
    [InlineData("text/html", "", "Remote service reported an error: HTTP status code 404 for URL https://httpbin.org/status/404")]
    [InlineData("text/html", "<!doctype html><html>Page not found</html>", "Remote service reported an error: Remote service responded with HTTP status code 404")]
    [InlineData("text/plain", "404 - Not found", "Remote service reported an error: 404 - Not found")]
    [InlineData(null, "  404 - Not found\n", "Remote service reported an error: 404 - Not found")]
    public void OutlookDownloadError_IsQuickbasesWording(string? mediaType, string body, string expected) =>
        PipelineEngine.OutlookDownloadError(404, "https://httpbin.org/status/404", mediaType, body).Should().Be(expected);

    [Fact]
    public void IncomingRequestFilter_EmptyList_KeepsItsJsonText()
    {
        // Only Outlook filters read [] as no value; the Incoming Request trigger behaves as before.
        var config = IncomingWebhookConfig.Read("""{"isSimpleFilter":true,"filterGroups":[{"logicalOp":"AND","rules":[{"type":"rule","field":"json","path":"items","operator":"is-empty","value":"","logicalOp":"AND"}]}]}""");
        using var request = JsonDocument.Parse("""{"json":{"items":[]}}""");
        config.Matches(request.RootElement, "am").Should().BeFalse();
    }

    [Theory]
    [InlineData("outlook-search-emails", true)]
    [InlineData("outlook-search-attachments", true)]
    [InlineData("search-records", false)]
    [InlineData("outlook-lookup-email", false)]
    public void OutlookLoopSource_OnlyLoopsOverOutlookSearches(string sourceSubtype, bool expected)
    {
        var source = new PipelineStep { Id = 1, RefId = "an", Type = "query", Subtype = sourceSubtype };
        var loop = new PipelineStep { Id = 2, RefId = "lp", Type = "loop", Subtype = "for-each", ConfigJson = """{"loopOverStepId":"an"}""" };

        (PipelineEngine.OutlookLoopSource(loop, new[] { source, loop }) != null).Should().Be(expected);
    }

    [Fact]
    public void LoopTargetItem_IsQuickbasesActivityLine()
    {
        var loop = new PipelineStep { RefId = "lp" };
        var (input, output) = PipelineEngine.LoopTargetItemContexts(loop, new Dictionary<string, object?> { ["subject"] = "RE: Order Inquiry" }, 1, 3,
            new DateTime(2026, 12, 2, 11, 25, 2, DateTimeKind.Utc));

        var header = JsonNode.Parse(input)!["Header"]!;
        header["Action"]!.GetValue<string>().Should().Be("Loop Target Item");
        header["ReferenceId"]!.GetValue<string>().Should().Be("lp");
        var o = JsonNode.Parse(output)!["Output"]!;
        o["Raw Output"]!["subject"]!.GetValue<string>().Should().Be("RE: Order Inquiry");
        JsonNode.DeepEquals(o["Metadata"], JsonNode.Parse("""{"batch":{"size":3},"loop":{"index":1}}""")).Should().BeTrue();
    }

    [Fact]
    public void DiscardedNote_IsQuickbasesWording() =>
        PipelineEngine.OUTLOOK_DISCARDED.Should().Be("Discarded due to filter conditions");

    [Fact]
    public void OutlookActivity_OtherSteps_None() => PipelineAuditFormatter.OutlookActivity("create-record", null).Should().BeNull();

    [Fact]
    public void OutlookRunMetadata_Stats_Unchanged()
    {
        var stats = new Dictionary<string, object?> { ["stats"] = new Dictionary<string, object?> { ["n_files"] = 1 } };
        ((IDictionary<string, object?>)PipelineAuditFormatter.OutlookRunMetadata(stats)!).Keys.Should().BeEquivalentTo("stats");
    }
}

public class OutlookChannelEngineTests
{
    private readonly IOutlookMailClient _mail = Substitute.For<IOutlookMailClient>();
    private readonly IOutlookAccountTokens _tokens = Substitute.For<IOutlookAccountTokens>();
    private readonly IHttpClientFactory _http = Substitute.For<IHttpClientFactory>();
    private readonly PipelineEngine _engine;
    private static readonly Guid ConnectionId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    public OutlookChannelEngineTests()
    {
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IOutlookMailClient)).Returns(_mail);
        services.GetService(typeof(IOutlookAccountTokens)).Returns(_tokens);
        _tokens.GetAccessTokenAsync(ConnectionId, 7, Arg.Any<CancellationToken>()).Returns("token");
        _engine = new PipelineEngine(
            Substitute.For<IPipelineRepository>(), Substitute.For<IRecordRepository>(), Substitute.For<IRecordWriteService>(),
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRelationshipRepository>(),
            Substitute.For<IEmailService>(), _http, Substitute.For<IFileStorageService>(), Options.Create(new PipelineExecutionOptions()),
            Substitute.For<ILogger<PipelineEngine>>(), Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(),
            Substitute.For<IPipelineAuditFormatter>(), Substitute.For<IQueryContext>(),
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(), services,
            Substitute.For<IAdminRepository>(), Substitute.For<ITenantRepository>(), Substitute.For<IPipelineStepIdempotencyRepository>());
    }

    /// <summary>Serves the given URL bodies (or a 404) to the engine's attachment download.</summary>
    private sealed class StubHandler(Dictionary<string, (System.Net.HttpStatusCode Status, byte[] Body)> map) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (status, body) = map.TryGetValue(request.RequestUri!.ToString(), out var hit) ? hit : (System.Net.HttpStatusCode.NotFound, Array.Empty<byte>());
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(body) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
            return Task.FromResult(response);
        }
    }

    private void ServeUrls(Dictionary<string, (System.Net.HttpStatusCode, byte[])> map) =>
        _http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new StubHandler(map)));

    private static void JsonEqual(string actual, string expected) =>
        JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected)).Should().BeTrue($"{actual} should equal {expected}");

    private static PipelineStep Step(long id, string refId, string type, string subtype, object config, long? parent = null) => new()
    {
        Id = id, PublicId = Guid.NewGuid(), RefId = refId, Type = type, Subtype = subtype, ParentStepId = parent,
        ConfigJson = JsonSerializer.Serialize(config)
    };

    private async Task<string> Run(PipelineStep step, object payload, List<PipelineStep> all, string path = "trigger_1")
    {
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var context = new Dictionary<string, object> { ["_CreatedBy"] = 7L };
        return await (Task<string>)method.Invoke(_engine, new object[] { step, JsonSerializer.Serialize(payload), context, all,
            new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), path, CancellationToken.None })!;
    }

    private string Render(string template, object payload, List<PipelineStep> all, string? path = null)
    {
        var method = typeof(PipelineEngine).GetMethod("EvaluateTokens", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (string)method.Invoke(_engine, new object?[] { template, JsonSerializer.Serialize(payload), path, all })!;
    }

    private static object TriggerPayload() => new
    {
        steps = new { aa = JsonNode.Parse(OutlookEmailMapper.MapMessage(OutlookEmailMapperTests.GraphMessage()).ToJsonString()) }
    };

    private static List<PipelineStep> TriggerFlow(params PipelineStep[] more) =>
        new[] { Step(1, "aa", "trigger", "outlook-new-email", new { outlookConnectionId = ConnectionId.ToString() }) }.Concat(more).ToList();

    [Fact]
    public void Tokens_RenderTriggerValuesExactlyAsQuickbase()
    {
        var all = TriggerFlow();
        const string template = "from={{aa.from_address}}|addr={{aa.from_address.email_address.address}}|to={{aa.to_recipients}}|to0={{aa.to_recipients[0].email_address.address}}" +
                                "|cc={{aa.cc_recipients}}|created={{aa.created_date_time}}|has={{aa.has_attachments}}|draft={{aa.is_draft}}|atts={{aa.attachments}}|imp={{aa.importance}}";
        Render(template, TriggerPayload(), all).Should().Be(
            "from=None|addr=meet@kristatech.com|to=no-id|to0=meet@kristatech.com|cc=|created=2026-12-01 14:17:00+00:00|has=True|draft=False|atts=no-id, no-id|imp=high");
    }

    [Theory]
    [InlineData("MM-DD-YYYY", "-", "UTC", "12-01-2026 2:17 PM")]
    [InlineData("DD-MM-YYYY", "/", "Asia/Kolkata", "01/12-2026 7:47 PM")]
    [InlineData("YYYY-MM-DD", "-", "India Standard Time", "2026-12-01 7:47 PM")]
    public void Dates_PrintByTheAppDateSettings(string format, string separator, string zone, string expected)
    {
        var settings = new PowerBase.Domain.ValueObjects.AppFormattingSettings
        {
            Date = new PowerBase.Domain.ValueObjects.DateFormatSettings { FormatString = format, Separator = separator, TimeZone = zone }
        };
        var printed = PipelineEngine.FormatAppDateTime(DateTimeOffset.Parse("2026-12-01T14:17:00+00:00"), settings);
        printed.Should().Be(expected.Replace("01/12-2026", "01/12/2026"));
    }

    [Fact]
    public void Dates_InOutlookOutputs_UseThePrinter_OtherTextIsUnchanged()
    {
        using var doc = JsonDocument.Parse("""{"created_date_time":"2026-12-01T14:17:00+00:00","subject":"Order 2026-12-01T14:17:00+00:00 x"}""");
        var wrapped = (OutlookTemplateValues.QbObject)OutlookTemplateValues.Wrap(doc.RootElement, v => "D:" + v.UtcDateTime.ToString("yyyyMMddHHmm"))!;
        wrapped["created_date_time"].Should().Be("D:202612011417");
        wrapped["subject"].Should().Be("Order 2026-12-01T14:17:00+00:00 x");
    }

    [Fact]
    public void Tokens_ToALaterStep_PrintNothing_AsInQuickbase()
    {
        var later = Step(9, "ao", "query", "outlook-lookup-email", new { outlookConnectionId = ConnectionId.ToString(), emailId = "x" });
        Render("q=Quotation{{steps.ao.subject}}|{{ao.subject}}|", TriggerPayload(), TriggerFlow(later)).Should().Be("q=Quotation||");
    }

    // Live Quickbase, 2026-12-07: what the history shows for calendar steps.
    [Theory]
    [InlineData("outlook-fetch-calendar-event", "{}", "{}", "Success", "No linked item found")]
    [InlineData("outlook-fetch-calendar-event", "{\"id\":\"AQMk1\"}", "{}", "Success", "Linked item no longer exists")]
    [InlineData("outlook-calendar-event-updated", "{}", "null", "Skipped", PipelineEngine.OUTLOOK_TRIGGER_INCOMPLETE)]
    [InlineData("outlook-calendar-event-created", "{}", "null", "Skipped", PipelineEngine.OUTLOOK_TRIGGER_INCOMPLETE)]
    public void RunDetails_CalendarNotes_AsQuickbase(string subtype, string input, string raw, string status, string notes)
    {
        var formatter = new PipelineAuditFormatter(Substitute.For<IPipelineRepository>(), Substitute.For<IAppRepository>(), Substitute.For<IAppTableRepository>(),
            Substitute.For<IAppFieldRepository>(), Substitute.For<IUserRepository>(), Substitute.For<IRecordRepository>());
        var step = Step(2, "af", "action", subtype, new { outlookConnectionId = ConnectionId.ToString() });
        var (inputJson, outputJson, _) = formatter.FormatStepRun(step, input, raw, status, "c", DateTime.UtcNow, DateTime.UtcNow);
        JsonNode.Parse(inputJson)!["Header"]!["Notes"]!.GetValue<string>().Should().Be(notes);
        if (raw == "null") JsonNode.Parse(outputJson)!["Output"]!["Raw Output"].Should().BeNull();
    }

    [Fact]
    public void RunDetails_DeleteNullOutputAndLinkedResources_AsQuickbase()
    {
        var formatter = new PipelineAuditFormatter(Substitute.For<IPipelineRepository>(), Substitute.For<IAppRepository>(), Substitute.For<IAppTableRepository>(),
            Substitute.For<IAppFieldRepository>(), Substitute.For<IUserRepository>(), Substitute.For<IRecordRepository>());
        var delete = Step(3, "ag", "action", "outlook-delete-calendar-event", new { outlookConnectionId = ConnectionId.ToString() });
        var (_, deleted, _) = formatter.FormatStepRun(delete, "{\"id\":\"AQMk1\"}", "null", "Success", "c", DateTime.UtcNow, DateTime.UtcNow);
        JsonNode.Parse(deleted)!["Output"]!.AsObject().ContainsKey("Raw Output").Should().BeTrue();
        JsonNode.Parse(deleted)!["Output"]!["Raw Output"].Should().BeNull();

        var create = Step(4, "ab", "action", "outlook-create-calendar-event", new { outlookConnectionId = ConnectionId.ToString() });
        var raw = """{"id":"AQMk1","subject":"s","_linked":{"side_a":{"channel":"microsoft-outlook","resource":"calendar_event","id":"AQMk1"},"side_b":{"channel":"powerbase","resource":"record","id":"r1"}}}""";
        var (_, created, _) = formatter.FormatStepRun(create, "{}", raw, "Success", "c", DateTime.UtcNow, DateTime.UtcNow);
        var output = JsonNode.Parse(created)!["Output"]!;
        output["Raw Output"]!.AsObject().ContainsKey("_linked").Should().BeFalse();
        output["Linked Resources"]!["side_b"]!["id"]!.GetValue<string>().Should().Be("r1");
    }

    [Theory]
    [InlineData("outlook-search-emails", """{"records":[{"subject":"Order Inquiry"}],"count":1,"_metadata":{"batch":{"size":1},"loop":{"index":null}}}""",
        """[{"subject":"Order Inquiry"}]""", """{"batch":{"size":1}}""")]
    [InlineData("outlook-send-email-attachments", """{"content_type":"HTML","subject":"s","_metadata":{"stats":{"max_file_size":10,"n_files":1,"total_bytes_streamed":10}}}""",
        """{"content_type":"HTML","subject":"s"}""", """{"stats":{"max_file_size":10,"n_files":1,"total_bytes_streamed":10}}""")]
    public void RunDetails_ShowMetadataApartFromTheOutput_AsQuickbase(string subtype, string raw, string output, string metadata)
    {
        var formatter = new PipelineAuditFormatter(Substitute.For<IPipelineRepository>(), Substitute.For<IAppRepository>(), Substitute.For<IAppTableRepository>(),
            Substitute.For<IAppFieldRepository>(), Substitute.For<IUserRepository>(), Substitute.For<IRecordRepository>());
        var step = Step(2, "ae", "query", subtype, new { outlookConnectionId = ConnectionId.ToString() });
        var (_, outputJson, _) = formatter.FormatStepRun(step, "{}", raw, "Success", "c", DateTime.UtcNow, DateTime.UtcNow);
        var shown = JsonNode.Parse(outputJson)!["Output"]!;
        JsonEqual(shown["Raw Output"]!.ToJsonString(), output);
        JsonEqual(shown["Metadata"]!.ToJsonString(), metadata);
    }

    [Fact]
    public void Tokens_OfOtherSteps_AreUnchanged()
    {
        var all = new List<PipelineStep> { Step(1, "a", "trigger", "webhook", new { }) };
        Render("{{a.json.flag}}", new { steps = new { a = new { json = new { flag = true } } } }, all).Should().Be("true");
    }

    [Fact]
    public async Task LookUp_ReturnsTheEmailAndReadsTheMailbox()
    {
        _mail.GetMessageAsync("token", null, "AQMkADAw-msg-1=", Arg.Any<CancellationToken>()).Returns(OutlookEmailMapperTests.GraphMessage());
        var lookup = Step(2, "ad", "query", "outlook-lookup-email", new { outlookConnectionId = ConnectionId.ToString(), emailId = "{{aa.id}}" });
        var output = await Run(lookup, TriggerPayload(), TriggerFlow(lookup));
        JsonNode.Parse(output)!["subject"]!.GetValue<string>().Should().Be("Order Inquiry #3003 - Model X200 Controllers");
        JsonNode.Parse(output)!["received_date_time"]!.GetValue<string>().Should().Be("2026-12-01T14:17:04+00:00");
    }

    [Fact]
    public async Task LookUp_WithoutId_FailsWithQuickbaseMessage()
    {
        var lookup = Step(2, "ad", "query", "outlook-lookup-email", new { outlookConnectionId = ConnectionId.ToString(), emailId = "" });
        var act = () => Run(lookup, TriggerPayload(), TriggerFlow(lookup));
        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>().WithMessage("Validation error: Can't lookup resource without lookup key value");
    }

    [Fact]
    public async Task SearchEmails_ReturnsRecordsWithBatchMetadata_AndAppliesFiltersAndLimit()
    {
        var first = OutlookEmailMapperTests.GraphMessage();
        var second = OutlookEmailMapperTests.GraphMessage(withAttachments: false);
        second["id"] = "msg-2"; second["subject"] = "RE: Order Inquiry";
        _mail.SearchMessagesAsync("token", null, null, "Order", null, Arg.Any<CancellationToken>()).Returns(new List<JsonObject> { first, second });
        var search = Step(2, "ae", "query", "outlook-search-emails", new
        {
            outlookConnectionId = ConnectionId.ToString(), query = "Order", limit = 5,
            filterGroups = new[] { new { rules = new[] { new { type = "rule", field = "subject", @operator = "starts-with", value = "Order" } } } }
        });
        var output = JsonNode.Parse(await Run(search, TriggerPayload(), TriggerFlow(search)))!;
        output["records"]!.AsArray().Select(r => r!["id"]!.GetValue<string>()).Should().Equal("AQMkADAw-msg-1=");
        output["_metadata"]!["batch"]!["size"]!.GetValue<int>().Should().Be(1);
    }

    [Theory]
    [InlineData("is", "{{aa.subject}}", "AQMkADAw-msg-1=")]
    [InlineData("ends-with", "{{steps.aa.subject}}", "AQMkADAw-msg-1=,msg-2")]
    [InlineData("starts-with", "RE: {{aa.subject | string.slice 0 5}}", "msg-2")]
    public async Task SearchEmails_FilterValueReadsAnEarlierStep(string op, string value, string expectedIds)
    {
        // Trigger subject "Order Inquiry #3003 - Model X200 Controllers"; the second email replies to it.
        var first = OutlookEmailMapperTests.GraphMessage();
        var second = OutlookEmailMapperTests.GraphMessage(withAttachments: false);
        second["id"] = "msg-2"; second["subject"] = "RE: Order Inquiry #3003 - Model X200 Controllers";
        _mail.SearchMessagesAsync("token", null, null, "Order", null, Arg.Any<CancellationToken>()).Returns(new List<JsonObject> { first, second });
        var search = Step(2, "ae", "query", "outlook-search-emails", new
        {
            outlookConnectionId = ConnectionId.ToString(), query = "Order", limit = 5,
            filterGroups = new[] { new { rules = new[] { new { type = "rule", field = "subject", @operator = op, value } } } }
        });

        var output = JsonNode.Parse(await Run(search, TriggerPayload(), TriggerFlow(search)))!;

        string.Join(",", output["records"]!.AsArray().Select(r => r!["id"]!.GetValue<string>())).Should().Be(expectedIds);
    }

    [Theory]
    [InlineData("{{a.subject}}", true)]
    [InlineData("{{trigger.subject}}", true)]
    [InlineData("{{ 'Order' + ' Inquiry' }}", false)]
    [InlineData("Order Inquiry #3003 - Model X200 Controllers", true)]
    public void TriggerFilter_ValueFormulaReadsTheEmail(string value, bool expected)
    {
        var config = IncomingWebhookConfig.Read(JsonSerializer.Serialize(new
        {
            isSimpleFilter = true,
            filterGroups = new[] { new { logicalOp = "AND", rules = new[] { new { type = "rule", field = "subject", @operator = "is", value, logicalOp = "AND" } } } }
        }));
        using var email = JsonDocument.Parse(OutlookEmailMapper.MapMessage(OutlookEmailMapperTests.GraphMessage()).ToJsonString());
        config.ResolveValues(v => IncomingWebhookConfig.RenderValue(v, email.RootElement, "aa"));
        config.Matches(email.RootElement, "aa").Should().Be(expected);
    }

    [Fact]
    public async Task SearchEmails_WithoutQuery_IsRequired()
    {
        var search = Step(2, "ae", "query", "outlook-search-emails", new { outlookConnectionId = ConnectionId.ToString(), query = "" });
        var act = () => Run(search, TriggerPayload(), TriggerFlow(search));
        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>().WithMessage("Validation error: {'query': 'required field'}");
    }

    [Fact]
    public async Task SearchAttachments_GivesFileTransferHandlesOfTheAccount()
    {
        _mail.ListAttachmentsAsync("token", null, "AQMkADAw-msg-1=", 5, Arg.Any<CancellationToken>()).Returns(new List<JsonObject>
        {
            JsonNode.Parse("""{"id":"att1","name":"Requirement-Sheet.pdf","contentType":"application/pdf","size":13492,"isInline":false}""")!.AsObject()
        });
        var search = Step(2, "ag", "query", "outlook-search-attachments", new { outlookConnectionId = ConnectionId.ToString(), emailId = "{{aa.id}}", limit = 5 });
        var output = JsonNode.Parse(await Run(search, TriggerPayload(), TriggerFlow(search)))!;
        var item = output["records"]![0]!;
        item["name"]!.GetValue<string>().Should().Be("Requirement-Sheet.pdf");
        item["message_id"]!.GetValue<string>().Should().Be("AQMkADAw-msg-1=");
        var handle = OutlookAttachmentHandle.Parse(item["file_transfer_handle"]!.GetValue<string>());
        handle.Should().Be(new OutlookAttachmentHandle.Value(ConnectionId, 7, null, "AQMkADAw-msg-1=", "att1"));
    }

    [Fact]
    public async Task SendWithAttachments_OutputsTheSentValuesWithDefaults()
    {
        ServeUrls(new() { ["https://www.w3.org/dummy.pdf"] = (System.Net.HttpStatusCode.OK, new byte[13264]) });
        var send = Step(2, "af", "email", "outlook-send-email-attachments", new
        {
            outlookConnectionId = ConnectionId.ToString(), toAddresses = "meet@kristatech.com", subject = "Acknowledgement: {{aa.subject}}",
            body = "<p>Received</p><p>{{aa.has_attachments}}</p>", attachmentNames = "Acknowledgement.pdf", attachmentUrls = "https://www.w3.org/dummy.pdf"
        });
        var output = await Run(send, TriggerPayload(), TriggerFlow(send));
        JsonEqual(output, """{"content_type":"HTML","to_addresses":"meet@kristatech.com","importance":"Normal","subject":"Acknowledgement: Order Inquiry #3003 - Model X200 Controllers","body":"<p>Received</p>\n<p>True</p>","_metadata":{"stats":{"max_file_size":13264,"n_files":1,"total_bytes_streamed":13264}}}""");
        await _mail.Received(1).SendWithAttachmentsAsync("token", Arg.Is<PipelineEmailMessage>(m =>
            m.To == "meet@kristatech.com" && m.ContentAttachments!.Count == 1 && m.ContentAttachments[0].FileName == "Acknowledgement.pdf" && m.ContentAttachments[0].Content.Length == 13264 && m.UrlAttachments!.Count == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendWithAttachments_BrokenUrl_FailsWithQuickbaseMessage()
    {
        ServeUrls(new());
        var send = Step(2, "af", "email", "outlook-send-email-attachments", new
        {
            outlookConnectionId = ConnectionId.ToString(), toAddresses = "a@b.com", subject = "s", body = "b", attachmentUrls = "https://x/missing.txt"
        });
        var act = () => Run(send, TriggerPayload(), TriggerFlow(send));
        // An empty 404 body: Quickbase names the URL (live 2026-12-02, httpbin.org/status/404).
        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>()
            .WithMessage("Remote service reported an error: HTTP status code 404 for URL https://x/missing.txt");
    }

    [Fact]
    public async Task SendWithAttachments_TwoFiles_StatsCountLargestAndTotal_AndLaterStepsReadThem()
    {
        ServeUrls(new()
        {
            ["https://files.test/a.pdf"] = (System.Net.HttpStatusCode.OK, new byte[13264]),
            ["https://files.test/b.txt"] = (System.Net.HttpStatusCode.OK, new byte[6097])
        });
        var send = Step(2, "af", "email", "outlook-send-email-attachments", new
        {
            outlookConnectionId = ConnectionId.ToString(), toAddresses = "a@b.com", subject = "s", body = "b",
            attachmentNames = "a.pdf\nb.txt", attachmentUrls = "https://files.test/a.pdf\nhttps://files.test/b.txt"
        });
        var output = JsonNode.Parse(await Run(send, TriggerPayload(), TriggerFlow(send)))!;
        JsonEqual(output["_metadata"]!.ToJsonString(), """{"stats":{"max_file_size":13264,"n_files":2,"total_bytes_streamed":19361}}""");
        var payload = new { steps = new { aa = JsonNode.Parse(OutlookEmailMapper.MapMessage(OutlookEmailMapperTests.GraphMessage()).ToJsonString()), af = output } };
        Render("n={{steps.af._metadata.stats.n_files}}|max={{steps.af._metadata.stats.max_file_size}}|total={{steps.af._metadata.stats.total_bytes_streamed}}",
            payload, TriggerFlow(send)).Should().Be("n=2|max=13264|total=19361");
    }

    [Fact]
    public async Task SendWithAttachments_WithoutAttachments_IsRequired()
    {
        var send = Step(2, "af", "email", "outlook-send-email-attachments", new { outlookConnectionId = ConnectionId.ToString(), toAddresses = "a@b.com", subject = "s", body = "b" });
        var act = () => Run(send, TriggerPayload(), TriggerFlow(send));
        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>().WithMessage("Validation error: in field **attachments**: required field");
    }

    [Fact]
    public async Task Reply_ToLookUp_RepliesToAllWithQuickbaseOutput()
    {
        var lookup = Step(2, "ad", "query", "outlook-lookup-email", new { outlookConnectionId = ConnectionId.ToString(), emailId = "{{aa.id}}" });
        var reply = Step(3, "ac", "email", "outlook-reply-email", new
        {
            outlookConnectionId = ConnectionId.ToString(), targetStepId = "ad", conversationHistory = "truncate",
            body = "<p>Dear {{aa.from_address.email_address.name}},</p><p>Thank you.</p>"
        });
        var payload = new { steps = new { aa = JsonNode.Parse(OutlookEmailMapper.MapMessage(OutlookEmailMapperTests.GraphMessage()).ToJsonString()),
                                           ad = JsonNode.Parse(OutlookEmailMapper.MapMessage(OutlookEmailMapperTests.GraphMessage()).ToJsonString()) } };
        var output = await Run(reply, payload, TriggerFlow(lookup, reply));
        JsonEqual(output, """{"content_type":"HTML","save_to_sent_items":true,"body":"<p>Dear Meet Jivani,</p>\n<p>Thank you.</p>","_metadata":{"stats":{"max_file_size":0,"n_files":0,"total_bytes_streamed":0}}}""");
        await _mail.Received(1).ReplyAllAsync("token", null, "AQMkADAw-msg-1=", Arg.Is<OutlookReply>(r =>
            !r.KeepHistory && r.SaveToSentItems && r.To == null && r.Attachments.Count == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reply_KeepHistory_SaveNo_AndOverrides()
    {
        var lookup = Step(2, "ad", "query", "outlook-lookup-email", new { outlookConnectionId = ConnectionId.ToString(), emailId = "{{aa.id}}" });
        var reply = Step(3, "ah", "email", "outlook-reply-email", new
        {
            outlookConnectionId = ConnectionId.ToString(), targetStepId = "ad", conversationHistory = "keep", body = "<p>Follow-up</p>",
            toAddresses = "meet@kristatech.com", subject = "Follow-up: {{aa.subject}}", saveToSentItems = "No"
        });
        var payload = new { steps = new { aa = JsonNode.Parse(OutlookEmailMapper.MapMessage(OutlookEmailMapperTests.GraphMessage()).ToJsonString()),
                                           ad = JsonNode.Parse(OutlookEmailMapper.MapMessage(OutlookEmailMapperTests.GraphMessage()).ToJsonString()) } };
        var output = await Run(reply, payload, TriggerFlow(lookup, reply));
        JsonEqual(output, """{"to_addresses":"meet@kristatech.com","subject":"Follow-up: Order Inquiry #3003 - Model X200 Controllers","save_to_sent_items":false,"body":"<p>Follow-up</p>","_metadata":{"stats":{"max_file_size":0,"n_files":0,"total_bytes_streamed":0}}}""");
        await _mail.Received(1).ReplyAllAsync("token", null, "AQMkADAw-msg-1=", Arg.Is<OutlookReply>(r =>
            r.KeepHistory && !r.SaveToSentItems && r.To == "meet@kristatech.com"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reply_ToSendAnEmail_FailsAsQuickbase()
    {
        var send = Step(2, "ap", "email", "send-email-outlook", new { outlookConnectionId = ConnectionId.ToString() });
        var reply = Step(3, "aq", "email", "outlook-reply-email", new { outlookConnectionId = ConnectionId.ToString(), targetStepId = "ap", body = "x" });
        var act = () => Run(reply, TriggerPayload(), TriggerFlow(send, reply));
        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>().WithMessage("Validation error: Missing target resource");
    }

    [Fact]
    public async Task Reply_ToSendWithAttachments_FailsAsQuickbase()
    {
        var send = Step(2, "an", "email", "outlook-send-email-attachments", new { outlookConnectionId = ConnectionId.ToString() });
        var reply = Step(3, "ao", "email", "outlook-reply-email", new { outlookConnectionId = ConnectionId.ToString(), targetStepId = "an", body = "x" });
        var act = () => Run(reply, TriggerPayload(), TriggerFlow(send, reply));
        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>().WithMessage("Remote service reported an error: Resource not found for the segment 'replyAll'.");
    }

    [Fact]
    public async Task Reply_InsideLoopOverSearchEmails_RepliesToTheItem()
    {
        var search = Step(2, "ae", "query", "outlook-search-emails", new { outlookConnectionId = ConnectionId.ToString(), query = "Order" });
        var loop = Step(3, "lp", "loop", "for-each", new { loopOverStepId = "ae" });
        var reply = Step(4, "ar", "email", "outlook-reply-email", new { outlookConnectionId = ConnectionId.ToString(), targetStepId = "lp", body = "<p>{{ae.subject}}</p>" }, parent: 3);
        var item = JsonNode.Parse(OutlookEmailMapper.MapMessage(OutlookEmailMapperTests.GraphMessage()).ToJsonString());
        var payload = new { steps = new { lp = new { item, index = 0, is_first = true, is_last = true } } };
        var output = await Run(reply, payload, TriggerFlow(search, loop, reply), "trigger_1/lp/loop_index_0");
        JsonNode.Parse(output)!["body"]!.GetValue<string>().Should().Be("<p>Order Inquiry #3003 - Model X200 Controllers</p>");
        await _mail.Received(1).ReplyAllAsync("token", null, "AQMkADAw-msg-1=", Arg.Any<OutlookReply>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Step_WithoutAccount_AsksForOne()
    {
        var lookup = Step(2, "ad", "query", "outlook-lookup-email", new { emailId = "x" });
        var act = () => Run(lookup, TriggerPayload(), TriggerFlow(lookup));
        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>().WithMessage("Select a Microsoft Outlook account*");
    }

    [Fact]
    public async Task GraphErrors_PermanentAreNotRetried_ThrottlingIs()
    {
        var lookup = Step(2, "ad", "query", "outlook-lookup-email", new { outlookConnectionId = ConnectionId.ToString(), emailId = "bad" });
        _mail.GetMessageAsync("token", null, "bad", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<JsonObject>(new OutlookRemoteException("Remote service reported an error: Id is malformed.", 400)));
        var permanent = () => Run(lookup, TriggerPayload(), TriggerFlow(lookup));
        await permanent.Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>().WithMessage("Remote service reported an error: Id is malformed.");

        _mail.GetMessageAsync("token", null, "bad", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<JsonObject>(new OutlookRemoteException("Remote service reported an error: Too many requests", 429)));
        var throttled = () => Run(lookup, TriggerPayload(), TriggerFlow(lookup));
        await throttled.Should().ThrowAsync<OutlookRemoteException>();
    }
}

public class OutlookGraphMailClientTests
{
    private static (OutlookGraphMailClient Client, RecordingHandler Handler) Create()
    {
        var handler = new RecordingHandler();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Microsoft:GraphBaseUrl"] = "https://graph.test/v1.0" }).Build();
        var client = new OutlookGraphMailClient(handler.Factory(), Substitute.For<IOutlookGraphMailSender>(), config);
        return (client, handler);
    }

    [Fact]
    public async Task Search_UsesGraphSearchInFolderAndPages()
    {
        var (client, handler) = Create();
        handler.Respond = (request, _) => request.RequestUri!.ToString().Contains("skiptoken")
            ? RecordingHandler.Json(HttpStatusCode.OK, new { value = new[] { new { id = "2" } } })
            : RecordingHandler.Json(HttpStatusCode.OK, new Dictionary<string, object> { ["value"] = new[] { new { id = "1" } }, ["@odata.nextLink"] = "https://graph.test/v1.0/next?skiptoken=x" });
        var found = await client.SearchMessagesAsync("t", "shared@x.com", "folder 1", "Order \"X\"", null, CancellationToken.None);
        found.Select(m => m["id"]!.GetValue<string>()).Should().Equal("1", "2");
        var first = Uri.UnescapeDataString(handler.Calls[0].Url);
        first.Should().StartWith("https://graph.test/v1.0/users/shared@x.com/mailFolders/folder 1/messages?$search=\"Order%20%22X%22\"");
        first.Should().Contain("$expand=attachments($select=name)");
        handler.Calls[0].Authorization.Should().Be("Bearer t");
    }

    [Fact]
    public async Task Search_StopsAtLimit()
    {
        var (client, handler) = Create();
        handler.Respond = (_, _) => RecordingHandler.Json(HttpStatusCode.OK, new { value = new[] { new { id = "1" }, new { id = "2" }, new { id = "3" } } });
        (await client.SearchMessagesAsync("t", null, null, "q", 2, CancellationToken.None)).Should().HaveCount(2);
        handler.Calls[0].Url.Should().StartWith("https://graph.test/v1.0/me/messages?").And.Contain("%24top=2".Replace("%24", "$"));
    }

    [Fact]
    public async Task Errors_UseQuickbaseWording()
    {
        var (client, handler) = Create();
        handler.Respond = (_, _) => RecordingHandler.Json(HttpStatusCode.NotFound, new { error = new { code = "ErrorItemNotFound", message = "The specified object was not found in the store." } });
        var act = () => client.GetMessageAsync("t", null, "missing", CancellationToken.None);
        await act.Should().ThrowAsync<OutlookRemoteException>().WithMessage("Remote service reported an error: The specified object was not found in the store.");
    }

    [Fact]
    public async Task ReplyAll_TruncateHistory_SendsTheBodyAsTheMessage()
    {
        var (client, handler) = Create();
        handler.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted);
        await client.ReplyAllAsync("t", null, "msg1", new OutlookReply("<p>Hi</p>", "HTML", false, null, "cc@x.com", null, null, null, true,
            [new PipelineEmailContentAttachment("a.txt", "text/plain", [1, 2, 3])]), CancellationToken.None);
        handler.Calls.Select(c => c.Method + " " + c.Url.Replace("https://graph.test/v1.0", "")).Should().Equal("POST /me/messages/msg1/replyAll");
        var body = JsonNode.Parse(handler.Calls[0].Body)!;
        body["comment"].Should().BeNull();
        body["message"]!["body"]!["content"]!.GetValue<string>().Should().Be("<p>Hi</p>");
        body["message"]!["body"]!["contentType"]!.GetValue<string>().Should().Be("HTML");
        body["message"]!["ccRecipients"]![0]!["emailAddress"]!["address"]!.GetValue<string>().Should().Be("cc@x.com");
        body["message"]!["toRecipients"].Should().BeNull();
        body["message"]!["attachments"]![0]!["name"]!.GetValue<string>().Should().Be("a.txt");
        body["message"]!["attachments"]![0]!["contentBytes"]!.GetValue<string>().Should().Be("AQID");
    }

    [Fact]
    public async Task ReplyAll_KeepHistory_UsesComment_AndSaveNoMakesOneCallOnly()
    {
        // Quickbase keeps the sent copy even with Save to Sent Items = No (verified in Meet's Sent Items), so only replyAll is called.
        var (client, handler) = Create();
        handler.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted);
        await client.ReplyAllAsync("t", null, "msg1", new OutlookReply("<p>Hi</p>", "HTML", true, "to@x.com", null, null, null, "Subj", false, []), CancellationToken.None);
        handler.Calls.Select(c => c.Method + " " + c.Url.Replace("https://graph.test/v1.0", "")).Should().Equal("POST /me/messages/msg1/replyAll");
        var body = JsonNode.Parse(handler.Calls[0].Body)!;
        body["comment"]!.GetValue<string>().Should().Be("<p>Hi</p>");
        body["message"]!["body"].Should().BeNull();
        body["message"]!["subject"]!.GetValue<string>().Should().Be("Subj");
        body["message"]!["toRecipients"]![0]!["emailAddress"]!["address"]!.GetValue<string>().Should().Be("to@x.com");
    }

    [Fact]
    public async Task ReplyAll_SharedMailbox_UsesUsersPath()
    {
        var (client, handler) = Create();
        handler.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted);
        await client.ReplyAllAsync("t", "sales@x.com", "msg1", new OutlookReply("b", "text", false, null, null, null, null, null, true, []), CancellationToken.None);
        handler.Calls[0].Url.Should().Be("https://graph.test/v1.0/users/sales%40x.com/messages/msg1/replyAll");
        JsonNode.Parse(handler.Calls[0].Body)!["message"]!["body"]!["contentType"]!.GetValue<string>().Should().Be("Text");
    }

    [Fact]
    public async Task NewMessages_FilterSinceCheckpointOldestFirst()
    {
        var (client, handler) = Create();
        handler.Respond = (_, _) => RecordingHandler.Json(HttpStatusCode.OK, new { value = Array.Empty<object>() });
        await client.ListNewMessagesAsync("t", null, null, new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.Zero), 100, CancellationToken.None);
        Uri.UnescapeDataString(handler.Calls[0].Url).Should().StartWith("https://graph.test/v1.0/me/mailFolders/inbox/messages?$filter=receivedDateTime ge 2026-12-01T14:00:00Z&$orderby=receivedDateTime asc");
    }
}
