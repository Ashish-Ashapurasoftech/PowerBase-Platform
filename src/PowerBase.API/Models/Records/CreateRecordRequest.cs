using System.Text.Json;

namespace PowerBase.API.Models.Records;

public class CreateRecordRequest
{
    public Dictionary<string, JsonElement> Fields { get; set; } = new();

    /// <summary>The record page's ?reportId=: when that report has its own form, that form's Form Rules are checked.</summary>
    public Guid? ReportId { get; set; }

    /// <summary>The record page's ?dfid=: when it is a form of this table, only its Form Rules are checked.</summary>
    public Guid? FormId { get; set; }
}
