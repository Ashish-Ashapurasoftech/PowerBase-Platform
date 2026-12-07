using System.Text.Json;
using System.Text.Json.Serialization;
using PowerBase.Application.Imports.Files;
using PowerBase.Application.Reports;

namespace PowerBase.Application.Imports;

public static class ImportTypes
{
    public const string Copy = "copy";
    public const string Merge = "merge";
}

public static class ImportRunStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Success = "success";
    public const string Partial = "partial";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

public static class ImportTrigger
{
    public const string Manual = "manual";
    public const string Schedule = "schedule";
    public const string Api = "api";
}

public static class ImportMappingSource
{
    public const string Dynamic = "dynamic";
    public const string Static = "static";
    public const string Formula = "formula";
}

/// <summary>What an import does with rows of the source that repeat a value a unique field (or the field records are matched on) can hold only once.
/// It is decided apart from the other problems rows can have (<see cref="ImportErrorPolicy"/>), and a repeated value never stops an import, whatever the
/// error setting is: the setting here already says what happens to those rows.</summary>
public static class ImportDuplicatePolicy
{
    /// <summary>Of the rows that share a value, the first in the source is imported and the later ones are reported.</summary>
    public const string KeepFirst = "keepFirst";
    /// <summary>Every row of a group that shares a value is reported and none is imported, the first one too.</summary>
    public const string ExcludeAll = "excludeAll";

    public static bool IsValid(string? policy) => policy is KeepFirst or ExcludeAll;
}

/// <summary>What an import does with rows that have any other problem: a bad value, a missing required value, a value that already belongs to another
/// record, a rule of the table that refuses it. A value repeated inside the source is not one of these (see <see cref="ImportDuplicatePolicy"/>).</summary>
public static class ImportErrorPolicy
{
    /// <summary>Rows with a problem are reported and left out; every other row is imported.</summary>
    public const string ImportValid = "importValid";
    /// <summary>The table gets nothing if any of its rows has a problem; the rows with a problem are reported.</summary>
    public const string AllOrNothing = "allOrNothing";

    public static bool IsValid(string? policy) => policy is ImportValid or AllOrNothing;
}

/// <summary>The one combined choice imports had before the duplicate setting and the error setting were separated. Definitions saved with it still
/// load: <see cref="Split"/> turns it into the two settings.</summary>
public static class ImportConstraintPolicy
{
    public const string ImportValid = "importValid";
    public const string ExcludeDuplicateGroups = "excludeDuplicateGroups";
    public const string AbortIfAnyIssue = "abortIfAnyIssue";

    public static bool IsValid(string? policy) => policy is ImportValid or ExcludeDuplicateGroups or AbortIfAnyIssue;

    /// <summary>The two settings a saved combined choice stands for; an unknown or missing one is the default (keep the first, import valid rows).</summary>
    public static (string Duplicate, string Error) Split(string? policy) => policy switch
    {
        ExcludeDuplicateGroups => (ImportDuplicatePolicy.ExcludeAll, ImportErrorPolicy.ImportValid),
        AbortIfAnyIssue => (ImportDuplicatePolicy.KeepFirst, ImportErrorPolicy.AllOrNothing),
        _ => (ImportDuplicatePolicy.KeepFirst, ImportErrorPolicy.ImportValid)
    };
}

public static class ImportOutcome
{
    /// <summary>Left out on purpose by a column rule. Not a failure.</summary>
    public const string Skipped = "skipped";
    /// <summary>Could not be imported because of a problem with the data or a constraint.</summary>
    public const string Errored = "errored";
    // What happened to a row that was imported. Only the details file names these: nothing is recorded for them as an issue.
    public const string Inserted = "inserted";
    public const string Updated = "updated";
    /// <summary>A merge matched the record, but it already held every value.</summary>
    public const string Unchanged = "unchanged";
}

/// <summary>Stable reason codes written to run issues and the feedback file.</summary>
public static class ImportReason
{
    public const string RequiredMissing = "RequiredMissing";
    /// <summary>Skipped by a "Require field" rule: the mapped column is blank.</summary>
    public const string RequiredBlank = "RequiredBlank";
    public const string DuplicateInDestination = "DuplicateInDestination";
    public const string DuplicateInRun = "DuplicateInRun";
    public const string TypeMismatch = "TypeMismatch";
    /// <summary>The value breaks the field's own format rules (maximum length or pattern).</summary>
    public const string FormatViolation = "FormatViolation";
    /// <summary>A formula mapping could not be calculated for the row.</summary>
    public const string FormulaError = "FormulaError";
    public const string ConstraintViolation = "ConstraintViolation";
    public const string WriteFailed = "WriteFailed";
    public const string MergeKeyMissing = "MergeKeyMissing";
    /// <summary>A merge on the Record ID# found no record with it: the system assigns Record IDs, so a row is never inserted under one it does not have.</summary>
    public const string RecordIdNotFound = "RecordIdNotFound";
    /// <summary>A merge matched a record but every mapped value was a blank that "Ignore blanks" skips.</summary>
    public const string NoChanges = "NoChanges";
}

/// <summary>One destination field and where its value comes from. Fields are addressed by Fid so a rename
/// never breaks a saved import.</summary>
public sealed class ImportFieldMapping
{
    public int DestFid { get; set; }
    public string Source { get; set; } = ImportMappingSource.Dynamic;
    public int? SourceFid { get; set; }
    public string? StaticValue { get; set; }
    public string? Formula { get; set; }
    public bool DoNotImport { get; set; }
    /// <summary>For a column of text that goes to a Date or Date and Time field: how its dates are written (one of <see cref="ImportDateFormats.Date"/>), chosen by the person who set the import up.</summary>
    public string? DateFormat { get; set; }
    /// <summary>The same for a time (one of <see cref="ImportDateFormats.Time"/>), for a Time or Date and Time field.</summary>
    public string? TimeFormat { get; set; }
    /// <summary>For a Date and Time field: the time zone (an IANA id) the clock readings in the file are in, filled in from the browser of the person who set the import up. A Date and Time is stored in UTC and shown in the viewer's zone, so converting from this zone makes it show as written; none means it is stored as written, as UTC.</summary>
    public string? TimeZone { get; set; }
}

/// <summary>Data-quality rules for one mapped column, evaluated independently of every other column.</summary>
public sealed class ImportColumnRule
{
    public int DestFid { get; set; }
    /// <summary>Rows whose value repeats one already seen (in this run, and in the destination for a Copy) are left out.</summary>
    public bool RemoveDuplicates { get; set; }
    /// <summary>Rows with a blank value in this column are left out instead of being written with a blank.</summary>
    public bool RequireField { get; set; }
    /// <summary>A blank value is not written: an existing value is kept, and a new record gets the field's default.</summary>
    public bool IgnoreBlanks { get; set; }
}

/// <summary>One more table an import fills from the same source rows in the same run: its own import type, merge key, mappings and column
/// rules, and its duplicate and error settings. The source, its conditions, the people to tell and the schedule are the import's, shared by every table.</summary>
public sealed class ImportTargetConfig
{
    public Guid DestinationTableId { get; set; }
    public string ImportType { get; set; } = ImportTypes.Copy;
    public int? MergeKeyFid { get; set; }
    // A client may send null for a list; it means "none", never a crash further on.
    private List<ImportFieldMapping> _mappings = new();
    private List<ImportColumnRule> _columnRules = new();
    public List<ImportFieldMapping> Mappings { get => _mappings; set => _mappings = value ?? new(); }
    public List<ImportColumnRule> ColumnRules { get => _columnRules; set => _columnRules = value ?? new(); }
    /// <summary>Only the source rows that match go into this table. A row must first pass the import's own conditions (which decide what is read
    /// at all); these then decide whether this table gets it. None means every row that was read.</summary>
    public FilterGroup? Conditions { get; set; }
    /// <summary>What happens to this table's rows that repeat a unique value (<see cref="ImportDuplicatePolicy"/>). None, as saved before tables had settings
    /// of their own, means the import's own setting.</summary>
    public string? DuplicatePolicy { get; set; }
    /// <summary>What happens when this table's rows have any other problem (<see cref="ImportErrorPolicy"/>). None means the import's own setting.</summary>
    public string? ErrorPolicy { get; set; }
    /// <summary>A workbook read sheet by sheet: the sheets that fill this table, each with its own mapping. When there are any, they replace this
    /// table's own mappings and rules (see <see cref="ImportSheetMapping"/>).</summary>
    public List<ImportSheetMapping> SheetMappings { get => _sheetMappings; set => _sheetMappings = value ?? new(); }
    private List<ImportSheetMapping> _sheetMappings = new();
}

/// <summary>One sheet of a workbook, mapped into one table: that sheet's columns go to the table's fields. The sheets of a workbook have their own
/// columns, so each has its own mapping, column rules, virtual columns and filter. Fids are the sheet's own columns (1000 + place in the sheet's
/// <see cref="Files.ImportSheetSettings.Columns"/>), so they only have to be unique within this mapping.</summary>
public sealed class ImportSheetMapping
{
    public string Sheet { get; set; } = "";
    public List<ImportFieldMapping> Mappings { get => _mappings; set => _mappings = value ?? new(); }
    public List<ImportColumnRule> ColumnRules { get => _columnRules; set => _columnRules = value ?? new(); }
    public List<ImportVirtualColumn> VirtualColumns { get => _virtualColumns; set => _virtualColumns = value ?? new(); }
    /// <summary>Only the rows of this sheet that match go into the table. None means every row of the sheet.</summary>
    public FilterGroup? Conditions { get; set; }
    /// <summary>The destination field (which this sheet must map) whose value says which record a row belongs to: rows of the table's sheets that
    /// share it are combined into one record, e.g. a student's row in each sheet. A sheet without it is not combined: each of its rows is a record
    /// by itself. A table combines on one field, so every sheet that has this set has the same one.</summary>
    public int? JoinFieldFid { get; set; }
    /// <summary>The table's sheets are read together as records (see <see cref="JoinFieldFid"/>) even when no field combines them: a sheet then
    /// does not need every field of the table, such as the merge key, because the key is looked for in the record as a whole.</summary>
    public bool Combined { get; set; }
    private List<ImportFieldMapping> _mappings = new();
    private List<ImportColumnRule> _columnRules = new();
    private List<ImportVirtualColumn> _virtualColumns = new();
}

/// <summary>The saved configuration of an import (everything except identity/audit columns). Also the shape
/// of the create/update request body, so the API carries no extra wrapper types.</summary>
public sealed class ImportDefinitionConfig
{
    public string Name { get; set; } = "";
    /// <summary>"table" (copy from another table) or "file" (read a CSV / Excel file). A file import has no source table.</summary>
    public string SourceKind { get; set; } = ImportSourceKinds.Table;
    public Guid SourceTableId { get; set; }
    /// <summary>How the file is read; present exactly when <see cref="SourceKind"/> is "file".</summary>
    public ImportFileOptions? File { get; set; }
    public string ImportType { get; set; } = ImportTypes.Copy;
    public int? MergeKeyFid { get; set; }
    public FilterGroup? Conditions { get; set; }
    public List<ImportFieldMapping> Mappings { get; set; } = new();
    public List<ImportColumnRule> ColumnRules { get; set; } = new();
    /// <summary>What happens to source rows that repeat a unique value: one of <see cref="ImportDuplicatePolicy"/>. For the import's own table; each extra
    /// table has its own (see <see cref="ImportTargetConfig.DuplicatePolicy"/>).</summary>
    public string DuplicatePolicy { get; set; } = ImportDuplicatePolicy.KeepFirst;
    /// <summary>What happens when rows have any other problem: one of <see cref="ImportErrorPolicy"/>. For the import's own table; each extra table has its own.</summary>
    public string ErrorPolicy { get; set; } = ImportErrorPolicy.ImportValid;
    /// <summary>Only for reading what was saved or sent before the two settings above existed: the combined choice sets both. It is never written, and reads as none.</summary>
    public string? ConstraintPolicy
    {
        get => null;
        set { if (value is not null) (DuplicatePolicy, ErrorPolicy) = ImportConstraintPolicy.Split(value); }
    }
    /// <summary>People to email when a run finishes, besides whoever started it.</summary>
    public List<string> NotifyEmails { get; set; } = new();
    /// <summary>When the import runs by itself; none means it only runs when someone starts it. Saved with the definition, not part of a run.</summary>
    public ImportSchedule? Schedule { get; set; }
    /// <summary>Other tables filled from the same rows in the same run, besides the import's own table (whose settings are the fields
    /// above). Empty for an import into one table, which is how every import saved before this existed reads.</summary>
    public List<ImportTargetConfig> AdditionalTargets { get => _additionalTargets; set => _additionalTargets = value ?? new(); }
    private List<ImportTargetConfig> _additionalTargets = new();
    /// <summary>Columns that exist only inside this import (fixed text or formulas). Any mapping, of any table the import fills, may use one
    /// as its source, and other virtual columns' formulas may refer to one by name. None for an import saved before they existed.</summary>
    public List<ImportVirtualColumn> VirtualColumns { get => _virtualColumns; set => _virtualColumns = value ?? new(); }
    private List<ImportVirtualColumn> _virtualColumns = new();
    /// <summary>Named values usable anywhere in the import: <c>[var_name]</c> in a formula, <c>{{var_name}}</c> in a filter value or a fixed value,
    /// for every table the import fills (see <see cref="ImportVariable"/>). None for an import saved before they existed.</summary>
    public List<ImportVariable> Variables { get => _variables; set => _variables = value ?? new(); }
    private List<ImportVariable> _variables = new();
    /// <summary>The same as <see cref="ImportTargetConfig.Conditions"/>, for the import's own table (the one the fields above belong to).
    /// Only for an import that fills several tables: with one table, <see cref="Conditions"/> already says which rows go in.</summary>
    public FilterGroup? TableConditions { get; set; }
    /// <summary>A merge from a table that only reads the source records that were created or changed since the last run that finished, so a scheduled
    /// import does not read, compare and rewrite records nothing has touched. Saved with the definition.</summary>
    public bool OnlyChangedSinceLastRun { get; set; }
    /// <summary>For one run: the moment the records must have been created or changed after (set when the run is queued, from the last run that finished; null reads
    /// every record). Part of the run's own copy of the definition, never saved with the definition itself.</summary>
    public DateTime? ChangedSinceUtc { get; set; }
    /// <summary>For one run: the time zone of the person who started it (from their browser). Only recorded: a Date and Time column whose mapping names no zone of its own is read in the destination app's zone, which is also what every viewer sees. Part of the run's own copy of the definition, never saved with it.</summary>
    public string? RunTimeZone { get; set; }
    /// <summary>The same as <see cref="ImportTargetConfig.SheetMappings"/>, for the import's own table.</summary>
    public List<ImportSheetMapping> SheetMappings { get => _sheetMappings; set => _sheetMappings = value ?? new(); }
    private List<ImportSheetMapping> _sheetMappings = new();

    /// <summary>The import fills more than one table, or reads a workbook sheet by sheet: it runs through the runner that keeps counts and a
    /// details file for each table. An import into one table from one source (every import saved before this existed) does not.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesTargetRows => AdditionalTargets.Count > 0 || SheetMappings.Count > 0;
}

public static class ImportJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T? Deserialize<T>(string? json) => string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, Options);
}

// ---- Read models (only what the UI needs) ----

public sealed record ImportDefinitionListItem(
    Guid PublicId, string Name, string ImportType, Guid SourceTableId, string SourceTableName,
    int MappingCount, bool NeedsAttention, string? AttentionReason, string? LastRunStatus, DateTime? LastRunOn,
    IReadOnlyList<string> NotifyEmails, string? ScheduleSummary, DateTime? NextRunOn, string SourceKind = ImportSourceKinds.Table,
    int TableCount = 1, Guid DestinationTableId = default, string DestinationTableName = "", bool? ScheduleEnabled = null);

public sealed record ImportDefinitionDetail(
    Guid PublicId, string Name, Guid DestinationTableId, Guid SourceTableId, string ImportType, int? MergeKeyFid,
    FilterGroup? Conditions, IReadOnlyList<ImportFieldMapping> Mappings, IReadOnlyList<ImportColumnRule> ColumnRules,
    string DuplicatePolicy, string ErrorPolicy, IReadOnlyList<string> NotifyEmails, bool NeedsAttention, string? AttentionReason,
    ImportSchedule? Schedule, DateTime? NextRunOn, string SourceKind = ImportSourceKinds.Table, ImportFileOptions? File = null,
    IReadOnlyList<ImportTargetConfig>? AdditionalTargets = null, IReadOnlyList<ImportVirtualColumn>? VirtualColumns = null, FilterGroup? TableConditions = null,
    IReadOnlyList<ImportSheetMapping>? SheetMappings = null, bool OnlyChangedSinceLastRun = false, IReadOnlyList<ImportVariable>? Variables = null);

public sealed record ImportRunListItem(
    Guid PublicId, string TriggeredBy, string Status, byte Progress, long RowsRead, long Inserted, long Updated,
    long Skipped, long Errored, DateTime? StartedOn, DateTime? CompletedOn, long Unchanged = 0);

public sealed record ImportRunIssueItem(
    long? SourceRowRef, int? ColumnFid, string Outcome, string ReasonCode, string Message, long? ExistingRecordRef);

/// <summary>A run with its first issues. The feedback file's storage location is never sent to the client; it is
/// downloaded through an authorised endpoint, so only "there is one" is exposed.</summary>
/// <summary>A run as the "my imports" notice shows it: enough to tell the user it finished, and to link to it.</summary>
public sealed record ImportRunNotice(
    Guid RunId, string DefinitionName, Guid AppId, Guid TableId, string Status, byte Progress, long RowsRead, long Inserted,
    long Updated, long Skipped, long Errored, DateTime? CompletedOn);

/// <summary>The user's active runs, and those that finished since they last asked. <see cref="ServerTime"/> is the clock to
/// ask "since" with next time, so a skewed browser clock cannot miss or repeat a run.</summary>
public sealed record ImportRunNotices(DateTime ServerTime, IReadOnlyList<ImportRunNotice> Runs);

/// <summary>One table's share of a run that filled several.</summary>
public sealed record ImportRunTargetItem(Guid TableId, string TableName, long Inserted, long Updated, long Skipped, long Errored, long Unchanged = 0, bool HasDetails = false);

public sealed record ImportRunDetail(
    ImportRunListItem Run, string? ErrorDetail, bool HasFeedback, IReadOnlyList<ImportRunIssueItem> Issues, int IssueTotal,
    IReadOnlyList<ImportRunTargetItem>? Targets = null, string? SourceFileName = null, bool HasSourceFile = false, bool FilesExpired = false);
