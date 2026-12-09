namespace PowerBase.API.Models.FieldTypeConversion;

public sealed class PreviewFieldTypeChangeRequest
{
    /// <summary>The field type code to change to, e.g. "Number".</summary>
    public string TargetTypeCode { get; set; } = string.Empty;

    /// <summary>Only when the new type is "Lookup": the relationship and parent field it shows (both pickers chosen).</summary>
    public PowerBase.Application.Fields.TypeConversion.LookupTargetDto? LookupTarget { get; set; }
}

public sealed class ChangeFieldTypeRequest
{
    /// <summary>The field type code to change to, e.g. "Number".</summary>
    public string TargetTypeCode { get; set; } = string.Empty;

    /// <summary>Required reason for the change (recorded in the activity log).</summary>
    public string? CommitMessage { get; set; }

    /// <summary>Required only when the new type is "ReportLink": the table and field it matches.</summary>
    public PowerBase.Application.Fields.TypeConversion.ReportLinkTargetDto? ReportLinkTarget { get; set; }

    /// <summary>Required only when the new type is "Lookup": the relationship and the parent field the lookup shows.</summary>
    public PowerBase.Application.Fields.TypeConversion.LookupTargetDto? LookupTarget { get; set; }
}
