namespace PowerBase.Application.Records.Commands.CreateRecord;

/// <param name="ReportId">The record page's <c>?reportId=</c>: when that report has its own form, that form's
/// Form Rules are checked. See FormPicker.</param>
/// <param name="FormId">The record page's explicit form (<c>?dfid=</c>): when it is a form of this table, only its
/// Form Rules are checked. With neither, the user's role Add form (then the default form) is used.</param>
public record CreateRecordCommand(
    Guid TablePublicId,
    IReadOnlyDictionary<long, object?> FieldValues,
    Guid? ReportId = null,
    Guid? FormId = null);
