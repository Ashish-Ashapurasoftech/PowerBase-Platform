using FluentValidation;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using PowerBase.Application.Common.Models;

namespace PowerBase.Application.Pipelines.Commands.SavePipelineSteps;

public class SavePipelineStepsCommandValidator : AbstractValidator<SavePipelineStepsCommand>
{
    public SavePipelineStepsCommandValidator()
    {
        RuleFor(x => x.PipelinePublicId).NotEmpty();
        RuleFor(x => x.Steps).NotNull();
        RuleFor(x => x).Custom(ValidateSteps);
    }

    private void ValidateSteps(SavePipelineStepsCommand command, ValidationContext<SavePipelineStepsCommand> context)
    {
        var steps = command.Steps;
        if (steps == null || steps.Count == 0)
        {
            context.AddFailure("Steps", "PowerFlow must contain at least one step.");
            return;
        }

        // Rule 1: valid roots include trigger/query flows, Make Request, error handling, and bulk upsert flows.
        var firstStep = steps[0];
        bool isValidFirstStep = firstStep.Type == "trigger" ||
            (firstStep.Type == "query" && (firstStep.Subtype == "search-records" || firstStep.Subtype == "look-up-record" || firstStep.Subtype == "outlook-search-emails" || firstStep.Subtype == "outlook-lookup-email" || firstStep.Subtype == "outlook-search-attachments" || firstStep.Subtype == "outlook-search-calendar-events" || firstStep.Subtype == "outlook-lookup-calendar-event")) ||
            (firstStep.Type == "email" && (firstStep.Subtype == "outlook-send-email-attachments")) ||
            firstStep.Subtype == "handle-errors" ||
            (firstStep.Type == "action" && (firstStep.Subtype == "prepare-bulk-upsert" || firstStep.Subtype == "copy-records" || firstStep.Subtype == "make-request" || firstStep.Subtype == "pause" || firstStep.Subtype == "import-with-csv" || firstStep.Subtype == "csv-import")) ||
            (firstStep.Type == "email" && (firstStep.Subtype == "send-email" || firstStep.Subtype == "send-email-outlook")) ||
            // As in Quickbase: these actions can start a PowerFlow that is run by hand or on a schedule.
            (firstStep.Type == "action" && firstStep.Subtype is "create-record" or "update-record" or "delete-record" or "call-another-pipeline" or "outlook-create-calendar-event") ||
            (firstStep.Type == "file" && firstStep.Subtype == "upload-file");
        if (!isValidFirstStep)
        {
            context.AddFailure("Steps", "A PowerFlow must begin with a Trigger, Search/Query, Make Request, Copy Records, Import with CSV, Handle Errors, Prepare Bulk Record Upsert, Pause, Send Email, Create Record, Update Record, Delete Record, Upload a File or Call Another PowerFlow step.");
        }

        var stepById = new Dictionary<string, SavePipelineStepDto>();
        var triggerCount = 0;

        // Traverse steps hierarchically to build lists and check structure
        var allStepsFlat = new List<(SavePipelineStepDto Step, string? ParentRefId, string? BranchType)>();
        var parentMap = new Dictionary<string, string>(); // childRefId -> parentRefId
        var errorScope = new HashSet<string>();

        void Traverse(List<SavePipelineStepDto> list, string? parentRefId, string? branchType, bool errorInScope = false)
        {
            if (list == null) return;
            foreach (var step in list)
            {
                allStepsFlat.Add((step, parentRefId, branchType));
                if (!string.IsNullOrEmpty(step.RefId))
                {
                    if (errorInScope) errorScope.Add(step.RefId);
                    stepById[step.RefId] = step;
                    if (!string.IsNullOrEmpty(parentRefId))
                    {
                        parentMap[step.RefId] = parentRefId;
                    }
                }

                if (step.Type == "trigger")
                {
                    triggerCount++;
                }

                // Check nested collections
                if (step.Children != null) Traverse(step.Children, step.RefId, "children", errorInScope);
                if (step.ElseChildren != null) Traverse(step.ElseChildren, step.RefId, "elseChildren", errorInScope);
                if (step.SuccessChildren != null) Traverse(step.SuccessChildren, step.RefId, "successChildren", errorInScope);
                if (step.ErrorChildren != null) Traverse(step.ErrorChildren, step.RefId, "errorChildren", errorInScope || step.Subtype == "handle-errors");
            }
        }

        Traverse(steps, null, null);

        // Rule 2 & 3: Only one trigger is allowed in a pipeline, and no nested triggers
        if (triggerCount > 1)
        {
            context.AddFailure("Steps", "Multiple triggers are forbidden in a single PowerFlow.");
        }

        bool IsAncestor(string childRefId, string ancestorRefId)
        {
            var curr = childRefId;
            while (parentMap.TryGetValue(curr, out var parent))
            {
                if (parent == ancestorRefId) return true;
                curr = parent;
            }
            return false;
        }

        List<string> GetAncestorPath(string stepRefId)
        {
            var path = new List<string>();
            var curr = stepRefId;
            while (parentMap.TryGetValue(curr, out var parent))
            {
                path.Add(parent);
                curr = parent;
            }
            path.Reverse();
            return path;
        }

        bool IsPrefix(List<string> prefixList, List<string> fullList)
        {
            if (prefixList.Count > fullList.Count) return false;
            for (int i = 0; i < prefixList.Count; i++)
            {
                if (prefixList[i] != fullList[i]) return false;
            }
            return true;
        }

        bool IsValidFieldRef(string val)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(val, @"^fid_(?:\d+|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})$") || Guid.TryParse(val, out _)
                // One part of an Address field (fid_N.city); that fid_N is an Address is checked against the table on save.
                || PipelineAddressMappings.IsPartReference(val);
        }

        var traversedRefIds = new HashSet<string>();
        foreach (var (step, parentRefId, branchType) in allStepsFlat)
        {
            if (step.Subtype == "webhook" && step.IsValidated)
            {
                try { IncomingWebhookConfig.Read(step.ConfigJson).Validate(); }
                catch (Exception ex) { context.AddFailure("Steps", $"Incoming Request '{step.RefId}': {ex.Message}"); }
            }
            if (step.Subtype == "make-request" && step.IsValidated)
            {
                try
                {
                    var request = MakeRequestDefinition.Read(step.ConfigJson ?? "{}");
                    request.Validate();
                    if (!request.IsPowerBase && !request.HttpConnectionId.HasValue)
                        context.AddFailure("Steps", $"Make Request '{step.RefId}': Connect the HTTP account before saving a validated step.");
                }
                catch (Exception ex) { context.AddFailure("Steps", $"Make Request '{step.RefId}': {ex.Message}"); }
            }
            if (step.Subtype == "pause" && step.IsValidated)
            {
                if (step.Type != "action")
                    context.AddFailure("Steps", $"Pause step '{step.RefId}' must be an action.");
                try { PauseStepConfig.ParseDuration(step.ConfigJson); }
                catch (ArgumentException ex)
                {
                    context.AddFailure("Steps", $"Pause step '{step.RefId}': {ex.Message}");
                }
            }
            if ((step.Subtype == "pipeline-called" && (step.Type != "trigger" || step != firstStep)) ||
                (step.Subtype == "call-another-pipeline" && step.Type != "action"))
                context.AddFailure("Steps", "PowerFlow Called must be the first root trigger; Call Another PowerFlow must be an action.");
            // Rule 3 (Nested triggers check): If trigger, it must be at the root (parentRefId == null)
            if (step.Type == "trigger" && parentRefId != null)
            {
                context.AddFailure("Steps", $"Trigger step '{step.RefId}' cannot be nested inside container steps.");
            }

            // Rule 4 (Stop constraint): Stop step is only enabled/valid if nested inside a Condition or Loop or Error Handler
            if (step.Subtype == "stop" && parentRefId == null)
            {
                context.AddFailure("Steps", $"Stop step '{step.RefId}' must be nested inside a Condition or Loop branch.");
            }

            // Rule 5 (Loop target check): Loop must iterate over preceding steps that exist and return collections
            if (step.Type == "loop")
            {
                string? loopOverStepId = null;
                if (!string.IsNullOrEmpty(step.ConfigJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(step.ConfigJson);
                        if (doc.RootElement.TryGetProperty("loopOverStepId", out var prop))
                        {
                            loopOverStepId = prop.GetString();
                        }
                    }
                    catch { }
                }

                if (step.IsValidated && string.IsNullOrEmpty(loopOverStepId))
                {
                    context.AddFailure("Steps", $"Loop step '{step.RefId}' requires a valid target step selection (loopOverStepId).");
                }
                else if (!string.IsNullOrEmpty(loopOverStepId))
                {
                    if (!traversedRefIds.Contains(loopOverStepId))
                    {
                        context.AddFailure("Steps", $"Loop step '{step.RefId}' refers to a step '{loopOverStepId}' that is not preceding or does not exist.");
                    }
                    else if (stepById.TryGetValue(loopOverStepId, out var targetStep))
                    {
                        var isListProvider = targetStep.Type == "query" ||
                                             targetStep.Subtype == "bulk" ||
                                             targetStep.Subtype == "new-bulk-event" ||
                                             targetStep.Subtype == "search-records" ||
                                             targetStep.Subtype == "make-request" ||
                                             targetStep.Subtype == "export-records-csv";
                        if (!isListProvider)
                        {
                            context.AddFailure("Steps", $"Loop step '{step.RefId}' cannot iterate over step '{loopOverStepId}' because it does not return a collection of records.");
                        }
                    }
                }
            }

            if (step.Subtype == "update-record" || step.Subtype == "delete-record")
            {
                string? targetRecordId = null;
                var byRecordId = PipelineRecordSource.IsRecordId(step.ConfigJson);
                if (!string.IsNullOrEmpty(step.ConfigJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(step.ConfigJson);
                        if (doc.RootElement.TryGetProperty("targetRecordId", out var prop))
                        {
                            targetRecordId = prop.GetString();
                        }
                    }
                    catch { }
                }

                if (byRecordId)
                {
                    // "Record ID" mode (e.g. the first step): the record is named by its Record ID in a table chosen on the step,
                    // not taken from an earlier step, so there is no target step to check.
                    if (step.IsValidated && !PipelineRecordSource.HasTable(step.ConfigJson))
                        context.AddFailure("Steps", $"Step '{step.RefId}' requires a valid table selection.");
                    if (step.IsValidated && string.IsNullOrWhiteSpace(targetRecordId))
                        context.AddFailure("Steps", $"Step '{step.RefId}' requires a Record ID.");
                }
                else if (step.IsValidated && string.IsNullOrEmpty(targetRecordId))
                {
                    context.AddFailure("Steps", $"Step '{step.RefId}' requires a valid target record selection (targetRecordId).");
                }
                else if (!string.IsNullOrEmpty(targetRecordId) && !Guid.TryParse(targetRecordId, out _))
                {
                    var targetRef = targetRecordId;
                    if (targetRef.StartsWith("{{") && targetRef.EndsWith("}}"))
                    {
                        var match = System.Text.RegularExpressions.Regex.Match(targetRef, @"\{\{\s*(?:steps\.)?([a-zA-Z0-9_]+)");
                        if (match.Success)
                        {
                            targetRef = match.Groups[1].Value;
                        }
                    }

                    if (targetRef == "trigger")
                    {
                        var triggerStep = steps[0];
                        if (triggerStep.Subtype != "record-added" && triggerStep.Subtype != "record-updated" && triggerStep.Subtype != "new-event")
                        {
                            context.AddFailure("Steps", $"Step '{step.RefId}' cannot target trigger '{targetRef}' because the trigger event does not return a single record.");
                        }
                        else
                        {
                            AddUpdateFieldsNotOutput(context, step, triggerStep, triggerStep.RefId, stepById, steps[0]);
                        }
                    }
                    else if (!traversedRefIds.Contains(targetRef))
                    {
                        context.AddFailure("Steps", $"Step '{step.RefId}' refers to target record step '{targetRef}' that is not preceding or does not exist.");
                    }
                    else if (stepById.TryGetValue(targetRef, out var targetStep))
                    {
                        var isSingleRecordProvider = targetStep.Subtype == "create-record" ||
                                                     targetStep.Subtype == "update-record" ||
                                                     targetStep.Type == "loop" ||
                                                     targetStep.Subtype == "look-up-record" ||
                                                     targetStep.Subtype == "new-event";
                        if (!isSingleRecordProvider)
                        {
                            context.AddFailure("Steps", $"Step '{step.RefId}' cannot target step '{targetRef}' because it does not return a single record.");
                        }
                        else
                        {
                            AddUpdateFieldsNotOutput(context, step, targetStep, targetRef, stepById, steps[0].Type == "trigger" ? steps[0] : null);
                        }
                    }
                }
            }

            if (step.Subtype == "search-records")
            {
                string? tableId = null;
                if (!string.IsNullOrEmpty(step.ConfigJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(step.ConfigJson);
                        if (doc.RootElement.TryGetProperty("tableId", out var prop))
                        {
                            tableId = prop.GetString();
                        }
                    }
                    catch { }
                }

                if (step.IsValidated && (string.IsNullOrEmpty(tableId) || !Guid.TryParse(tableId, out _)))
                {
                    context.AddFailure("Steps", $"Search Records step '{step.RefId}' requires a valid table selection.");
                }
            }

            if (step.Subtype == "look-up-record")
            {
                string? tablePublicId = null;
                string? recordIdValue = null;
                if (!string.IsNullOrEmpty(step.ConfigJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(step.ConfigJson);
                        if (doc.RootElement.TryGetProperty("tablePublicId", out var prop))
                        {
                            tablePublicId = prop.GetString();
                        }
                        if (doc.RootElement.TryGetProperty("recordIdValue", out var propVal))
                        {
                            recordIdValue = propVal.GetString();
                        }
                    }
                    catch { }
                }

                if (step.IsValidated)
                {
                    if (string.IsNullOrEmpty(tablePublicId) || !Guid.TryParse(tablePublicId, out _))
                    {
                        context.AddFailure("Steps", $"Look Up a Record step '{step.RefId}' requires a valid table selection.");
                    }
                    // As in Quickbase, a blank Record ID / look up value saves; the step fails when it runs.
                }
            }

            // Variable Scope Validation
            if (!string.IsNullOrEmpty(step.ConfigJson))
            {
                var matches = System.Text.RegularExpressions.Regex.Matches(step.ConfigJson, @"\{\{\s*(?:steps\.)?([a-zA-Z0-9_]+)(?:\.[a-zA-Z0-9_\[\]\.#]+)?\s*\}\}");
                foreach (System.Text.RegularExpressions.Match match in matches)
                {
                    var refId = match.Groups[1].Value;
                    if (refId == "trigger" || refId.StartsWith("fid_")) continue;

                     if (string.Equals(refId, "ERROR", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!errorScope.Contains(step.RefId))
                        {
                            context.AddFailure("Steps", $"Step '{step.RefId}' cannot reference ERROR object outside of an On error branch.");
                        }
                        continue;
                    }

                    // Quickbase saves a reference to a later step of the PowerFlow (live, 2026-12-02) and prints nothing for it when
                    // the step runs. A reference to a step that does not exist still fails here (fail closed).
                    if (!traversedRefIds.Contains(refId))
                    {
                        if (!stepById.ContainsKey(refId))
                            context.AddFailure("Steps", $"Step '{step.RefId}' refers to a step '{refId}' in placeholder '{match.Value}' that does not exist or is not preceding.");
                        continue;
                    }
                    else if (stepById.TryGetValue(refId, out var refStep))
                    {
                        // Check container prefix scoping rule for step outputs
                        var ancestorsX = GetAncestorPath(refId);
                        var ancestorsY = GetAncestorPath(step.RefId);
                        if (!IsPrefix(ancestorsX, ancestorsY))
                        {
                            context.AddFailure("Steps", $"Step '{step.RefId}' cannot reference step '{refId}' because the target step is inside an inaccessible container.");
                        }

                        // Check loop variables specific ancestor rule
                        if (refStep.Type == "loop")
                        {
                            if (!IsAncestor(step.RefId, refId))
                            {
                                context.AddFailure("Steps", $"Step '{step.RefId}' cannot reference loop step '{refId}' outside of its loop container.");
                            }
                        }
                    }
                }

                // Stable FID Mapping Validation
                if (step.IsValidated)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(step.ConfigJson);
                        var root = doc.RootElement;

                        string[] arrayKeys = { "fields", "sourceFields", "destinationFields", "subsequentFields", "selectedFileFields", "monitoredFields", "triggerFields" };
                        foreach (var key in arrayKeys)
                        {
                            if (root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in prop.EnumerateArray())
                                {
                                    var val = item.GetString();
                                    if (val != null && !string.IsNullOrWhiteSpace(val) && !IsValidFieldRef(val))
                                    {
                                        context.AddFailure("Steps", $"Step '{step.RefId}' configuration field '{key}' contains invalid visual label reference: '{val}'. It must use stable FID.");
                                    }
                                }
                            }
                        }

                        if (root.TryGetProperty("fieldMappings", out var mappingsProp) && mappingsProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in mappingsProp.EnumerateArray())
                            {
                                if (item.TryGetProperty("field", out var fProp))
                                {
                                    var val = fProp.GetString();
                                    if (val != null && !string.IsNullOrWhiteSpace(val) && !IsValidFieldRef(val))
                                    {
                                        context.AddFailure("Steps", $"Step '{step.RefId}' field mapping contains invalid visual label reference: '{val}'. It must use stable FID.");
                                    }
                                }
                            }
                        }

                        string[] dictKeys = { "fieldValues", "rowValues", "columnMappings" };
                        foreach (var key in dictKeys)
                        {
                            if (root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Object)
                            {
                                foreach (var objProp in prop.EnumerateObject())
                                {
                                    if (key == "columnMappings")
                                    {
                                        var val = objProp.Value.GetString();
                                        if (val != null && !string.IsNullOrWhiteSpace(val) && !IsValidFieldRef(val))
                                        {
                                            context.AddFailure("Steps", $"Step '{step.RefId}' configuration dictionary '{key}' contains invalid visual label value reference: '{val}'. It must use stable FID.");
                                        }
                                    }
                                    else
                                    {
                                        var val = objProp.Name;
                                        if (!string.IsNullOrWhiteSpace(val) && !IsValidFieldRef(val))
                                        {
                                            context.AddFailure("Steps", $"Step '{step.RefId}' configuration dictionary '{key}' contains invalid visual label key reference: '{val}'. It must use stable FID.");
                                        }
                                    }
                                }
                            }
                        }

                        if (root.TryGetProperty("mergeField", out var mergeProp))
                        {
                            var val = mergeProp.GetString();
                            if (val != null && !string.IsNullOrWhiteSpace(val) && !IsValidFieldRef(val))
                            {
                                context.AddFailure("Steps", $"Step '{step.RefId}' merge field contains invalid visual label reference: '{val}'. It must use stable FID.");
                            }
                        }
                    }
                    catch { }
                }
            }

            if (string.Equals(step.Type, "condition", StringComparison.OrdinalIgnoreCase) || string.Equals(step.Subtype, "condition", StringComparison.OrdinalIgnoreCase))
            {
                if (step.IsValidated && !string.IsNullOrEmpty(step.ConfigJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(step.ConfigJson);
                        var root = doc.RootElement;

                        bool hasRuleGroups = root.TryGetProperty("ruleGroups", out var rgProp) || root.TryGetProperty("RuleGroups", out rgProp);
                        if (!hasRuleGroups || rgProp.ValueKind != JsonValueKind.Array || rgProp.GetArrayLength() == 0)
                        {
                            bool hasLegacyLeft = root.TryGetProperty("leftOperand", out var lProp) || root.TryGetProperty("LeftOperand", out lProp);
                            if (!hasLegacyLeft || string.IsNullOrWhiteSpace(GetStringOrPrimitive(lProp)))
                            {
                                context.AddFailure("Steps", $"Condition step '{step.RefId}' must contain at least one valid rule group.");
                            }
                        }
                        else
                        {
                            void ValidateGroupJson(JsonElement grp, string path)
                            {
                                if (grp.ValueKind != JsonValueKind.Object) return;

                                if (grp.TryGetProperty("logicalOp", out var opProp) || grp.TryGetProperty("LogicalOp", out opProp))
                                {
                                    if (opProp.ValueKind == JsonValueKind.Null)
                                    {
                                        context.AddFailure("Steps", $"Condition step '{step.RefId}' contains invalid LogicalOp null. Allowed values are AND or OR.");
                                    }
                                    else
                                    {
                                        var opStr = opProp.GetString()?.Trim();
                                        if (string.IsNullOrWhiteSpace(opStr) ||
                                            (!opStr.Equals("AND", StringComparison.OrdinalIgnoreCase) &&
                                             !opStr.Equals("OR", StringComparison.OrdinalIgnoreCase)))
                                        {
                                            context.AddFailure("Steps", $"Condition step '{step.RefId}' contains invalid LogicalOp '{opStr}'. Allowed values are AND or OR.");
                                        }
                                    }
                                }

                                if (grp.TryGetProperty("rules", out var rulesProp) && rulesProp.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var rule in rulesProp.EnumerateArray())
                                    {
                                        if (rule.ValueKind != JsonValueKind.Object) continue;
                                        var rType = rule.TryGetProperty("type", out var tProp) ? tProp.GetString() : "rule";
                                        if (rType == "nested")
                                        {
                                            if (rule.TryGetProperty("groups", out var subGrps) && subGrps.ValueKind == JsonValueKind.Array)
                                            {
                                                foreach (var subGrp in subGrps.EnumerateArray())
                                                {
                                                    ValidateGroupJson(subGrp, path + ".subGroup");
                                                }
                                            }
                                        }
                                        else
                                        {
                                            bool hasLeftProp = rule.TryGetProperty("left", out var leftProp);
                                            bool hasRightProp = rule.TryGetProperty("right", out var rightProp);

                                            if (hasLeftProp && (leftProp.ValueKind == JsonValueKind.Object || leftProp.ValueKind == JsonValueKind.Array))
                                            {
                                                context.AddFailure("Steps", $"Condition step '{step.RefId}' left operand contains invalid complex JSON structure.");
                                            }
                                            if (hasRightProp && (rightProp.ValueKind == JsonValueKind.Object || rightProp.ValueKind == JsonValueKind.Array))
                                            {
                                                context.AddFailure("Steps", $"Condition step '{step.RefId}' right operand contains invalid complex JSON structure.");
                                            }

                                            string? left = hasLeftProp ? GetStringOrPrimitive(leftProp) : null;
                                            string? op = rule.TryGetProperty("op", out var oProp) ? oProp.GetString() : null;
                                            string? right = hasRightProp ? GetStringOrPrimitive(rightProp) : null;

                                            if (string.IsNullOrWhiteSpace(left))
                                            {
                                                context.AddFailure("Steps", $"Condition step '{step.RefId}' rule is missing left operand.");
                                            }
                                            if (string.IsNullOrWhiteSpace(op))
                                            {
                                                context.AddFailure("Steps", $"Condition step '{step.RefId}' rule is missing operator.");
                                            }

                                            // Validate token references in left/right
                                            void ValidateTokenRef(string token, string operandName)
                                            {
                                                var match = System.Text.RegularExpressions.Regex.Match(token, @"\{\{\s*(?:steps\.)?([a-zA-Z0-9_]+)");
                                                if (match.Success)
                                                {
                                                    var refId = match.Groups[1].Value;
                                                    if (refId != "trigger" && !traversedRefIds.Contains(refId))
                                                    {
                                                        context.AddFailure("Steps", $"Condition step '{step.RefId}' {operandName} refers to step '{refId}' that is not preceding or does not exist.");
                                                    }
                                                }
                                            }

                                            if (!string.IsNullOrWhiteSpace(left)) ValidateTokenRef(left, "left operand");
                                            if (!string.IsNullOrWhiteSpace(right)) ValidateTokenRef(right, "right operand");
                                        }
                                    }
                                }
                            }

                            foreach (var grp in rgProp.EnumerateArray())
                            {
                                ValidateGroupJson(grp, "ruleGroups");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        context.AddFailure("Steps", $"Condition step '{step.RefId}' has invalid JSON configuration: {ex.Message}");
                    }
                }
            }

            if (!string.IsNullOrEmpty(step.RefId))
            {
                traversedRefIds.Add(step.RefId);
            }
        }
    }

    private static string? GetStringOrPrimitive(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => null,
            JsonValueKind.Undefined => null,
            _ => null
        };
    }

    /// <summary>As in Quickbase, an Update Record step may only set the fields the step it acts on outputs.</summary>
    private static void AddUpdateFieldsNotOutput(ValidationContext<SavePipelineStepsCommand> context, SavePipelineStepDto step,
        SavePipelineStepDto target, string targetRef, IReadOnlyDictionary<string, SavePipelineStepDto> stepById, SavePipelineStepDto? trigger)
    {
        if (step.Subtype != "update-record" || !step.IsValidated) return;
        var allowed = UpdateRecordTargetFields.Allowed(target, stepById, trigger);
        if (allowed is null) return;
        var notOutput = UpdateRecordTargetFields.NotOutput(step.ConfigJson, allowed);
        if (notOutput.Count > 0)
            context.AddFailure("Steps", UpdateRecordTargetFields.Message(step.RefId, targetRef, notOutput));
    }
}
