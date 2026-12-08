namespace PowerBase.Application.Common.Interfaces;

/// <summary>
/// The tables and apps a metadata write reaches, for the groups whose effect on a cached report answer is limited to them: a field,
/// table or relationship write reaches its tables, a variable or app-setting write its app. Passed to
/// <see cref="IMetadataCache.Invalidate(long, string, CacheScope, bool)"/>; a write that cannot say (or does not fit) is made without
/// one and keeps moving the tenant-wide stamp, so a missing scope only costs cache hits, never a stale answer.
/// </summary>
public readonly record struct CacheScope(IReadOnlyList<long>? TableIds, IReadOnlyList<long>? AppIds)
{
    /// <summary>The write reaches these tables (the answers that read any of them are left behind).</summary>
    public static CacheScope Tables(params long[] tableIds) => new(tableIds, null);

    /// <summary>The write reaches this app (the answers that read any of its tables are left behind).</summary>
    public static CacheScope App(long appId) => new(null, [appId]);

    public bool IsEmpty => (TableIds is null || TableIds.Count == 0) && (AppIds is null || AppIds.Count == 0);
}
