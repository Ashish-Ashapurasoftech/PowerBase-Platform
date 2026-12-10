using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Common.Interfaces;

public class PipelineListItemDetail
{
    public Guid PublicId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsActive { get; set; }
    public DateTime CreatedOn { get; set; }
    public string? FirstStepType { get; set; }
    public string? FirstStepSubtype { get; set; }
}

public class SchedulerMetadataDto
{
    public IReadOnlyList<Pipeline> ActivePipelines { get; set; } = Array.Empty<Pipeline>();
    public IReadOnlyList<PipelineStep> ActiveScheduleSteps { get; set; } = Array.Empty<PipelineStep>();
    public IReadOnlyList<PipelineSchedule> ActiveSchedules { get; set; } = Array.Empty<PipelineSchedule>();
}

/// <summary>The record that triggered a pipeline run: its public id plus numeric Record ID (null if the record is gone).</summary>
public record PipelineTriggerRecordRef(Guid RecordPublicId, long? RecordId);

public interface IPipelineRepository
{
    Task<PipelineStatistics> GetStatisticsAsync(long pipelineId, DateTime asOfUtc, CancellationToken ct = default);
    Task<IReadOnlyList<AppField>> GetTableFieldsAsync(long tableId, CancellationToken ct = default);
    Task<SchedulerMetadataDto> GetSchedulerMetadataAsync(CancellationToken ct = default);
    Task<IReadOnlyList<long>> GetDeletedPipelineIdsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Pipeline>> GetPipelineStatesAsync(IEnumerable<long> ids, CancellationToken ct = default);
    Task<Pipeline> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<Pipeline?> GetByIdAsync(long id, CancellationToken ct = default);
    Task<long> GetIdByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    /// <param name="appPublicId">Only the PowerFlows of this app; null = every app (the PowerFlows list's App filter).</param>
    Task<IReadOnlyList<PipelineListItemDetail>> ListByUserPagedAsync(long userId, int page, int pageSize, string? search, string sortBy, bool sortDesc, bool? isActive, CancellationToken ct = default, Guid? appPublicId = null);
    Task<int> CountByUserAsync(long userId, string? search, bool? isActive, CancellationToken ct = default, Guid? appPublicId = null);
    /// <summary>Every non-deleted pipeline's id/name for this app, unpaged — for filter dropdowns only.</summary>
    Task<IReadOnlyList<(Guid PublicId, string Name)>> ListNamesByAppIdAsync(long appId, CancellationToken ct = default);
    /// <summary>Every non-deleted pipeline of this app, oldest first (Quickbase getAppEvents).</summary>
    Task<IReadOnlyList<Pipeline>> ListByAppIdAsync(long appId, CancellationToken ct = default);
    Task<IReadOnlyList<Pipeline>> ListAllActiveAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Pipeline>> FindCallablePipelinesAsync(long ownerId, string callDefinition, CancellationToken ct = default);
    Task<(Guid PublicId, long Id)> CreateAsync(Pipeline pipeline, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<int> UpdateAsync(Pipeline pipeline, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task DeleteAsync(Guid publicId, CancellationToken ct = default);
    Task SoftDeleteManyAsync(IEnumerable<Guid> publicIds, CancellationToken ct = default);

    Task<IReadOnlyList<PipelineStep>> GetStepsByPipelineIdAsync(long pipelineId, CancellationToken ct = default);
    Task SaveStepsAsync(long pipelineId, IEnumerable<PipelineStep> steps, byte[] rowVersion, bool deactivate = false, IDbTransaction? transaction = null, CancellationToken ct = default);

    Task<PipelineConnection?> GetConnectionByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<IReadOnlyList<PipelineConnection>> GetConnectionsByPipelineIdAsync(long pipelineId, CancellationToken ct = default);
    /// <summary>Connections of <paramref name="type"/> the user created in any (not deleted) PowerFlow of the tenant, newest first —
    /// the user's saved accounts, offered again in every step as Quickbase does.</summary>
    Task<IReadOnlyList<PipelineConnection>> ListConnectionsByCreatorAsync(long userId, string type, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PipelineConnection>>([]);
    Task<(Guid PublicId, long Id)> CreateConnectionAsync(PipelineConnection connection, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<int> UpdateConnectionAsync(PipelineConnection connection, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task DeleteConnectionAsync(Guid publicId, CancellationToken ct = default);

    Task<(Guid PublicId, long Id)> CreateRunAsync(PipelineRun run, CancellationToken ct = default);
    Task UpdateRunAsync(PipelineRun run, CancellationToken ct = default);
    Task<PipelineRun?> GetRunByMessageIdAsync(Guid messageId, CancellationToken ct = default);
    Task<long> CreateRunAttemptAsync(PipelineRunAttempt attempt, CancellationToken ct = default);
    Task UpdateRunAttemptAsync(PipelineRunAttempt attempt, CancellationToken ct = default);
    Task<bool> ReclaimStaleRunAsync(Guid messageId, string workerId, CancellationToken ct = default, int maxAttempts = 5);
    Task<bool> ClaimFailedRunRetryAsync(Guid messageId, string workerId, CancellationToken ct = default, int maxAttempts = 5);
    Task<bool> ClaimWaitingRunAsync(Guid messageId, string workerId, CancellationToken ct = default);
    Task<bool> ExtendRunLeaseAsync(Guid messageId, string workerId, CancellationToken ct = default);
    Task<long> CreateStepRunAsync(PipelineStepRun stepRun, CancellationToken ct = default);
    Task UpdateStepRunAsync(PipelineStepRun stepRun, CancellationToken ct = default);
    /// <summary>Writes many already finished step runs (status, start / end times and final audit set) with multi-row INSERTs —
    /// the history of a loop batch written in one go instead of an insert and an update per record.</summary>
    Task CreateCompletedStepRunsAsync(IReadOnlyList<PipelineStepRun> stepRuns, CancellationToken ct = default);
    Task<IReadOnlyList<PipelineStepRun>> GetStepRunsByRunIdAsync(long runId, CancellationToken ct = default);
    Task<IReadOnlyList<PipelineStepRun>> GetStepRunsByRunIdAsync(long runId, int page, int pageSize, CancellationToken ct = default);
    Task<int> CountStepRunsByRunIdAsync(long runId, CancellationToken ct = default);
    Task<PipelineRun?> GetRunByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<IReadOnlyList<PipelineRun>> GetRunsByPipelineIdAsync(long pipelineId, int page, int pageSize, CancellationToken ct = default);
    Task<int> CountRunsByPipelineIdAsync(long pipelineId, CancellationToken ct = default);
    Task<IReadOnlyList<(PipelineRun Run, string PipelineName, Guid PipelinePublicId)>> GetRunsByAppIdAsync(long appId, long? pipelineId, DateTime? fromDate, DateTime? toDate, int page, int pageSize, CancellationToken ct = default);
    Task<int> CountRunsByAppIdAsync(long appId, long? pipelineId, DateTime? fromDate, DateTime? toDate, CancellationToken ct = default);

    /// <summary>For each run, the record that triggered it (read from the trigger step's stored input):
    /// its public id and its numeric Record ID (RID). Runs with no triggering record (manual, scheduled,
    /// bulk) are simply absent. <c>RecordId</c> is null when the record can no longer be found.</summary>
    Task<IReadOnlyDictionary<long, PipelineTriggerRecordRef>> GetTriggerRecordRefsByRunIdsAsync(IReadOnlyCollection<long> runIds, CancellationToken ct = default);

    // Staging table operations for On New Bulk Event
    Task InsertBulkEventRecordsAsync(List<PipelineBulkEventRecord> records, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<IReadOnlyList<PipelineBulkEventRecord>> GetBulkEventRecordsPreviewAsync(Guid bulkEventId, int limit, CancellationToken ct = default);
    Task<IReadOnlyList<PipelineBulkEventRecord>> GetPendingBulkEventRecordsPageAsync(Guid bulkEventId, int page, int pageSize, CancellationToken ct = default);
    /// <summary>Every record of a bulk event after <paramref name="afterOrdinal"/>, in order, whatever its Processed status: for a
    /// loop over the trigger records that runs more than once in a run (inside another loop, or a second loop over them).</summary>
    Task<IReadOnlyList<PipelineBulkEventRecord>> GetBulkEventRecordsAfterOrdinalAsync(Guid bulkEventId, int afterOrdinal, int pageSize, CancellationToken ct = default);
    Task MarkBulkEventRecordsProcessedAsync(List<long> ids, byte processedStatus, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task DeleteExpiredBulkEventRecordsAsync(DateTime createdBefore, CancellationToken ct = default);
    Task<PipelineSearchWorkset> GetOrCreateSearchWorksetAsync(Guid worksetId, Guid runMessageId, string stepRefId, long snapshotMaxRecordId, CancellationToken ct = default);
    Task AppendSearchWorksetPageAsync(PipelineSearchWorkset workset, List<PipelineBulkEventRecord> records, long lastRecordId, CancellationToken ct = default);
    /// <summary>Marks a workset that has staged nothing yet as being filled from Azure AI Search.</summary>
    Task BeginAiSearchWorksetDiscoveryAsync(Guid worksetId, CancellationToken ct = default);
    /// <summary>Puts a workset that has staged nothing back to being filled from SQL (AI Search found nothing or was unavailable).</summary>
    Task UseSqlForSearchWorksetDiscoveryAsync(Guid worksetId, CancellationToken ct = default);
    /// <summary>Stages one page of AI-found records and moves the AI cursor past it, atomically (the cursor must still be
    /// <see cref="PipelineSearchWorkset.LastSearchCursor"/>). An empty page still advances the cursor.</summary>
    Task AppendSearchWorksetAiPageAsync(PipelineSearchWorkset workset, List<PipelineBulkEventRecord> records, string nextCursor, CancellationToken ct = default);
    /// <summary>Which of these records a search workset has already staged.</summary>
    Task<IReadOnlySet<Guid>> GetStagedSearchWorksetRecordsAsync(Guid worksetId, IReadOnlyCollection<Guid> recordPublicIds, CancellationToken ct = default);
    Task CompleteSearchWorksetDiscoveryAsync(Guid worksetId, CancellationToken ct = default);
    /// <summary>The first pending rows of a search workset with an ordinal above <paramref name="afterOrdinal"/>. A loop passes the last
    /// ordinal it finished, so each page is found right where the previous one ended instead of from the start of the workset.</summary>
    Task<IReadOnlyList<PipelineBulkEventRecord>> GetPendingSearchWorksetPageAsync(Guid worksetId, int pageSize, CancellationToken ct = default, long afterOrdinal = 0);
    Task MarkSearchWorksetRecordsProcessedAsync(Guid worksetId, List<long> ids, byte processedStatus, CancellationToken ct = default);
    /// <summary>Steps of ACTIVE PowerFlows that use field <paramref name="fid"/> of the table <paramref name="tablePublicId"/>
    /// (field IDs repeat across tables, so the table is needed to tell its field 10 from another table's). A disabled PowerFlow does not run and is not counted.</summary>
    Task<IReadOnlyList<(string PipelineName, string StepLabel)>> GetActivePipelineReferencesForFieldAsync(AppField field, Guid tablePublicId, CancellationToken ct = default);
    /// <summary>Steps of ACTIVE PowerFlows of any kind whose configuration names the table (trigger, search, create/update, copy records…). Disabled PowerFlows are not counted.</summary>
    Task<IReadOnlyList<(string PipelineName, string StepLabel)>> GetActivePipelineStepsUsingTableAsync(Guid tablePublicId, CancellationToken ct = default);
    /// <summary>Marks every step that names the table as not validated, so a disabled PowerFlow that used a deleted table cannot be enabled until it is fixed.</summary>
    Task InvalidateStepsUsingTableAsync(Guid tablePublicId, CancellationToken ct = default);
    /// <summary>Same check for many fields of one table in a single pass (active PowerFlows only): which of <paramref name="fids"/> each PowerFlow step uses.</summary>
    Task<IReadOnlyList<(int Fid, string PipelineName, string StepLabel)>> GetActivePipelineReferencesForTableFieldsAsync(IReadOnlyCollection<AppField> fields, Guid tablePublicId, CancellationToken ct = default);
    /// <summary>Triggers of PowerFlows in OTHER accounts that listen to this table (via a connection). With <paramref name="fids"/>, only
    /// those whose filters / trigger fields mention one of those fields.</summary>
    Task<int> GetCrossAccountTriggerCountAsync(Guid tablePublicId, IReadOnlyCollection<int>? fids = null, CancellationToken ct = default);
    Task<IReadOnlyList<Pipeline>> GetActivePipelinesReferencingFieldAsync(AppField field, Guid tablePublicId, CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetPipelineNamesForUserAsync(long userId, CancellationToken ct = default);
    Task<bool> NameExistsForUserAsync(long userId, string name, CancellationToken ct = default);
    Task<byte[]> GetRowVersionAsync(long pipelineId, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task InvalidateStepsReferencingFieldAsync(int fid, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<PipelineStep?> GetStepByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<bool> UpdateStepLastTriggeredOnAsync(long stepId, DateTime? oldTime, DateTime newTime, byte[] rowVersion, CancellationToken ct = default);
    Task<bool> UpdateStepConfigJsonAsync(long stepId, string configJson, byte[] rowVersion, CancellationToken ct = default);
    Task<IReadOnlyList<PipelineStep>> GetActiveScheduleStepsAsync(CancellationToken ct = default);

    Task<PipelineSchedule?> GetScheduleByPipelineIdAsync(long pipelineId, CancellationToken ct = default);
    Task<PipelineSchedule?> GetScheduleByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<(Guid PublicId, long Id)> CreateScheduleAsync(PipelineSchedule schedule, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<int> UpdateScheduleAsync(PipelineSchedule schedule, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task DeleteScheduleAsync(Guid publicId, CancellationToken ct = default);
    Task<IReadOnlyList<PipelineSchedule>> GetActivePipelineSchedulesAsync(CancellationToken ct = default);
    Task<bool> UpdateScheduleLastAndNextRunOnAsync(long scheduleId, DateTime? oldLastRun, DateTime newLastRun, DateTime? newNextRun, byte[] rowVersion, CancellationToken ct = default);
    
    Task<long> CreateOutboxItemAsync(PipelineOutboxItem item, IDbTransaction? transaction = null, CancellationToken ct = default);
    /// <summary>Writes many outbox items with multi-row inserts (one statement per chunk instead of one per item).</summary>
    Task CreateOutboxItemsAsync(IReadOnlyList<PipelineOutboxItem> items, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<IReadOnlyList<PipelineOutboxItem>> ClaimOutboxItemsAsync(string workerId, CancellationToken ct = default, int batchSize = 50);
    Task UpdateOutboxItemStatusAsync(long id, string workerId, byte status, DateTime? publishedOn = null, DateTime? failedOn = null, string? error = null, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task PruneOutboxItemsAsync(DateTime olderThan, CancellationToken ct = default);
    Task SyncTriggerSubscriptionsAsync(long pipelineId, IDbTransaction? tenantTransaction = null, CancellationToken ct = default);
}

public class PipelineStatistics
{
    public DateTime? LastTriggeredOn { get; set; }
    public long BillableStepRuns { get; set; }
    public long TotalStepRuns { get; set; }
    public DateTime UpdatedOn { get; set; }
}

