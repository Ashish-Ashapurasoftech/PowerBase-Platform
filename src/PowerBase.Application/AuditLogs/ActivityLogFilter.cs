namespace PowerBase.Application.AuditLogs;

public record ActivityLogFilter(
    DateTime? From,
    DateTime? To,
    long? AppId,
    string? Email,
    string? EntityType,
    string? EntityId,
    string? Action,
    int Page = 1,
    int PageSize = 50,
    long? TableId = null,
    Guid? TablePublicId = null,
    long? RecordNumber = null,
    /// <summary>Record entries of these tables are left out: the viewer may not see every record there (see AuditLogAccess).</summary>
    IReadOnlyList<long>? ExcludeRecordTableIds = null,
    /// <summary>Also leave out record entries that carry no table (written before migration 100): their table, so their visibility, is unknown.</summary>
    bool ExcludeUnattributedRecords = false);
