using System.Data;
using PowerBase.Domain.Entities;
using PowerBase.Application.Common.Models;

namespace PowerBase.Application.Common.Interfaces;

public interface IAppRepository
{
    Task<App> GetByIdAsync(long id, CancellationToken ct = default);
    Task<App> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<long> GetIdByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<Guid> GetPublicIdByIdAsync(long appId, CancellationToken ct = default);
    /// <summary>The raw time zone setting of a (not deleted) app: what <c>meta.App.TimeZoneId</c> holds, null when the row has none.
    /// Turn it into a zone with <c>AppTimeZone.ResolveOrUtc</c>. Formula hosts read it to evaluate in the app's zone.</summary>
    Task<string?> GetTimeZoneIdByIdAsync(long appId, CancellationToken ct = default);
    /// <summary>PublicId of the (not deleted) app whose meta.App.QBAppID equals the given Quickbase app id; newest wins. Null when none.</summary>
    Task<Guid?> FindPublicIdByQbAppIdAsync(string qbAppId, CancellationToken ct = default);
    Task<IReadOnlyList<App>> ListAsync(int page, int pageSize, CancellationToken ct = default);
    Task<int> CountAsync(CancellationToken ct = default);
    /// <summary>Every non-deleted app of the tenant, unpaged. For internal lookups only (e.g. matching an import's source
    /// app by name) — never exposed through an API endpoint.</summary>
    Task<IReadOnlyList<App>> ListAllAsync(CancellationToken ct = default);
    Task<IReadOnlyList<AppListItemDto>> ListByUserAsync(long userId, int page, int pageSize, string? search = null, string? sortField = null, bool sortDescending = false, CancellationToken ct = default);
    Task<int> CountByUserAsync(long userId, string? search = null, CancellationToken ct = default);
    Task<IReadOnlyList<App>> ListAllByUserAsync(long userId, CancellationToken ct = default);
    Task<bool> NameExistsAsync(string name, CancellationToken ct = default);
    Task<(Guid PublicId, long Id)> CreateAsync(App app, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<int> UpdateAsync(Guid publicId, string name, string? description, string? icon, string? color, string? formatting, string? securityOptions, bool isEncrypted, CancellationToken ct = default);
    Task<int> UpdateBrandingAsync(Guid publicId, string? branding, string? layoutSettings, CancellationToken ct = default);
    /// <summary>Sets the app's time zone (an IANA id the caller has already validated) and updates the Date.TimeZone mirror inside the
    /// Formatting JSON, leaving every other formatting setting as it is. The only write path for the zone besides Create.</summary>
    Task<int> UpdateTimeZoneAsync(Guid publicId, string timeZoneId, CancellationToken ct = default);
    Task SetDefaultRoleAsync(long appId, long roleId, System.Data.IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<long?> GetDefaultRoleIdAsync(long appId, CancellationToken ct = default);
    Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default);
    Task<long> GetFileStorageSizeBytesAsync(CancellationToken ct = default);
    Task DeleteAsync(Guid publicId, CancellationToken ct = default);

    /// <summary>Stores the Quickbase source ids of an imported app and its tables (migration 098). With
    /// <paramref name="onlyWhereEmpty"/> a value already stored is kept (update import); otherwise non-null values overwrite.
    /// Tables are matched by their PowerBase id; a null value never clears a column.</summary>
    Task SetQuickbaseIdsAsync(long appId, string? qbAppId, string? qbAppLogicalId,
        IReadOnlyList<(long TableId, string? QbTableId, string? QbTableLogicalId)> tables, bool onlyWhereEmpty, CancellationToken ct = default);
}
