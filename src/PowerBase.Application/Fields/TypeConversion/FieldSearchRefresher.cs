using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Search;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>Refreshes a field's search-index copies after its stored values were rewritten (Change Type, or a parent key change that blanks an
/// unlinked reference). Never throws.</summary>
public interface IFieldSearchRefresher
{
    Task RefreshAsync(AppTable table, int fid, string targetTypeCode, SlotRef? oldSlot, CancellationToken ct);
}

public sealed class FieldSearchRefresher : IFieldSearchRefresher
{
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IAzureSearchService _searchService;
    private readonly IMessagePublisher _messagePublisher;
    private readonly IQueryContext _queryContext;
    private readonly ILogger? _logger;
    private readonly ISearchFieldJobs? _fieldJobs;

    public FieldSearchRefresher(
        IAppFieldRepository fieldRepo, IRecordRepository recordRepo, IAzureSearchService searchService,
        IMessagePublisher messagePublisher, IQueryContext queryContext, ILogger? logger = null, ISearchFieldJobs? fieldJobs = null)
    {
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _searchService = searchService;
        _messagePublisher = messagePublisher;
        _queryContext = queryContext;
        _logger = logger;
        _fieldJobs = fieldJobs;
    }

    /// <summary>How long the request waits for the search queue to take the job before answering; the send carries on after that.</summary>
    internal static readonly TimeSpan SearchQueueWait = TimeSpan.FromSeconds(3);

    /// <summary>Stored values changed, so their indexed copies are stale — same refresh UpdateFieldCommandHandler does after a Percent
    /// rescale, through the same slots and documents the indexer writes. A field that became a formula (no stored value) or a time of
    /// day (not indexed) is cleared instead, and a field that moved to another column has its old column emptied. Never throws: the
    /// type change itself succeeded.
    /// The change is already committed, so the request does not wait on Azure: the job is recorded in the database (meta.SearchFieldJob),
    /// then queued for the indexer worker, which writes every page. If the queue can't be reached the send carries on in the background and
    /// the search relay re-sends the recorded job, so the index still catches up. Where jobs can't be recorded, the shared
    /// <see cref="FieldSlotSync.SyncAsync"/> runs as before.</summary>
    public async Task RefreshAsync(AppTable table, int fid, string targetTypeCode, SlotRef? oldSlot, CancellationToken ct)
    {
        var notIndexed = PhysicalNaming.IsComputedTypeCode(targetTypeCode) || !SearchSlotResolver.IsIndexableType(targetTypeCode);
        Action<Exception, string> logError = (ex, message) => _logger?.LogError(ex, "{Message}", message);
        var tenantId = _queryContext.TenantId;

        long? jobId = null;
        try
        {
            var plan = await FieldSlotSync.PlanAsync(_fieldRepo, table.Id, fid, notIndexed, ct, oldSlot);
            if (!plan.HasTarget) return; // the index does not hold this field: nothing to write or empty

            var message = FieldSlotSync.Message(tenantId, table.AppId, table.Id, fid, notIndexed, oldSlot, afterId: 0);
            jobId = await FieldSlotSync.RecordJobAsync(_fieldJobs, message, logError);
            if (jobId is null)
            {
                await FieldSlotSync.SyncAsync(_fieldRepo, _recordRepo, _searchService, _messagePublisher, tenantId, table.AppId, table.Id, fid,
                    isNullify: notIndexed, clearSlot: oldSlot, logError, ct, _fieldJobs);
                return;
            }

            // Only singletons (publisher, search service, logger) are used past this point, so the work may outlive the request.
            var queued = FieldSlotSync.PublishAsync(_messagePublisher,
                FieldSlotSync.Message(tenantId, table.AppId, table.Id, fid, notIndexed, oldSlot, afterId: 0, jobId), logError, CancellationToken.None);

            // A field that became indexable can push the table past what the shared index takes (as in FieldSlotSync.SyncAsync).
            var fields = await _fieldRepo.ListByTableAsync(table.Id, ct);
            var moveTable = SearchSlotResolver.ShouldBeWide(fields) ? StartWideMigrationAsync(tenantId, table, logError) : Task.CompletedTask;

            await Task.WhenAny(Task.WhenAll(queued, moveTable), Task.Delay(SearchQueueWait, CancellationToken.None));
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
                logError(ex, jobId is null
                    ? $"Search index update for field {fid} of table {table.Id} could not be started. Run the search reindex for this table to repair it."
                    : $"Search index update for field {fid} of table {table.Id} is recorded; the search relay sends it.");
        }
    }

    private async Task StartWideMigrationAsync(long tenantId, AppTable table, Action<Exception, string> logError)
    {
        try
        {
            if (await _searchService.CanUseWideIndexAsync(table.Id, CancellationToken.None))
                await _messagePublisher.PublishAsync(SearchWideMigration.Message(tenantId, table.AppId, table.Id, 1, afterId: 0), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logError(ex, $"Could not check whether table {table.Id} has to move to its own search index; the indexer checks again.");
        }
    }
}
