namespace PowerBase.Application.Fields.Commands.UpdateField;

public record UpdateFieldCommand(
    Guid TablePublicId,
    Guid FieldPublicId,
    string Label,
    string? Description,
    bool IsRequired,
    string? DefaultValue,
    bool IsSearchable,
    bool IsSortable,
    bool IsFilterable,
    bool IsReportable,
    bool IsAuditable,
    bool IsUnique,
    bool IsEncrypted,
    bool IsAutoFill,
    string? Settings,
    string CommitMessage,
    int? SnapshotSourceFid = null,
    bool SnapshotEditable = false,
    /// <summary>Shared values; null leaves the stored flag unchanged (callers that predate the setting, e.g. imports).</summary>
    bool? IsSharedValues = null,
    bool InitializeSnapshotForExisting = false,
    /// <summary>Quickbase's "Check existing entries for duplicate values" (shown under "Must be unique"). True: values already saved
    /// that repeat refuse Unique. False: only new entries must be unique. Null: strict when Unique is being turned on, otherwise no check.</summary>
    bool? CheckExistingForDuplicates = null,
    /// <summary>Help text shown with the field; null leaves it unchanged, "" clears it.</summary>
    string? HelpText = null);
