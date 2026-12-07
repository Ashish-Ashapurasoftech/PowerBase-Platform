using PowerBase.Application.Common.Interfaces;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PowerBase.Application.Pipelines.Outlook;

namespace PowerBase.Application.Pipelines;

/// <summary>Search Emails: Graph $search over from / subject / body, then the FILTERS and Limit; the list a loop iterates.</summary>
public partial class PipelineEngine
{
    private async Task<string> RunOutlookSearchEmailsAsync(OutlookStepContext c)
    {
        var query = c.Eval(c.Config.Query);
        var limit = c.Config.LimitValue();
        c.StepRun.InputContext = SerializeAndSanitizeAudit(new { Query = query, Folder = c.Config.FolderName ?? c.Config.FolderId, SharedMailbox = c.Mailbox, Limit = limit, Filters = OutlookFilterInput(c.Step) });
        if (string.IsNullOrWhiteSpace(query)) throw new InvalidOperationException("Validation error: {'query': 'required field'}");
        var filter = OutlookFilter(c.Step, c.Eval);
        var found = limit == 0 ? [] : await c.Mail.SearchMessagesAsync(await c.Token(), c.Mailbox, NullIfBlank(c.Config.FolderId), query, filter == null ? limit : null, c.Ct);
        var items = found.Select(OutlookEmailMapper.MapMessage).Where(item => filter == null || filter.Matches(Element(item), c.Step.RefId));
        if (filter != null && limit is > 0) items = items.Take(limit.Value);
        return OutlookList(items.ToList());
    }
}
