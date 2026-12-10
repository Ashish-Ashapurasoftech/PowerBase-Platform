namespace PowerBase.Application.Records.Commands.UpdateRecord;

public record UpdateRecordCommand(
    Guid TablePublicId,
    Guid RecordPublicId,
    IReadOnlyDictionary<long, object?> FieldValues,
    /// <summary>The report this write came from, if any. On a Grid Edit save it narrows Form Rules to that
    /// report's configured Grid Edit rules; on any other save it is the record page's <c>?reportId=</c>, and
    /// the report's own form (when it has one) is the form whose rules are checked. See FormPicker and
    /// FormRuleServerValidator.CollectViolationsAsync.</summary>
    Guid? ReportId = null,
    /// <summary>True only for the report grid's own inline Grid Edit save — the ONLY caller
    /// allowed to narrow Form Rules to the report's Grid Edit rules (via ReportId) or fully skip them
    /// (no ReportId). See FormRuleServerValidator.CollectViolationsAsync.</summary>
    bool IsGridEditSave = false,
    /// <summary>The record page's explicit form (<c>?dfid=</c>). When it is a form of this table, only its
    /// Form Rules are checked. See FormPicker.</summary>
    Guid? FormId = null);
