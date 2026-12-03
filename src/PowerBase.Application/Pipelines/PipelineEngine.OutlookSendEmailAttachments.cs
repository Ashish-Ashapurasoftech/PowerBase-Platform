using PowerBase.Application.Common.Interfaces;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PowerBase.Application.Pipelines.Outlook;

namespace PowerBase.Application.Pipelines;

/// <summary>Send an Email with Attachments: one file per line of Name / URL; outputs the mapped values Quickbase records.</summary>
public partial class PipelineEngine
{
    /// <summary>Quickbase's Input of an Outlook "Send an Email" (live, 2026-12-02), keys in its order.</summary>
    public static Dictionary<string, object?> OutlookSendEmailInput(string? to, string? cc, string? bcc, string? from, string? subject, string? body,
        string? contentType, string? importance, string? saveToSentItems)
    {
        var input = new Dictionary<string, object?>
        {
            ["content_type"] = string.Equals(contentType?.Trim(), "Plain Text", StringComparison.OrdinalIgnoreCase)
                || string.Equals(contentType?.Trim(), "text", StringComparison.OrdinalIgnoreCase) ? "text" : "HTML",
            ["to_addresses"] = to
        };
        if (!string.IsNullOrWhiteSpace(cc)) input["cc_addresses"] = cc;
        if (!string.IsNullOrWhiteSpace(bcc)) input["bcc_addresses"] = bcc;
        if (!string.IsNullOrWhiteSpace(from)) input["from_address"] = from;
        input["importance"] = string.IsNullOrWhiteSpace(importance) ? "Normal" : importance.Trim();
        input["subject"] = subject;
        input["body"] = body == null ? null : OutlookEmailMapper.FormatHtmlField(body);
        input["save_to_sent_items"] = !string.Equals(saveToSentItems?.Trim(), "No", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(saveToSentItems?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
        return input;
    }

    private async Task<string> RunOutlookSendEmailAttachmentsAsync(OutlookStepContext c)
    {
        var output = OutlookSentValues(c.Config, c.Eval, includeImportance: true, includeSaveToSent: false);
        var files = OutlookEmailMapper.AttachmentLines(c.Eval(c.Config.AttachmentNames), c.Eval(c.Config.AttachmentUrls));
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new { Output = output, Attachments = files.Select(f => new { f.Name, f.Url }), SharedMailbox = c.Mailbox });
        if (files.Count == 0) throw new InvalidOperationException("Validation error: in field **attachments**: required field");
        foreach (var required in new[] { "to_addresses", "subject", "body" })
            if (output[required] is null) throw new InvalidOperationException($"Validation error: in field **{required}**: required field");
        var (urlFiles, contentFiles) = await OutlookAttachmentFilesAsync(files, c.Mail, c.Tokens, c.Owner, c.FileStorageService, c.Ct);
        // Every file is read here (not by the sender) so its size is known for Quickbase's Metadata › Stats.
        var allFiles = contentFiles.ToList();
        if (urlFiles.Count > 0) allFiles.AddRange(await DownloadUrlAttachmentsAsync(urlFiles, c.Ct));
        var message = new PipelineEmailMessage(
            (string)output["to_addresses"]!, (string)output["subject"]!, (string)output["body"]!,
            (string?)output["cc_addresses"], (string?)output["bcc_addresses"], (string?)output["from_address"], c.Mailbox,
            (string)output["content_type"]! == "text" ? "Plain Text" : "HTML", (string)output["importance"]!, "Yes",
            null, [], allFiles, RequireContent: true, MaxAttachmentBytes: PipelineEmailLimits.OUTLOOK_MAX_ATTACHMENT_BYTES);
        try { await c.Mail.SendWithAttachmentsAsync(await c.Token(), message, c.Ct); }
        catch (InvalidOperationException ex) when (Regex.Match(ex.Message, @"Attachment download failed \(HTTP (\d+)\)") is { Success: true } m)
        {
            throw new OutlookRemoteException($"Remote service reported an error: Remote service responded with HTTP status code {m.Groups[1].Value}");
        }
        output["_metadata"] = OutlookFileTransferMetadata(allFiles);
        return output.ToJsonString();
    }
}
