using PowerBase.Application.Common.Interfaces;

namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// Quickbase role ids are small per-app numbers that never change: the three roles every app starts with are Viewer 10,
/// Participant 11, Administrator 12, and each role added later takes the next number (13, 14, ...), never reused after a delete.
/// Ours are derived from facts that never change either — not from names: every app is created with its three system roles
/// first, in the order Administrator, Participant, Viewer (CreateAppCommandHandler), so the system roles by creation (Id) get
/// 12, 11, 10; every other role, deleted ones included, gets 13, 14, ... by creation. Renaming, deleting or re-ordering roles
/// never moves a number. Every role id input takes these numbers too.
/// </summary>
public static class QbRoleNumbers
{
    private static readonly long[] SYSTEM = { 12, 11, 10 };

    public static Dictionary<Guid, long> Of(IEnumerable<(long Id, Guid PublicId, bool IsSystem)> allRolesIncludingDeleted)
    {
        var result = new Dictionary<Guid, long>();
        int system = 0;
        long next = 13;
        foreach (var r in allRolesIncludingDeleted.OrderBy(r => r.Id))
            result[r.PublicId] = r.IsSystem && system < SYSTEM.Length ? SYSTEM[system++] : next++;
        return result;
    }

    public static async Task<Dictionary<Guid, long>> ForAppAsync(IAppRoleRepository roles, long appId, CancellationToken ct) =>
        Of(await roles.ListIdsIncludingDeletedAsync(appId, ct));
}
