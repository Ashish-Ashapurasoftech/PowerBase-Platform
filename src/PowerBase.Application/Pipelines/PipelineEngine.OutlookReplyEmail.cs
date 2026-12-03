using PowerBase.Application.Common.Interfaces;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PowerBase.Application.Pipelines.Outlook;

namespace PowerBase.Application.Pipelines;

/// <summary>Reply to an email: replyAll on the target step's email, keeping or truncating the conversation history.</summary>
public partial class PipelineEngine
{
    private async Task<string> RunOutlookReplyEmailAsync(OutlookStepContext c)
    {
        var output = OutlookSentValues(c.Config, c.Eval, includeImportance: false, includeSaveToSent: true);
        var history = string.Equals(c.Config.ConversationHistory, "keep", StringComparison.OrdinalIgnoreCase) ? "keep" : "truncate";
        var files = OutlookEmailMapper.AttachmentLines(c.Eval(c.Config.AttachmentNames), c.Eval(c.Config.AttachmentUrls));
        // Recorded before the target is resolved: a reply without a target still shows what it would have sent (Quickbase's Input).
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new { Output = output, ConversationHistory = history,
            Attachments = files.Select(f => new { f.Name, f.Url }) });
        var (targetId, targetMailbox) = ResolveReplyTarget(c.Config, c.PayloadJson, c.ExecutionPath, c.AllSteps);
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new { Output = output, ConversationHistory = history, EmailId = targetId,
            Attachments = files.Select(f => new { f.Name, f.Url }) });
        if (output["body"] is null) throw new InvalidOperationException("Validation error: in field **body**: required field");
        var (urlFiles, contentFiles) = await OutlookAttachmentFilesAsync(files, c.Mail, c.Tokens, c.Owner, c.FileStorageService, c.Ct);
        var allFiles = contentFiles.ToList();
        if (urlFiles.Count > 0) allFiles.AddRange(await DownloadUrlAttachmentsAsync(urlFiles, c.Ct));
        var reply = new OutlookReply((string)output["body"]!, (string)output["content_type"]!, history == "keep",
            (string?)output["to_addresses"], (string?)output["cc_addresses"], (string?)output["bcc_addresses"],
            (string?)output["from_address"], (string?)output["subject"], (bool)output["save_to_sent_items"]!, allFiles);
        await c.Mail.ReplyAllAsync(await c.Token(), targetMailbox, targetId, reply, c.Ct);
        // Quickbase records no content type for a reply that keeps the history (live 2026-12-01/02: "keep" → no content_type key).
        if (history == "keep") output.Remove("content_type");
        output["_metadata"] = OutlookFileTransferMetadata(allFiles);
        return output.ToJsonString();
    }
}
