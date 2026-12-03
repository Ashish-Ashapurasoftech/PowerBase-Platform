using PowerBase.Application.Common.Interfaces;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PowerBase.Application.Pipelines.Outlook;

namespace PowerBase.Application.Pipelines;

/// <summary>Look Up an Email: reads one email by its id (Quickbase "Id is equal to").</summary>
public partial class PipelineEngine
{
    private async Task<string> RunOutlookLookUpEmailAsync(OutlookStepContext c)
    {
        var id = c.Eval(c.Config.EmailId).Trim();
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new { Id = id, SharedMailbox = c.Mailbox });
        if (id.Length == 0) throw new InvalidOperationException("Validation error: Can't lookup resource without lookup key value");
        var message = await c.Mail.GetMessageAsync(await c.Token(), c.Mailbox, id, c.Ct);
        return OutlookEmailMapper.MapMessage(message).ToJsonString();
    }
}
