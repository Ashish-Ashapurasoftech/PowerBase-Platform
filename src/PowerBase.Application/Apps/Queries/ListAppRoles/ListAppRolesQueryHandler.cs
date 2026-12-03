using PowerBase.Application.Common.Interfaces;

namespace PowerBase.Application.Apps.Queries.ListAppRoles;

public record AppRoleResult(
    Guid PublicId,
    string Name,
    bool IsDefault,
    bool IsSystem,
    IReadOnlyList<string> Permissions,
    string ManageableRolesType,
    int? Rank,
    IReadOnlyList<Guid> ManageableRolePublicIds,
    Guid? HomePagePublicId = null,
    bool IsDisabled = false);

public class ListAppRolesQueryHandler
{
    private readonly IAppRepository _appRepo;
    private readonly IAppRoleRepository _appRoleRepo;

    public ListAppRolesQueryHandler(IAppRepository appRepo, IAppRoleRepository appRoleRepo)
    {
        _appRepo = appRepo;
        _appRoleRepo = appRoleRepo;
    }

    public async Task<IReadOnlyList<AppRoleResult>> HandleAsync(ListAppRolesQuery query, CancellationToken ct = default)
    {
        var appId = await _appRepo.GetIdByPublicIdAsync(query.AppPublicId, ct);
        var roles = await _appRoleRepo.ListDetailsByAppIdAsync(appId, ct);
        return roles.Select(r => new AppRoleResult(
            r.PublicId, r.Name, r.IsDefault, r.IsSystem, r.Permissions, r.ManageableRolesType, r.Rank, r.ManageableRolePublicIds, r.HomePagePublicId, r.IsDisabled)).ToList();
    }
}
