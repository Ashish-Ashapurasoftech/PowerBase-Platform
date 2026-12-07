namespace PowerBase.Application.Common.Models;

/// <summary>One table of an app as the "manage tables" listing needs it, without the two numbers that change on their own
/// (record count: every record write; field count: every field write). Held by the metadata cache and shared by every request:
/// read it, never change it.</summary>
public sealed class AppTableListRow
{
    /// <summary>Internal id: only used to join the field and record counts, never sent to the client.</summary>
    public long Id { get; set; }
    public Guid PublicId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? SingularLabel { get; set; }
    public string? Icon { get; set; }
    public bool IsShowInBar { get; set; }
    public DateTime CreatedOn { get; set; }
}
