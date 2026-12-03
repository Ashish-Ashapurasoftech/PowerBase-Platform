namespace PowerBase.Application.Common.Interfaces;

/// <summary>
/// Doc 23 §5 / doc 34: shared cache (Redis) of finished Summary / Chart report answers of unencrypted apps, and of every Table report
/// answer (the handler decides: <c>MayCacheResult</c>), TTL ≤ 60 s. The key holds
/// the tenant, the user, every metadata / permission version (<see cref="IMetadataCache.VersionStampAsync"/>), the tenant database's
/// rowversion counter (any data write in that database moves it) and a hash of the whole question. An answer is stored only when no
/// write was open as it was read. Off unless ResultCache:Enabled and Redis is configured, and always off with read replicas on.
/// <para>With <c>ResultCache:Scope = Table</c> the tenant-wide counter is replaced by the last-write stamps of the tables the question
/// reads (learned from the SQL of a run, see <see cref="PowerBase.Application.Common.Caching.ReportReadScope"/>), so a write to an unrelated
/// table of a busy tenant does not drop the answer.</para>
/// </summary>
public interface IReportResultCache
{
    /// <summary>Looks the question up. <see cref="ReportResultLookup.Key"/> is null when this answer may not be cached now (off, Redis
    /// down, versions unknown, a write open or just made, tables not learned yet, a report known not to be cacheable).
    /// <paramref name="shape"/> is the question with its page and "paging only" flags removed: the caller passes it so every page of one list
    /// shares one learned table list (null = no table scope for this question).</summary>
    Task<ReportResultLookup> LookupAsync(Guid reportPublicId, string question, string? shape = null, CancellationToken ct = default);

    /// <summary>Stores the finished response body under the lookup's key (not awaited by the request; failures only cost a later miss).
    /// Call it inside the <see cref="PowerBase.Application.Common.Caching.ReportReadScope"/> the run was made in: with table scope it checks
    /// the tables the run read against the lookup's, and learns them when the lookup had none.</summary>
    void Store(ReportResultLookup lookup, byte[] body);

    /// <summary>This report's answers are not cacheable (a Table report, an encrypted app): skip the lookups for a while.</summary>
    void MarkNotCacheable(Guid reportPublicId);

    /// <summary>Answers larger than this many bytes are not stored (see <see cref="Store"/>).</summary>
    int MaxBodyBytes { get; }
}

/// <summary>A lookup: the key to store under (null = do not store), and the cached body on a hit. With table scope also where the learned
/// table list lives and the list itself (null while it is not learned): <see cref="IReportResultCache.Store"/> uses them.</summary>
public sealed record ReportResultLookup(string? Key, byte[]? Body, string? DependencyKey = null, IReadOnlyList<string>? Tables = null)
{
    public static readonly ReportResultLookup None = new(null, null);
}
