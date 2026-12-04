using System.Data;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Common.Interfaces;

public record AppRoleDetail(
    long Id, Guid PublicId, long AppId, string Name, bool IsDefault, bool IsSystem,
    IReadOnlyList<string> Permissions, string ManageableRolesType, int? Rank,
    IReadOnlyList<Guid> ManageableRolePublicIds, Guid? HomePagePublicId = null, bool IsDisabled = false);

public interface IAppRoleRepository
{
    Task<IReadOnlyList<AppRoleDetail>> ListDetailsByAppIdAsync(long appId, CancellationToken ct = default);
    /// <summary>Every role the app ever had, deleted ones too (Id, PublicId, IsSystem), oldest first. Quickbase-compatible role numbers are derived from it.</summary>
    Task<IReadOnlyList<(long Id, Guid PublicId, bool IsSystem)>> ListIdsIncludingDeletedAsync(long appId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<(long Id, Guid PublicId, bool IsSystem)>>(Array.Empty<(long, Guid, bool)>());
    Task<AppRole?> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<(long Id, Guid PublicId)> CreateAsync(AppRole role, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task<bool> NameExistsInAppAsync(long appId, string name, long? excludeRoleId = null, CancellationToken ct = default);
    Task SetPermissionsAsync(long appRoleId, IReadOnlyList<string> permissionCodes, IDbTransaction? transaction = null, CancellationToken ct = default);
    Task DeleteAsync(Guid publicId, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> GetManageableRolePublicIdsAsync(long roleId, CancellationToken ct = default);
    Task UpdateRoleHierarchyAsync(Guid publicId, string manageableRolesType, int? rank, IReadOnlyList<Guid> manageableRolePublicIds, CancellationToken ct = default);
    /// <summary>Renames an existing (non-system) role.</summary>
    Task UpdateNameAsync(long roleId, string name, CancellationToken ct = default);
    /// <summary>Enables or disables app access for users assigned to this role without clearing its permissions.</summary>
    Task SetDisabledAsync(long roleId, bool isDisabled, CancellationToken ct = default);
    /// <summary>Marks the given role as the sole default (IsDefault) role within its app; unsets any other default.</summary>
    Task SetDefaultAsync(long appId, long roleId, CancellationToken ct = default);
    /// <summary>Sets (or clears, with null) the Dashboard page a role lands on as its app home.</summary>
    Task SetHomePageAsync(long roleId, long? pageId, CancellationToken ct = default);
    /// <summary>The role's "User interface" settings JSON (meta.AppRole.UiSettingsJson); null = nothing hidden.</summary>
    Task<string?> GetUiSettingsJsonAsync(long roleId, CancellationToken ct = default);
    Task SetUiSettingsJsonAsync(long roleId, string? json, CancellationToken ct = default);
    /// <summary>UiSettingsJson of several roles (roles without settings are left out).</summary>
    Task<IReadOnlyDictionary<long, string>> GetUiSettingsJsonsAsync(IReadOnlyCollection<long> roleIds, CancellationToken ct = default);
}
