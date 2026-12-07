using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Pipelines;

public class PipelineAuditFormatter : IPipelineAuditFormatter
{
    private readonly IPipelineRepository _pipelineRepo;
    private readonly IAppRepository _appRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IUserRepository _userRepo;
    private readonly IRecordRepository _recordRepo;

    // Cache objects to prevent N+1 queries
    private string _pipelineName = string.Empty;
    private string _appName = string.Empty;
    private Guid _pipelinePublicId = Guid.Empty;
    private Guid _appPublicId = Guid.Empty;
    private string _triggeredByUserDisplayName = "System";
    private Dictionary<string, object?> _triggeredByUserMetadata = new();
    private readonly Dictionary<Guid, (AppTable Table, List<AppField> Fields)> _metadataCache = new();

    /// <summary>
    /// Table/field names the engine stored with a step's raw input. A step run through another tenant
    /// or a saved account touches tables that do not exist in the owner tenant's database, so a live
    /// lookup cannot name them; these stored labels are the only source for those steps.
    /// </summary>
    private readonly Dictionary<Guid, (AppTable Table, List<AppField> Fields)> _storedMetadata = new();
    private readonly Dictionary<Guid, string> _connectionCache = new();
    private readonly Dictionary<Guid, string> _recordDisplayCache = new();
    private readonly Dictionary<Guid, long> _recordIdCache = new();
    private readonly Dictionary<long, string> _stepLabelCache = new();

    public PipelineAuditFormatter(
        IPipelineRepository pipelineRepo,
        IAppRepository appRepo,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IUserRepository userRepo,
        IRecordRepository recordRepo)
    {
        _pipelineRepo = pipelineRepo;
        _appRepo = appRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _userRepo = userRepo;
        _recordRepo = recordRepo;
    }

    public async Task InitializeAsync(long pipelineId, long triggeredByUserId, CancellationToken ct)
    {
        // 1. Fetch Pipeline Name and App ID
        var pipeline = await _pipelineRepo.GetByIdAsync(pipelineId, ct);
        if (pipeline != null)
        {
            _pipelineName = pipeline.Name;
            _pipelinePublicId = pipeline.PublicId;
            
            // 2. Fetch App Name
            try
            {
                var appPublicId = await _appRepo.GetPublicIdByIdAsync(pipeline.AppId, ct);
                var app = await _appRepo.GetByPublicIdAsync(appPublicId, ct);
                if (app != null)
                {
                    _appName = app.Name;
                    _appPublicId = app.PublicId;
                }
            }
            catch {}
        }

        // 3. Fetch Triggered By User Details
        if (triggeredByUserId != 0)
        {
            try
            {
                var user = await _userRepo.GetByIdAsync(triggeredByUserId, ct);
                if (user != null)
                {
                    _triggeredByUserDisplayName = !string.IsNullOrWhiteSpace(user.Name) ? user.Name : user.Email;
                    _triggeredByUserMetadata = new Dictionary<string, object?>
                    {
                        { "id", user.PublicId.ToString() },
                        { "firstName", GetFirstName(user.Name) },
                        { "lastName", GetLastName(user.Name) },
                        { "email", user.Email },
                        { "screenName", user.Name }
                    };
                }
            }
            catch {}
        }

        // 4. Pre-fetch Pipeline Steps to cache Step Labels & RefIds
        try
        {
            var steps = await _pipelineRepo.GetStepsByPipelineIdAsync(pipelineId, ct);
            foreach (var s in steps)
            {
                _stepLabelCache[s.Id] = !string.IsNullOrWhiteSpace(s.Label) ? s.Label : s.RefId;
            }
        }
        catch {}

        // 5. Pre-fetch connections for this pipeline
        try
        {
            var connections = await _pipelineRepo.GetConnectionsByPipelineIdAsync(pipelineId, ct);
            foreach (var conn in connections)
            {
                _connectionCache[conn.PublicId] = conn.Name;
            }
        }
        catch {}

        // 6. Pre-fetch Tables referenced in step configs
        try
        {
            var steps = await _pipelineRepo.GetStepsByPipelineIdAsync(pipelineId, ct);
            var tableGuids = new HashSet<Guid>();
            foreach (var step in steps)
            {
                if (!string.IsNullOrWhiteSpace(step.ConfigJson))
                {
                    using var doc = JsonDocument.Parse(step.ConfigJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("tableId", out var tProp) && tProp.ValueKind == JsonValueKind.String && Guid.TryParse(tProp.GetString(), out var tId))
                            tableGuids.Add(tId);
                        if (doc.RootElement.TryGetProperty("tableLabel", out var tlProp) && tlProp.ValueKind == JsonValueKind.String && Guid.TryParse(tlProp.GetString(), out var tlId))
                            tableGuids.Add(tlId);
                        if (doc.RootElement.TryGetProperty("tablePublicId", out var tpProp) && tpProp.ValueKind == JsonValueKind.String && Guid.TryParse(tpProp.GetString(), out var tpId))
                            tableGuids.Add(tpId);
                    }
                }
            }

            foreach (var tGuid in tableGuids)
            {
                await GetOrFetchTableMetadataAsync(tGuid, ct);
            }
        }
        catch {}
    }

    private static string GetFirstName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return string.Empty;
        var parts = fullName.Trim().Split(' ');
        return parts[0];
    }

    private static string GetLastName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return string.Empty;
        var parts = fullName.Trim().Split(' ');
        return parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : string.Empty;
    }

    private async Task<(AppTable Table, List<AppField> Fields)?> GetOrFetchTableMetadataAsync(Guid tableGuid, CancellationToken ct)
    {
        if (_metadataCache.TryGetValue(tableGuid, out var cached))
            return cached;

        try
        {
            using (var suppressScope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress, System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                var table = await _tableRepo.GetByPublicIdAsync(tableGuid, ct);
                if (table != null)
                {
                    var fields = await _fieldRepo.ListByTableAsync(table.Id, ct);
                    var entry = (table, fields.ToList());
                    _metadataCache[tableGuid] = entry;
                    suppressScope.Complete();
                    return entry;
                }
            }
        }
        catch {}

        return _storedMetadata.TryGetValue(tableGuid, out var stored) ? stored : null;
    }

    /// <summary>Registers the table names and field labels stored under <c>Metadata</c> in a step's raw input.</summary>
    private void RegisterStoredMetadata(Dictionary<string, object?> inputDict)
    {
        if (!inputDict.TryGetValue("Metadata", out var metadataObj) || metadataObj == null) return;
        var metadata = AsDictionary(metadataObj);

        void Register(Dictionary<string, object?> source)
        {
            if (!source.TryGetValue("table", out var tableObj) || tableObj == null) return;
            var table = AsDictionary(tableObj);
            if (!table.TryGetValue("table_id", out var idObj) || !Guid.TryParse(idObj?.ToString(), out var tableGuid)) return;
            var fields = new List<AppField>();
            if (source.TryGetValue("field_labels", out var labelsObj) && labelsObj != null)
            {
                foreach (var label in AsDictionary(labelsObj))
                {
                    if (!label.Key.StartsWith("fid_", StringComparison.OrdinalIgnoreCase) || !int.TryParse(label.Key[4..], out var fid)) continue;
                    var text = label.Value?.ToString() ?? label.Key;
                    fields.Add(new AppField { Id = fid, Fid = fid, Name = text, Label = text });
                }
            }
            var tableName = table.TryGetValue("name", out var nameObj) ? nameObj?.ToString() ?? "Table" : "Table";
            _storedMetadata[tableGuid] = (new AppTable { PublicId = tableGuid, Name = tableName }, fields);
        }

        Register(metadata);
        if (metadata.TryGetValue("tables", out var tablesObj) && tablesObj != null)
            foreach (var entry in AsList(tablesObj))
                if (entry != null) Register(AsDictionary(entry));
    }

    private async Task<string> GetOrFetchConnectionNameAsync(Guid connGuid, CancellationToken ct)
    {
        if (_connectionCache.TryGetValue(connGuid, out var cached))
            return cached;

        try
        {
            using (var suppressScope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress, System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                var conn = await _pipelineRepo.GetConnectionByPublicIdAsync(connGuid, ct);
                if (conn != null)
                {
                    _connectionCache[connGuid] = conn.Name;
                    suppressScope.Complete();
                    return conn.Name;
                }
            }
        }
        catch {}

        return connGuid.ToString();
    }

    private async Task<string> GetOrFetchRecordDisplayAsync(AppTable table, List<AppField> fields, Guid recordPublicId, CancellationToken ct)
    {
        if (_recordDisplayCache.TryGetValue(recordPublicId, out var cached))
            return cached;

        try
        {
            using (var suppressScope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress, System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                var record = await _recordRepo.GetByPublicIdAsync(table, fields, recordPublicId, ct: ct);
                if (record != null)
                {
                    var valuesDict = new Dictionary<string, object?>();
                    foreach (var field in fields)
                    {
                        if (field.Fid.HasValue)
                        {
                            var colKey = PowerBase.Domain.Constants.PhysicalNaming.GetPhysicalColumnName(field);
                            if (record.TryGetValue(colKey, out var val))
                            {
                                valuesDict[$"fid_{field.Fid.Value}"] = val;
                            }
                        }
                    }
                    var displayName = GetRecordDisplayValue(table, fields, valuesDict, recordPublicId.ToString());
                    _recordDisplayCache[recordPublicId] = displayName;
                    suppressScope.Complete();
                    return displayName;
                }
            }
        }
        catch {}

        return recordPublicId.ToString();
    }

    /// <summary>A record's stored field values (keyed <c>fid_N</c>) as they appear in a step's output, shaped like a read of the record:
    /// no computed fields (a read has no column for them), and dates as <see cref="DateTime"/> (the output carries them as text).</summary>
    private static Dictionary<string, object?> StoredFieldValues(List<AppField> fields, Dictionary<string, object?> output)
    {
        var values = new Dictionary<string, object?>();
        foreach (var field in fields)
        {
            if (!field.Fid.HasValue || PowerBase.Domain.Constants.PhysicalNaming.IsComputedTypeCode(field.TypeCode)) continue;
            var key = $"fid_{field.Fid.Value}";
            if (!output.TryGetValue(key, out var value)) continue;
            if (value is string text && (field.TypeCode is "Date" or "DateTime" || field.PhysicalColumnName is "CreatedOn" or "ModifiedOn") &&
                DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var date))
                value = date;
            values[key] = value;
        }
        return values;
    }

    /// <summary>Numeric Record ID (RID) for a record's public id, or null if it can't be resolved
    /// (e.g. the record was deleted). Mirrors what Quickbase shows as "Record ID" on record steps.</summary>
    private async Task<long?> GetOrFetchRecordNumericIdAsync(AppTable table, Guid recordPublicId, CancellationToken ct)
    {
        if (_recordIdCache.TryGetValue(recordPublicId, out var cached))
            return cached;

        try
        {
            using (var suppressScope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress, System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                var ids = await _recordRepo.GetActiveRecordIdsByPublicIdsAsync(table, new[] { recordPublicId }, null, ct);
                if (ids.TryGetValue(recordPublicId, out var id))
                {
                    _recordIdCache[recordPublicId] = id;
                    suppressScope.Complete();
                    return id;
                }
            }
        }
        catch {}

        return null;
    }

    /// <summary>Resolves a "fid_N" key to its field. N is a field id (FID), so match on <c>Fid</c> only; the
    /// internal <c>AppField.Id</c> is a different number space and is used solely for a field that has no Fid —
    /// matching it alongside Fid made fid_1 resolve to "Record ID#" (internal Id 1) instead of "Date Created".</summary>
    /// <summary>A field named as "fid_N" or by name: FID first, then name, then (legacy) internal id — never whichever happens to come first.</summary>
    private static AppField? FindFieldByReference(List<AppField> fields, string reference)
        => fields.FirstOrDefault(f => $"fid_{f.Fid}".Equals(reference, StringComparison.OrdinalIgnoreCase))
           ?? fields.FirstOrDefault(f => f.Name.Equals(reference, StringComparison.OrdinalIgnoreCase))
           ?? fields.FirstOrDefault(f => $"fid_{f.Id}".Equals(reference, StringComparison.OrdinalIgnoreCase));

    private static AppField? FindFieldByFid(List<AppField> fields, int fid)
        => fields.FirstOrDefault(f => f.Fid == fid) ?? fields.FirstOrDefault(f => !f.Fid.HasValue && f.Id == fid);

    private static readonly HashSet<string> RawRecordAliasKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "CreatedRecordPublicId", "UpdatedRecordPublicId", "RecordPublicId", "PublicId", "Id",
        "CreatedOn", "CreatedBy", "ModifiedOn", "ModifiedBy", "FieldCount"
    };

    /// <summary>A step's raw record output minus the engine's internal alias keys (Id, CreatedOn, ...): those
    /// duplicate the labelled system fields (Record ID#, Date Created, ...) and would show up twice.</summary>
    private static Dictionary<string, object?> WithoutRawAliases(Dictionary<string, object?> raw)
        => raw.Where(kv => !RawRecordAliasKeys.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);

    /// <summary>Reads a numeric record id out of a step's raw output (<c>Id</c> / <c>fid_3</c> / the given keys).</summary>
    private static long? ReadNumericRecordId(Dictionary<string, object?> dict, params string[] keys)
    {
        foreach (var key in keys.Concat(new[] { "Id", "fid_3" }))
        {
            if (dict.TryGetValue(key, out var v) && v != null && long.TryParse(v.ToString(), out var id) && id > 0)
                return id;
        }
        return null;
    }

    public (string InputContextJson, string OutputContextJson, string LogMessage) FormatStepRun(
        PipelineStep step,
        string? rawInputJson,
        string? rawOutputJson,
        string status,
        string correlationId,
        DateTime? startedOn,
        DateTime? completedOn)
    {
        var ct = CancellationToken.None;
        var subtype = step.Subtype?.ToLowerInvariant();
        var type = step.Type?.ToLowerInvariant();

        var header = new Dictionary<string, object?>();
        var friendlyInput = new Dictionary<string, object?>();
        var friendlyOutput = new Dictionary<string, object?>();
        var metadata = new Dictionary<string, object?>();
        var technicalDetails = new Dictionary<string, object?>();
        string logMessage = string.Empty;

        // Base run timestamp formatting (ISO-8601 UTC)
        var runTimestamp = startedOn.HasValue 
            ? startedOn.Value.ToString("yyyy-MM-ddTHH:mm:ssZ") 
            : DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

        // Set baseline Header
        header["Type"] = step.Subtype ?? step.Type;
        header["Channel"] = "powerbase";
        header["PipelineName"] = _pipelineName;
        header["StepName"] = !string.IsNullOrWhiteSpace(step.Label) ? step.Label : step.RefId;
        header["ReferenceId"] = step.RefId;
        header["RunTimestamp"] = runTimestamp;
        header["Status"] = status;

        // Set baseline Technical Details
        technicalDetails["CorrelationId"] = correlationId;
        technicalDetails["StepId"] = step.Id;
        technicalDetails["StepRefId"] = step.RefId;
        technicalDetails["StepType"] = step.Type;
        technicalDetails["StepSubtype"] = step.Subtype;
        technicalDetails["Status"] = status;

        if (startedOn.HasValue)
        {
            technicalDetails["StartedAt"] = startedOn.Value.ToString("o");
            technicalDetails["StartedAtEpochMs"] = new DateTimeOffset(startedOn.Value.ToUniversalTime()).ToUnixTimeMilliseconds();
        }
        if (completedOn.HasValue)
        {
            technicalDetails["CompletedAt"] = completedOn.Value.ToString("o");
            technicalDetails["CompletedAtEpochMs"] = new DateTimeOffset(completedOn.Value.ToUniversalTime()).ToUnixTimeMilliseconds();
        }

        try
        {
            var inputDict = DeserializeJsonToDict(rawInputJson);
            var outputDict = DeserializeJsonToDict(rawOutputJson);
            if (OutlookActivity(step.Subtype, OutlookItemCount(outputDict)) is { } activity)
            {
                // What Quickbase's activity log shows for the step (live, 2026-12-02), added to our header.
                header["Channel"] = "microsoft-outlook";
                header["Action"] = activity.Action;
                header["Kind"] = activity.Kind;
                header["Operation"] = activity.Operation;
                if (string.Equals(status, "Skipped", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(step.Subtype, PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.NEW_EMAIL, StringComparison.OrdinalIgnoreCase))
                    header["Notes"] = PipelineEngine.OUTLOOK_DISCARDED;
                if (string.Equals(status, "Skipped", StringComparison.OrdinalIgnoreCase)
                    && PowerBase.Application.Pipelines.Outlook.OutlookCalendarStepTypes.IsTrigger(step.Subtype))
                    header["Notes"] = PipelineEngine.OUTLOOK_TRIGGER_INCOMPLETE;
                // Fetch a Linked Calendar Event that output {}: Quickbase notes "No linked item found" when nothing is linked and
                // "Linked item no longer exists" when the linked event (its id is in the Input) is gone (live, 2026-12-07).
                if (string.Equals(status, "Success", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(step.Subtype, PowerBase.Application.Pipelines.Outlook.OutlookCalendarStepTypes.FETCH_LINK, StringComparison.OrdinalIgnoreCase)
                    && outputDict.Count == 0)
                    header["Notes"] = inputDict.ContainsKey("id") ? "Linked item no longer exists" : "No linked item found";
            }
            RegisterStoredMetadata(inputDict);

            if (status == "Failed" && subtype is ("create-record" or "update-record"))
            {
                // These actions do not produce a record when validation fails. The
                // normal success formatter would otherwise claim one was created or updated.
                var reason = PipelineEngine.SanitizeErrorMessage(outputDict.GetValueOrDefault("ErrorMessage")?.ToString());
                friendlyOutput["Status"] = "Failed";
                friendlyOutput["Error"] = reason;
                if (outputDict.TryGetValue("ExceptionType", out var exceptionType))
                    technicalDetails["ExceptionType"] = exceptionType;
                logMessage = $"{(subtype == "create-record" ? "Create Record" : "Update Record")} failed: {reason}";
            }
            else if (subtype is "pipeline-called" or "call-another-pipeline")
            {
                foreach (var entry in inputDict) friendlyInput[entry.Key] = entry.Value;
                foreach (var entry in outputDict) friendlyOutput[entry.Key] = entry.Value;
                var callNotFound = outputDict.TryGetValue("_metadata", out var callMetadata)
                    && JsonSerializer.Serialize(callMetadata).Contains("\"call_status\":\"Not Found\"", StringComparison.Ordinal);
                logMessage = status == "Success" && callNotFound
                    ? "No active PowerFlow matched the Call Definition."
                    : status == "Success"
                    ? subtype == "pipeline-called" ? "PowerFlow called; arguments received." : "PowerFlow call queued."
                    : $"Callable PowerFlow step {status.ToLowerInvariant()}.";
            }
            else if (type == "trigger" && subtype == "new-bulk-event")
            {
                var count = inputDict.TryGetValue("Count", out var cVal) ? Convert.ToInt32(cVal) : 0;
                var tableGuidStr = inputDict.TryGetValue("TablePublicId", out var tIdObj) ? tIdObj?.ToString() : null;
                var connectionGuidStr = inputDict.TryGetValue("ConnectionPublicId", out var cIdObj) ? cIdObj?.ToString() : null;

                string tableName = "Table";
                string connectionName = "Default Connection";

                List<AppField> fields = new();
                AppTable? tableMeta = null;
                if (!string.IsNullOrEmpty(tableGuidStr) && Guid.TryParse(tableGuidStr, out var tGuid))
                {
                    var meta = GetOrFetchTableMetadataAsync(tGuid, ct).GetAwaiter().GetResult();
                    if (meta != null)
                    {
                        tableMeta = meta.Value.Table;
                        tableName = tableMeta.Name;
                        fields = meta.Value.Fields;
                    }
                }

                if (!string.IsNullOrEmpty(connectionGuidStr) && Guid.TryParse(connectionGuidStr, out var cGuid))
                {
                    connectionName = GetOrFetchConnectionNameAsync(cGuid, ct).GetAwaiter().GetResult();
                }

                bool triggerOnAdded = false;
                bool triggerOnModified = false;
                bool triggerOnDeleted = false;
                var exportFields = new List<string>();
                if (!string.IsNullOrWhiteSpace(step.ConfigJson))
                {
                    try
                    {
                        var config = JsonSerializer.Deserialize<NewEventStepConfig>(step.ConfigJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (config != null)
                        {
                            triggerOnAdded = config.TriggerOnAdded;
                            triggerOnModified = config.TriggerOnModified;
                            triggerOnDeleted = config.TriggerOnDeleted;
                            if (config.SubsequentFields != null)
                            {
                                foreach (var fStr in config.SubsequentFields)
                                {
                                    if (!string.IsNullOrEmpty(fStr))
                                    {
                                        var matched = fields.FirstOrDefault(f => f.Name.Equals(fStr, StringComparison.OrdinalIgnoreCase) || $"fid_{f.Fid}".Equals(fStr, StringComparison.OrdinalIgnoreCase));
                                        exportFields.Add(matched != null ? (!string.IsNullOrWhiteSpace(matched.Label) ? matched.Label : matched.Name) : fStr);
                                    }
                                }
                            }
                        }
                    }
                    catch {}
                }

                friendlyInput["app"] = _appName;
                friendlyInput["table"] = tableName;
                friendlyInput["on_add_record"] = triggerOnAdded;
                friendlyInput["on_modify_record"] = triggerOnModified;
                friendlyInput["on_delete_record"] = triggerOnDeleted;
                friendlyInput["export_fields"] = exportFields;
                friendlyInput["matching_records_count"] = count;

                friendlyOutput["Status"] = "Fired";
                friendlyOutput["Message"] = $"Bulk event matched and staging table loaded with {count} records.";
                friendlyOutput["BulkEventId"] = inputDict.TryGetValue("MessageId", out var msgIdVal) ? msgIdVal?.ToString() : null;

                var metadataContext = new Dictionary<string, object?>();
                metadataContext["app_name"] = _appName;
                metadataContext["app_id"] = _appPublicId == Guid.Empty ? null : _appPublicId.ToString();
                metadataContext["table_name"] = tableName;
                metadataContext["table_id"] = tableGuidStr;
                metadata["context"] = metadataContext;
                metadata["field_labels"] = BuildFieldLabelMap(fields);

                technicalDetails["TableName"] = tableName;
                technicalDetails["TableId"] = tableGuidStr;
                technicalDetails["ConnectionName"] = connectionName;
                technicalDetails["ConnectionId"] = connectionGuidStr;
                technicalDetails["TotalRecordsMatched"] = count;

                var summaryLabel = $"Bulk event triggered with {count} records on table {tableName}";
                technicalDetails["Summary"] = summaryLabel;

                var bulkInputContext = new Dictionary<string, object?>
                {
                    { "Header", header },
                    { "Input", friendlyInput },
                    { "Metadata", metadata },
                    { "TechnicalDetails", technicalDetails }
                };

                var bulkOutputContext = new Dictionary<string, object?>
                {
                    { "Output", friendlyOutput },
                    { "TechnicalDetails", technicalDetails }
                };

                return (SerializeAndTruncate(bulkInputContext), SerializeAndTruncate(bulkOutputContext), summaryLabel);
            }
            else if (type == "trigger" && subtype == "new-event")
            {
                var eventTypeStr = inputDict.TryGetValue("EventType", out var et) ? et?.ToString() : "Added";
                var eventLabel = eventTypeStr switch
                {
                    "Added" => "Record Added",
                    "Modified" => "Record Updated",
                    "Deleted" => "Record Deleted",
                    _ => eventTypeStr ?? "Record Added"
                };

                var tableGuidStr = inputDict.TryGetValue("TablePublicId", out var tIdObj) ? tIdObj?.ToString() : null;
                var recordGuidStr = inputDict.TryGetValue("RecordPublicId", out var rIdObj) ? rIdObj?.ToString() : null;
                var connectionGuidStr = inputDict.TryGetValue("ConnectionPublicId", out var cIdObj) ? cIdObj?.ToString() : null;

                string tableName = "Table";
                string connectionName = "Default Connection";
                string recordDisplayName = recordGuidStr ?? "Record";

                List<AppField> fields = new();
                AppTable? tableMeta = null;
                if (!string.IsNullOrEmpty(tableGuidStr) && Guid.TryParse(tableGuidStr, out var tGuid))
                {
                    var meta = GetOrFetchTableMetadataAsync(tGuid, ct).GetAwaiter().GetResult();
                    if (meta != null)
                    {
                        tableMeta = meta.Value.Table;
                        tableName = tableMeta.Name;
                        fields = meta.Value.Fields;

                        if (!string.IsNullOrEmpty(recordGuidStr) && Guid.TryParse(recordGuidStr, out var rGuid))
                        {
                            if (eventTypeStr == "Deleted" && inputDict.TryGetValue("OldValues", out var oldValObj) && oldValObj != null)
                            {
                                var oldValuesDict = AsDictionary(oldValObj);
                                recordDisplayName = GetRecordDisplayValue(tableMeta, fields, oldValuesDict, recordGuidStr);
                            }
                            else if (inputDict.TryGetValue("NewValues", out var newValObj) && newValObj != null)
                            {
                                var newValuesDict = AsDictionary(newValObj);
                                recordDisplayName = GetRecordDisplayValue(tableMeta, fields, newValuesDict, recordGuidStr);
                                // The event only carries the changed/selected values; read the stored record for a readable name.
                                if (recordDisplayName == recordGuidStr)
                                    recordDisplayName = GetOrFetchRecordDisplayAsync(tableMeta, fields, rGuid, ct).GetAwaiter().GetResult();
                            }
                            else
                            {
                                recordDisplayName = GetOrFetchRecordDisplayAsync(tableMeta, fields, rGuid, ct).GetAwaiter().GetResult();
                            }
                        }
                    }
                }

                if (!string.IsNullOrEmpty(connectionGuidStr) && Guid.TryParse(connectionGuidStr, out var cGuid))
                {
                    connectionName = GetOrFetchConnectionNameAsync(cGuid, ct).GetAwaiter().GetResult();
                }

                // Configuration details from step ConfigJson
                bool triggerOnAdded = false;
                bool triggerOnModified = false;
                bool triggerOnDeleted = false;
                var exportFields = new List<string>();
                if (!string.IsNullOrWhiteSpace(step.ConfigJson))
                {
                    try
                    {
                        var config = JsonSerializer.Deserialize<NewEventStepConfig>(step.ConfigJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (config != null)
                        {
                            triggerOnAdded = config.TriggerOnAdded;
                            triggerOnModified = config.TriggerOnModified;
                            triggerOnDeleted = config.TriggerOnDeleted;
                            if (config.SubsequentFields != null)
                            {
                                foreach (var fStr in config.SubsequentFields)
                                {
                                    if (!string.IsNullOrEmpty(fStr))
                                    {
                                        var matched = fields.FirstOrDefault(f => f.Name.Equals(fStr, StringComparison.OrdinalIgnoreCase) || $"fid_{f.Fid}".Equals(fStr, StringComparison.OrdinalIgnoreCase));
                                        exportFields.Add(matched != null ? (!string.IsNullOrWhiteSpace(matched.Label) ? matched.Label : matched.Name) : fStr);
                                    }
                                }
                            }
                        }
                    }
                    catch {}
                }

                // Input Event payload structure
                friendlyInput["app"] = _appName;
                friendlyInput["table"] = tableName;
                friendlyInput["on_add_record"] = triggerOnAdded;
                friendlyInput["on_modify_record"] = triggerOnModified;
                friendlyInput["on_delete_record"] = triggerOnDeleted;
                friendlyInput["export_fields"] = exportFields;

                var change = new Dictionary<string, object?>();
                if (eventTypeStr == "Added")
                {
                    change["current"] = FormatChangeState(AsDictionary(inputDict.TryGetValue("NewValues", out var nv) ? nv : null), fields);
                    change["previous"] = null;
                }
                else if (eventTypeStr == "Modified")
                {
                    change["current"] = FormatChangeState(AsDictionary(inputDict.TryGetValue("NewValues", out var nv) ? nv : null), fields);
                    change["previous"] = FormatChangeState(AsDictionary(inputDict.TryGetValue("OldValues", out var ov) ? ov : null), fields);
                }
                else if (eventTypeStr == "Deleted")
                {
                    change["current"] = null;
                    change["previous"] = FormatChangeState(AsDictionary(inputDict.TryGetValue("OldValues", out var ov) ? ov : null), fields);
                }
                friendlyInput["change"] = change;

                // Output (Record details resolved as key-value friendly names)
                var valuesSource = eventTypeStr == "Deleted" 
                    ? AsDictionary(inputDict.TryGetValue("OldValues", out var ov2) ? ov2 : null) 
                    : AsDictionary(inputDict.TryGetValue("NewValues", out var nv2) ? nv2 : null);

                // Record ID (RID) of the record that fired this trigger — shown on both Input and Output, as Quickbase does.
                long? triggerRid = ReadNumericRecordId(valuesSource);
                if (triggerRid == null && tableMeta != null && Guid.TryParse(recordGuidStr, out var triggerRecordGuid))
                    triggerRid = GetOrFetchRecordNumericIdAsync(tableMeta, triggerRecordGuid, ct).GetAwaiter().GetResult();
                if (triggerRid != null)
                {
                    friendlyInput["record_id"] = triggerRid;
                    friendlyOutput["Record ID"] = triggerRid;
                }

                var outputRecord = MapFieldValuesToUserFriendly(fields, valuesSource);
                foreach (var kvp in outputRecord)
                {
                    friendlyOutput[kvp.Key] = kvp.Value;
                }

                // Metadata Section
                var metadataContext = new Dictionary<string, object?>();
                metadataContext["app_name"] = _appName;
                metadataContext["app_id"] = _appPublicId == Guid.Empty ? null : _appPublicId.ToString();
                metadataContext["table_name"] = tableName;
                metadataContext["table_id"] = tableGuidStr;
                metadata["context"] = metadataContext;

                var timestampStr = inputDict.TryGetValue("EventTimestamp", out var ts) ? ts?.ToString() : null;
                DateTime triggerTime = DateTime.UtcNow;
                if (!string.IsNullOrEmpty(timestampStr) && TryParseStoredUtc(timestampStr, out var triggerTimeVal))
                {
                    triggerTime = triggerTimeVal;
                }
                metadata["occurred_at"] = new Dictionary<string, object?>
                {
                    { "@type", "datetime" },
                    { "time", new DateTimeOffset(triggerTime.ToUniversalTime()).ToUnixTimeMilliseconds() },
                    { "iso", triggerTime.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ") }
                };

                metadata["user"] = new Dictionary<string, object?>
                {
                    { "displayName", _triggeredByUserDisplayName }
                };

                metadata["record"] = new Dictionary<string, object?>
                {
                    { "action", eventTypeStr }
                };

                var structList = new List<Dictionary<string, object?>>();
                foreach (var f in fields)
                {
                    structList.Add(new Dictionary<string, object?>
                    {
                        { "name", !string.IsNullOrWhiteSpace(f.Label) ? f.Label : f.Name },
                        { "field_id", f.Fid ?? f.Id },
                        { "field_type", f.TypeCode }
                    });
                }
                metadata["struct"] = structList;
                metadata["field_labels"] = BuildFieldLabelMap(fields);

                // Technical Trace Details
                technicalDetails["MessageId"] = inputDict.TryGetValue("MessageId", out var msgId) ? msgId : null;
                technicalDetails["BatchId"] = inputDict.TryGetValue("BatchId", out var bId) ? bId : null;
                technicalDetails["PipelineId"] = inputDict.TryGetValue("PipelineId", out var pId) ? pId : null;
                technicalDetails["ConnectionName"] = connectionName;
                technicalDetails["ConnectionPublicId"] = connectionGuidStr;
                technicalDetails["AppPublicId"] = inputDict.TryGetValue("AppPublicId", out var appPubId) ? appPubId : null;
                technicalDetails["TablePublicId"] = tableGuidStr;
                technicalDetails["RecordPublicId"] = recordGuidStr;
                technicalDetails["RecordId"] = triggerRid;

                logMessage = $@"Record ""{recordDisplayName}"" was {eventTypeStr?.ToLowerInvariant() ?? "added"} to {tableName} and triggered this PowerFlow.";
            }
            else if (subtype == "search-records")
            {
                var tableGuidStr = inputDict.TryGetValue("TableId", out var tIdObj) ? tIdObj?.ToString() : null;
                var filterField = inputDict.TryGetValue("FilterField", out var ffObj) ? ffObj?.ToString() : null;
                var filterValue = inputDict.TryGetValue("FilterValue", out var fvObj) ? fvObj?.ToString() : null;
                var maxResults = inputDict.TryGetValue("MaxResults", out var mrObj) && mrObj != null && !string.IsNullOrWhiteSpace(mrObj.ToString())
                    ? mrObj.ToString()
                    : "Unlimited";

                string tableName = "Table";
                List<AppField> fields = new();
                if (!string.IsNullOrEmpty(tableGuidStr) && Guid.TryParse(tableGuidStr, out var tGuid))
                {
                    var meta = GetOrFetchTableMetadataAsync(tGuid, ct).GetAwaiter().GetResult();
                    if (meta != null)
                    {
                        tableName = meta.Value.Table.Name;
                        fields = meta.Value.Fields;
                    }
                }

                string friendlyFilterField = filterField ?? string.Empty;
                if (!string.IsNullOrEmpty(filterField))
                {
                    var matchedField = FindFieldByReference(fields, filterField);
                    if (matchedField != null)
                    {
                        friendlyFilterField = !string.IsNullOrWhiteSpace(matchedField.Label) ? matchedField.Label : matchedField.Name;
                    }
                }

                friendlyInput["Table"] = tableName;
                if (!string.IsNullOrEmpty(friendlyFilterField))
                {
                    friendlyInput["Filter"] = $"{friendlyFilterField} Equals \"{filterValue}\"";
                }
                friendlyInput["Max Results"] = maxResults;

                int recordsCount = 0;
                var friendlyRecords = new List<Dictionary<string, object?>>();
                if (outputDict.TryGetValue("records", out var recsObj) && recsObj != null)
                {
                    var recsList = AsList(recsObj);
                    recordsCount = recsList.Count;
                    int limitCount = Math.Min(recordsCount, 5);
                    for (int i = 0; i < limitCount; i++)
                    {
                        friendlyRecords.Add(MapFieldValuesToUserFriendly(fields, AsDictionary(recsList[i])));
                    }
                }
                else if (outputDict.TryGetValue("count", out var chunkedCountObj) && chunkedCountObj != null
                    && int.TryParse(Convert.ToString(chunkedCountObj, System.Globalization.CultureInfo.InvariantCulture), out var chunkedCount))
                {
                    // Chunked (loop-paged) search stages matches in a workset and returns only
                    // the discovered count, not the record payloads.
                    recordsCount = chunkedCount;
                }

                friendlyOutput["Records Found"] = recordsCount;
                // A chunked / streamed search (a large one, or AI Search) hands over only its count, so the preview was always
                // "List of 0 items" next to thousands found. It is shown only when there are records to show.
                // friendlyOutput["Records Preview"] = friendlyRecords;
                if (friendlyRecords.Count > 0)
                    friendlyOutput["Records Preview"] = friendlyRecords;

                metadata["table"] = new Dictionary<string, object?> { { "name", tableName }, { "table_id", tableGuidStr } };
                metadata["field_labels"] = BuildFieldLabelMap(fields);

                technicalDetails["TablePublicId"] = tableGuidStr;
                logMessage = $"Found {recordsCount} records in {tableName} matching criteria.";
            }
            else if (subtype == "look-up-record")
            {
                var tableGuidStr = inputDict.TryGetValue("TablePublicId", out var tIdObj) ? tIdObj?.ToString() : null;
                var recordId = inputDict.TryGetValue("RecordId", out var ridObj) ? ridObj?.ToString() : "—";
                var compareLocalTime = inputDict.TryGetValue("CompareLocalTime", out var cltObj) ? cltObj?.ToString() : "No";

                string tableName = "Table";
                string recordLabel = recordId ?? "—";
                List<AppField> fields = new();
                if (!string.IsNullOrEmpty(tableGuidStr) && Guid.TryParse(tableGuidStr, out var tGuid))
                {
                    var meta = GetOrFetchTableMetadataAsync(tGuid, ct).GetAwaiter().GetResult();
                    if (meta != null)
                    {
                        tableName = meta.Value.Table.Name;
                        fields = meta.Value.Fields;
                        // A record id is a GUID: show the record's name, as the other record steps do.
                        if (Guid.TryParse(recordId, out var lookedUpGuid))
                            recordLabel = GetOrFetchRecordDisplayAsync(meta.Value.Table, fields, lookedUpGuid, ct).GetAwaiter().GetResult();
                    }
                }

                friendlyInput["Table"] = tableName;
                // A step that looks up by the table's key field shows that field and the value it searched for.
                var lookupField = inputDict.TryGetValue("LookupField", out var lfObj) ? lfObj?.ToString() : null;
                friendlyInput["Lookup Value"] = !string.IsNullOrEmpty(lookupField) && lookupField != "Record ID"
                    ? $"{lookupField} equals {(inputDict.TryGetValue("LookupValue", out var lvObj) ? lvObj?.ToString() : "—")}"
                    : $"Record equals {recordLabel}";
                friendlyInput["Compare with app local time"] = compareLocalTime;

                var lookedUpRid = ReadNumericRecordId(outputDict);
                if (lookedUpRid != null)
                {
                    friendlyInput["Record ID"] = lookedUpRid;
                    friendlyOutput["Record ID"] = lookedUpRid;
                }
                friendlyOutput["Record"] = MapFieldValuesToUserFriendly(fields, outputDict);

                metadata["table"] = new Dictionary<string, object?> { { "name", tableName }, { "table_id", tableGuidStr } };
                metadata["field_labels"] = BuildFieldLabelMap(fields);

                technicalDetails["TablePublicId"] = tableGuidStr;
                logMessage = $"Looked up record \"{recordLabel}\" in {tableName}.";
            }
            else if (subtype == "create-record")
            {
                var tableGuidStr = inputDict.TryGetValue("TableId", out var tIdObj) ? tIdObj?.ToString() : null;
                string tableName = "Table";
                List<AppField> fields = new();
                Guid tGuid = Guid.Empty;
                if (!string.IsNullOrEmpty(tableGuidStr) && Guid.TryParse(tableGuidStr, out tGuid))
                {
                    var meta = GetOrFetchTableMetadataAsync(tGuid, ct).GetAwaiter().GetResult();
                    if (meta != null)
                    {
                        tableName = meta.Value.Table.Name;
                        fields = meta.Value.Fields;
                    }
                }

                friendlyInput["Table"] = tableName;
                if (inputDict.TryGetValue("FieldMappings", out var fmObj) && fmObj != null)
                {
                    friendlyInput["Fields"] = MapFieldValuesToUserFriendly(fields, AsDictionary(fmObj));
                }

                var createdRecordGuidStr = outputDict.TryGetValue("CreatedRecordPublicId", out var crIdObj) ? crIdObj?.ToString() : null;
                string recordDisplayName = createdRecordGuidStr ?? "New Record";
                if (!string.IsNullOrEmpty(createdRecordGuidStr) && Guid.TryParse(createdRecordGuidStr, out var crGuid) && fields.Count > 0)
                {
                    var meta = GetOrFetchTableMetadataAsync(tGuid, ct).GetAwaiter().GetResult();
                    if (meta != null)
                    {
                        // The step's output already holds the created record's stored values (read back after the insert, decrypted):
                        // the record is named from them instead of being read again — a loop creating a million records read every
                        // one of them back here. Output written before it carried the values still reads the record.
                        var storedValues = StoredFieldValues(fields, outputDict);
                        recordDisplayName = storedValues.Count > 0
                            ? GetRecordDisplayValue(meta.Value.Table, fields, storedValues, crGuid.ToString())
                            : GetOrFetchRecordDisplayAsync(meta.Value.Table, fields, crGuid, ct).GetAwaiter().GetResult();
                    }
                }

                var createdRid = ReadNumericRecordId(outputDict);
                friendlyOutput["Record ID"] = createdRid;
                friendlyOutput["Record"] = recordDisplayName;
                friendlyOutput["CreatedRecordPublicId"] = createdRecordGuidStr;
                friendlyOutput["Status"] = "Created";
                // Full created record (every field value Quickbase lists under the step's output).
                friendlyOutput["Fields"] = MapFieldValuesToUserFriendly(fields, WithoutRawAliases(outputDict));

                metadata["table"] = new Dictionary<string, object?> { { "name", tableName }, { "table_id", tableGuidStr } };
                metadata["field_labels"] = BuildFieldLabelMap(fields);

                technicalDetails["TablePublicId"] = tableGuidStr;
                technicalDetails["CreatedRecordPublicId"] = createdRecordGuidStr;
                technicalDetails["CreatedRecordId"] = createdRid;

                logMessage = $@"Created record ""{recordDisplayName}"" in {tableName}.";
            }
            else if (subtype == "update-record")
            {
                var tableGuidStr = inputDict.TryGetValue("TableId", out var tIdObj) ? tIdObj?.ToString() : null;
                var targetRecordGuidStr = inputDict.TryGetValue("TargetRecordId", out var trIdObj) ? trIdObj?.ToString() : null;

                string tableName = "Table";
                string recordDisplayName = targetRecordGuidStr ?? "Record";
                List<AppField> fields = new();

                if (!string.IsNullOrEmpty(tableGuidStr) && Guid.TryParse(tableGuidStr, out var tGuid))
                {
                    var meta = GetOrFetchTableMetadataAsync(tGuid, ct).GetAwaiter().GetResult();
                    if (meta != null)
                    {
                        tableName = meta.Value.Table.Name;
                        fields = meta.Value.Fields;

                        if (!string.IsNullOrEmpty(targetRecordGuidStr) && Guid.TryParse(targetRecordGuidStr, out var trGuid))
                        {
                            recordDisplayName = GetOrFetchRecordDisplayAsync(meta.Value.Table, fields, trGuid, ct).GetAwaiter().GetResult();
                        }
                    }
                }

                long? updatedRid = ReadNumericRecordId(outputDict);
                if (updatedRid == null && Guid.TryParse(tableGuidStr, out var updTableGuid) && Guid.TryParse(targetRecordGuidStr, out var updRecordGuid))
                {
                    var updMeta = GetOrFetchTableMetadataAsync(updTableGuid, ct).GetAwaiter().GetResult();
                    if (updMeta != null)
                        updatedRid = GetOrFetchRecordNumericIdAsync(updMeta.Value.Table, updRecordGuid, ct).GetAwaiter().GetResult();
                }

                friendlyInput["Table"] = tableName;
                friendlyInput["Record ID"] = updatedRid;
                friendlyInput["Record"] = recordDisplayName;
                if (inputDict.TryGetValue("FieldMappings", out var fmObj) && fmObj != null)
                {
                    friendlyInput["Fields"] = MapFieldValuesToUserFriendly(fields, AsDictionary(fmObj));
                }

                friendlyOutput["Record ID"] = updatedRid;
                friendlyOutput["Record"] = recordDisplayName;
                friendlyOutput["UpdatedRecordPublicId"] = targetRecordGuidStr;
                friendlyOutput["Status"] = "Updated";
                // Full record after the update, not only the submitted fields.
                friendlyOutput["Fields"] = MapFieldValuesToUserFriendly(fields, WithoutRawAliases(outputDict));

                metadata["table"] = new Dictionary<string, object?> { { "name", tableName }, { "table_id", tableGuidStr } };
                metadata["field_labels"] = BuildFieldLabelMap(fields);

                technicalDetails["TablePublicId"] = tableGuidStr;
                technicalDetails["TargetRecordPublicId"] = targetRecordGuidStr;
                technicalDetails["TargetRecordId"] = updatedRid;

                logMessage = $@"Updated record ""{recordDisplayName}"" in {tableName}.";
            }
            else if (subtype == "delete-record")
            {
                var tableGuidStr = inputDict.TryGetValue("TableId", out var tIdObj) ? tIdObj?.ToString() : null;
                var targetRecordGuidStr = inputDict.TryGetValue("TargetRecordId", out var trIdObj) ? trIdObj?.ToString() : null;

                string tableName = "Table";
                string recordDisplayName = targetRecordGuidStr ?? "Record";
                // The record is gone by the time history is formatted; the engine captured its name before deleting.
                if (outputDict.TryGetValue("DeletedRecordName", out var deletedNameObj) && !string.IsNullOrWhiteSpace(deletedNameObj?.ToString()))
                    recordDisplayName = deletedNameObj!.ToString()!;
                
                if (!string.IsNullOrEmpty(tableGuidStr) && Guid.TryParse(tableGuidStr, out var tGuid))
                {
                    var meta = GetOrFetchTableMetadataAsync(tGuid, ct).GetAwaiter().GetResult();
                    if (meta != null)
                    {
                        tableName = meta.Value.Table.Name;
                        if (!string.IsNullOrEmpty(targetRecordGuidStr) && Guid.TryParse(targetRecordGuidStr, out var trGuid))
                        {
                            if (_recordDisplayCache.TryGetValue(trGuid, out var cachedName))
                            {
                                recordDisplayName = cachedName;
                            }
                        }
                    }
                }

                // The record is gone by now; the engine captured its numeric id before deleting.
                long? deletedRid = outputDict.TryGetValue("DeletedRecordId", out var delRidObj) && long.TryParse(delRidObj?.ToString(), out var delRid) ? delRid : null;
                // A step naming its record by Record ID that failed before deleting still shows the Record ID it was given.
                if (deletedRid == null && long.TryParse(targetRecordGuidStr, out var givenRid)) deletedRid = givenRid;

                friendlyInput["Table"] = tableName;
                friendlyInput["Record ID"] = deletedRid;
                friendlyInput["Record"] = recordDisplayName;

                friendlyOutput["Record ID"] = deletedRid;
                friendlyOutput["Status"] = "Deleted";
                friendlyOutput["Record"] = recordDisplayName;

                technicalDetails["TablePublicId"] = tableGuidStr;
                technicalDetails["TargetRecordPublicId"] = targetRecordGuidStr;
                technicalDetails["TargetRecordId"] = deletedRid;

                logMessage = $@"Deleted record ""{recordDisplayName}"" from {tableName}.";
            }
            else if (string.Equals(type, "condition", StringComparison.OrdinalIgnoreCase) || string.Equals(subtype, "condition", StringComparison.OrdinalIgnoreCase))
            {
                if (inputDict.TryGetValue("ResolvedRules", out var rrObj) && rrObj != null)
                {
                    friendlyInput["Evaluated Rules"] = AsList(rrObj);
                }
                if (inputDict.TryGetValue("RuleGroups", out var rgObj) && rgObj != null)
                {
                    friendlyInput["Criteria"] = rgObj;
                }
                else
                {
                    var left = inputDict.TryGetValue("LeftOperand", out var l) ? l?.ToString() : string.Empty;
                    var right = inputDict.TryGetValue("RightOperand", out var r) ? r?.ToString() : string.Empty;
                    var op = inputDict.TryGetValue("Operator", out var o) ? o?.ToString() : "equals";
                    friendlyInput["Left"] = left;
                    friendlyInput["Operator"] = op;
                    friendlyInput["Right"] = right;
                }

                var matched = false;
                if (outputDict.TryGetValue("Matched", out var mObj) && mObj != null)
                {
                    if (mObj is bool b) matched = b;
                    else if (bool.TryParse(mObj.ToString(), out var bVal)) matched = bVal;
                }
                var branch = outputDict.TryGetValue("EvaluatedBranch", out var bObj) ? bObj?.ToString() : (matched ? "children" : "elsechildren");
                var branchLabel = branch == "children" ? "Yes" : "No";

                friendlyOutput["Matched"] = matched;
                friendlyOutput["Executed Branch"] = branchLabel;

                logMessage = matched 
                    ? "Condition matched. Executed the Yes branch." 
                    : "Condition failed. Executed the No branch.";
            }
            else if (subtype is "loop" or "for-each")
            {
                var loopOverStepId = inputDict.TryGetValue("LoopOverStepId", out var losId) ? losId?.ToString() : string.Empty;
                var itemCount = inputDict.TryGetValue("ItemCount", out var icObj) ? icObj?.ToString()
                    : inputDict.TryGetValue("TotalCount", out var tcObj) ? tcObj?.ToString() : "0";

                string sourceStepLabel = loopOverStepId;
                if (long.TryParse(loopOverStepId, out var sId) && _stepLabelCache.TryGetValue(sId, out var sLabel))
                {
                    sourceStepLabel = sLabel;
                }

                friendlyInput["Loop Over"] = sourceStepLabel;
                friendlyInput["Items Count"] = int.TryParse(itemCount, out var ic) ? ic : 0;

                var iterationCount = outputDict.TryGetValue("IterationCount", out var itcObj) ? itcObj?.ToString() : itemCount;
                friendlyOutput["Iterations"] = int.TryParse(iterationCount, out var itc) ? itc : 0;
                if (outputDict.TryGetValue("BatchCount", out var batches)) friendlyOutput["Batches"] = batches;
                if (outputDict.TryGetValue("BatchSize", out var batchSize)) friendlyOutput["Records Per Batch"] = batchSize;
                if (outputDict.TryGetValue("FailedIterationCount", out var failedIterations)) friendlyOutput["Failed Iterations"] = failedIterations;
                friendlyOutput["Status"] = "Completed";

                logMessage = $"Loop completed successfully for {iterationCount} items.";
            }
            else if (subtype == "stop")
            {
                var reason = inputDict.TryGetValue("Reason", out var rObj) ? rObj?.ToString() : "Execution halted by PowerFlow stop action.";
                friendlyInput["Reason"] = reason;
                friendlyOutput["Status"] = "Stopped";
                friendlyOutput["Reason"] = reason;

                logMessage = $"Execution halted: {reason}";
            }
            else if (subtype == "send-email" || subtype == "send-email-outlook" || subtype == "send an email")
            {
                var to = inputDict.TryGetValue("To", out var tVal) ? tVal?.ToString() : string.Empty;
                var subject = inputDict.TryGetValue("Subject", out var sVal) ? sVal?.ToString() : string.Empty;
                var body = inputDict.TryGetValue("Body", out var bVal) ? bVal?.ToString() : string.Empty;

                if (inputDict.TryGetValue("QuickbaseInput", out var qbInput) && qbInput is IDictionary<string, object?> qbValues)
                {
                    // Outlook account: Quickbase's Input (every mapped value, the whole body) and its account as the Output.
                    foreach (var (key, value) in qbValues) friendlyInput[key] = value;
                    friendlyInput["To"] = to;
                    friendlyInput["Subject"] = subject;
                    friendlyOutput["Status"] = string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase) ? "Failed" : "Sent";
                    AddOutlookAccount(friendlyOutput, step);
                }
                else
                {
                    friendlyInput["To"] = to;
                    friendlyInput["Subject"] = subject;
                    friendlyInput["Body"] = body.Length > 200 ? body.Substring(0, 200) + "... [TRUNCATED]" : body;
                    friendlyOutput["Status"] = "Sent";
                }
                
                logMessage = $"Sent email to {to} with subject \"{subject}\".";
            }
            else if (subtype == "make-request")
            {
                var url = inputDict.TryGetValue("Url", out var urlObj) ? urlObj?.ToString() : string.Empty;
                var method = inputDict.TryGetValue("Method", out var mVal) ? mVal?.ToString() : "GET";
                
                string domain = string.Empty;
                try
                {
                    var uri = new Uri(url);
                    domain = uri.Host;
                }
                catch
                {
                    domain = url;
                }

                friendlyInput["URL"] = url;
                friendlyInput["Method"] = method;

                if (inputDict.TryGetValue("Headers", out var hObj) && hObj != null)
                {
                    friendlyInput["Headers"] = AsDictionary(hObj);
                }

                if (inputDict.TryGetValue("Body", out var requestBody)) friendlyInput["Body"] = requestBody;
                if (inputDict.TryGetValue("QueryParameters", out var query)) friendlyInput["Query Parameters"] = query;
                if (inputDict.TryGetValue("RequestMode", out var mode)) friendlyInput["Request Mode"] = mode;

                // An absent response is not an HTTP 200 (for example DNS or timeout failures).
                object? httpStatus = null;
                if (inputDict.TryGetValue("HTTPStatus", out var actualStatus)) httpStatus = actualStatus;
                else if (outputDict.TryGetValue("HTTPStatus", out var legacyStatus)) httpStatus = legacyStatus;
                else if (outputDict.TryGetValue("HttpStatusCode", out var legacyCode)) httpStatus = legacyCode;
                friendlyOutput["HTTP Status"] = httpStatus;
                if (inputDict.TryGetValue("StatusMessage", out var statusMessage)) friendlyOutput["Status Message"] = statusMessage;
                if (inputDict.TryGetValue("ResponseHeaders", out var responseHeaders)) friendlyOutput["Response Headers"] = responseHeaders;
                if (inputDict.TryGetValue("ResponseSize", out var responseSize)) friendlyOutput["Response Size (bytes)"] = responseSize;
                if (inputDict.TryGetValue("ResponseBody", out var responseBody)) friendlyOutput["Response Body"] = responseBody;
                else if (status != "Failed" && rawOutputJson != null)
                {
                    try { friendlyOutput["Response Body"] = JsonSerializer.Deserialize<JsonElement>(rawOutputJson); }
                    catch (JsonException) { friendlyOutput["Response Body"] = rawOutputJson; }
                }
                if (inputDict.TryGetValue("ResponseBodyAvailable", out var available)) friendlyOutput["Response Body Available"] = available;
                if (status == "Failed")
                {
                    friendlyOutput["Error"] = outputDict.GetValueOrDefault("ErrorMessage");
                    friendlyOutput["Exception Type"] = outputDict.GetValueOrDefault("ExceptionType");
                }
                logMessage = $"{method} request to {domain} {(status == "Failed" ? "failed" : "completed")}" +
                    (httpStatus == null ? " without an HTTP response." : $" with HTTP {httpStatus}.");
            }

            else if (subtype == "prepare-bulk-upsert")
            {
                var tableGuidStr = inputDict.TryGetValue("TableLabel", out var tlObj) ? tlObj?.ToString() : null;
                var mergeKeyFid = inputDict.TryGetValue("MergeKeyFid", out var mkObj) ? mkObj?.ToString() : null;

                string tableName = "Table";
                List<AppField> fields = new();
                if (!string.IsNullOrEmpty(tableGuidStr) && Guid.TryParse(tableGuidStr, out var tGuid))
                {
                    var meta = GetOrFetchTableMetadataAsync(tGuid, ct).GetAwaiter().GetResult();
                    if (meta != null)
                    {
                        tableName = meta.Value.Table.Name;
                        fields = meta.Value.Fields;
                    }
                }

                string friendlyMergeKey = mergeKeyFid ?? string.Empty;
                if (!string.IsNullOrEmpty(mergeKeyFid))
                {
                    var matchedField = FindFieldByReference(fields, mergeKeyFid);
                    if (matchedField != null)
                    {
                        friendlyMergeKey = !string.IsNullOrWhiteSpace(matchedField.Label) ? matchedField.Label : matchedField.Name;
                    }
                }

                friendlyInput["Table"] = tableName;
                friendlyInput["Merge Key"] = friendlyMergeKey;

                friendlyOutput["Session ID"] = technicalDetails["StepRefId"];
                friendlyOutput["Status"] = "Prepared";

                metadata["table"] = new Dictionary<string, object?> { { "name", tableName }, { "table_id", tableGuidStr } };
                metadata["field_labels"] = BuildFieldLabelMap(fields);

                logMessage = $"Prepared bulk upsert session for {tableName} merging on {friendlyMergeKey}.";
            }
            else if (subtype == "add-bulk-upsert-row")
            {
                var parentRefId = inputDict.TryGetValue("ParentUpsertStepRefId", out var pRef) ? pRef?.ToString()
                    : (inputDict.TryGetValue("BulkRecordSetStepId", out var bRef) ? bRef?.ToString()
                    : (inputDict.TryGetValue("parentStepRefId", out var psRef) ? psRef?.ToString() : string.Empty));
                
                friendlyInput["Parent Bulk Session ID"] = parentRefId;
                // The engine stores table + fid_N -> label under Metadata with the raw input; the
                // formatter has no table id here, so resolve labels from that map.
                var rowFieldLabels = new Dictionary<string, object?>();
                if (inputDict.TryGetValue("Metadata", out var rowMetaObj) && rowMetaObj != null)
                {
                    var rowMeta = AsDictionary(rowMetaObj);
                    if (rowMeta.TryGetValue("field_labels", out var rowLabelsObj) && rowLabelsObj != null)
                        rowFieldLabels = AsDictionary(rowLabelsObj);
                    metadata["field_labels"] = rowFieldLabels;
                    if (rowMeta.TryGetValue("table", out var rowTableObj) && rowTableObj != null)
                    {
                        metadata["table"] = rowTableObj;
                        var rowTable = AsDictionary(rowTableObj);
                        if (rowTable.TryGetValue("name", out var rowTableName)) friendlyInput["Table"] = rowTableName;
                    }
                }
                if (inputDict.TryGetValue("FieldMappings", out var fmObj) && fmObj != null)
                {
                    var rowLabelFields = rowFieldLabels
                        .Select(kv => new AppField { Fid = int.TryParse(kv.Key.Replace("fid_", ""), out var rowFid) ? rowFid : null, Name = kv.Value?.ToString() ?? kv.Key })
                        .Where(f => f.Fid.HasValue)
                        .ToList();
                    friendlyInput["Fields"] = MapFieldValuesToUserFriendly(rowLabelFields, AsDictionary(fmObj));
                }

                var rowCount = outputDict.TryGetValue("RowCount", out var rcObj) ? rcObj?.ToString() : "1";
                friendlyOutput["Total Enqueued Rows"] = int.TryParse(rowCount, out var rc) ? rc : 1;
                friendlyOutput["Status"] = "Row Added";

                logMessage = $"Added row to bulk upsert session. Enqueued total of {rowCount} rows.";
            }
            else if (subtype == "commit-upsert")
            {
                var parentRefId = inputDict.TryGetValue("ParentUpsertStepRefId", out var pRef) ? pRef?.ToString()
                    : (inputDict.TryGetValue("BulkRecordSetStepId", out var bRef) ? bRef?.ToString()
                    : (inputDict.TryGetValue("parentStepRefId", out var psRef) ? psRef?.ToString() : string.Empty));
                friendlyInput["Parent Bulk Session ID"] = parentRefId;

                var isFailed = string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase);
                var errorMsg = outputDict.TryGetValue("ErrorMessage", out var errObj) ? errObj?.ToString()
                    : (outputDict.TryGetValue("Error", out var errObj2) ? errObj2?.ToString() : null);

                if (isFailed || !string.IsNullOrWhiteSpace(errorMsg))
                {
                    friendlyOutput["Status"] = "Failed";
                    if (!string.IsNullOrWhiteSpace(errorMsg))
                    {
                        friendlyOutput["Error"] = errorMsg;
                    }
                    if (outputDict.TryGetValue("ExceptionType", out var exTypeObj) && exTypeObj != null)
                    {
                        friendlyOutput["ExceptionType"] = exTypeObj.ToString();
                    }

                    logMessage = !string.IsNullOrWhiteSpace(errorMsg)
                        ? $"Failed to commit bulk upsert: {errorMsg}"
                        : "Failed to commit bulk upsert.";
                }
                else
                {
                    var inserted = outputDict.TryGetValue("InsertedCount", out var insObj) ? insObj?.ToString()
                        : outputDict.TryGetValue("inserted_count", out var insSnakeObj) ? insSnakeObj?.ToString() : "0";
                    var updated = outputDict.TryGetValue("UpdatedCount", out var updObj) ? updObj?.ToString()
                        : outputDict.TryGetValue("updated_count", out var updSnakeObj) ? updSnakeObj?.ToString() : "0";

                    friendlyOutput["Inserted Record Count"] = int.TryParse(inserted, out var ins) ? ins : 0;
                    friendlyOutput["Updated Record Count"] = int.TryParse(updated, out var upd) ? upd : 0;
                    friendlyOutput["Status"] = "Committed";

                    logMessage = $"Committed bulk upsert. Inserted {inserted} records and updated {updated} records.";
                }
            }
            else if (subtype == "upload-file")
            {
                var fileUrl = inputDict.TryGetValue("FileUrl", out var fUrl) ? fUrl?.ToString() : string.Empty;
                var fileName = inputDict.TryGetValue("FileName", out var fName) ? fName?.ToString() : string.Empty;

                friendlyInput["File Source URL"] = fileUrl;
                friendlyInput["File Name"] = fileName;

                if (string.Equals(status, "Success", StringComparison.OrdinalIgnoreCase))
                {
                    var uploadedFileName = outputDict.TryGetValue("Name", out var unObj) ? unObj?.ToString() : fileName;
                    var size = outputDict.TryGetValue("Size", out var szObj) ? szObj?.ToString() : "0";
                    var cType = outputDict.TryGetValue("ContentType", out var ctObj) ? ctObj?.ToString() : "application/octet-stream";

                    friendlyOutput["Uploaded File Name"] = uploadedFileName;
                    friendlyOutput["File Size"] = long.TryParse(size, out var sz) ? sz : 0;
                    friendlyOutput["Content Type"] = cType;

                    logMessage = $"Uploaded file \"{uploadedFileName}\" successfully ({size} bytes).";
                }
                else
                {
                    var errorMessage = outputDict.TryGetValue("ErrorMessage", out var errorObj)
                        ? errorObj?.ToString()
                        : null;
                    errorMessage = string.IsNullOrWhiteSpace(errorMessage)
                        ? "The file could not be uploaded."
                        : errorMessage;

                    friendlyOutput["Error Message"] = errorMessage;
                    if (outputDict.TryGetValue("ExceptionType", out var exceptionType))
                        friendlyOutput["Exception Type"] = exceptionType?.ToString();
                    if (outputDict.TryGetValue("InnerError", out var innerError))
                        friendlyOutput["Inner Error"] = innerError?.ToString();

                    logMessage = $"Upload file failed: {errorMessage}";
                }
            }
            else if (subtype == "copy-records")
            {
                var sourceTableStr = inputDict.TryGetValue("SourceTable", out var stObj) ? stObj?.ToString() : null;
                var destTableStr = inputDict.TryGetValue("DestinationTable", out var dtObj) ? dtObj?.ToString() : null;
                var mergeRef = inputDict.TryGetValue("MergeField", out var mfObj) ? mfObj?.ToString() : null;

                (string Name, string? Id, List<AppField> Fields) ResolveTable(string? reference)
                {
                    var idPart = (reference ?? string.Empty).Split(':').Last();
                    if (Guid.TryParse(idPart, out var guid))
                    {
                        var meta = GetOrFetchTableMetadataAsync(guid, ct).GetAwaiter().GetResult();
                        if (meta != null) return (meta.Value.Table.Name, idPart, meta.Value.Fields);
                    }
                    return (reference ?? "Table", Guid.TryParse(idPart, out _) ? idPart : null, new List<AppField>());
                }

                string FieldLabel(List<AppField> tableFields, string reference)
                {
                    var raw = reference.StartsWith("fid_", StringComparison.Ordinal) ? reference[4..] : reference;
                    var matched = int.TryParse(raw, out var fidNumber)
                        ? tableFields.FirstOrDefault(f => f.Fid == fidNumber)
                        : tableFields.FirstOrDefault(f => f.Name == reference || f.Label == reference || f.PublicId.ToString() == reference);
                    return matched != null ? (!string.IsNullOrWhiteSpace(matched.Label) ? matched.Label : matched.Name) : reference;
                }

                List<string> FieldRefs(string key)
                {
                    if (!inputDict.TryGetValue(key, out var listObj) || listObj == null) return new List<string>();
                    var element = JsonSerializer.SerializeToElement(listObj);
                    return element.ValueKind == JsonValueKind.Array
                        ? element.EnumerateArray().Select(e => e.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                        : new List<string>();
                }

                var source = ResolveTable(sourceTableStr);
                var destination = ResolveTable(destTableStr);
                var sourceRefs = FieldRefs("SourceFields");
                var destinationRefs = FieldRefs("DestinationFields");
                var sourceLabels = sourceRefs.Select(r => FieldLabel(source.Fields, r)).ToList();
                var destinationLabels = destinationRefs.Select(r => FieldLabel(destination.Fields, r)).ToList();

                friendlyInput["Source Table"] = source.Name;
                friendlyInput["Destination Table"] = destination.Name;
                friendlyInput["Source Fields"] = sourceLabels;
                friendlyInput["Destination Fields"] = destinationLabels;
                friendlyInput["Field Mappings"] = sourceLabels.Zip(destinationLabels, (s, d) => $"{s} → {d}").ToList();
                if (!string.IsNullOrWhiteSpace(mergeRef))
                    friendlyInput["Merge Field"] = FieldLabel(destination.Fields, mergeRef);
                if (inputDict.TryGetValue("TerminateOnError", out var teObj))
                    friendlyInput["Terminate On Error"] = teObj;

                metadata["source_table"] = new Dictionary<string, object?> { { "name", source.Name }, { "table_id", source.Id } };
                metadata["destination_table"] = new Dictionary<string, object?> { { "name", destination.Name }, { "table_id", destination.Id } };
                var copyFieldLabels = BuildFieldLabelMap(source.Fields);
                foreach (var entry in BuildFieldLabelMap(destination.Fields))
                    copyFieldLabels.TryAdd(entry.Key, entry.Value);
                metadata["field_labels"] = copyFieldLabels;
                metadata["source_field_labels"] = BuildFieldLabelMap(source.Fields);
                metadata["destination_field_labels"] = BuildFieldLabelMap(destination.Fields);

                long ReadCopyCount(string pascal, string snake) =>
                    long.TryParse((outputDict.TryGetValue(pascal, out var v) ? v : outputDict.GetValueOrDefault(snake))?.ToString(), out var n) ? n : 0;

                // Every source record that was rejected, with the reason — so a failed copy says WHICH records and why, not just how many.
                // Source Record ID# first, then the merge value it was matched on, then what the record carried.
                void AddFailedRecords()
                {
                    var failed = AsList(outputDict.GetValueOrDefault("FailedRecords"));
                    if (failed.Count == 0) return;
                    friendlyOutput["Failed Records"] = failed.Select(item =>
                    {
                        var f = AsDictionary(item);
                        var entry = new Dictionary<string, object?>();
                        if (f.GetValueOrDefault("SourceRecordId") is { } sid) entry["Source Record ID#"] = sid;
                        if (f.GetValueOrDefault("MergeValue") is { } mv) entry["Merge Value"] = mv;
                        entry["Reason"] = f.GetValueOrDefault("Reason");
                        var carried = AsDictionary(f.GetValueOrDefault("Values"));
                        if (carried.Count > 0) entry["Source Values"] = carried;
                        if (f.GetValueOrDefault("SourcePublicId") is { } pid) entry["Source Record Public ID"] = pid;
                        return (object?)entry;
                    }).ToList();
                    var shown = failed.Count;
                    var total = ReadCopyCount("ErrorCount", "error_count");
                    var stored = ReadCopyCount("FailedRecordsStored", "failed_records_stored");
                    if (total > shown)
                        friendlyOutput["Failed Records Note"] = stored > shown
                            ? $"Showing the first {shown} of {total} rejected records here. Every rejected record is listed under \"All failed records\" below."
                            : $"Showing the first {shown} of {total} rejected records.";
                }

                var copyError = outputDict.TryGetValue("ErrorMessage", out var ceObj) ? ceObj?.ToString() : null;
                if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(copyError))
                {
                    friendlyOutput["Status"] = "Failed";
                    friendlyOutput["Error"] = PipelineEngine.SanitizeErrorMessage(copyError);
                    if (outputDict.ContainsKey("InsertedCount"))
                    {
                        friendlyOutput["Inserted Record Count"] = ReadCopyCount("InsertedCount", "inserted_count");
                        friendlyOutput["Updated Record Count"] = ReadCopyCount("UpdatedCount", "updated_count");
                        friendlyOutput["Error Count"] = ReadCopyCount("ErrorCount", "error_count");
                    }
                    AddFailedRecords();
                    if (outputDict.TryGetValue("ExceptionType", out var ceType) && ceType != null)
                        friendlyOutput["ExceptionType"] = ceType.ToString();
                    logMessage = $"Copy Records failed: {friendlyOutput["Error"]}";
                }
                else
                {
                    var insertedCount = ReadCopyCount("InsertedCount", "inserted_count");
                    var updatedCount = ReadCopyCount("UpdatedCount", "updated_count");
                    var errorCount = ReadCopyCount("ErrorCount", "error_count");
                    friendlyOutput["Inserted Record Count"] = insertedCount;
                    friendlyOutput["Updated Record Count"] = updatedCount;
                    friendlyOutput["Error Count"] = errorCount;
                    if (outputDict.TryGetValue("Errors", out var errsObj) && errsObj != null && errorCount > 0)
                        friendlyOutput["Errors"] = errsObj;
                    if (errorCount > 0) AddFailedRecords();
                    friendlyOutput["Status"] = errorCount > 0 ? "Completed with errors" : "Copied";
                    logMessage = $"Copied records from {source.Name} to {destination.Name}: {insertedCount} inserted, {updatedCount} updated, {errorCount} errors.";
                }
            }
            else if (subtype is PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.REPLY_EMAIL
                         or PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.SEND_EMAIL_ATTACHMENTS
                     && !outputDict.ContainsKey("_metadata"))
            {
                // A reply / send that failed: Quickbase still shows what it was going to send (its Input) and its account.
                friendlyInput["Raw Input"] = OutlookQuickbaseInput(inputDict, subtype);
                AddOutlookAccount(friendlyOutput, step);
                logMessage = $"Step executed: Type: {step.Type}, Subtype: {step.Subtype}";
            }
            else if (PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.IsOutlookStep(subtype) && outputDict.ContainsKey("_metadata"))
            {
                // Quickbase keeps a step's Metadata apart from its output: a search's output is its list of items, a send's / reply's
                // output the values it sent; Metadata (Batch / Loop, or Stats) is shown on its own.
                var isAction = subtype is PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.REPLY_EMAIL
                    or PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.SEND_EMAIL_ATTACHMENTS;
                friendlyInput["Raw Input"] = isAction ? OutlookQuickbaseInput(inputDict, subtype) : inputDict;
                if (isAction) AddOutlookAccount(friendlyOutput, step);
                var isList = outputDict.ContainsKey("records") && outputDict.ContainsKey("count");
                friendlyOutput["Raw Output"] = isList
                    ? outputDict["records"]
                    : outputDict.Where(kv => kv.Key != "_metadata").ToDictionary(kv => kv.Key, kv => kv.Value);
                friendlyOutput["Metadata"] = OutlookRunMetadata(outputDict["_metadata"]);
                logMessage = $"Step executed: Type: {step.Type}, Subtype: {step.Subtype}";
            }
            else
            {
                friendlyInput["Raw Input"] = inputDict;
                // A step whose result is null (Quickbase's Delete a Calendar Event, live 2026-12-07) shows null, not {}.
                if (outputDict.Remove(PipelineEngine.LINKED_RESOURCES_KEY, out var linked)) friendlyOutput["Linked Resources"] = linked;
                friendlyOutput["Raw Output"] = string.Equals(rawOutputJson?.Trim(), "null", StringComparison.Ordinal) ? null : outputDict;
                logMessage = $"Step executed: Type: {step.Type}, Subtype: {step.Subtype}";
            }

            // A failed step must say why it failed, whatever its success formatting looks like (a failed Search
            // would otherwise read "Found 0 records"). The steps listed here already format their own failures.
            if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase)
                && subtype is not ("create-record" or "update-record" or "make-request" or "upload-file" or "commit-upsert"
                    or "copy-records" or "pipeline-called" or "call-another-pipeline")
                && outputDict.TryGetValue("ErrorMessage", out var failedReasonObj) && !string.IsNullOrWhiteSpace(failedReasonObj?.ToString()))
            {
                var failedReason = PipelineEngine.SanitizeErrorMessage(failedReasonObj!.ToString());
                friendlyOutput.Clear();
                friendlyOutput["Status"] = "Failed";
                friendlyOutput["Error"] = failedReason;
                if (outputDict.TryGetValue("ExceptionType", out var failedType) && failedType != null)
                    friendlyOutput["ExceptionType"] = failedType;
                if (subtype is PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.REPLY_EMAIL
                    or PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.SEND_EMAIL_ATTACHMENTS
                    or PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.SEND_EMAIL)
                    AddOutlookAccount(friendlyOutput, step);
                var failedLabel = !string.IsNullOrWhiteSpace(step.Label) ? step.Label : (step.Subtype ?? step.Type);
                logMessage = $"{failedLabel} failed: {failedReason}";
            }
        }
        catch (Exception ex)
        {
            friendlyInput["Error"] = "Failed to format input context.";
            friendlyOutput["Error"] = ex.Message;
            logMessage = $"Step execution log failed: {ex.Message}";
        }

        // Sensitive recursively redacted payload build
        var auditInput = new Dictionary<string, object?>();
        foreach (var kvp in friendlyInput)
        {
            auditInput[kvp.Key] = SanitizeObject(kvp.Value);
        }

        var auditOutput = new Dictionary<string, object?>();
        foreach (var kvp in friendlyOutput)
        {
            auditOutput[kvp.Key] = SanitizeObject(kvp.Value);
        }

        // Technical details extraction
        var traceDetails = new Dictionary<string, object?>();
        foreach (var kvp in technicalDetails)
        {
            traceDetails[kvp.Key] = SanitizeObject(kvp.Value);
        }

        // Combined UI DTO formats inside database Context Json columns
        var finalInputContext = new Dictionary<string, object?>
        {
            { "Header", header },
            { "Input", auditInput },
            { "Metadata", metadata },
            { "TechnicalDetails", traceDetails }
        };

        var finalOutputContext = new Dictionary<string, object?>
        {
            { "Output", auditOutput },
            { "TechnicalDetails", traceDetails }
        };

        var inputJson = SerializeAndTruncate(finalInputContext, step.Subtype == "make-request" ? int.MaxValue : 32000);
        var outputJson = SerializeAndTruncate(finalOutputContext, step.Subtype == "make-request" ? int.MaxValue : step.Subtype == "copy-records" ? 1_000_000 : 32000);

        return (inputJson, outputJson, logMessage);
    }

    private object? FormatChangeState(Dictionary<string, object?>? valuesSource, List<AppField> fields)
    {
        if (valuesSource == null || valuesSource.Count == 0) return null;

        var fieldsList = new List<Dictionary<string, object?>>();
        foreach (var kvp in valuesSource)
        {
            var key = kvp.Key;
            AppField? matchedField = null;
            if (key.StartsWith("fid_", StringComparison.OrdinalIgnoreCase) && int.TryParse(key.Substring(4), out var num))
            {
                matchedField = FindFieldByFid(fields, num);
            }
            
            if (matchedField == null)
            {
                matchedField = fields.FirstOrDefault(f => f.Name.Equals(key, StringComparison.OrdinalIgnoreCase) || (f.Label != null && f.Label.Equals(key, StringComparison.OrdinalIgnoreCase)));
            }

            var fieldId = matchedField?.Fid ?? matchedField?.Id ?? 0;
            var fieldName = matchedField != null ? (!string.IsNullOrWhiteSpace(matchedField.Label) ? matchedField.Label : matchedField.Name) : key;
            var rawVal = kvp.Value;
            
            object? finalVal = rawVal;
            if (rawVal != null && matchedField != null && (matchedField.TypeCode.Equals("DATETIME", StringComparison.OrdinalIgnoreCase) || matchedField.TypeCode.Equals("DATE", StringComparison.OrdinalIgnoreCase)))
            {
                if (TryParseStoredUtc(rawVal, out var utcDt))
                {
                    finalVal = new Dictionary<string, object?>
                    {
                        { "@type", "datetime" },
                        { "time", new DateTimeOffset(utcDt).ToUnixTimeMilliseconds() },
                        { "iso", utcDt.ToString("yyyy-MM-ddTHH:mm:ssZ") }
                    };
                }
            }

            var fieldRep = new Dictionary<string, object?>
            {
                { "id", fieldId },
                { "name", fieldName },
                { "value", finalVal }
            };

            if (matchedField != null && rawVal != null)
            {
                var printVal = FormatPrintValue(rawVal, matchedField);
                if (printVal != null)
                {
                    fieldRep["printValue"] = printVal;
                }
            }

            fieldsList.Add(fieldRep);
        }

        return new Dictionary<string, object?>
        {
            { "fields", fieldsList }
        };
    }

    private static string? FormatPrintValue(object value, AppField field)
    {
        if (value == null) return null;
        var type = field.TypeCode?.ToUpperInvariant();
        if (type == "CURRENCY")
        {
            if (decimal.TryParse(value.ToString(), out var dec))
            {
                string symbol = "$";
                if (!string.IsNullOrWhiteSpace(field.Settings))
                {
                    try
                    {
                        using var settingsDoc = JsonDocument.Parse(field.Settings);
                        if (settingsDoc.RootElement.TryGetProperty("currencySymbol", out var symProp))
                        {
                            symbol = symProp.GetString() ?? "$";
                        }
                    }
                    catch {}
                }
                return $"{symbol}{dec:N2}";
            }
        }
        else if (type == "PERCENT")
        {
            if (decimal.TryParse(value.ToString(), out var dec))
            {
                return $"{dec * 100:N2}%";
            }
        }
        else if (type == "DATETIME" || type == "DATE")
        {
            if (TryParseStoredUtc(value, out var utc))
            {
                // A Date has no time of day to move; a Date & Time reads in the server's time, whatever form it arrived in.
                return (type == "DATE" ? utc : utc.ToLocalTime()).ToString("g");
            }
        }
        return null;
    }

    /// <summary>A stored date / date &amp; time as its UTC instant. The tables keep UTC, but a value read back from them
    /// (a record a pipeline step wrote, say) carries no zone — "2026-10-22T10:06:42.821" — while one from the API ends in "Z".
    /// Plain DateTime.TryParse took the first as the server's local time, moving it by the server's offset (5:30 on IST).</summary>
    private static bool TryParseStoredUtc(object value, out DateTime utc) =>
        DateTime.TryParse(value.ToString(), System.Globalization.CultureInfo.CurrentCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out utc);

    /// <summary>Maps raw keys like "fid_3" to the field's original label so users can decode raw input/output.</summary>
    private static Dictionary<string, object?> BuildFieldLabelMap(List<AppField> fields)
    {
        var map = new Dictionary<string, object?>();
        foreach (var f in fields)
        {
            map[$"fid_{f.Fid ?? f.Id}"] = !string.IsNullOrWhiteSpace(f.Label) ? f.Label : f.Name;
        }
        return map;
    }

    private Dictionary<string, object?> MapFieldValuesToUserFriendly(
        List<AppField> fields, 
        Dictionary<string, object?> rawValues)
    {
        var friendly = new Dictionary<string, object?>();
        var labelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            var displayName = !string.IsNullOrWhiteSpace(field.Label) ? field.Label : field.Name;
            if (!labelCounts.ContainsKey(displayName))
                labelCounts[displayName] = 0;
            labelCounts[displayName]++;
        }

        foreach (var kvp in rawValues)
        {
            var key = kvp.Key;
            AppField? matchedField = null;
            
            if (key.StartsWith("fid_", StringComparison.OrdinalIgnoreCase))
            {
                var suffix = key.Substring(4);
                if (int.TryParse(suffix, out var num))
                {
                    matchedField = FindFieldByFid(fields, num);
                }
            }
            
            if (matchedField == null)
            {
                matchedField = fields.FirstOrDefault(f => 
                    f.Name.Equals(key, StringComparison.OrdinalIgnoreCase) || 
                    (f.Label != null && f.Label.Equals(key, StringComparison.OrdinalIgnoreCase)));
            }

            if (matchedField != null)
            {
                var displayName = !string.IsNullOrWhiteSpace(matchedField.Label) ? matchedField.Label : matchedField.Name;
                if (labelCounts.TryGetValue(displayName, out var count) && count > 1)
                {
                    int occurrence = 1;
                    var idx = fields.IndexOf(matchedField);
                    var precedingMatchCount = fields.Take(idx).Count(f => 
                        (!string.IsNullOrWhiteSpace(f.Label) ? f.Label : f.Name).Equals(displayName, StringComparison.OrdinalIgnoreCase));
                    occurrence = precedingMatchCount + 1;
                    displayName = $"{displayName} ({occurrence})";
                }

                object? val = kvp.Value;
                if (val != null && (matchedField.TypeCode.Equals("DATETIME", StringComparison.OrdinalIgnoreCase) || matchedField.TypeCode.Equals("DATE", StringComparison.OrdinalIgnoreCase)))
                {
                    if (TryParseStoredUtc(val, out var utcDt))
                    {
                        val = new Dictionary<string, object?>
                        {
                            { "@type", "datetime" },
                            { "time", new DateTimeOffset(utcDt).ToUnixTimeMilliseconds() },
                            { "iso", utcDt.ToString("yyyy-MM-ddTHH:mm:ssZ") }
                        };
                    }
                }

                friendly[displayName] = val;
            }
            else
            {
                friendly[key] = kvp.Value;
            }
        }
        return friendly;
    }

    private string GetRecordDisplayValue(
        AppTable table, 
        List<AppField> fields, 
        Dictionary<string, object?> fieldValues, 
        string recordPublicId)
        => PipelineRecordDisplayName.Resolve(table, fields, fieldValues, recordPublicId);

    /// <summary>"an Email", "an Attachment", "a Calendar Event" (Quickbase's wording).</summary>
    private static string Article(string word) => "AEIOUaeiou".Contains(word[0]) ? "an" : "a";

    /// <summary>
    /// Quickbase's activity-log line for an Outlook step (live, 2026-12-02): the action ("Email Received", "Found no Emails",
    /// "Found an Email", "Found 3 Emails", "Found 2 Attachments" …), its kind (Trigger / Action / Query) and the channel
    /// operation shown as "Step". Null for other steps.
    /// </summary>
    public static (string Action, string Kind, string Operation)? OutlookActivity(string? subtype, int? itemCount)
    {
        // Quickbase words it from the item count: 0 → "Found no Emails", 1 → "Found an Email", and a search that failed (no count)
        // also reads "Found an Email" (live, 2026-12-02: shared mailbox the account cannot open).
        static string Found(int? count, string singular) => count switch
        {
            0 => $"Found no {singular}s",
            null => $"Found {Article(singular)} {singular}",
            1 => $"Found {Article(singular)} {singular}",
            _ => $"Found {count} {singular}s"
        };
        return subtype?.ToLowerInvariant() switch
        {
            PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.NEW_EMAIL => ("Email Received", "Trigger", "on_create"),
            "outlook-lookup-email" => ("Look Up an Email", "Action", "look_up"),
            "outlook-reply-email" => ("Reply to an email", "Action", "reply_to_email"),
            "outlook-send-email-attachments" => ("Send an Email with Attachments", "Action", "send_email_attachment"),
            "send-email-outlook" => ("Send an Email", "Action", "send_email"),
            "outlook-search-emails" => (Found(itemCount, "Email"), "Query", "search"),
            "outlook-search-attachments" => (Found(itemCount, "Attachment"), "Query", "search"),
            "outlook-calendar-event-created" => ("Calendar Event Created", "Trigger", "on_create"),
            "outlook-calendar-event-updated" => ("Calendar Event Updated", "Trigger", "on_update"),
            "outlook-calendar-event-deleted" => ("Calendar Event Deleted", "Trigger", "on_delete"),
            "outlook-create-calendar-event" => ("Create a Calendar Event", "Action", "create"),
            "outlook-update-calendar-event" => ("Update a Calendar Event", "Action", "update"),
            "outlook-delete-calendar-event" => ("Delete a Calendar Event", "Action", "delete"),
            "outlook-lookup-calendar-event" => ("Look Up a Calendar Event", "Action", "look_up"),
            "outlook-fetch-calendar-event" => ("Fetched a Linked Calendar Event", "Action", "fetch_link"),
            "outlook-search-calendar-events" => (Found(itemCount, "Calendar Event"), "Query", "search"),
            _ => null
        };
    }

    /// <summary>
    /// Quickbase's Input of an Outlook reply / send (live, 2026-12-02): conversation_history (reply) followed by the mapped values
    /// it sends, flat; our recorded attachments and target email follow.
    /// </summary>
    public static Dictionary<string, object?> OutlookQuickbaseInput(IDictionary<string, object?> recorded, string? subtype)
    {
        var input = new Dictionary<string, object?>();
        var history = recorded.TryGetValue("ConversationHistory", out var h) ? h?.ToString() : null;
        if (subtype == PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.REPLY_EMAIL && history != null)
            input["conversation_history"] = history;
        if (recorded.TryGetValue("Output", out var sent))
        {
            if (sent is IDictionary<string, object?> map)
                foreach (var (key, value) in map) input[key] = value;
            else if (sent is System.Collections.IEnumerable pairs and not string)
                foreach (var pair in pairs)
                    if (pair is IDictionary<string, object?> kv && kv.TryGetValue("Key", out var k) && k != null)
                        input[k.ToString()!] = kv.TryGetValue("Value", out var v) ? v : null;
        }
        // Quickbase lists no content type for a reply that keeps the history.
        if (history == "keep") input.Remove("content_type");
        // Our own details after Quickbase's values; an empty attachment list is not shown.
        foreach (var extra in new[] { "Attachments", "EmailId", "SharedMailbox" })
        {
            input.Remove(extra);
            if (recorded.TryGetValue(extra, out var value) && value != null
                && !(value is System.Collections.ICollection { Count: 0 })) input[extra] = value;
        }
        return input;
    }

    /// <summary>Quickbase's Output of an Outlook action: the account it used (channel, account, user, options).</summary>
    private static void AddOutlookAccount(Dictionary<string, object?> output, PipelineStep step)
    {
        string? account = null, history = null;
        try
        {
            using var config = JsonDocument.Parse(string.IsNullOrWhiteSpace(step.ConfigJson) ? "{}" : step.ConfigJson);
            if (config.RootElement.TryGetProperty("outlookConnectionId", out var id) && id.ValueKind == JsonValueKind.String) account = id.GetString();
            if (step.Subtype == PowerBase.Application.Pipelines.Outlook.OutlookStepTypes.REPLY_EMAIL
                && config.RootElement.TryGetProperty("conversationHistory", out var ch) && ch.ValueKind == JsonValueKind.String)
                history = string.Equals(ch.GetString(), "keep", StringComparison.OrdinalIgnoreCase) ? "keep" : "truncate";
        }
        catch (JsonException) { }
        output["channel_id"] = "microsoft-outlook";
        output["account_id"] = account;
        output["user_id"] = null;
        output["options"] = history == null ? null : new Dictionary<string, object?> { ["conversation_history"] = history };
    }

    private static int? OutlookItemCount(Dictionary<string, object?> output)
    {
        if (output.TryGetValue("count", out var count) && count != null
            && int.TryParse(Convert.ToString(count, System.Globalization.CultureInfo.InvariantCulture), out var n)) return n;
        return output.TryGetValue("records", out var records) && records is System.Collections.ICollection items ? items.Count : null;
    }

    /// <summary>
    /// The Metadata of an Outlook step as Quickbase's activity shows it: a search shows only {"batch": {"size": n}} (live,
    /// 2026-12-02); the loop index (null outside a loop) stays readable by templates but is not listed.
    /// </summary>
    public static object? OutlookRunMetadata(object? metadata)
    {
        if (metadata is not IDictionary<string, object?> values) return metadata;
        var shown = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            if (string.Equals(key, "loop", StringComparison.OrdinalIgnoreCase)
                && value is IDictionary<string, object?> loop && loop.TryGetValue("index", out var index) && index == null)
                continue;
            shown[key] = value;
        }
        return shown;
    }

    private Dictionary<string, object?> DeserializeJsonToDict(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var doc = JsonDocument.Parse(json);
            return DeserializeJsonElementToDict(doc.RootElement);
        }
        catch
        {
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private Dictionary<string, object?> DeserializeJsonElementToDict(JsonElement el)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in el.EnumerateObject())
            {
                dict[prop.Name] = ConvertJsonElement(prop.Value);
            }
        }
        return dict;
    }

    private object? ConvertJsonElement(JsonElement el)
    {
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Object => DeserializeJsonElementToDict(el),
            JsonValueKind.Array => DeserializeJsonElementToList(el),
            _ => el.GetRawText()
        };
    }

    private List<object?> DeserializeJsonElementToList(JsonElement el)
    {
        var list = new List<object?>();
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                list.Add(ConvertJsonElement(item));
            }
        }
        return list;
    }

    private Dictionary<string, object?> AsDictionary(object? obj)
    {
        if (obj == null) return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (obj is Dictionary<string, object?> d) return d;
        if (obj is IDictionary<string, object?> id) return new Dictionary<string, object?>(id, StringComparer.OrdinalIgnoreCase);
        if (obj is JsonElement je && je.ValueKind == JsonValueKind.Object) return DeserializeJsonElementToDict(je);
        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    }

    private List<object?> AsList(object? obj)
    {
        if (obj == null) return new List<object?>();
        if (obj is List<object?> l) return l;
        if (obj is IEnumerable ie)
        {
            var res = new List<object?>();
            foreach (var item in ie) res.Add(item);
            return res;
        }
        if (obj is JsonElement je && je.ValueKind == JsonValueKind.Array) return DeserializeJsonElementToList(je);
        return new List<object?>();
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

        if (obj is JsonElement je)
        {
            return SanitizeJsonElement(je);
        }

        if (obj is IEnumerable enumerable)
        {
            var newList = new List<object?>();
            foreach (var item in enumerable)
            {
                newList.Add(SanitizeObject(item));
            }
            return newList;
        }

        var type = obj.GetType();
        if (type.IsClass)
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
                catch {}
            }
            return newDict;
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

    private static bool IsSensitiveKey(string key)
    {
        var sensitiveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "authorization", "proxy-authorization", "cookie", "set-cookie", 
            "password", "passwd", "token", "access_token", "refresh_token", 
            "api-key", "api_key", "x-api-key", "client-secret", "client_secret", "secret"
        };
        return sensitiveKeys.Any(sk => key.Contains(sk, StringComparison.OrdinalIgnoreCase));
    }

    private string SerializeAndTruncate(object obj, int maxChars = 32000)
    {
        try
        {
            var json = JsonSerializer.Serialize(obj);
            if (json.Length <= maxChars)
            {
                return json;
            }

            var truncatedObj = TruncateLargeProperties(obj);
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

    private static object? TruncateLargeProperties(object? obj)
    {
        if (obj == null) return null;

        if (obj is string str)
        {
            if (str.Length > 1000)
            {
                return str.Substring(0, 1000) + "... [TRUNCATED]";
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

        if (obj is IEnumerable enumerable)
        {
            var list = new List<object?>();
            int count = 0;
            foreach (var item in enumerable)
            {
                if (count > 20)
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

    private class NewEventStepConfig
    {
        public bool TriggerOnAdded { get; set; }
        public bool TriggerOnModified { get; set; }
        public bool TriggerOnDeleted { get; set; }
        public List<string>? SubsequentFields { get; set; }
    }
}
