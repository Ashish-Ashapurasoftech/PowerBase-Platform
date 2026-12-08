namespace PowerBase.Application.Common.Interfaces;

/// <summary>
/// Loads, ahead of use, everything the current user's permission checks read inside one app, so that the pages they open next find it in
/// the cache (Redis) instead of reading it from SQL on first use.
/// </summary>
public interface IAppPermissionWarmer
{
    /// <summary>
    /// Starts the load for the current user and tenant in the background and returns at once; never throws and never delays the caller.
    /// Does nothing when the user has no tenant, for user tokens and PowerFlow runs, while nothing is stored (cache off) or when the same
    /// load started a moment ago.
    /// </summary>
    void QueueWarmUp(Guid appPublicId);
}
