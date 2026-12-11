using System.Text.Json;
using PowerBase.Application.AppLogs;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;
using PowerBase.Formula;

namespace PowerBase.Application.Records;

/// <summary>
/// Applies a set of field writes to a record and audits the before/after diff. Shared by
/// normal record edits (<see cref="Commands.UpdateRecord.UpdateRecordCommandHandler"/>) and
/// privileged Action Button writes (InvokeButtonAction), so both paths get identical
/// reference-value resolution, persistence, and audit-diff behavior.
/// </summary>
public interface IRecordWriteService
{
    /// <summary>Writes <paramref name="fieldValues"/> to the record and logs an audit entry.
    /// Returns the effective values actually persisted (post reference-override resolution),
    /// keyed by Fid — callers can use this to report back what changed.</summary>
    Task<IReadOnlyDictionary<long, object?>> ApplyAsync(
        AppTable table,
        IReadOnlyList<AppField> fields,
        Guid recordPublicId,
        IReadOnlyDictionary<long, object?> fieldValues,
        string auditAction,
        string entityTitle,
        CancellationToken ct = default,
        System.Data.IDbTransaction? transaction = null,
        bool suppressInterception = false,
        Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null,
        IReadOnlyDictionary<string, object?>? existingRecord = null,
        Guid? reportId = null,
        bool isGridEditSave = false,
        bool showDuplicateRecordId = false,
        Guid? formId = null);
}

public sealed class RecordWriteService : IRecordWriteService
{
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IRelationshipRepository _relRepo;
    private readonly IAppUserRepository _appUserRepo;
    private readonly IUserRepository _userRepo;
    private readonly IAuditRepository _auditRepo;
    private readonly IPipelineTriggerInterceptor _triggerInterceptor;
    private readonly FormulaEngine _engine;
    private readonly IAppRepository _appRepo;
    private readonly IFormRuleRepository _formRuleRepo;
    private readonly IFormRepository _formRepo;
    private readonly IReportRepository _reportRepo;
    private readonly IQueryContext _queryContext;
    private readonly IAppLogCollector? _appLog;

    public RecordWriteService(
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IRelationshipRepository relRepo,
        IAppUserRepository appUserRepo,
        IUserRepository userRepo,
        IAuditRepository auditRepo,
        IPipelineTriggerInterceptor triggerInterceptor,
        FormulaEngine engine,
        IAppRepository appRepo,
        IFormRuleRepository formRuleRepo,
        IFormRepository formRepo,
        IReportRepository reportRepo,
        IQueryContext queryContext,
        IAppLogCollector? appLog = null)
    {
        _appLog = appLog;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _relRepo = relRepo;
        _appUserRepo = appUserRepo;
        _userRepo = userRepo;
        _auditRepo = auditRepo;
        _triggerInterceptor = triggerInterceptor;
        _engine = engine;
        _appRepo = appRepo;
        _formRuleRepo = formRuleRepo;
        _formRepo = formRepo;
        _reportRepo = reportRepo;
        _queryContext = queryContext;
    }

    private static bool AreValuesEqual(object? val1, object? val2, string? typeCode)
    {
        if (val1 == null && val2 == null) return true;
        if (val1 == null || val2 == null) return false;

        // Numeric normalization
        if (typeCode == "Number" || typeCode == "Numeric" || typeCode == "Decimal" || typeCode == "Integer" || typeCode == "Int")
        {
            if (decimal.TryParse(val1.ToString(), out var d1) && decimal.TryParse(val2.ToString(), out var d2))
            {
                return d1 == d2;
            }
        }

        // Date/Time normalization
        if (typeCode == "Date" || typeCode == "DateTime" || typeCode == "Time")
        {
            if (DateTime.TryParse(val1.ToString(), out var dt1) && DateTime.TryParse(val2.ToString(), out var dt2))
            {
                return dt1 == dt2;
            }
        }

        // Boolean normalization
        if (typeCode == "Boolean" || typeCode == "Bool")
        {
            if (bool.TryParse(val1.ToString(), out var b1) && bool.TryParse(val2.ToString(), out var b2))
            {
                return b1 == b2;
            }
        }

        return string.Equals(val1.ToString()?.Trim(), val2.ToString()?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyDictionary<long, object?>> ApplyAsync(
        AppTable table,
        IReadOnlyList<AppField> fields,
        Guid recordPublicId,
        IReadOnlyDictionary<long, object?> fieldValues,
        string auditAction,
        string entityTitle,
        CancellationToken ct = default,
        System.Data.IDbTransaction? transaction = null,
        bool suppressInterception = false,
        Action<PowerBase.Application.Common.Models.SearchIndexMessage>? onIndexMessageCreated = null,
        IReadOnlyDictionary<string, object?>? existingRecord = null,
        Guid? reportId = null,
        bool isGridEditSave = false,
        bool showDuplicateRecordId = false,
        Guid? formId = null)
    {
        // Bulk upsert already loaded the row on its transaction. Reusing that snapshot avoids a
        // second connection waiting on locks held by the bulk commit itself.
        var oldRecord = existingRecord ?? await _recordRepo.GetByPublicIdAsync(table, fields, recordPublicId, transaction, ct);

        // What the caller wrote into Date & Time fields is read as UTC instants in the app's zone before anything compares, validates or
        // audits it (text without a zone is the app's wall clock, text with Z or an offset is exact); the repository does the same for
        // writers that do not come through here.
        var app = await _appRepo.GetByIdAsync(table.AppId, ct);
        var appZone = PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc(app.TimeZoneId);
        fieldValues = RecordInstantValues.ToInstants(fields, fieldValues, appZone);

        // Current stored values by Fid, so a dependent-dropdown Reference is only re-validated when
        // it (or its controlling field) actually changes — see ReferenceWriteValidator.
        var existingByFid = new Dictionary<long, object?>();
        foreach (var f in fields.Where(f => f.Fid.HasValue && !PowerBase.Domain.Constants.PhysicalNaming.IsComputedTypeCode(f.TypeCode)))
        {
            if (oldRecord.TryGetValue(PowerBase.Domain.Constants.PhysicalNaming.GetPhysicalColumnName(f), out var stored))
                existingByFid[f.Fid!.Value] = stored;
        }

        // Snapshot fields are read-only after creation: a write that changes one is rejected here for every caller
        // (record edit, grid edit, Action Button, Pipeline update, Copy Records). A value equal to the stored one is fine.
        SnapshotWriteGuard.EnsureUnchanged(fields, fieldValues, (f, submitted) =>
            existingByFid.TryGetValue(f.Fid!.Value, out var stored) && AreValuesEqual(stored, submitted, f.TypeCode));

        // A calculated Reference (one made from a Formula field) is never chosen by the user: whatever is sent for it is
        // dropped here and the formula decides the parent below.
        fieldValues = CalculatedReferenceResolver.WithoutCalculated(fields, fieldValues);

        // Reference fields must point at an existing parent record; a value submitted as a
        // human key is resolved to the parent row Id here.
        var refOverrides = await ReferenceWriteValidator.ValidateAsync(
            fields, fieldValues, _tableRepo, _fieldRepo, _recordRepo, _relRepo, ct, existingByFid,
            new ReferenceFilterUsers(_userRepo, _appUserRepo, TimeZone: appZone));

        var effectiveValues = new Dictionary<long, object?>(fieldValues);
        foreach (var kvp in refOverrides)
            effectiveValues[kvp.Key] = kvp.Value;

        // User/MultiUser values submitted from the record form's picker (or an Action Button's
        // "Add Data" values) arrive as userPublicId Guid(s) — resolve to the long id the column
        // actually stores. See UserFieldValueResolver's doc comment for why.
        await UserFieldValueResolver.ResolveAsync(_userRepo, fields, effectiveValues, ct);

        // Calculated References: the parent each one's formula points at, worked out from the record as it will be after this
        // write (stored values with the written ones on top). Only those whose formula reads a field this write changes.
        // Dates written as text in formulas (ToText, '&') follow the app's date format, as in Quickbase.
        var formulaDateFormat = FormulaDateFormat.ForApp(app.Formatting);
        if (CalculatedReferenceResolver.CalculatedFields(fields).Count > 0)
        {
            var recordAfterWrite = new Dictionary<long, object?>(existingByFid);
            foreach (var kvp in effectiveValues) recordAfterWrite[kvp.Key] = kvp.Value;
            foreach (var (fid, parentRecordId) in await CalculatedReferenceResolver.ResolveAsync(
                         table, fields, recordAfterWrite, effectiveValues.Keys.ToList(), _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, ct,
                         new ReferenceFilterUsers(_userRepo, _appUserRepo, TimeZone: appZone), appZone, formulaDateFormat))
                effectiveValues[fid] = parentRecordId;
        }

        // Field-level Required / Unique / Format constraints (Quickbase-style) — checked against
        // the final values about to be persisted, excluding this record itself from the Unique
        // collision check. The app's configured Date Formatting is looked up here so Date/DateTime
        // text values from a client that bypasses the UI are validated against this app's format.
        var recordId = Convert.ToInt64(oldRecord["Id"]);
        var dateFormat = AppFormattingSettings.GetDateFormatString(app.Formatting);
        // A Unique value the edit leaves as it was is not checked again: a field made unique for new entries only (Quickbase's
        // "Check existing entries" off) may still hold an older repeat, and editing another field of that record must still save.
        await RecordConstraintValidator.ValidateAsync(table, fields, effectiveValues, _recordRepo, isCreate: false, excludeRecordId: recordId, ct, appDateFormat: dateFormat, transaction: transaction,
            isDuplicate: (f, value) => existingByFid.TryGetValue(f.Fid!.Value, out var stored) && AreValuesEqual(stored, value, f.TypeCode) ? false : null,
            showDuplicateRecordId: showDuplicateRecordId);

        // Custom Data Rule — same formula-based save gate as record creation (see
        // CreateRecordCommandHandler), covering both plain record edits and Action Button writes
        // that go through this shared service.
        await CustomDataRuleValidator.ValidateAsync(table, fields, effectiveValues, _tableRepo, _fieldRepo, _recordRepo, _engine, ct, appZone, formulaDateFormat);

        // Form Rules — server-side mirror of the form's client-side rule evaluation, covering
        // both plain record edits and Action Button writes that go through this shared service.
        // oldValuesByFid (for 'changed'/'notChanged' conditions) is a cheap in-memory re-keying of
        // the oldRecord snapshot already fetched above — separate from the beforeValues dict the
        // audit/pipeline-diff block below builds for its own purpose, since that one isn't built
        // yet at this point and (unlike this one) also needs afterValues/pipelineChangedFields
        // computed alongside it.
        var oldValuesByFid = fields
            .Where(f => f.Fid.HasValue)
            .ToDictionary(f => (long)f.Fid!.Value,
                f => oldRecord.TryGetValue(PowerBase.Domain.Constants.PhysicalNaming.GetPhysicalColumnName(f), out var ov) ? ov : null);
        await FormRuleServerValidator.ValidateAsync(
            table, fields, effectiveValues, oldValuesByFid, _queryContext.UserId,
            _formRuleRepo, _formRepo, _tableRepo, _fieldRepo, _recordRepo, _userRepo, _appUserRepo, _engine, ct,
            reportRepo: _reportRepo, reportId: reportId, isGridEditSave: isGridEditSave, timeZone: appZone, dateFormat: formulaDateFormat, formId: formId);

        await _recordRepo.UpdateAsync(table, fields, recordPublicId, effectiveValues, transaction, ct, onIndexMessageCreated);

        // Date Modified / Last Modified By are system-managed — never submitted, so
        // effectiveValues never carries them — even though UpdateAsync's own SQL just set
        // them for real (ModifiedOn = SYSUTCDATETIME(), ModifiedBy = QueryContext.UserId).
        // Without this, the afterValues loop below falls through to oldVal (the pre-update,
        // often-still-null value) for these two fields, so a pipeline trigger firing off this
        // update could never resolve {{steps.<trigger>.fid_N}} for them. Looked up by
        // PhysicalColumnName rather than a hardcoded fid, same as CreateRecordCommandHandler's
        // analogous backfill for Date Created / Record Owner on record-added.
        var modifiedOnField = fields.FirstOrDefault(f => f.IsSystem && f.PhysicalColumnName == "ModifiedOn" && f.Fid.HasValue);
        if (modifiedOnField != null) effectiveValues[modifiedOnField.Fid!.Value] = DateTime.UtcNow;
        var modifiedByField = fields.FirstOrDefault(f => f.IsSystem && f.PhysicalColumnName == "ModifiedBy" && f.Fid.HasValue);
        if (modifiedByField != null) effectiveValues[modifiedByField.Fid!.Value] = _queryContext.UserId;

        // Build before/after values and genuinely changed field IDs for pipeline triggering
        var beforeValues = new Dictionary<long, object?>();
        var afterValues = new Dictionary<long, object?>();
        var pipelineChangedFields = new List<AppField>();

        foreach (var f in fields)
        {
            if (f.Fid.HasValue)
            {
                var colKey = PowerBase.Domain.Constants.PhysicalNaming.GetPhysicalColumnName(f);
                var storedVal = oldRecord.TryGetValue(colKey, out var ov) ? ov : null;
                // A Date / Numeric Range is its two columns, as one { start, end } value: from the start column alone a trigger
                // filter saw a single number or date ("is 5" never held for a range from 1 to 9).
                var oldVal = PowerBase.Application.Pipelines.PipelineEngine.StoredFieldValue(oldRecord, f, storedVal);

                // Key by both Id and Fid for full evaluator & snapshot lookup compatibility
                beforeValues[f.Id] = oldVal;
                beforeValues[f.Fid.Value] = oldVal;

                if (effectiveValues.TryGetValue(f.Fid.Value, out var newVal))
                {
                    afterValues[f.Id] = newVal;
                    afterValues[f.Fid.Value] = newVal;

                    if (!f.IsSystem && !PowerBase.Domain.Constants.PhysicalNaming.IsComputedTypeCode(f.TypeCode) && !AreValuesEqual(storedVal, newVal, f.TypeCode))
                    {
                        pipelineChangedFields.Add(f);
                    }
                }
                else
                {
                    afterValues[f.Id] = oldVal;
                    afterValues[f.Fid.Value] = oldVal;
                }
            }
        }

        // Canonical pipeline changedFieldIds strictly contains f.Fid.Value (never f.Id)
        var changedFieldIds = pipelineChangedFields
            .Select(f => (long)f.Fid!.Value)
            .Distinct()
            .ToList();

        // Separate audit logging from pipeline trigger change detection:
        // Auditing only logs detailed field diffs for fields where IsAuditable == true
        var auditableChangedFields = pipelineChangedFields.Where(f => f.IsAuditable).ToList();

        // The application log (logs database) gets every changed field, old → new, whatever its "auditable" flag:
        // the flag only decides what the record page Stream (audit.ActivityLog, below) keeps.
        if (_appLog is not null && pipelineChangedFields.Count > 0)
        {
            Dictionary<string, string>? appUserNames = null;
            if (pipelineChangedFields.Any(f => f.TypeCode == "User"))
                appUserNames = (await _appUserRepo.ListByAppIdAsync(table.AppId, ct))
                    .ToDictionary(u => u.PublicId.ToString(), u => u.UserName, StringComparer.OrdinalIgnoreCase);
            object? Shown(AppField f, object? raw) =>
                f.TypeCode == "User" && raw?.ToString() is { } key && appUserNames?.TryGetValue(key, out var name) == true ? name : raw;

            var (allOld, allNew) = AppLogValues.Changes(pipelineChangedFields,
                f => Shown(f, oldRecord.TryGetValue(PowerBase.Domain.Constants.PhysicalNaming.GetPhysicalColumnName(f), out var v) ? v : null),
                f => Shown(f, effectiveValues.TryGetValue((long)f.Fid!.Value, out var v) ? v : null));
            _appLog.AttachValues(recordPublicId.ToString(), allOld, allNew);
        }

        if (auditableChangedFields.Count == 0)
        {
            // Log simple audit entry without diffs if no auditable fields changed
            await _auditRepo.LogActivityAsync(
                auditAction, AuditEntityTypes.Record, recordPublicId.ToString(),
                entityTitle,
                appId: table.AppId, ct: ct, tableId: table.Id, recordNumber: recordId);
        }
        else
        {
            // Resolve User-type fields: load app users once if any auditable User field changed
            Dictionary<string, string>? userNameMap = null;
            if (auditableChangedFields.Any(f => f.TypeCode == "User"))
            {
                var appUsers = await _appUserRepo.ListByAppIdAsync(table.AppId, ct);
                userNameMap = appUsers.ToDictionary(
                    u => u.PublicId.ToString(),
                    u => u.UserName,
                    StringComparer.OrdinalIgnoreCase);
            }

            string ResolveDisplay(AppField f, string? raw)
            {
                if (raw is null) return string.Empty;
                if (f.TypeCode == "User" && userNameMap is not null && userNameMap.TryGetValue(raw, out var name))
                    return name;
                return raw;
            }

            var oldValuesDict = auditableChangedFields.ToDictionary(
                f => f.Label ?? f.Name,
                f => ResolveDisplay(f, oldRecord.TryGetValue(PowerBase.Domain.Constants.PhysicalNaming.GetPhysicalColumnName(f), out var v) ? v?.ToString() : null)
            );
            var newValuesDict = auditableChangedFields.ToDictionary(
                f => f.Label ?? f.Name,
                f => ResolveDisplay(f, effectiveValues.TryGetValue((long)f.Fid!.Value, out var v) ? v?.ToString() : null)
            );

            await _auditRepo.LogActivityAsync(
                auditAction, AuditEntityTypes.Record, recordPublicId.ToString(),
                entityTitle,
                appId: table.AppId,
                oldValues: JsonSerializer.Serialize(oldValuesDict),
                newValues: JsonSerializer.Serialize(newValuesDict),
                ct: ct, tableId: table.Id, recordNumber: recordId);
        }

        // Invoke pipeline trigger interceptor if any genuine pipeline field changed, independent of IsAuditable
        if (pipelineChangedFields.Count > 0 && !suppressInterception)
        {
            await _triggerInterceptor.InterceptAsync(table, fields, recordPublicId, afterValues, "record-updated", ct, beforeValues, changedFieldIds);
        }

        return effectiveValues;
    }
}
