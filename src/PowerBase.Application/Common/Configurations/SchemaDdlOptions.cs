namespace PowerBase.Application.Common.Configurations;

/// <summary>
/// How a user-facing schema change ("SchemaEngine:Ddl" section) waits for its table. Every ALTER / CREATE TABLE of the schema engine
/// takes the table's DDL lock (the one the compute worker's stored-column changes already use), waits a short time for each lock,
/// and is tried again inside a total budget. A change that cannot get its table in time fails with "the table is busy" instead of
/// waiting behind a long query and freezing every later reader of the table (UAT Sessions table, 10 Dec 2026).
/// </summary>
public sealed class SchemaDdlOptions
{
    public const string SectionName = "SchemaEngine:Ddl";

    /// <summary>How long one attempt waits for any lock (SET LOCK_TIMEOUT and the table's DDL lock). Short, so a waiting ALTER gives
    /// up before the readers queued behind it notice.</summary>
    public int LockTimeoutMs { get; set; } = 5_000;

    /// <summary>All attempts of one change together, for a request from the UI.</summary>
    public int TotalBudgetSeconds { get; set; } = 90;

    /// <summary>All attempts of one change together while an import runs (an import makes hundreds of changes and has no user waiting).</summary>
    public int ImportTotalBudgetSeconds { get; set; } = 600;

    /// <summary>Command timeout of a metadata-only ALTER (ADD / DROP COLUMN). Index builds keep their own longer timeouts.</summary>
    public int MetadataCommandTimeoutSeconds { get; set; } = 60;

    /// <summary>Command timeout of a change that rewrites the table's data (unique index build, Convert/Restore to and from Reference,
    /// Percent scaling, encryption, INT widening, Change Type). A timeout here means the work is slow, not that the table is busy, so it
    /// is not tried again: the change is undone and the user is told it took too long.</summary>
    public int DataCommandTimeoutSeconds { get; set; } = 600;

    /// <summary>When a change has to wait, log which session holds the table (needs VIEW DATABASE STATE). Off until the queries have
    /// been reviewed for the tenant databases.</summary>
    public bool LogBlockers { get; set; }
}
