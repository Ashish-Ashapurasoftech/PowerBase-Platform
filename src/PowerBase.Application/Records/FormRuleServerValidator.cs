using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Forms;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Formula;
using PowerBase.Formula.Evaluation;
using PowerBase.Formula.Types;

namespace PowerBase.Application.Records;

/// <summary>
/// Server-side mirror of FormRendererComponent's client-side rule evaluation
/// (form-renderer.component.ts's evaluateRules/conditionsMet) — enforces the two rule actions
/// that actually mean "reject this write", Require and PreventSave, against every active Form
/// Rule on every form attached to the table being written, so a client that bypasses the
/// Add/Edit Record UI entirely (a direct API call) can't skip a rule the UI would have blocked
/// on. Every other action type (Show/Hide/Enable/Disable/ChangeLabel/ChangeValue/SetColor/
/// DisplayMessage) is a UI-presentation concern with no server-side meaning and is silently
/// skipped — see FormRuleActionType's doc comment for the full list.
///
/// Scope is one form, the same one the record page shows: the write's explicit form (?dfid=), else
/// its report's form, else the user's role form for the mode (Add on create, Edit on update), else
/// the table's default form — see FormPicker. Rules on the table's other forms are not checked.
///
/// Mirrors RecordConstraintValidator's dual-method shape (throwing ValidateAsync for
/// single-record callers, non-throwing CollectViolationsAsync for mass-update's aggregate-then-
/// throw-once pattern) and CustomDataRuleValidator's fail-open posture for anything that can't be
/// evaluated cleanly (a rule referencing a since-deleted field, or an Expression Mode formula
/// that fails to compile/evaluate) — that rule is skipped, not treated as a blocking failure,
/// since it was valid when authored and shouldn't be able to jam every future write on the table.
/// </summary>
public static class FormRuleServerValidator
{
    public static async Task ValidateAsync(
        AppTable table,
        IReadOnlyList<AppField> fields,
        IReadOnlyDictionary<long, object?> effectiveValues,
        IReadOnlyDictionary<long, object?>? oldValuesByFid,
        long currentUserId,
        IFormRuleRepository ruleRepo,
        IFormRepository formRepo,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IUserRepository userRepo,
        IAppUserRepository appUserRepo,
        FormulaEngine engine,
        CancellationToken ct,
        IReportRepository? reportRepo = null,
        Guid? reportId = null,
        bool isGridEditSave = false,
        TimeZoneInfo? timeZone = null,
        string? dateFormat = null,
        Guid? formId = null)
    {
        var violations = await CollectViolationsAsync(
            table, fields, effectiveValues, oldValuesByFid, currentUserId,
            ruleRepo, formRepo, tableRepo, fieldRepo, recordRepo, userRepo, appUserRepo, engine, ct,
            reportRepo: reportRepo, reportId: reportId, isGridEditSave: isGridEditSave, timeZone: timeZone, dateFormat: dateFormat, formId: formId);
        if (violations.Count > 0)
            // Grouped, not a plain ToDictionary — more than one rule can flag the same field
            // (e.g. two separate Require rules), which a flat ToDictionary can't hold.
            throw new ValidationException(
                violations.GroupBy(v => v.FieldId.ToString())
                    .ToDictionary(g => g.Key, g => g.Select(v => v.Message).ToArray()));
    }

    /// <summary>Same rules as <see cref="ValidateAsync"/>, but collects every violation instead
    /// of throwing on the first — used by mass-update's all-or-nothing pre-flight, alongside
    /// RecordConstraintValidator.CollectViolationsAsync.</summary>
    /// <param name="oldValuesByFid">The record's values before this write, keyed by Fid — null on
    /// create (there is no "before"). 'changed'/'notChanged' conditions never match when null.</param>
    /// <param name="currentUserId">The evaluating user's numeric id (IQueryContext.UserId) —
    /// resolves a User/MultiUser field condition's "the current user" option
    /// (FormRuleCondition.Value containing the '__current_user__' sentinel). This is the numeric
    /// space a User field's value lives in server-side (UserFieldValueResolver has already turned
    /// any userPublicId into this same long id by the time effectiveValues reaches here) — NOT
    /// the GUID the frontend's own resolution uses, which compares against the field's live
    /// pre-save value instead (see AppPermissionsResult.CurrentUserPublicId).</param>
    /// <param name="recordId">Echoed back on each violation for the caller's own reporting; not
    /// used for lookup. Defaults to Guid.Empty for single-record callers that don't need it.</param>
    public static async Task<List<RecordConstraintViolation>> CollectViolationsAsync(
        AppTable table,
        IReadOnlyList<AppField> fields,
        IReadOnlyDictionary<long, object?> effectiveValues,
        IReadOnlyDictionary<long, object?>? oldValuesByFid,
        long currentUserId,
        IFormRuleRepository ruleRepo,
        IFormRepository formRepo,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IUserRepository userRepo,
        IAppUserRepository appUserRepo,
        FormulaEngine engine,
        CancellationToken ct,
        Guid recordId = default,
        IReportRepository? reportRepo = null,
        Guid? reportId = null,
        bool isGridEditSave = false,
        TimeZoneInfo? timeZone = null,
        string? dateFormat = null,
        Guid? formId = null)
    {
        var violations = new List<RecordConstraintViolation>();
        // A Quickbase-compatible API write: Quickbase never runs form rules on API calls (see FormRuleBypass).
        if (FormRuleBypass.IsActive) return violations;

        // Grid Edit is the ONLY caller that can ever narrow or skip this check — isGridEditSave is
        // set exclusively by the report grid's own inline save (see UpdateRecordRequest.IsGridEditSave).
        // Every other write (the Add/Edit Record form, Quick Peek, child-record grids, Action
        // Buttons, pipelines, Mass Update, or a direct API call that doesn't set the flag) is checked
        // against the active rules of its one form (see the first branch below).
        //
        // For a Grid Edit save specifically: a reportId that resolves to a report on THIS table
        // narrows enforcement to just that report's CONFIGURED Grid Edit rules — so a rule the
        // report's picker explicitly excluded ("Skipped Rules") is actually skipped server-side
        // too, not just hidden client-side. No reportId (or one that doesn't resolve to this
        // table) means Grid Edit has no report context to scope to, so NOTHING is checked at all
        // — an explicit, intentional trade-off: the server is no longer authoritative for a Grid
        // Edit save with no report context, matching what was asked for.
        IReadOnlyList<FormRule> rules;
        if (!isGridEditSave)
        {
            // Only the rules of the form this write is made through — the same form the record page shows
            // (FormPicker: ?dfid=, then the report's form, then the role's Add/Edit form, then the default form).
            // Rules on the table's other forms belong to those forms and never block this save. A write with
            // no page behind it (pipeline, Action Button, Mass Update, API) gets the role's form for the mode.
            var form = await FormPicker.PickAsync(table.PublicId, table.AppId, oldValuesByFid is null ? "add" : "edit",
                reportId, formId, currentUserId, formRepo, reportRepo, appUserRepo, ct);
            var tableRules = await ruleRepo.ListActiveByTableIdAsync(table.Id, ct);
            rules = form == null ? tableRules : tableRules.Where(r => r.FormId == form.Id).ToList();
        }
        else
        {
            rules = reportId is { } rid && reportRepo != null && await reportRepo.GetAppTableIdByPublicIdAsync(rid, ct) == table.Id
                ? await reportRepo.GetAppliedGridEditRulesAsync(rid, ct)
                : Array.Empty<FormRule>();
        }
        if (rules.Count == 0) return violations;

        var fieldsByFid = fields.Where(f => f.Fid.HasValue).ToDictionary(f => (long)f.Fid!.Value);
        var isCreate = oldValuesByFid is null;
        // What the rules' CONDITIONS and expressions see. On an update the write usually carries only
        // the fields that were edited (a normal form save sends the changed ones; Grid Edit one cell;
        // Mass Update the chosen fields; system fields such as Date Created / Record ID / Record Owner
        // are never sent). Evaluating a condition against just those values made every other field
        // look blank, so "Date Created is blank" fired on a record that has a Date Created. The record's
        // stored values fill in underneath whatever was submitted. A create has no stored values, so
        // there it is just the submitted ones. The Require check below deliberately keeps using the
        // submitted values only (see "a field this write never touched isn't checked").
        var conditionValues = isCreate ? effectiveValues : MergeStoredValues(oldValuesByFid!, effectiveValues);
        // A User/MultiUser field's raw value is a numeric user id (or comma-joined ids) — 'contains'
        // is a free-text name/email search, so every id any rule's 'contains' condition might need
        // is resolved to a display name once, up front, rather than per-condition (mirrors the
        // frontend's resolveUserDisplayNames, called from form-renderer.component.ts's conditionsMet).
        var userNames = await ResolveContainsUserNamesAsync(rules, fieldsByFid, conditionValues, userRepo, ct);
        // The current user's app roles — a user can hold several (direct + group-derived), so a role
        // condition compares against the whole set. Fetched only when some rule actually has a role
        // condition, so writes to tables without one pay nothing. (This used to compare against the
        // TENANT-level role name, which isn't what the rule builder's role picker lists.)
        var needsRoles = rules.Any(r => r.IsExpressionMode
            ? r.ExpressionText?.Contains("UserRoles(", StringComparison.OrdinalIgnoreCase) == true
            : r.Conditions.Any(c => c.ConditionKind == "role"));
        IReadOnlyList<string> userRoles = needsRoles
            ? await appUserRepo.GetUserAppRoleNamesAsync(table.AppId, currentUserId, ct)
            : Array.Empty<string>();

        // A rule's Require/PreventSave actions target a form-layout element (TargetElementId),
        // not an AppField directly — resolved to AppFieldId via that rule's own form layout,
        // cached per FormId since several rules across the table can share one form.
        var elementFieldCache = new Dictionary<long, LayoutIndex>();

        foreach (var rule in rules)
        {
            bool met;
            if (rule.IsExpressionMode)
            {
                met = await EvaluateExpressionConditionAsync(rule, table, fields, conditionValues, tableRepo, fieldRepo, recordRepo, engine, userRoles, timeZone, ct, dateFormat);
            }
            else
            {
                met = ConditionsMet(rule, conditionValues, oldValuesByFid, userRoles, currentUserId, fieldsByFid, userNames, timeZone ?? TimeZoneInfo.Utc);
            }
            if (!met) continue;

            if (!elementFieldCache.TryGetValue(rule.FormId, out var layoutIndex))
            {
                var sections = await formRepo.GetLayoutAsync(rule.FormId, ct);
                var pages = await formRepo.GetPagesAsync(rule.FormId, ct);
                layoutIndex = new LayoutIndex(sections, pages);
                elementFieldCache[rule.FormId] = layoutIndex;
            }

            foreach (var action in rule.Actions)
            {
                if (action.ActionType == "PreventSave")
                {
                    string? message = null;
                    if (action.IsExpressionValue && !string.IsNullOrWhiteSpace(action.ActionValue))
                        message = await EvaluateExpressionActionValueAsync(action.ActionValue, table, fields, conditionValues, tableRepo, fieldRepo, recordRepo, engine, timeZone, ct, dateFormat);
                    else if (!string.IsNullOrWhiteSpace(action.ActionValue))
                        message = action.ActionValue;
                    message ??= $"This change is not allowed ('{rule.Name}').";
                    violations.Add(new RecordConstraintViolation(recordId, 0, "FormRule", message));
                    continue;
                }

                if (action.ActionType != "Require") continue;

                // A Require action can target one field, or a whole column / section / page: every
                // field element inside it is then required.
                foreach (var fidVal in layoutIndex.FieldIdsFor(action))
                {
                    if (!fieldsByFid.TryGetValue(fidVal, out var field)) continue;
                    // A computed field (Formula/Lookup/Summary/…) is never supplied by the user or present in
                    // the write payload — it only exists as a live value the client computes for display —
                    // so "required" would ALWAYS fail for it here even though the form shows a value.
                    // Requiring one is meaningless (nothing to type into); skip it, same fail-open posture
                    // as a rule aimed at a since-deleted field.
                    if (PhysicalNaming.IsComputedTypeCode(field.TypeCode)) continue;

                    var hasValue = effectiveValues.TryGetValue(fidVal, out var value);
                    // Update: a field this write never touched isn't checked (mirrors
                    // RecordConstraintValidator's own Required check for the same reason — nothing
                    // about this write is responsible for that field's existing, already-saved value).
                    if (!hasValue && !isCreate) continue;
                    var isBlank = !hasValue || PhysicalNaming.IsRequiredMissing(field.TypeCode, value);
                    if (!isBlank) continue;

                    var label = !string.IsNullOrWhiteSpace(field.Label) ? field.Label : field.Name;
                    violations.Add(new RecordConstraintViolation(recordId, fidVal, "FormRule", $"'{label}' is required."));
                }
            }
        }

        return violations;
    }

    /// <summary>The record's stored values with the submitted ones laid over them (a submitted value wins,
    /// including an explicit null/blank).</summary>
    private static Dictionary<long, object?> MergeStoredValues(
        IReadOnlyDictionary<long, object?> stored, IReadOnlyDictionary<long, object?> submitted)
    {
        var merged = new Dictionary<long, object?>(stored);
        foreach (var kvp in submitted) merged[kvp.Key] = kvp.Value;
        return merged;
    }

    private static bool ConditionsMet(
        FormRule rule,
        IReadOnlyDictionary<long, object?> effectiveValues,
        IReadOnlyDictionary<long, object?>? oldValuesByFid,
        IReadOnlyList<string> userRoles,
        long currentUserId,
        IReadOnlyDictionary<long, AppField> fieldsByFid,
        IReadOnlyDictionary<long, string> userNames,
        TimeZoneInfo zone)
    {
        if (rule.Conditions.Count == 0) return true;

        var results = rule.Conditions.Select(c =>
        {
            if (c.Operator is "changed" or "notChanged")
            {
                if (c.AppFieldId is not { } fid) return false;
                var oldVal = oldValuesByFid != null && oldValuesByFid.TryGetValue(fid, out var ov) ? ov : null;
                var newVal = effectiveValues.TryGetValue(fid, out var nv) ? nv : oldVal;
                // No "before" at all (create) — a field can't have "changed" from nothing it was
                // ever loaded with, so 'changed' never matches and 'notChanged' always does.
                var changed = oldValuesByFid != null && !ValuesEqual(oldVal, newVal);
                var baseResult = c.Operator == "changed" ? changed : !changed;
                if (!baseResult) return false;

                // Optional refinement — "changed FROM x TO y": does the OLD value additionally match
                // ChangeFrom*, and/or does the NEW value match ChangeTo*? Both use the SAME
                // operator/value vocabulary as a normal field condition (eq/ne/gt/lt/during/isEmpty/
                // …), just evaluated against a specific snapshot instead of "the current value".
                // Either half absent (null operator) is simply not checked. Mirrors the frontend's
                // identical refinement in form-renderer.component.ts/grid-rule-evaluator.ts.
                if (!string.IsNullOrEmpty(c.ChangeFromOperator) && !EvaluateSnapshotCondition(
                        c.ChangeFromOperator, c.ChangeFromValue, c.ChangeFromValueType, c.ChangeFromValueFieldId,
                        fid, oldVal, effectiveValues, currentUserId, fieldsByFid, userNames, zone))
                    return false;
                if (!string.IsNullOrEmpty(c.ChangeToOperator) && !EvaluateSnapshotCondition(
                        c.ChangeToOperator, c.ChangeToValue, c.ChangeToValueType, c.ChangeToValueFieldId,
                        fid, newVal, effectiveValues, currentUserId, fieldsByFid, userNames, zone))
                    return false;
                return true;
            }

            if (c.ConditionKind == "role")
                return EvalRoleOp(c.Operator, userRoles, c.Value);

            // during/notDuring check range CONTAINMENT (is this date inside a computed
            // {start,end} window), not a single-value comparison — doesn't fit EvalOp's
            // (current, ruleValue) contract, so it's handled here the same way changed/notChanged
            // is above. Mirrors the frontend's computeDuringRange (form-renderer.component.ts),
            // but stays on UTC (DateTime.UtcNow.Date) rather than that method's local-date
            // anchoring — same accepted, narrow client/server split 'today'/'yesterday' already
            // has here, only reachable via a direct API call bypassing the form UI entirely.
            if (c.Operator is "during" or "notDuring")
            {
                if (c.AppFieldId is not { } dfid || !effectiveValues.TryGetValue(dfid, out var dval) || dval is null)
                    return false;
                var dateStr = dval switch
                {
                    DateTime dt => DayOf(dt, fieldsByFid.GetValueOrDefault(dfid), zone),
                    DateOnly d => d.ToString("yyyy-MM-dd"),
                    _ => Convert.ToString(dval, System.Globalization.CultureInfo.InvariantCulture)?.Split('T')[0] ?? "",
                };
                var (count, unit) = ParseDuringValue(c.Value);
                var direction = c.ValueType ?? "duringCurrent";
                var (start, end) = ComputeDuringRange(direction, count, unit, zone);
                var inRange = string.CompareOrdinal(dateStr, start) >= 0 && string.CompareOrdinal(dateStr, end) <= 0;
                return c.Operator == "during" ? inRange : !inRange;
            }

            // DateRange/NumericRange: eq/ne compares the field's WHOLE {start,end} range against a
            // literal start/end pair (rule-condition-row.component.ts's rangeValue JSON encoding);
            // contains/notContains checks whether a single literal point falls inside the field's
            // range. Mirrors form-renderer.component.ts's identical range block — neither fits
            // EvalOp's (current, ruleValue) contract, so it's handled entirely here, same as
            // during/notDuring above.
            var rangeTypeCode = c.AppFieldId is { } rtf && fieldsByFid.TryGetValue(rtf, out var rangeField) ? rangeField.TypeCode : null;
            if (rangeTypeCode is "DateRange" or "NumericRange")
            {
                if (c.AppFieldId is not { } rfid) return false;
                var range = ParseRangeValue(effectiveValues.TryGetValue(rfid, out var rraw) ? rraw : null);
                if (c.Operator == "isEmpty") return range is null || (range.Value.Start is null && range.Value.End is null);
                if (c.Operator == "isNotEmpty") return range is not null && (range.Value.Start is not null || range.Value.End is not null);
                if (c.Operator is "eq" or "ne")
                {
                    var ruleRange = ParseRangeValue(c.Value);
                    var equal = RangesEqual(range, ruleRange, rangeTypeCode);
                    return c.Operator == "eq" ? equal : !equal;
                }
                var within = PointWithinRange(range, c.Value, rangeTypeCode);
                return c.Operator == "contains" ? within : !within;
            }

            var fieldVal = c.AppFieldId is { } f && effectiveValues.TryGetValue(f, out var v) ? v : null;
            var typeCode = rangeTypeCode;
            object? normalizedVal = NormalizeForCompare(typeCode, fieldVal, zone);
            // Only 'contains' — eq/ne/includes/notIncludes must keep comparing raw user ids, which
            // NormalizeForCompare already leaves untouched (it only special-cases File/Address/
            // DateTime), mirroring the frontend's own contains-only gating in conditionsMet.
            if ((typeCode == "User" || typeCode == "MultiUser") && c.Operator == "contains")
                normalizedVal = ResolveUserDisplayNames(fieldVal, userNames);
            var ruleVal = ResolveConditionValue(c, effectiveValues, currentUserId, fieldsByFid, zone);
            return EvalOp(c.Operator, normalizedVal, ruleVal);
        }).ToList();

        // Through the rule's nested subsets, if it has any (Quickbase's "and any of these…").
        var indexes = Enumerable.Range(0, results.Count).ToList();
        return FormRuleConditionTree.Evaluate(
            rule.ConditionLogic, FormRuleConditionTree.Parse(rule.ConditionGroupsJson), indexes,
            i => rule.Conditions[i].GroupKey, i => rule.Conditions[i].DisplayOrder, i => results[i]);
    }

    /// <summary>Evaluates ONE operator/value/valueType/valueFieldId spec (the same shape a normal
    /// field condition has) against an explicit snapshot value (the field's OLD or NEW value for a
    /// 'changed'/'notChanged' refinement) rather than always pulling the field's CURRENT value —
    /// otherwise identical to the tail of ConditionsMet's main per-condition switch (during/
    /// notDuring range-containment, DateRange/NumericRange whole-range or point-in-range, then the
    /// generic NormalizeForCompare+ResolveConditionValue+EvalOp path). A field reference
    /// (valueType 'field') still resolves against the CURRENT effectiveValues, same as everywhere
    /// else — only the compared field's OWN value is the snapshot.</summary>
    private static bool EvaluateSnapshotCondition(
        string op, string? value, string? valueType, long? valueFieldId,
        long fid, object? snapshotVal,
        IReadOnlyDictionary<long, object?> effectiveValues, long currentUserId,
        IReadOnlyDictionary<long, AppField> fieldsByFid, IReadOnlyDictionary<long, string> userNames, TimeZoneInfo zone)
    {
        var typeCode = fieldsByFid.TryGetValue(fid, out var fld) ? fld.TypeCode : null;

        if (op is "during" or "notDuring")
        {
            if (snapshotVal is null) return false;
            var dateStr = snapshotVal switch
            {
                DateTime dt => DayOf(dt, fld, zone),
                DateOnly d => d.ToString("yyyy-MM-dd"),
                _ => Convert.ToString(snapshotVal, System.Globalization.CultureInfo.InvariantCulture)?.Split('T')[0] ?? "",
            };
            var (count, unit) = ParseDuringValue(value);
            var direction = valueType ?? "duringCurrent";
            var (start, end) = ComputeDuringRange(direction, count, unit, zone);
            var inRange = string.CompareOrdinal(dateStr, start) >= 0 && string.CompareOrdinal(dateStr, end) <= 0;
            return op == "during" ? inRange : !inRange;
        }

        if (typeCode is "DateRange" or "NumericRange")
        {
            var range = ParseRangeValue(snapshotVal);
            if (op == "isEmpty") return range is null || (range.Value.Start is null && range.Value.End is null);
            if (op == "isNotEmpty") return range is not null && (range.Value.Start is not null || range.Value.End is not null);
            if (op is "eq" or "ne")
            {
                var ruleRange = ParseRangeValue(value);
                var equal = RangesEqual(range, ruleRange, typeCode);
                return op == "eq" ? equal : !equal;
            }
            var within = PointWithinRange(range, value, typeCode);
            return op == "contains" ? within : !within;
        }

        var normalizedVal = NormalizeForCompare(typeCode, snapshotVal, zone);
        if ((typeCode == "User" || typeCode == "MultiUser") && op == "contains")
            normalizedVal = ResolveUserDisplayNames(snapshotVal, userNames);
        var synthetic = new FormRuleCondition { AppFieldId = fid, Operator = op, Value = value, ValueType = valueType, ValueFieldId = valueFieldId };
        var ruleVal = ResolveConditionValue(synthetic, effectiveValues, currentUserId, fieldsByFid, zone);
        return EvalOp(op, normalizedVal, ruleVal);
    }

    /// <summary>A DateRange/NumericRange field's raw value is a JSON "{start,end}" blob (or,
    /// depending on the repository's own deserialization, an already-parsed IDictionary) — mirrors
    /// the frontend's parseRangeValue. Each part is null when absent; both null collapses to a
    /// null range (an open-ended single-sided range is meaningfully different from empty).</summary>
    private static (string? Start, string? End)? ParseRangeValue(object? raw)
    {
        if (raw is null) return null;
        string? start, end;
        if (raw is System.Collections.IDictionary dict)
        {
            start = dict["start"]?.ToString();
            end = dict["end"]?.ToString();
        }
        else
        {
            var json = raw as string;
            if (json is null) return null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
                start = GetRangePart(doc.RootElement, "start");
                end = GetRangePart(doc.RootElement, "end");
            }
            catch (System.Text.Json.JsonException) { return null; }
        }
        if (string.IsNullOrEmpty(start)) start = null;
        if (string.IsNullOrEmpty(end)) end = null;
        return start is null && end is null ? null : (start, end);
    }

    /// <summary>Reads a "start"/"end" property as text regardless of whether it was serialized as a
    /// JSON string or a JSON number (a NumericRange's parts may be either, depending on what wrote
    /// them) — unlike JsonElement.GetString(), which throws for a Number-kind value.</summary>
    private static string? GetRangePart(System.Text.Json.JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind == System.Text.Json.JsonValueKind.Null) return null;
        return v.ValueKind switch
        {
            System.Text.Json.JsonValueKind.String => v.GetString(),
            System.Text.Json.JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    /// <summary>eq/ne's whole-range comparison — mirrors the frontend's rangesEqual: a
    /// NumericRange compares both parts numerically ("5" and "5.0" match), a DateRange compares
    /// calendar days only (strips any time component). Two null ranges (both blank) count as
    /// equal.</summary>
    private static bool RangesEqual((string? Start, string? End)? a, (string? Start, string? End)? b, string typeCode)
    {
        string? Norm(string? v)
        {
            if (string.IsNullOrEmpty(v)) return null;
            return typeCode == "NumericRange"
                ? (double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : v)
                : v.Split('T')[0];
        }
        return Norm(a?.Start) == Norm(b?.Start) && Norm(a?.End) == Norm(b?.End);
    }

    /// <summary>contains/notContains — mirrors the frontend's pointWithinRange: is this single
    /// literal point (a date, or a number) inside the field's [start, end] range, inclusive on
    /// both ends? A missing start/end means that side is open-ended, not "never matches".</summary>
    private static bool PointWithinRange((string? Start, string? End)? range, string? ruleValue, string typeCode)
    {
        if (range is null || string.IsNullOrEmpty(ruleValue)) return false;
        if (typeCode == "NumericRange")
        {
            if (!double.TryParse(ruleValue, System.Globalization.CultureInfo.InvariantCulture, out var v)) return false;
            var s = range.Value.Start != null && double.TryParse(range.Value.Start, System.Globalization.CultureInfo.InvariantCulture, out var sv) ? sv : double.NegativeInfinity;
            var e = range.Value.End != null && double.TryParse(range.Value.End, System.Globalization.CultureInfo.InvariantCulture, out var ev) ? ev : double.PositiveInfinity;
            return v >= s && v <= e;
        }
        var vDate = ruleValue.Split('T')[0];
        if (range.Value.Start != null && string.CompareOrdinal(vDate, range.Value.Start.Split('T')[0]) < 0) return false;
        if (range.Value.End != null && string.CompareOrdinal(vDate, range.Value.End.Split('T')[0]) > 0) return false;
        return true;
    }

    /// <summary>Server-side mirror of the frontend's normalizeFieldValueForCompare
    /// (form-renderer.component.ts) — File's raw JSON blob becomes a comma-joined filename list,
    /// Address's raw JSON blob becomes a comma-joined non-empty-parts text, and a DateTime field's
    /// value gets minute precision ("yyyy-MM-ddTHH:mm") instead of EvalOp's own date-only
    /// formatting (a plain Date field is deliberately left as a raw DateTime — EvalOp already
    /// formats those as date-only, which is correct for Date; only DateTime needs the extra
    /// time-of-day component). Anything else (typeCode null/unrecognized) passes through
    /// unchanged.</summary>
    private static object? NormalizeForCompare(string? typeCode, object? raw, TimeZoneInfo zone)
    {
        if (raw is null) return raw;
        if (typeCode == "File") return ExtractFileNames(raw);
        if (typeCode == "Address") return ExtractAddressText(raw);
        // A Date & Time is an instant; the rule's value is the app zone's wall clock, so the field is read in that zone too.
        if (typeCode == "DateTime" && raw is DateTime dt) return PowerBase.Domain.ValueObjects.AppTimeZone.ToLocal(dt, zone).ToString("yyyy-MM-ddTHH:mm");
        return raw;
    }

    /// <summary>Mirrors the frontend's extractFileNames — a File field's raw value is a JSON blob
    /// (a single {name,...} object, or an array of them), never a plain string worth comparing
    /// verbatim.</summary>
    private static string ExtractFileNames(object? raw)
    {
        var json = raw as string;
        if (json is null) return Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            var names = new List<string>();
            void AddName(System.Text.Json.JsonElement item)
            {
                if (item.ValueKind == System.Text.Json.JsonValueKind.Object
                    && item.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String)
                    names.Add(n.GetString()!);
            }
            if (root.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var item in root.EnumerateArray()) AddName(item);
            else
                AddName(root);
            return string.Join(", ", names);
        }
        catch (System.Text.Json.JsonException) { return json; }
    }

    /// <summary>Mirrors the frontend's extractAddressText — an Address field's raw value is a JSON
    /// blob ({street1, street2, city, state, zip, country}), flattened to its non-empty parts
    /// comma-joined, the same shape ExtractFileNames produces for a filename list.</summary>
    private static string ExtractAddressText(object? raw)
    {
        var json = raw as string;
        if (json is null) return Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return "";
            string[] keys = ["street1", "street2", "city", "state", "zip", "country"];
            var parts = new List<string>();
            foreach (var k in keys)
                if (doc.RootElement.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(v.GetString()))
                    parts.Add(v.GetString()!);
            return string.Join(", ", parts);
        }
        catch (System.Text.Json.JsonException) { return json; }
    }

    /// <summary>Gathers every user id any active rule's 'contains' condition on a User/MultiUser
    /// field might need a display name for, and resolves them all in one batched call — mirrors
    /// the frontend's resolveUserDisplayNames, just done once up front here rather than lazily per
    /// condition (this runs before the per-rule Conditions loop, so it has to look across every
    /// rule's conditions at once instead of one rule's).</summary>
    private static async Task<IReadOnlyDictionary<long, string>> ResolveContainsUserNamesAsync(
        IReadOnlyList<FormRule> rules,
        IReadOnlyDictionary<long, AppField> fieldsByFid,
        IReadOnlyDictionary<long, object?> effectiveValues,
        IUserRepository userRepo,
        CancellationToken ct)
    {
        var ids = new HashSet<long>();
        foreach (var rule in rules)
        {
            if (rule.IsExpressionMode) continue;
            foreach (var c in rule.Conditions)
            {
                if (c.Operator != "contains" || c.AppFieldId is not { } fid) continue;
                if (!fieldsByFid.TryGetValue(fid, out var field)) continue;
                if (field.TypeCode != "User" && field.TypeCode != "MultiUser") continue;
                if (!effectiveValues.TryGetValue(fid, out var raw) || raw is null) continue;
                var raws = Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                foreach (var part in raws.Split(','))
                    if (long.TryParse(part.Trim(), out var uid)) ids.Add(uid);
            }
        }
        if (ids.Count == 0) return new Dictionary<long, string>();
        return await userRepo.GetNamesByIdsAsync(ids, ct);
    }

    /// <summary>Mirrors the frontend's resolveUserDisplayNames — a User/MultiUser field's raw value
    /// is a numeric user id (or comma-joined ids), never a display name, so 'contains' (a free-text
    /// name/email search) needs each id resolved via the userNames map built by
    /// ResolveContainsUserNamesAsync first. An id with no resolvable name (deleted user, bad data)
    /// falls back to the raw id text rather than being dropped.</summary>
    private static string ResolveUserDisplayNames(object? raw, IReadOnlyDictionary<long, string> userNames)
    {
        if (raw is null) return "";
        var raws = Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        return string.Join(", ", raws.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0)
            .Select(id => long.TryParse(id, out var uid) && userNames.TryGetValue(uid, out var name) ? name : id));
    }

    /// <summary>Normalized equality for 'changed'/'notChanged' — mirrors the frontend's
    /// valuesEqual: blank/null all count as the same "nothing", and everything else compares as
    /// a trimmed string so type/format noise (e.g. a decimal vs its string form) doesn't register
    /// as a change.</summary>
    private static bool ValuesEqual(object? a, object? b)
    {
        static string Norm(object? v)
        {
            if (v is null) return "";
            if (v is string s) return s.Trim();
            if (v is DateTime dt) return dt.ToString("yyyy-MM-dd");
            if (v is DateOnly d) return d.ToString("yyyy-MM-dd");
            return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)?.Trim() ?? "";
        }
        return Norm(a) == Norm(b);
    }

    /// <summary>Resolves a condition's relative-date valueType ('today'/'yesterday'/'tomorrow'/
    /// 'pastDays'/'futureDays'/'field') into a plain comparable string, mirroring the frontend's
    /// resolveConditionValue. Falls back to the condition's literal Value for everything else —
    /// substituting the '__current_user__' sentinel (comma-joined alongside literal userIds for
    /// includes/notIncludes, or standalone for eq/ne) with the evaluating user's own id first.</summary>
    private static string? ResolveConditionValue(FormRuleCondition c, IReadOnlyDictionary<long, object?> effectiveValues, long currentUserId, IReadOnlyDictionary<long, AppField> fieldsByFid, TimeZoneInfo zone)
    {
        var today = PowerBase.Domain.ValueObjects.AppTimeZone.LocalToday(zone);   // the app's today
        string Fmt(DateTime d) => d.ToString("yyyy-MM-dd");

        switch (c.ValueType)
        {
            case "today": return Fmt(today);
            case "yesterday": return Fmt(today.AddDays(-1));
            case "tomorrow": return Fmt(today.AddDays(1));
            case "pastDays": return Fmt(today.AddDays(-(int.TryParse(c.Value, out var pd) ? pd : 0)));
            case "futureDays": return Fmt(today.AddDays(int.TryParse(c.Value, out var fd) ? fd : 0));
            case "field":
                if (c.ValueFieldId is { } vf && effectiveValues.TryGetValue(vf, out var refVal) && refVal != null)
                {
                    // A referenced Date/DateTime field's raw value is still a live DateTime here —
                    // Convert.ToString(DateTime) produces its default culture-formatted text (e.g.
                    // "01/06/2026 00:00:00"), never an ISO date, so a "the value in the field"
                    // comparison against another Date field silently never matched. Fmt() covers it
                    // the same way the 'today' branches above already do; NormalizeForCompare covers
                    // File/Address/DateTime-precision the same as the condition's OWN field.
                    var refTypeCode = fieldsByFid.TryGetValue(vf, out var refField) ? refField.TypeCode : null;
                    var normalizedRef = NormalizeForCompare(refTypeCode, refVal, zone);
                    if (normalizedRef is DateTime refDt) return Fmt(refDt);
                    return Convert.ToString(normalizedRef, System.Globalization.CultureInfo.InvariantCulture);
                }
                return null;
            default:
                if (c.Value is not null && c.Value.Contains("__current_user__"))
                    return string.Join(',', c.Value.Split(',').Select(s => s.Trim() == "__current_user__" ? currentUserId.ToString() : s.Trim()));
                return c.Value;
        }
    }

    private static readonly string[] DuringUnits = ["day", "week", "month", "quarter", "year"];

    /// <summary>The calendar day a stored value falls on: a Date &amp; Time is an instant, so its day is the app zone's; a Date is as it is.</summary>
    private static string DayOf(DateTime value, AppField? field, TimeZoneInfo zone) =>
        (field is not null && PowerBase.Application.Reports.DateFilterZone.IsInstantField(field)
            ? PowerBase.Domain.ValueObjects.AppTimeZone.ToLocal(value, zone) : value).ToString("yyyy-MM-dd");

    /// <summary>"count:unit" (e.g. "2:month") — same encoding the frontend's parseDuringValue
    /// (both rule-condition-row.component.ts's UI copy and form-renderer.component.ts's runtime
    /// copy) and the report engine's ParseDuringValue (filter-condition-operators.ts) use.
    /// Malformed/missing input falls back to 1 week.</summary>
    private static (int Count, string Unit) ParseDuringValue(string? value)
    {
        var parts = (value ?? "").Split(':');
        var count = parts.Length > 0 && int.TryParse(parts[0], out var c) && c > 0 ? c : 1;
        var unit = parts.Length > 1 && DuringUnits.Contains(parts[1]) ? parts[1] : "week";
        return (count, unit);
    }

    /// <summary>Port of RunReportQueryHandler's ResolveDuringCondition/ComputeDuringRange (the
    /// report Static Filters' "is during" resolution) — same period-boundary math (Monday-aligned
    /// weeks, calendar month/quarter/year starts, "previous" excludes the current in-progress
    /// period, "next" starts the day after the current period ends), anchored to
    /// DateTime.UtcNow.Date like every other date resolution in THIS file (see
    /// ResolveConditionValue's 'today') — see ConditionsMet's call site for why this stays UTC
    /// rather than matching the frontend's local-date version.</summary>
    private static (string Start, string End) ComputeDuringRange(string direction, int count, string unit, TimeZoneInfo zone)
    {
        var today = PowerBase.Domain.ValueObjects.AppTimeZone.LocalToday(zone);   // the app's today
        string Fmt(DateTime d) => d.ToString("yyyy-MM-dd");

        DateTime StartOfPeriod(DateTime d) => unit switch
        {
            "day" => d.Date,
            "month" => new DateTime(d.Year, d.Month, 1),
            "quarter" => new DateTime(d.Year, ((d.Month - 1) / 3) * 3 + 1, 1),
            "year" => new DateTime(d.Year, 1, 1),
            _ => d.Date.AddDays(d.DayOfWeek == DayOfWeek.Sunday ? -6 : 1 - (int)d.DayOfWeek), // week, Monday-aligned
        };

        DateTime AddUnits(DateTime d, int amount) => unit switch
        {
            "day" => d.AddDays(amount),
            "month" => d.AddMonths(amount),
            "quarter" => d.AddMonths(amount * 3),
            "year" => d.AddYears(amount),
            _ => d.AddDays(amount * 7), // week
        };

        DateTime EndOfPeriod(DateTime periodStart) => AddUnits(periodStart, 1).AddDays(-1);

        var curStart = StartOfPeriod(today);
        var curEnd = EndOfPeriod(curStart);

        if (direction == "duringPrevious")
            return (Fmt(AddUnits(curStart, -count)), Fmt(curStart.AddDays(-1)));

        if (direction == "duringNext")
            return (Fmt(curEnd.AddDays(1)), Fmt(EndOfPeriod(AddUnits(curStart, count))));

        // duringCurrent (and any unrecognized ValueType — same fail-open default the frontend and
        // report engine both use)
        return (Fmt(curStart), Fmt(curEnd));
    }

    /// <summary>Role-condition comparison against the user's WHOLE role set (a user can hold several
    /// roles). "selected" is the condition's comma-joined role names. includes = has any of them,
    /// notIncludes = has none of them, eq = the user's roles are EXACTLY that set (nothing more,
    /// nothing less), ne = anything else. Mirrors the frontend's evalRoleOp (form-renderer).</summary>
    private static bool EvalRoleOp(string op, IReadOnlyList<string> userRoles, string? selected)
    {
        var user = new HashSet<string>(userRoles, StringComparer.OrdinalIgnoreCase);
        var sel = new HashSet<string>(
            (selected ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        return op switch
        {
            "includes" => sel.Any(user.Contains),
            "notIncludes" => !sel.Any(user.Contains),
            "eq" => user.SetEquals(sel),
            "ne" => !user.SetEquals(sel),
            _ => false,
        };
    }

    private static bool EvalOp(string op, object? formVal, string? ruleVal)
    {
        var r = ruleVal ?? "";
        var rawV = formVal switch
        {
            null => "",
            DateTime dt => dt.ToString("yyyy-MM-dd"),
            DateOnly d => d.ToString("yyyy-MM-dd"),
            _ => Convert.ToString(formVal, System.Globalization.CultureInfo.InvariantCulture) ?? "",
        };
        // For date comparisons: strip time component so "2026-06-01T10:30:00" == "2026-06-01".
        var isDateRule = System.Text.RegularExpressions.Regex.IsMatch(r, @"^\d{4}-\d{2}-\d{2}$");
        var v = (isDateRule && rawV.Contains('T')) ? rawV.Split('T')[0] : rawV;

        switch (op)
        {
            case "eq": return v == r;
            case "ne": return v != r;
            case "contains": return v.Contains(r, StringComparison.OrdinalIgnoreCase);
            case "notContains": return !v.Contains(r, StringComparison.OrdinalIgnoreCase);
            case "startsWith": return v.StartsWith(r, StringComparison.OrdinalIgnoreCase);
            case "notStartsWith": return !v.StartsWith(r, StringComparison.OrdinalIgnoreCase);
            case "isEmpty": return v == "";
            case "isNotEmpty": return v != "";
            case "includes":
                return r.Split(',').Select(s => s.Trim())
                    .Any(id => v.Split(',').Select(s => s.Trim()).Contains(id));
            case "notIncludes":
                return !r.Split(',').Select(s => s.Trim())
                    .Any(id => v.Split(',').Select(s => s.Trim()).Contains(id));
            // Falls through Date -> Number -> ordinal string comparison — the last tier is what
            // makes gt/lt/gte/lte meaningful for a genuine text field (alphabetical "is after"/
            // "is before"), now that the client's text group offers these operators too;
            // previously anything that was neither a parseable date nor number returned false
            // unconditionally, silently disagreeing with the client-side mirror in evalOp
            // (form-renderer.component.ts) once that grew the same string fallback.
            case "gt": case "lt": case "gte": case "lte":
            {
                // Number first, date second — mirrors the client's compareOrdered. Date-first meant a
                // numeric-looking value could be misread as a date (and both sides must be the SAME
                // kind, else Ticks vs a plain number compared nonsensically).
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                double? vd, rd;
                if (double.TryParse(v, System.Globalization.NumberStyles.Float, inv, out var vn) && double.TryParse(r, System.Globalization.NumberStyles.Float, inv, out var rn))
                {
                    vd = vn; rd = rn;
                }
                else
                {
                    vd = DateTime.TryParse(v, inv, System.Globalization.DateTimeStyles.None, out var vdt) ? vdt.Ticks : null;
                    rd = DateTime.TryParse(r, inv, System.Globalization.DateTimeStyles.None, out var rdt) ? rdt.Ticks : null;
                }
                if (vd is not null && rd is not null)
                {
                    return op switch
                    {
                        "gt" => vd > rd,
                        "lt" => vd < rd,
                        "gte" => vd >= rd,
                        _ => vd <= rd,
                    };
                }
                var cmp = string.CompareOrdinal(v, r);
                return op switch
                {
                    "gt" => cmp > 0,
                    "lt" => cmp < 0,
                    "gte" => cmp >= 0,
                    _ => cmp <= 0,
                };
            }
            default: return false;
        }
    }

    /// <summary>Expression Mode rules use their ExpressionText as the condition itself (must
    /// compile to Bool), evaluated the same way CustomDataRuleValidator evaluates a table's
    /// Custom Data Rule — in-process via FormulaEngine, no HTTP round trip. Fail-open: a stale or
    /// erroring formula is treated as "condition not met" (this one rule contributes no
    /// violations) rather than as a match or a thrown error.</summary>
    private static async Task<bool> EvaluateExpressionConditionAsync(
        FormRule rule,
        AppTable table,
        IReadOnlyList<AppField> fields,
        IReadOnlyDictionary<long, object?> effectiveValues,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        FormulaEngine engine,
        IReadOnlyList<string> userRoles,
        TimeZoneInfo? timeZone,
        CancellationToken ct,
        string? dateFormat)
    {
        if (string.IsNullOrWhiteSpace(rule.ExpressionText)) return false;

        var schema = new AppFieldSchema(fields);
        var aliasSchema = await AppTableAliasSchema.BuildAsync(tableRepo, table.AppId, ct);
        var compiled = engine.Compile(rule.ExpressionText, schema, FormulaType.Bool, aliasSchema);
        if (compiled.HasErrors) return false;

        var crossTable = new CrossTableQueryContext(tableRepo, fieldRepo, recordRepo, table);
        var context = new CrossTableRecordContext(new StructuredValueContext(new ValuesRecordContext(effectiveValues), fields), crossTable);
        // UserRoles() in a rule formula (an imported role condition) reads the current user's app roles.
        var options = new EvaluationOptions
        {
            TableId = table.PublicId.ToString(),
            TimeZone = timeZone ?? TimeZoneInfo.Utc,
            CurrentUserRoles = () => userRoles.Select(name => new RoleRef(name, name)).ToList(),
            DateFormat = dateFormat,
        };

        try { return engine.Evaluate(compiled, context, options).AsBool(); }
        catch (FormulaEvaluationException) { return false; }
    }

    /// <summary>Server-side mirror of resolving a formula-mode PreventSave message (ActionValue
    /// is a formula expression when FormRuleAction.IsExpressionValue is true — see migration
    /// 060_formruleaction_add_is_expression_value.sql). Only PreventSave needs this here: Require/
    /// PreventSave are the only two actions this validator enforces at all (see the class doc
    /// comment) — ChangeLabel/ChangeValue/DisplayMessage's own formula-mode values are resolved
    /// entirely client-side (FormRendererComponent.evaluateRules), same as every other UI-only
    /// action. No expectedType constraint (null) — a PreventSave message could reasonably be built
    /// from Text, Number, Date, etc. concatenation. Fail-open like EvaluateExpressionConditionAsync
    /// above: a compile/evaluate failure returns null, and the caller falls back to the rule's
    /// generic default message rather than surfacing a broken one.</summary>
    private static async Task<string?> EvaluateExpressionActionValueAsync(
        string expressionText,
        AppTable table,
        IReadOnlyList<AppField> fields,
        IReadOnlyDictionary<long, object?> effectiveValues,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        FormulaEngine engine,
        TimeZoneInfo? timeZone,
        CancellationToken ct,
        string? dateFormat)
    {
        var schema = new AppFieldSchema(fields);
        var aliasSchema = await AppTableAliasSchema.BuildAsync(tableRepo, table.AppId, ct);
        var compiled = engine.Compile(expressionText, schema, null, aliasSchema);
        if (compiled.HasErrors) return null;

        var crossTable = new CrossTableQueryContext(tableRepo, fieldRepo, recordRepo, table);
        var context = new CrossTableRecordContext(new StructuredValueContext(new ValuesRecordContext(effectiveValues), fields), crossTable);
        var options = new EvaluationOptions { TableId = table.PublicId.ToString(), TimeZone = timeZone ?? TimeZoneInfo.Utc, DateFormat = dateFormat };

        try
        {
            var raw = FormulaRawValue.ToRaw(engine.Evaluate(compiled, context, options));
            return raw is null ? null : Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (FormulaEvaluationException) { return null; }
    }

    /// <summary>A form's layout, indexed so a rule action can be resolved to the fields it covers.</summary>
    private sealed class LayoutIndex
    {
        private readonly IReadOnlyList<FormSection> _sections;
        private readonly IReadOnlyList<FormPage> _pages;

        public LayoutIndex(IReadOnlyList<FormSection> sections, IReadOnlyList<FormPage> pages)
        {
            _sections = sections;
            _pages = pages;
        }

        /// <summary>The AppField Fids an action points at: one field for a Field target, or every field
        /// element inside the targeted column / section / page. The target's PublicId is authoritative; the
        /// numeric id is the fallback for actions saved before PublicId targets existed. A target that no
        /// longer exists yields nothing (fail-open, like a rule aimed at a deleted field).</summary>
        public IEnumerable<long> FieldIdsFor(FormRuleAction a)
        {
            IEnumerable<FormElement> elements = a.TargetType switch
            {
                "Section" => _sections
                    .Where(sec => a.TargetSectionPublicId is { } sg ? sec.PublicId == sg : sec.Id == a.TargetSectionId)
                    .SelectMany(sec => sec.Blocks).SelectMany(b => b.Elements),
                "Block" => _sections.SelectMany(sec => sec.Blocks)
                    .Where(b => a.TargetBlockPublicId is { } bg ? b.PublicId == bg : b.Id == a.TargetBlockId)
                    .SelectMany(b => b.Elements),
                "Page" => a.TargetPagePublicId is { } pg
                    ? _pages.Where(p => p.PublicId == pg)
                        .SelectMany(p => _sections.Where(sec => !sec.IsPinned && sec.FormPageId == p.Id))
                        .SelectMany(sec => sec.Blocks).SelectMany(b => b.Elements)
                    : Enumerable.Empty<FormElement>(),
                // A field target is the field itself (TargetFieldId): the rule follows it to whichever element shows it on this form,
                // so taking the field off the form and putting it back leaves the rule working.
                _ => _sections.SelectMany(sec => sec.Blocks).SelectMany(b => b.Elements)
                    .Where(e => a.TargetFieldId is { } tf ? e.ElementType == "Field" && e.AppFieldId == tf
                        : a.TargetElementPublicId is { } eg ? e.PublicId == eg : e.Id == a.TargetElementId),
            };
            return elements
                .Where(e => e.AppFieldId.HasValue && e.ElementType == "Field")
                .Select(e => e.AppFieldId!.Value)
                .Distinct();
        }
    }
}
