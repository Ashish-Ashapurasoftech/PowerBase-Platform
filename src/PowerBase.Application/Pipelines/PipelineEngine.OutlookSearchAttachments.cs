using PowerBase.Application.Common.Interfaces;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PowerBase.Application.Pipelines.Outlook;

namespace PowerBase.Application.Pipelines;

/// <summary>Search Attachments: the attachments of one email, then the FILTERS and Limit; the list a loop iterates.</summary>
public partial class PipelineEngine
{
    private async Task<string> RunOutlookSearchAttachmentsAsync(OutlookStepContext c)
    {
        var emailId = c.Eval(c.Config.EmailId).Trim();
        var limit = c.Config.LimitValue();
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new { EmailId = emailId, SharedMailbox = c.Mailbox, Limit = limit, Filters = OutlookFilterInput(c.Step) });
        if (emailId.Length == 0) throw new InvalidOperationException("Validation error: {'email_id': 'required field'}");
        var filter = OutlookFilter(c.Step, c.Eval);
        var found = limit == 0 ? [] : await c.Mail.ListAttachmentsAsync(await c.Token(), c.Mailbox, emailId, filter == null ? limit : null, c.Ct);
        var items = found.Select(a => OutlookEmailMapper.MapAttachment(a, emailId, OutlookAttachmentHandle.Create(
                new OutlookAttachmentHandle.Value(c.ConnectionId, c.Owner, c.Mailbox, emailId, a["id"]?.GetValue<string>() ?? ""))))
            .Where(item => filter == null || filter.Matches(Element(item), c.Step.RefId));
        if (filter != null && limit is > 0) items = items.Take(limit.Value);
        return OutlookList(items.ToList());
    }
}
