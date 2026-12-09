using System.Collections.Generic;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using PowerBase.Application.Common.Models;

namespace PowerBase.API.Workers;

/// <summary>
/// A page of a recorded field job (<see cref="SearchIndexMessage.JobId"/>) is only worth indexing while its job is still at the page's
/// start. Once the job row is gone (the job ended, or a newer identical job replaced it) or has moved on, another copy of the page got
/// there first: the relay re-sends a job that has not moved for a while, and in a backlog the original is still waiting in the queue, so
/// the same page is queued twice. Nothing stops the second copy later (a heavy message has no record id, so the broker cannot see it is a
/// repeat): it read and indexed a whole page, and only then lost the compare-and-set that moves the job, and did not move it.
/// Checking the job first costs one read for the whole batch and drops those copies before any page is read.
/// </summary>
internal static class StaleJobPages
{
    /// <summary>The message as a recorded field-job page (a backfill or nullify page that names its job); null for anything else, or for a
    /// body that cannot be read (the batch handles those as before).</summary>
    internal static SearchIndexMessage? AsJobPage(ServiceBusReceivedMessage message)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<SearchIndexMessage>(message.Body);
            var isFieldJobPage = parsed is { JobId: not null, Action: IndexAction.BackfillField or IndexAction.NullifyField };
            return isFieldJobPage ? parsed : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The messages of <paramref name="pages"/> (all of one tenant, in the order received) that are not worth running: their job
    /// is gone or has moved on, or an earlier message of the same batch is the same page of the same job (both would pass the position
    /// check, and the second would lose the compare-and-set after indexing the page).</summary>
    internal static List<ServiceBusReceivedMessage> FindStale(
        IEnumerable<(ServiceBusReceivedMessage Message, SearchIndexMessage Page)> pages, IReadOnlyDictionary<long, long> positions)
    {
        var stale = new List<ServiceBusReceivedMessage>();
        var seen = new HashSet<(long JobId, long AfterId)>();
        foreach (var (message, page) in pages)
        {
            if (IsStale(page, positions) || !seen.Add((page.JobId!.Value, page.AfterId ?? 0)))
                stale.Add(message);
        }
        return stale;
    }

    /// <summary>True when the page's job is no longer where the page starts. <paramref name="positions"/> holds the jobs that still exist
    /// (job id to AfterId). A message without a position (paged by number, queued before paging by id) starts at 0, which is what the
    /// worker's compare-and-set uses too.</summary>
    internal static bool IsStale(SearchIndexMessage page, IReadOnlyDictionary<long, long> positions) =>
        !positions.TryGetValue(page.JobId!.Value, out var at) || at != (page.AfterId ?? 0);
}
