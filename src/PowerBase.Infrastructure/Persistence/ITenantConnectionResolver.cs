namespace PowerBase.Infrastructure.Persistence;

public interface ITenantConnectionResolver
{
    Task<string> ResolveAsync(long tenantId, CancellationToken ct = default);

    /// <summary>
    /// The tenant's read-replica connection string, or null when reads must use the primary: the feature is off (globally or for the
    /// tenant), the tenant has no replica (ReadReplicaMode = 0), or the control migration that adds the columns has not run yet.
    /// </summary>
    Task<string?> ResolveReadOnlyAsync(long tenantId, CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>
    /// The tenant's primary connection string when it is already known in memory, else null (nothing is read). Lets synchronous callers
    /// (a cache-version bump on a metadata write) avoid waiting on <see cref="ResolveAsync"/>, which reads the control database on a miss.
    /// </summary>
    string? TryResolveCached(long tenantId) => null;

    void Invalidate(long tenantId);
}
