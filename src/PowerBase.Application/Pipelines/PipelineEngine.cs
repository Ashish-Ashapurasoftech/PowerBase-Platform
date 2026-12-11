using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Records;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Enums;
using PowerBase.Domain.Exceptions;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Formulas;
using PowerBase.Application.Common.Formatting;
using PowerBase.Domain.ValueObjects;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport.OData;
using Scriban;
using Scriban.Runtime;

namespace PowerBase.Application.Pipelines;
public partial class PipelineEngine : IPipelineEngine
{
    /// <summary>Shared empty Computed dict for FormulaFilterSorter pairs built from rows that
    /// have no compute-on-read (formula) fields — only encrypted-field in-memory filtering.</summary>
    private static readonly Dictionary<long, object?> EmptyComputedValues = new();

    /// <summary>Computes Formula/Lookup/Summary values for rows read by a step (they have no stored
    /// column). Returns null when the table has none or the projectors are unavailable.</summary>
    private async Task<IReadOnlyList<IReadOnlyDictionary<long, object?>>?> ProjectComputedAsync(
        AppTable table, IReadOnlyList<AppField> fields,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken ct, bool inWriteTransaction = false)
    {
        if (rows.Count == 0 || !fields.Any(f => f.Fid.HasValue && PhysicalNaming.IsComputedTypeCode(f.TypeCode))) return null;
        // The computed values only enrich a step's output. A failure to compute them (a Lookup / Summary /
        // Reference whose settings point at a table this database doesn't have, a broken formula, …) must not
        // fail the step — for Create / Update Record the write has already been committed, so failing here
        // would report an error for a record that exists (and a retry would create it again). A broken
        // relationship field only loses its own value; every other computed value is still returned.
        // Inside the step's own write transaction the ordinary projector's reads would wait on that transaction's
        // lock (30 s each); the write-time projector reads without waiting and sees the step's uncommitted write.
        var writeTimeProjector = inWriteTransaction
            ? _serviceProvider.GetService(typeof(IPipelineWriteTimeRelationalProjector)) as PowerBase.Application.Relationships.IRelationalProjector
            : null;
        var relationalProjector = writeTimeProjector
            ?? _serviceProvider.GetService(typeof(PowerBase.Application.Relationships.IRelationalProjector)) as PowerBase.Application.Relationships.IRelationalProjector;
        var computed = await PipelineComputedProjection.ProjectAsync(
            relationalProjector,
            _serviceProvider.GetService(typeof(IFormulaProjector)) as IFormulaProjector,
            table, fields, rows, _logger, ct,
            // Reads that cannot block get the long budget; the ordinary projector inside the transaction only the short one.
            !inWriteTransaction ? null : writeTimeProjector != null ? PipelineComputedProjection.WriteTimeBudget : PipelineComputedProjection.InTransactionBudget);
        return computed?.Values;
    }

    /// <summary>Like <see cref="ProjectComputedAsync"/> but also projects a Reference's display text, so a
    /// filter can match what the user sees. Used only to evaluate filters, never to build step output.
    /// Fails the step, naming the field, when a field the filter reads cannot be computed.</summary>
    /// <returns>The per-row values, and whether they were <c>Narrowed</c> to just the filter's own formulas — in which
    /// case they are good for evaluating the filter only, and the matched rows still need their full projection.</returns>
    private async Task<(IReadOnlyList<IReadOnlyDictionary<long, object?>>? Values, bool Narrowed)> ProjectForFilterAsync(
        AppTable table, IReadOnlyList<AppField> fields,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, IEnumerable<long> filterFids, CancellationToken ct)
    {
        if (rows.Count == 0) return (null, false);
        if (!fields.Any(f => f.Fid.HasValue && (PhysicalNaming.IsComputedTypeCode(f.TypeCode) || f.TypeCode == "Reference"))) return (null, false);
        // A filter on stored (e.g. encrypted) fields reads the decrypted rows directly. Projecting every Formula / Lookup /
        // Summary of the table for each page just to throw the result away costs queries per page — at millions of rows,
        // hours. Project only when a field the filter reads really is computed (or a Reference matched by its label).
        var filterFidSet = filterFids as ISet<long> ?? filterFids.ToHashSet();
        if (!fields.Any(f => f.Fid.HasValue && filterFidSet.Contains(f.Fid.Value) &&
                             (PhysicalNaming.IsComputedTypeCode(f.TypeCode) || f.TypeCode == "Reference"))) return (null, false);

        // A filter on a plain Formula (e.g. "ORD000" & ToText([Record ID#])) needs that formula's value, not the table's
        // Lookups / Summaries / other formulas: those cost queries per page. When the formulas the filter reads depend only
        // on stored fields, evaluate just them, with no relationship projection at all.
        var formulaProjector = _serviceProvider.GetService(typeof(IFormulaProjector)) as IFormulaProjector;
        var filterFields = fields.Where(f => f.Fid.HasValue && filterFidSet.Contains(f.Fid.Value)).ToList();
        if (formulaProjector != null && filterFields.All(f => FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings)))
        {
            var filterFormulaFids = filterFields.Select(f => (long)f.Fid!.Value).ToList();
            var dependencies = formulaProjector.GetFormulaDependencies(fields, filterFormulaFids);
            if (dependencies != null && filterFormulaFids.All(dependencies.Contains))
            {
                var fieldsByFid = fields.Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
                var dependsOnComputed = dependencies.Any(fid => !filterFormulaFids.Contains(fid) &&
                    fieldsByFid.TryGetValue(fid, out var dep) && (PhysicalNaming.IsComputedTypeCode(dep.TypeCode) || dep.TypeCode == "Reference"));
                if (!dependsOnComputed)
                {
                    var narrowFields = fields.Where(f => f.Fid.HasValue &&
                        (!(PhysicalNaming.IsComputedTypeCode(f.TypeCode) || f.TypeCode == "Reference") || filterFormulaFids.Contains(f.Fid.Value))).ToList();
                    var narrow = await PipelineComputedProjection.ProjectAsync(
                        null, formulaProjector, table, narrowFields, rows, _logger, ct);
                    PipelineComputedProjection.ThrowIfNeeded(narrow, fields, filterFids, "Search Records");
                    return (narrow?.Values, narrow != null);
                }
            }
        }

        var computed = await PipelineComputedProjection.ProjectAsync(
            _serviceProvider.GetService(typeof(PowerBase.Application.Relationships.IRelationalProjector)) as PowerBase.Application.Relationships.IRelationalProjector,
            _serviceProvider.GetService(typeof(IFormulaProjector)) as IFormulaProjector,
            table, fields, rows, _logger, ct);
        PipelineComputedProjection.ThrowIfNeeded(computed, fields, filterFids, "Search Records");
        return (computed?.Values, false);
    }

    private static IReadOnlyDictionary<string, object?> MergeComputed(
        IReadOnlyDictionary<string, object?> row, IReadOnlyDictionary<long, object?> computed)
    {
        if (computed.Count == 0) return row;
        var merged = new Dictionary<string, object?>(row);
        foreach (var kvp in computed) merged[PhysicalNaming.ColumnName((int)kvp.Key)] = kvp.Value;
        return merged;
    }

    /// <summary>Whether this Loop over the bulk trigger's records is the one that checks them off (meta.PipelineBulkEventRecord.Processed).
    /// Only one loop can: the first loop over them, in the step tree's order, that is not inside another loop. It runs at most once
    /// per run, so an interrupted run resumes it from the first record left. Every other loop over the same records — one inside
    /// another loop (it runs again for each outer item) or a second loop over them — reads them all, in order, each time it runs:
    /// the check marks would leave it nothing after the first pass. A retried run replays it from the start, and the
    /// step receipts keep the actions it already completed from running twice.</summary>
    internal static bool IsPrimaryBulkEventLoop(PipelineStep loop, IReadOnlyList<PipelineStep> allSteps)
    {
        var source = LoopOverStepRef(loop);
        if (source == null) return false;
        var byId = allSteps.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
        bool InsideLoop(PipelineStep step)
        {
            var seen = new HashSet<long>();
            for (var parentId = step.ParentStepId; parentId.HasValue && seen.Add(parentId.Value) && byId.TryGetValue(parentId.Value, out var parent);
                 parentId = parent.ParentStepId)
                if (parent.Subtype is "loop" or "for-each") return true;
            return false;
        }
        var children = allSteps.ToLookup(s => s.ParentStepId);
        PipelineStep? First(long? parentId)
        {
            // A container's branches in the order the editor shows them; a top-level step carries no branch (or "children").
            static int BranchRank(string? branch) => branch?.ToLowerInvariant() switch
            {
                null or "" or "children" => 0, "elsechildren" => 1, "successchildren" => 2, "errorchildren" => 3, _ => 4
            };
            foreach (var step in children[parentId].OrderBy(s => BranchRank(s.ParentBranch)).ThenBy(s => s.DisplayOrder).ThenBy(s => s.Id))
            {
                if (step.Subtype is "loop" or "for-each" && string.Equals(LoopOverStepRef(step), source, StringComparison.Ordinal) && !InsideLoop(step))
                    return step;
                if (step.Subtype is not ("loop" or "for-each") && First(step.Id) is { } inner) return inner;
            }
            return null;
        }
        return First(null)?.Id == loop.Id;
    }

    private static string? LoopOverStepRef(PipelineStep step)
    {
        if (step.Subtype is not ("loop" or "for-each") || string.IsNullOrWhiteSpace(step.ConfigJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(step.ConfigJson);
            foreach (var property in doc.RootElement.EnumerateObject())
                if (property.NameEquals("loopOverStepId") || string.Equals(property.Name, "loopOverStepId", StringComparison.OrdinalIgnoreCase))
                    return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
        }
        catch (JsonException) { }
        return null;
    }

    internal static Dictionary<string, object?> BuildBulkEventRecord(PipelineBulkEventRecord record)
    {
        var valuesJson = string.Equals(record.EventType, "Deleted", StringComparison.OrdinalIgnoreCase)
            ? record.BeforeValuesJson : record.AfterValuesJson;
        var result = string.IsNullOrWhiteSpace(valuesJson)
            ? new Dictionary<string, object?>()
            : JsonSerializer.Deserialize<Dictionary<string, object?>>(valuesJson) ?? new();
        // Preserve Quickbase-style id and the identity used by saved action mappings.
        // Staging identity wins over any similarly named field in the snapshot.
        result["id"] = record.RecordPublicId.ToString();
        result["RecordPublicId"] = record.RecordPublicId.ToString();
        result["event_type"] = record.EventType;
        // Quickbase: in a loop over a bulk trigger, {{a.$prev.field}} / {{metadata.a.record.…}} are the current record's own
        // action and previous values (the batch's own "record" Metadata is null). An added record has no previous value.
        // Quickbase fills the previous record only for a replaced record ("available only if action is Replace"): a deleted
        // record's {{a.$prev.text}} is empty (live, Test app, 2026-12-10), though its values before the delete are kept.
        var before = string.IsNullOrWhiteSpace(record.BeforeValuesJson) || QuickbaseRecordAction(record.EventType) != "Replace"
            ? new Dictionary<string, object?>()
            : JsonSerializer.Deserialize<Dictionary<string, object?>>(record.BeforeValuesJson) ?? new();
        var previous = new Dictionary<string, object?>();
        foreach (var key in result.Keys.Where(k => k.StartsWith("fid_", StringComparison.OrdinalIgnoreCase)).Concat(before.Keys))
            previous[key] = before.TryGetValue(key, out var value) ? value : null;
        result["_metadata"] = new Dictionary<string, object?>
        {
            ["record"] = new Dictionary<string, object?> { ["action"] = QuickbaseRecordAction(record.EventType), ["previous"] = previous }
        };
        return result;
    }

    private readonly IPipelineRepository _pipelineRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IRecordWriteService _recordWriteService;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRelationshipRepository _relRepo;
    private readonly IEmailService _emailService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IFileStorageService _fileStorageService;
    private readonly PipelineExecutionOptions _options;
    private readonly ILogger<PipelineEngine> _logger;
    private readonly IPipelineTriggerInterceptor _triggerInterceptor;
    private readonly ITenantUnitOfWork _uow;
    private readonly IPipelineAuditFormatter _auditFormatter;
    private readonly IQueryContext _queryContext;
    private readonly Microsoft.Extensions.DependencyInjection.IServiceScopeFactory _serviceScopeFactory;
    private readonly IServiceProvider _serviceProvider;
    private readonly IAdminRepository _adminRepo;
    private readonly ITenantRepository _tenantRepo;
    private readonly IPipelineStepIdempotencyRepository _idempotencyRepo;
    private readonly IPipelineRecordSearchService _pipelineRecordSearchService;
    private readonly IAzureSearchService? _azureSearchService;

    public PipelineEngine(
        IPipelineRepository pipelineRepo,
        IRecordRepository recordRepo,
        IRecordWriteService recordWriteService,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRelationshipRepository relRepo,
        IEmailService emailService,
        IHttpClientFactory httpClientFactory,
        IFileStorageService fileStorageService,
        IOptions<PipelineExecutionOptions> options,
        ILogger<PipelineEngine> logger,
        IPipelineTriggerInterceptor triggerInterceptor,
        ITenantUnitOfWork uow,
        IPipelineAuditFormatter auditFormatter,
        IQueryContext queryContext,
        Microsoft.Extensions.DependencyInjection.IServiceScopeFactory serviceScopeFactory,
        IServiceProvider serviceProvider,
        IAdminRepository adminRepo,
        ITenantRepository tenantRepo,
        IPipelineStepIdempotencyRepository idempotencyRepo)
    {
        _pipelineRepo = pipelineRepo;
        _recordRepo = recordRepo;
        _recordWriteService = recordWriteService;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _relRepo = relRepo;
        _emailService = emailService;
        _httpClientFactory = httpClientFactory;
        _fileStorageService = fileStorageService;
        _options = options.Value;
        _logger = logger;
        _triggerInterceptor = triggerInterceptor;
        _uow = uow;
        _auditFormatter = auditFormatter;
        _queryContext = queryContext;
        _serviceScopeFactory = serviceScopeFactory;
        _serviceProvider = serviceProvider;
        _adminRepo = adminRepo;
        _tenantRepo = tenantRepo;
        _idempotencyRepo = idempotencyRepo;
        _pipelineRecordSearchService = (IPipelineRecordSearchService)serviceProvider.GetService(typeof(IPipelineRecordSearchService))!;
        _azureSearchService = (IAzureSearchService?)serviceProvider.GetService(typeof(IAzureSearchService));
    }
    public async Task ExecuteAsync(PipelineExecutionTask task, CancellationToken ct)
    {
        int attempt = 1;
        int maxAttempts = _options.SqlDeadlockMaxRetries;

        while (true)
        {
            try
            {
                await RunPipelineAttemptAsync(task, attempt, ct);
                break; // Success! Exit retry loop.
            }
            catch (Exception sqlEx) when (sqlEx.GetType().Name == "SqlException" && IsSqlDeadlock(sqlEx))
            {
                _logger.LogWarning(sqlEx, "SQL Server deadlock (1205) encountered during pipeline run. Attempt {Attempt} of {MaxAttempts}.", attempt, maxAttempts);

                if (attempt >= maxAttempts)
                {
                    _logger.LogError(sqlEx, "SQL Server deadlock retry limit reached ({MaxAttempts} attempts). Failing execution.", maxAttempts);
                    throw;
                }

                attempt++;
                // Randomized backoff delay (200ms - 500ms)
                var delay = Random.Shared.Next(200, 500);
                await Task.Delay(delay, ct);
            }
        }
    }

    private readonly string _workerId = $"worker_engine_{Guid.NewGuid()}";

    internal const string FilterDiscardedNote = "Discarded due to filter conditions";

    internal static bool IsFilterDiscarded(string? triggerPayloadJson)
    {
        if (string.IsNullOrEmpty(triggerPayloadJson) || !triggerPayloadJson.Contains("FilterDiscarded", StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(triggerPayloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("FilterDiscarded", out var flag) && flag.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    private class PipelineRunSuccessSkipException : Exception
    {
    }

    private async Task RunPipelineAttemptAsync(PipelineExecutionTask task, int attemptCount, CancellationToken ct)
    {
        var workerId = task.WorkerId ?? _workerId;
        var deliveryMaxAttempts = task.MaxAttempts > 0
            ? task.MaxAttempts
            : _options.DatabaseQueue.MaxAttempts;
        _logger.LogInformation("Starting pipeline run attempt. PipelineId: {PipelineId}, TriggerEvent: {TriggerEvent}", task.PipelineId, task.TriggerEvent);

        long runId = 0;
        PipelineRun? run = null;
        Guid? messageGuid = null;
        bool resumingPause = false;

        if (!string.IsNullOrEmpty(task.MessageId) && Guid.TryParse(task.MessageId, out var parsedMsgId))
        {
            messageGuid = parsedMsgId;
        }

        if (messageGuid.HasValue)
        {
            // Idempotency/Claim logic for new-event trigger
            using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                run = await _pipelineRepo.GetRunByMessageIdAsync(messageGuid.Value, ct);
                if (run == null)
                {
                    try
                    {
                        run = new PipelineRun
                        {
                            PipelineId = task.PipelineId,
                            Status = "Running",
                            TriggerType = task.TriggerEvent,
                            StartedOn = DateTime.UtcNow,
                            TriggeredBy = task.TriggeredBy,
                            MessageId = messageGuid.Value,
                            LockedBy = workerId,
                            LockedUntil = DateTime.UtcNow.AddSeconds(45),
                            HeartbeatOn = DateTime.UtcNow,
                            AttemptCount = 1
                        };
                        var (runPublicId, dbRunId) = await _pipelineRepo.CreateRunAsync(run, ct);
                        run.PublicId = runPublicId;
                        runId = dbRunId;
                        run.Id = runId;
                    }
                    catch (Exception ex) when (ex.Message.Contains("UX_PipelineRun_MessageId") || ex.InnerException?.Message.Contains("UX_PipelineRun_MessageId") == true)
                    {
                        // Race lost on insert. Reload and proceed to existing run evaluation
                        run = await _pipelineRepo.GetRunByMessageIdAsync(messageGuid.Value, ct);
                    }
                }

                if (run != null)
                {
                    runId = run.Id;
                    if (run.Status == "Success" || run.Status == "Skipped" || run.Status == "Stopped")
                    {
                        _logger.LogInformation("Pipeline execution {MessageId} already completed with status {Status}. Skipping.", messageGuid.Value, run.Status);
                        suppressScope.Complete();
                        return; // ACK immediately
                    }
                    else if (run.Status == "Running")
                    {
                        if (run.LockedBy != workerId)
                        {
                            if (run.LockedUntil.HasValue && run.LockedUntil.Value > DateTime.UtcNow)
                            {
                                throw new PipelineRunRunningException($"PowerFlow run {messageGuid.Value} is actively locked by worker {run.LockedBy} until {run.LockedUntil.Value:o}.");
                            }

                            // Lease expired: attempt stale reclaim
                            var reclaimed = await _pipelineRepo.ReclaimStaleRunAsync(
                                messageGuid.Value, workerId, ct, deliveryMaxAttempts);
                            if (!reclaimed)
                            {
                                _logger.LogWarning("Failed to reclaim stale run lease for {MessageId}. Skipping.", messageGuid.Value);
                                suppressScope.Complete();
                                return;
                            }
                            run = await _pipelineRepo.GetRunByMessageIdAsync(messageGuid.Value, ct);
                        }
                    }
                    else if (run.Status == "Failed")
                    {
                        if (run.AttemptCount >= deliveryMaxAttempts)
                        {
                            _logger.LogError("Retry limit exhausted ({MaxAttempts} attempts) for run {MessageId}. Skipping.",
                                deliveryMaxAttempts, messageGuid.Value);
                            suppressScope.Complete();
                            return;
                        }

                        // Claim failed run retry
                        var claimed = await _pipelineRepo.ClaimFailedRunRetryAsync(
                            messageGuid.Value, workerId, ct, deliveryMaxAttempts);
                        if (!claimed)
                        {
                            _logger.LogWarning("Failed to claim failed run retry for {MessageId}. Skipping.", messageGuid.Value);
                            suppressScope.Complete();
                            return;
                        }
                        run = await _pipelineRepo.GetRunByMessageIdAsync(messageGuid.Value, ct);
                    }
                    else if (run.Status == "Waiting")
                    {
                        resumingPause = true;
                        // Claim waiting run back to running
                        var claimed = await _pipelineRepo.ClaimWaitingRunAsync(messageGuid.Value, workerId, ct);
                        if (!claimed)
                        {
                            _logger.LogWarning("Failed to claim waiting run for {MessageId}. Skipping.", messageGuid.Value);
                            suppressScope.Complete();
                            return;
                        }
                        run = await _pipelineRepo.GetRunByMessageIdAsync(messageGuid.Value, ct);
                    }
                }
                suppressScope.Complete();
            }
        }
        else
        {
            // Scheduled or legacy execution: create running run normally
            using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                run = new PipelineRun
                {
                    PipelineId = task.PipelineId,
                    Status = "Running",
                    TriggerType = task.TriggerEvent,
                    StartedOn = DateTime.UtcNow,
                    TriggeredBy = task.TriggeredBy
                };
                var (runPublicId, dbRunId) = await _pipelineRepo.CreateRunAsync(run, ct);
                run.PublicId = runPublicId;
                runId = dbRunId;
                run.Id = runId;
                suppressScope.Complete();
            }
        }

        if (run == null) return;

        long attemptId = 0;
        using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
        {
            var attemptRow = new PipelineRunAttempt
            {
                PipelineRunId = run.Id,
                AttemptNumber = run.AttemptCount,
                Status = "Running"
            };
            attemptId = await _pipelineRepo.CreateRunAttemptAsync(attemptRow, ct);
            suppressScope.Complete();
        }

        // Tenant-run ownership is independent from the control-queue lease. Cancel execution
        // before the 45-second tenant lease can expire if ownership cannot be confirmed.
        using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = executionCts.Token;
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? heartbeatTask = null;

        if (messageGuid.HasValue)
        {
            heartbeatTask = Task.Run(async () =>
            {
                var sinceConfirmedLease = System.Diagnostics.Stopwatch.StartNew();
                while (!heartbeatCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(15000, heartbeatCts.Token);
                        using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                        {
                            var renewed = await _pipelineRepo.ExtendRunLeaseAsync(messageGuid.Value, workerId, heartbeatCts.Token);
                            if (!renewed)
                            {
                                _logger.LogWarning("Tenant pipeline run lease ownership was lost for {MessageId}.", messageGuid.Value);
                                executionCts.Cancel();
                                break;
                            }
                            suppressScope.Complete();
                        }
                        sinceConfirmedLease.Restart();
                    }
                    catch (OperationCanceledException) when (heartbeatCts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not confirm tenant pipeline run lease for {MessageId}.", messageGuid.Value);
                        if (sinceConfirmedLease.Elapsed >= TimeSpan.FromSeconds(30))
                        {
                            executionCts.Cancel();
                            break;
                        }
                    }
                }
            });
        }

        try
        {
            if (task.Depth > 10)
            {
                //throw new PipelineRecursionException($"Pipeline recursion limit exceeded. Depth is {task.Depth}. CorrelationId: {task.CorrelationId}");
                _logger.LogInformation("Pipeline recursion limit exceeded 10 (Depth is {Depth}). Continuing recursion indefinitely as configured.", task.Depth);
            }

            // Fetch steps
            var steps = await _pipelineRepo.GetStepsByPipelineIdAsync(task.PipelineId, ct);
            var activeSteps = steps.Where(s => !s.IsDeleted).ToList();

            await _auditFormatter.InitializeAsync(task.PipelineId, task.TriggeredBy, ct);

            var pipelineMeta = await _pipelineRepo.GetByIdAsync(task.PipelineId, ct);
            bool isSkipped = false;
            string? skipReason = null;

            if (pipelineMeta == null)
            {
                isSkipped = true;
                skipReason = "Missing PowerFlow metadata";
            }
            else if (pipelineMeta.IsDeleted)
            {
                isSkipped = true;
                skipReason = "PowerFlow is deleted";
            }

            // Mismatch validation before execution starts
            var rootStep = activeSteps.FirstOrDefault(s => s.ParentStepId == null);
            var firstQueryStep = rootStep;
            while (firstQueryStep != null && firstQueryStep.Subtype == "handle-errors")
            {
                firstQueryStep = activeSteps
                    .Where(s => s.ParentStepId == firstQueryStep.Id && string.Equals(s.ParentBranch, "children", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.DisplayOrder)
                    .ThenBy(s => s.Id)
                    .FirstOrDefault();
            }

            var eventName = task.TriggerEvent?.ToLowerInvariant() ?? "manual";
            if (!isSkipped && eventName == "pipeline-called" && task.TriggeredBy != pipelineMeta!.CreatedBy)
                throw new PipelineNonRetryableException("Callable execution must use the called PowerFlow owner's identity.");
            var normalizedEventName = eventName.Replace("-", "").Replace("_", "");
            if (normalizedEventName is "recordadded" or "recordupdated" or "recorddeleted" or "newevent")
            {
                normalizedEventName = "new-event";
            }
            else if (normalizedEventName == "newbulkevent")
            {
                normalizedEventName = "new-bulk-event";
            }
            else if (normalizedEventName == "pipelineschedule")
            {
                normalizedEventName = "pipeline_schedule";
            }

            if (!isSkipped && normalizedEventName != "manual")
            {
                if (normalizedEventName == "activation")
                {
                    if (!PipelineScheduleEligibility.IsRunnableRoot(firstQueryStep))
                    {
                        throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException("Activation trigger event requires a Search/Query, Make Request, Copy Records, Import with CSV, Prepare Bulk Record Upsert, Pause, Send Email, Create Record, Update Record, Delete Record, Upload a File or Call Another PowerFlow first step.");
                    }
                }
                else if (normalizedEventName == "pipeline_schedule")
                {
                    if (!PipelineScheduleEligibility.IsRunnableRoot(firstQueryStep))
                    {
                        throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException("PowerFlow schedule trigger event requires a Search/Query, Make Request, Copy Records, Import with CSV, Prepare Bulk Record Upsert, Pause, Send Email, Create Record, Update Record, Delete Record, Upload a File or Call Another PowerFlow first step.");
                    }
                    if (activeSteps.Any(s => s.Type == "trigger"))
                    {
                        throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException("PowerFlow schedule trigger event is incompatible with trigger steps on the canvas.");
                    }
                }
                else if (normalizedEventName == "schedule")
                {
                    if (rootStep == null || rootStep.Type != "trigger" || rootStep.Subtype != "schedule")
                    {
                        throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException("Schedule trigger event requires an active root-level schedule trigger step.");
                    }
                }
                else if (normalizedEventName == "new-bulk-event")
                {
                    if (rootStep == null || rootStep.Type != "trigger" || rootStep.Subtype != "new-bulk-event")
                    {
                        throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException("New bulk event trigger event requires an active root-level new-bulk-event trigger step.");
                    }
                }
                else if (normalizedEventName == "new-event")
                {
                    if (rootStep == null || rootStep.Type != "trigger" || 
                        (rootStep.Subtype != "new-event" && rootStep.Subtype != "record-added" && rootStep.Subtype != "record-updated" && rootStep.Subtype != "record-deleted"))
                    {
                        throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException("New event trigger event requires an active root-level event trigger step.");
                    }
                }
                else
                {
                    if (rootStep == null || rootStep.Type != "trigger" || !string.Equals(rootStep.Subtype, eventName, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException($"Trigger event '{task.TriggerEvent}' mismatch with root step.");
                    }
                }
            }

            var triggerStep = activeSteps.FirstOrDefault(s => s.Type == "trigger" && 
                (s.Subtype == "new-event" || s.Subtype == "new-bulk-event" || s.Subtype == "record-added" || s.Subtype == "record-updated" || s.Subtype == "record-deleted" || s.Subtype == "webhook"));

            if (!isSkipped)
            {
                if (!pipelineMeta.IsActive)
                {
                    isSkipped = true;
                    skipReason = "PowerFlow is inactive";
                }
                else
                {
                    bool isEventTrigger = normalizedEventName is "new-event" or "new-bulk-event";
                    if (isEventTrigger && triggerStep == null)
                    {
                        isSkipped = true;
                        skipReason = "Event execution missing required trigger step on canvas";
                    }
                }
            }

            if (!isSkipped && eventName == "pipeline-called" && rootStep?.Subtype == "pipeline-called")
            {
                using var callPayload = JsonDocument.Parse(task.TriggerPayloadJson ?? "{}");
                if (!CallablePipelineFilter.Matches(rootStep.ConfigJson, callPayload.RootElement, rootStep.RefId))
                {
                    isSkipped = true;
                    skipReason = "PowerFlow Called trigger conditions did not match. " +
                        CallablePipelineFilter.DescribeMismatch(rootStep.ConfigJson, callPayload.RootElement, rootStep.RefId);
                }
            }

            if (isSkipped)
            {
                _logger.LogWarning("Pipeline run {PipelineId} attempt skipped. Reason: {SkipReason}", task.PipelineId, skipReason);
                using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                {
                    run.Status = "Skipped";
                    run.ErrorMessage = $"Skipped: {skipReason}";
                    run.LockedBy = null;
                    run.LockedUntil = null;
                    run.CompletedOn = DateTime.UtcNow;
                    await _pipelineRepo.UpdateRunAsync(run, ct);

                    await _pipelineRepo.UpdateRunAttemptAsync(new PipelineRunAttempt
                    {
                        Id = attemptId,
                        PipelineRunId = run.Id,
                        AttemptNumber = run.AttemptCount,
                        Status = "Success",
                        LastError = $"Skipped: {skipReason}"
                    }, ct);
                    suppressScope.Complete();
                }
                return;
            }

            // The trigger's filter turned this event away. Quickbase still lists the run: the trigger step with
            // "Discarded due to filter conditions" and no output, then the run finishes — no other step runs.
            if (triggerStep != null && IsFilterDiscarded(task.TriggerPayloadJson))
            {
                using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                {
                    var now = DateTime.UtcNow;
                    var discardedStepRun = new PipelineStepRun
                    {
                        PipelineRunId = run.Id,
                        StepId = triggerStep.Id,
                        Status = "Running",
                        StartedOn = run.StartedOn,
                        InputContext = task.TriggerPayloadJson,
                        PipelineRunAttemptId = attemptId,
                        ExecutionPath = string.Empty,
                        SequenceNumber = 1,
                        TransactionOutcome = "NotApplicable",
                        StepPublicIdSnapshot = triggerStep.PublicId,
                        StepRefIdSnapshot = triggerStep.RefId,
                        StepLabelSnapshot = !string.IsNullOrWhiteSpace(triggerStep.Label) ? triggerStep.Label : triggerStep.RefId,
                        StepTypeSnapshot = triggerStep.Type,
                        StepSubtypeSnapshot = triggerStep.Subtype
                    };
                    discardedStepRun.Id = await _pipelineRepo.CreateStepRunAsync(discardedStepRun, ct);
                    discardedStepRun.Status = "Success";
                    discardedStepRun.CompletedOn = now;
                    // Same input view (and Record ID in Activity) as a run that passed the filter; no output, as in Quickbase.
                    try
                    {
                        discardedStepRun.InputContext = _auditFormatter.FormatStepRun(triggerStep, task.TriggerPayloadJson, null, "Success",
                            messageGuid?.ToString() ?? string.Empty, run.StartedOn, now).InputContextJson;
                    }
                    catch (Exception formatEx)
                    {
                        _logger.LogWarning(formatEx, "Could not format the discarded trigger input for run {RunId}; keeping the raw event.", run.Id);
                    }
                    discardedStepRun.OutputContext = null;
                    discardedStepRun.LogMessage = FilterDiscardedNote;
                    await _pipelineRepo.UpdateStepRunAsync(discardedStepRun, ct);

                    run.Status = "Success";
                    run.ErrorMessage = null;
                    run.LockedBy = null;
                    run.LockedUntil = null;
                    run.CompletedOn = now;
                    await _pipelineRepo.UpdateRunAsync(run, ct);
                    await _pipelineRepo.UpdateRunAttemptAsync(new PipelineRunAttempt
                    {
                        Id = attemptId,
                        PipelineRunId = run.Id,
                        AttemptNumber = run.AttemptCount,
                        Status = "Success"
                    }, ct);
                    suppressScope.Complete();
                }
                return;
            }

            _logger.LogInformation("Pipeline {PipelineId} (Attempt {Attempt}) executing active steps. TriggerEvent: {TriggerEvent}", task.PipelineId, run.AttemptCount, task.TriggerEvent);

            var snapshots = new List<RawStepAuditSnapshot>();
            bool txSuccess = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                var contextDict = new Dictionary<string, object>();
                contextDict["_CorrelationId"] = task.CorrelationId ?? "";
                contextDict["_Depth"] = task.Depth;
                contextDict["_CreatedBy"] = pipelineMeta.CreatedBy;
                contextDict["_MessageId"] = messageGuid ?? Guid.Empty;
                contextDict["_RunPublicId"] = run.PublicId;
                contextDict["_RunStartedOn"] = run.StartedOn;
                contextDict["_ResumeAfterPause"] = resumingPause;
                contextDict["_RunAttemptId"] = attemptId;
                contextDict["_StepSequence"] = 0;
                var stepsDict = new Dictionary<string, object>();
                contextDict["steps"] = stepsDict;

                if (!string.IsNullOrEmpty(task.TriggerPayloadJson))
                {
                    try
                    {
                        var triggerData = JsonSerializer.Deserialize<Dictionary<string, object>>(task.TriggerPayloadJson);
                        if (triggerData != null)
                        {
                            // The event captured Lookup / Summary / Formula values at write time; read them again now
                            // that the write (and whatever was saved with it) is committed.
                            await PipelineTriggerRefresh.RefreshAsync(triggerData, _tableRepo, _fieldRepo, _recordRepo,
                                _serviceProvider.GetService(typeof(PowerBase.Application.Relationships.IRelationalProjector)) as PowerBase.Application.Relationships.IRelationalProjector,
                                _serviceProvider.GetService(typeof(IFormulaProjector)) as IFormulaProjector, _logger, ct);

                            contextDict["trigger"] = triggerData;
                            foreach (var kvp in triggerData)
                            {
                                contextDict[kvp.Key] = kvp.Value;
                            }

                            if (triggerData.TryGetValue("TriggerStepRefId", out var refIdObj) && refIdObj != null)
                            {
                                var refId = refIdObj.ToString();
                                if (!string.IsNullOrEmpty(refId))
                                {
                                    // Incoming requests expose their complete payload through the
                                    // trigger reference (normally "a"), just like other triggers.
                                    // Record triggers replace this with their selected field values below.
                                    stepsDict[refId] = triggerData;
                                    if (triggerData.TryGetValue("SelectedFieldValues", out var selectedValuesObj) && selectedValuesObj is JsonElement selectedElement)
                                    {
                                        var selectedDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(selectedElement.GetRawText());
                                        if (selectedDict != null)
                                        {
                                            if (triggerData.TryGetValue("RecordPublicId", out var recIdObj) && recIdObj != null)
                                            {
                                                selectedDict["RecordPublicId"] = recIdObj.ToString();
                                                selectedDict["id"] = recIdObj.ToString();
                                                selectedDict["publicId"] = recIdObj.ToString();
                                            }
                                            // Quickbase's record trigger Metadata ({{steps.a._metadata.context.app_name}} …).
                                            if (await BuildRecordTriggerMetadataAsync(triggerData, ct) is { } triggerMetadata)
                                                selectedDict["_metadata"] = triggerMetadata;
                                            stepsDict[refId] = selectedDict;
                                        }
                                    }
                                }
                            }

                            if (task.TriggerEvent == "new-bulk-event" && messageGuid.HasValue)
                            {
                                var bulkEventPreview = await _pipelineRepo.GetBulkEventRecordsPreviewAsync(messageGuid.Value, 100, ct);
                                var count = 0;
                                if (triggerData.TryGetValue("Count", out var countObj) && countObj != null && int.TryParse(countObj.ToString(), out var parsedCount))
                                {
                                    count = parsedCount;
                                }

                                var recordsList = new List<Dictionary<string, object?>>();
                                foreach (var r in bulkEventPreview)
                                {
                                    var recordObj = BuildBulkEventRecord(r);

                                    recordsList.Add(recordObj);
                                }

                                var bulkTriggerObj = new Dictionary<string, object>();
                                bulkTriggerObj["records"] = recordsList;
                                bulkTriggerObj["count"] = count;
                                bulkTriggerObj["MessageId"] = messageGuid.Value.ToString();
                                bulkTriggerObj["Status"] = "Fired";
                                bulkTriggerObj["TriggerType"] = "On New Bulk Event";
                                // Quickbase's bulk trigger Metadata (live run, Test app, 2026-12-10): the same Context as a record
                                // trigger, Record = null (a batch has no single action) and Batch → size = records in the batch.
                                if (await BuildRecordTriggerMetadataAsync(triggerData, ct) is { } bulkMetadata)
                                    bulkTriggerObj["_metadata"] = BulkTriggerMetadata(bulkMetadata, count);
                                if (triggerData.TryGetValue("TriggerStepRefId", out var refIdObj2) && refIdObj2 != null)
                                {
                                    bulkTriggerObj["TriggerStepRefId"] = refIdObj2.ToString()!;
                                }

                                contextDict["trigger"] = bulkTriggerObj;
                                stepsDict["trigger"] = bulkTriggerObj;
                                if (triggerData.TryGetValue("TriggerStepRefId", out var refIdObj3) && refIdObj3 != null)
                                {
                                    var refId = refIdObj3.ToString();
                                    if (!string.IsNullOrEmpty(refId))
                                    {
                                        stepsDict[refId] = bulkTriggerObj;
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to parse trigger payload JSON for context propagation.");
                    }
                }

                if (!string.IsNullOrEmpty(task.VariablesJson))
                {
                    try
                    {
                        var variablesData = JsonSerializer.Deserialize<Dictionary<string, object>>(task.VariablesJson);
                        if (variablesData != null)
                        {
                            contextDict["variables"] = variablesData;
                            foreach (var kvp in variablesData)
                            {
                                contextDict[kvp.Key] = kvp.Value;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to parse variables JSON for context propagation.");
                    }
                }

                // Execute the root steps hierarchically
                await ExecuteSiblingStepsAsync(runId, activeSteps, null, null, contextDict, stepsDict, snapshots, "root", ct);
                txSuccess = true;
            }
            catch (PowerBase.Domain.Exceptions.PipelineWaitException)
            {
                // Pausing preserves all steps completed so far; they were not rolled back.
                txSuccess = true;
                throw;
            }
            finally
            {
                var executionTimeMs = sw.ElapsedMilliseconds;
                _logger.LogInformation("Pipeline business execution finished in {ExecutionTimeMs} ms. Success={Success}", executionTimeMs, txSuccess);

                sw.Restart();
                foreach (var snap in snapshots)
                    await SaveFormattedAuditAsync(snap, task.CorrelationId ?? "", runId, ct);

                var formattingTimeMs = sw.ElapsedMilliseconds;
                _logger.LogInformation("Friendly audit formatting completed in {FormattingTimeMs} ms.", formattingTimeMs);
            }

            // Mark pipeline run success (Suppress to write immediately)
            using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                bool holdLease = true;
                if (messageGuid.HasValue)
                {
                    var freshRun = await _pipelineRepo.GetRunByMessageIdAsync(messageGuid.Value, ct);
                    if (freshRun == null || freshRun.LockedBy != workerId)
                    {
                        holdLease = false;
                        _logger.LogWarning("Worker lost lease for {MessageId}. Skipping status completion write.", messageGuid.Value);
                    }
                }

                if (holdLease)
                {
                    run.Status = "Success";
                    run.LockedBy = null;
                    run.LockedUntil = null;
                    run.CompletedOn = DateTime.UtcNow;
                    await _pipelineRepo.UpdateRunAsync(run, ct);

                    await _pipelineRepo.UpdateRunAttemptAsync(new PipelineRunAttempt
                    {
                        Id = attemptId,
                        PipelineRunId = run.Id,
                        AttemptNumber = run.AttemptCount,
                        Status = "Success"
                    }, ct);
                }
                suppressScope.Complete();
            }
            _logger.LogInformation("Pipeline {PipelineId} execution completed successfully.", task.PipelineId);
        }
        catch (PowerBase.Domain.Exceptions.PipelineWaitException waitEx)
        {
            using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                bool holdLease = true;
                if (messageGuid.HasValue)
                {
                    var freshRun = await _pipelineRepo.GetRunByMessageIdAsync(messageGuid.Value, ct);
                    if (freshRun == null || freshRun.LockedBy != workerId) holdLease = false;
                }

                if (holdLease)
                {
                    run.Status = "Waiting";
                    run.ErrorMessage = $"Paused until {waitEx.ResumeDate:O}";
                    run.LockedBy = null;
                    run.LockedUntil = null;
                    // Intentionally leave CompletedOn unchanged/null because it's not complete.
                    await _pipelineRepo.UpdateRunAsync(run, ct);

                    await _pipelineRepo.UpdateRunAttemptAsync(new PipelineRunAttempt
                    {
                        Id = attemptId,
                        PipelineRunId = run.Id,
                        AttemptNumber = run.AttemptCount,
                        Status = "Waiting",
                        LastError = $"Paused until {waitEx.ResumeDate:O}"
                    }, ct);
                }
                suppressScope.Complete();
            }
            throw; // Bubble up to queue worker
        }
        catch (PipelineStopExecutionException stopEx)
        {
            // Gracefully handled (Stop commits and returns)
            using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                bool holdLease = true;
                if (messageGuid.HasValue)
                {
                    var freshRun = await _pipelineRepo.GetRunByMessageIdAsync(messageGuid.Value, ct);
                    if (freshRun == null || freshRun.LockedBy != workerId) holdLease = false;
                }

                if (holdLease)
                {
                    run.Status = "Stopped";
                    run.ErrorMessage = stopEx.Message;
                    run.LockedBy = null;
                    run.LockedUntil = null;
                    run.CompletedOn = DateTime.UtcNow;
                    await _pipelineRepo.UpdateRunAsync(run, ct);

                    await _pipelineRepo.UpdateRunAttemptAsync(new PipelineRunAttempt
                    {
                        Id = attemptId,
                        PipelineRunId = run.Id,
                        AttemptNumber = run.AttemptCount,
                        Status = "Success",
                        LastError = stopEx.Message
                    }, ct);
                }
                suppressScope.Complete();
            }
        }
        catch (PipelineRecursionException recEx)
        {
            _logger.LogError(recEx, "Pipeline {PipelineId} recursion limit exceeded.", task.PipelineId);
            using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                bool holdLease = true;
                if (messageGuid.HasValue)
                {
                    var freshRun = await _pipelineRepo.GetRunByMessageIdAsync(messageGuid.Value, ct);
                    if (freshRun == null || freshRun.LockedBy != workerId) holdLease = false;
                }

                if (holdLease)
                {
                    run.Status = "Failed";
                    run.ErrorMessage = recEx.Message;
                    run.LockedBy = null;
                    run.LockedUntil = null;
                    run.CompletedOn = DateTime.UtcNow;
                    await _pipelineRepo.UpdateRunAsync(run, ct);

                    await _pipelineRepo.UpdateRunAttemptAsync(new PipelineRunAttempt
                    {
                        Id = attemptId,
                        PipelineRunId = run.Id,
                        AttemptNumber = run.AttemptCount,
                        Status = "Failed",
                        LastError = recEx.Message
                    }, ct);
                }
                suppressScope.Complete();
            }

            try
            {
                await _emailService.SendRecursionAlertEmailAsync(task.PipelineId, task.CorrelationId ?? "", task.Depth, recEx.Message, ct);
            }
            catch (Exception emailEx)
            {
                _logger.LogError(emailEx, "Failed to send recursion email alert.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Pipeline {PipelineId} run aborted/failed.", task.PipelineId);
            using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                bool holdLease = true;
                if (messageGuid.HasValue)
                {
                    var freshRun = await _pipelineRepo.GetRunByMessageIdAsync(messageGuid.Value, ct);
                    if (freshRun == null || freshRun.LockedBy != workerId) holdLease = false;
                }

                if (holdLease)
                {
                    run.Status = "Failed";
                    run.ErrorMessage = ex.Message;
                    run.LockedBy = null;
                    run.LockedUntil = null;
                    run.CompletedOn = DateTime.UtcNow;
                    await _pipelineRepo.UpdateRunAsync(run, ct);

                    await _pipelineRepo.UpdateRunAttemptAsync(new PipelineRunAttempt
                    {
                        Id = attemptId,
                        PipelineRunId = run.Id,
                        AttemptNumber = run.AttemptCount,
                        Status = "Failed",
                        LastError = ex.Message
                    }, ct);
                }
                suppressScope.Complete();
            }
            throw;
        }
        finally
        {
            if (heartbeatTask != null)
            {
                heartbeatCts.Cancel();
                try
                {
                    await heartbeatTask;
                }
                catch
                {
                    // Ignore background task exceptions
                }
            }
        }
    }

    private async Task ExecuteSiblingStepsAsync(
        long runId,
        List<PipelineStep> allSteps,
        long? parentStepId,
        string? parentBranch,
        Dictionary<string, object> contextDict,
        Dictionary<string, object> stepsDict,
        List<RawStepAuditSnapshot> snapshots,
        string executionPath,
        CancellationToken ct)
    {
        var siblings = allSteps
            .Where(s => s.ParentStepId == parentStepId && (parentStepId == null || string.Equals(s.ParentBranch, parentBranch, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(s => s.DisplayOrder)
            .ToList();

        foreach (var step in siblings)
        {
            var stepIterationStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var pipeline = await _pipelineRepo.GetByIdAsync(step.PipelineId, ct);
            if (pipeline != null && pipeline.IsDeleted)
            {
                throw new PipelineStopExecutionException("Execution halted: PowerFlow was deleted.");
            }
            else if (pipeline != null && !pipeline.IsActive)
            {
                throw new PipelineStopExecutionException("Execution halted: PowerFlow was deactivated.");
            }

            var currentPath = $"{executionPath}/{step.RefId}";
            var replayable = step.Type is "action" or "query" or "trigger"
                && step.Subtype is not ("pause" or "prepare-bulk-upsert" or "commit-upsert");
            var messageId = contextDict.TryGetValue("_MessageId", out var messageObj) && messageObj is Guid guid
                ? guid : Guid.Empty;
            var pathHash = ComputeSha256Hash(currentPath);
            if (replayable && messageId != Guid.Empty)
            {
                var previousOutput = await _idempotencyRepo.GetByExecutionKeyAsync(messageId, step.PublicId, pathHash, null, ct);
                if (!string.IsNullOrWhiteSpace(previousOutput))
                {
                    _logger.LogInformation("Replaying completed step {StepPublicId} at path {Path} from its durable receipt.",
                        step.PublicId, currentPath);
                    if (step.Type != "trigger" && !string.IsNullOrEmpty(step.RefId))
                    {
                        try
                        {
                            stepsDict[step.RefId] = JsonSerializer.Deserialize<object>(previousOutput) ?? previousOutput;
                        }
                        catch (JsonException)
                        {
                            // Older/custom steps may have persisted a plain-text result. Preserve the
                            // same fallback used for freshly executed steps so a valid receipt cannot
                            // make an otherwise compatible retry fail during deserialization.
                            stepsDict[step.RefId] = previousOutput;
                        }
                    }
                    continue;
                }
            }

            var stepRun = new PipelineStepRun
            {
                PipelineRunId = runId,
                StepId = step.Id,
                Status = "Running",
                StartedOn = DateTime.UtcNow,
                InputContext = SerializeAndSanitizeAudit(contextDict),
                PipelineRunAttemptId = contextDict.TryGetValue("_RunAttemptId", out var attemptObj) && attemptObj is long runAttemptId ? runAttemptId : null,
                ExecutionPath = currentPath,
                SequenceNumber = NextStepSequence(contextDict),
                TransactionOutcome = "Pending",
                StepPublicIdSnapshot = step.PublicId,
                StepRefIdSnapshot = step.RefId,
                StepLabelSnapshot = !string.IsNullOrWhiteSpace(step.Label) ? step.Label : step.RefId,
                StepTypeSnapshot = step.Type,
                StepSubtypeSnapshot = step.Subtype
            };

            long stepRunId = 0;
            using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                stepRunId = await _pipelineRepo.CreateStepRunAsync(stepRun, ct);
                stepRun.Id = stepRunId;
                suppressScope.Complete();
            }

            var corrId = contextDict.TryGetValue("_CorrelationId", out var cIdObj) ? cIdObj?.ToString() ?? string.Empty : string.Empty;

            try
            {
                var contextJson = JsonSerializer.Serialize(contextDict);
                var stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
                System.Threading.Interlocked.Add(ref LoopBatchProfile.PreStepTicks, stepStart - stepIterationStart);
                var output = await ExecuteStepAsync(step, contextJson, contextDict, allSteps, stepsDict, runId, stepRun, snapshots, currentPath, ct);
                System.Threading.Interlocked.Add(ref LoopBatchProfile.StepTicks, System.Diagnostics.Stopwatch.GetTimestamp() - stepStart);

                // The action itself may already have committed its own transaction. Audit/idempotency
                // bookkeeping after that boundary must never turn a successful write into a false
                // failed step (or invite a duplicate retry). Persist best-effort replay metadata and
                // retain the real business outcome if the metadata store is temporarily unavailable.
                try
                {
                    if (replayable && messageId != Guid.Empty && output != null &&
                        string.IsNullOrWhiteSpace(await _idempotencyRepo.GetByExecutionKeyAsync(
                            messageId, step.PublicId, pathHash, null, ct)))
                    {
                        await _idempotencyRepo.InsertAsync(new PipelineStepIdempotencyLog
                        {
                            MessageId = messageId,
                            StepPublicId = step.PublicId,
                            ExecutionPathHash = pathHash,
                            ExecutionPath = currentPath,
                            OutputJson = output
                        }, null, ct);
                    }
                }
                catch (Exception bookkeepingEx)
                {
                    _logger.LogWarning(bookkeepingEx,
                        "Step {StepId} completed but replay bookkeeping failed. Preserving successful execution outcome.", step.Id);
                }

                if (step.Type == "trigger")
                {
                    stepRun.Status = "Success";
                }
                else if (output != null && (output.Contains("\"Status\":\"Skipped\"") || output.Contains("\"status\":\"Skipped\"")))
                {
                    stepRun.Status = "Skipped";
                }
                else
                {
                    stepRun.Status = "Success";
                }

                stepRun.CompletedOn = DateTime.UtcNow;
                stepRun.TransactionOutcome = IsDurableMutationStep(step) ? "Committed" : "NotApplicable";

                snapshots.Add(new RawStepAuditSnapshot
                {
                    Step = step,
                    StepRun = stepRun,
                    RawInputJson = stepRun.InputContext,
                    RawOutputJson = output,
                    Status = stepRun.Status,
                    StartedOn = stepRun.StartedOn,
                    CompletedOn = stepRun.CompletedOn.Value
                });

                using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                {
                    await _pipelineRepo.UpdateStepRunAsync(new PipelineStepRun
                    {
                        Id = stepRun.Id,
                        PipelineRunId = stepRun.PipelineRunId,
                        StepId = stepRun.StepId,
                        Status = stepRun.Status,
                        StartedOn = stepRun.StartedOn,
                        CompletedOn = stepRun.CompletedOn,
                        InputContext = stepRun.InputContext,
                        OutputContext = SerializeAndSanitizeAuditString(output),
                        LogMessage = $"Step executed. Status: {stepRun.Status}.",
                        ExecutionPath = stepRun.ExecutionPath,
                        SequenceNumber = stepRun.SequenceNumber,
                        TransactionOutcome = stepRun.TransactionOutcome
                    }, ct);
                    suppressScope.Complete();
                }

                if (!string.IsNullOrEmpty(step.RefId) && !string.IsNullOrEmpty(output) && step.Type != "trigger")
                {
                    try
                    {
                        var outputObj = JsonSerializer.Deserialize<object>(output);
                        if (outputObj != null)
                        {
                            stepsDict[step.RefId] = outputObj;
                        }
                    }
                    catch
                    {
                        stepsDict[step.RefId] = output;
                    }
                }
            }
            catch (PowerBase.Domain.Exceptions.PipelineWaitException waitEx)
            {
                stepRun.Status = "Waiting";
                stepRun.CompletedOn = DateTime.UtcNow;
                stepRun.TransactionOutcome = "NotApplicable";

                var output = JsonSerializer.Serialize(new { Status = "Waiting", ResumeDate = waitEx.ResumeDate });
                snapshots.Add(new RawStepAuditSnapshot
                {
                    Step = step,
                    StepRun = stepRun,
                    RawInputJson = stepRun.InputContext,
                    RawOutputJson = output,
                    Status = stepRun.Status,
                    StartedOn = stepRun.StartedOn,
                    CompletedOn = stepRun.CompletedOn.Value
                });

                using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                {
                    await _pipelineRepo.UpdateStepRunAsync(new PipelineStepRun
                    {
                        Id = stepRun.Id,
                        PipelineRunId = stepRun.PipelineRunId,
                        StepId = stepRun.StepId,
                        Status = stepRun.Status,
                        StartedOn = stepRun.StartedOn,
                        CompletedOn = stepRun.CompletedOn,
                        InputContext = stepRun.InputContext,
                        OutputContext = SerializeAndSanitizeAuditString(output),
                        LogMessage = $"Step paused until {waitEx.ResumeDate:O}",
                        ExecutionPath = stepRun.ExecutionPath,
                        SequenceNumber = stepRun.SequenceNumber,
                        TransactionOutcome = stepRun.TransactionOutcome
                    }, ct);
                    suppressScope.Complete();
                }
                throw;
            }
            catch (PipelineStopExecutionException stopEx)
            {
                stepRun.Status = "Stopped";
                stepRun.CompletedOn = DateTime.UtcNow;
                stepRun.TransactionOutcome = "NotApplicable";

                var sanitizedStopReason = SanitizeErrorMessage(stopEx.Message);
                var stopOutput = JsonSerializer.Serialize(new { Status = "Stopped", Reason = sanitizedStopReason });

                snapshots.Add(new RawStepAuditSnapshot
                {
                    Step = step,
                    StepRun = stepRun,
                    RawInputJson = stepRun.InputContext,
                    RawOutputJson = stopOutput,
                    Status = "Stopped",
                    StartedOn = stepRun.StartedOn,
                    CompletedOn = stepRun.CompletedOn.Value
                });

                using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                {
                    await _pipelineRepo.UpdateStepRunAsync(new PipelineStepRun
                    {
                        Id = stepRun.Id,
                        PipelineRunId = stepRun.PipelineRunId,
                        StepId = stepRun.StepId,
                        Status = "Stopped",
                        StartedOn = stepRun.StartedOn,
                        CompletedOn = stepRun.CompletedOn,
                        InputContext = stepRun.InputContext,
                        OutputContext = SerializeAndSanitizeAuditString(stopOutput),
                        LogMessage = $"Step stopped: {sanitizedStopReason}",
                        ExecutionPath = stepRun.ExecutionPath,
                        SequenceNumber = stepRun.SequenceNumber,
                        TransactionOutcome = stepRun.TransactionOutcome
                    }, ct);
                    suppressScope.Complete();
                }
                throw;
            }
            catch (Exception stepEx) when (stepEx.Data[BranchOutputKey(step.Id)] is string branchOutput)
            {
                // A condition whose branch failed: the condition succeeded; the failing step inside it carries the error.
                stepEx.Data.Remove(BranchOutputKey(step.Id));
                stepRun.Status = "Success";
                stepRun.CompletedOn = DateTime.UtcNow;
                stepRun.TransactionOutcome = "NotApplicable";
                snapshots.Add(new RawStepAuditSnapshot
                {
                    Step = step,
                    StepRun = stepRun,
                    RawInputJson = stepRun.InputContext,
                    RawOutputJson = branchOutput,
                    Status = "Success",
                    StartedOn = stepRun.StartedOn,
                    CompletedOn = stepRun.CompletedOn.Value
                });
                using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                {
                    await _pipelineRepo.UpdateStepRunAsync(new PipelineStepRun
                    {
                        Id = stepRun.Id,
                        PipelineRunId = stepRun.PipelineRunId,
                        StepId = stepRun.StepId,
                        Status = "Success",
                        StartedOn = stepRun.StartedOn,
                        CompletedOn = stepRun.CompletedOn,
                        InputContext = stepRun.InputContext,
                        OutputContext = SerializeAndSanitizeAuditString(branchOutput),
                        LogMessage = "Step executed. Status: Success.",
                        ExecutionPath = stepRun.ExecutionPath,
                        SequenceNumber = stepRun.SequenceNumber,
                        TransactionOutcome = stepRun.TransactionOutcome
                    }, ct);
                    suppressScope.Complete();
                }
                throw;
            }
            catch (Exception stepEx)
            {
                _logger.LogError("Pipeline step {StepId} ({Subtype}) failed: {Reason}",
                    step.Id, step.Subtype, SanitizeErrorMessage(stepEx.Message));
                stepRun.Status = "Failed";
                stepRun.CompletedOn = DateTime.UtcNow;
                stepRun.TransactionOutcome = "NotCommitted";
                stepRun.ErrorType = stepEx.GetType().Name;

                var sanitizedError = SanitizeErrorMessage(stepEx.Message);
                var errorInfo = new Dictionary<string, object?>();
                errorInfo["ErrorMessage"] = sanitizedError;
                errorInfo["ExceptionType"] = stepEx.GetType().Name;
                errorInfo["StepId"] = step.Id;
                errorInfo["RefId"] = step.RefId;
                if (stepEx.InnerException != null)
                {
                    errorInfo["InnerError"] = SanitizeErrorMessage(stepEx.InnerException.Message);
                }
                // Structured failure details (e.g. Copy Records' rejected records) ride along so the history can show them.
                if (stepEx is PowerBase.Domain.Exceptions.PipelineNonRetryableException { FailureDetails: { } failureDetails })
                    foreach (var detail in failureDetails) errorInfo[detail.Key] = detail.Value;
                var errorOutput = JsonSerializer.Serialize(errorInfo);

                snapshots.Add(new RawStepAuditSnapshot
                {
                    Step = step,
                    StepRun = stepRun,
                    RawInputJson = stepRun.InputContext,
                    RawOutputJson = errorOutput,
                    Status = "Failed",
                    StartedOn = stepRun.StartedOn,
                    CompletedOn = stepRun.CompletedOn.Value
                });

                using (var suppressScope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                {
                    await _pipelineRepo.UpdateStepRunAsync(new PipelineStepRun
                    {
                        Id = stepRun.Id,
                        PipelineRunId = stepRun.PipelineRunId,
                        StepId = stepRun.StepId,
                        Status = "Failed",
                        StartedOn = stepRun.StartedOn,
                        CompletedOn = stepRun.CompletedOn,
                        InputContext = stepRun.InputContext,
                        OutputContext = SerializeAndSanitizeAuditString(errorOutput),
                        LogMessage = $"Step failed: {sanitizedError}",
                        ExecutionPath = stepRun.ExecutionPath,
                        SequenceNumber = stepRun.SequenceNumber,
                        TransactionOutcome = stepRun.TransactionOutcome,
                        ErrorType = stepRun.ErrorType
                    }, ct);
                    suppressScope.Complete();
                }
                throw;
            }
        }
    }

    private static string BranchOutputKey(long stepId) => "PowerFlowConditionBranchOutput:" + stepId;

    private static int NextStepSequence(Dictionary<string, object> contextDict)
    {
        var next = contextDict.TryGetValue("_StepSequence", out var value) && value is int current
            ? current + 1
            : 1;
        contextDict["_StepSequence"] = next;
        return next;
    }

    private static bool IsDurableMutationStep(PipelineStep step) =>
        step.Type == "action" && step.Subtype is "create-record" or "update-record" or "delete-record"
            or "commit-upsert" or "copy-records" or "upload-file" or "send-email" or "make-request";

    private async Task<string> ExecuteStepAsync(
        PipelineStep step,
        string payloadJson,
        Dictionary<string, object> contextDict,
        List<PipelineStep> allSteps,
        Dictionary<string, object> stepsDict,
        long runId,
        PipelineStepRun stepRun,
        List<RawStepAuditSnapshot> snapshots,
        string executionPath,
        CancellationToken ct)
    {
        string? connectionPublicId = null;
        if (!string.IsNullOrEmpty(step.ConfigJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(step.ConfigJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("connectionPublicId", out var prop1) && prop1.ValueKind == JsonValueKind.String)
                    connectionPublicId = prop1.GetString();
                else if (root.TryGetProperty("ConnectionPublicId", out var prop2) && prop2.ValueKind == JsonValueKind.String)
                    connectionPublicId = prop2.GetString();
            }
            catch
            {
                // ignore config parse errors
            }
        }

        var isPowerBaseRequest = step.Subtype == "make-request" && MakeRequestDefinition.Read(step.ConfigJson ?? "{}").IsPowerBase;
        if (isPowerBaseRequest)
        {
            var requestConfig = MakeRequestDefinition.Read(step.ConfigJson ?? "{}");
            connectionPublicId ??= requestConfig.Connection;
            if (!Guid.TryParse(connectionPublicId, out var accountId) || PipelineStepValidator.SystemConnectionIds.Contains(accountId))
                throw new PipelineNonRetryableException("A valid PowerBase account is required.");
        }
        long createdBy = contextDict.TryGetValue("_CreatedBy", out var cbObj) && cbObj is long cbVal ? cbVal : 0L;
        Guid messageGuid = contextDict.TryGetValue("_MessageId", out var msgObj) && msgObj is Guid msgGuid ? msgGuid : Guid.Empty;

        var ownerTenantId = _queryContext.TenantId;
        var targetTenantId = ownerTenantId;
        bool isCrossTenant = false;
        Connections.Common.ConnectionScope? accountScope = null;

        if (Guid.TryParse(connectionPublicId, out var connectionGuid) && !PipelineStepValidator.SystemConnectionIds.Contains(connectionGuid))
        {
            var resolvedTenantId = await _adminRepo.GetTenantIdByPublicIdAsync(connectionGuid, ct);
            if (resolvedTenantId.HasValue)
            {
                targetTenantId = resolvedTenantId.Value;
                isCrossTenant = targetTenantId != ownerTenantId;
            }
            else
            {
                // Not one of the platform's tenants — it may be a saved PowerFlows account
                // ("Connect new account"). Such a step must run in the account's own realm as the
                // account's token owner; running it here would silently write the owner's realm.
                // Resolution happens in THIS scope on purpose: meta.PipelineAccount lives in the
                // owner tenant's database, and _queryContext still points at it.
                var connectionScopeResolver = _serviceProvider.GetService<Connections.Common.ConnectionScopeResolver>();
                if (connectionScopeResolver != null)
                {
                    // The execution authority (_CreatedBy) owns the account row, not the caller.
                    // A stale credential throws UnauthorizedActionException — the step fails, it
                    // never degrades to the owner tenant.
                    accountScope = await connectionScopeResolver.TryResolveForUserAsync(connectionGuid, createdBy, ct);
                    if (accountScope != null)
                    {
                        targetTenantId = accountScope.TargetTenantId;
                    }
                }
            }
        }

        if (isPowerBaseRequest && accountScope == null)
        {
            if (!Guid.TryParse(connectionPublicId, out var requestAccount) ||
                await _tenantRepo.GetTenantForUserAsync(requestAccount, createdBy, ct) == null)
                throw new UnauthorizedAccessException("The selected PowerBase account is unavailable to the PowerFlow owner.");
        }
        if (accountScope != null)
        {
            // TargetTenantScopeHelper pins the realm, adopts the token owner's identity and
            // permissions, and carries the token's app restrictions into the scope.
            await using var accountScopeHandle = await Connections.Common.TargetTenantScopeHelper.OpenAsync(_serviceScopeFactory, accountScope, ct);

            var scopedQueryContext = accountScopeHandle.GetRequiredService<IQueryContext>();
            scopedQueryContext.IsPipelineExecution = _queryContext.IsPipelineExecution;
            scopedQueryContext.PipelineDepth = _queryContext.PipelineDepth;
            scopedQueryContext.PipelineChainJson = _queryContext.PipelineChainJson;

            if (step.Subtype == "copy-records")
                return await ExecuteCopyRecordsAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, accountScopeHandle.Services, ct);
            if (step.Subtype == "import-with-csv")
                return await ExecuteImportWithCsvAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, accountScopeHandle.Services, ct);
            if (step.Subtype == CsvImportSubtype)
                return await ExecuteCsvImportAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, accountScopeHandle.Services, ct);

            if (step.Subtype == "make-request")
                return await ExecuteMakeRequestAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, accountScopeHandle.Services, ct);
            var accountRecordRepo = accountScopeHandle.GetRequiredService<IRecordRepository>();
            var accountTableRepo = accountScopeHandle.GetRequiredService<IAppTableRepository>();
            var accountFieldRepo = accountScopeHandle.GetRequiredService<IAppFieldRepository>();
            var accountWriteService = accountScopeHandle.GetRequiredService<IRecordWriteService>();
            var accountTriggerInterceptor = accountScopeHandle.GetRequiredService<IPipelineTriggerInterceptor>();
            var accountUow = accountScopeHandle.GetRequiredService<ITenantUnitOfWork>();
            var accountIdempotencyRepo = accountScopeHandle.GetRequiredService<IPipelineStepIdempotencyRepository>();
            var accountFileStorage = accountScopeHandle.GetRequiredService<IFileStorageService>();
            var accountRecordSearchService = accountScopeHandle.Services.GetService<IPipelineRecordSearchService>() ?? _pipelineRecordSearchService;

            await EnforceStepAccessAsync(step, accountScopeHandle.Services, ct);
            // Records written through a saved account belong to the token's user, not the flow owner.
            return await RunInStepScopeAsync(accountScopeHandle.Services, accountScope.TargetUserId, () =>
                ExecuteStepWithServicesAsync(step, payloadJson, contextDict, allSteps, stepsDict, runId, stepRun, snapshots, executionPath,
                    accountRecordRepo, accountTableRepo, accountFieldRepo, accountWriteService, accountTriggerInterceptor, accountUow, accountIdempotencyRepo, accountFileStorage, accountRecordSearchService, ct));
        }

        if (isCrossTenant)
        {
            using (var scope = _serviceScopeFactory.CreateScope())
            {
                var scopedQueryContext = scope.ServiceProvider.GetRequiredService<IQueryContext>();
                scopedQueryContext.SetTenantId(targetTenantId);
                scopedQueryContext.IsPipelineExecution = _queryContext.IsPipelineExecution;
                scopedQueryContext.PipelineDepth = _queryContext.PipelineDepth;
                scopedQueryContext.PipelineChainJson = _queryContext.PipelineChainJson;
                scopedQueryContext.SetUserIdentity(
                    _queryContext.UserId,
                    _queryContext.IsSuperAdmin,
                    _queryContext.UserName,
                    _queryContext.UserEmail,
                    _queryContext.Permissions,
                    _queryContext.TenantRole);

                var scopedTenantRepo = scope.ServiceProvider.GetRequiredService<ITenantRepository>();
                var isMember = await scopedTenantRepo.IsActiveMemberAsync(createdBy, ct);
                if (!isMember)
                {
                    throw new UnauthorizedAccessException($"Execution authority user {createdBy} is not an active member of target tenant {targetTenantId}.");
                }

            if (step.Subtype == "copy-records")
                return await ExecuteCopyRecordsAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, scope.ServiceProvider, ct);
                if (step.Subtype == "import-with-csv")
                    return await ExecuteImportWithCsvAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, scope.ServiceProvider, ct);
                if (step.Subtype == CsvImportSubtype)
                    return await ExecuteCsvImportAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, scope.ServiceProvider, ct);

                if (step.Subtype == "make-request")
                    return await ExecuteMakeRequestAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, scope.ServiceProvider, ct);
                var scopedRecordRepo = scope.ServiceProvider.GetRequiredService<IRecordRepository>();
                var scopedTableRepo = scope.ServiceProvider.GetRequiredService<IAppTableRepository>();
                var scopedFieldRepo = scope.ServiceProvider.GetRequiredService<IAppFieldRepository>();
                var scopedWriteService = scope.ServiceProvider.GetRequiredService<IRecordWriteService>();
                var scopedTriggerInterceptor = scope.ServiceProvider.GetRequiredService<IPipelineTriggerInterceptor>();
                var scopedUow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
                var scopedIdempotencyRepo = scope.ServiceProvider.GetRequiredService<IPipelineStepIdempotencyRepository>();
                var scopedFileStorage = scope.ServiceProvider.GetRequiredService<IFileStorageService>();
                var scopedRecordSearchService = scope.ServiceProvider.GetService<IPipelineRecordSearchService>() ?? _pipelineRecordSearchService;

                await EnforceStepAccessAsync(step, scope.ServiceProvider, ct);
                return await RunInStepScopeAsync(scope.ServiceProvider, null, () =>
                    ExecuteStepWithServicesAsync(step, payloadJson, contextDict, allSteps, stepsDict, runId, stepRun, snapshots, executionPath,
                        scopedRecordRepo, scopedTableRepo, scopedFieldRepo, scopedWriteService, scopedTriggerInterceptor, scopedUow, scopedIdempotencyRepo, scopedFileStorage, scopedRecordSearchService, ct));
            }
        }
        else
        {
            if (step.Subtype == "copy-records")
                return await ExecuteCopyRecordsAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, _serviceProvider, ct);
            if (step.Subtype == "import-with-csv")
                return await ExecuteImportWithCsvAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, _serviceProvider, ct);
            if (step.Subtype == CsvImportSubtype)
                return await ExecuteCsvImportAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, _serviceProvider, ct);
            await EnforceStepAccessAsync(step, _serviceProvider, ct);
            return await RunInStepScopeAsync(_serviceProvider, null, () =>
                ExecuteStepWithServicesAsync(step, payloadJson, contextDict, allSteps, stepsDict, runId, stepRun, snapshots, executionPath,
                    _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, _triggerInterceptor, _uow, _idempotencyRepo, _fileStorageService, _pipelineRecordSearchService, ct));
        }
    }

    private async Task<string> ExecuteCopyRecordsAsync(PipelineStep step, string payloadJson,
        List<PipelineStep> allSteps, Dictionary<string, object> contextDict, string executionPath,
        PipelineStepRun stepRun, IServiceProvider services, CancellationToken ct)
    {
        Guid messageId = contextDict.TryGetValue("_MessageId", out var value) && value is Guid id ? id : Guid.Empty;
            var config = CopyRecordsDefinition.Read(step.ConfigJson ?? "{}");
            var query = Regex.Replace(config.AdvancedQuery ?? "", @"\{\{.*?\}\}", match =>
                EvaluateTokens(match.Value, payloadJson, executionPath, allSteps)
                    .Replace("\\", "\\\\").Replace("'", "\\'"));
            stepRun.InputContext = SerializeAndSanitizeAudit(new { config.SourceTable, config.DestinationTable,
                config.SourceFields, config.DestinationFields, config.MergeField, config.TerminateOnError });
            return await new CopyRecordsExecutor(services)
                .ExecuteAsync(config, query, step.PublicId, messageId, executionPath, ct,
                    (sourceTable, sourceFields, destinationTable, destinationFields) =>
                        stepRun.InputContext = SerializeAndSanitizeAudit(new { config.SourceTable, config.DestinationTable,
                            config.SourceFields, config.DestinationFields, config.MergeField, config.TerminateOnError,
                            Metadata = new { tables = new[]
                            {
                                BuildAuditFieldMetadata(sourceTable, sourceFields),
                                BuildAuditFieldMetadata(destinationTable, destinationFields)
                            } } }));
    }

    private async Task<string> ExecuteMakeRequestAsync(PipelineStep step, string payloadJson, List<PipelineStep> allSteps,
        Dictionary<string, object> context, string executionPath, PipelineStepRun stepRun, IServiceProvider services, CancellationToken ct)
    {
        var config = MakeRequestDefinition.Read(step.ConfigJson ?? "{}");
        string Resolve(string? value) => EvaluateTokens(value, payloadJson, executionPath, allSteps);
        if (!config.IsPowerBase && config.HttpConnectionId.HasValue)
        {
            var owner = context.GetValueOrDefault("_CreatedBy") is long id ? id : _queryContext.UserId;
            var saved = await services.GetRequiredService<IRequestConnectionService>().ResolveAsync(config.HttpConnectionId.Value, step.PipelineId, owner, ct);
            config.BaseUrl = saved.BaseUrl; config.ConnectionHeaders = saved.ConnectionHeaders; config.AuthType = saved.AuthType;
            config.Username = saved.Username; config.Password = saved.Password; config.BearerToken = saved.BearerToken;
            config.ApiKeyName = saved.ApiKeyName; config.ApiKeyValue = saved.ApiKeyValue; config.ApiKeyPlacement = saved.ApiKeyPlacement;
            config.JwtAlg = saved.JwtAlg; config.JwtSigningKey = saved.JwtSigningKey; config.JwtHeaders = saved.JwtHeaders;
            config.JwtClaims = saved.JwtClaims; config.JwtUseIat = saved.JwtUseIat; config.JwtExp = saved.JwtExp;
            config.OAuthGrantType = saved.OAuthGrantType; config.OAuthTokenEndpoint = saved.OAuthTokenEndpoint;
            config.OAuthClientId = saved.OAuthClientId; config.OAuthClientSecret = saved.OAuthClientSecret;
            config.OAuthScope = saved.OAuthScope; config.OAuthClientAuth = saved.OAuthClientAuth; config.OAuthAccessToken = saved.OAuthAccessToken;
        }
        if (config.IsPowerBase && string.IsNullOrWhiteSpace(config.ConnectionPublicId ?? config.Connection))
            throw new PipelineNonRetryableException("PowerBase requests require a connected account.");
        // Redirects must never forward connection credentials to another endpoint.
        // "Disable SSL Certificate Validation" (Webhooks / Quickbase channel): a client that accepts any server certificate.
        var insecure = string.Equals(config.DisableSsl, "Yes", StringComparison.OrdinalIgnoreCase);
        using var client = _httpClientFactory.CreateClient(insecure ? "PipelineMakeRequestInsecure" : "PipelineMakeRequest");
        client.Timeout = TimeSpan.FromMinutes(5);
        var executor = new MakeRequestExecutor((request, token) => config.IsPowerBase
            ? services.GetRequiredService<IPipelineApiRequestDispatcher>().SendAsync(request, services, token)
            : client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token));
        stepRun.InputContext = SerializeAndSanitizeAudit(new { RequestMode = config.RequestMode ?? "http", Method = config.Method,
            Url = config.IsPowerBase ? "PowerBase API" : new Uri(MakeRequestExecutor.BuildUrl(config, Resolve).GetLeftPart(UriPartial.Path)).ToString() });
        MakeRequestResult result;
        try { result = await executor.ExecuteAsync(config, Resolve, ct, audit => stepRun.InputContext = SerializeAndSanitizeAudit(audit, int.MaxValue)); }
        catch (InvalidOperationException ex) { throw new PipelineNonRetryableException(ex.Message); }
        catch (UnauthorizedAccessException ex) { throw new PipelineNonRetryableException(ex.Message); }
        if (!context.TryGetValue("request_metadata", out var metadata) || metadata is not Dictionary<string, object> requests)
            context["request_metadata"] = requests = new Dictionary<string, object>();
        requests[step.RefId] = new { 
            status_code = result.StatusCode, 
            status_message = result.StatusMessage, 
            response_headers = result.ResponseHeaders,
            request_url = result.RequestUrl,
            request_headers = result.RequestHeaders,
            url_params = result.RequestUrlParams ?? new Dictionary<string, object?>(),
            body_params = result.RequestBodyParams ?? new Dictionary<string, object?>(),
            body = new { text = result.OutputJson },
            // Quickbase's own output names: URL, Status, Content (the response text), Headers, Elapsed, JSON.
            url = result.RequestUrl,
            status = result.StatusCode,
            content = result.Body,
            elapsed = result.Elapsed,
            json = result.Json == null ? (object?)null : JsonSerializer.Deserialize<JsonElement>(result.Json)
        };
        await RecordResponseFieldNamesAsync(step, result.OutputJson, ct);
        return result.OutputJson;
    }

    /// <summary>Remembers the top-level field names of a JSON object response, so the pipeline builder offers them to later
    /// steps after the request has run once — no schema sample needed. Best effort: never fails the step.</summary>
    private async Task RecordResponseFieldNamesAsync(PipelineStep step, string outputJson, CancellationToken ct)
    {
        try
        {
            using var document = JsonDocument.Parse(outputJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return;
            var names = document.RootElement.EnumerateObject().Select(p => p.Name).ToList();
            var updated = PipelineSampleKeys.Merge(step.ConfigJson, new Dictionary<string, IEnumerable<string>> { [PipelineSampleKeys.ResponseFields] = names });
            if (updated != null && await _pipelineRepo.UpdateStepConfigJsonAsync(step.Id, updated, step.RowVersion, ct))
                step.ConfigJson = updated;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not record Make Request response field names for step {StepId}", step.Id);
        }
    }

    private static byte[] ComputeSha256Hash(string rawData)
    {
        using (var sha256 = System.Security.Cryptography.SHA256.Create())
        {
            return sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawData));
        }
    }

    /// <summary>A row Commit Bulk Upsert is about to insert has to pass the same rules as a record added by hand (defaults, Required /
    /// Unique / format, Custom Data Rule). Rows inserted earlier in the same commit are already in the transaction, so a value repeated
    /// within the batch is reported as a duplicate too. The error names the row; the whole commit is rolled back, as for any row error.</summary>
    private async Task ValidateNewBulkUpsertRowAsync(AppTable table, IReadOnlyList<AppField> fields, Dictionary<long, object?> row,
        IRecordRepository recordRepo, IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IDbTransaction? transaction, int rowNumber, CancellationToken ct)
    {
        await PipelineCreateRecordRules.ApplyDefaultsAsync(table, fields, row, StepActingUserId, CurrentStepServices, ct);
        try
        {
            await PipelineCreateRecordRules.ValidateAsync(table, fields, row, recordRepo, tableRepo, fieldRepo, CurrentStepServices, transaction, ct);
        }
        catch (ValidationException ex)
        {
            throw new PipelineBulkUpsertException("ROW_VALIDATION_FAILED", $"Row {rowNumber}: {ex.Message}", rowIndex: rowNumber);
        }
    }

    private static bool IsUniqueConstraintViolation(Exception ex)
    {
        var property = ex.GetType().GetProperty("Number");
        if (property != null)
        {
            var number = property.GetValue(ex);
            if (number is int intVal && (intVal == 2627 || intVal == 2601))
            {
                return true;
            }
        }
        if (ex.InnerException != null)
        {
            return IsUniqueConstraintViolation(ex.InnerException);
        }
        return false;
    }

    private async Task<string> ExecuteStepWithServicesAsync(
        PipelineStep step,
        string payloadJson,
        Dictionary<string, object> contextDict,
        List<PipelineStep> allSteps,
        Dictionary<string, object> stepsDict,
        long runId,
        PipelineStepRun stepRun,
        List<RawStepAuditSnapshot> snapshots,
        string executionPath,
        IRecordRepository recordRepo,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordWriteService recordWriteService,
        IPipelineTriggerInterceptor triggerInterceptor,
        ITenantUnitOfWork uow,
        IPipelineStepIdempotencyRepository idempotencyRepo,
        IFileStorageService fileStorageService,
        IPipelineRecordSearchService recordSearchService,
        CancellationToken ct)
    {
        await PrefetchReferenceParentDataAsync(step.ConfigJson, payloadJson, executionPath, allSteps, ct);
        await PrefetchUserTokenDataAsync(step.ConfigJson, payloadJson, executionPath, allSteps, ct);
        var subtype = step.Subtype?.ToLowerInvariant();
        var executionPathHash = ComputeSha256Hash(executionPath);
        Guid messageGuid = contextDict.TryGetValue("_MessageId", out var msgObj) && msgObj is Guid msgGuid ? msgGuid : Guid.Empty;
        long createdBy = contextDict.TryGetValue("_CreatedBy", out var cbObj) && cbObj is long cbVal ? cbVal : 0L;

        if (subtype == "create-record" || subtype == "update-record" || subtype == "delete-record" || subtype == "commit-upsert" || subtype == "upload-file")
        {
            var cachedOutput = await idempotencyRepo.GetByExecutionKeyAsync(messageGuid, step.PublicId, executionPathHash, null, ct);
            if (!string.IsNullOrEmpty(cachedOutput))
            {
                _logger.LogInformation("Idempotent replay match found for step {StepPublicId} at path {Path}. Returning cached output.", step.PublicId, executionPath);
                return cachedOutput;
            }
        }
        else if (subtype == "pause")
        {
            var cachedOutput = await idempotencyRepo.GetByExecutionKeyAsync(messageGuid, step.PublicId, executionPathHash, null, ct);
            if (!string.IsNullOrEmpty(cachedOutput))
            {
                var cached = JsonSerializer.Deserialize<Dictionary<string, object>>(cachedOutput);
                if (cached != null && cached.TryGetValue("ResumeDate", out var rdObj) && DateTime.TryParse(rdObj.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var resumeDate))
                {
                    if (DateTime.UtcNow >= resumeDate)
                    {
                        _logger.LogInformation("Pause step {StepPublicId} wait condition satisfied.", step.PublicId);
                        return JsonSerializer.Serialize(new { Status = "Success" });
                    }
                    else
                    {
                        if (await TryWaitOutPauseInlineAsync(resumeDate, ct))
                            return JsonSerializer.Serialize(new { Status = "Success" });
                        _logger.LogInformation("Pause step {StepPublicId} still waiting until {ResumeDate}.", step.PublicId, resumeDate);
                        throw new PowerBase.Domain.Exceptions.PipelineWaitException(resumeDate);
                    }
                }
                throw new InvalidOperationException("Saved pause resume date is invalid; refusing to restart the timer.");
            }

            var delay = PowerBase.Application.Common.Models.PauseStepConfig.ParseDuration(step.ConfigJson);
            var calculatedResumeDate = DateTime.UtcNow.Add(delay);

            var outputJson = JsonSerializer.Serialize(new { Status = "Waiting", ResumeDate = calculatedResumeDate });
            stepRun.InputContext = JsonSerializer.Serialize(new { DurationSeconds = delay.TotalSeconds });

            await idempotencyRepo.InsertAsync(new PipelineStepIdempotencyLog
            {
                MessageId = messageGuid,
                StepPublicId = step.PublicId,
                ExecutionPathHash = executionPathHash,
                ExecutionPath = executionPath,
                OutputJson = outputJson
            }, null, ct);

            // The receipt above already holds the resume date, so a crash while waiting here resumes correctly on replay.
            if (await TryWaitOutPauseInlineAsync(calculatedResumeDate, ct))
                return JsonSerializer.Serialize(new { Status = "Success" });
            throw new PowerBase.Domain.Exceptions.PipelineWaitException(calculatedResumeDate);
        }

        if (subtype == "call-another-pipeline")
        {
            var parentId = messageGuid == Guid.Empty
                ? CallablePipelineDispatcher.CreateMessageId(Guid.Empty, step.PublicId, runId.ToString(), Guid.Empty) : messageGuid;
            var priorDispatch = await idempotencyRepo.GetByExecutionKeyAsync(parentId, step.PublicId, executionPathHash, null, ct);
            if (!string.IsNullOrEmpty(priorDispatch)) return priorDispatch;
            var definition = CallablePipelineDefinition.ValidateConfig(step.ConfigJson, true);
            using var config = JsonDocument.Parse(step.ConfigJson!);
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var name in definition.Arguments)
            {
                var value = config.RootElement.GetProperty("arguments").GetProperty(name);
                values[name] = value.ValueKind == JsonValueKind.String
                    ? ResolveCallableValue(value.GetString(), payloadJson, executionPath, allSteps)
                    : ConvertJsonElement(value);
            }
            var dispatcher = new CallablePipelineDispatcher(_pipelineRepo, _serviceProvider.GetRequiredService<IPipelineExecutionQueue>());
            var callingPipeline = await BuildCallingPipelineAsync(step.PipelineId, parentId, contextDict, ct);
            var messages = await dispatcher.DispatchAsync(_queryContext.TenantId, createdBy, step.PipelineId,
                parentId, step.PublicId, executionPath, contextDict.GetValueOrDefault("_CorrelationId")?.ToString(),
                contextDict.GetValueOrDefault("_Depth") is int depth ? depth : 1, definition, values, ct, _queryContext.PipelineChainJson, callingPipeline);
            stepRun.InputContext = JsonSerializer.Serialize(new { definition.Definition, Arguments = values });
            var result = new Dictionary<string, object?>(values, StringComparer.Ordinal)
            {
                ["calling_pipeline"] = callingPipeline,
                ["_metadata"] = new { call_status = messages.Count > 0 ? "Ok" : "Not Found" }
            };
            // Retain the legacy audit fields without overwriting a user argument.
            result.TryAdd("Status", messages.Count > 0 ? "Ok" : "Not Found");
            result.TryAdd("MessageIds", messages);
            var output = JsonSerializer.Serialize(result);
            try
            {
                await idempotencyRepo.InsertAsync(new PipelineStepIdempotencyLog
                {
                    MessageId = parentId, StepPublicId = step.PublicId, ExecutionPathHash = executionPathHash,
                    ExecutionPath = executionPath, OutputJson = output
                }, null, ct);
            }
            catch (Exception ex) when (IsUniqueConstraintViolation(ex))
            {
                var winningOutput = await idempotencyRepo.GetByExecutionKeyAsync(parentId, step.PublicId, executionPathHash, null, ct);
                if (winningOutput != null) return winningOutput;
                throw;
            }
            return output;
        }
        else if (subtype == "pipeline-called" && step.Type == "trigger")
        {
            var definition = CallablePipelineDefinition.ValidateConfig(step.ConfigJson, false);
            using var payload = JsonDocument.Parse(payloadJson);
            if (!payload.RootElement.TryGetProperty("trigger", out var envelope) ||
                !envelope.TryGetProperty("CallDefinition", out var receivedDefinition) || receivedDefinition.GetString() != definition.Definition ||
                !envelope.TryGetProperty("Arguments", out var args) || args.ValueKind != JsonValueKind.Object ||
                !envelope.TryGetProperty("TriggerStepId", out var triggerId) || triggerId.GetInt64() != step.Id)
                throw new PipelineNonRetryableException("PowerFlow Called requires a matching callable invocation.");
            var received = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var name in definition.Arguments)
            {
                if (!args.TryGetProperty(name, out var value)) throw new PipelineNonRetryableException($"Missing call argument: {name}.");
                received[name] = ConvertJsonElement(value.Clone());
            }
            received["calling_pipeline"] = envelope.TryGetProperty("CallingPipeline", out var callerInfo)
                && callerInfo.ValueKind == JsonValueKind.Object ? ConvertJsonElement(callerInfo.Clone()) : null;
            received["_metadata"] = new { call_status = "Ok" };
            stepsDict[step.RefId] = received;
            contextDict["trigger"] = received;
            var output = JsonSerializer.Serialize(received);
            stepRun.InputContext = output;
            return output;
        }
        else if (subtype == "look-up-record")
        {
            var config = JsonSerializer.Deserialize<LookUpRecordStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (config == null || string.IsNullOrWhiteSpace(config.TablePublicId))
                throw new InvalidOperationException("Look up record step configuration is invalid or missing tablePublicId.");

            _logger.LogInformation("Look Up a Record step {StepId} started for Table {TableId}.", step.Id, config.TablePublicId);

            var tableGuid = Guid.Parse(config.TablePublicId);
            var table = await tableRepo.GetByPublicIdAsync(tableGuid, ct);
            var fields = await fieldRepo.ListByTableAsync(table.Id, ct);

            var evaluatedRecordIdVal = EvaluateTokens(config.RecordIdValue, payloadJson, executionPath, allSteps);
            if (string.IsNullOrWhiteSpace(evaluatedRecordIdVal))
            {
                throw new InvalidOperationException("Validation error: Can't lookup resource without lookup key value");
            }

            // By Record ID# (the default) or by the table's key field, which is resolved to the record's Id first.
            var lookupKeyField = LookUpRecordKey.Field(config.LookupFieldId, table, fields);
            long recordId;
            if (lookupKeyField is null)
            {
                if (!long.TryParse(evaluatedRecordIdVal, out recordId))
                {
                    throw new InvalidOperationException("Validation error: in field **id**: field 'id' could not be coerced; must be of integer type");
                }
            }
            else
            {
                var keyLabel = lookupKeyField.Label ?? lookupKeyField.Name;
                // Recorded before the search, so a run that finds no record still shows what it looked for.
                stepRun.InputContext = SerializeAndSanitizeAudit(new {
                    TablePublicId = config.TablePublicId,
                    LookupField = keyLabel,
                    LookupValue = evaluatedRecordIdVal,
                    SubsequentFields = config.SubsequentFields,
                    CompareLocalTime = config.CompareLocalTime,
                    Metadata = BuildAuditFieldMetadata(table, fields)
                });
                var typedKey = PowerBase.Application.Relationships.KeyFieldResolver.ConvertToColumnType(lookupKeyField, evaluatedRecordIdVal)
                    ?? throw new InvalidOperationException($"Evaluated {keyLabel} value '{evaluatedRecordIdVal}' is not a valid {lookupKeyField.TypeCode} value.");
                var matches = await recordRepo.GetIdsByColumnValuesAsync(table, PowerBase.Application.Relationships.KeyFieldResolver.ColumnName(lookupKeyField), [typedKey], ct);
                // As in Quickbase: no record found is not an error; the step's output is empty, and a step that acts on it fails.
                if (matches.Count == 0)
                    return "{}";
                recordId = matches.Values.First();
            }

            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                TablePublicId = config.TablePublicId,
                LookupField = lookupKeyField is null ? "Record ID" : lookupKeyField.Label ?? lookupKeyField.Name,
                LookupValue = evaluatedRecordIdVal,
                RecordId = recordId,
                SubsequentFields = config.SubsequentFields,
                CompareLocalTime = config.CompareLocalTime,
                Metadata = BuildAuditFieldMetadata(table, fields)
            });

            var queryFields = fields.ToList();

            var recordsDict = await recordRepo.GetRowsByIdsAsync(table, queryFields, new[] { recordId }, ct);
            if (recordsDict == null || !recordsDict.TryGetValue(recordId, out var record))
            {
                _logger.LogInformation("Look Up a Record step {StepId} found no record with ID {RecordId}.", step.Id, recordId);
                return "{}";
            }

            _logger.LogInformation("Look Up a Record step {StepId} found record ID {RecordId}.", step.Id, recordId);

            // Row-level rules for the flow owner's role: "own records" scope and the role's record filter.
            var lookupAccess = await GetRestrictedAccessAsync(table, ct);
            var lookupReadableFids = ReadableFieldIds(lookupAccess);
            if (lookupAccess != null && record.TryGetValue("PublicId", out var lookupGuidVal) &&
                Guid.TryParse(Convert.ToString(lookupGuidVal, CultureInfo.InvariantCulture), out var lookedUpPublicId))
                await EnforceRecordAccessAsync(recordRepo, table, fields, lookedUpPublicId, PipelineRecordAccessKind.View, null, ct);

            var norm = new Dictionary<string, object?>();
            if (record.TryGetValue("Id", out var lookupIdVal)) norm["Id"] = lookupIdVal;
            if (record.TryGetValue("PublicId", out var lookupPubIdVal))
            {
                norm["PublicId"] = lookupPubIdVal;
                norm["RecordPublicId"] = lookupPubIdVal;
            }
            if (record.TryGetValue("CreatedOn", out var lookupCoVal)) norm["CreatedOn"] = lookupCoVal;
            if (record.TryGetValue("CreatedBy", out var lookupCbVal)) norm["CreatedBy"] = lookupCbVal;
            if (record.TryGetValue("ModifiedOn", out var lookupMoVal)) norm["ModifiedOn"] = lookupMoVal;
            if (record.TryGetValue("ModifiedBy", out var lookupMbVal)) norm["ModifiedBy"] = lookupMbVal;

            foreach (var f in fields)
            {
                if (f.Fid.HasValue && (lookupReadableFids == null || lookupReadableFids.Contains(f.Fid.Value)))
                {
                    var colName = PowerBase.Domain.Constants.PhysicalNaming.GetPhysicalColumnName(f);
                    if (record.TryGetValue(colName, out var val))
                    {
                        norm[$"fid_{f.Fid.Value}"] = StoredFieldValue(record, f, val);
                    }
                    else if (record.TryGetValue(f.Name, out var valByName))
                    {
                        norm[$"fid_{f.Fid.Value}"] = valByName;
                    }
                }
            }

            // Formula / Lookup / Summary values are computed on read — they are not in the stored row — so every step after this one
            // ({{steps.<lookup>.fid_N}}) saw them as empty. Compute them for the record, for the fields the flow's role may read.
            var lookupComputed = await ProjectComputedAsync(table, fields, [record], ct);
            if (lookupComputed is { Count: > 0 })
                foreach (var computedValue in lookupComputed[0])
                    if (lookupReadableFids == null || lookupReadableFids.Contains((int)computedValue.Key))
                        norm[$"fid_{computedValue.Key}"] = computedValue.Value;

            return JsonSerializer.Serialize(norm);
        }

        if (subtype == "search-records")
        {
            var config = JsonSerializer.Deserialize<SearchRecordsStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (config == null || string.IsNullOrWhiteSpace(config.TableId))
                throw new InvalidOperationException("Search records step configuration is invalid or missing tableId.");

            _logger.LogInformation("Search Records step {StepId} started for Table {TableId}.", step.Id, config.TableId);

            var tableGuid = Guid.Parse(config.TableId);
            var table = await tableRepo.GetByPublicIdAsync(tableGuid, ct);
            var fields = await fieldRepo.ListByTableAsync(table.Id, ct);

            FilterGroup? filterTree = null;
            string? evaluatedFilterVal = null;

            // A rule on a person's detail ("Record Owner → Email is x") becomes a condition on the user ids the column holds.
            var userDetailFilters = config.IsSimpleFilter || string.IsNullOrWhiteSpace(config.AdvancedQuery)
                ? await ResolveUserDetailFilterRulesAsync(
                    PipelineUserFieldFilter.DetailRules(config.FilterGroups, fields).Concat(PipelineUserFieldFilter.DetailRules(config.Filters, fields)).ToList(),
                    table, fields, payloadJson, executionPath, allSteps, recordRepo, ct)
                : null;
            _userDetailFilterRules.Value = userDetailFilters?.Conditions;

            if (!config.IsSimpleFilter && !string.IsNullOrWhiteSpace(config.AdvancedQuery))
            {
                try
                {
                    if (CopyRecordsDefinition.ParseQuery(config.AdvancedQuery, fields) is { } parsedQuery)
                        filterTree = PipelineAdvancedQuery.ForSearch(parsedQuery, fields, _logger);
                }
                catch (PowerBase.Domain.Exceptions.ValidationException vex)
                {
                    // As in Quickbase: a query it cannot read (bad syntax, a field the table does not have) finds no records.
                    _logger.LogInformation("Search Records step {StepId} has an Advanced Query that cannot be read ({Reason}); it finds no records.", step.Id, vex.Message);
                    var recordIdFid = fields.FirstOrDefault(LookUpRecordKey.IsRecordId)?.Fid ?? 3;
                    filterTree = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = recordIdFid, Operator = "lt", Value = "0" } }] };
                }
            }
            else if (config.FilterGroups != null && config.FilterGroups.Any(g => !PipelineFilterEvaluator.IsGroupCompletelyBlank(g)))
            {
                var outerGroup = new FilterGroup { Logic = "or", Nodes = new List<FilterNode>() };
                foreach (var g in config.FilterGroups)
                {
                    // Each editor box contains AND-connected rules; the boxes themselves
                    // are OR-connected by outerGroup. Legacy UI versions persisted OR on
                    // the box itself, so enforce the UI contract here for saved pipelines.
                    var mapped = MapTriggerFilterGroupToDbFilterGroup(g, fields, payloadJson, executionPath, allSteps, "and");
                    if (mapped != null)
                    {
                        outerGroup.Nodes.Add(new FilterNode { Group = mapped });
                    }
                }
                if (outerGroup.Nodes.Any())
                {
                    filterTree = outerGroup.Nodes.Count == 1 ? outerGroup.Nodes[0].Group : outerGroup;
                }
                if (PipelineQuickbaseTextOrder.FirstOrderedTextCondition(fields, filterTree) is { } textInOrder)
                    throw new PipelineNonRetryableException(PipelineQuickbaseTextOrder.SearchStepError(textInOrder));
            }
            else if (config.Filters != null && config.Filters.Any(r => !PipelineFilterEvaluator.IsRuleCompletelyBlank(r)))
            {
                var mockGroup = new TriggerFilterGroup { LogicalOp = "AND", Rules = config.Filters };
                filterTree = MapTriggerFilterGroupToDbFilterGroup(mockGroup, fields, payloadJson, executionPath, allSteps);
                if (PipelineQuickbaseTextOrder.FirstOrderedTextCondition(fields, filterTree) is { } textInOrder)
                    throw new PipelineNonRetryableException(PipelineQuickbaseTextOrder.SearchStepError(textInOrder));
            }
            else if (!string.IsNullOrWhiteSpace(config.FilterField))
            {
                var field = ResolvePipelineField(config.FilterField, fields);

                if (field.Fid.HasValue)
                {
                    evaluatedFilterVal = EvaluateTokens(config.FilterValue, payloadJson, executionPath, allSteps);
                    var filterCondition = new FilterCondition
                    {
                        FieldId = field.Fid.Value,
                        Operator = "eq",
                        Value = evaluatedFilterVal
                    };
                    filterTree = new FilterGroup
                    {
                        Logic = "and",
                        Nodes = new List<FilterNode> { new FilterNode { Condition = filterCondition } }
                    };
                }
            }

            _userDetailFilterRules.Value = null;

            // The flow reads as its owner: only the records and fields that identity may see.
            var searchAccess = await GetRestrictedAccessAsync(table, ct);
            filterTree = ApplyRoleRowRestrictions(filterTree, searchAccess, fields);
            var readableFids = ReadableFieldIds(searchAccess);

            int? limit = config.MaxResults;
            if (limit.HasValue && limit.Value <= 0)
                throw new PipelineNonRetryableException("Search Records MaxResults must be greater than zero.");

            var loopConsumerCount = allSteps.Count(candidate =>
            {
                if (candidate.IsDeleted || candidate.Subtype is not ("loop" or "for-each")) return false;
                try
                {
                    return JsonSerializer.Deserialize<LoopStepConfig>(candidate.ConfigJson ?? "{}",
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.LoopOverStepId == step.RefId;
                }
                catch { return false; }
            });
            // Formula/Lookup/Summary fields have no physical column, and encrypted fields hold
            // ciphertext: neither can be matched by the SQL filter, so conditions on them are
            // evaluated in memory against candidate rows instead.
            var computedFieldFids = fields.Where(f => f.Fid.HasValue && PhysicalNaming.IsComputedTypeCode(f.TypeCode))
                .Select(f => (long)f.Fid!.Value).ToHashSet();
            // An encrypted app stores every non-exempt field as ciphertext, even one whose own IsEncrypted flag is off.
            var appEncrypted = await IsAppEncryptedAsync(table, ct);
            var inMemoryFilterFids = fields.Where(f => PowerBase.Application.Relationships.EncryptedRowFilter.IsEncrypted(f, appEncrypted) && f.Fid.HasValue)
                .Select(f => (long)f.Fid!.Value).ToHashSet();
            inMemoryFilterFids.UnionWith(computedFieldFids);
            // A Rich Text holds the editor's HTML: SQL cannot read the text it shows, so its conditions are matched in memory.
            inMemoryFilterFids.UnionWith(fields.Where(f => f.Fid.HasValue && PipelineFilterEvaluator.IsRichTextField(f)).Select(f => (long)f.Fid!.Value));
            // A Reference searched by its display text ("contains Hardik") can't be matched in SQL — the
            // column holds the parent's Record ID#. Id-style conditions on a Reference stay in SQL.
            var labelReferenceFids = PipelineComputedFilter.LabelStyleReferenceFids(fields, filterTree);
            inMemoryFilterFids.UnionWith(labelReferenceFids);
            // A user-detail rule naming more users than one SQL query can carry.
            if (userDetailFilters != null) inMemoryFilterFids.UnionWith(userDetailFilters.InMemoryFids);
            // Text in order ("greater than 5" on a Text field): SQL Server's collation does not order text as Quickbase does.
            inMemoryFilterFids.UnionWith(PipelineQuickbaseTextOrder.OrderedTextFids(fields, filterTree));
            // A rule SQL cannot evaluate (matches regex, more / less than n units ago): matched in memory.
            inMemoryFilterFids.UnionWith(SearchMemoryFids(filterTree));
            var canStreamFilter = inMemoryFilterFids.Count == 0 ||
                !FormulaFilterSorter.TreeContainsFormulaField(filterTree, inMemoryFilterFids);

            // A condition on a Formula / Lookup / Summary field, or on a Reference by its display text, cannot be
            // matched in SQL. Rather than refusing a search that is too large to hold in memory, the streamed search
            // pages the rows that match the SQL half, evaluates the in-memory half on each page (projecting only
            // that page), and stages the matches — so memory use is one page, however many millions of rows there are.
            FilterGroup? streamSqlTree = filterTree;
            FilterGroup? streamMemoryTree = null;
            if (!canStreamFilter)
                (streamSqlTree, streamMemoryTree) = FormulaFilterSorter.SplitFilterTree(filterTree, inMemoryFilterFids);

            var requiresChunkedSearch = !limit.HasValue || limit.Value > _options.StreamSearchAboveRecords;
            if (requiresChunkedSearch && loopConsumerCount == 1 && recordSearchService.SupportsKeysetPaging &&
                recordSearchService is IKeysetPipelineRecordSearchService keysetSearch && messageGuid != Guid.Empty)
            {
                const int sqlIdChunkSizeForSlim = 2000;
                var worksetId = CreateDeterministicWorksetId(messageGuid, step.RefId, executionPath);
                var snapshotMaxRecordId = await keysetSearch.GetMaxRecordIdAsync(table, ct);
                var workset = await _pipelineRepo.GetOrCreateSearchWorksetAsync(
                    worksetId, messageGuid, step.RefId, snapshotMaxRecordId, ct);
                if (workset.Status == "Discovering")
                {
                    // Azure AI Search fills the workset where the index can answer the search exactly (see PipelineAiSearchPlanner),
                    // paging all of its candidate ids; SQL fills it everywhere else, and when AI Search finds nothing or fails
                    // before staging anything. A workset keeps the source it started with: switching half way would stage
                    // records twice or skip some.
                    var aiFilled = false;
                    // An AI read that already reached the end of the index (or its MaxResults) before the step was interrupted needs
                    // nothing more from the index: it is complete as it stands, or has only its index-lag tail (read from SQL) left —
                    // or, with nothing staged, is simply read from SQL.
                    var aiLimitReached = limit.HasValue && workset.DiscoveredCount >= limit.Value;
                    var aiIndexRead = workset.DiscoverySource == "Ai" && (IsAiIndexReadDone(workset.LastSearchCursor) || aiLimitReached);
                    var aiReadComplete = aiIndexRead &&
                        (aiLimitReached || workset.LastSearchCursor == AiIndexLagEndCursor || _options.AiSearchIndexLagSeconds <= 0);
                    var streamAiPlan = aiIndexRead
                        ? new PipelineAiSearchPlan(null, "the index was already read")
                        : workset.DiscoverySource == "Ai" || (workset.DiscoveredCount == 0 && workset.LastRecordId == 0)
                            ? await PlanAiSearchAsync(table, fields, filterTree, recordRepo, ct, applyGates: workset.DiscoverySource != "Ai")
                            : new PipelineAiSearchPlan(null, "the search already started in SQL");
                    if (aiReadComplete && workset.DiscoveredCount > 0)
                    {
                        aiFilled = true;
                    }
                    else if (aiIndexRead && workset.DiscoveredCount > 0)
                    {
                        // Only the index-lag tail is left: it is read from SQL, so the index is not needed to finish.
                        aiFilled = await DiscoverFromAiSearchAsync(table, fields, filterTree, null, workset, worksetId, limit,
                            snapshotMaxRecordId, readableFids, inMemoryFilterFids, computedFieldFids, recordSearchService, recordRepo, ct);
                    }
                    else if (workset.DiscoverySource == "Ai" && !streamAiPlan.UseAiSearch)
                    {
                        if (workset.DiscoveredCount > 0)
                            throw new InvalidOperationException(
                                $"Search workset {worksetId} is being read from Azure AI Search, which cannot resume it now ({streamAiPlan.SqlReason}).");
                        await _pipelineRepo.UseSqlForSearchWorksetDiscoveryAsync(worksetId, ct);
                        workset.DiscoverySource = "Sql"; workset.LastSearchCursor = null; workset.LastRecordId = 0;
                    }
                    else if (streamAiPlan.UseAiSearch)
                    {
                        if (workset.DiscoverySource != "Ai")
                        {
                            await _pipelineRepo.BeginAiSearchWorksetDiscoveryAsync(worksetId, ct);
                            workset.DiscoverySource = "Ai";
                        }
                        aiFilled = await DiscoverFromAiSearchAsync(table, fields, filterTree, streamAiPlan.ODataFilter!, workset, worksetId, limit,
                            snapshotMaxRecordId, readableFids, inMemoryFilterFids, computedFieldFids, recordSearchService, recordRepo, ct);
                        if (!aiFilled)
                        {
                            await _pipelineRepo.UseSqlForSearchWorksetDiscoveryAsync(worksetId, ct);
                            workset.DiscoverySource = "Sql"; workset.LastSearchCursor = null; workset.LastRecordId = 0;
                        }
                    }

                    var ordinal = workset.DiscoveredCount;
                    // Where the time of a SQL-discovered search goes: reading + filtering, building the staged rows, writing them.
                    var discoveryClock = System.Diagnostics.Stopwatch.StartNew();
                    var buildTicks = 0L; var stageTicks = 0L; var scannedRows = 0L;
                    if (!aiFilled && (!limit.HasValue || ordinal < limit.Value))
                    {
                        // Slim scan: when the in-memory half of the filter reads only stored fields (typically encrypted
                        // ones), the scan reads and decrypts just those columns — plus what the SQL half compares — instead
                        // of every column of every row, and the full rows are fetched for the matches only. Over millions of
                        // rows that is most of the cost of a filter on an encrypted field.
                        var memoryFids = streamMemoryTree != null ? PipelineComputedProjection.ReferencedFids(streamMemoryTree) : null;
                        // The columns the in-memory half needs: its own stored fields, and — for a Formula it filters on —
                        // the stored fields that formula reads (e.g. Record ID#). Null when it also needs a Lookup / Summary /
                        // Reference / a Formula that reads one: those need every column, so no slim scan.
                        HashSet<long>? slimFids = null;
                        if (memoryFids != null)
                        {
                            var memoryComputed = fields.Where(f => f.Fid.HasValue && memoryFids.Contains(f.Fid.Value) &&
                                (PhysicalNaming.IsComputedTypeCode(f.TypeCode) || f.TypeCode == "Reference")).ToList();
                            if (memoryComputed.Count == 0)
                                slimFids = new HashSet<long>(memoryFids);
                            else if (memoryComputed.All(f => FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings)) &&
                                     _serviceProvider.GetService(typeof(IFormulaProjector)) is IFormulaProjector slimFormulas)
                            {
                                var memoryComputedFids = memoryComputed.Select(f => (long)f.Fid!.Value).ToList();
                                var deps = slimFormulas.GetFormulaDependencies(fields, memoryComputedFids);
                                var byFid = fields.Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
                                if (deps != null && memoryComputedFids.All(deps.Contains) &&
                                    !deps.Any(fid => !memoryComputedFids.Contains(fid) && byFid.TryGetValue(fid, out var dep) &&
                                        (PhysicalNaming.IsComputedTypeCode(dep.TypeCode) || dep.TypeCode == "Reference")))
                                {
                                    slimFids = new HashSet<long>(memoryFids);
                                    slimFids.UnionWith(deps);
                                }
                            }
                        }
                        var slimScan = slimFids != null;
                        var scanFields = fields;
                        var scanPageSize = _options.SearchRecordsPageSize;
                        if (slimScan)
                        {
                            var scanFids = new HashSet<long>(slimFids!);
                            scanFids.UnionWith(PipelineComputedProjection.ReferencedFids(streamSqlTree));
                            scanFields = fields.Where(f => f.Fid.HasValue && scanFids.Contains(f.Fid.Value) && !PhysicalNaming.IsComputedTypeCode(f.TypeCode)).ToList();
                            // Slim rows are small; the matches of one page are fetched in a single id-list query (≤ 2000 ids).
                            scanPageSize = Math.Max(scanPageSize, 2000);
                        }
                        await foreach (var pageRows in keysetSearch.SearchPagesAsync(
                            table, scanFields, scanPageSize, streamSqlTree, workset.LastRecordId,
                            workset.SnapshotMaxRecordId, ct))
                        {
                            var remaining = limit.HasValue ? limit.Value - ordinal : int.MaxValue;
                            if (remaining <= 0) break;
                            var scannedUpTo = Convert.ToInt64(pageRows[^1]["Id"], CultureInfo.InvariantCulture);
                            List<IReadOnlyDictionary<string, object?>> recordsToStage;
                            var matchedCount = pageRows.Count;
                            if (streamMemoryTree != null)
                            {
                                var (pageComputed, pageNarrowed) = await ProjectForFilterAsync(table, fields, pageRows,
                                    PipelineComputedProjection.ReferencedFids(streamMemoryTree), ct);
                                var pagePairs = pageRows
                                    .Select((r, i) => (Row: r, Computed: pageComputed != null ? pageComputed[i] : (IReadOnlyDictionary<long, object?>)EmptyComputedValues))
                                    .ToList();
                                pagePairs = PipelineComputedFilter.Apply(pagePairs, streamMemoryTree, fields);
                                matchedCount = pagePairs.Count;
                                // The Reference display text was projected only to evaluate the filter (see the non-streamed search).
                                recordsToStage = pagePairs
                                    .Select(p => computedFieldFids.Count == 0 || pageNarrowed ? p.Row : MergeComputed(p.Row, p.Computed))
                                    .Take(remaining).ToList();
                                if (slimScan && recordsToStage.Count > 0)
                                {
                                    // Only the filter's columns were read: load the complete rows of the matches.
                                    var matchedIds = recordsToStage.Select(r => Convert.ToInt64(r["Id"], CultureInfo.InvariantCulture)).ToList();
                                    var fullRows = new List<IReadOnlyDictionary<string, object?>>(matchedIds.Count);
                                    foreach (var idChunk in matchedIds.Chunk(sqlIdChunkSizeForSlim))
                                    {
                                        var idFilter = new FilterGroup { Logic = "and", Nodes = new List<FilterNode> {
                                            new FilterNode { Condition = new FilterCondition { FieldId = 3, Operator = "in", Value = JsonSerializer.Serialize(idChunk) } } } };
                                        fullRows.AddRange(await recordSearchService.SearchAsync(table, fields, null, idFilter, ct));
                                    }
                                    recordsToStage = fullRows;
                                }
                                // The filter did not need the computed values, so none were projected for the page:
                                // project them now, for the rows that matched only, so loop items still carry them.
                                if ((pageComputed == null || pageNarrowed) && computedFieldFids.Count > 0 && recordsToStage.Count > 0)
                                {
                                    var matchedComputed = await ProjectComputedAsync(table, fields, recordsToStage, ct);
                                    if (matchedComputed != null)
                                        recordsToStage = recordsToStage.Select((r, i) => MergeComputed(r, matchedComputed[i])).ToList();
                                }
                            }
                            else
                            {
                                recordsToStage = pageRows.Take(remaining).ToList();
                                // Formula fields have no stored value: project them so loop items
                                // ({{steps.<loop>.item.fid_N}}) carry them like the non-chunked search does.
                                var stagedComputed = await ProjectComputedAsync(table, fields, recordsToStage, ct);
                                if (stagedComputed != null)
                                    recordsToStage = recordsToStage.Select((r, i) => MergeComputed(r, stagedComputed[i])).ToList();
                            }
                            scannedRows += pageRows.Count;
                            var buildStart = System.Diagnostics.Stopwatch.GetTimestamp();
                            var staged = new List<PipelineBulkEventRecord>(recordsToStage.Count);
                            long lastRecordId = workset.LastRecordId;
                            foreach (var record in recordsToStage)
                            {
                                lastRecordId = Convert.ToInt64(record["Id"], CultureInfo.InvariantCulture);
                                var normalized = NormalizeSearchRecord(record, readableFids == null ? fields : fields.Where(f => f.Fid.HasValue && readableFids.Contains(f.Fid.Value)).ToList());
                                if (!normalized.TryGetValue("RecordPublicId", out var publicIdValue) ||
                                    !Guid.TryParse(Convert.ToString(publicIdValue, CultureInfo.InvariantCulture), out var recordPublicId))
                                    throw new PipelineNonRetryableException("Search Records returned a row without a valid PublicId.");
                                staged.Add(new PipelineBulkEventRecord
                                {
                                    BulkEventId = worksetId,
                                    SearchWorksetId = worksetId,
                                    Ordinal = ++ordinal,
                                    RecordPublicId = recordPublicId,
                                    EventType = "Search",
                                    AfterValuesJson = JsonSerializer.Serialize(normalized),
                                    Processed = 0,
                                    CreatedOn = DateTime.UtcNow
                                });
                            }
                            // The checkpoint moves past every row scanned on this page — including the ones the in-memory
                            // condition rejected — unless the limit cut the page short of its own matches.
                            if (matchedCount <= remaining) lastRecordId = scannedUpTo;
                            var stageStart = System.Diagnostics.Stopwatch.GetTimestamp();
                            buildTicks += stageStart - buildStart;
                            await _pipelineRepo.AppendSearchWorksetPageAsync(workset, staged, lastRecordId, ct);
                            stageTicks += System.Diagnostics.Stopwatch.GetTimestamp() - stageStart;
                            workset.LastRecordId = lastRecordId;
                            workset.DiscoveredCount = ordinal;
                            if (limit.HasValue && ordinal >= limit.Value) break;
                        }
                    }
                    await _pipelineRepo.CompleteSearchWorksetDiscoveryAsync(worksetId, ct);
                    if (scannedRows > 0)
                    {
                        var totalMs = discoveryClock.ElapsedMilliseconds;
                        var buildMs = (long)(buildTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                        var stageMs = (long)(stageTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                        _logger.LogInformation(
                            "[SearchRecords] Discovered {Matched} of {Scanned} scanned records of table {TableId} in {TotalMs} ms: read+filter {ReadMs} ms, build {BuildMs} ms, stage {StageMs} ms.",
                            ordinal, scannedRows, table.Id, totalMs, totalMs - buildMs - stageMs, buildMs, stageMs);
                    }
                }

                stepRun.InputContext = SerializeAndSanitizeAudit(new {
                    TableId = config.TableId, Mode = "Chunked", Source = workset.DiscoverySource, WorksetId = worksetId,
                    DiscoveredCount = workset.DiscoveredCount,
                    Metadata = BuildAuditFieldMetadata(table, fields)
                });
                return JsonSerializer.Serialize(new {
                    mode = "chunked-search", worksetId, count = workset.DiscoveredCount,
                    // Quickbase's Search Records Metadata: {{metadata.x.batch.size}} / {{metadata.x.loop.index}}.
                    _metadata = SearchMetadata(workset.DiscoveredCount)
                });
            }

            var limitModeStr = limit.HasValue ? $"MaxResults={limit.Value}" : "LimitMode=Unlimited";
            _logger.LogInformation("Search Records step {StepId} started. {LimitMode}", step.Id, limitModeStr);

            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                TableId = config.TableId,
                FilterField = config.FilterField,
                FilterValue = evaluatedFilterVal,
                FilterGroupsCount = config.FilterGroups?.Count ?? 0,
                FiltersCount = config.Filters?.Count ?? 0,
                IsSimpleFilter = config.IsSimpleFilter,
                MaxResults = limit,
                Metadata = BuildAuditFieldMetadata(table, fields)
            });

            int pageSize = _options.SearchRecordsPageSize;

            // Azure AI Search answers the search only when the index can answer it exactly (every condition on a plain-text
            // physical field that is searchable and filterable — see PipelineAiSearchPlanner); a Formula / Lookup / Summary /
            // relationship condition, or any other field or operator, is read from SQL. AI Search only finds candidate ids
            // (all of them, paged — no ceiling); each candidate is read from SQL with the complete filter applied. When it finds
            // nothing, or fails, the search is run in SQL.
            List<IReadOnlyDictionary<string, object?>> resultsList;
            var computedMerged = false;
            List<IReadOnlyDictionary<string, object?>>? aiSearchRows = null;
            var aiPlan = await PlanAiSearchAsync(table, fields, filterTree, recordRepo, ct);
            if (aiPlan.UseAiSearch)
            {
                try
                {
                    aiSearchRows = await ReadAiSearchRowsAsync(table, fields, filterTree, aiPlan.ODataFilter!, limit,
                        inMemoryFilterFids, computedFieldFids, recordSearchService, recordRepo, pageSize, ct);
                    if (aiSearchRows.Count == 0)
                    {
                        _logger.LogInformation("[Pipeline SearchRecords] Azure AI Search found no matching record for table {TableId}; checking SQL.", table.Id);
                        aiSearchRows = null;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "[Pipeline SearchRecords] Azure AI Search unavailable for table {TableId}. Falling back to SQL.", table.Id);
                    aiSearchRows = null;
                }
            }

            if (aiSearchRows != null)
                resultsList = limit.HasValue ? aiSearchRows.Take(limit.Value).ToList() : aiSearchRows;
            else
                (resultsList, computedMerged) = await SearchSqlAsync(table, fields, filterTree, limit,
                    inMemoryFilterFids, computedFieldFids, recordSearchService, recordRepo, pageSize, ct);
            // Formula fields are compute-on-read, so expose their values in the step output too
            // (e.g. {{steps.x.CustomerNumber}}) when the filter branch above didn't already.
            if (!computedMerged && computedFieldFids.Count > 0 && resultsList.Count > 0)
            {
                var outputComputed = await ProjectComputedAsync(table, fields, resultsList, ct);
                if (outputComputed != null)
                    resultsList = resultsList.Select((r, i) => MergeComputed(r, outputComputed[i])).ToList();
            }
            _logger.LogInformation("Search Records step {StepId} matched {Count} records.", step.Id, resultsList.Count);

            var normalizedResults = new List<Dictionary<string, object?>>();
            foreach (var record in resultsList)
            {
                var norm = new Dictionary<string, object?>();
                if (record.TryGetValue("Id", out var searchIdVal)) norm["Id"] = searchIdVal;
                if (record.TryGetValue("PublicId", out var searchPubIdVal))
                {
                    norm["PublicId"] = searchPubIdVal;
                    norm["RecordPublicId"] = searchPubIdVal;
                }
                if (record.TryGetValue("CreatedOn", out var searchCoVal)) norm["CreatedOn"] = searchCoVal;
                if (record.TryGetValue("CreatedBy", out var searchCbVal)) norm["CreatedBy"] = searchCbVal;
                if (record.TryGetValue("ModifiedOn", out var searchMoVal)) norm["ModifiedOn"] = searchMoVal;
                if (record.TryGetValue("ModifiedBy", out var searchMbVal)) norm["ModifiedBy"] = searchMbVal;

                foreach (var f in fields)
                {
                    if (f.Fid.HasValue && (readableFids == null || readableFids.Contains(f.Fid.Value)))
                    {
                        var colKey = PowerBase.Domain.Constants.PhysicalNaming.GetPhysicalColumnName(f);
                        if (record.TryGetValue(colKey, out var val))
                        {
                            norm[$"fid_{f.Fid.Value}"] = StoredFieldValue(record, f, val);
                        }
                        else if (record.TryGetValue(f.Name, out var valByName))
                        {
                            norm[$"fid_{f.Fid.Value}"] = valByName;
                        }
                    }
                }
                normalizedResults.Add(norm);
            }

            // count matches the chunked output's, so "did the search find records" reads {{steps.x.count}} either way.
            var stepOutput = JsonSerializer.Serialize(new { records = normalizedResults, count = normalizedResults.Count, _metadata = SearchMetadata(normalizedResults.Count) });
            // No size cap unless one is configured (MaxStepOutputBytes > 0).
            if (_options.MaxStepOutputBytes > 0 && System.Text.Encoding.UTF8.GetByteCount(stepOutput) > _options.MaxStepOutputBytes)
                throw new PipelineNonRetryableException($"Search Records output exceeds the configured maximum of {_options.MaxStepOutputBytes} bytes. Reduce MaxResults or use a bulk-event pipeline.");
            return stepOutput;
        }
        else if (subtype == "create-record")
        {
            var config = JsonSerializer.Deserialize<CreateRecordStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (config == null || string.IsNullOrWhiteSpace(config.TableId))
                throw new InvalidOperationException("Create record step configuration is invalid or missing tableId.");

            _logger.LogInformation("Create Record step {StepId} started for Table {TableId}.", step.Id, config.TableId);

            var phaseMark = System.Diagnostics.Stopwatch.GetTimestamp();
            var tableGuid = Guid.Parse(config.TableId);
            var (table, fields) = await GetRecordStepMetadataAsync(tableRepo, fieldRepo, tableGuid, ct);
            LoopBatchProfile.Phase("metadata", ref phaseMark);

            var appZone = await AppZoneOfAsync(table, ct);
            var values = new Dictionary<long, object?>();
            var resolvedMappings = new Dictionary<string, object?>();
            var addressParts = new PipelineAddressMappings();
            var asMapped = new Dictionary<string, string>();
            if (config.FieldMappings != null)
            {
                foreach (var mapping in config.FieldMappings)
                {
                    if (string.IsNullOrWhiteSpace(mapping.Field)) continue;
                    if (await TryCollectAddressPartAsync(mapping, fields, addressParts, resolvedMappings, payloadJson, executionPath, allSteps, fieldRepo, tableRepo, ct)) continue;

                    var field = ResolvePipelineField(mapping.Field, fields);

                    if (field.Fid.HasValue)
                    {
                        var resolvedValStr = EvaluateTokens(await RenderUserTokensForTextAsync(mapping.Value, field, payloadJson, executionPath, allSteps, fieldRepo, tableRepo, ct), payloadJson, executionPath, allSteps);
                        // Quickbase single-record steps omit blank mappings instead of
                        // writing NULL (which would clear an existing value on update).
                        if (string.IsNullOrWhiteSpace(resolvedValStr)) continue;
                        var parsedVal = ParseRecordMappingValueInZone(resolvedValStr, field, mapping.Value, mapping.FormatString, appZone);
                        values[field.Fid.Value] = parsedVal;
                        resolvedMappings[mapping.Field] = parsedVal;
                        if (QuickbaseMappedText.For(field, resolvedValStr) is { } mappedText) asMapped[$"fid_{field.Fid.Value}"] = mappedText;
                    }
                }
            }
            addressParts.ApplyTo(values);
            var mappedFids = values.Keys.ToHashSet(); // what the step sets, before defaults and system values

            LoopBatchProfile.Phase("mappings", ref phaseMark);
            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                TableId = config.TableId,
                FieldMappings = resolvedMappings,
                Metadata = BuildAuditFieldMetadata(table, fields)
            });

            // Resolve Reference field values: translate any human key or PublicId Guid to the
            // parent's physical row Id before persisting — mirrors CreateRecordCommandHandler.
            await PipelineReferenceTargets.EnsureAvailableAsync(fields, values, tableRepo, ct);
            var refOverrides = await PowerBase.Application.Relationships.ReferenceWriteValidator.ValidateAsync(
                fields, values, tableRepo, fieldRepo, recordRepo, _relRepo, ct);
            foreach (var kvp in refOverrides)
                values[kvp.Key] = kvp.Value;

            LoopBatchProfile.Phase("audit+references", ref phaseMark);
            Guid recordPublicId;
            PowerBase.Application.Common.Models.SearchIndexMessage? searchIndexMessage = null;
            await uow.BeginAsync(ct);
            LoopBatchProfile.Phase("begin-transaction", ref phaseMark);
            try
            {
                var cachedOutput = await idempotencyRepo.GetByExecutionKeyAsync(messageGuid, step.PublicId, executionPathHash, uow.Transaction, ct);
                if (!string.IsNullOrEmpty(cachedOutput))
                {
                    await uow.CommitAsync(ct);
                    return cachedOutput;
                }

                // Same rules as adding the record by hand: defaults, Required / Unique / format, Custom Data Rule. After the receipt check
                // above, so a retry of a step that already wrote its record returns that result instead of reporting its own record as a duplicate.
                LoopBatchProfile.Phase("receipt-check", ref phaseMark);
                await PipelineCreateRecordRules.ApplyDefaultsAsync(table, fields, values, StepActingUserId, CurrentStepServices, ct);
                LoopBatchProfile.Phase("defaults", ref phaseMark);
                // A calculated Reference (decided by a formula) gets the parent its formula returns, as when a record is added by hand;
                // a value the step mapped onto it is replaced.
                foreach (var (calcFid, calcParent) in await PowerBase.Application.Relationships.CalculatedReferenceResolver.ResolveAsync(
                             table, fields, values, null, tableRepo, fieldRepo, recordRepo, _relRepo, StepFormulaEngine, ct))
                    values[calcFid] = calcParent;
                await PipelineCreateRecordRules.ValidateAsync(table, fields, values, recordRepo, tableRepo, fieldRepo, CurrentStepServices, uow.Transaction, ct);

                LoopBatchProfile.Phase("validate", ref phaseMark);
                var searchPub = CurrentStepServices.GetService<IMessagePublisher>();
                recordPublicId = await recordRepo.CreateAsync(table, fields, values, uow.Transaction, ct, searchPub != null ? msg => searchIndexMessage = msg : null);
                LoopBatchProfile.Phase("insert", ref phaseMark);
                _logger.LogInformation("Create Record step {StepId} succeeded. Created record: {RecordPublicId}.", step.Id, recordPublicId);
                var recordId = await recordRepo.GetActiveRecordIdByPublicIdAsync(table, recordPublicId, uow.Transaction, ct);
                values[3] = recordId;
                LoopBatchProfile.Phase("lookup-id", ref phaseMark);

                // Date Created / Record Owner are system-managed — never present in values,
                // since nothing submits them — so a pipeline trigger firing off this Create
                // Record step (for a *different* pipeline listening on this table) could never
                // resolve {{steps.<trigger>.fid_N}} for them. Same fix as
                // CreateRecordCommandHandler's analogous backfill for the non-pipeline create path.
                var createdOnField = fields.FirstOrDefault(f => f.IsSystem && f.PhysicalColumnName == "CreatedOn" && f.Fid.HasValue);
                if (createdOnField != null) values[createdOnField.Fid!.Value] = DateTime.UtcNow;
                var createdByField = fields.FirstOrDefault(f => f.IsSystem && f.PhysicalColumnName == "CreatedBy" && f.Fid.HasValue);
                if (createdByField != null) values[createdByField.Fid!.Value] = StepActingUserId;

                IReadOnlyDictionary<string, object?>? persistedRecord = null;
                if (uow.Transaction is not null)
                {
                    var persistedRows = await recordRepo.GetBulkUpsertRowsByIdsAsync(
                        table, fields, [recordId], uow.Transaction, ct);
                    persistedRows?.TryGetValue(recordId, out persistedRecord);
                }
                // Formula fields are compute-on-read: add their values so {{steps.<create>.fid_N}}
                // (and the record-added event published below) carry them.
                if (persistedRecord is not null)
                {
                    var createdComputed = await ProjectComputedAsync(table, fields, [persistedRecord], ct, inWriteTransaction: true);
                    if (createdComputed != null) persistedRecord = MergeComputed(persistedRecord, createdComputed[0]);
                }
                LoopBatchProfile.Phase("read-back+computed", ref phaseMark);
                var output = BuildCreatedRecordOutput(recordPublicId, recordId, fields, values, persistedRecord);
                output[QuickbaseMappedText.OutputKey] = asMapped;
                // Publish the same complete snapshot exposed by this step, including persisted
                // defaults and explicit nulls. Submitted mappings alone omit valid fields and
                // make a downstream callable reference fail depending on the created record.
                var triggerValues = fields.Where(field => field.Fid.HasValue)
                    .ToDictionary(field => (long)field.Fid!.Value, field => output[$"fid_{field.Fid!.Value}"]);
                LoopBatchProfile.Phase("build-output", ref phaseMark);
                await triggerInterceptor.InterceptAsync(table, fields, recordPublicId, triggerValues, "record-added", ct);
                LoopBatchProfile.Phase("triggers", ref phaseMark);
                BlankFieldsNotMapped(output, fields, mappedFids);
                var outputJson = JsonSerializer.Serialize(output);

                await idempotencyRepo.InsertAsync(new PipelineStepIdempotencyLog
                {
                    MessageId = messageGuid,
                    StepPublicId = step.PublicId,
                    ExecutionPathHash = executionPathHash,
                    ExecutionPath = executionPath,
                    OutputJson = outputJson
                }, uow.Transaction, ct);

                LoopBatchProfile.Phase("receipt-insert", ref phaseMark);
                await uow.CommitAsync(ct);
                LoopBatchProfile.Phase("commit", ref phaseMark);

                // D06: Publish search index update only after transaction commit
                if (searchIndexMessage != null && CurrentStepServices.GetService<IMessagePublisher>() is { } searchPublisher)
                {
                    _ = searchPublisher.PublishAsync(searchIndexMessage, CancellationToken.None).ContinueWith(
                        t => _logger.LogWarning("Create Record step {StepId}: could not queue search index update: {Error}", step.Id, t.Exception?.GetBaseException().Message),
                        TaskContinuationOptions.OnlyOnFaulted);
                }

                return outputJson;
            }
            catch (Exception ex) when (IsUniqueConstraintViolation(ex))
            {
                _logger.LogWarning(ex, "Create Record step {StepId} encountered unique constraint violation. Handling idempotency replay.", step.Id);
                await uow.RollbackAsync(CancellationToken.None);
                var winningOutput = await idempotencyRepo.GetByExecutionKeyAsync(messageGuid, step.PublicId, executionPathHash, null, ct);
                if (winningOutput != null) return winningOutput;
                throw;
            }
            catch (ValidationException ex)
            {
                // The record broke a Required / Unique / format rule: its own data is at fault, not the system.
                _logger.LogWarning("Create Record step {StepId} rejected the record: {Message}", step.Id, ex.Message);
                await uow.RollbackAsync(CancellationToken.None);
                var asQuickbase = QuickbaseRecordValue.AsQuickbaseUnique(ex, fields);
                if (asQuickbase != null) throw asQuickbase;
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Create Record step {StepId} failed.", step.Id);
                await uow.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        else if (subtype == "update-record")
        {
            var config = JsonSerializer.Deserialize<UpdateRecordStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (config == null || string.IsNullOrWhiteSpace(config.TableId))
                throw new InvalidOperationException("Update record step configuration is invalid or missing tableId.");

            var resolvedRecordIdStr = EvaluateTokens(config.TargetRecordId, payloadJson, executionPath, allSteps);
            // As in Quickbase: the step it acts on found no record (a Look Up with nothing found), so there is no target.
            if (string.IsNullOrWhiteSpace(resolvedRecordIdStr) && !PipelineRecordSource.IsRecordId(step.ConfigJson))
                throw new InvalidOperationException("Validation error: This step requires a target, but the supplied one is an empty object");
            Guid recordPublicId;
            if (PipelineRecordSource.IsRecordId(step.ConfigJson))
            {
                // "Record ID" mode: the step names the record by its Record ID (or PublicId) in its own table.
                var (idTable, idFields) = await GetRecordStepMetadataAsync(tableRepo, fieldRepo, Guid.Parse(config.TableId), ct);
                recordPublicId = await PipelineRecordSource.ResolveAsync(resolvedRecordIdStr, idTable, idFields, recordRepo, ct);
            }
            else if (!Guid.TryParse(resolvedRecordIdStr, out recordPublicId))
                throw new InvalidOperationException($"Failed to resolve target record public ID from: '{config.TargetRecordId}'");

            var tableGuid = Guid.Parse(config.TableId);
            var (table, fields) = await GetRecordStepMetadataAsync(tableRepo, fieldRepo, tableGuid, ct);

            var appZone = await AppZoneOfAsync(table, ct);
            var values = new Dictionary<long, object?>();
            var resolvedMappings = new Dictionary<string, object?>();
            var addressParts = new PipelineAddressMappings();
            var asMapped = new Dictionary<string, string>();
            if (config.FieldMappings != null)
            {
                foreach (var mapping in config.FieldMappings)
                {
                    if (string.IsNullOrWhiteSpace(mapping.Field)) continue;
                    if (await TryCollectAddressPartAsync(mapping, fields, addressParts, resolvedMappings, payloadJson, executionPath, allSteps, fieldRepo, tableRepo, ct)) continue;

                    var field = ResolvePipelineField(mapping.Field, fields);

                    if (field.Fid.HasValue)
                    {
                        var resolvedValStr = EvaluateTokens(await RenderUserTokensForTextAsync(mapping.Value, field, payloadJson, executionPath, allSteps, fieldRepo, tableRepo, ct), payloadJson, executionPath, allSteps);
                        if (string.IsNullOrWhiteSpace(resolvedValStr))
                        {
                            // powerflowextraRd: a blank token still leaves the field as it is, but a formula that
                            // evaluates to empty (Quickbase {{CLEAR}} imports as the formula "") clears the field.
                            if (!PipelineFormulaValue.IsFormula(mapping.Value)) continue;
                            values[field.Fid.Value] = null;
                            resolvedMappings[mapping.Field] = null;
                            continue;
                        }
                        var parsedVal = ParseRecordMappingValueInZone(resolvedValStr, field, mapping.Value, mapping.FormatString, appZone);
                        values[field.Fid.Value] = parsedVal;
                        resolvedMappings[mapping.Field] = parsedVal;
                        if (QuickbaseMappedText.For(field, resolvedValStr) is { } mappedText) asMapped[$"fid_{field.Fid.Value}"] = mappedText;
                    }
                }
            }
            // Writing one part of an address keeps the record's other parts: they are read before the merge.
            if (addressParts.HasParts)
                addressParts.ApplyTo(values, await CurrentAddressValuesAsync(recordRepo, table, fields, recordPublicId, addressParts.Fids.Where(fid => !values.ContainsKey(fid)), ct));

            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                TableId = config.TableId,
                TargetRecordId = PipelineRecordSource.IsRecordId(step.ConfigJson) ? recordPublicId.ToString() : resolvedRecordIdStr,
                FieldMappings = resolvedMappings,
                Metadata = BuildAuditFieldMetadata(table, fields)
            });

            // Row-level rules (own-records scope, role record filter) and field-level write access.
            await EnforceRecordAccessAsync(recordRepo, table, fields, recordPublicId, PipelineRecordAccessKind.Modify,
                values.Keys.Select(fid => fields.FirstOrDefault(f => f.Fid == (int)fid)).OfType<AppField>().ToList(), ct);

            PowerBase.Application.Common.Models.SearchIndexMessage? searchIndexMessage = null;
            await uow.BeginAsync(ct);
            try
            {
                var cachedOutput = await idempotencyRepo.GetByExecutionKeyAsync(messageGuid, step.PublicId, executionPathHash, uow.Transaction, ct);
                if (!string.IsNullOrEmpty(cachedOutput))
                {
                    await uow.CommitAsync(ct);
                    return cachedOutput;
                }

                await PipelineReferenceTargets.EnsureAvailableAsync(fields, values, tableRepo, ct);
                var searchPub = CurrentStepServices.GetService<IMessagePublisher>();
                var persisted = await recordWriteService.ApplyAsync(
                    table, fields, recordPublicId, values, AuditActions.Updated, "Record updated via PowerFlow action step", ct, uow.Transaction,
                    onIndexMessageCreated: searchPub != null ? msg => searchIndexMessage = msg : null);
                var output = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["UpdatedRecordPublicId"] = recordPublicId.ToString(),
                    ["RecordPublicId"] = recordPublicId.ToString(),
                    ["PublicId"] = recordPublicId.ToString(),
                    ["FieldCount"] = persisted.Count
                };
                foreach (var fieldValue in persisted)
                    output[$"fid_{fieldValue.Key}"] = fieldValue.Value;
                // Formula fields are compute-on-read: read the updated row back in this
                // transaction so {{steps.<update>.fid_N}} also exposes their current values.
                if (uow.Transaction is not null)
                {
                    var updatedId = await recordRepo.GetActiveRecordIdByPublicIdAsync(table, recordPublicId, uow.Transaction, ct);
                    output["Id"] = updatedId;
                    output["fid_3"] = updatedId;
                    var updatedRows = await recordRepo.GetBulkUpsertRowsByIdsAsync(table, fields, [updatedId], uow.Transaction, ct);
                    if (updatedRows.TryGetValue(updatedId, out var updatedRow))
                    {
                        var updatedComputed = await ProjectComputedAsync(table, fields, [updatedRow], ct, inWriteTransaction: true);
                        if (updatedComputed != null)
                            foreach (var computedValue in updatedComputed[0])
                                output[$"fid_{computedValue.Key}"] = computedValue.Value;
                    }
                }
                // As Create Record: a field reads as the value the step was given (see QuickbaseMappedText).
                output[QuickbaseMappedText.OutputKey] = asMapped;
                var outputJson = JsonSerializer.Serialize(output);

                await idempotencyRepo.InsertAsync(new PipelineStepIdempotencyLog
                {
                    MessageId = messageGuid,
                    StepPublicId = step.PublicId,
                    ExecutionPathHash = executionPathHash,
                    ExecutionPath = executionPath,
                    OutputJson = outputJson
                }, uow.Transaction, ct);

                await uow.CommitAsync(ct);

                // D06: Publish search index update only after transaction commit
                if (searchIndexMessage != null && CurrentStepServices.GetService<IMessagePublisher>() is { } searchPublisher)
                {
                    _ = searchPublisher.PublishAsync(searchIndexMessage, CancellationToken.None).ContinueWith(
                        t => _logger.LogWarning("Update Record step {StepId}: could not queue search index update: {Error}", step.Id, t.Exception?.GetBaseException().Message),
                        TaskContinuationOptions.OnlyOnFaulted);
                }

                return outputJson;
            }
            catch (Exception ex) when (IsUniqueConstraintViolation(ex))
            {
                await uow.RollbackAsync(CancellationToken.None);
                var winningOutput = await idempotencyRepo.GetByExecutionKeyAsync(messageGuid, step.PublicId, executionPathHash, null, ct);
                if (winningOutput != null) return winningOutput;
                throw;
            }
            catch (ValidationException ex) when (QuickbaseRecordValue.AsQuickbaseUnique(ex, fields) is { } asQuickbase)
            {
                await uow.RollbackAsync(CancellationToken.None);
                throw asQuickbase;
            }
            catch
            {
                await uow.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        else if (subtype == "delete-record")
        {
            var config = JsonSerializer.Deserialize<DeleteRecordStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (config == null || string.IsNullOrWhiteSpace(config.TableId) || string.IsNullOrWhiteSpace(config.TargetRecordId))
                throw new InvalidOperationException("Delete record step configuration is invalid or missing tableId/targetRecordId.");

            var resolvedRecordIdStr = EvaluateTokens(config.TargetRecordId, payloadJson, executionPath, allSteps);
            // As in Quickbase: the step it acts on found no record (a Look Up with nothing found), so there is no target.
            if (string.IsNullOrWhiteSpace(resolvedRecordIdStr) && !PipelineRecordSource.IsRecordId(step.ConfigJson))
                throw new InvalidOperationException("Validation error: This step requires a target, but the supplied one is an empty object");
            Guid recordPublicId;
            if (PipelineRecordSource.IsRecordId(step.ConfigJson))
            {
                // "Record ID" mode: the step names the record by its Record ID (or PublicId) in its own table.
                stepRun.InputContext = SerializeAndSanitizeAudit(new { TableId = config.TableId, TargetRecordId = resolvedRecordIdStr });
                var (idTable, idFields) = await GetRecordStepMetadataAsync(tableRepo, fieldRepo, Guid.Parse(config.TableId), ct);
                recordPublicId = await PipelineRecordSource.ResolveAsync(resolvedRecordIdStr, idTable, idFields, recordRepo, ct);
            }
            else if (!Guid.TryParse(resolvedRecordIdStr, out recordPublicId))
                throw new InvalidOperationException($"Failed to resolve target record public ID from: '{config.TargetRecordId}'");

            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                TableId = config.TableId,
                TargetRecordId = PipelineRecordSource.IsRecordId(step.ConfigJson) ? recordPublicId.ToString() : resolvedRecordIdStr
            });

            var tableGuid = Guid.Parse(config.TableId);
            var (table, fields) = await GetRecordStepMetadataAsync(tableRepo, fieldRepo, tableGuid, ct);

            await EnforceRecordAccessAsync(recordRepo, table, fields, recordPublicId, PipelineRecordAccessKind.Delete, null, ct);

            var oldRecord = await recordRepo.GetByPublicIdAsync(table, fields, recordPublicId, ct: ct);
            var oldValuesDict = new Dictionary<long, object?>();
            foreach (var field in fields)
            {
                if (field.Fid.HasValue)
                {
                    var colKey = PowerBase.Domain.Constants.PhysicalNaming.GetPhysicalColumnName(field);
                    if (oldRecord.TryGetValue(colKey, out var val))
                    {
                        oldValuesDict[field.Fid.Value] = val;
                    }
                }
            }

            PowerBase.Application.Common.Models.SearchIndexMessage? searchIndexMessage = null;
            await uow.BeginAsync(ct);
            try
            {
                var cachedOutput = await idempotencyRepo.GetByExecutionKeyAsync(messageGuid, step.PublicId, executionPathHash, uow.Transaction, ct);
                if (!string.IsNullOrEmpty(cachedOutput))
                {
                    await uow.CommitAsync(ct);
                    return cachedOutput;
                }

                await triggerInterceptor.InterceptAsync(table, fields, recordPublicId, oldValuesDict, "record-deleted", ct);
                var searchPub = CurrentStepServices.GetService<IMessagePublisher>();
                await recordRepo.DeleteAsync(table, recordPublicId, uow.Transaction, ct, searchPub != null ? msg => searchIndexMessage = msg : null);

                var deletedValues = oldValuesDict.ToDictionary(kv => $"fid_{kv.Key}", kv => kv.Value);
                long? deletedRecordId = oldValuesDict.TryGetValue(3, out var ridVal) && ridVal != null && long.TryParse(ridVal.ToString(), out var ridParsed)
                    ? ridParsed
                    : oldRecord.TryGetValue("Id", out var idVal) && idVal != null && long.TryParse(idVal.ToString(), out var idParsed) ? idParsed : null;
                var outputJson = JsonSerializer.Serialize(new {
                    DeletedRecordPublicId = recordPublicId.ToString(),
                    DeletedRecordId = deletedRecordId,
                    DeletedRecordName = PipelineRecordDisplayName.Resolve(table, fields, deletedValues, recordPublicId.ToString())
                });

                await idempotencyRepo.InsertAsync(new PipelineStepIdempotencyLog
                {
                    MessageId = messageGuid,
                    StepPublicId = step.PublicId,
                    ExecutionPathHash = executionPathHash,
                    ExecutionPath = executionPath,
                    OutputJson = outputJson
                }, uow.Transaction, ct);

                await uow.CommitAsync(ct);

                // D06: Publish search index update only after transaction commit
                if (searchIndexMessage != null && CurrentStepServices.GetService<IMessagePublisher>() is { } searchPublisher)
                {
                    _ = searchPublisher.PublishAsync(searchIndexMessage, CancellationToken.None).ContinueWith(
                        t => _logger.LogWarning("Delete Record step {StepId}: could not queue search index update: {Error}", step.Id, t.Exception?.GetBaseException().Message),
                        TaskContinuationOptions.OnlyOnFaulted);
                }

                return outputJson;
            }
            catch (Exception ex) when (IsUniqueConstraintViolation(ex))
            {
                await uow.RollbackAsync(CancellationToken.None);
                var winningOutput = await idempotencyRepo.GetByExecutionKeyAsync(messageGuid, step.PublicId, executionPathHash, null, ct);
                if (winningOutput != null) return winningOutput;
                throw;
            }
            catch
            {
                await uow.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        else if (subtype == "stop")
        {
            var config = JsonSerializer.Deserialize<StopStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var reason = EvaluateTokens(config?.Reason, payloadJson, executionPath, allSteps);

            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                Reason = reason
            });

            throw new PipelineStopExecutionException(string.IsNullOrWhiteSpace(reason) ? "Execution halted by PowerFlow stop action." : reason);
        }
        else if (string.Equals(step.Type, "condition", StringComparison.OrdinalIgnoreCase) || string.Equals(step.Subtype, "condition", StringComparison.OrdinalIgnoreCase))
        {
            var config = JsonSerializer.Deserialize<ConditionStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            
            bool isMatched = false;
            var resolvedAuditRules = new List<object>();

            var activeGroups = config?.RuleGroups?.Where(g => !IsGroupCompletelyBlank(g)).ToList();
            if (activeGroups == null || !activeGroups.Any())
            {
                if (!string.IsNullOrWhiteSpace(config?.LeftOperand))
                {
                    var left = EvaluateTokens(config.LeftOperand, payloadJson, executionPath, allSteps);
                    var right = EvaluateTokens(config.RightOperand, payloadJson, executionPath, allSteps);
                    var op = config.Operator ?? "equals";
                    var typeCategory = await ResolveRuleTypeCategoryAsync(config.LeftOperand, payloadJson, allSteps, fieldRepo, tableRepo, ct);
                    isMatched = await EvaluateConditionRuleAsync(config.LeftOperand, left, op, right, typeCategory, payloadJson, allSteps, fieldRepo, tableRepo, ct);
                    _logger.LogInformation("Condition step {StepId} resolved Left: '{Left}', Operator: '{Op}', Right: '{Right}'. Result: {Result}", step.Id, left, op, right, isMatched);

                    stepRun.InputContext = SerializeAndSanitizeAudit(new {
                        LeftOperand = config.LeftOperand,
                        LeftResolved = left,
                        Operator = op,
                        RightOperand = config.RightOperand,
                        RightResolved = right,
                        TypeCategory = typeCategory,
                        Matched = isMatched
                    });
                }
                else
                {
                    // Fail closed: no rule groups or all blank groups evaluate to false
                    isMatched = false;
                    _logger.LogInformation("Condition step {StepId} failed closed due to empty rule groups. Result: false", step.Id);
                    stepRun.InputContext = SerializeAndSanitizeAudit(new {
                        RuleGroups = new object[0],
                        Matched = false,
                        Reason = "No active condition rule groups configured"
                    });
                }
            }
            else
            {
                isMatched = await EvaluateConditionRuleGroupsAsync(activeGroups, payloadJson, executionPath, fieldRepo, tableRepo, allSteps, resolvedAuditRules, ct);
                _logger.LogInformation("Condition step {StepId} resolved via recursive ruleGroups evaluation. Result: {Result}", step.Id, isMatched);

                stepRun.InputContext = SerializeAndSanitizeAudit(new {
                    RuleGroups = activeGroups.Select(g => new {
                        g.LogicalOp,
                        Rules = g.Rules?.Select(r => new {
                            r.Type,
                            Left = r.Left,
                            LeftResolved = EvaluateTokens(r.Left, payloadJson, executionPath, allSteps),
                            Op = r.Op,
                            Right = r.Right,
                            RightResolved = EvaluateTokens(r.Right, payloadJson, executionPath, allSteps)
                        })
                    }),
                    ResolvedRules = resolvedAuditRules,
                    Matched = isMatched
                });
            }

            var branch = isMatched ? "children" : "elsechildren";
            var conditionOutput = JsonSerializer.Serialize(new { Matched = isMatched, EvaluatedBranch = branch });
            try
            {
                await ExecuteSiblingStepsAsync(runId, allSteps, step.Id, branch, contextDict, stepsDict, snapshots, $"{executionPath}/{branch}", ct);
            }
            catch (Exception branchEx)
            {
                // The condition itself was evaluated: a step inside the branch failed and has its own Failed entry.
                // The history shows the condition as it ran (matched / branch), as Quickbase does, not as failed.
                branchEx.Data[BranchOutputKey(step.Id)] = conditionOutput;
                throw;
            }

            return conditionOutput;
        }
        else if (subtype == "handle-errors")
        {
            var config = JsonSerializer.Deserialize<HandleErrorsStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var fallbackAction = (config?.FallbackAction?.ToLowerInvariant() == "ignore") ? "ignore" : "handle";

            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                FallbackAction = fallbackAction
            });

            _logger.LogInformation("Handle Errors step {StepId} started monitoring. Mode: {FallbackAction}", step.Id, fallbackAction);

            bool monitoredSuccess = false;
            Exception? caughtException = null;

            try
            {
                await ExecuteSiblingStepsAsync(runId, allSteps, step.Id, "children", contextDict, stepsDict, snapshots, $"{executionPath}/monitored", ct);
                monitoredSuccess = true;
            }
            catch (Exception ex)
            {
                if (!IsCatchablePipelineStepError(ex))
                {
                    throw;
                }
                caughtException = ex;
                monitoredSuccess = false;
            }

            if (monitoredSuccess)
            {
                if (fallbackAction == "handle")
                {
                    await ExecuteSiblingStepsAsync(runId, allSteps, step.Id, "successchildren", contextDict, stepsDict, snapshots, $"{executionPath}/on_success", ct);
                }
                return JsonSerializer.Serialize(new { Handled = false, Status = "Success" });
            }
            else
            {
                if (fallbackAction == "ignore")
                {
                    _logger.LogWarning("Monitored step in Handle Errors step {StepId} failed with error '{ErrorMessage}'. Fallback action is Ignore; resuming pipeline.", step.Id, caughtException?.Message);
                    return JsonSerializer.Serialize(new { Handled = true, FallbackAction = "ignore", ErrorMessage = caughtException?.Message });
                }

                var failedSnap = snapshots.LastOrDefault(s => s.Status == "Failed");
                var failedRefId = failedSnap?.Step.RefId ?? step.RefId;
                var failedChannel = failedSnap?.Step.Type ?? "powerbase";
                var failedSubtype = failedSnap?.Step.Subtype ?? "action";
                var failedName = failedSnap?.Step.Label ?? "Action Step";
                var sanitizedMsg = SanitizeErrorMessage(caughtException?.Message ?? "Unknown error");

                var currentErrorDict = new Dictionary<string, object?>
                {
                    { "reference_id", failedRefId },
                    { "channel", failedChannel },
                    { "step", failedSubtype },
                    { "name", failedName },
                    { "error_message", sanitizedMsg }
                };

                object? prevStepsError = null;
                object? prevContextError = null;
                bool hadPrevStepsError = stepsDict.TryGetValue("ERROR", out prevStepsError);
                bool hadPrevContextError = contextDict.TryGetValue("ERROR", out prevContextError);

                try
                {
                    stepsDict["ERROR"] = currentErrorDict;
                    contextDict["ERROR"] = currentErrorDict;

                    _logger.LogInformation("Handle Errors step {StepId} executing On Error branch for failed step {FailedRefId}.", step.Id, failedRefId);

                    await ExecuteSiblingStepsAsync(runId, allSteps, step.Id, "errorchildren", contextDict, stepsDict, snapshots, $"{executionPath}/on_error", ct);
                }
                finally
                {
                    if (hadPrevStepsError) stepsDict["ERROR"] = prevStepsError!;
                    else stepsDict.Remove("ERROR");

                    if (hadPrevContextError) contextDict["ERROR"] = prevContextError!;
                    else contextDict.Remove("ERROR");
                }

                return JsonSerializer.Serialize(new { Handled = true, FallbackAction = "handle", FailedStepRefId = failedRefId, ErrorMessage = sanitizedMsg });
            }
        }
        else if (subtype == "loop" || subtype == "for-each")
        {
            var config = JsonSerializer.Deserialize<LoopStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (config == null || string.IsNullOrWhiteSpace(config.LoopOverStepId))
                throw new InvalidOperationException("Loop step configuration is invalid or missing LoopOverStepId.");

            if (_options.EnableLoopBatches)
                return await ExecuteBatchedLoopAsync(step, config, contextDict, allSteps, stepsDict,
                    runId, stepRun, snapshots, executionPath, messageGuid, ct);

            var loopOverStep = allSteps.FirstOrDefault(s => s.RefId == config.LoopOverStepId && s.Type == "trigger" && s.Subtype == "new-bulk-event");
            if (loopOverStep != null)
            {
                if (messageGuid == Guid.Empty)
                    throw new InvalidOperationException("BulkEventId (MessageId) is missing from the execution context.");

                int pageSize = _options.BulkEventPageSize > 0 ? _options.BulkEventPageSize : 500;
                int totalCount = 0;
                if (contextDict.TryGetValue("trigger", out var triggerObj) && triggerObj is Dictionary<string, object> triggerDict && triggerDict.TryGetValue("count", out var countVal))
                {
                    totalCount = Convert.ToInt32(countVal);
                }

                // The loop that checks the records off, or one that reads them all again (see IsPrimaryBulkEventLoop).
                var replayBulk = !IsPrimaryBulkEventLoop(step, allSteps);
                var bulkAfterOrdinal = 0;
                stepRun.InputContext = SerializeAndSanitizeAudit(new {
                    LoopOverStepId = config.LoopOverStepId,
                    IsBulkEvent = true,
                    TotalCount = totalCount,
                    ReadsAllRecords = replayBulk
                });

                _logger.LogInformation("Loop step {StepId} starting bulk event iteration. MessageId: {MessageId}, Total: {TotalCount}.", step.Id, messageGuid, totalCount);

                stepsDict.TryGetValue(step.RefId, out var previousLoopScope);
                int processedCount = 0;
                var failedBulkCount = 0;

                while (true)
                {
                    var pageRecords = replayBulk
                        ? await _pipelineRepo.GetBulkEventRecordsAfterOrdinalAsync(messageGuid, bulkAfterOrdinal, pageSize, ct)
                        : await _pipelineRepo.GetPendingBulkEventRecordsPageAsync(messageGuid, 1, pageSize, ct);
                    if (pageRecords.Count == 0) break;
                    if (replayBulk) bulkAfterOrdinal = pageRecords[^1].Ordinal;

                    foreach (var r in pageRecords)
                    {
                        var recordObj = BuildBulkEventRecord(r);

                        var loopScope = new Dictionary<string, object>
                        {
                            { "item", recordObj },
                            { "index", r.Ordinal - 1 },
                            { "is_first", r.Ordinal == 1 },
                            { "is_last", r.Ordinal == totalCount }
                        };

                        stepsDict[step.RefId] = loopScope;

                        var interrupted = false;
                        try
                        {
                            await ExecuteSiblingStepsAsync(runId, allSteps, step.Id, "children", contextDict, stepsDict, snapshots, $"{executionPath}/loop_index_{r.Ordinal}", ct);
                        }
                        catch (Exception ex)
                        {
                            var carryOn = !IsControlFlowOrInfrastructureException(ex);
                            if (!replayBulk) try
                            {
                                // A record whose own actions failed is marked failed-and-skipped (3) so it is not retried and the
                                // records after it are still processed; an interruption (stop / pause / cancellation / deadlock)
                                // leaves it retryable (2) and ends the attempt, resuming from this item.
                                await _pipelineRepo.MarkBulkEventRecordsProcessedAsync(new List<long> { r.Id }, carryOn ? LoopItemFailedAndSkipped : (byte)2, transaction: null, ct);
                            }
                            catch (Exception markEx)
                            {
                                _logger.LogError(markEx, "Failed to update bulk event record status for record {RecordId}", r.Id);
                            }

                            _logger.LogError(ex, "Iteration failed for Ordinal {Ordinal} in bulk event Loop step {StepId}", r.Ordinal, step.Id);
                            if (!carryOn) throw;
                            interrupted = true;
                            failedBulkCount++;
                        }
                        if (interrupted) continue;

                        // Mark item Processed = 1 (Success) in database using source tenant repository / fresh connection
                        if (!replayBulk) await _pipelineRepo.MarkBulkEventRecordsProcessedAsync(new List<long> { r.Id }, 1, transaction: null, ct);
                        processedCount++;
                    }
                }

                if (previousLoopScope != null)
                {
                    stepsDict[step.RefId] = previousLoopScope;
                }
                else
                {
                    stepsDict.Remove(step.RefId);
                }

                return JsonSerializer.Serialize(new { LoopCompleted = true, IterationCount = processedCount, FailedIterationCount = failedBulkCount, BulkLoop = true });
            }
            else
            {
                stepsDict.TryGetValue(config.LoopOverStepId, out var listObj);
                if (TryGetChunkedSearchHandle(listObj, out var searchWorksetId, out var searchTotal))
                {
                    stepRun.InputContext = SerializeAndSanitizeAudit(new {
                        LoopOverStepId = config.LoopOverStepId, Mode = "ChunkedSearch",
                        WorksetId = searchWorksetId, TotalCount = searchTotal
                    });
                    var processedCount = 0;
                    var failedWorksetCount = 0;
                    stepsDict.TryGetValue(step.RefId, out var chunkedPreviousLoopScope);
                    while (true)
                    {
                        var pageRows = await _pipelineRepo.GetPendingSearchWorksetPageAsync(
                            searchWorksetId, _options.SearchRecordsPageSize, ct);
                        if (pageRows.Count == 0) break;
                        foreach (var row in pageRows)
                        {
                            ct.ThrowIfCancellationRequested();
                            var item = JsonSerializer.Deserialize<Dictionary<string, object?>>(row.AfterValuesJson ?? "{}")
                                ?? new Dictionary<string, object?>();
                            stepsDict[step.RefId] = new Dictionary<string, object>
                            {
                                ["item"] = item,
                                ["index"] = row.Ordinal - 1,
                                ["is_first"] = row.Ordinal == 1,
                                ["is_last"] = row.Ordinal == searchTotal
                            };
                            try
                            {
                                await ExecuteSiblingStepsAsync(runId, allSteps, step.Id, "children", contextDict,
                                    stepsDict, snapshots, $"{executionPath}/search_workset_{row.Ordinal}", ct);
                                await _pipelineRepo.MarkSearchWorksetRecordsProcessedAsync(
                                    searchWorksetId, [row.Id], 1, ct);
                                processedCount++;
                            }
                            catch (Exception ex)
                            {
                                // Same rule as the bulk loop: a failed record is skipped (3), an interruption stays retryable (2).
                                var carryOn = !IsControlFlowOrInfrastructureException(ex);
                                await _pipelineRepo.MarkSearchWorksetRecordsProcessedAsync(
                                    searchWorksetId, [row.Id], carryOn ? LoopItemFailedAndSkipped : (byte)2, ct);
                                if (!carryOn) throw;
                                _logger.LogError(ex, "Iteration failed for Ordinal {Ordinal} in chunked-search Loop step {StepId}", row.Ordinal, step.Id);
                                failedWorksetCount++;
                            }
                        }
                    }
                    if (chunkedPreviousLoopScope != null) stepsDict[step.RefId] = chunkedPreviousLoopScope;
                    else stepsDict.Remove(step.RefId);
                    return JsonSerializer.Serialize(new {
                        LoopCompleted = true, IterationCount = searchTotal,
                        ProcessedThisAttempt = processedCount, FailedIterationCount = failedWorksetCount, TotalCount = searchTotal, ChunkedSearch = true
                    });
                }
                var items = GetLoopCollection(listObj);
                var itemsList = items?.ToList() ?? new List<object>();

                stepRun.InputContext = SerializeAndSanitizeAudit(new {
                    LoopOverStepId = config.LoopOverStepId,
                    ItemCount = itemsList.Count
                });

                _logger.LogInformation("Loop step {StepId} starting iteration. Total items to loop: {Count}.", step.Id, itemsList.Count);

                int index = 0;
                int count = itemsList.Count;
                int failedCount = 0;
                Exception? firstIterationError = null;

                stepsDict.TryGetValue(step.RefId, out var previousLoopScope);

                foreach (var item in itemsList)
                {
                    _logger.LogInformation("Loop step {StepId} iteration {Index} started.", step.Id, index);
                    var loopScope = new Dictionary<string, object>
                    {
                        { "item", item },
                        { "index", index },
                        { "is_first", index == 0 },
                        { "is_last", index == count - 1 }
                    };

                    stepsDict[step.RefId] = loopScope;

                    try
                    {
                        await ExecuteSiblingStepsAsync(runId, allSteps, step.Id, "children", contextDict, stepsDict, snapshots, $"{executionPath}/loop_index_{index}", ct);
                    }
                    catch (Exception ex)
                    {
                        if (IsControlFlowOrInfrastructureException(ex))
                        {
                            throw;
                        }
                        failedCount++;
                        firstIterationError ??= ex;
                        _logger.LogWarning(ex, "Iteration {Index} failed in Loop step {StepId}. Continuing remaining items; the loop will be marked failed.", index, step.Id);
                    }

                    _logger.LogInformation("Loop step {StepId} iteration {Index} completed.", step.Id, index);
                    index++;
                }

                if (previousLoopScope != null)
                {
                    stepsDict[step.RefId] = previousLoopScope;
                }
                else
                {
                    stepsDict.Remove(step.RefId);
                }

                if (failedCount > 0)
                {
                    //throw new InvalidOperationException($"Loop step '{step.RefId}' failed in {failedCount} of {count} iterations. First error: {firstIterationError?.Message}", firstIterationError);
                    _logger.LogWarning("Loop step '{StepRefId}' completed with {FailedCount} of {TotalCount} failed iterations.", step.RefId, failedCount, count);
                }

                return JsonSerializer.Serialize(new { LoopCompleted = true, IterationCount = count, FailedIterationCount = failedCount });
            }
        }
        else if (subtype == "send-email" || subtype == "send-email-outlook" || subtype == "send an email")
        {
            var config = JsonSerializer.Deserialize<SendEmailStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            config?.Normalize();
            if (config == null || string.IsNullOrWhiteSpace(config.ToAddresses))
                throw new InvalidOperationException("Send email step configuration is invalid or missing ToAddresses.");

            var resolvedTo = EvaluateTokens(config.ToAddresses, payloadJson, executionPath, allSteps);
            var resolvedSubject = EvaluateTokens(config.Subject, payloadJson, executionPath, allSteps);
            var resolvedBody = EvaluateTokens(config.Body, payloadJson, executionPath, allSteps);
            var resolvedCc = EvaluateTokens(config.CcAddresses, payloadJson, executionPath, allSteps);
            var resolvedBcc = EvaluateTokens(config.BccAddresses, payloadJson, executionPath, allSteps);
            var resolvedFrom = EvaluateTokens(config.FromAddress, payloadJson, executionPath, allSteps);

            List<string>? resolvedAttachments = null;
            if (config.Attachments != null && config.Attachments.Count > 0)
            {
                resolvedAttachments = new List<string>();
                foreach (var path in config.Attachments)
                {
                    var resolvedPath = EvaluateTokens(path, payloadJson, executionPath, allSteps);
                    if (!string.IsNullOrWhiteSpace(resolvedPath))
                    {
                        resolvedAttachments.Add(resolvedPath);
                    }
                }
            }

            var urlAttachments = config.ResolveUrlAttachments(value => EvaluateTokens(value, payloadJson, executionPath, allSteps));
            var storedAttachments = config.ResolveStoredAttachments(value => EvaluateTokens(value, payloadJson, executionPath, allSteps));
            var contentAttachments = new List<PipelineEmailContentAttachment>();
            var sendsViaOutlook = subtype == "send-email-outlook" && config.OutlookConnectionGuid.HasValue;
            var maxAttachmentBytes = sendsViaOutlook ? PipelineEmailLimits.OUTLOOK_MAX_ATTACHMENT_BYTES : PipelineEmailLimits.SMTP_MAX_ATTACHMENT_BYTES;
            if (storedAttachments.Count > 0)
            {
                if (fileStorageService is not IFileStorageReadService readableStorage)
                    throw new InvalidOperationException("The configured file storage provider cannot read email attachments.");
                long totalBytes = 0;
                foreach (var attachment in storedAttachments)
                {
                    await using var stream = await readableStorage.OpenReadAsync(attachment.Path, ct);
                    using var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer, ct);
                    totalBytes += buffer.Length;
                    if (totalBytes > maxAttachmentBytes)
                        throw new InvalidOperationException(PipelineEmailLimits.TooLargeMessage(maxAttachmentBytes));
                    contentAttachments.Add(new PipelineEmailContentAttachment(
                        string.IsNullOrWhiteSpace(attachment.Name) ? "attachment" : Path.GetFileName(attachment.Name),
                        attachment.ContentType, buffer.ToArray()));
                }
            }

            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                To = resolvedTo,
                Subject = resolvedSubject,
                Cc = resolvedCc,
                Bcc = resolvedBcc,
                From = resolvedFrom,
                Body = resolvedBody,
                Attachments = resolvedAttachments,
                UrlAttachmentCount = urlAttachments.Count,
                StoredAttachmentCount = contentAttachments.Count
            });

            var emailMessage = new PipelineEmailMessage(
                resolvedTo, resolvedSubject, resolvedBody, resolvedCc, resolvedBcc, resolvedFrom,
                EvaluateTokens(config.SharedMailbox, payloadJson, executionPath, allSteps),
                EvaluateTokens(config.ContentType ?? "HTML", payloadJson, executionPath, allSteps),
                EvaluateTokens(config.Importance ?? "Normal", payloadJson, executionPath, allSteps),
                EvaluateTokens(config.SaveToSentItems ?? "Yes", payloadJson, executionPath, allSteps),
                resolvedAttachments, urlAttachments, contentAttachments, RequireContent: subtype == "send-email-outlook",
                MaxAttachmentBytes: maxAttachmentBytes);

            if (sendsViaOutlook && config.OutlookConnectionGuid is Guid outlookConnectionId)
            {
                // Quickbase parity: send through the Microsoft Outlook account selected on the step.
                var owner = contextDict.GetValueOrDefault("_CreatedBy") is long ownerId ? ownerId : _queryContext.UserId;
                var outlook = _serviceProvider.GetService(typeof(PowerBase.Application.Pipelines.Outlook.IOutlookConnectionService)) as PowerBase.Application.Pipelines.Outlook.IOutlookConnectionService
                    ?? throw new InvalidOperationException("Microsoft Outlook sending is not available on this server.");
                await outlook.SendAsync(outlookConnectionId, owner, emailMessage, ct);
                return JsonSerializer.Serialize(new { SentTo = resolvedTo, Subject = resolvedSubject, SentVia = "Microsoft Outlook" });
            }

            // Steps without a selected Outlook account (legacy steps, plain "send-email") keep the platform SMTP path.
            await _emailService.SendPipelineEmailAsync(emailMessage, ct);

            return JsonSerializer.Serialize(new { SentTo = resolvedTo, Subject = resolvedSubject });
        }
        else if (subtype == "make-request")
        {
            return await ExecuteMakeRequestAsync(step, payloadJson, allSteps, contextDict, executionPath, stepRun, _serviceProvider, ct);
        }
        else if (subtype == "prepare-bulk-upsert")
        {
            var config = JsonSerializer.Deserialize<PrepareBulkUpsertConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var tableIdentifier = config?.GetTableIdentifier();
            var mergeKeyIdentifier = config?.GetMergeKeyIdentifier();

            if (string.IsNullOrWhiteSpace(tableIdentifier))
                throw new InvalidOperationException("Prepare bulk upsert step configuration is invalid or missing table.");

            if (string.IsNullOrWhiteSpace(mergeKeyIdentifier))
                mergeKeyIdentifier = "3";

            AppTable? table = null;
            if (Guid.TryParse(tableIdentifier, out var tableGuid))
            {
                table = await tableRepo.GetByPublicIdAsync(tableGuid, ct);
            }
            else if (long.TryParse(tableIdentifier, out var tableId))
            {
                table = await tableRepo.GetByIdAsync(tableId, ct);
            }
            else if (Guid.TryParse(tableIdentifier.Trim('"'), out var strippedGuid))
            {
                table = await tableRepo.GetByPublicIdAsync(strippedGuid, ct);
            }

            if (table == null)
                throw new InvalidOperationException($"Failed to resolve table: '{tableIdentifier}'");

            var fields = await fieldRepo.ListByTableAsync(table.Id, ct);
            var mergeField = ResolveBulkUpsertField(mergeKeyIdentifier, fields);

            if (mergeField == null || !mergeField.Fid.HasValue)
            {
                if (mergeKeyIdentifier == "3" || mergeKeyIdentifier.Equals("fid_3", StringComparison.OrdinalIgnoreCase) ||
                    mergeKeyIdentifier.Equals("Record ID", StringComparison.OrdinalIgnoreCase) ||
                    mergeKeyIdentifier.Equals("Record ID#", StringComparison.OrdinalIgnoreCase) ||
                    mergeKeyIdentifier.Equals("Id", StringComparison.OrdinalIgnoreCase))
                {
                    mergeField = fields.FirstOrDefault(f => f.Fid == 3) ?? new AppField { Fid = 3, Name = "Record ID#", TypeCode = "RecordId", IsSystem = true, PhysicalColumnName = "Id" };
                }
                else
                {
                    throw new InvalidOperationException($"Failed to resolve merge key field: '{mergeKeyIdentifier}'");
                }
            }

            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                TableLabel = table.PublicId.ToString(),
                MergeKeyFid = mergeField.Fid.HasValue ? $"fid_{mergeField.Fid.Value}" : mergeKeyIdentifier,
                Metadata = BuildAuditFieldMetadata(table, fields)
            });

            var session = new BulkUpsertSession
            {
                TableLabel = table.PublicId.ToString(),
                MergeKeyFid = mergeField.Fid.HasValue ? $"fid_{mergeField.Fid.Value}" : mergeKeyIdentifier,
                Table = table,
                Fields = fields,
                MergeField = mergeField,
                // A selected part of an Address (fid_N.city) is kept apart: a row writes that part, not the whole address.
                SelectedFieldFids = config?.Fields?.Where(f => !PipelineAddressMappings.IsPartReference(f))
                    .Select(f => ResolveBulkUpsertField(f, fields).Fid).Where(f => f.HasValue).Select(f => (long)f!.Value).ToHashSet(),
                SelectedAddressParts = PipelineAddressMappings.SelectedParts(config?.Fields, fields),
                Rows = new List<Dictionary<long, object?>>()
            };

            var sessions = GetOrCreateBulkUpsertSessions(contextDict);
            sessions[step.RefId] = session;
            if (step.Id > 0) sessions[step.Id.ToString()] = session;
            if (step.PublicId != Guid.Empty) sessions[step.PublicId.ToString()] = session;

            return JsonSerializer.Serialize(new { SessionId = step.RefId, Status = "Prepared" });
        }
        else if (subtype == "add-bulk-upsert-row")
        {
            var config = JsonSerializer.Deserialize<AddBulkUpsertRowConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var parentRefId = config?.GetParentRefId()?.Replace("steps.", "");
            if (string.IsNullOrWhiteSpace(parentRefId))
                throw new InvalidOperationException("Add bulk upsert row step configuration is invalid or missing ParentUpsertStepRefId.");

            var sessions = GetOrCreateBulkUpsertSessions(contextDict);
            BulkUpsertSession? parentSession = null;
            var parentStep = allSteps?.FirstOrDefault(s => s.RefId == parentRefId || s.Id.ToString() == parentRefId || s.PublicId.ToString() == parentRefId);

            if (!sessions.TryGetValue(parentRefId, out parentSession))
            {
                if (parentStep != null && sessions.TryGetValue(parentStep.RefId, out var foundSession))
                {
                    parentSession = foundSession;
                }
            }

            if (parentSession == null)
                throw new InvalidOperationException($"No bulk upsert session found for parent reference: '{parentRefId}'");

            bool isParentPrepare = parentStep != null ? parentStep.Subtype == "prepare-bulk-upsert" : (parentSession.RootSession == null && parentSession.IsCommittable);

            // Zero-query row add: use cached table and fields from parentSession or root
            var root = parentSession.RootSession ?? parentSession;
            var table = root.Table;
            var fields = root.Fields;
            if (table == null || fields == null)
            {
                var tableGuid = Guid.Parse(root.TableLabel);
                table = await tableRepo.GetByPublicIdAsync(tableGuid, ct);
                fields = await fieldRepo.ListByTableAsync(table.Id, ct);
                root.Table = table;
                root.Fields = fields;
            }

            var appZone = await AppZoneOfAsync(table, ct);
            var rowValues = new Dictionary<long, object?>();
            // A selected bulk-import column is present in every row, even when its mapping is blank.
            if (root.SelectedFieldFids != null)
            {
                foreach (var field in fields.Where(f => f.Fid.HasValue && root.SelectedFieldFids.Contains(f.Fid.Value) && !f.IsSystem))
                    rowValues[field.Fid!.Value] = ParseBulkUpsertValueType("", field.TypeCode, field.Settings);
            }

            var resolvedMappings = new Dictionary<string, object?>();
            var addressParts = new PipelineAddressMappings();
            // A selected Address part is present in every row too (blank unless the row maps it).
            if (root.SelectedAddressParts != null)
                foreach (var (addressFid, selectedParts) in root.SelectedAddressParts)
                    if (fields.FirstOrDefault(f => f.Fid == addressFid) is { } addressField)
                        foreach (var part in selectedParts) addressParts.Add(addressField, part, string.Empty);

            // 1. Process FieldMappings if present
            if (config?.FieldMappings != null)
            {
                foreach (var mapping in config.FieldMappings)
                {
                    if (string.IsNullOrWhiteSpace(mapping.Field)) continue;
                    if (await TryCollectAddressPartAsync(mapping, fields, addressParts, resolvedMappings, payloadJson, executionPath, allSteps, fieldRepo, tableRepo, ct)) continue;
                    var field = ResolveBulkUpsertField(mapping.Field, fields);
                    if (field != null && field.Fid.HasValue)
                    {
                        var resolvedValStr = mapping.Value != null ? EvaluateTokens(await RenderUserTokensForTextAsync(mapping.Value, field, payloadJson, executionPath, allSteps, fieldRepo, tableRepo, ct), payloadJson, executionPath, allSteps) : null;
                        var parsedVal = mapping.Value != null ? ParseBulkUpsertValueInZone(resolvedValStr, field.TypeCode, field.Settings, appZone) : null;
                        // A mapped duration is whole milliseconds, as in Create / Update Record (QuickbaseRecordValue); stored in minutes.
                        if (parsedVal is decimal ms && string.Equals(field.TypeCode, "Duration", StringComparison.OrdinalIgnoreCase))
                            parsedVal = decimal.Truncate(ms) / 60000m;
                        rowValues[field.Fid.Value] = parsedVal;
                        resolvedMappings[mapping.Field] = parsedVal;
                    }
                }
            }

            // 2. Process RowValues if present (supports frontend contract)
            if (config?.RowValues != null)
            {
                foreach (var kvp in config.RowValues)
                {
                    if (string.IsNullOrWhiteSpace(kvp.Key)) continue;
                    if (TryCollectBulkAddressPart(kvp.Key, kvp.Value, fields, addressParts, resolvedMappings, payloadJson, executionPath, allSteps)) continue;
                    var field = ResolveBulkUpsertField(kvp.Key, fields);
                    if (field != null && field.Fid.HasValue)
                    {
                        var rawVal = kvp.Value;
                        object? parsedVal;
                        if (rawVal == null)
                        {
                            parsedVal = null;
                        }
                        else if (rawVal is JsonElement el)
                        {
                            if (el.ValueKind == JsonValueKind.Null)
                            {
                                parsedVal = null;
                            }
                            else if (el.ValueKind == JsonValueKind.String)
                            {
                                var resolvedValStr = EvaluateTokens(el.GetString(), payloadJson, executionPath, allSteps);
                                parsedVal = ParseBulkUpsertValueInZone(resolvedValStr, field.TypeCode, field.Settings, appZone);
                            }
                            else
                            {
                                var resolvedValStr = EvaluateTokens(el.GetRawText(), payloadJson, executionPath, allSteps);
                                parsedVal = ParseBulkUpsertValueInZone(resolvedValStr, field.TypeCode, field.Settings, appZone);
                            }
                        }
                        else if (rawVal is string s)
                        {
                            var resolvedValStr = EvaluateTokens(s, payloadJson, executionPath, allSteps);
                            parsedVal = ParseBulkUpsertValueInZone(resolvedValStr, field.TypeCode, field.Settings, appZone);
                        }
                        else
                        {
                            parsedVal = rawVal;
                        }

                        if (field.Fid.Value != 3 || (parsedVal != null && long.TryParse(parsedVal.ToString(), out var checkId) && checkId > 0))
                        {
                            rowValues[field.Fid.Value] = parsedVal;
                            resolvedMappings[kvp.Key] = parsedVal;
                        }
                    }
                }
            }

            // Address parts stay with the row until Commit Upsert knows which record (if any) it updates.
            addressParts.ApplyToBulkRow(rowValues);

            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                ParentUpsertStepRefId = parentRefId,
                BulkRecordSetStepId = parentRefId,
                FieldMappings = resolvedMappings,
                Metadata = BuildAuditFieldMetadata(table, fields)
            });

            if (isParentPrepare)
            {
                // Direct Add Row -> Prepare: contribute to root Prepare collection
                parentSession.Rows.Add(rowValues);

                var node = new BulkUpsertSession
                {
                    TableLabel = root.TableLabel,
                    MergeKeyFid = root.MergeKeyFid,
                    Table = root.Table,
                    Fields = root.Fields,
                    MergeField = root.MergeField,
                    RootSession = root,
                    IsCommittable = false
                };

                sessions[step.RefId] = node;
                if (step.Id > 0) sessions[step.Id.ToString()] = node;
                if (step.PublicId != Guid.Empty) sessions[step.PublicId.ToString()] = node;

                return JsonSerializer.Serialize(new { Status = "RowAdded", RowCount = parentSession.Rows.Count });
            }
            else
            {
                // Add Row -> Add Row (Chaining / Fan-Out): contribute to shared downstream child collection
                var targetCollection = parentSession.DownstreamChildCollection;
                if (targetCollection == null)
                {
                    targetCollection = new BulkUpsertSession
                    {
                        TableLabel = root.TableLabel,
                        MergeKeyFid = root.MergeKeyFid,
                        Table = root.Table,
                        Fields = root.Fields,
                        MergeField = root.MergeField,
                        RootSession = root,
                        IsCommittable = true,
                        Rows = new List<Dictionary<long, object?>>()
                    };
                    parentSession.DownstreamChildCollection = targetCollection;
                }

                targetCollection.Rows.Add(rowValues);

                var node = new BulkUpsertSession
                {
                    TableLabel = root.TableLabel,
                    MergeKeyFid = root.MergeKeyFid,
                    Table = root.Table,
                    Fields = root.Fields,
                    MergeField = root.MergeField,
                    RootSession = root,
                    DownstreamChildCollection = targetCollection,
                    IsCommittable = false
                };

                sessions[step.RefId] = node;
                if (step.Id > 0) sessions[step.Id.ToString()] = node;
                if (step.PublicId != Guid.Empty) sessions[step.PublicId.ToString()] = node;

                return JsonSerializer.Serialize(new { Status = "RowAdded", RowCount = targetCollection.Rows.Count });
            }
        }
        else if (subtype == "commit-upsert")
        {
            var config = JsonSerializer.Deserialize<CommitBulkUpsertConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var parentRefId = config?.GetParentRefId()?.Replace("steps.", "");
            if (string.IsNullOrWhiteSpace(parentRefId))
                throw new InvalidOperationException("Commit bulk upsert step configuration is invalid or missing ParentUpsertStepRefId.");

            stepRun.InputContext = SerializeAndSanitizeAudit(new {
                ParentUpsertStepRefId = parentRefId,
                BulkRecordSetStepId = parentRefId
            });

            var sessions = GetOrCreateBulkUpsertSessions(contextDict);
            BulkUpsertSession? session = null;
            string sessionKey = parentRefId;

            if (sessions.TryGetValue(parentRefId, out session))
            {
                sessionKey = parentRefId;
            }
            else
            {
                var refStep = allSteps?.FirstOrDefault(s => s.RefId == parentRefId || s.Id.ToString() == parentRefId || s.PublicId.ToString() == parentRefId);
                if (refStep != null && sessions.TryGetValue(refStep.RefId, out session))
                {
                    sessionKey = refStep.RefId;
                }
            }

            if (session == null)
                throw new InvalidOperationException($"No bulk upsert session found for parent reference: '{config?.GetParentRefId() ?? parentRefId}'");

            BulkUpsertSession? committableSession = null;
            if (session.DownstreamChildCollection != null)
            {
                committableSession = session.DownstreamChildCollection;
            }
            else if (session.IsCommittable)
            {
                committableSession = session;
            }

            if (committableSession == null)
            {
                // Direct Add Row -> Prepare with no downstream child: commits 0 records
                return JsonSerializer.Serialize(new
                {
                    Status = "Committed",
                    inserted_count = 0,
                    updated_count = 0,
                    unchanged_count = 0,
                    inserted_record_ids = Array.Empty<long>(),
                    updated_record_ids = Array.Empty<long>(),
                    total_rows = 0,
                    total_failed = 0
                });
            }

            session = committableSession;

            var table = session.Table;
            var fields = session.Fields;
            if (table == null || fields == null)
            {
                var tableGuid = Guid.Parse(session.TableLabel);
                table = await tableRepo.GetByPublicIdAsync(tableGuid, ct);
                fields = await fieldRepo.ListByTableAsync(table.Id, ct);
                session.Table = table;
                session.Fields = fields;
            }

            var mergeField = session.MergeField ?? ResolveBulkUpsertField(session.MergeKeyFid, fields);
            if (mergeField == null || !mergeField.Fid.HasValue)
            {
                if (session.MergeKeyFid == "3" || session.MergeKeyFid.Equals("fid_3", StringComparison.OrdinalIgnoreCase) ||
                    session.MergeKeyFid.Equals("Record ID", StringComparison.OrdinalIgnoreCase) ||
                    session.MergeKeyFid.Equals("Record ID#", StringComparison.OrdinalIgnoreCase) ||
                    session.MergeKeyFid.Equals("Id", StringComparison.OrdinalIgnoreCase))
                {
                    mergeField = fields.FirstOrDefault(f => f.Fid == 3) ?? new AppField { Fid = 3, Name = "Record ID#", TypeCode = "Numeric", IsSystem = true, PhysicalColumnName = "Id" };
                }
                else
                {
                    throw new InvalidOperationException($"Failed to resolve merge key field: '{session.MergeKeyFid}'");
                }
            }

            // MANDATORY CONDITION 3: STRICT IN-BATCH DUPLICATE DETECTION (In-Memory, BEFORE DB transaction)
            var seenMergeKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < session.Rows.Count; i++)
            {
                var r = session.Rows[i];
                if (r.TryGetValue(mergeField.Fid.Value, out var mVal) && mVal != null && !string.IsNullOrWhiteSpace(mVal.ToString()))
                {
                    var keyStr = mVal.ToString()!.Trim();
                    if (seenMergeKeys.TryGetValue(keyStr, out var firstIndex))
                    {
                        sessions.Remove(sessionKey);
                        throw new PipelineBulkUpsertException(
                            "DUPLICATE_MERGE_KEY_IN_BATCH",
                            $"Duplicate merge key '{keyStr}' found in batch at row {firstIndex + 1} and row {i + 1}.",
                            rowIndex: i + 1,
                            fieldFid: mergeField.Fid,
                            fieldName: !string.IsNullOrWhiteSpace(mergeField.Label) ? mergeField.Label : mergeField.Name
                        );
                    }
                    seenMergeKeys[keyStr] = i;
                }
            }

            int inserted = 0;
            int updated = 0;
            var createdRecordIds = new List<long>();
            var updatedRecordIds = new List<long>();
            var addedChanges = new List<PipelineRecordChange>();
            var modifiedChanges = new List<PipelineRecordChange>();

            // MANDATORY CONDITION 1: UNIFIED TRANSACTION CONNECTION
            await uow.BeginAsync(ct);
            try
            {
                var cachedOutput = await idempotencyRepo.GetByExecutionKeyAsync(messageGuid, step.PublicId, executionPathHash, uow.Transaction, ct);
                if (!string.IsNullOrEmpty(cachedOutput))
                {
                    await uow.CommitAsync(ct);
                    sessions.Remove(sessionKey);
                    return cachedOutput;
                }

                var isMergeRecordId = (mergeField.IsSystem && string.Equals(mergeField.PhysicalColumnName, "Id", StringComparison.OrdinalIgnoreCase)) ||
                                      (string.Equals(mergeField.TypeCode, "RecordId", StringComparison.OrdinalIgnoreCase));
                var mergeColName = isMergeRecordId ? "Id" : PhysicalNaming.GetPhysicalColumnName(mergeField);

                var candidateRecordIds = new HashSet<long>();
                var candidateMergeKeys = new HashSet<object>();

                foreach (var row in session.Rows)
                {
                    if (row.TryGetValue(3, out var idVal) && idVal != null && !string.IsNullOrWhiteSpace(idVal.ToString()))
                    {
                        if (long.TryParse(idVal.ToString(), out var parsedLongId) && parsedLongId > 0)
                        {
                            candidateRecordIds.Add(parsedLongId);
                        }
                    }

                    if (row.TryGetValue(mergeField.Fid.Value, out var mkVal) && mkVal != null && !string.IsNullOrWhiteSpace(mkVal.ToString()))
                    {
                        if (isMergeRecordId)
                        {
                            if (long.TryParse(mkVal.ToString(), out var parsedLongId) && parsedLongId > 0)
                            {
                                candidateRecordIds.Add(parsedLongId);
                            }
                        }
                        else
                        {
                            candidateMergeKeys.Add(mkVal);
                        }
                    }
                }

                // Set-based / chunked lookup on uow.Transaction with UPDLOCK/HOLDLOCK concurrency hints
                IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>> rowsById = new Dictionary<long, IReadOnlyDictionary<string, object?>>();
                if (candidateRecordIds.Count > 0)
                {
                    rowsById = await recordRepo.GetBulkUpsertRowsByIdsAsync(table, fields, candidateRecordIds.ToList(), uow.Transaction, ct);
                }

                IReadOnlyDictionary<object, IReadOnlyDictionary<string, object?>> rowsByMergeKey = new Dictionary<object, IReadOnlyDictionary<string, object?>>();
                if (candidateMergeKeys.Count > 0 && !isMergeRecordId)
                {
                    rowsByMergeKey = await recordRepo.GetBulkUpsertRowsByColumnValuesAsync(table, fields, mergeColName, candidateMergeKeys.ToList(), uow.Transaction, ct);
                }

                IReadOnlyDictionary<string, object?>? FindByMergeKey(object? mkVal)
                {
                    if (mkVal == null) return null;
                    var mkStr = mkVal.ToString();
                    if (string.IsNullOrWhiteSpace(mkStr)) return null;

                    if (isMergeRecordId)
                    {
                        if (long.TryParse(mkStr, out var parsedLongId) && rowsById.TryGetValue(parsedLongId, out var found))
                        {
                            return found;
                        }
                        return null;
                    }

                    if (rowsByMergeKey.TryGetValue(mkVal, out var directMatch))
                        return directMatch;

                    var trimmed = mkStr.Trim();
                    if (rowsByMergeKey.TryGetValue(trimmed, out var trimmedMatch))
                        return trimmedMatch;

                    return null;
                }

                var writableFids = fields
                    .Where(f => !f.IsSystem && f.Fid.HasValue && !PhysicalNaming.IsComputedTypeCode(f.TypeCode))
                    .Select(f => (long)f.Fid!.Value)
                    .ToHashSet();

                var addedRecords = new List<(Guid PublicId, Dictionary<long, object?> Row, Dictionary<long, object?> ChangeValues)>();
                var searchPub = CurrentStepServices.GetService<IMessagePublisher>();
                var bulkSearchIndexMessages = new List<PowerBase.Application.Common.Models.SearchIndexMessage>();

                // Process each row according to Plan V2 Cases 1–6
                for (int i = 0; i < session.Rows.Count; i++)
                {
                    var row = session.Rows[i];

                    long? suppliedRecordId = null;
                    if (row.TryGetValue(3, out var rIdObj) && rIdObj != null && !string.IsNullOrWhiteSpace(rIdObj.ToString()) && long.TryParse(rIdObj.ToString(), out var rid) && rid > 0)
                    {
                        suppliedRecordId = rid;
                    }

                    object? suppliedMergeKey = null;
                    if (row.TryGetValue(mergeField.Fid.Value, out var mKeyObj) && mKeyObj != null && !string.IsNullOrWhiteSpace(mKeyObj.ToString()))
                    {
                        suppliedMergeKey = mKeyObj;
                    }

                    bool recordIdProvided = suppliedRecordId.HasValue;
                    bool mergeKeyProvided = suppliedMergeKey != null;

                    IReadOnlyDictionary<string, object?>? recordA = null;
                    if (recordIdProvided)
                    {
                        rowsById.TryGetValue(suppliedRecordId!.Value, out recordA);
                    }

                    IReadOnlyDictionary<string, object?>? recordB = null;
                    if (mergeKeyProvided)
                    {
                        recordB = FindByMergeKey(suppliedMergeKey);
                    }

                    IReadOnlyDictionary<string, object?>? matchedExistingRow = null;

                    if (recordIdProvided && mergeKeyProvided)
                    {
                        // CASE 5: Record ID supplied but does not exist in DB
                        if (recordA == null)
                        {
                            sessions.Remove(sessionKey);
                            throw new PipelineBulkUpsertException(
                                "RECORD_ID_NOT_FOUND",
                                $"Record ID {suppliedRecordId!.Value} was not found in Table '{table.Name}'.",
                                rowIndex: i + 1,
                                fieldFid: 3,
                                fieldName: "Record ID#"
                            );
                        }

                        long idA = Convert.ToInt64(recordA["Id"]);

                        if (recordB != null)
                        {
                            long idB = Convert.ToInt64(recordB["Id"]);
                            if (idA == idB)
                            {
                                // CASE 3: Both Record ID and Merge Key identify the SAME record -> UPDATE
                                matchedExistingRow = recordA;
                            }
                            else
                            {
                                // CASE 4 / CASE 6 Collision: Record ID identifies Record A, Merge Key identifies Record B -> REJECT
                                sessions.Remove(sessionKey);
                                throw new PipelineBulkUpsertException(
                                    "RECORD_ID_MERGE_KEY_MISMATCH",
                                    $"Record ID {suppliedRecordId!.Value} (Record {idA}) and Merge Key '{suppliedMergeKey}' (Record {idB}) identify different records in Table '{table.Name}' at row {i + 1}.",
                                    rowIndex: i + 1,
                                    fieldFid: mergeField.Fid,
                                    fieldName: !string.IsNullOrWhiteSpace(mergeField.Label) ? mergeField.Label : mergeField.Name
                                );
                            }
                        }
                        else
                        {
                            // CASE 6: Record ID exists and incoming Merge Key is unused -> UPDATE Record A
                            matchedExistingRow = recordA;
                        }
                    }
                    else if (recordIdProvided && !mergeKeyProvided)
                    {
                        // CASE 1: Record ID only
                        if (recordA != null)
                        {
                            matchedExistingRow = recordA; // UPDATE
                        }
                        else
                        {
                            sessions.Remove(sessionKey);
                            throw new PipelineBulkUpsertException(
                                "RECORD_ID_NOT_FOUND",
                                $"Record ID {suppliedRecordId!.Value} was not found in Table '{table.Name}'.",
                                rowIndex: i + 1,
                                fieldFid: 3,
                                fieldName: "Record ID#"
                            );
                        }
                    }
                    else if (!recordIdProvided && mergeKeyProvided)
                    {
                        // CASE 2: Merge Key only
                        if (recordB != null)
                        {
                            matchedExistingRow = recordB; // UPDATE
                        }
                        else
                        {
                            matchedExistingRow = null; // INSERT
                        }
                    }
                    else
                    {
                        // Neither provided -> INSERT
                        matchedExistingRow = null;
                    }

                    // Address parts a row set: merged over the matched record's address (update) or an empty one (insert).
                    PipelineAddressMappings.ResolveBulkRow(row, matchedExistingRow, fields);

                    // Remove non-writable (system / computed) fields from row before database writes
                    var nonWritableKeys = row.Keys.Where(k => !writableFids.Contains(k)).ToList();
                    foreach (var k in nonWritableKeys)
                    {
                        row.Remove(k);
                    }

                    if (matchedExistingRow != null)
                    {
                        // UPDATE (Cases 1, 2-update, 3, 6-update)
                        Guid? recordPublicId = null;
                        if (matchedExistingRow.TryGetValue("publicId", out var pubIdObj) && pubIdObj is Guid g1)
                        {
                            recordPublicId = g1;
                        }
                        else if (matchedExistingRow.TryGetValue("PublicId", out var pubIdObj2) && pubIdObj2 is Guid g2)
                        {
                            recordPublicId = g2;
                        }
                        else if (matchedExistingRow.TryGetValue("publicId", out var pStr) && Guid.TryParse(pStr?.ToString(), out var g3))
                        {
                            recordPublicId = g3;
                        }
                        else if (matchedExistingRow.TryGetValue("PublicId", out var pStr2) && Guid.TryParse(pStr2?.ToString(), out var g4))
                        {
                            recordPublicId = g4;
                        }

                        if (recordPublicId.HasValue)
                        {
                            var beforeValues = new Dictionary<long, object?>();
                            var afterValues = new Dictionary<long, object?>();
                            var changedFieldIds = new List<long>();

                            foreach (var f in fields)
                            {
                                if (f.Fid.HasValue)
                                {
                                    var colKey = PhysicalNaming.GetPhysicalColumnName(f);
                                    var oldVal = matchedExistingRow.TryGetValue(colKey, out var ov) ? ov : (matchedExistingRow.TryGetValue($"fid_{f.Fid.Value}", out var ov2) ? ov2 : null);
                                    beforeValues[f.Fid.Value] = oldVal;

                                    if (row.ContainsKey(f.Fid.Value))
                                    {
                                        var newVal = row[f.Fid.Value];
                                        afterValues[f.Fid.Value] = newVal;

                                        if (!f.IsSystem && !PhysicalNaming.IsComputedTypeCode(f.TypeCode) && !AreValuesEqual(oldVal, newVal, f.TypeCode))
                                        {
                                            changedFieldIds.Add(f.Id);   // internal ids, like every other producer (the interceptor matches trigger fields by f.Id)
                                        }
                                    }
                                    else
                                    {
                                        afterValues[f.Fid.Value] = oldVal;
                                    }
                                }
                            }

                            // Date Modified / Last Modified By are system-managed and were just
                            // stripped from row above (non-writable), so the loop's fallback branch
                            // left them at their stale pre-update oldVal — even though ApplyAsync's
                            // own UPDATE just set them for real. Same fix as RecordWriteService's
                            // analogous backfill for the non-bulk update path.
                            var bulkModifiedOnField = fields.FirstOrDefault(f => f.IsSystem && f.PhysicalColumnName == "ModifiedOn" && f.Fid.HasValue);
                            if (bulkModifiedOnField != null) { afterValues[bulkModifiedOnField.Fid!.Value] = DateTime.UtcNow; }
                            var bulkModifiedByField = fields.FirstOrDefault(f => f.IsSystem && f.PhysicalColumnName == "ModifiedBy" && f.Fid.HasValue);
                            if (bulkModifiedByField != null) { afterValues[bulkModifiedByField.Fid!.Value] = StepActingUserId; }

                            // UPDATE in DB on uow.Transaction via recordWriteService (with sanitized row)
                            await PipelineReferenceTargets.EnsureAvailableAsync(fields, row, tableRepo, ct);
                            await recordWriteService.ApplyAsync(
                                table,
                                fields,
                                recordPublicId.Value,
                                row,
                                Domain.Constants.AuditActions.Updated,
                                $"PowerFlow '{step.PipelineId}' step '{step.Id}' updated record {recordPublicId.Value}",
                                ct,
                                uow.Transaction,
                                suppressInterception: true,
                                existingRecord: matchedExistingRow,
                                onIndexMessageCreated: searchPub != null ? msg => bulkSearchIndexMessages.Add(msg) : null
                            );

                            modifiedChanges.Add(new PipelineRecordChange(
                                recordPublicId.Value,
                                beforeValues,
                                afterValues,
                                changedFieldIds,
                                PipelineRecordEventType.Modified
                            ));

                            if (matchedExistingRow.TryGetValue("Id", out var exId) && exId != null && long.TryParse(exId.ToString(), out var parsedExId))
                            {
                                updatedRecordIds.Add(parsedExId);
                            }
                            else if (suppliedRecordId.HasValue)
                            {
                                updatedRecordIds.Add(suppliedRecordId.Value);
                            }

                            updated++;
                        }
                        else
                        {
                            // Resolve Reference fields: translate human key / PublicId Guid to physical row Id.
                            await PipelineReferenceTargets.EnsureAvailableAsync(fields, row, tableRepo, ct);
                            var insertRefOverrides1 = await PowerBase.Application.Relationships.ReferenceWriteValidator.ValidateAsync(
                                fields, row, tableRepo, fieldRepo, recordRepo, _relRepo, ct);
                            foreach (var kvp in insertRefOverrides1)
                                row[kvp.Key] = kvp.Value;
                            // A calculated Reference (decided by a formula) gets the parent its formula returns; a mapped value is replaced.
                            foreach (var (calcFid, calcParent) in await PowerBase.Application.Relationships.CalculatedReferenceResolver.ResolveAsync(
                                         table, fields, row, null, tableRepo, fieldRepo, recordRepo, _relRepo, StepFormulaEngine, ct))
                                row[calcFid] = calcParent;

                            await ValidateNewBulkUpsertRowAsync(table, fields, row, recordRepo, tableRepo, fieldRepo, uow.Transaction, i + 1, ct);
                            var createdPublicId = await recordRepo.CreateAsync(table, fields, row, uow.Transaction, ct, searchPub != null ? msg => bulkSearchIndexMessages.Add(msg) : null);
                            var changeValues = new Dictionary<long, object?>();
                            foreach (var f in fields)
                            {
                                if (f.Fid.HasValue && row.TryGetValue(f.Fid.Value, out var val))
                                {
                                    changeValues[f.Fid.Value] = val;
                                }
                            }
                            addedRecords.Add((createdPublicId, row, changeValues));
                            inserted++;
                        }
                    }
                    else
                    {
                        // INSERT (Cases 2-insert, 6-insert)
                        // Resolve Reference fields: translate human key / PublicId Guid to physical row Id.
                        await PipelineReferenceTargets.EnsureAvailableAsync(fields, row, tableRepo, ct);
                        var insertRefOverrides2 = await PowerBase.Application.Relationships.ReferenceWriteValidator.ValidateAsync(
                            fields, row, tableRepo, fieldRepo, recordRepo, _relRepo, ct);
                        foreach (var kvp in insertRefOverrides2)
                            row[kvp.Key] = kvp.Value;
                        // A calculated Reference (decided by a formula) gets the parent its formula returns; a mapped value is replaced.
                        foreach (var (calcFid, calcParent) in await PowerBase.Application.Relationships.CalculatedReferenceResolver.ResolveAsync(
                                     table, fields, row, null, tableRepo, fieldRepo, recordRepo, _relRepo, StepFormulaEngine, ct))
                            row[calcFid] = calcParent;

                        await ValidateNewBulkUpsertRowAsync(table, fields, row, recordRepo, tableRepo, fieldRepo, uow.Transaction, i + 1, ct);
                        var createdPublicId = await recordRepo.CreateAsync(table, fields, row, uow.Transaction, ct, searchPub != null ? msg => bulkSearchIndexMessages.Add(msg) : null);
                        var changeValues = new Dictionary<long, object?>();
                        foreach (var f in fields)
                        {
                            if (f.Fid.HasValue && row.TryGetValue(f.Fid.Value, out var val))
                            {
                                changeValues[f.Fid.Value] = val;
                            }
                        }
                        addedRecords.Add((createdPublicId, row, changeValues));
                        inserted++;
                    }
                }

                if (addedRecords.Count > 0)
                {
                    var publicIds = addedRecords.Select(r => r.PublicId).ToList();
                    var publicIdToIdMap = await recordRepo.GetActiveRecordIdsByPublicIdsAsync(table, publicIds, uow.Transaction, ct);
                    var recordIdField = fields.FirstOrDefault(f => f.Fid == 3);
                    // Date Created / Record Owner are system-managed and were stripped from row
                    // earlier (non-writable), so cv (built purely from row) never carries them —
                    // same fix as CreateRecordCommandHandler's analogous backfill.
                    var bulkCreatedOnField = fields.FirstOrDefault(f => f.IsSystem && f.PhysicalColumnName == "CreatedOn" && f.Fid.HasValue);
                    var bulkCreatedByField = fields.FirstOrDefault(f => f.IsSystem && f.PhysicalColumnName == "CreatedBy" && f.Fid.HasValue);

                    foreach (var (pubId, r, cv) in addedRecords)
                    {
                        if (publicIdToIdMap.TryGetValue(pubId, out var id))
                        {
                            r[3] = id;
                            if (recordIdField != null)
                            {
                            }
                            cv[3] = id;
                            createdRecordIds.Add(id);
                        }
                        if (bulkCreatedOnField != null) { cv[bulkCreatedOnField.Fid!.Value] = DateTime.UtcNow; }
                        if (bulkCreatedByField != null) { cv[bulkCreatedByField.Fid!.Value] = StepActingUserId; }

                        addedChanges.Add(new PipelineRecordChange(
                            pubId,
                            new Dictionary<long, object?>(),
                            cv,
                            new List<long>(),
                            PipelineRecordEventType.Added
                        ));
                    }
                }

                var commitUpsertBatchId = Guid.NewGuid();
                var commitUpsertCorrelationId = Guid.NewGuid();
                if (addedChanges.Count > 0)
                {
                    await triggerInterceptor.InterceptBulkAsync(
                        table,
                        fields,
                        addedChanges,
                        commitUpsertBatchId,
                        commitUpsertCorrelationId,
                        createdBy,
                        ct
                    );
                }
                if (modifiedChanges.Count > 0)
                {
                    await triggerInterceptor.InterceptBulkAsync(
                        table,
                        fields,
                        modifiedChanges,
                        commitUpsertBatchId,
                        commitUpsertCorrelationId,
                        createdBy,
                        ct
                    );
                }

                var outputJson = JsonSerializer.Serialize(new
                {
                    committed = true,
                    status = "Committed",
                    inserted_count = inserted,
                    updated_count = updated,
                    total_records = inserted + updated,
                    created_record_ids = createdRecordIds,
                    updated_record_ids = updatedRecordIds,
                    errors = Array.Empty<object>(),
                    // CamelCase aliases for backwards compatibility
                    insertedCount = inserted,
                    updatedCount = updated,
                    unchangedCount = 0
                });

                await idempotencyRepo.InsertAsync(new PipelineStepIdempotencyLog
                {
                    MessageId = messageGuid,
                    StepPublicId = step.PublicId,
                    ExecutionPathHash = executionPathHash,
                    ExecutionPath = executionPath,
                    OutputJson = outputJson
                }, uow.Transaction, ct);

                await uow.CommitAsync(ct);
                sessions.Remove(sessionKey);

                // D06: Publish search index updates only after transaction commit
                if (bulkSearchIndexMessages.Count > 0 && CurrentStepServices.GetService<IMessagePublisher>() is { } searchPublisher)
                {
                    var count = bulkSearchIndexMessages.Count;
                    _ = searchPublisher.PublishBatchAsync(bulkSearchIndexMessages, CancellationToken.None).ContinueWith(
                        t => _logger.LogWarning("Commit Upsert step {StepId}: could not queue search index updates for {Count} records: {Error}", step.Id, count, t.Exception?.GetBaseException().Message),
                        TaskContinuationOptions.OnlyOnFaulted);
                }

                return outputJson;
            }
            catch (Exception ex) when (IsUniqueConstraintViolation(ex))
            {
                await uow.RollbackAsync(CancellationToken.None);
                sessions.Remove(sessionKey);
                var winningOutput = await idempotencyRepo.GetByExecutionKeyAsync(messageGuid, step.PublicId, executionPathHash, null, ct);
                if (winningOutput != null) return winningOutput;
                throw;
            }
            catch
            {
                await uow.RollbackAsync(CancellationToken.None);
                sessions.Remove(sessionKey);
                throw;
            }
        }
        else if (subtype == "upload-file")
        {
            var config = JsonSerializer.Deserialize<UploadFileStepConfig>(step.ConfigJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (config == null)
                throw new InvalidOperationException("Upload file step configuration is invalid.");
            var fileUrl = !string.IsNullOrWhiteSpace(config.FileUrl) ? config.FileUrl : config.FileSourceUrl;
            if (string.IsNullOrWhiteSpace(fileUrl))
                throw new InvalidOperationException("Upload file step configuration is missing FileUrl.");

            var sourceToken = UploadFileStepContract.NormalizeFileSourceToken(fileUrl);
            var resolvedSource = UploadFileStepContract.ResolveDownloadSource(
                EvaluateTokens(sourceToken, payloadJson, executionPath, allSteps));
            var resolvedFileName = UploadFileStepContract.NormalizeFileName(
                EvaluateTokens(config.FileName, payloadJson, executionPath, allSteps));

            var uploadByRecordId = PipelineRecordSource.IsRecordId(step.ConfigJson);
            var resolvedUploadRecordId = uploadByRecordId ? EvaluateTokens(config.TargetRecordId, payloadJson, executionPath, allSteps) : null;
            stepRun.InputContext = uploadByRecordId
                ? SerializeAndSanitizeAudit(new {
                    FileUrl = resolvedSource,
                    FileName = resolvedFileName,
                    RecordId = resolvedUploadRecordId,
                    TargetFileField = config.TargetFileField
                })
                : SerializeAndSanitizeAudit(new {
                    FileUrl = resolvedSource,
                    FileName = resolvedFileName,
                    FileRecordStepId = config.FileRecordStepId,
                    TargetFileField = config.TargetFileField
                });

            AppTable table;
            PipelineStep? targetStep = null;
            if (uploadByRecordId)
            {
                // "Record ID" mode: the step names its table and the record's Record ID itself.
                if (!Guid.TryParse(PipelineRecordSource.TableId(step.ConfigJson), out var recordTableId))
                    throw new InvalidOperationException("Upload a File requires a table.");
                table = await tableRepo.GetByPublicIdAsync(recordTableId, ct);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(config.FileRecordStepId))
                    throw new InvalidOperationException("Upload a File requires a target record step.");
                targetStep = allSteps.FirstOrDefault(candidate =>
                    candidate.Id.ToString() == config.FileRecordStepId || candidate.RefId == config.FileRecordStepId)
                    ?? throw new InvalidOperationException("The selected Upload a File record step is unavailable.");
                var metadataStep = targetStep;
                if (targetStep.Type == "loop")
                {
                    var loopSourceId = UploadFileStepContract.ReadConfigValue(targetStep.ConfigJson, "loopOverStepId");
                    metadataStep = allSteps.FirstOrDefault(candidate =>
                        candidate.Id.ToString() == loopSourceId || candidate.RefId == loopSourceId)
                        ?? throw new InvalidOperationException("The selected Upload a File loop source is unavailable.");
                }
                var targetTableId = UploadFileStepContract.ReadConfigValue(
                    metadataStep.ConfigJson, "tablePublicId", "tableId", "tableLabel");
                if (!Guid.TryParse(targetTableId, out var tablePublicId))
                    throw new InvalidOperationException("The selected Upload a File record step has no valid table.");

                table = await tableRepo.GetByPublicIdAsync(tablePublicId, ct);
            }
            var fields = await fieldRepo.ListByTableAsync(table.Id, ct);
            var selectedFields = !string.IsNullOrWhiteSpace(config.TargetFileField)
                ? new[] { config.TargetFileField }
                : config.SelectedFileFields?.Where(mapping => !string.IsNullOrWhiteSpace(mapping.Field))
                    .Select(mapping => mapping.Field!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
            if (selectedFields.Length == 0)
                throw new InvalidOperationException("Upload a File requires a file attachment field.");
            var targetFields = selectedFields
                .Select(selected => ResolvePipelineField(selected, fields))
                .ToArray();
            if (targetFields.Any(field => field?.Fid == null ||
                    !string.Equals(field.TypeCode, "File", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A selected field is not a file attachment field.");

            Guid recordPublicId;
            if (targetStep is null)
                recordPublicId = await PipelineRecordSource.ResolveAsync(resolvedUploadRecordId, table, fields, recordRepo, ct);
            else
            {
                object? recordOutput = null;
                if (targetStep.Type == "trigger") contextDict.TryGetValue("trigger", out recordOutput);
                else stepsDict.TryGetValue(targetStep.RefId, out recordOutput);
                recordPublicId = UploadFileStepContract.ResolveRecordPublicId(recordOutput);
                if (recordPublicId == Guid.Empty)
                    throw new InvalidOperationException("The selected Upload a File record could not be resolved.");
            }

            // Attaching a file modifies the record: the owner needs Modify on the table, the record must be
            // within the role's row rules, and each target field must be writable for the role.
            await EnforceRecordAccessAsync(recordRepo, table, fields, recordPublicId, PipelineRecordAccessKind.Modify,
                targetFields.OfType<AppField>().ToList(), ct);

            var cached = await idempotencyRepo.GetByExecutionKeyAsync(
                messageGuid, step.PublicId, executionPathHash, null, ct);
            if (!string.IsNullOrEmpty(cached)) return cached;

            MemoryStream contentStream;
            string? contentType;
            string? responseFileName;
            Uri sourceUri;
            var isStoredFileSource = resolvedSource.StartsWith("/files/", StringComparison.OrdinalIgnoreCase);
            if (isStoredFileSource)
            {
                if (fileStorageService is not IFileStorageReadService readableStorage)
                    throw new InvalidOperationException("The configured file storage provider cannot read a File Transfer Handle.");
                await using var sourceStream = await readableStorage.OpenReadAsync(resolvedSource, ct);
                contentStream = await UploadFileStepContract.ReadWithLimitAsync(sourceStream, ct);
                contentType = null;
                responseFileName = Path.GetFileName(resolvedSource);
                sourceUri = new Uri("https://storage.local" + resolvedSource);
            }
            else
            {
                sourceUri = new Uri(resolvedSource);
                var client = _httpClientFactory.CreateClient();
                using var response = await client.GetAsync(sourceUri, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                contentStream = await UploadFileStepContract.ReadWithLimitAsync(response.Content, ct);
                contentType = response.Content.Headers.ContentType?.MediaType;
                responseFileName = response.Content.Headers.ContentDisposition?.FileNameStar ??
                    response.Content.Headers.ContentDisposition?.FileName;
            }
            using var contentStreamLease = contentStream;
            // Quickbase names the file exactly as the step's Name says: "Custom Name.txt", and "noext" stays without an extension;
            // the source's own name is not used (live run, Test app, 2026-12-11).
            var uniqueKey = $"{messageGuid}_{step.PublicId}_{Convert.ToHexString(executionPathHash)}";
            var storedFile = await fileStorageService.SaveAsync(contentStream, resolvedFileName, contentType, ct, uniqueKey);
            var fileJson = UploadFileStepContract.SerializeAttachmentValue(storedFile);
            var uploadOutput = UploadedFileExports(storedFile.Name, storedFile.Path, storedFile.Size, allSteps);
            // Quickbase's Upload a File step returns no file size ({{u.file_size}} = "", live run, Test app, 2026-12-11).
            uploadOutput["file_size"] = null;
            uploadOutput["Name"] = storedFile.Name;
            uploadOutput["Path"] = storedFile.Path;
            uploadOutput["Size"] = storedFile.Size;
            uploadOutput["ContentType"] = storedFile.ContentType;
            uploadOutput["RecordPublicId"] = recordPublicId;
            uploadOutput["Field"] = $"fid_{targetFields[0]!.Fid!.Value}";
            uploadOutput["Fields"] = targetFields.Select(field => $"fid_{field!.Fid!.Value}").ToArray();
            var outputJson = JsonSerializer.Serialize(uploadOutput);

            PowerBase.Application.Common.Models.SearchIndexMessage? searchIndexMessage = null;
            await uow.BeginAsync(ct);
            try
            {
                var fileValues = targetFields.ToDictionary(
                    field => (long)field!.Fid!.Value, _ => (object?)fileJson);
                var searchPub = CurrentStepServices.GetService<IMessagePublisher>();
                if (recordWriteService is IFileRecordWriteService fileRecordWriteService)
                {
                    await fileRecordWriteService.ApplyFileWriteAsync(table, fields, recordPublicId,
                        fileValues, AuditActions.Updated, "File uploaded via PowerFlow action step",
                        ct, uow.Transaction, onIndexMessageCreated: searchPub != null ? msg => searchIndexMessage = msg : null);
                }
                else
                {
                    await recordWriteService.ApplyAsync(table, fields, recordPublicId,
                        fileValues, AuditActions.Updated, "File uploaded via PowerFlow action step",
                        ct, uow.Transaction, onIndexMessageCreated: searchPub != null ? msg => searchIndexMessage = msg : null);
                }
                await idempotencyRepo.InsertAsync(new PipelineStepIdempotencyLog
                {
                    MessageId = messageGuid,
                    StepPublicId = step.PublicId,
                    ExecutionPathHash = executionPathHash,
                    ExecutionPath = executionPath,
                    OutputJson = outputJson
                }, uow.Transaction, ct);
                await uow.CommitAsync(ct);

                // D06: Publish search index update only after transaction commit
                if (searchIndexMessage != null && CurrentStepServices.GetService<IMessagePublisher>() is { } searchPublisher)
                {
                    _ = searchPublisher.PublishAsync(searchIndexMessage, CancellationToken.None).ContinueWith(
                        t => _logger.LogWarning("Upload file step {StepId}: could not queue search index update: {Error}", step.Id, t.Exception?.GetBaseException().Message),
                        TaskContinuationOptions.OnlyOnFaulted);
                }

                return outputJson;
            }
            catch (Exception ex) when (IsUniqueConstraintViolation(ex))
            {
                await uow.RollbackAsync(ct);
                var winningOutput = await idempotencyRepo.GetByExecutionKeyAsync(
                    messageGuid, step.PublicId, executionPathHash, null, ct);
                if (winningOutput != null) return winningOutput;
                throw;
            }
            catch
            {
                await uow.RollbackAsync(ct);
                await fileStorageService.DeleteAsync(storedFile.Path, ct);
                throw;
            }
        }
        else if (step.Type == "trigger" && (subtype == "new-event" || subtype == "new-bulk-event" || subtype == "record-added" || subtype == "record-updated" || subtype == "record-deleted" || subtype == "schedule" || subtype == "webhook"))
        {
            var triggerInfo = new Dictionary<string, object?>();
            triggerInfo["Status"] = "Fired";
            triggerInfo["TriggerType"] = subtype switch
            {
                "new-bulk-event" => "On New Bulk Event",
                "record-added" => "On Record Added",
                "record-updated" => "On Record Updated",
                "record-deleted" => "On Record Deleted",
                "schedule" => "On Schedule",
                "webhook" => "Incoming Request",
                _ => "On New Event"
            };

            if (contextDict.TryGetValue("trigger", out var triggerObj) && triggerObj != null)
            {
                if (triggerObj is Dictionary<string, object> dict)
                {
                    foreach (var kvp in dict)
                    {
                        triggerInfo[kvp.Key] = kvp.Value;
                    }
                }
                else if (triggerObj is JsonElement el && el.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in el.EnumerateObject())
                    {
                        triggerInfo[prop.Name] = ConvertJsonElement(prop.Value);
                    }
                }
            }

            if (!triggerInfo.ContainsKey("MessageId") && contextDict.TryGetValue("_CorrelationId", out var corrId))
            {
                triggerInfo["CorrelationId"] = corrId;
            }

            var outputJson = JsonSerializer.Serialize(triggerInfo);
            stepRun.InputContext = outputJson;
            return outputJson;
        }
        else
        {
            _logger.LogError("Step type '{Type}' / subtype '{Subtype}' is not supported by the execution engine.", step.Type, step.Subtype);
            throw new NotSupportedException($"Step type '{step.Type}' / subtype '{step.Subtype}' is not supported by the execution engine.");
        }
    }

    /// <summary>A stored field's value as a step hands it on. A Date / Numeric Range lives in two columns (f_N and f_N_e) and goes on
    /// as one { start, end } value, as the Records API returns it: read from its start column alone, the end was lost on the way to the
    /// next step (a range copied by Search Records + Create Record kept only its start). An encrypted app stores the whole range as
    /// JSON text in the start column; that, and any other field, is passed on as it is.</summary>
    internal static object? StoredFieldValue(IReadOnlyDictionary<string, object?> record, AppField field, object? value)
    {
        if (!field.Fid.HasValue || !PhysicalNaming.IsRangeTypeCode(field.TypeCode)) return value;
        if (value is string text && text.TrimStart().StartsWith('{')) return value;
        if (!record.TryGetValue(PhysicalNaming.EndColumnName(field.Fid.Value), out var end)) return value;
        if (value is null && end is null) return null;
        return new Dictionary<string, object?> { ["start"] = value, ["end"] = end };
    }

    /// <summary>Quickbase's Create Record step returns the fields it was given and the record id: a field the step did not set reads empty
    /// ({{b.flag}} = "", {{b.day}} = "", Date Created / Record Owner = "", live run, Test app, 2026-12-11), not its default or stored value.
    /// Computed fields (formula, lookup, summary) keep their values. The "record added" event still carries the whole record.</summary>
    internal static void BlankFieldsNotMapped(Dictionary<string, object?> output, IReadOnlyList<AppField> fields, IReadOnlySet<long> mappedFids)
    {
        foreach (var field in fields)
        {
            if (field.Fid is not { } fid || fid == 3 || mappedFids.Contains(fid) || PhysicalNaming.IsComputedTypeCode(field.TypeCode)) continue;
            if (output.ContainsKey($"fid_{fid}")) output[$"fid_{fid}"] = null;
        }
    }

    public static Dictionary<string, object?> BuildCreatedRecordOutput(
        Guid recordPublicId,
        long recordId,
        IReadOnlyList<AppField> fields,
        IReadOnlyDictionary<long, object?> submittedValues,
        IReadOnlyDictionary<string, object?>? persistedRecord)
    {
        var output = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["CreatedRecordPublicId"] = recordPublicId.ToString(),
            ["RecordPublicId"] = recordPublicId.ToString(),
            ["PublicId"] = recordPublicId.ToString(),
            ["Id"] = recordId,
            ["fid_3"] = recordId
        };

        if (persistedRecord is not null)
        {
            foreach (var alias in new[] { "CreatedOn", "CreatedBy", "ModifiedOn", "ModifiedBy" })
                if (persistedRecord.TryGetValue(alias, out var value)) output[alias] = value;
        }

        foreach (var field in fields.Where(field => field.Fid.HasValue))
        {
            var fid = field.Fid!.Value;
            var key = $"fid_{fid}";
            var column = PhysicalNaming.GetPhysicalColumnName(field);
            if (persistedRecord is not null && persistedRecord.TryGetValue(column, out var persistedValue))
                output[key] = StoredFieldValue(persistedRecord, field, persistedValue);
            else if (persistedRecord is not null && persistedRecord.TryGetValue(field.Name, out var namedValue))
                output[key] = namedValue;
            else if (submittedValues.TryGetValue(fid, out var submittedValue))
                output[key] = submittedValue;
            else
                output.TryAdd(key, null);
        }

        return output;
    }

    private Dictionary<string, BulkUpsertSession> GetOrCreateBulkUpsertSessions(Dictionary<string, object> contextDict)
    {
        if (!contextDict.TryGetValue("_bulkUpsertSessions", out var sessionsObj) || sessionsObj is not Dictionary<string, BulkUpsertSession> sessions)
        {
            sessions = new Dictionary<string, BulkUpsertSession>();
            contextDict["_bulkUpsertSessions"] = sessions;
        }
        return sessions;
    }

    /// <summary>The id of the workset a chunked Search Records step stages its matches in. It is stable for one place in the run,
    /// so a retried attempt finds the same workset again and resumes it.
    /// A search inside a loop runs once per iteration, each time at its own execution path
    /// (root/ref_1/search_workset_2/ref_b), and every iteration needs its own workset: one workset per step ref made the
    /// second iteration reopen the first one's finished workset, whose rows were all processed, so a nested loop over the
    /// search ran for the first outer item only. A search at the top of the flow keeps the id it always had, so a run resumed
    /// across a deploy still finds its workset.</summary>
    internal static Guid CreateDeterministicWorksetId(Guid messageId, string stepRefId, string executionPath)
    {
        var identity = string.IsNullOrEmpty(executionPath) || string.Equals(executionPath, $"root/{stepRefId}", StringComparison.Ordinal)
            ? $"{messageId:N}:{stepRefId}"
            : $"{messageId:N}:{stepRefId}:{executionPath}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static Dictionary<string, object?> NormalizeSearchRecord(
        IReadOnlyDictionary<string, object?> record, IReadOnlyList<AppField> fields)
    {
        var normalized = new Dictionary<string, object?>();
        if (record.TryGetValue("Id", out var id)) normalized["Id"] = id;
        if (record.TryGetValue("PublicId", out var publicId))
        {
            normalized["PublicId"] = publicId;
            normalized["RecordPublicId"] = publicId;
        }
        foreach (var name in new[] { "CreatedOn", "CreatedBy", "ModifiedOn", "ModifiedBy" })
            if (record.TryGetValue(name, out var value)) normalized[name] = value;
        foreach (var field in fields.Where(f => f.Fid.HasValue))
        {
            var key = $"fid_{field.Fid!.Value}";
            var column = PhysicalNaming.GetPhysicalColumnName(field);
            if (record.TryGetValue(column, out var value)) normalized[key] = StoredFieldValue(record, field, value);
            else if (record.TryGetValue(field.Name, out var namedValue)) normalized[key] = namedValue;
        }
        return normalized;
    }

    private IEnumerable<object>? GetLoopCollection(object? sourceVal)
    {
        if (sourceVal == null) return null;

        if (sourceVal is string str && !string.IsNullOrWhiteSpace(str))
        {
            try
            {
                using var doc = JsonDocument.Parse(str);
                var root = doc.RootElement.Clone();
                if (root.ValueKind == JsonValueKind.Array)
                {
                    return root.EnumerateArray().Select(e => (object)e.Clone()).ToList();
                }
                if (root.ValueKind == JsonValueKind.Object && TryGetLoopArray(root, out var recs))
                {
                    return recs.EnumerateArray().Select(e => (object)e.Clone()).ToList();
                }
            }
            catch { }
        }

        if (sourceVal is JsonElement jsonEl)
        {
            if (jsonEl.ValueKind == JsonValueKind.Array)
            {
                return jsonEl.EnumerateArray().Cast<object>();
            }
            if (jsonEl.ValueKind == JsonValueKind.Object)
            {
                if (TryGetLoopArray(jsonEl, out var recordsProp))
                {
                    return recordsProp.EnumerateArray().Select(e => (object)e.Clone()).ToList();
                }
            }
        }
        
        if (sourceVal is IDictionary<string, object> dict)
        {
            if (dict.TryGetValue("records", out var recs) && recs is IEnumerable<object> recList)
            {
                return recList;
            }
        }
        
        if (sourceVal is IEnumerable<object> enumerable)
        {
            return enumerable;
        }

        return null;
    }

    private static bool TryGetChunkedSearchHandle(object? source, out Guid worksetId, out int count)
    {
        worksetId = Guid.Empty;
        count = 0;
        JsonElement element;
        if (source is JsonElement json) element = json;
        else if (source is string text)
        {
            try { element = JsonDocument.Parse(text).RootElement.Clone(); }
            catch { return false; }
        }
        else return false;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("mode", out var mode) || mode.GetString() != "chunked-search" ||
            !element.TryGetProperty("worksetId", out var id) || !Guid.TryParse(id.GetString(), out worksetId))
            return false;
        if (element.TryGetProperty("count", out var countElement) && countElement.TryGetInt32(out var parsed)) count = parsed;
        return true;
    }

    private static bool TryGetLoopArray(JsonElement value, out JsonElement array)
    {
        foreach (var propertyName in new[] { "records", "data", "items", "results" })
        {
            if (value.TryGetProperty(propertyName, out array) && array.ValueKind == JsonValueKind.Array)
                return true;
        }

        // Custom APIs often wrap their list in one application-specific key.
        // Accept that unambiguous shape without guessing when several arrays exist.
        var arrays = value.EnumerateObject().Where(property => property.Value.ValueKind == JsonValueKind.Array).ToList();
        if (arrays.Count == 1)
        {
            array = arrays[0].Value;
            return true;
        }

        array = default;
        return false;
    }

    private static bool TryParseDateTime(string input, out DateTime date)
    {
        return PipelineFilterEvaluator.TryParseDateTime(input, out date);
    }

    private static object? ConvertJsonElement(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                return el.GetString();
            case JsonValueKind.Number:
                if (el.TryGetInt32(out var i)) return i;
                if (el.TryGetInt64(out var l)) return l;
                if (el.TryGetDecimal(out var d)) return d;
                return el.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Null:
                return null;
            default:
                return el;
        }
    }

    private bool EvaluateConditionOperator(string leftVal, string op, string rightVal)
    {
        return PipelineFilterEvaluator.EvaluateConditionOperator(leftVal, op, rightVal, logger: _logger);
    }

    private static bool IsRuleNodeCompletelyBlank(ConditionRuleNode rule)
    {
        if (rule == null) return true;
        if (rule.Type == "nested")
        {
            if (rule.Groups == null || !rule.Groups.Any()) return true;
            return rule.Groups.All(g => IsGroupCompletelyBlank(g));
        }
        return string.IsNullOrWhiteSpace(rule.Left) &&
               (string.IsNullOrWhiteSpace(rule.Op) || rule.Op.Equals("equals", StringComparison.OrdinalIgnoreCase)) &&
               string.IsNullOrWhiteSpace(rule.Right);
    }

    private static bool IsGroupCompletelyBlank(ConditionRuleGroup group)
    {
        if (group == null || group.Rules == null || !group.Rules.Any()) return true;
        return group.Rules.All(r => IsRuleNodeCompletelyBlank(r));
    }

    private async Task<bool> EvaluateConditionRuleGroupsAsync(
        List<ConditionRuleGroup> groups,
        string payloadJson,
        string? executionPath,
        IAppFieldRepository fieldRepo,
        IAppTableRepository tableRepo,
        List<PipelineStep>? allSteps,
        List<object> auditTrail,
        CancellationToken ct)
    {
        if (groups == null || !groups.Any()) return false;
        // Top-level RuleGroups are joined using OR / Any semantics
        bool matchedAny = false;
        foreach (var group in groups)
        {
            var res = await EvaluateConditionGroupAsync(group, payloadJson, executionPath, fieldRepo, tableRepo, allSteps, auditTrail, ct);
            if (res) matchedAny = true;
        }
        return matchedAny;
    }

    private async Task<bool> EvaluateConditionGroupAsync(
        ConditionRuleGroup group,
        string payloadJson,
        string? executionPath,
        IAppFieldRepository fieldRepo,
        IAppTableRepository tableRepo,
        List<PipelineStep>? allSteps,
        List<object> auditTrail,
        CancellationToken ct)
    {
        if (group == null || group.Rules == null || !group.Rules.Any()) return false;

        if (!string.IsNullOrWhiteSpace(group.LogicalOp) &&
            !group.LogicalOp.Equals("AND", StringComparison.OrdinalIgnoreCase) &&
            !group.LogicalOp.Equals("OR", StringComparison.OrdinalIgnoreCase))
        {
            throw new PipelineStepException($"Invalid Condition LogicalOp '{group.LogicalOp}'. Allowed values are AND or OR.");
        }

        if (group.LogicalOp != null && string.IsNullOrWhiteSpace(group.LogicalOp))
        {
            throw new PipelineStepException($"Invalid Condition LogicalOp '{group.LogicalOp}'. Allowed values are AND or OR.");
        }

        var activeRules = group.Rules.Where(r => !IsRuleNodeCompletelyBlank(r)).ToList();
        if (!activeRules.Any()) return false;

        // The editor shows the rules inside one box joined by "and" (the boxes themselves are "or"), as Search Records does.
        // The editor saves a new box — and every box inside "Add group" — with logicalOp "OR" or none, so reading it here
        // turned "A and B" into "A or B". The rules of a box are always AND-ed; an unknown value is still refused above.
        foreach (var rule in activeRules)
        {
            bool ruleResult = false;
            if (rule.Type == "rule" || string.IsNullOrEmpty(rule.Type))
            {
                if (string.IsNullOrWhiteSpace(rule.Left) || string.IsNullOrWhiteSpace(rule.Op))
                {
                    ruleResult = false;
                }
                else
                {
                    var leftVal = EvaluateTokens(rule.Left, payloadJson, executionPath, allSteps);
                    var rightVal = EvaluateTokens(rule.Right, payloadJson, executionPath, allSteps);

                    var leftCategory = await ResolveRuleTypeCategoryAsync(rule.Left, payloadJson, allSteps, fieldRepo, tableRepo, ct);
                    // A date typed on the right is written in the app's date format (31-12-2020 for DD-MM-YYYY), as in the filters.
                    if (leftCategory == "DATE") rightVal = PipelineFilterEvaluator.BetweenDate(rightVal, rule.FormatString) ?? string.Empty;

                    // A formula on the right is a computed value (like a typed one), not another step's field: no field types to match.
                    if (!string.IsNullOrWhiteSpace(rule.Right) && !PipelineFormulaValue.IsFormula(rule.Right)
                        && System.Text.RegularExpressions.Regex.IsMatch(rule.Right.Trim(), @"\{\{\s*(?:steps\.|trigger\.|variables\.)"))
                    {
                        var rightCategory = await ResolveRuleTypeCategoryAsync(rule.Right, payloadJson, allSteps, fieldRepo, tableRepo, ct);
                        // A time of day against a date & time compares the time it holds (both were dates before times had their own type).
                        var timeAndDate = leftCategory is "TIME" or "DATE" && rightCategory is "TIME" or "DATE";
                        if (!leftCategory.Equals(rightCategory, StringComparison.OrdinalIgnoreCase) && !timeAndDate)
                        {
                            throw new PipelineStepException($"Incompatible dynamic operand types: Left operand '{rule.Left}' ({leftCategory}) vs Right operand '{rule.Right}' ({rightCategory}).");
                        }
                    }

                    ruleResult = await EvaluateConditionRuleAsync(rule.Left, leftVal, rule.Op ?? "equals", rightVal, leftCategory, payloadJson, allSteps, fieldRepo, tableRepo, ct);

                    auditTrail?.Add(new {
                        Type = "rule",
                        LeftToken = rule.Left,
                        LeftResolved = leftVal,
                        Op = rule.Op,
                        RightToken = rule.Right,
                        RightResolved = rightVal,
                        TypeCategory = leftCategory,
                        Matched = ruleResult
                    });
                }
            }
            else if (rule.Type == "nested" && rule.Groups != null && rule.Groups.Any())
            {
                var activeSubGroups = rule.Groups.Where(sg => !IsGroupCompletelyBlank(sg)).ToList();
                if (activeSubGroups == null || !activeSubGroups.Any())
                {
                    ruleResult = false;
                }
                else
                {
                    // Nested rule.Groups sibling groups are joined using OR (Any) semantics
                    ruleResult = false;
                    foreach (var subGrp in activeSubGroups)
                    {
                        var subRes = await EvaluateConditionGroupAsync(subGrp, payloadJson, executionPath, fieldRepo, tableRepo, allSteps, auditTrail, ct);
                        if (subRes) ruleResult = true;
                    }
                }
            }
            else
            {
                ruleResult = false; // Malformed / unknown rule type fails closed
            }

            if (!ruleResult) return false;
        }

        return true;
    }

    /// <summary>One Condition rule. "is the current user" is the user the step runs as; "wildcard match" on a User / User List value
    /// matches its person's name or email (the value itself is the user id), as the filters do. Everything else compares the values.</summary>
    private async Task<bool> EvaluateConditionRuleAsync(string? leftToken, string leftVal, string op, string rightVal, string category,
        string payloadJson, List<PipelineStep>? allSteps, IAppFieldRepository fieldRepo, IAppTableRepository tableRepo, CancellationToken ct)
    {
        if (PipelineFilterEvaluator.IsCurrentUserOperator(op, out var notCurrent))
            return PipelineFilterEvaluator.MatchesCurrentUser(leftVal, notCurrent, StepActingUserId);
        var normalized = op.Trim().ToLowerInvariant().Replace('_', '-');
        if (normalized is "wildcard" or "not-wildcard" && !string.IsNullOrWhiteSpace(leftToken))
        {
            var source = (await ResolveTokenSourceFieldAsync(leftToken, payloadJson, allSteps, fieldRepo, tableRepo, ct)).Field;
            var ids = PipelineUserFieldFilter.ParseUserIds(leftVal);
            // A stored user field, or a formula / lookup that returns users: the value is their ids.
            if ((PipelineUserFieldFilter.IsUserField(source) || PipelineUserFieldFilter.IsComputedUser(source)) && ids.Count > 0)
            {
                await PipelineUserFieldFilter.LoadAsync(CurrentStepServices.GetService<IUserRepository>(), ids, _userTokenInfo, _logger, ct);
                return PipelineUserFieldFilter.Matches(ids, _userTokenInfo, PipelineUserFieldFilter.PersonDetail, op, rightVal);
            }
        }
        // A File (or a Lookup of one) holds its files as JSON: compare their names, as the filters do. Only a value that is such JSON
        // needs its field looked up.
        // A Rich Text is compared by the text it shows, not the editor's HTML ("<p>hello</p>" is "hello"). Only a value that holds markup
        // needs its field looked up.
        if (!string.IsNullOrWhiteSpace(leftToken) && (leftVal.Contains('<') || leftVal.Contains('&'))
            && PipelineFilterEvaluator.IsRichTextField(await CachedTokenSourceFieldAsync(leftToken, payloadJson, allSteps, fieldRepo, tableRepo, ct)))
            leftVal = PipelineFilterEvaluator.RichTextPlain(leftVal);
        // A blank File is one with no files, compared the same way (no name matches).
        if (category == "TEXT" && !string.IsNullOrWhiteSpace(leftToken) && leftVal.TrimStart() is var json
            && (json.StartsWith('[') || json.StartsWith('{') || json.Length == 0)
            && PipelineFilterEvaluator.IsFileField(await CachedTokenSourceFieldAsync(leftToken, payloadJson, allSteps, fieldRepo, tableRepo, ct)))
            return PipelineFilterEvaluator.EvaluateFileOperator(leftVal, op, rightVal, _logger);
        // "equals" / "not equals" on a list (a Multi-select, a User list, a formula or lookup returning one) compares the items, in any
        // order — as the trigger filter and Search Records do. Compared as text, "Red" never equalled the stored ["Red"].
        if (!string.IsNullOrWhiteSpace(leftToken) && op.Trim().ToLowerInvariant().Replace('-', '_') is "equals" or "not_equals" or "is" or "is_not"
            && await CachedTokenSourceFieldAsync(leftToken, payloadJson, allSteps, fieldRepo, tableRepo, ct) is { } equalityField
            && PipelineFilterEvaluator.IsListField(equalityField))
        {
            var same = PipelineFilterEvaluator.SameItems(leftVal, rightVal);
            return op.Trim().ToLowerInvariant().Replace('-', '_') is "equals" or "is" ? same : !same;
        }
        // "is empty" / "is not empty" on a list (a Multi-select, a User list, a formula or lookup returning one): a list with no items
        // ("[]") is empty, as in the trigger filter and Search Records. Only a value that is a JSON array needs its field looked up.
        if (!string.IsNullOrWhiteSpace(leftToken) && leftVal.TrimStart().StartsWith('[')
            && PipelineFilterEvaluator.EvaluateListBlank(leftVal, op) is { } listBlank
            && await CachedTokenSourceFieldAsync(leftToken, payloadJson, allSteps, fieldRepo, tableRepo, ct) is { } listField
            && PipelineFilterEvaluator.IsListField(listField))
            return listBlank;
        return PipelineFilterEvaluator.EvaluateConditionOperator(leftVal, op, rightVal, category, _logger);
    }

    /// <summary>The field a token reads, worked out once per run (a loop evaluates the same rule for every record); null when it
    /// cannot be — the normal token evaluation reports that.</summary>
    private async Task<AppField?> CachedTokenSourceFieldAsync(string token, string payloadJson, List<PipelineStep>? allSteps,
        IAppFieldRepository fieldRepo, IAppTableRepository tableRepo, CancellationToken ct)
    {
        if (_tokenSourceFieldCache.TryGetValue(token, out var source)) return source;
        try { source = (await ResolveTokenSourceFieldAsync(token, payloadJson, allSteps, fieldRepo, tableRepo, ct)).Field; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        _tokenSourceFieldCache[token] = source;
        return source;
    }

    private async Task<string> ResolveRuleTypeCategoryAsync(
        string? token,
        string payloadJson,
        List<PipelineStep>? allSteps,
        IAppFieldRepository fieldRepo,
        IAppTableRepository tableRepo,
        CancellationToken ct)
        => (await ResolveTokenSourceFieldAsync(token, payloadJson, allSteps, fieldRepo, tableRepo, ct)).Category;

    /// <summary>A User / MultiUser field offers its person's details as sub-fields in the field picker (Id, Name, First name, Last name, Email),
    /// the way Quickbase does: <c>{{trigger.fid_4.email}}</c>. The field itself carries only the user id, so these are looked up.</summary>
    private static readonly Regex UserSubTokenRegex = new(
        @"\{\{\s*([^{}]*?\.fid_\d+)\.(id|name|first_name|last_name|email|screen_name)\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, PipelineUserDetails> _userTokenInfo = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AppField?> _tokenSourceFieldCache = new();

    private static List<long> ParseUserIds(string? raw)
    {
        var ids = new List<long>();
        if (string.IsNullOrWhiteSpace(raw)) return ids;
        foreach (var part in raw.Trim().TrimStart('[').TrimEnd(']').Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (long.TryParse(part.Trim().Trim('"'), out var id)) ids.Add(id);
        return ids;
    }

    /// <summary>Loads the people behind every <c>{{…fid_N.email}}</c>-style token of a step before it runs, so token evaluation (which is
    /// synchronous) can answer from memory.</summary>
    private async Task PrefetchUserTokenDataAsync(string? configJson, string payloadJson, string? executionPath, List<PipelineStep>? allSteps, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(configJson) || !configJson.Contains(".fid_", StringComparison.OrdinalIgnoreCase)) return;
        var matches = UserSubTokenRegex.Matches(configJson);
        if (matches.Count == 0) return;
        var userRepo = CurrentStepServices.GetService<IUserRepository>();
        if (userRepo == null) return;
        var wanted = new HashSet<long>();
        foreach (Match match in matches)
        {
            try { foreach (var id in ParseUserIds(EvaluateTokens("{{" + match.Groups[1].Value + "}}", payloadJson, executionPath, allSteps))) wanted.Add(id); }
            catch (Exception) { /* the token's own evaluation reports an unresolvable reference */ }
        }
        await PipelineUserFieldFilter.LoadAsync(userRepo, wanted, _userTokenInfo, _logger, ct);
    }

    private string ExpandUserSubTokens(string input, string payloadJson, string? executionPath, List<PipelineStep>? allSteps)
        => UserSubTokenRegex.Replace(input, match =>
        {
            string raw;
            try { raw = EvaluateTokens("{{" + match.Groups[1].Value + "}}", payloadJson, executionPath, allSteps); }
            catch (Exception) { return match.Value; }
            var ids = ParseUserIds(raw);
            if (ids.Count == 0) return string.IsNullOrWhiteSpace(raw) ? string.Empty : match.Value; // not a user id: an ordinary object property
            var property = match.Groups[2].Value.ToLowerInvariant();
            return string.Join(", ", ids.Select(id =>
            {
                if (property == "id") return id.ToString(CultureInfo.InvariantCulture);
                return _userTokenInfo.TryGetValue(id, out var info) ? PipelineUserFieldFilter.DetailOf(id, info, property) : string.Empty;
            }));
        });

    /// <summary>A User / MultiUser field (Record Owner, Last Modified By, a picked user) is stored and carried through steps as a user id.
    /// Mapped into a text-like field, that id would read as "40021"; this swaps each such token for the person's name, as the record
    /// table shows it. Mapped into a User field the id is kept, since that is what the field stores. Into a text field a number, a
    /// checkbox and a date also read as text (see <see cref="QuickbaseText"/>).</summary>
    private async Task<string?> RenderUserTokensForTextAsync(
        string? input, AppField destination, string payloadJson, string? executionPath, List<PipelineStep>? allSteps,
        IAppFieldRepository fieldRepo, IAppTableRepository tableRepo, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains("{{", StringComparison.Ordinal)) return input;
        // A formula reads its fields as values (a user as its id); rewriting tokens inside it would break the formula.
        if (PipelineFormulaValue.IsFormula(input)) return input;
        if (destination.TypeCode is "User" or "MultiUser" or "Formula_User" or "Formula_ListUser") return input;
        var tokens = Regex.Matches(input, @"\{\{[^{}]*\}\}").Select(m => m.Value).Distinct().ToList();
        foreach (var token in tokens)
        {
            // Which field a token reads is fixed by the pipeline, not by the record, so it is worked out once per run (a loop
            // evaluates the same mapping for every record).
            if (!_tokenSourceFieldCache.TryGetValue(token, out var source))
            {
                try { source = (await ResolveTokenSourceFieldAsync(token, payloadJson, allSteps, fieldRepo, tableRepo, ct)).Field; }
                catch (Exception) { continue; } // an unresolvable source is reported by the normal token evaluation
                _tokenSourceFieldCache[token] = source;
            }
            if (source is null) continue;
            if (source.TypeCode is not ("User" or "MultiUser" or "Formula_User" or "Formula_ListUser"))
            {
                // A number, checkbox or date read into a text field reads as Quickbase writes it there: a number as a float ("7.0"), a
                // checkbox as "True" / "False"; a date in the app's own date format (App settings › Formatting, user decision 2026-12-10).
                // A duration copied into a Duration field goes through as Quickbase carries it, whole milliseconds (the field reads a
                // mapped number as milliseconds, see QuickbaseRecordValue).
                if (PlainTokenRegex.IsMatch(token)
                    && FormulaFilterSorter.EffectiveTypeCode(source) is { } sourceType && QuickbaseTextKind(sourceType) is { } kind
                    && (IsTextDestination(destination) || (kind == "Duration" && IsDurationDestination(destination))))
                {
                    var value = EvaluateTokens(token, payloadJson, executionPath, allSteps);
                    // The previous record exists only for a replaced record: an added / deleted record's previous checkbox is
                    // empty in Quickbase ({{a.$prev.flag}} = "", live, Test app, 2026-12-10), not "False".
                    if (kind == "Boolean" && PreviousRecordTokenRegex.IsMatch(token)
                        && EvaluateTokens(PreviousRecordTokenRegex.Replace(token, ".action"), payloadJson, executionPath, allSteps) != "Replace")
                    {
                        input = input.Replace(token, string.Empty);
                        continue;
                    }
                    // A field a Create / Update Record step did not set reads empty, a checkbox too (not "False" as a trigger's unset checkbox).
                    if (string.IsNullOrEmpty(value) && QuickbaseMappedText.IsRecordActionOutput(token, payloadJson))
                    {
                        input = input.Replace(token, string.Empty);
                        continue;
                    }
                    // A Create Record output reads as the value the step was given (see QuickbaseMappedText).
                    if (kind is "Number" or "Time" or "Duration" or "MultiSelect" && QuickbaseMappedText.Lookup(token, payloadJson) is { } given)
                    {
                        input = input.Replace(token, given);
                        continue;
                    }
                    var app = kind is "Date" or "DateTime" ? await DestinationAppAsync(destination, tableRepo, ct) : null;
                    input = input.Replace(token, QuickbaseText(kind, value, app));
                }
                continue;
            }

            var raw = EvaluateTokens(token, payloadJson, executionPath, allSteps);
            if (string.IsNullOrWhiteSpace(raw)) { input = input.Replace(token, string.Empty); continue; }
            var ids = new List<long>();
            foreach (var part in raw.TrimStart('[').TrimEnd(']').Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (long.TryParse(part.Trim().Trim('"'), out var id)) ids.Add(id);
            if (ids.Count == 0) continue; // already a name / free text
            var names = await CurrentStepServices.GetRequiredService<IUserRepository>().GetNamesByIdsAsync(ids, ct);
            input = input.Replace(token, string.Join(", ", ids.Select(id => names.TryGetValue(id, out var n) ? n : id.ToString())));
        }
        return input;
    }

    private static readonly Regex PreviousRecordTokenRegex = new(@"(?<=\._metadata\.record)\.previous\.[A-Za-z0-9_\.\[\]]+", RegexOptions.Compiled);

    private static readonly Regex PlainTokenRegex = new(@"^\{\{\s*[A-Za-z0-9_\.\[\]]+\s*\}\}$", RegexOptions.Compiled);

    private static bool IsTextDestination(AppField destination) => destination.TypeCode is "Text" or "TextMultiLine" or "RichText";

    private static bool IsDurationDestination(AppField destination) => string.Equals(destination.TypeCode, "Duration", StringComparison.OrdinalIgnoreCase);

    /// <summary>How a value of this field type is written into text: "Number", "Boolean", "Date", "DateTime", "Time", "Duration"; null = as it is.</summary>
    internal static string? QuickbaseTextKind(string typeCode) => typeCode switch
    {
        "Number" or "Currency" or "Percent" or "Rating" or "Formula_Number" => "Number",
        "Boolean" or "Formula_Bool" => "Boolean",
        "Date" or "Formula_Date" => "Date",
        "DateTime" or "Formula_DateTime" => "DateTime",
        "Time" => "Time",
        "Duration" or "Formula_Duration" => "Duration",
        "MultiSelect" => "MultiSelect",
        _ => null
    };

    /// <summary>A value as Quickbase writes it into text (a number as a float: 7 → "7.0", 6.25 → "6.25"; a checkbox "True" / "False",
    /// unset = "False", a time of day "10:30 AM", a duration in milliseconds); a date / date-time in the app's date format, a date-time at the
    /// app zone's wall clock. Empty stays empty.</summary>
    internal static string QuickbaseText(string kind, string? value, App? app)
    {
        var text = value?.Trim() ?? string.Empty;
        switch (kind)
        {
            case "MultiSelect":
                // A record's multi-choice value is Quickbase text with ";" between the choices ({{a.multi_choice}} = "Red;Blue",
                // {{a.multi_choice[0]}} = "R", live run, Test app, 2026-12-11); PowerBase stores a JSON array.
                return PipelineChoiceValues.ToQuickbaseText(text);
            case "Boolean":
                return text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1" || text.Equals("yes", StringComparison.OrdinalIgnoreCase) ? "True" : "False";
            case "Number":
                if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return text;
                var plain = number.ToString("0.############################", CultureInfo.InvariantCulture);
                return plain.Contains('.') ? plain : plain + ".0";
            case "Time":
                // Quickbase writes a time of day as "10:30 AM" (live run, Test app, 2026-12-10).
                return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var time)
                    ? DateTime.MinValue.Add(time).ToString("h:mm tt", CultureInfo.InvariantCulture) : text;
            case "Duration":
                // Quickbase writes a duration as whole milliseconds (1.5 days → "129600000", live run, Test app, 2026-12-10); a
                // PowerBase duration is stored in minutes.
                return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes)
                    ? Math.Round(minutes * 60000m, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) : text;
            case "Date":
            case "DateTime":
                if (text.Length == 0) return text;
                var formatting = DisplayValueFormatter.ParseAppFormatting(app?.Formatting);
                var zone = AppTimeZone.ResolveOrUtc(app?.TimeZoneId);
                return DisplayValueFormatter.Format(text, kind, null, formatting, zone: zone) ?? text;
            default:
                return text;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, App?> _destinationAppCache = new();

    /// <summary>The app of the table a value is written to: its date format and time zone (cached per run).</summary>
    private async Task<App?> DestinationAppAsync(AppField destination, IAppTableRepository tableRepo, CancellationToken ct)
    {
        if (_destinationAppCache.TryGetValue(destination.AppTableId, out var cached)) return cached;
        App? app = null;
        try
        {
            if (CurrentStepServices.GetService<IAppRepository>() is { } apps)
                app = await apps.GetByIdAsync((await tableRepo.GetByIdAsync(destination.AppTableId, ct)).AppId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the app formatting of table {TableId}; dates are written in the default format.", destination.AppTableId);
        }
        _destinationAppCache[destination.AppTableId] = app;
        return app;
    }

    private async Task<(string Category, AppField? Field)> ResolveTokenSourceFieldAsync(
        string? token,
        string payloadJson,
        List<PipelineStep>? allSteps,
        IAppFieldRepository fieldRepo,
        IAppTableRepository tableRepo,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return ("TEXT", null);
        // A field of the record a Reference points at ({{steps.ref.fid_R.fid_P}}) has the parent field's type.
        if (ReferenceParentCategory(token) is { } referenceParent) return referenceParent;
        var userSub = token.Trim();
        if (UserSubTokenRegex.Match(userSub) is { Success: true } userSubMatch && userSubMatch.Length == userSub.Length)
            return (userSubMatch.Groups[2].Value.Equals("id", StringComparison.OrdinalIgnoreCase) ? "NUMBER" : "TEXT", null);
        // One part of an Address ({{steps.ref.fid_7.city}}) is text.
        if (IsAddressSubToken(userSub)) return ("TEXT", null);
        // One part of a File field: its size is a number, the others text.
        if (IsFileSubToken(userSub)) return (userSub.Contains("file_size", StringComparison.OrdinalIgnoreCase) ? "NUMBER" : "TEXT", null);

        var trimmedToken = token.Trim();
        bool isDynamicToken = System.Text.RegularExpressions.Regex.IsMatch(trimmedToken, @"\{\{\s*(?:steps\.|trigger\.|variables\.|[a-zA-Z0-9_]+\.)");
        if (!isDynamicToken)
        {
            return ("TEXT", null); // Static literal value defaults to category TEXT
        }

        // Match {{steps.ref_1001.fid_5}}, {{steps.ref_loop.item.fid_5}}, {{ref_1001.fid_5}}, or {{trigger.fid_3}}
        var match = System.Text.RegularExpressions.Regex.Match(trimmedToken, @"\{\{\s*(?:steps\.)?([a-zA-Z0-9_]+)(?:\.[a-zA-Z0-9_]+)*\.([a-zA-Z0-9_]+)\s*\}\}");
        if (!match.Success)
        {
            match = System.Text.RegularExpressions.Regex.Match(trimmedToken, @"\{\{\s*(trigger)\.([a-zA-Z0-9_]+)\s*\}\}");
        }

        if (!match.Success)
        {
            throw new PipelineStepException($"Condition token '{token}' is malformed and could not be parsed.");
        }

        var stepRef = match.Groups[1].Value;
        var fieldRef = match.Groups[2].Value;

        // Handle Errors' "On Error" branch reads the error a step failed with ({{steps.ERROR.error_message}}): no step of the
        // PowerFlow, and its details (reference id, name, step, channel, message) are text.
        if (stepRef.Equals("ERROR", StringComparison.Ordinal)) return ("TEXT", null);

        PipelineStep? sourceStep = null;
        if (allSteps != null && allSteps.Count > 0)
        {
            if (stepRef.Equals("trigger", StringComparison.OrdinalIgnoreCase))
            {
                sourceStep = allSteps.FirstOrDefault(s => s.Type == "trigger");
            }
            else
            {
                sourceStep = allSteps.FirstOrDefault(s => string.Equals(s.RefId, stepRef, StringComparison.OrdinalIgnoreCase) || string.Equals(s.Id.ToString(), stepRef, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (sourceStep == null || string.IsNullOrWhiteSpace(sourceStep.ConfigJson))
        {
            if (allSteps == null || allSteps.Count == 0 || (sourceStep != null && sourceStep.Type == "trigger"))
            {
                return ("TEXT", null);
            }
            throw new PipelineStepException($"Source step '{stepRef}' referenced in condition token '{token}' could not be resolved.");
        }

        if (sourceStep.Subtype == "pipeline-called")
        {
            var value = ResolveCallableValue(trimmedToken, payloadJson, null, allSteps);
            return (value switch
            {
                bool => "BOOLEAN",
                byte or short or int or long or float or double or decimal => "NUMBER",
                _ => "TEXT"
            }, null);
        }

        // Search Records writes how many records it found ({{steps.x.count}}, "the search returned records"): a number, not a field.
        if (sourceStep.Subtype == "search-records" && fieldRef.Equals("count", StringComparison.OrdinalIgnoreCase)
            && System.Text.RegularExpressions.Regex.IsMatch(trimmedToken, @"^\{\{\s*(?:steps\.)?[a-zA-Z0-9_]+\.count\s*\}\}$"))
            return ("NUMBER", null);

        // If source step is a Loop step, resolve table metadata from its loopOverStepId step
        if (sourceStep.Type == "loop" || sourceStep.Subtype == "for-each")
        {
            string? loopOverStepId = null;
            using (var loopDoc = JsonDocument.Parse(sourceStep.ConfigJson))
            {
                var loopRoot = loopDoc.RootElement;
                if ((loopRoot.TryGetProperty("loopOverStepId", out var lProp) || loopRoot.TryGetProperty("LoopOverStepId", out lProp)) && lProp.ValueKind == JsonValueKind.String)
                {
                    loopOverStepId = lProp.GetString();
                }
            }

            if (string.IsNullOrEmpty(loopOverStepId))
            {
                throw new PipelineStepException($"Loop step '{stepRef}' referenced in condition token '{token}' does not have a valid target step (loopOverStepId).");
            }

            var collectionStep = allSteps?.FirstOrDefault(s => string.Equals(s.RefId, loopOverStepId, StringComparison.OrdinalIgnoreCase) || string.Equals(s.Id.ToString(), loopOverStepId, StringComparison.OrdinalIgnoreCase));
            if (collectionStep == null || string.IsNullOrWhiteSpace(collectionStep.ConfigJson))
            {
                throw new PipelineStepException($"Collection source step '{loopOverStepId}' referenced by loop step '{stepRef}' for token '{token}' could not be resolved.");
            }

            sourceStep = collectionStep;
        }

        Guid tablePublicId = Guid.Empty;
        string? connectionPublicId = null;
        using (var doc = JsonDocument.Parse(sourceStep.ConfigJson))
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("tableId", out var tProp) ||
                root.TryGetProperty("tablePublicId", out tProp) ||
                root.TryGetProperty("TableId", out tProp) ||
                root.TryGetProperty("TablePublicId", out tProp))
            {
                if (tProp.ValueKind == JsonValueKind.String && Guid.TryParse(tProp.GetString(), out var g))
                {
                    tablePublicId = g;
                }
            }

            if (root.TryGetProperty("connectionPublicId", out var cProp) ||
                root.TryGetProperty("ConnectionPublicId", out cProp) ||
                root.TryGetProperty("connection", out cProp) ||
                root.TryGetProperty("Connection", out cProp))
            {
                if (cProp.ValueKind == JsonValueKind.String)
                {
                    connectionPublicId = cProp.GetString();
                }
            }
        }

        if (tablePublicId == Guid.Empty)
        {
            throw new PipelineStepException($"Table ID for source step '{sourceStep.RefId}' referenced in condition token '{token}' could not be found.");
        }

        IAppTableRepository effectiveTableRepo = tableRepo;
        IAppFieldRepository effectiveFieldRepo = fieldRepo;
        IDisposable? scopeToDispose = null;

        if (Guid.TryParse(connectionPublicId, out var connectionGuid) && !PipelineStepValidator.SystemConnectionIds.Contains(connectionGuid))
        {
            var resolvedTenantId = await _adminRepo.GetTenantIdByPublicIdAsync(connectionGuid, ct);
            if (resolvedTenantId.HasValue)
            {
                if (resolvedTenantId.Value != _queryContext.TenantId)
                {
                    var scope = _serviceScopeFactory.CreateScope();
                    scopeToDispose = scope;
                    var scopedQueryContext = scope.ServiceProvider.GetRequiredService<IQueryContext>();
                    scopedQueryContext.SetTenantId(resolvedTenantId.Value);
                    scopedQueryContext.IsPipelineExecution = _queryContext.IsPipelineExecution;
                    scopedQueryContext.PipelineDepth = _queryContext.PipelineDepth;
                    scopedQueryContext.PipelineChainJson = _queryContext.PipelineChainJson;
                    scopedQueryContext.SetUserIdentity(
                        _queryContext.UserId,
                        _queryContext.IsSuperAdmin,
                        _queryContext.UserName,
                        _queryContext.UserEmail,
                        _queryContext.Permissions,
                        _queryContext.TenantRole);

                    var scopedTenantRepo = scope.ServiceProvider.GetRequiredService<ITenantRepository>();
                    long actingUserId = _queryContext.UserId;
                    try
                    {
                        using var pDoc = JsonDocument.Parse(payloadJson);
                        if (pDoc.RootElement.TryGetProperty("_CreatedBy", out var cbProp) && cbProp.TryGetInt64(out var cbVal))
                        {
                            actingUserId = cbVal;
                        }
                    }
                    catch { }

                    var isMember = await scopedTenantRepo.IsActiveMemberAsync(actingUserId, ct);
                    if (!isMember)
                    {
                        throw new UnauthorizedAccessException($"Execution authority user {actingUserId} is not an active member of target tenant {resolvedTenantId.Value}.");
                    }

                    effectiveTableRepo = scope.ServiceProvider.GetRequiredService<IAppTableRepository>();
                    effectiveFieldRepo = scope.ServiceProvider.GetRequiredService<IAppFieldRepository>();
                }
            }
            else
            {
                var connectionScopeResolver = _serviceProvider.GetService<Connections.Common.ConnectionScopeResolver>();
                if (connectionScopeResolver != null)
                {
                    long actingUserId = _queryContext.UserId;
                    try
                    {
                        using var pDoc = JsonDocument.Parse(payloadJson);
                        if (pDoc.RootElement.TryGetProperty("_CreatedBy", out var cbProp) && cbProp.TryGetInt64(out var cbVal))
                        {
                            actingUserId = cbVal;
                        }
                    }
                    catch { }

                    var accountScope = await connectionScopeResolver.TryResolveForUserAsync(connectionGuid, actingUserId, ct);
                    if (accountScope != null)
                    {
                        var accountScopeHandle = await Connections.Common.TargetTenantScopeHelper.OpenAsync(_serviceScopeFactory, accountScope, ct);
                        scopeToDispose = accountScopeHandle;
                        effectiveTableRepo = accountScopeHandle.GetRequiredService<IAppTableRepository>();
                        effectiveFieldRepo = accountScopeHandle.GetRequiredService<IAppFieldRepository>();
                    }
                    else
                    {
                        throw new PipelineStepException($"Connection '{connectionGuid}' referenced by source step '{sourceStep.RefId}' could not be resolved or access was denied.");
                    }
                }
            }
        }

        try
        {
            var table = await effectiveTableRepo.GetByPublicIdAsync(tablePublicId, ct);
            if (table == null)
            {
                throw new PipelineStepException($"Table '{tablePublicId}' referenced in condition step could not be found in metadata.");
            }

            var fields = await effectiveFieldRepo.ListByTableAsync(table.Id, ct);
            if (fields == null || !fields.Any())
            {
                throw new PipelineStepException($"Fields for table '{table.Name}' could not be retrieved.");
            }

            AppField? matchedField = ResolvePipelineField(fieldRef, fields);

            if (matchedField == null)
            {
                throw new PipelineStepException($"Field metadata for token '{token}' (field '{fieldRef}') could not be resolved.");
            }

            return (PipelineFilterEvaluator.GetTypeCategory(matchedField), matchedField);
        }
        finally
        {
            scopeToDispose?.Dispose();
        }
    }

    public static AppField? ResolvePipelineField(string? fieldRef, IEnumerable<AppField>? fields)
    {
        if (string.IsNullOrWhiteSpace(fieldRef) || fields == null) return null;

        // 1. Primary canonical format: fid_<FID> (e.g. fid_3, fid_15, fid_6)
        if (fieldRef.StartsWith("fid_", StringComparison.OrdinalIgnoreCase) && int.TryParse(fieldRef.Substring(4), out var fidNum))
        {
            return fields.FirstOrDefault(f => f.Fid == fidNum);
        }

        // 2. Direct numeric FID
        if (int.TryParse(fieldRef, out var directFid))
        {
            return fields.FirstOrDefault(f => f.Fid == directFid);
        }

        // 3. Fallback: match by Name, Label, PhysicalColumnName, or fid_<Id>
        return fields.FirstOrDefault(f =>
            string.Equals(f.Name, fieldRef, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.Label, fieldRef, StringComparison.OrdinalIgnoreCase) ||
            (f.IsSystem && string.Equals(f.PhysicalColumnName, fieldRef, StringComparison.OrdinalIgnoreCase)) ||
            $"fid_{f.Id}".Equals(fieldRef, StringComparison.OrdinalIgnoreCase));
    }

    private PowerBase.Formula.FormulaEngine? _fallbackFormulaEngine;

    /// <summary>The app's formula engine (the one every other formula runs on), from the step's services.</summary>
    private PowerBase.Formula.FormulaEngine StepFormulaEngine =>
        CurrentStepServices.GetService<PowerBase.Formula.FormulaEngine>() ?? (_fallbackFormulaEngine ??= new PowerBase.Formula.FormulaEngine());

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _formulaAppIds = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TimeZoneInfo> _formulaZones = new();

    /// <summary>The evaluation options a step value's formula runs with, built as the record formulas build them (FormulaProjector):
    /// the clock, the acting user and the user directory, the fields' types, the PowerFlow's app and the frontend's URLs. A step value
    /// belongs to no table, so TableId is empty.</summary>
    private PowerBase.Formula.Evaluation.EvaluationOptions FormulaEvaluationOptions(IReadOnlyList<AppField> fields, List<PipelineStep>? allSteps)
    {
        var services = CurrentStepServices;
        var query = services.GetService<IQueryContext>() ?? _queryContext;
        var users = services.GetService<IUserRepository>();
        var runtime = services.GetService<IFormulaRuntimeContext>();
        return new PowerBase.Formula.Evaluation.EvaluationOptions
        {
            UtcNow = DateTime.UtcNow,
            TimeZone = FormulaTimeZone(allSteps, services),
            UserLookup = users is null ? null : new FormulaUserDirectory(users).Lookup,
            FieldTypes = FormulaTypeMap.FieldTypesByFid(fields),
            CurrentUser = query.UserId > 0
                ? new PowerBase.Formula.Types.UserRef(query.UserId.ToString(CultureInfo.InvariantCulture), query.UserEmail, query.UserName)
                : null,
            AppId = FormulaAppId(allSteps, services),
            TableId = string.Empty,
            UrlRoot = runtime?.UrlRoot ?? string.Empty,
            ReturnUrl = runtime?.ReturnUrl ?? string.Empty,
        };
    }

    /// <summary>The time zone of the PowerFlow's app, looked up once per PowerFlow: a step value that reads the hour or day of a timestamp, or
    /// builds one from a date and a time, works in the zone the app's records do. UTC when it cannot be read.</summary>
    private TimeZoneInfo FormulaTimeZone(List<PipelineStep>? allSteps, IServiceProvider services)
    {
        var pipelineId = allSteps?.FirstOrDefault(s => s.PipelineId > 0)?.PipelineId ?? 0;
        if (pipelineId <= 0) return TimeZoneInfo.Utc;
        return _formulaZones.GetOrAdd(pipelineId, id =>
        {
            try
            {
                var pipeline = _pipelineRepo.GetByIdAsync(id).GetAwaiter().GetResult();
                var apps = services.GetService<IAppRepository>();
                return pipeline is null || apps is null
                    ? TimeZoneInfo.Utc
                    : PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc(apps.GetTimeZoneIdByIdAsync(pipeline.AppId).GetAwaiter().GetResult());
            }
            catch (Exception)
            {
                return TimeZoneInfo.Utc;
            }
        });
    }

    /// <summary>The PowerFlow's app public id (what AppID() returns), looked up once per PowerFlow. The evaluator is synchronous, so the
    /// lookup blocks, as FormulaProjector's does.</summary>
    private string FormulaAppId(List<PipelineStep>? allSteps, IServiceProvider services)
    {
        var pipelineId = allSteps?.FirstOrDefault(s => s.PipelineId > 0)?.PipelineId ?? 0;
        if (pipelineId <= 0) return string.Empty;
        return _formulaAppIds.GetOrAdd(pipelineId, id =>
        {
            try
            {
                var pipeline = _pipelineRepo.GetByIdAsync(id).GetAwaiter().GetResult();
                var apps = services.GetService<IAppRepository>();
                return pipeline is null || apps is null ? string.Empty : apps.GetPublicIdByIdAsync(pipeline.AppId).GetAwaiter().GetResult().ToString();
            }
            catch (Exception)
            {
                return string.Empty;
            }
        });
    }

    /// <summary>One field a formula reads. A field with no value is blank in the formula (the formula decides what blank means),
    /// where a plain reference to it would fail the step.</summary>
    private string? ResolveFormulaToken(string token, string payloadJson, string? executionPath, List<PipelineStep>? allSteps)
    {
        if (string.IsNullOrEmpty(payloadJson)) return null;
        try
        {
            var value = EvaluateTokens(token, payloadJson, executionPath, allSteps);
            return value == token ? null : value;
        }
        catch (PipelineStepException)
        {
            return null;
        }
    }

    private string EvaluateTokens(string? input, string payloadJson, string? executionPath = null, List<PipelineStep>? allSteps = null)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        // A value written as a formula: each field it reads is resolved like any reference, then the formula runs on them.
        if (PipelineFormulaValue.IsFormula(input))
            return PipelineFormulaValue.Evaluate(input, token => ResolveFormulaToken(token, payloadJson, executionPath, allSteps),
                StepFormulaEngine, fields => FormulaEvaluationOptions(fields, allSteps));
        if (string.IsNullOrEmpty(payloadJson)) return input;
        if (input.Contains(".fid_", StringComparison.OrdinalIgnoreCase))
        {
            input = ExpandReferenceParentTokens(input, payloadJson, executionPath, allSteps);
            input = ExpandUserSubTokens(input, payloadJson, executionPath, allSteps);
            input = ExpandAddressSubTokens(input, payloadJson, executionPath, allSteps);
            input = ExpandFileSubTokens(input, payloadJson, executionPath, allSteps);
        }
        // Callable metadata is part of its durable output; HTTP request metadata is stored separately.
        if (input.Contains("._metadata.", StringComparison.Ordinal))
        {
            using var metadataPayload = JsonDocument.Parse(payloadJson);
            input = Regex.Replace(input, @"(?<=\{\{)\s*(?:steps\.)?([A-Za-z][A-Za-z0-9_]*)\._metadata\.", match =>
            {
                var reference = match.Groups[1].Value;
                var root = metadataPayload.RootElement;
                var hasOutputMetadata = root.TryGetProperty("steps", out var outputs) && outputs.ValueKind == JsonValueKind.Object
                    && outputs.TryGetProperty(reference, out var output) && output.ValueKind == JsonValueKind.Object
                    && output.TryGetProperty("_metadata", out _);
                if (reference == "trigger" && root.TryGetProperty("trigger", out var triggerOutput)
                    && triggerOutput.ValueKind == JsonValueKind.Object && triggerOutput.TryGetProperty("_metadata", out _)) hasOutputMetadata = true;
                var hasRequestMetadata = root.TryGetProperty("request_metadata", out var requestMetadata)
                    && requestMetadata.ValueKind == JsonValueKind.Object && requestMetadata.TryGetProperty(reference, out _);
                return hasOutputMetadata && !hasRequestMetadata ? match.Value : $" request_metadata.{reference}.";
            });
        }

        var callableTrigger = allSteps?.FirstOrDefault(step => step.Subtype == "pipeline-called" && step.Type == "trigger");
        if (callableTrigger != null)
        {
            var definition = CallablePipelineDefinition.ValidateConfig(callableTrigger.ConfigJson, false);
            foreach (Match reference in Regex.Matches(input, @"\{\{\s*(?:steps\.)?([A-Za-z][A-Za-z0-9_]*)\.([A-Za-z][A-Za-z0-9_]*)"))
            {
                if ((reference.Groups[1].Value == callableTrigger.RefId || reference.Groups[1].Value == "trigger") &&
                    reference.Groups[2].Value != "calling_pipeline" &&
                    !definition.Arguments.Contains(reference.Groups[2].Value, StringComparer.Ordinal))
                    throw new PipelineStepException($"Callable argument '{reference.Groups[2].Value}' no longer exists.");
            }
        }

        // Structured fallback for legacy compatibility
        if (!string.IsNullOrEmpty(executionPath) && allSteps != null)
        {
            var pathParts = executionPath.Split('/');
            foreach (var part in pathParts)
            {
                var loopStep = allSteps.FirstOrDefault(s => (s.RefId == part || string.Equals(s.Id.ToString(), part, StringComparison.OrdinalIgnoreCase)) && (s.Type == "loop" || s.Subtype == "for-each"));
                if (loopStep != null && !string.IsNullOrEmpty(loopStep.ConfigJson))
                {
                    try
                    {
                        using var loopDoc = JsonDocument.Parse(loopStep.ConfigJson);
                        var loopRoot = loopDoc.RootElement;
                        if ((loopRoot.TryGetProperty("loopOverStepId", out var loopOverProp) || loopRoot.TryGetProperty("LoopOverStepId", out loopOverProp)) && loopOverProp.ValueKind == JsonValueKind.String)
                        {
                            var loopOverStepId = loopOverProp.GetString();
                            if (!string.IsNullOrEmpty(loopOverStepId))
                            {
                                var targetStep = allSteps.FirstOrDefault(s => string.Equals(s.Id.ToString(), loopOverStepId, StringComparison.OrdinalIgnoreCase) || string.Equals(s.RefId, loopOverStepId, StringComparison.OrdinalIgnoreCase));
                                if (targetStep != null)
                                {
                                    // Quickbase's {{metadata.x.loop.index}} is the position of the current item in the loop over x.
                                    var targetRef = $@"(?:\bsteps\.)?(?:{Regex.Escape(targetStep.RefId)}|{Regex.Escape(targetStep.Id.ToString())})";
                                    input = Regex.Replace(input, targetRef + @"\._metadata\.loop\.index\b", $"steps.{loopStep.RefId}.index", RegexOptions.IgnoreCase);
                                    // A bulk trigger's record Metadata (action, previous values) is the current record's inside its loop.
                                    if (targetStep.Subtype == "new-bulk-event")
                                        input = Regex.Replace(input, targetRef + @"\._metadata\.record\b", $"steps.{loopStep.RefId}.item._metadata.record", RegexOptions.IgnoreCase);
                                    var targetPattern = targetRef + @"(?=\.(?!(?:records|count|_metadata)\b)[a-zA-Z0-9_]+)";
                                    input = Regex.Replace(input, targetPattern, $"steps.{loopStep.RefId}.item", RegexOptions.IgnoreCase);
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Ignore config parsing errors
                    }
                }
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;

            var contextDict = new Dictionary<string, object>();
            var stepsDict = new StepsDictionary();
            contextDict["steps"] = stepsDict;

            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name == "steps")
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var sProp in prop.Value.EnumerateObject())
                            {
                                stepsDict[sProp.Name] = sProp.Value;
                            }
                        }
                    }
                    else if (prop.Name == "trigger")
                    {
                        contextDict["trigger"] = prop.Value;
                        stepsDict["trigger"] = prop.Value;
                    }
                    else
                    {
                        contextDict[prop.Name] = ConvertJsonElement(prop.Value)!;
                    }
                }
            }

            if (!stepsDict.ContainsKey("trigger"))
            {
                var triggerData = new Dictionary<string, object>();
                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (prop.Name.StartsWith("fid_") || prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase) || prop.Name.Equals("publicId", StringComparison.OrdinalIgnoreCase))
                        {
                            triggerData[prop.Name] = ConvertJsonElement(prop.Value)!;
                        }
                    }
                }
                contextDict["trigger"] = triggerData;
                stepsDict["trigger"] = triggerData;
            }

            // Webhook payloads carry the trigger reference at the root.  Keep it available as
            // {{steps.a.*}} (as well as {{steps.trigger.*}}) when evaluating later steps.
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("TriggerStepRefId", out var triggerRefElement)
                && triggerRefElement.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(triggerRefElement.GetString())
                && !stepsDict.ContainsKey(triggerRefElement.GetString()!)
                && stepsDict.TryGetValue("trigger", out var triggerValue))
            {
                stepsDict[triggerRefElement.GetString()!] = triggerValue;
            }

            // Normalize legacy un-prefixed step tokens (e.g. {{ref_9356.fid_6}} -> {{steps.ref_9356.fid_6}})
            input = System.Text.RegularExpressions.Regex.Replace(input, @"\{\{\s*([a-zA-Z0-9_]+)(\.[^|}]+?)(\s*\|.*)?\s*\}\}", match =>
            {
                var firstSegment = match.Groups[1].Value;
                var rest = match.Groups[2].Value;
                var filterPipe = match.Groups[3].Value;

                if (firstSegment.Equals("steps", StringComparison.OrdinalIgnoreCase) ||
                    firstSegment.Equals("trigger", StringComparison.OrdinalIgnoreCase) ||
                    firstSegment.Equals("ERROR", StringComparison.Ordinal) ||
                    firstSegment.Equals("variables", StringComparison.OrdinalIgnoreCase))
                {
                    return match.Value;
                }

                bool isValidStepRef = stepsDict.Keys.Any(k => string.Equals(k, firstSegment, StringComparison.OrdinalIgnoreCase));
                if (!isValidStepRef && allSteps != null)
                {
                    isValidStepRef = allSteps.Any(s => string.Equals(s.RefId, firstSegment, StringComparison.OrdinalIgnoreCase) ||
                                                       string.Equals(s.Id.ToString(), firstSegment, StringComparison.OrdinalIgnoreCase));
                }

                if (isValidStepRef)
                {
                    return "{{" + $"steps.{firstSegment}{rest}{filterPipe}" + "}}";
                }

                return match.Value;
            });

            // Older editor versions prefixed Make Request response properties with fid_.
            // Only translate that legacy spelling when the actual response has the
            // unprefixed property; record FIDs and real fid_* response keys stay intact.
            input = Regex.Replace(input, @"\{\{\s*steps\.([A-Za-z0-9_]+)\.fid_([A-Za-z_][A-Za-z0-9_]*)(?=[.\s|}])", match =>
            {
                var stepRef = match.Groups[1].Value;
                var property = match.Groups[2].Value;
                if (allSteps?.Any(step => step.RefId == stepRef && step.Subtype == "make-request") != true ||
                    !stepsDict.TryGetValue(stepRef, out var output) || output is not JsonElement response ||
                    response.ValueKind != JsonValueKind.Object || response.TryGetProperty("fid_" + property, out _) ||
                    !response.TryGetProperty(property, out _))
                    return match.Value;
                return match.Value.Replace(".fid_" + property, "." + property, StringComparison.Ordinal);
            });

            var context = new CustomTemplateContext(contextDict);
            context.MemberRenamer = member => member.Name;

            // Push default Scriban builtins
            context.PushGlobal(Scriban.TemplateContext.GetDefaultBuiltinObject());

            var scriptObject = new Scriban.Runtime.ScriptObject();
            foreach (var kvp in contextDict)
            {
                scriptObject.Add(kvp.Key, kvp.Value);
            }

            // Register Jinja-compatible filters as native custom delegates
            scriptObject.Import("to_string", new Func<object?, string>(val => val?.ToString() ?? string.Empty));
            scriptObject.Import("to_int", new Func<object?, object?>(val => {
                if (val == null) return null;
                if (val is bool b) return b ? 1 : 0;
                var str = val.ToString()?.Trim();
                if (string.IsNullOrEmpty(str)) return null;
                if (decimal.TryParse(str, out var d)) return (int)Math.Truncate(d);
                return null;
            }));
            scriptObject.Import("to_float", new Func<object?, object?>(val => {
                if (val == null) return null;
                var str = val.ToString()?.Trim();
                if (string.IsNullOrEmpty(str)) return null;
                if (double.TryParse(str, out var d)) return d;
                return null;
            }));
            scriptObject.Import("to_json", new Func<object, string>(val => JsonSerializer.Serialize(val)));
            scriptObject.Import("from_json", new Func<string, object?>(val => string.IsNullOrWhiteSpace(val) ? null : JsonSerializer.Deserialize<object>(val)));
            scriptObject.Import("join", new Func<System.Collections.IEnumerable, string, string>((list, sep) => {
                if (list == null) return string.Empty;
                var stringList = new List<string>();
                foreach (var item in list) stringList.Add(item?.ToString() ?? string.Empty);
                return string.Join(sep, stringList);
            }));
            scriptObject.Import("length", new Func<object, int>(val => {
                if (val == null) return 0;
                if (val is System.Collections.ICollection col) return col.Count;
                if (val is string str) return str.Length;
                if (val is JsonElement el)
                {
                    if (el.ValueKind == JsonValueKind.Array) return el.GetArrayLength();
                    if (el.ValueKind == JsonValueKind.Object) return el.EnumerateObject().Count();
                }
                return 0;
            }));
            scriptObject.Import("now", new Func<DateTime>(() => DateTime.UtcNow));
            scriptObject.Import("format_datetime", new Func<object, string, string>((val, format) => {
                if (val == null) return string.Empty;
                if (val is DateTime dt) return dt.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
                if (val is string str && DateTime.TryParse(str, out var dtParsed)) return dtParsed.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
                return val.ToString() ?? string.Empty;
            }));

            context.PushGlobal(scriptObject);

            try
            {
                var preprocessedInput = System.Text.RegularExpressions.Regex.Replace(input, @"\{\{((?:(?!\}\}).)*)\}\}", match =>
                {
                    var inner = match.Value;
                    return System.Text.RegularExpressions.Regex.Replace(inner, @"\|\s*(string|int|float)\b(?!\s*\.)", "| to_$1");
                });
                var fullTemplate = Scriban.Template.Parse(preprocessedInput);
                if (!fullTemplate.HasErrors)
                {
                    var rendered = fullTemplate.Render(context);
                    if (!rendered.Contains("[NOT_FOUND]"))
                    {
                        return rendered;
                    }
                }
            }
            catch
            {
                // Fallback to legacy regex replacement on error
            }

            var regex = new System.Text.RegularExpressions.Regex(@"\{\{\s*([a-zA-Z0-9_\[\]\.#]+)\s*\}\}");

            var result = regex.Replace(input, match =>
            {
                var path = match.Groups[1].Value;
                try
                {
                    var template = Scriban.Template.Parse("{?" + path + "?}");
                    var template2 = Scriban.Template.Parse("{{" + path + "}}");
                    if (template2.HasErrors) return match.Value;

                    var evaluatedStr = template2.Render(context);
                    if (evaluatedStr == "[NOT_FOUND]")
                    {
                        return match.Value;
                    }
                    return evaluatedStr;
                }
                catch
                {
                    return match.Value;
                }
            });

            bool isDynamicInput = System.Text.RegularExpressions.Regex.IsMatch(input.Trim(), @"\{\{\s*(?:steps\.|trigger\.|variables\.|[a-zA-Z0-9_]+\.)");
            if (isDynamicInput && (string.IsNullOrEmpty(result) || result.Contains("{{") || result.Contains("[NOT_FOUND]")))
            {
                throw new PipelineStepException($"Failed to resolve dynamic token '{input}' in PowerFlow step execution context.");
            }

            return result;
        }
        catch (PipelineStepException)
        {
            throw;
        }
        catch (Exception ex)
        {
            bool isDynamicInput = System.Text.RegularExpressions.Regex.IsMatch(input.Trim(), @"\{\{\s*(?:steps\.|trigger\.|variables\.|[a-zA-Z0-9_]+\.)");
            if (isDynamicInput)
            {
                throw new PipelineStepException($"Failed to resolve dynamic token '{input}' in PowerFlow step execution context: {ex.Message}");
            }
            return input;
        }
    }

    private object? ResolveCallableValue(string? input, string payloadJson, string? executionPath, List<PipelineStep>? allSteps)
    {
        // A complete field reference retains its JSON type; interpolated text remains text. One part of an address is read out of
        // the stored address, as text.
        if (IsAddressSubToken((input ?? "").Trim())) return EvaluateTokens(input, payloadJson, executionPath, allSteps);
        if (IsFileSubToken((input ?? "").Trim())) return EvaluateTokens(input, payloadJson, executionPath, allSteps);
        var match = Regex.Match(input ?? "",@"^\{\{\s*((?:steps\.|trigger\.|variables\.)?[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+)\s*\}\}$");
        if (!match.Success)
        {
            try { return EvaluateTokens(input, payloadJson, executionPath, allSteps); }
            catch (PipelineStepException ex)
            {
                // Replaying this immutable execution context cannot repair an invalid mapping.
                throw new PipelineMappingException($"Call argument could not be resolved: {ex.Message}", ex);
            }
        }
        var path = match.Groups[1].Value;
        if (allSteps?.Any(step => step.RefId == path.Split('.')[0]) == true) path = "steps." + path;
        using var document = JsonDocument.Parse(payloadJson);
        var value = document.RootElement;
        foreach (var segment in path.Split('.'))
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value))
                throw new PipelineMappingException($"Call argument reference '{input}' is missing from the execution context at '{segment}'. Check that the referenced step ran in this branch and its output contains the field. Automatic retry cannot repair this reference.", new KeyNotFoundException(segment));
        }
        return ConvertJsonElement(value.Clone());
    }

    private string? ResolvePath(JsonElement root, string path)
    {
        var parts = path.Split('.');
        var current = root;

        foreach (var part in parts)
        {
            var cleanPart = part;
            int? arrayIndex = null;

            var bracketIdx = part.IndexOf('[');
            if (bracketIdx >= 0)
            {
                cleanPart = part.Substring(0, bracketIdx);
                var endBracketIdx = part.IndexOf(']', bracketIdx);
                if (endBracketIdx > bracketIdx && int.TryParse(part.Substring(bracketIdx + 1, endBracketIdx - bracketIdx - 1), out var parsedIdx))
                {
                    arrayIndex = parsedIdx;
                }
            }

            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(cleanPart, out var nextProp))
            {
                current = nextProp;
            }
            else
            {
                if (parts.Length > 1)
                {
                    var lastSegment = parts[^1];
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(lastSegment, out var rootProp))
                    {
                        current = rootProp;
                        break;
                    }
                }
                return null;
            }

            if (arrayIndex.HasValue)
            {
                if (current.ValueKind == JsonValueKind.Array && arrayIndex.Value < current.GetArrayLength())
                {
                    current = current[arrayIndex.Value];
                }
                else
                {
                    return null;
                }
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString() ?? string.Empty,
            JsonValueKind.Number => current.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "",
            _ => current.GetRawText()
        };
    }

    private class StepsDictionary : Dictionary<string, object>
    {
    }

    private class CustomTemplateContext : Scriban.TemplateContext
    {
        private readonly Scriban.Runtime.IObjectAccessor _jsonAccessor = new JsonElementAccessor();
        private readonly Scriban.Runtime.IObjectAccessor _stepsAccessor;
        private readonly Scriban.Runtime.IObjectAccessor _proxyAccessor;

        public CustomTemplateContext(Dictionary<string, object> rootContext)
        {
            _stepsAccessor = new StepsDictionaryAccessor(rootContext);
            _proxyAccessor = new FallbackRootProxy(rootContext);
            // Scriban cuts every value it renders at 1,048,576 characters by default (and appends "..."). A token carries a
            // record's value as it is — a Rich Text with an embedded image is several MB — so a mapped value is never cut.
            LimitToString = 0;
        }

        protected override Scriban.Runtime.IObjectAccessor GetMemberAccessorImpl(object target)
        {
            if (target is JsonElement)
            {
                return _jsonAccessor;
            }
            if (target is StepsDictionary)
            {
                return _stepsAccessor;
            }
            if (target is FallbackRootProxy)
            {
                return _proxyAccessor;
            }
            return base.GetMemberAccessorImpl(target);
        }
    }

    private class StepsDictionaryAccessor : Scriban.Runtime.IObjectAccessor
    {
        private readonly Dictionary<string, object> _rootContext;

        public StepsDictionaryAccessor(Dictionary<string, object> rootContext)
        {
            _rootContext = rootContext;
        }

        public int GetMemberCount(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target)
        {
            return ((StepsDictionary)target).Count;
        }

        public IEnumerable<string> GetMembers(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target)
        {
            return ((StepsDictionary)target).Keys;
        }

        public bool HasMember(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, string member)
        {
            return true;
        }

        public bool TryGetValue(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, string member, out object value)
        {
            var dict = (StepsDictionary)target;
            if (dict.TryGetValue(member, out var val))
            {
                value = val;
                return true;
            }
            value = new FallbackRootProxy(_rootContext);
            return true;
        }

        public bool TrySetValue(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, string member, object value)
        {
            return false;
        }

        public bool HasIndexer => true;
        public Type IndexType => typeof(object);

        public bool TryGetItem(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, object indexer, out object value)
        {
            value = null!;
            if (indexer is string member)
            {
                return TryGetValue(context, span, target, member, out value);
            }
            return false;
        }

        public bool TrySetItem(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, object indexer, object value)
        {
            return false;
        }
    }

    private class FallbackRootProxy : Scriban.Runtime.IObjectAccessor
    {
        private readonly Dictionary<string, object> _rootContext;

        public FallbackRootProxy(Dictionary<string, object> rootContext)
        {
            _rootContext = rootContext;
        }

        public int GetMemberCount(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target) => 0;
        public IEnumerable<string> GetMembers(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target) => Enumerable.Empty<string>();
        public bool HasMember(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, string member) => true;

        public bool TryGetValue(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, string member, out object value)
        {
            if (_rootContext.TryGetValue(member, out var val))
            {
                value = val;
                return true;
            }

            if (_rootContext.TryGetValue("trigger", out var triggerObj))
            {
                if (triggerObj is JsonElement el && el.ValueKind == JsonValueKind.Object && el.TryGetProperty(member, out var prop))
                {
                    value = ConvertJsonElement(prop)!;
                    return true;
                }
                else if (triggerObj is Dictionary<string, object> dict && dict.TryGetValue(member, out var dictVal))
                {
                    value = dictVal;
                    return true;
                }
            }

            value = this;
            return true;
        }

        public bool TrySetValue(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, string member, object value) => false;
        public bool HasIndexer => true;
        public Type IndexType => typeof(object);

        public bool TryGetItem(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, object indexer, out object value)
        {
            value = null!;
            if (indexer is string member)
            {
                return TryGetValue(context, span, target, member, out value);
            }
            return false;
        }

        public bool TrySetItem(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, object indexer, object value) => false;

        private object? ConvertJsonElement(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                    return el.GetString();
                case JsonValueKind.Number:
                    if (el.TryGetInt32(out var i)) return i;
                    if (el.TryGetInt64(out var l)) return l;
                    if (el.TryGetDecimal(out var d)) return d;
                    return el.GetDouble();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Null:
                    return null;
                default:
                    return el;
            }
        }

        public override string ToString()
        {
            return "[NOT_FOUND]";
        }
    }

    private class JsonElementAccessor : Scriban.Runtime.IObjectAccessor
    {
        public int GetMemberCount(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target)
        {
            if (target is JsonElement el && el.ValueKind == JsonValueKind.Object)
            {
                int count = 0;
                foreach (var prop in el.EnumerateObject()) count++;
                return count;
            }
            return 0;
        }

        public IEnumerable<string> GetMembers(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target)
        {
            if (target is JsonElement el && el.ValueKind == JsonValueKind.Object)
            {
                return el.EnumerateObject().Select(p => p.Name);
            }
            return Enumerable.Empty<string>();
        }

        public bool HasMember(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, string member)
        {
            if (target is JsonElement el && el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty(member, out _)) return true;
                if (member.StartsWith("fid_") && el.TryGetProperty(member.Replace("fid_", "f_"), out _)) return true;
                if (member.StartsWith("f_") && el.TryGetProperty(member.Replace("f_", "fid_"), out _)) return true;
            }
            return false;
        }

        public bool TryGetValue(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, string member, out object value)
        {
            value = null!;
            if (target is JsonElement el && el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty(member, out var prop))
                {
                    value = ConvertJsonElement(prop)!;
                    return true;
                }
                if (member.StartsWith("fid_"))
                {
                    var physKey = member.Replace("fid_", "f_");
                    if (el.TryGetProperty(physKey, out var physProp))
                    {
                        value = ConvertJsonElement(physProp)!;
                        return true;
                    }
                }
                if (member.StartsWith("f_"))
                {
                    var stableKey = member.Replace("f_", "fid_");
                    if (el.TryGetProperty(stableKey, out var stableProp))
                    {
                        value = ConvertJsonElement(stableProp)!;
                        return true;
                    }
                }
                foreach (var p in el.EnumerateObject())
                {
                    if (string.Equals(p.Name, member, StringComparison.OrdinalIgnoreCase))
                    {
                        value = ConvertJsonElement(p.Value)!;
                        return true;
                    }
                }
            }
            // A mapping like `{{ steps.trigger.headers.name }}` references a property of each item
            // in an array (e.g. the webhook trigger's Headers, one {name, value} pair per request
            // header) rather than of a single object. Outside a loop there's no single item to pick,
            // so collect that property from every element and join them — e.g. two headers named
            // Content-Type and Authorization become "Content-Type, Authorization" — instead of
            // leaving the whole mapping unresolved.
            else if (target is JsonElement arr && arr.ValueKind == JsonValueKind.Array)
            {
                var collected = new List<string>();
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (TryGetValue(context, span, item, member, out var itemValue) && itemValue != null)
                        collected.Add(itemValue.ToString() ?? "");
                }
                if (collected.Count == 0) return false;
                value = string.Join(", ", collected);
                return true;
            }
            return false;
        }

        public bool TrySetValue(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, string member, object value)
        {
            return false;
        }

        public bool HasIndexer => true;

        public Type IndexType => typeof(object);

        public bool TryGetItem(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, object indexer, out object value)
        {
            value = null!;
            if (target is JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.Array && indexer is int idx)
                {
                    if (idx >= 0 && idx < el.GetArrayLength())
                    {
                        value = ConvertJsonElement(el[idx])!;
                        return true;
                    }
                }
                else if (el.ValueKind == JsonValueKind.Object && indexer is string member)
                {
                    if (el.TryGetProperty(member, out var prop))
                    {
                        value = ConvertJsonElement(prop)!;
                        return true;
                    }
                    if (member.StartsWith("fid_"))
                    {
                        var physKey = member.Replace("fid_", "f_");
                        if (el.TryGetProperty(physKey, out var physProp))
                        {
                            value = ConvertJsonElement(physProp)!;
                            return true;
                        }
                    }
                    if (member.StartsWith("f_"))
                    {
                        var stableKey = member.Replace("f_", "fid_");
                        if (el.TryGetProperty(stableKey, out var stableProp))
                        {
                            value = ConvertJsonElement(stableProp)!;
                            return true;
                        }
                    }
                    foreach (var p in el.EnumerateObject())
                    {
                        if (string.Equals(p.Name, member, StringComparison.OrdinalIgnoreCase))
                        {
                            value = ConvertJsonElement(p.Value)!;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        public bool TrySetItem(Scriban.TemplateContext context, Scriban.Parsing.SourceSpan span, object target, object indexer, object value)
        {
            return false;
        }

        private object? ConvertJsonElement(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                    return el.GetString();
                case JsonValueKind.Number:
                    if (el.TryGetInt32(out var i)) return i;
                    if (el.TryGetInt64(out var l)) return l;
                    if (el.TryGetDecimal(out var d)) return d;
                    return el.GetDouble();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Null:
                    return null;
                default:
                    return el;
            }
        }
    }

    private object? ParseRecordMappingValue(string value, AppField field, string? expression)
        => ParseRecordMappingValueWithFormat(value, field, expression, null);

    private object? ParseRecordMappingValueWithFormat(string value, AppField field, string? expression, string? dateFormat)
        => ParseRecordMappingValueInZone(value, field, expression, dateFormat, null);

    /// <summary>The mapping value as the field stores it. <paramref name="zone"/> is the app's time zone: a zone-less Date &amp; Time is that zone's wall clock
    /// (null stores it as written).</summary>
    private object? ParseRecordMappingValueInZone(string value, AppField field, string? expression, string? dateFormat, TimeZoneInfo? zone)
    {
        var label = !string.IsNullOrWhiteSpace(field.Label) ? field.Label : field.Name;
        // A Multi-select Text field stores a JSON array of its choices, as the record form saves it.
        if (string.Equals(field.TypeCode, "MultiSelect", StringComparison.OrdinalIgnoreCase))
            return PipelineChoiceValues.ToStoredMultiSelect(value, field.Settings);
        var quickbase = QuickbaseRecordValue.Read(value, field, label);
        if (quickbase.Handled) return quickbase.Value;
        try { return ParseValueTypeInZone(value, field.TypeCode, label, dateFormat, zone); }
        catch (FormatException ex) when (QuickbaseRecordValue.IsDateType(field.TypeCode))
        {
            throw new PipelineMappingException(QuickbaseRecordValue.InvalidDate(label, value), ex);
        }
        catch (FormatException ex)
        {
            // Refer to a dynamic source without recording its possibly sensitive value.
            var token = Regex.Match(expression ?? "", @"^\{\{\s*([A-Za-z0-9_.]+)\s*\}\}$");
            var source = token.Success ? $" from '{token.Groups[1].Value}'" : "";
            var phoneFormatted = Regex.IsMatch(value.Trim(), @"^\+?\d[\d\s().]*-\d[\d\s().-]*$") &&
                value.Count(char.IsDigit) >= 7;
            var kind = value.TrimStart().StartsWith('{') ? "an object" :
                value.TrimStart().StartsWith('[') ? "an array" :
                phoneFormatted ? "phone-formatted text" : "text that cannot be converted";
            var suggestion = phoneFormatted ? " Map phone values to a Phone or Text field." : "";
            throw new PipelineMappingException($"Field '{label}' requires a valid {field.TypeCode} value, but its mapping{source} returned {kind}.{suggestion}", ex);
        }
    }

    /// <summary>How a mapped date / time text is read: a value with an offset ("…Z" — a record's Date Created — or "+05:30") is
    /// converted to UTC, one without is taken as written. Read as local time, a UTC Date Created mapped into a Date &amp; Time
    /// field moved by the server's own offset (07:13 written as 12:43 on a server in India); a server running on UTC never saw it.</summary>
    private const DateTimeStyles WallClockStyles = DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;

    /// <summary>The parsed value as the wall-clock time a Date / Date &amp; Time / Time column stores (no time-zone kind).</summary>
    private static DateTime WallClock(DateTime parsed) => DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified);

    /// <summary>Time text that ends in a zone designator after the minutes / seconds: "...10:30Z", "...10:30:00+05:30". A bare date ("11-15-2026") never matches.</summary>
    private static readonly Regex ZoneDesignator = new(@":\d{2}(?:\.\d+)?\s*(?:Z|[+-]\d{2}:?\d{2})\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>A parsed Date / Date &amp; Time mapping value. A Date &amp; Time is an instant: text with a Z or an offset is that exact instant (already UTC in
    /// <paramref name="parsed"/>), text without a zone is the app zone's wall clock. A Date is a calendar day: the app zone's day for an instant, as written
    /// otherwise. Without a zone nothing is converted (the value is stored as written, as before).</summary>
    internal static DateTime DateValue(DateTime parsed, string text, string normalizedCode, TimeZoneInfo? zone)
    {
        var isDate = normalizedCode == "DATE";
        if (zone is null) return isDate ? WallClock(parsed).Date : WallClock(parsed);
        var hasZone = ZoneDesignator.IsMatch(text.Trim());
        if (isDate)
            return hasZone ? PowerBase.Domain.ValueObjects.AppTimeZone.ToLocal(DateTime.SpecifyKind(parsed, DateTimeKind.Utc), zone).Date : WallClock(parsed).Date;
        return hasZone
            ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
            : DateTime.SpecifyKind(PowerBase.Domain.ValueObjects.AppTimeZone.ToUtc(WallClock(parsed), zone), DateTimeKind.Utc);
    }

    private readonly Dictionary<long, TimeZoneInfo> _appZones = new();

    /// <summary>The zone of the table's app, read once per app by this engine.</summary>
    private async Task<TimeZoneInfo> AppZoneOfAsync(AppTable table, CancellationToken ct)
    {
        lock (_appZones) if (_appZones.TryGetValue(table.AppId, out var known)) return known;
        var zone = await PipelineCreateRecordRules.GetAppZoneAsync(table, CurrentStepServices, ct);
        lock (_appZones) _appZones[table.AppId] = zone;
        return zone;
    }

    private object? ParseValueType(string valueStr, string typeCode, string fieldName)
        => ParseValueTypeWithFormat(valueStr, typeCode, fieldName, null);

    private object? ParseValueTypeWithFormat(string valueStr, string typeCode, string fieldName, string? dateFormat)
        => ParseValueTypeInZone(valueStr, typeCode, fieldName, dateFormat, null);

    private object? ParseValueTypeInZone(string valueStr, string typeCode, string fieldName, string? dateFormat, TimeZoneInfo? zone)
    {
        if (string.IsNullOrWhiteSpace(valueStr)) return null;

        // Pipeline mappings commonly resolve values from tokens. Ignore accidental whitespace
        // around the resolved value while preserving all spacing inside it.
        valueStr = valueStr.Trim();

        var normalizedCode = typeCode.ToUpperInvariant();

        if (normalizedCode == "CHECKBOX" || normalizedCode == "BOOLEAN")
        {
            // true / false, 1 / 0, and the Yes / No a step's Select tab writes.
            if (PipelineChoiceValues.TryParseCheckbox(valueStr, out var bVal)) return bVal;
            throw new FormatException($"Validation error: cannot convert value to {typeCode} for field '{fieldName}'.");
        }
        if (new[] { "NUMERIC", "CURRENCY", "PERCENT", "INTEGER", "FLOAT", "NUMBER", "RATING", "DURATION" }.Contains(normalizedCode))
        {
            if (decimal.TryParse(valueStr, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var dVal) ||
                decimal.TryParse(valueStr, out dVal)) return dVal;
            throw new FormatException($"Validation error: cannot convert value to {typeCode} for field '{fieldName}'.");
        }
        if (new[] { "DATE", "DATE_TIME", "DATETIME", "TIMESTAMP" }.Contains(normalizedCode))
        {
            // A record's Date Created / Modified (and any DateTime) reaches a mapping as the JSON text of a
            // DateTime: ISO 8601 with up to seven fractional-second digits ("2026-10-08T05:57:12.3366667"),
            // which the whole-second formats alone rejected — so mapping a record's own timestamp into a
            // Date & Time field failed whenever the stored time had a fraction.
            var isoFormats = new[]
            {
                "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss.FFFFFFF",
                "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd"
            };
            var canonicalFormats = normalizedCode == "DATE" ? new[] { "yyyy-MM-dd" } : isoFormats;
            if (DateTime.TryParseExact(valueStr.Trim(), canonicalFormats, CultureInfo.InvariantCulture,
                WallClockStyles, out var dtVal)) return DateValue(dtVal, valueStr, normalizedCode, zone);
            // A Date field fed a full timestamp keeps its calendar day.
            if (normalizedCode == "DATE" && DateTime.TryParseExact(valueStr.Trim(), isoFormats, CultureInfo.InvariantCulture,
                WallClockStyles, out var dateFromTimestamp)) return DateValue(dateFromTimestamp, valueStr, "DATE", zone);

            var dotNetDateFormat = dateFormat?.ToUpperInvariant() switch
            {
                "MM-DD-YY" => "MM-dd-yy",
                "DD-MM-YYYY" => "dd-MM-yyyy",
                "DD-MM-YY" => "dd-MM-yy",
                "YYYY-MM-DD" => "yyyy-MM-dd",
                _ => "MM-dd-yyyy"
            };
            var localizedFormats = normalizedCode == "DATE"
                ? new[] { dotNetDateFormat, dotNetDateFormat.Replace('-', '/') }
                : new[] {
                    dotNetDateFormat + " h:mm tt", dotNetDateFormat + " h:mm:ss tt",
                    dotNetDateFormat + " HH:mm", dotNetDateFormat + " HH:mm:ss",
                    dotNetDateFormat.Replace('-', '/') + " h:mm tt",
                    dotNetDateFormat.Replace('-', '/') + " HH:mm",
                    dotNetDateFormat, dotNetDateFormat.Replace('-', '/')
                };
            if (DateTime.TryParseExact(valueStr.Trim(), localizedFormats, CultureInfo.InvariantCulture,
                WallClockStyles, out dtVal)) return DateValue(dtVal, valueStr, normalizedCode, zone);
            // The text of a DateTime formatted by the host ("10/8/2026 5:57:12 AM" — single-digit month/day,
            // which the fixed MM/dd patterns above reject). Tried last so the configured format always wins.
            if (DateTime.TryParse(valueStr.Trim(), CultureInfo.InvariantCulture, WallClockStyles, out dtVal))
                return DateValue(dtVal, valueStr, normalizedCode, zone);
            // Quickbase reads a date whose first part cannot be a month as day first: "25/12/2026" is 25 December 2026
            // (live Create Record run, Test app, 2026-12-10); "tomorrow" stays an invalid date.
            if (DateTime.TryParseExact(valueStr.Trim(), DayFirstFormats, CultureInfo.InvariantCulture, WallClockStyles, out dtVal))
                return DateValue(dtVal, valueStr, normalizedCode, zone);
            throw new FormatException($"Validation error: cannot convert value to {typeCode} for field '{fieldName}'.");
        }
        if (normalizedCode is "TIME" or "TIME_OF_DAY")
        {
            if (DateTime.TryParseExact(valueStr.Trim(), new[] { "HH:mm", "HH:mm:ss", "h:mm tt", "h:mm:ss tt" },
                CultureInfo.InvariantCulture, WallClockStyles, out var timeVal)) return WallClock(timeVal);
            // A time with fractional seconds, or a full timestamp (a record's Date Created mapped into a Time
            // field): keep the time of day.
            if (DateTime.TryParseExact(valueStr.Trim(), new[] { "HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss" },
                CultureInfo.InvariantCulture, WallClockStyles, out var timeFromStamp) ||
                DateTime.TryParse(valueStr.Trim(), CultureInfo.InvariantCulture, WallClockStyles, out timeFromStamp))
                return DateTime.Today.Add(WallClock(timeFromStamp).TimeOfDay);
            throw new FormatException($"Validation error: cannot convert value to {typeCode} for field '{fieldName}'.");
        }

        return valueStr; // Default to string
    }

    /// <summary>Day-first dates, tried only after every month-first reading failed (so "05/12/2026" stays 12 May).</summary>
    private static readonly string[] DayFirstFormats =
    [
        "d/M/yyyy", "d-M-yyyy", "d.M.yyyy", "d/M/yy", "d-M-yy",
        "d/M/yyyy H:mm", "d/M/yyyy h:mm tt", "d-M-yyyy H:mm", "d-M-yyyy h:mm tt", "d/M/yyyy H:mm:ss", "d-M-yyyy H:mm:ss"
    ];

    private object? ParseBulkUpsertValueType(string? valueStr, string? typeCode, string? settings = null)
        => ParseBulkUpsertValueInZone(valueStr, typeCode, settings, null);

    private object? ParseBulkUpsertValueInZone(string? valueStr, string? typeCode, string? settings, TimeZoneInfo? zone)
    {
        if (valueStr == null) return null;

        // A Multi-select Text field stores a JSON array of its choices, as the record form saves it.
        if (string.Equals(typeCode, "MultiSelect", StringComparison.OrdinalIgnoreCase))
            return PipelineChoiceValues.ToStoredMultiSelect(valueStr, settings);

        // Normalize resolved row values before merge-key lookup and persistence.
        // Trim only the edges; spaces within a value are meaningful.
        valueStr = valueStr.Trim();

        var normalizedCode = (typeCode ?? "TEXT").ToUpperInvariant();

        // Text types preserve empty string ""
        if (normalizedCode == "TEXT" ||
            normalizedCode == "TEXTMULTILINE" ||
            normalizedCode == "TEXT_MULTI_LINE" ||
            normalizedCode == "RICHTEXT" ||
            normalizedCode == "RICH_TEXT" ||
            normalizedCode == "EMAIL" ||
            normalizedCode == "URL" ||
            normalizedCode == "PHONE" ||
            normalizedCode == "PHONENUMBER" ||
            normalizedCode == "STRING")
        {
            return valueStr;
        }

        // For non-text types, empty / whitespace strings become null
        if (string.IsNullOrWhiteSpace(valueStr))
        {
            return null;
        }

        if (normalizedCode == "CHECKBOX" || normalizedCode == "BOOLEAN" || normalizedCode == "BOOL")
        {
            // true / false, 1 / 0, and the Yes / No a step's Select tab writes.
            if (PipelineChoiceValues.TryParseCheckbox(valueStr, out var bVal)) return bVal;
            return null;
        }

        if (new[] { "NUMERIC", "CURRENCY", "PERCENT", "INTEGER", "FLOAT", "NUMBER", "DECIMAL", "INT", "RATING", "DURATION" }.Contains(normalizedCode))
        {
            if (decimal.TryParse(valueStr, out var dVal)) return dVal;
            return null;
        }

        if (new[] { "DATE", "DATETIME", "DATE_TIME", "TIME", "TIME_OF_DAY", "TIMESTAMP" }.Contains(normalizedCode))
        {
            // A Date & Time is an instant: ISO text with a Z or an offset is exact, one without is the app zone's wall clock.
            if (zone is not null && normalizedCode is "DATETIME" or "DATE_TIME" or "TIMESTAMP"
                && PowerBase.Domain.ValueObjects.AppTimeZone.TryParseInstant(valueStr, zone, out var instant)) return instant;
            if (DateTime.TryParse(valueStr, out var dtVal)) return dtVal;
            return null;
        }

        return valueStr;
    }

    private class CreateRecordStepConfig
    {
        public string? TableId { get; set; }
        public List<FieldMapping>? FieldMappings { get; set; }
    }

    private class UpdateRecordStepConfig
    {
        public string? TableId { get; set; }
        public string? TargetRecordId { get; set; }
        public List<FieldMapping>? FieldMappings { get; set; }
    }

    private class DeleteRecordStepConfig
    {
        public string? TableId { get; set; }
        public string? TargetRecordId { get; set; }
    }

    private class StopStepConfig
    {
        [System.Text.Json.Serialization.JsonConverter(typeof(StringOrPrimitiveJsonConverter))]
        public string? Reason { get; set; }
    }

    private class ConditionStepConfig
    {
        [System.Text.Json.Serialization.JsonConverter(typeof(StringOrPrimitiveJsonConverter))]
        public string? LeftOperand { get; set; }
        public string? Operator { get; set; }
        [System.Text.Json.Serialization.JsonConverter(typeof(StringOrPrimitiveJsonConverter))]
        public string? RightOperand { get; set; }
        public List<ConditionRuleGroup>? RuleGroups { get; set; }
    }

    private class ConditionRuleGroup
    {
        public string LogicalOp { get; set; } = "OR";
        public List<ConditionRuleNode>? Rules { get; set; }
    }

    private class ConditionRuleNode
    {
        public string Type { get; set; } = "rule"; // "rule" or "nested"
        [System.Text.Json.Serialization.JsonConverter(typeof(StringOrPrimitiveJsonConverter))]
        public string? Left { get; set; }
        public string? Op { get; set; }
        [System.Text.Json.Serialization.JsonConverter(typeof(StringOrPrimitiveJsonConverter))]
        public string? Right { get; set; }
        /// <summary>The app's date format (MM-DD-YYYY, DD-MM-YYYY, …) a typed date on the right is written in.</summary>
        public string? FormatString { get; set; }
        public List<ConditionRuleGroup>? Groups { get; set; }
    }

    private class LoopStepConfig
    {
        public string? LoopOverStepId { get; set; }
        public int? MaxConcurrency { get; set; }
    }

    private class HandleErrorsStepConfig
    {
        public string? FallbackAction { get; set; }
    }

    /// <summary>meta.PipelineBulkEventRecord.Processed for a loop item whose own actions failed and that is skipped (not retried):
    /// 0 pending, 1 succeeded, 2 failed and still to be retried (an attempt interrupted by control flow / infrastructure),
    /// 3 failed and skipped. Pending reads only take 0 and 2, so a skipped record never blocks the ones after it.</summary>
    private const byte LoopItemFailedAndSkipped = 3;

    private TimeSpan _inlinePauseSpent = TimeSpan.Zero;

    /// <summary>Waits out a short pause inside the running job (see <see cref="PipelineExecutionOptions.PauseInlineMaxSeconds"/>).
    /// False — nothing waited — when the pause is too long or this attempt's inline budget is spent; the caller then releases
    /// the job to the queue to resume when due.</summary>
    private async Task<bool> TryWaitOutPauseInlineAsync(DateTime resumeDateUtc, CancellationToken ct)
    {
        var remaining = resumeDateUtc.ToUniversalTime() - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero) return true;
        if (_options.PauseInlineMaxSeconds <= 0 || remaining > TimeSpan.FromSeconds(_options.PauseInlineMaxSeconds) ||
            _inlinePauseSpent + remaining > TimeSpan.FromSeconds(_options.PauseInlineBudgetSeconds)) return false;
        _inlinePauseSpent += remaining;
        await Task.Delay(remaining, ct);
        return true;
    }

    private static bool IsControlFlowOrInfrastructureException(Exception ex)
    {
        if (ex is PipelineStopExecutionException ||
            ex is PowerBase.Domain.Exceptions.PipelineWaitException ||
            ex is OperationCanceledException ||
            ex is PipelineRecursionException)
        {
            return true;
        }

        // A SQL error that says "try again", not "this record is bad": the deadlock victim and a lost connection. The record is
        // left pending and the step is retried; treating it as the record's own failure would skip the record for good.
        for (var current = ex; current != null; current = current.InnerException)
        {
            var property = current.GetType().GetProperty("Number");
            if (property != null && property.GetValue(current) is int number && TransientSqlErrorNumbers.Contains(number))
                return true;
        }

        return false;
    }

    /// <summary>1205 deadlock victim; 64 / 233 / 10053 / 10054 / 10060 connection lost or refused; 10928 / 10929 / 40197 / 40501 /
    /// 40613 / 49918-49920 Azure SQL "busy / failing over, retry". Command timeouts (-2) are not here: a query that is too slow
    /// would only be slow again.</summary>
    private static readonly HashSet<int> TransientSqlErrorNumbers = new()
    {
        1205, 64, 233, 10053, 10054, 10060, 10928, 10929, 40197, 40501, 40613, 49918, 49919, 49920
    };

    public static bool IsCatchablePipelineStepError(Exception ex)
    {
        if (ex == null) return false;

        if (ex is PipelineRequestRejectedException) return true;
        if (ex is PowerBase.Domain.Exceptions.PipelineRemoteServiceException) return true;

        if (IsControlFlowOrInfrastructureException(ex))
        {
            return false;
        }

        if (ex is PipelineStopExecutionException ||
            ex is OperationCanceledException ||
            ex is PipelineRunRunningException ||
            ex is PowerBase.Domain.Exceptions.PipelineRecursionException ||
            ex is PowerBase.Domain.Exceptions.PipelineNonRetryableException)
        {
            return false;
        }

        var curr = ex.InnerException;
        while (curr != null)
        {
            if (curr is PipelineStopExecutionException ||
                curr is OperationCanceledException ||
                curr is PipelineRunRunningException ||
                curr is PowerBase.Domain.Exceptions.PipelineRecursionException ||
                curr is PowerBase.Domain.Exceptions.PipelineNonRetryableException)
            {
                return false;
            }
            curr = curr.InnerException;
        }

        if (ex is PowerBase.Domain.Exceptions.NotFoundException ||
            ex is PowerBase.Domain.Exceptions.ValidationException ||
            ex is PowerBase.Domain.Exceptions.UnauthorizedActionException ||
            ex is InvalidOperationException ||
            ex is ArgumentException ||
            ex is FormatException ||
            ex is KeyNotFoundException)
        {
            return true;
        }

        if (ex is System.Net.Http.HttpRequestException httpEx)
        {
            if (httpEx.InnerException is System.Net.Sockets.SocketException)
            {
                return false;
            }

            if (httpEx.StatusCode.HasValue)
            {
                var code = (int)httpEx.StatusCode.Value;
                if (code == 400 || code == 401 || code == 403 || code == 404 || code == 409)
                {
                    return true;
                }
                return false;
            }

            var msg = httpEx.Message;
            if (msg.Contains("status code 5") || msg.Contains("status code 429"))
            {
                return false;
            }

            if (msg.Contains("status code 400") || msg.Contains("status code 401") ||
                msg.Contains("status code 403") || msg.Contains("status code 404") ||
                msg.Contains("status code 409"))
            {
                return true;
            }

            return false;
        }

        return false;
    }

    public static string SanitizeErrorMessage(string? msg)
    {
        if (string.IsNullOrWhiteSpace(msg)) return "An error occurred during step execution.";
        var sanitized = msg;
        if (sanitized.Contains("Bearer ", StringComparison.OrdinalIgnoreCase))
            sanitized = System.Text.RegularExpressions.Regex.Replace(sanitized, @"Bearer\s+[A-Za-z0-9\-\._~\+\/]+=*", "Bearer [REDACTED]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (sanitized.Contains("Password=", StringComparison.OrdinalIgnoreCase))
            sanitized = System.Text.RegularExpressions.Regex.Replace(sanitized, @"Password=[^;]+", "Password=[REDACTED]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return sanitized;
    }


    private class MakeRequestStepConfig
    {
        public string? Url { get; set; }
        public string? Method { get; set; }
        public List<HttpHeader>? HeadersList { get; set; }
        public string? ContentType { get; set; }
        public string? Body { get; set; }
    }

    private class HttpHeader
    {
        public string? Name { get; set; }
        [System.Text.Json.Serialization.JsonConverter(typeof(StringOrPrimitiveJsonConverter))]
        public string? Value { get; set; }
    }

    private class PrepareBulkUpsertConfig
    {
        public List<string>? Fields { get; set; }
        public string? TableLabel { get; set; }
        public string? Table { get; set; }
        public string? TableId { get; set; }
        public string? TablePublicId { get; set; }
        public string? MergeField { get; set; }
        public string? MergeKeyFid { get; set; }
        public string? MergeKeyField { get; set; }
        public string? MergeKey { get; set; }

        public string? GetTableIdentifier() =>
            !string.IsNullOrWhiteSpace(TableLabel) ? TableLabel :
            !string.IsNullOrWhiteSpace(TablePublicId) ? TablePublicId :
            !string.IsNullOrWhiteSpace(TableId) ? TableId :
            !string.IsNullOrWhiteSpace(Table) ? Table : null;

        public string? GetMergeKeyIdentifier() =>
            !string.IsNullOrWhiteSpace(MergeField) ? MergeField :
            !string.IsNullOrWhiteSpace(MergeKeyFid) ? MergeKeyFid :
            !string.IsNullOrWhiteSpace(MergeKeyField) ? MergeKeyField :
            !string.IsNullOrWhiteSpace(MergeKey) ? MergeKey : null;
    }

    private class AddBulkUpsertRowConfig
    {
        public string? ParentUpsertStepRefId { get; set; }
        public string? BulkRecordSetStepId { get; set; }
        public string? ParentStepRefId { get; set; }
        public List<FieldMapping>? FieldMappings { get; set; }
        public Dictionary<string, object?>? RowValues { get; set; }

        public string? GetParentRefId() =>
            !string.IsNullOrWhiteSpace(ParentUpsertStepRefId) ? ParentUpsertStepRefId :
            !string.IsNullOrWhiteSpace(BulkRecordSetStepId) ? BulkRecordSetStepId :
            !string.IsNullOrWhiteSpace(ParentStepRefId) ? ParentStepRefId : null;
    }

    private class CommitBulkUpsertConfig
    {
        public string? ParentUpsertStepRefId { get; set; }
        public string? BulkRecordSetStepId { get; set; }
        public string? ParentStepRefId { get; set; }

        public string? GetParentRefId() =>
            !string.IsNullOrWhiteSpace(ParentUpsertStepRefId) ? ParentUpsertStepRefId :
            !string.IsNullOrWhiteSpace(BulkRecordSetStepId) ? BulkRecordSetStepId :
            !string.IsNullOrWhiteSpace(ParentStepRefId) ? ParentStepRefId : null;
    }

    private class UploadFileStepConfig
    {
        public string? FileUrl { get; set; }
        public string? FileSourceUrl { get; set; }
        public string? FileName { get; set; }
        public string? FileRecordStepId { get; set; }
        public List<SelectedFileField>? SelectedFileFields { get; set; }
        public string? TargetFileField { get; set; }
        /// <summary>"Record ID" mode (<see cref="PipelineRecordSource"/>): the record's Record ID or PublicId in the step's table.</summary>
        public string? TargetRecordId { get; set; }
    }

    private class SelectedFileField
    {
        public string? StepId { get; set; }
        public string? StepLabel { get; set; }
        public string? Field { get; set; }
    }

    public class BulkUpsertSession
    {
        public string TableLabel { get; set; } = string.Empty;
        public string MergeKeyFid { get; set; } = string.Empty;
        public AppTable? Table { get; set; }
        public IReadOnlyList<AppField>? Fields { get; set; }
        public AppField? MergeField { get; set; }
        public HashSet<long>? SelectedFieldFids { get; set; }
        /// <summary>Address parts the Prepare step selects (fid → city, zip…), written part by part.</summary>
        public Dictionary<long, List<string>>? SelectedAddressParts { get; set; }
        public List<Dictionary<long, object?>> Rows { get; set; } = new();

        public bool IsCommittable { get; set; } = true;
        public BulkUpsertSession? RootSession { get; set; }
        public BulkUpsertSession? DownstreamChildCollection { get; set; }
    }

    private class FieldMapping
    {
        public string? Field { get; set; }
        [System.Text.Json.Serialization.JsonConverter(typeof(StringOrPrimitiveJsonConverter))]
        public string? Value { get; set; }
        public string? FormatString { get; set; }
    }

    private static bool AreValuesEqual(object? val1, object? val2, string? typeCode)
    {
        if (val1 == null && val2 == null) return true;
        if (val1 == null || val2 == null) return false;

        var normalizedCode = (typeCode ?? "TEXT").ToUpperInvariant();

        if (new[] { "NUMERIC", "CURRENCY", "PERCENT", "INTEGER", "FLOAT", "NUMBER", "DECIMAL", "INT" }.Contains(normalizedCode))
        {
            if (decimal.TryParse(val1.ToString(), out var d1) && decimal.TryParse(val2.ToString(), out var d2))
            {
                return d1 == d2;
            }
        }

        if (new[] { "DATE", "DATETIME", "DATE_TIME", "TIME", "TIME_OF_DAY", "TIMESTAMP" }.Contains(normalizedCode))
        {
            if (DateTime.TryParse(val1.ToString(), out var dt1) && DateTime.TryParse(val2.ToString(), out var dt2))
            {
                return dt1 == dt2;
            }
        }

        if (normalizedCode == "BOOLEAN" || normalizedCode == "BOOL" || normalizedCode == "CHECKBOX")
        {
            if (bool.TryParse(val1.ToString(), out var b1) && bool.TryParse(val2.ToString(), out var b2))
            {
                return b1 == b2;
            }
        }

        return string.Equals(val1.ToString()?.Trim(), val2.ToString()?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The fields of the conditions in a search tree that are matched in memory (see PipelineQuickbaseTriggerFilter.SearchMemoryOperatorPrefix).</summary>
    internal static IEnumerable<long> SearchMemoryFids(FilterGroup? tree)
    {
        if (tree?.Nodes == null) yield break;
        foreach (var node in tree.Nodes)
        {
            if (node.Condition?.Operator?.StartsWith(PipelineQuickbaseTriggerFilter.SearchMemoryOperatorPrefix, StringComparison.Ordinal) == true)
                yield return node.Condition.FieldId;
            foreach (var fid in SearchMemoryFids(node.Group)) yield return fid;
        }
    }

    private static string MapUiOperatorToDbOperator(string? op)
    {
        if (string.IsNullOrWhiteSpace(op)) return "eq";
        var normalized = op.Trim().ToLowerInvariant().Replace('_', '-');
        return normalized switch
        {
            "is" => "eq",
            "is-not" => "ne",
            "greater-than" => "gt",
            "greater-than-or-equals" => "gte",
            "less-than" => "lt",
            "less-than-or-equals" => "lte",
            "is-after" => "gt",
            "is-on-or-after" => "gte",
            "is-before" => "lt",
            "is-on-or-before" => "lte",
            "contains" => "contains",
            "not-contains" => "notContains",
            "starts-with" => "startsWith",
            "not-starts-with" => "notStartsWith",
            "ends-with" => "endsWith",
            "not-ends-with" => "notEndsWith",
            "wildcard" => "wildcard",
            "not-wildcard" => "notWildcard",
            "includes" => "includes",
            "not-includes" => "notIncludes",
            "not-during" => "notDuring",
            "is-empty" => "isEmpty",
            "is-not-empty" => "isNotEmpty",
            "is-true" => "eq",
            "is-false" => "eq",
            // Spellings the validator and the in-memory evaluator accept (the Condition step's editor emits them) — without
            // these a saved Search Records rule was passed on unmapped and silently matched every record.
            "equals" or "=" => "eq",
            "not-equals" or "<>" or "!=" => "ne",
            ">" or "after" => "gt",
            ">=" or "greater-than-or-equal" or "on-or-after" => "gte",
            "<" or "before" => "lt",
            "<=" or "less-than-or-equal" or "on-or-before" => "lte",
            "is-blank" or "is-null" => "isEmpty",
            "is-not-blank" or "is-not-null" => "isNotEmpty",
            _ => normalized
        };
    }

    /// <summary>
    /// Search Records rules on a person's detail ("Record Owner → Email is x", "List Of Users → Screen name contains y"). The table
    /// stores user ids, so each rule is worked out over the people its column holds — read once per field — and becomes a condition
    /// on their ids (see <see cref="PipelineUserFieldFilter.BuildDbNode"/>). Null when there are none.
    /// </summary>
    private sealed record UserDetailFilters(IReadOnlyDictionary<TriggerFilterRule, FilterNode?> Conditions, IReadOnlyCollection<long> InMemoryFids);

    private async Task<UserDetailFilters?> ResolveUserDetailFilterRulesAsync(
        IReadOnlyList<TriggerFilterRule> rules, AppTable table, IReadOnlyList<AppField> fields, string payloadJson, string? executionPath,
        List<PipelineStep>? allSteps, IRecordRepository recordRepo, CancellationToken ct)
    {
        if (rules.Count == 0) return null;
        var resolved = new Dictionary<TriggerFilterRule, FilterNode?>(ReferenceEqualityComparer.Instance);
        var inMemoryFids = new HashSet<long>();
        var sqlIds = 0;
        var idsByField = new Dictionary<long, List<long>>();
        var userRepo = CurrentStepServices.GetService<IUserRepository>();
        foreach (var rule in rules)
        {
            if (!PipelineUserFieldFilter.TryResolveRule(rule, fields, out var field, out var detail) || !field.Fid.HasValue) continue;
            // A formula or lookup user field has no column to list its people from: its "wildcard match" is worked out over the app's users.
            if (PipelineUserFieldFilter.IsComputedUser(field))
            {
                resolved[rule] = await FormulaUserPersonConditionAsync(field, table, rule.Operator, EvaluateTokens(rule.Value, payloadJson, executionPath, allSteps), ct);
                continue;
            }
            if (!idsByField.TryGetValue(field.Id, out var ids))
            {
                // Every person the column holds — no limit, so "none of these people" is exact.
                var (values, _) = await recordRepo.GetDistinctFieldValuesAsync(table, field, int.MaxValue, null, ct);
                ids = values.SelectMany(PipelineUserFieldFilter.ParseUserIds).Distinct().ToList();
                idsByField[field.Id] = ids;
            }
            if (detail != "id") await PipelineUserFieldFilter.LoadAsync(userRepo, ids, _userTokenInfo, _logger, ct);
            var value = EvaluateTokens(rule.Value, payloadJson, executionPath, allSteps);
            var filter = PipelineUserFieldFilter.BuildDbFilter(field, detail, rule.Operator, value, ids, _userTokenInfo);
            resolved[rule] = filter.Node;
            // Too many ids for one SQL query (each is a parameter): the field is checked on each page of the search in memory
            // instead — the same streamed path as an encrypted field, so nothing is left out however many users or records.
            if (inMemoryFids.Contains(field.Fid.Value)) continue;
            if (sqlIds + filter.IdCount > PipelineUserFieldFilter.SqlIdBudget)
            {
                inMemoryFids.Add(field.Fid.Value);
                _logger.LogInformation("Search Records: the filter on {Detail} of field {FieldId} names {Count} users; it is checked in memory.",
                    detail, field.Fid, filter.IdCount);
            }
            else sqlIds += filter.IdCount;
        }
        return new UserDetailFilters(resolved, inMemoryFids);
    }

    /// <summary>"wildcard match" on a formula or lookup user field in Search Records: the users whose screen name, name or email matches (as
    /// a stored user field's does), as a condition on the ids the formula returns — "in" those users for a single user, "includes" any of them
    /// for a list; the negated operator the other way round. Nobody matching is a condition no user id meets.</summary>
    private async Task<FilterNode> FormulaUserPersonConditionAsync(AppField field, AppTable table, string? op, string? pattern, CancellationToken ct)
    {
        var (positive, negated) = PipelineUserFieldFilter.Split(op);
        var ids = new List<long>();
        var userRepo = CurrentStepServices.GetService<IUserRepository>();
        if (userRepo != null)
        {
            // Everyone the field could hold: the tenant's users (a user field may hold someone who is not a member of this app),
            // and the app's users as well.
            var candidates = new HashSet<Guid>();
            if (CurrentStepServices.GetService<ITenantRepository>() is { } tenants)
                foreach (var user in await tenants.ListUsersAsync(ct: ct)) candidates.Add(user.UserPublicId);
            if (CurrentStepServices.GetService<IAppUserRepository>() is { } appUsers)
                foreach (var user in await appUsers.ListByAppIdAsync(table.AppId, ct)) candidates.Add(user.UserPublicId);
            foreach (var publicId in candidates)
            {
                PipelineUserDetails person;
                try { person = PipelineUserDetails.From(await userRepo.GetByPublicIdAsync(publicId, ct)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { continue; /* a user that can no longer be read matches no record */ }
                // The same details a stored user field's "wildcard match" checks: screen name, name or email.
                if (new[] { person.ScreenName, person.Name, person.Email }.Any(text => PipelineFilterEvaluator.EvaluateConditionOperator(text ?? string.Empty, positive, pattern ?? string.Empty, "TEXT")))
                    ids.Add(person.Id);
            }
        }
        var idTexts = ids.Count == 0 ? new List<string> { "-1" } : ids.Distinct().Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList();
        var isList = PipelineUserFieldFilter.IsComputedUserList(field);
        return new FilterNode { Condition = new FilterCondition
        {
            FieldId = field.Fid!.Value,
            Operator = isList ? (negated ? "notIncludes" : "includes") : (negated ? "notIn" : "in"),
            Value = isList ? string.Join(",", idTexts) : JsonSerializer.Serialize(idTexts)
        }};
    }

    /// <summary>Conditions for the running Search Records step's rules on a person's detail, worked out by
    /// <see cref="ResolveUserDetailFilterRulesAsync"/> before it maps its filter (a null condition: every record passes the rule).
    /// Per async flow, so steps running side by side in a loop never see each other's.</summary>
    private readonly AsyncLocal<IReadOnlyDictionary<TriggerFilterRule, FilterNode?>?> _userDetailFilterRules = new();

    private FilterGroup? MapTriggerFilterGroupToDbFilterGroup(
        TriggerFilterGroup group,
        IReadOnlyList<AppField> fields,
        string payloadJson,
        string? executionPath = null,
        List<PipelineStep>? allSteps = null,
        string? logicOverride = null)
    {
        if (group?.Rules == null || !group.Rules.Any()) return null;

        var dbGroup = new FilterGroup
        {
            Logic = logicOverride ?? (group.LogicalOp?.ToLowerInvariant() == "or" ? "or" : "and"),
            Nodes = new List<FilterNode>()
        };

        foreach (var listedRule in group.Rules)
        {
            var rule = listedRule;
            if (rule == null || PipelineFilterEvaluator.IsRuleCompletelyBlank(rule)) continue;

            if (rule.Type == "nested")
            {
                if (rule.Groups != null)
                {
                    // The editor renders the rules in each nested box as AND and
                    // renders separate nested boxes as OR alternatives.
                    var nestedAlternatives = new FilterGroup
                    {
                        Logic = "or",
                        Nodes = new List<FilterNode>()
                    };
                    foreach (var subGroup in rule.Groups)
                    {
                        var mappedSub = MapTriggerFilterGroupToDbFilterGroup(subGroup, fields, payloadJson, executionPath, allSteps, "and");
                        if (mappedSub != null)
                        {
                            nestedAlternatives.Nodes.Add(new FilterNode { Group = mappedSub });
                        }
                    }
                    if (nestedAlternatives.Nodes.Any())
                    {
                        dbGroup.Nodes.Add(new FilterNode
                        {
                            Group = nestedAlternatives.Nodes.Count == 1
                                ? nestedAlternatives.Nodes[0].Group
                                : nestedAlternatives
                        });
                    }
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(rule.Field)) continue;

                // Quickbase's Search conditions the editor stores under their own names: "is today" (in a timezone) is "is" today,
                // "has value" / "has no value" are "is not empty" / "is empty".
                var quickbaseOp = PipelineQuickbaseTriggerFilter.Op(rule.Operator);
                if (quickbaseOp is "is-today" or "has-value" or "has-no-value")
                {
                    rule = new TriggerFilterRule
                    {
                        Field = rule.Field, Type = rule.Type, FormatString = rule.FormatString,
                        Operator = quickbaseOp switch { "is-today" => "is", "has-value" => "is-not-empty", _ => "is-empty" },
                        Value = quickbaseOp == "is-today" ? $"@relative-date|today|0|{(string.IsNullOrWhiteSpace(rule.TimeZone) ? "UTC" : rule.TimeZone)}" : rule.Value,
                        TimeZone = rule.TimeZone
                    };
                }

                if (_userDetailFilterRules.Value is { } userDetailRules && userDetailRules.TryGetValue(rule, out var userDetailNode))
                {
                    if (userDetailNode != null) dbGroup.Nodes.Add(userDetailNode);
                    continue;
                }

                // "is the current user": the user the step runs as. On a User List it means the list holds them.
                if (PipelineFilterEvaluator.IsCurrentUserOperator(rule.Operator, out var notCurrentUser))
                {
                    var userField = ResolvePipelineField(rule.Field, fields);
                    if (!userField.Fid.HasValue) continue;
                    var isUserList = userField.TypeCode is "MultiUser" or "Formula_ListUser" || PipelineUserFieldFilter.IsComputedUserList(userField);
                    var currentUserId = StepActingUserId;
                    dbGroup.Nodes.Add(notCurrentUser
                        ? new FilterNode { Group = PowerBase.Application.Reports.Queries.RunReport.RunReportQueryHandler.NotCurrentUserGroup(userField.Fid.Value, isUserList, currentUserId) }
                        : new FilterNode { Condition = new FilterCondition { FieldId = userField.Fid.Value, Operator = isUserList ? "includes" : "eq", Value = currentUserId.ToString(CultureInfo.InvariantCulture) } });
                    continue;
                }

                // One part of an Address ("Address: City") is the property of the stored address JSON.
                string? subField = null;
                AppField field;
                if (PipelineAddressFieldFilter.TryResolve(rule.Field, fields, out var addressField, out var addressPart))
                {
                    field = addressField;
                    subField = addressPart;
                }
                else field = ResolvePipelineField(rule.Field, fields);

                // "is between" a start and an end date (both included); "is not between": before the start, after the end, or blank —
                // the same records the trigger filters let through (see PipelineFilterEvaluator.IsBetweenOperator).
                if (field.Fid.HasValue && subField is null && PipelineFilterEvaluator.IsBetweenOperator(rule.Operator, out var notBetween))
                {
                    var category = PipelineFilterEvaluator.GetTypeCategory(field);
                    string Op(string dbOp) => category == "DATE" ? "date_" + dbOp : dbOp;
                    var from = PipelineFilterEvaluator.BetweenDate(EvaluateTokens(rule.Value, payloadJson, executionPath, allSteps), rule.FormatString);
                    var to = PipelineFilterEvaluator.BetweenDate(EvaluateTokens(rule.ValueEnd, payloadJson, executionPath, allSteps), rule.FormatString);
                    var edges = new List<FilterNode>();
                    if (MapCondition(field, null, Op(notBetween ? "lt" : "gte"), from, valueIsLikeEscaped: false, _logger) is { } startNode) edges.Add(startNode);
                    if (MapCondition(field, null, Op(notBetween ? "gt" : "lte"), to, valueIsLikeEscaped: false, _logger) is { } endNode) edges.Add(endNode);
                    if (notBetween)
                        edges.Add(new FilterNode { Condition = new FilterCondition { FieldId = field.Fid.Value, Operator = "isEmpty" } });
                    if (edges.Count > 0)
                        dbGroup.Nodes.Add(new FilterNode { Group = new FilterGroup { Logic = notBetween ? "or" : "and", Nodes = edges } });
                    continue;
                }

                // "matches regex", "more / less than n units ago": SQL cannot evaluate them, so they are matched in memory (Quickbase's
                // semantics). Left out of the SQL tree they used to match every record.
                if (field.Fid.HasValue && subField is null && PipelineQuickbaseTriggerFilter.IsSearchMemoryOperator(rule.Operator))
                {
                    dbGroup.Nodes.Add(new FilterNode { Condition = new FilterCondition
                    {
                        FieldId = field.Fid.Value,
                        Operator = PipelineQuickbaseTriggerFilter.SearchMemoryOperatorPrefix + PipelineQuickbaseTriggerFilter.Op(rule.Operator),
                        Value = EvaluateTokens(rule.Value, payloadJson, executionPath, allSteps)
                    } });
                    continue;
                }

                if (field.Fid.HasValue)
                {
                    var rawValue = rule.Value;
                    var dbOp = MapUiOperatorToDbOperator(rule.Operator);
                    var fieldCategory = PipelineFilterEvaluator.GetTypeCategory(field);
                    if (fieldCategory == "DATE")
                    {
                        dbOp = dbOp switch
                        {
                            "eq" => "date_eq",
                            "ne" => "date_ne",
                            "gt" => "date_gt",
                            "gte" => "date_gte",
                            "lt" => "date_lt",
                            "lte" => "date_lte",
                            _ => dbOp
                        };
                    }

                    if (rule.Operator == "is_true" || rule.Operator == "is-true")
                    {
                        rawValue = "true";
                    }
                    else if (rule.Operator == "is_false" || rule.Operator == "is-false")
                    {
                        rawValue = "false";
                    }

                    var evaluatedValue = EvaluateTokens(rawValue, payloadJson, executionPath, allSteps);
                    // A date typed in the filter's value field is written in the app's date format (31-12-2020 for DD-MM-YYYY).
                    if (fieldCategory == "DATE" && subField is null) evaluatedValue = PipelineFilterEvaluator.BetweenDate(evaluatedValue, rule.FormatString);
                    if (MapCondition(field, subField, dbOp, evaluatedValue, valueIsLikeEscaped: false, _logger) is { } node)
                        dbGroup.Nodes.Add(node);
                }
            }
        }

        return dbGroup.Nodes.Any() ? dbGroup : null;
    }

    /// <summary>One Search Records condition on a field, worded the way the trigger filters read it (see PipelineFilterSqlParityTests):
    /// a period, a blank value, a range, a time of day, a relative day, a checkbox, and "or blank" for a negated operator. Shared by the
    /// filter editor's rules and the Advanced Query (whose CT / SW values come already escaped for LIKE). Null when the rule holds for
    /// every record.</summary>
    internal static FilterNode? MapCondition(AppField field, string? subField, string dbOp, string? evaluatedValue, bool valueIsLikeEscaped, ILogger? logger)
    {
        var fieldCategory = PipelineFilterEvaluator.GetTypeCategory(field);
                // "is during" / "is not during": the period's window, start included and end excluded. A record without a date is
                // in no period, so it is left out by both — as the report filter does.
                if (dbOp is "during" or "notDuring")
                {
                    if (!RelativeFilterDate.IsPeriod(evaluatedValue))
                    {
                        // No period to be in: no record passes (as the trigger filters treat it).
                        logger?.LogWarning("Search Records rule on field {FieldId} has no period for '{Operator}'; no record matches it.", field.Fid, dbOp);
                        return MatchesNothing(field.Fid.Value);
                    }
                    var period = RelativeFilterDate.PeriodWindow(evaluatedValue!);
                    FilterNode Edge(string op, DateTime value) => new FilterNode
                    {
                        Condition = new FilterCondition { FieldId = field.Fid.Value, Operator = op, Value = value.ToString("O") }
                    };
                    var during = dbOp == "during";
                    return new FilterNode { Group = new FilterGroup
                    {
                        Logic = during ? "and" : "or",
                        Nodes = new List<FilterNode> { Edge(during ? "gte" : "lt", period.Start), Edge(during ? "lt" : "gte", period.End) }
                    }};
                }
                // No value (a rule saved without one, or a token that came out blank): the rule compares with "" as the trigger
                // filters do, never dropping out — a dropped rule made the search return the whole table to the steps after it.
                if (string.IsNullOrEmpty(evaluatedValue) && subField is null && !PhysicalNaming.IsRangeTypeCode(field.TypeCode)
                    && BlankValueNode(field, fieldCategory, dbOp) is { } blankRule)
                {
                    return blankRule.Group is { Nodes.Count: 0 } ? null : blankRule;   // an empty group: every record
                }

                // A Date / Numeric Range: the rule compares the whole range, on its start and end columns — the checks the trigger
                // filters make (see PipelineFilterEvaluator's range notes).
                if (subField is null && PhysicalNaming.IsRangeTypeCode(field.TypeCode) && MapRangeRule(field.Fid.Value, field.TypeCode, dbOp, evaluatedValue) is { } rangeNode)
                {
                    // "is not" holds for a blank range too (it does not include the value), as in the trigger filters.
                    if (dbOp is "ne" or "date_ne" && !string.IsNullOrEmpty(evaluatedValue))
                        rangeNode = new FilterNode { Group = new FilterGroup { Logic = "or", Nodes = new List<FilterNode>
                        {
                            rangeNode,
                            new() { Group = new FilterGroup { Logic = "and", Nodes = new List<FilterNode>
                            {
                                new() { Condition = new FilterCondition { FieldId = field.Fid.Value, Operator = "isEmpty", SubField = "start" } },
                                new() { Condition = new FilterCondition { FieldId = field.Fid.Value, Operator = "isEmpty", SubField = "end" } },
                            } } },
                        } } };
                    return rangeNode;
                }

                // A time of day compares as one: "10:30" is the TIME 10:30:00. A value that is no time matches nothing ("is not": every
                // time), as in the trigger filters — it never reaches SQL, which would fail to convert it.
                if (fieldCategory == "TIME" && dbOp is "eq" or "ne" or "gt" or "gte" or "lt" or "lte")
                {
                    if (PipelineFilterEvaluator.TryParseTimeOfDay(evaluatedValue, out var timeOfDay))
                        evaluatedValue = timeOfDay.ToString("c", CultureInfo.InvariantCulture);
                    else
                    {
                        return dbOp == "ne"
                            ? new FilterNode { Condition = new FilterCondition { FieldId = field.Fid.Value, Operator = "isNotEmpty" } }
                            : MatchesNothing(field.Fid.Value);
                    }
                }

                if (fieldCategory == "DATE" && RelativeFilterDate.IsRelative(evaluatedValue))
                {
                    var window = RelativeFilterDate.Window(evaluatedValue);
                    FilterNode Boundary(string op, DateTime value) => new FilterNode
                    {
                        Condition = new FilterCondition { FieldId = field.Fid.Value, Operator = op, Value = value.ToString("O") }
                    };
                    if (dbOp == "date_eq" || dbOp == "date_ne")
                    {
                        var equal = dbOp == "date_eq";
                        var dayWindow = new FilterNode { Group = new FilterGroup
                        {
                            Logic = equal ? "and" : "or",
                            Nodes = new List<FilterNode> { Boundary(equal ? "gte" : "lt", window.Start), Boundary(equal ? "lt" : "gte", window.End) }
                        }};
                        return equal ? dayWindow : OrBlank(dayWindow, field.Fid.Value, null);
                    }
                    if (dbOp is "date_gt" or "date_gte" or "date_lt" or "date_lte")
                    {
                        return Boundary(dbOp is "date_gt" or "date_gte" ? "gte" : "lt",
                            dbOp is "date_gt" or "date_lte" ? window.End : window.Start);
                    }
                }


                // contains / starts with / ends with are SQL LIKE patterns: "%", "_" and "[" typed by the user are text, not
                // wildcards ("contains a_b" must not match "axb") — the same escaping the advanced query applies.
                if (!valueIsLikeEscaped && dbOp is "contains" or "notContains" or "startsWith" or "notStartsWith" or "endsWith" or "notEndsWith" && evaluatedValue != null)
                    evaluatedValue = PipelineComputedFilter.EscapeLike(evaluatedValue);
                // "includes" is a LIKE on the comma-wrapped list too ("includes a_b" matched "axb"); the advanced query does not escape HAS.
                if (dbOp is "includes" or "notIncludes" && evaluatedValue != null)
                    evaluatedValue = PipelineComputedFilter.EscapeLike(evaluatedValue);

                // A blank checkbox is unchecked: "is false" / "is not true" hold for it, "is true" / "is not false" do not — as in the
                // trigger filters. SQL keeps the NULL apart, so the blank is added to the unchecked side.
                if (fieldCategory == "BOOLEAN" && dbOp is "eq" or "ne" && TryReadCheckbox(evaluatedValue, out var asked))
                {
                    var wantsChecked = (dbOp == "eq") == asked;
                    var isChecked = new FilterNode { Condition = new FilterCondition { FieldId = field.Fid.Value, Operator = "eq", Value = wantsChecked ? "true" : "false" } };
                    return wantsChecked ? isChecked : OrBlank(isChecked, field.Fid.Value, null);
                }

                var condition = new FilterNode
                {
                    Condition = new FilterCondition
                    {
                        FieldId = field.Fid.Value,
                        Operator = dbOp,
                        Value = evaluatedValue,
                        SubField = subField
                    }
                };
                // "is not" / "does not contain"…: a blank value is not the value asked for, so it passes — as in the trigger filters and
                // the in-memory half of the search. SQL's NOT on a NULL column is unknown, so the blank records are added back.
                // A rule with no value is no condition at all (the SQL builder skips it): adding "or blank" to it would leave only
                // the blank records.
                // Text in order (an Advanced Query's LT / GT): a blank value is in no order — SQL put "" before every word.
                if (fieldCategory == "TEXT" && dbOp is "gt" or "gte" or "lt" or "lte")
                    return new FilterNode { Group = new FilterGroup { Logic = "and", Nodes = new List<FilterNode>
                        { condition, new() { Condition = new FilterCondition { FieldId = field.Fid.Value, Operator = "isNotEmpty", SubField = subField } } } } };
                return IsNegatedDbOperator(dbOp) && !string.IsNullOrEmpty(evaluatedValue)
                    ? OrBlank(condition, field.Fid.Value, subField)
                    : condition;
    }

    /// <summary>A rule whose value is blank, as the trigger filters read it: "is" / "wildcard" — the field is blank; "is not" /
    /// "not wildcard" — it is not; "contains" / "starts with" / "ends with" — every record (an empty group); the negated ones and the
    /// orderings — none. A checkbox reads a blank value as unchecked. Null for an operator that takes no value.</summary>
    private static FilterNode? BlankValueNode(AppField field, string category, string dbOp)
    {
        var fid = field.Fid!.Value;
        FilterNode Is(string op) => new() { Condition = new FilterCondition { FieldId = fid, Operator = op } };
        var everyRecord = new FilterNode { Group = new FilterGroup { Logic = "and", Nodes = new List<FilterNode>() } };
        if (category == "BOOLEAN" && dbOp is "eq" or "ne")
        {
            var isUnchecked = new FilterNode { Condition = new FilterCondition { FieldId = fid, Operator = "eq", Value = "false" } };
            return dbOp == "eq" ? OrBlank(isUnchecked, fid, null) : new FilterNode { Condition = new FilterCondition { FieldId = fid, Operator = "eq", Value = "true" } };
        }
        // A File compares its files' names: no name is "" — "is" holds for none, "is not" for every record.
        if (PipelineFilterEvaluator.IsFileField(field))
            return dbOp switch
            {
                "eq" or "wildcard" => MatchesNothing(fid),
                "ne" or "notWildcard" => everyRecord,
                "contains" or "startsWith" or "endsWith" => Is("isNotEmpty"),
                "notContains" or "notStartsWith" or "notEndsWith" => Is("isEmpty"),
                _ => null,
            };
        return dbOp switch
        {
            "eq" or "date_eq" or "wildcard" => Is("isEmpty"),
            "ne" or "date_ne" or "notWildcard" => Is("isNotEmpty"),
            "contains" or "startsWith" or "endsWith" => everyRecord,
            // A list holds no blank item.
            "includes" => MatchesNothing(fid),
            "notContains" or "notStartsWith" or "notEndsWith" or "gt" or "gte" or "lt" or "lte"
                or "date_gt" or "date_gte" or "date_lt" or "date_lte" => MatchesNothing(fid),
            _ => null,
        };
    }

    private static bool IsNegatedDbOperator(string op) =>
        op is "ne" or "date_ne" or "notContains" or "notStartsWith" or "notEndsWith" or "notWildcard" or "notIncludes";

    /// <summary>The node, or the field (one part of it, for an address) being blank.</summary>
    private static FilterNode OrBlank(FilterNode node, int fid, string? subField) => new()
    {
        Group = new FilterGroup
        {
            Logic = "or",
            Nodes = new List<FilterNode> { node, new() { Condition = new FilterCondition { FieldId = fid, Operator = "isEmpty", SubField = subField } } }
        }
    };

    /// <summary>A checkbox value a rule compares with: true / false, or 1 / 0.</summary>
    private static bool TryReadCheckbox(string? value, out bool isChecked)
    {
        var text = value?.Trim();
        if (bool.TryParse(text, out isChecked)) return true;
        if (text is "1" or "0") { isChecked = text == "1"; return true; }
        return false;
    }

    /// <summary>A condition no record meets (blank and not blank at once).</summary>
    private static FilterNode MatchesNothing(int fid) => new()
    {
        Group = new FilterGroup
        {
            Logic = "and",
            Nodes = new List<FilterNode>
            {
                new() { Condition = new FilterCondition { FieldId = fid, Operator = "isEmpty" } },
                new() { Condition = new FilterCondition { FieldId = fid, Operator = "isNotEmpty" } }
            }
        }
    };

    /// <summary>
    /// A Search Records rule on a Date / Numeric Range as conditions on its two columns (SubField "start" / "end"): the checks
    /// PipelineFilterEvaluator makes on the range in a trigger, so both answer alike. "is" — the range includes the value — is start ≤ value
    /// and end ≥ value; "after" start &gt; value; "on or after" start ≥ value; "before" end &lt; value; "on or before" end ≤ value; "is
    /// not" the opposite of "is". A day is the whole day, and the value may also be another range ({"start":…,"end":…}). A range with
    /// only one end is that one value, and one with neither is blank. Null for an operator these do not cover.
    /// </summary>
    internal static FilterNode? MapRangeRule(int fid, string typeCode, string dbOp, string? value)
    {
        var op = dbOp.StartsWith("date_", StringComparison.Ordinal) ? dbOp["date_".Length..] : dbOp;
        FilterNode Part(string part, string partOp, string? partValue = null) =>
            new() { Condition = new FilterCondition { FieldId = fid, Operator = partOp, Value = partValue, SubField = part } };
        FilterNode All(params FilterNode[] nodes) => new() { Group = new FilterGroup { Logic = "and", Nodes = nodes.ToList() } };
        FilterNode Any(params FilterNode[] nodes) => new() { Group = new FilterGroup { Logic = "or", Nodes = nodes.ToList() } };
        // One end against a value; where that end is missing, the other end stands in for it.
        FilterNode End(string part, string partOp, string partValue) =>
            Any(Part(part, partOp, partValue), All(Part(part, "isEmpty"), Part(part == "start" ? "end" : "start", partOp, partValue)));

        switch (op)
        {
            case "isEmpty": return All(Part("start", "isEmpty"), Part("end", "isEmpty"));
            case "isNotEmpty": return Any(Part("start", "isNotEmpty"), Part("end", "isNotEmpty"));
            case "eq" or "ne" or "gt" or "gte" or "lt" or "lte": break;
            default: return null;
        }

        // No value: "is" holds for a blank range, "is not" for one with a value, the orderings for none — as in the trigger filters.
        if (string.IsNullOrEmpty(value))
            return op switch
            {
                "eq" => All(Part("start", "isEmpty"), Part("end", "isEmpty")),
                "ne" => Any(Part("start", "isNotEmpty"), Part("end", "isNotEmpty")),
                _ => MatchesNothing(fid),
            };
        // A value that is not a number / day: nothing matches ("is not": every range that has a value), as in the trigger filters.
        var unreadable = op == "ne" ? Any(Part("start", "isNotEmpty"), Part("end", "isNotEmpty")) : MatchesNothing(fid);
        if (typeCode == "NumericRange")
        {
            const NumberStyles numberStyles = NumberStyles.Number | NumberStyles.AllowExponent;
            decimal low, high;
            if (PipelineFilterEvaluator.TryReadRange(value, out var first, out var last))
            {
                var hasLow = decimal.TryParse(first, numberStyles, CultureInfo.InvariantCulture, out low);
                var hasHigh = decimal.TryParse(last, numberStyles, CultureInfo.InvariantCulture, out high);
                if (!hasLow && !hasHigh) return unreadable;
                if (!hasLow) low = high;
                if (!hasHigh) high = low;
            }
            else if (decimal.TryParse(value, out low)) high = low;
            else return unreadable;
            var lowText = low.ToString(CultureInfo.InvariantCulture);
            var highText = high.ToString(CultureInfo.InvariantCulture);
            return op switch
            {
                "eq" => All(End("start", "lte", lowText), End("end", "gte", highText)),
                "ne" => Any(End("start", "gt", lowText), End("end", "lt", highText)),
                "gt" => End("start", "gt", highText),
                "gte" => End("start", "gte", lowText),
                "lt" => End("end", "lt", lowText),
                _ => End("end", "lte", highText),
            };
        }

        if (!PipelineFilterEvaluator.TryDayWindows(value, null, out var lowDay, out var highDay)) return unreadable;
        static string Instant(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
        return op switch
        {
            "eq" => All(End("start", "lt", Instant(lowDay.End)), End("end", "gte", Instant(highDay.Start))),
            "ne" => Any(End("start", "gte", Instant(lowDay.End)), End("end", "lt", Instant(highDay.Start))),
            "gt" => End("start", "gte", Instant(highDay.End)),
            "gte" => End("start", "gte", Instant(lowDay.Start)),
            "lt" => End("end", "lt", Instant(lowDay.Start)),
            _ => End("end", "lt", Instant(highDay.End)),
        };
    }

    private class LookUpRecordStepConfig
    {
        public string? ConnectionPublicId { get; set; }
        public string? AppPublicId { get; set; }
        public string? TablePublicId { get; set; }
        public List<string>? SubsequentFields { get; set; }
        public string? CompareLocalTime { get; set; }
        [System.Text.Json.Serialization.JsonConverter(typeof(StringOrPrimitiveJsonConverter))]
        public string? RecordIdValue { get; set; }
        /// <summary>"fid_N" of the table's key field to look up by; blank = Record ID# (see <see cref="LookUpRecordKey"/>).</summary>
        public string? LookupFieldId { get; set; }
    }

    private class SearchRecordsStepConfig
    {
        public string? TableId { get; set; }
        public string? FilterField { get; set; }
        [System.Text.Json.Serialization.JsonConverter(typeof(StringOrPrimitiveJsonConverter))]
        public string? FilterValue { get; set; }
        [System.Text.Json.Serialization.JsonConverter(typeof(NullableIntJsonConverter))]
        public int? MaxResults { get; set; }
        public List<TriggerFilterRule>? Filters { get; set; }
        public List<TriggerFilterGroup>? FilterGroups { get; set; }
        public bool IsSimpleFilter { get; set; } = true;
        public string? AdvancedQuery { get; set; }
    }

    private bool IsSqlDeadlock(Exception ex)
    {
        var property = ex.GetType().GetProperty("Number");
        if (property != null)
        {
            var number = property.GetValue(ex);
            if (number is int intVal && intVal == 1205)
            {
                return true;
            }
        }
        return false;
    }

    private class StringOrPrimitiveJsonConverter : System.Text.Json.Serialization.JsonConverter<string?>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    return reader.GetString();
                case JsonTokenType.Number:
                    using (var doc = JsonDocument.ParseValue(ref reader))
                    {
                        return doc.RootElement.GetRawText();
                    }
                case JsonTokenType.True:
                    return "true";
                case JsonTokenType.False:
                    return "false";
                case JsonTokenType.Null:
                    return null;
                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    throw new JsonException($"Unsupported complex JSON token type '{reader.TokenType}'. Object and Array configurations are not supported for this field mapping.");
                default:
                    using (var doc = JsonDocument.ParseValue(ref reader))
                    {
                        return doc.RootElement.GetRawText();
                    }
            }
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
        {
            if (value == null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteStringValue(value);
            }
        }
    }

    private class NullableIntJsonConverter : System.Text.Json.Serialization.JsonConverter<int?>
    {
        public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Number:
                    if (reader.TryGetInt32(out var val))
                    {
                        if (val <= 0) return null;
                        return val;
                    }
                    return null;
                case JsonTokenType.String:
                    var str = reader.GetString();
                    if (string.IsNullOrWhiteSpace(str)) return null;
                    if (str.Equals("unlimited", StringComparison.OrdinalIgnoreCase)) return null;
                    if (int.TryParse(str, out var intVal))
                    {
                        if (intVal <= 0) return null;
                        return intVal;
                    }
                    return null;
                case JsonTokenType.Null:
                    return null;
                default:
                    return null;
            }
        }

        public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
        {
            if (value.HasValue)
            {
                writer.WriteNumberValue(value.Value);
            }
            else
            {
                writer.WriteNullValue();
            }
        }
    }

    private static string SerializeAndSanitizeAudit(object? obj, int maxChars = 32000)
    {
        if (obj == null) return "{}";
        try
        {
            var sanitizedObj = SanitizeObject(obj);
            var json = JsonSerializer.Serialize(sanitizedObj);
            if (json.Length <= maxChars)
            {
                return json;
            }

            var truncatedObj = TruncateLargeProperties(sanitizedObj);
            json = JsonSerializer.Serialize(truncatedObj);
            if (json.Length <= maxChars)
            {
                return json;
            }

            return JsonSerializer.Serialize(new
            {
                Truncated = true,
                OriginalLength = json.Length,
                Message = "Payload too large to log fully."
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { Error = "Failed to serialize audit context.", Details = ex.Message });
        }
    }

    private static string SerializeAndSanitizeAuditString(string? jsonStr, int maxChars = 32000)
    {
        if (string.IsNullOrWhiteSpace(jsonStr)) return "{}";
        try
        {
            using var doc = JsonDocument.Parse(jsonStr);
            var sanitizedObj = SanitizeJsonElement(doc.RootElement);
            var json = JsonSerializer.Serialize(sanitizedObj);
            if (json.Length <= maxChars)
            {
                return json;
            }

            var truncatedObj = TruncateLargeProperties(sanitizedObj);
            json = JsonSerializer.Serialize(truncatedObj);
            if (json.Length <= maxChars)
            {
                return json;
            }

            return JsonSerializer.Serialize(new
            {
                Truncated = true,
                OriginalLength = json.Length,
                Message = "Payload too large to log fully."
            });
        }
        catch
        {
            var safeVal = jsonStr ?? string.Empty;
            if (safeVal.Length > maxChars)
            {
                safeVal = safeVal.Substring(0, maxChars) + "... [TRUNCATED]";
            }
            return JsonSerializer.Serialize(new { Truncated = true, PlainTextPreview = safeVal });
        }
    }

    private static object? SanitizeObject(object? obj)
    {
        if (obj == null) return null;

        if (obj is string str)
        {
            return str;
        }

        if (obj is IDictionary<string, object?> dictStr)
        {
            var newDict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in dictStr)
            {
                if (IsSensitiveKey(kvp.Key))
                {
                    newDict[kvp.Key] = "[REDACTED]";
                }
                else
                {
                    newDict[kvp.Key] = SanitizeObject(kvp.Value);
                }
            }
            return newDict;
        }

        if (obj is IDictionary<long, object?> dictLong)
        {
            var newDict = new Dictionary<long, object?>();
            foreach (var kvp in dictLong)
            {
                newDict[kvp.Key] = SanitizeObject(kvp.Value);
            }
            return newDict;
        }

        if (obj is System.Collections.IEnumerable enumerable && obj is not string)
        {
            var newList = new List<object?>();
            foreach (var item in enumerable)
            {
                newList.Add(SanitizeObject(item));
            }
            return newList;
        }

        var type = obj.GetType();
        if (type.IsClass && type != typeof(string))
        {
            var newDict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in type.GetProperties())
            {
                if (!prop.CanRead) continue;
                try
                {
                    var val = prop.GetValue(obj);
                    if (IsSensitiveKey(prop.Name))
                    {
                        newDict[prop.Name] = "[REDACTED]";
                    }
                    else
                    {
                        newDict[prop.Name] = SanitizeObject(val);
                    }
                }
                catch
                {
                    // Ignore properties that fail to read
                }
            }
            return newDict;
        }

        return obj;
    }

    private static readonly HashSet<string> NotSensitiveKeys = new(StringComparer.OrdinalIgnoreCase) { "LeftToken", "RightToken", "TokenUrl", "token_url" };

    private static bool IsSensitiveKey(string key)
    {
        var sensitiveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "authorization", "proxy-authorization", "cookie", "set-cookie", 
            "password", "passwd", "token", "access_token", "refresh_token", 
            "api-key", "api_key", "x-api-key", "client-secret", "client_secret", "secret"
        };
        // Names that only contain "token": a Condition's rule tokens ({{steps.a.field}}) and a Token URL are shown in the history.
        if (NotSensitiveKeys.Contains(key)) return false;
        return sensitiveKeys.Any(sk => key.Contains(sk, StringComparison.OrdinalIgnoreCase));
    }

    private static object? TruncateLargeProperties(object? obj)
    {
        if (obj == null) return null;

        if (obj is string str)
        {
            if (str.Length > 2000)
            {
                return str.Substring(0, 2000) + "... [TRUNCATED]";
            }
            return str;
        }

        if (obj is IDictionary<string, object?> dictStr)
        {
            var newDict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in dictStr)
            {
                newDict[kvp.Key] = TruncateLargeProperties(kvp.Value);
            }
            return newDict;
        }

        if (obj is IDictionary<long, object?> dictLong)
        {
            var newDict = new Dictionary<long, object?>();
            foreach (var kvp in dictLong)
            {
                newDict[kvp.Key] = TruncateLargeProperties(kvp.Value);
            }
            return newDict;
        }

        if (obj is System.Collections.IEnumerable enumerable && obj is not string)
        {
            var list = new List<object?>();
            int count = 0;
            foreach (var item in enumerable)
            {
                if (count > 50)
                {
                    list.Add("... [ADDITIONAL ITEMS TRUNCATED]");
                    break;
                }
                list.Add(TruncateLargeProperties(item));
                count++;
            }
            return list;
        }

        return obj;
    }

    private static object? SanitizeJsonElement(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in el.EnumerateObject())
                {
                    if (IsSensitiveKey(prop.Name))
                    {
                        dict[prop.Name] = "[REDACTED]";
                    }
                    else
                    {
                        dict[prop.Name] = SanitizeJsonElement(prop.Value);
                    }
                }
                return dict;
            case JsonValueKind.Array:
                var list = new List<object?>();
                foreach (var item in el.EnumerateArray())
                {
                    list.Add(SanitizeJsonElement(item));
                }
                return list;
            case JsonValueKind.String:
                return el.GetString();
            case JsonValueKind.Number:
                if (el.TryGetInt64(out var l)) return l;
                return el.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Null:
                return null;
            default:
                return el.GetRawText();
        }
    }

    private static AppField ResolvePipelineField(
        string? fieldReference,
        IReadOnlyList<AppField> fields)
    {
        if (string.IsNullOrWhiteSpace(fieldReference))
        {
            throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException("Field reference cannot be null or empty.");
        }

        if (fieldReference.StartsWith("fid_", StringComparison.OrdinalIgnoreCase))
        {
            var fidStr = fieldReference.Substring(4);
            if (int.TryParse(fidStr, out var fid))
            {
                var field = fields.FirstOrDefault(f => f.Fid == fid);
                if (field != null)
                {
                    return field;
                }
            }
            throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException(
                $"Field with stable FID '{fidStr}' was not found in the target table.");
        }
        else if (fieldReference.StartsWith("f_", StringComparison.OrdinalIgnoreCase))
        {
            var fidStr = fieldReference.Substring(2);
            if (int.TryParse(fidStr, out var fid))
            {
                var field = fields.FirstOrDefault(f => f.Fid == fid);
                if (field != null)
                {
                    return field;
                }
            }
            throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException(
                $"Field with stable FID '{fidStr}' was not found in the target table.");
        }
        else
        {
            var field = fields.FirstOrDefault(f => f.Name.Equals(fieldReference, StringComparison.OrdinalIgnoreCase));
            if (field != null)
            {
                return field;
            }
            throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException(
                $"Field with name '{fieldReference}' was not found in the target table.");
        }
    }

    private static AppField ResolveBulkUpsertField(
        string? fieldReference,
        IReadOnlyList<AppField> fields)
    {
        if (string.IsNullOrWhiteSpace(fieldReference))
        {
            throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException("Field reference cannot be null or empty.");
        }

        if (fieldReference.StartsWith("fid_", StringComparison.OrdinalIgnoreCase))
        {
            var fidStr = fieldReference.Substring(4);
            if (int.TryParse(fidStr, out var fid))
            {
                var field = fields.FirstOrDefault(f => f.Fid == fid);
                if (field != null) return field;
            }
            throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException(
                $"Field with stable FID '{fidStr}' was not found in the target table.");
        }
        else if (fieldReference.StartsWith("f_", StringComparison.OrdinalIgnoreCase))
        {
            var fidStr = fieldReference.Substring(2);
            if (int.TryParse(fidStr, out var fid))
            {
                var field = fields.FirstOrDefault(f => f.Fid == fid);
                if (field != null) return field;
            }
            throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException(
                $"Field with stable FID '{fidStr}' was not found in the target table.");
        }
        else if (int.TryParse(fieldReference, out var directFid))
        {
            var field = fields.FirstOrDefault(f => f.Fid == directFid);
            if (field != null) return field;
            var fieldByName = fields.FirstOrDefault(f => string.Equals(f.Name, fieldReference, StringComparison.OrdinalIgnoreCase));
            if (fieldByName != null) return fieldByName;

            throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException(
                $"Field with stable FID '{fieldReference}' was not found in the target table.");
        }
        else
        {
            var field = fields.FirstOrDefault(f =>
                string.Equals(f.Name, fieldReference, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(f.Label, fieldReference, StringComparison.OrdinalIgnoreCase) ||
                (f.IsSystem && string.Equals(f.PhysicalColumnName, fieldReference, StringComparison.OrdinalIgnoreCase)));
            if (field != null)
            {
                return field;
            }
            throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException(
                $"Field with name '{fieldReference}' was not found in the target table.");
        }
    }

    /// <summary>
    /// Audit metadata that lets the run history decode raw keys such as "fid_3" into the field's
    /// original label. It is stored with the raw input so it is present even before (or without)
    /// the end-of-run friendly formatting pass.
    /// </summary>
    private static Dictionary<string, object?> BuildAuditFieldMetadata(AppTable table, IEnumerable<AppField> fields)
    {
        var labels = new Dictionary<string, object?>();
        foreach (var f in fields)
            labels[$"fid_{f.Fid ?? f.Id}"] = !string.IsNullOrWhiteSpace(f.Label) ? f.Label : f.Name;
        return new Dictionary<string, object?>
        {
            ["table"] = new Dictionary<string, object?> { ["name"] = table.Name, ["table_id"] = table.PublicId.ToString() },
            ["field_labels"] = labels
        };
    }

    public class RawStepAuditSnapshot
    {
        public PipelineStep Step { get; set; } = null!;
        public PipelineStepRun StepRun { get; set; } = null!;
        public string? RawInputJson { get; set; }
        public string? RawOutputJson { get; set; }
        public string Status { get; set; } = null!;
        public DateTime StartedOn { get; set; }
        public DateTime CompletedOn { get; set; }
    }
}

public class PipelineBulkUpsertException : InvalidOperationException
{
    public string ErrorCode { get; }
    public int? RowIndex { get; }
    public int? FieldFid { get; }
    public string? FieldName { get; }
    public bool IsRetryable { get; }

    public PipelineBulkUpsertException(
        string errorCode,
        string message,
        int? rowIndex = null,
        int? fieldFid = null,
        string? fieldName = null,
        bool isRetryable = false)
        : base(message)
    {
        ErrorCode = errorCode;
        RowIndex = rowIndex;
        FieldFid = fieldFid;
        FieldName = fieldName;
        IsRetryable = isRetryable;
    }

}
