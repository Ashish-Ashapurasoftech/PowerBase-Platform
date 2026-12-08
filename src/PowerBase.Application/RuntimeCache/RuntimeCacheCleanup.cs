using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.Application.RuntimeCache;

/// <summary>
/// Phase P8 of PLAN_Runtime_Field_Cache.md: a user's own cached values (kind UserPerRecord) are removed when the user logs out — but only
/// when no other session of theirs is still live in the tenant (logged in on a second device). The same check, run every few minutes over
/// every user with a cache, removes the values of users whose sessions simply expired (browser closed without logging out). The shared
/// cache (CacheKey 0) is never removed here.
/// </summary>
public static class RuntimeCacheCleanup
{
    /// <summary>Removes the cache of each candidate that holds no live session. Returns how many users' caches were removed.</summary>
    public static async Task<int> RemoveUsersWithoutSessionsAsync(long tenantId, IReadOnlyCollection<long> candidates, IAuditRepository audit,
        IRuntimeFieldCacheStore store, CancellationToken ct = default)
    {
        var users = candidates.Where(u => u > 0).Distinct().ToList();
        if (users.Count == 0) return 0;
        var live = await audit.UsersWithLiveSessionsAsync(tenantId, users, ct);
        var removed = 0;
        foreach (var user in users.Where(u => !live.Contains(u)))
        {
            await store.DeleteUserAsync(user, ct);
            removed++;
        }
        return removed;
    }
}
