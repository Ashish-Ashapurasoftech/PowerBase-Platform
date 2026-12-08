namespace PowerBase.Application.Common.Interfaces;

/// <summary>
/// Process-local cache for rarely-changing tenant metadata (field lists, table/app/report definitions, role permissions).
/// Entries live until the data they mirror is written (the repository that owns the write calls <see cref="Invalidate"/>) or the
/// backstop TTL passes. Every entry belongs to a tenant and a group, e.g. "fields"; a group is invalidated as a whole.
/// </summary>
public interface IMetadataCache
{
    /// <summary>The cached value, or the result of <paramref name="factory"/> (which is then cached). Callers that mutate the value
    /// must copy it first — the same instance is handed to every request. Nothing is cached for a group that is being written.</summary>
    Task<T> GetOrAddAsync<T>(long tenantId, string group, string key, Func<Task<T>> factory) where T : class;

    /// <summary>Drops every entry of the group and keeps it out of the cache for a short while, so a read that overlaps the write
    /// (or a transaction that has not committed yet when <paramref name="inTransaction"/>) cannot store the old data again.
    /// Call it BEFORE the write.</summary>
    void Invalidate(long tenantId, string group, bool inTransaction = false);

    /// <summary>A write to a report's own row or visibility (create, edit, delete, default flag, form override, report roles). Drops every
    /// <see cref="MetadataCacheGroups.Access"/> entry exactly like <see cref="Invalidate"/> (the cached copies of the report, who may see it,
    /// the first visible report of a table), but does NOT move <see cref="VersionStampAsync"/>: a cached answer is keyed on its report's
    /// last-modified time, so only that report's answers are left behind and every other report keeps its cached pages. Only for writes whose
    /// SQL sets <c>meta.Report.ModifiedOn</c> (or that change no answer, like report roles); anything else that edits a report
    /// (field cleanup, import, ...) keeps calling <see cref="Invalidate"/> on <see cref="MetadataCacheGroups.Access"/>. Call it BEFORE the
    /// write. An implementation without a stamp falls back to dropping the whole Access group.</summary>
    void InvalidateReportDefinitions(long tenantId, bool inTransaction = false) => Invalidate(tenantId, MetadataCacheGroups.Access, inTransaction);

    /// <summary>
    /// A write to <paramref name="group"/> that reaches only the tables or apps in <paramref name="scope"/> (Fields, Tables, Relationships and
    /// Access by table; Apps and Variables by app). The cached entries of the group go exactly like for <see cref="Invalidate"/>, but the
    /// tenant-wide stamp that tenant-scope answers are keyed on stays where it is: the scoped version rows of those tables or apps move
    /// instead, and a table-scoped answer is keyed on the rows of the tables (and their apps) it read (see
    /// <see cref="TableScopedStampAsync(long, IReadOnlyCollection{string}?)"/>). Call it BEFORE the write, like <see cref="Invalidate"/>. An
    /// implementation without scoped versions, an empty scope or a group that cannot be scoped that way behaves as <see cref="Invalidate"/>.
    /// </summary>
    void Invalidate(long tenantId, string group, CacheScope scope, bool inTransaction = false) => Invalidate(tenantId, group, inTransaction);

    /// <summary>
    /// The stamp for an answer that is keyed, besides this stamp, on the scoped versions of the tables and apps it read (a Table report
    /// whose tables were learned): <see cref="VersionStampAsync(long)"/> with Fields, Tables, Relationships, Apps and Variables replaced by
    /// their tenant-wide parts, which move only with a write made without a scope. A write to one table's fields then leaves the stamp
    /// alone, and the answers that did not read that table keep their keys. Null as <see cref="VersionStampAsync(long)"/> is. An
    /// implementation that cannot say gives the full stamp.
    /// </summary>
    Task<string?> TableScopedStampAsync(long tenantId, IReadOnlyCollection<string>? alsoGroups = null) =>
        alsoGroups is null ? VersionStampAsync(tenantId) : VersionStampAsync(tenantId, alsoGroups);

    /// <summary>Drops everything cached for the tenant — for changes made outside the application's repositories.</summary>
    void FlushTenant(long tenantId);

    /// <summary>
    /// The shared versions of every group of the tenant and of the global groups (user permissions, sessions), as one string, read for
    /// this request. Any metadata or permission write moves it. Null when the versions cannot be read, or when a group moved less than
    /// the transaction quarantine ago (a write may still be open): a shared result must not be cached or read under it then.
    /// </summary>
    Task<string?> VersionStampAsync(long tenantId) => Task.FromResult<string?>(null);

    /// <summary>
    /// <see cref="VersionStampAsync(long)"/> plus the versions of <paramref name="alsoGroups"/>, which that stamp leaves out (Forms,
    /// Ids, ConnectedTables: no cached report answer reads them, so a write there must not drop every report's pages). For an answer that
    /// does read one of them, like the options of a form's record picker (Forms); a write to such a group then moves this stamp and,
    /// while it is younger than the quarantine, withholds it. Null by default: an implementation that cannot say caches nothing.
    /// </summary>
    Task<string?> VersionStampAsync(long tenantId, IReadOnlyCollection<string> alsoGroups) => Task.FromResult<string?>(null);

    /// <summary>
    /// False when nothing is stored anywhere (the cache is switched off, or neither the in-memory copy nor Redis is in use), so loading
    /// entries ahead of use would only add work.
    /// </summary>
    bool StoresEntries => true;

    /// <summary>
    /// Opens the Redis L2 connection ahead of the first request (TLS, managed-identity token), bounded by
    /// <c>MetadataCache:L2ConnectBudgetMs</c>. The Redis client does this inside its first command and does not honour that command's
    /// 100 ms read budget while it does, so without it the first requests of a new instance skip Redis for 30 s. Never throws: true when
    /// connected or when there is no Redis to connect to, false when it did not connect in time (the cache then behaves as before).
    /// </summary>
    Task<bool> ConnectL2Async(CancellationToken ct = default) => Task.FromResult(true);
}
