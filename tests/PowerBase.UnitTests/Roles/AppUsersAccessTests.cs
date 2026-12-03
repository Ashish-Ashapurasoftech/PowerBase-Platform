using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Roles;

/// <summary>App Users API: Manage Users / Invite Users are checked per endpoint; Super Admin, Tenant Admin and the app owner always
/// pass; the role hierarchy itself stays in the command handlers (not covered here).</summary>
public class AppUsersAccessTests
{
    private static readonly Guid AppPublicId = Guid.NewGuid();
    private const long AppId = 10L, UserId = 1001L, OwnerId = 77L;
    private readonly IAppUserRepository _appUserRepo = Substitute.For<IAppUserRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly AppAccessService _service;

    public AppUsersAccessTests()
    {
        var appRepo = Substitute.For<IAppRepository>();
        appRepo.GetByPublicIdAsync(AppPublicId, Arg.Any<CancellationToken>()).Returns(new App { Id = AppId, OwnerId = OwnerId });
        _queryContext.UserId.Returns(UserId);
        _service = new AppAccessService(
            appRepo, Substitute.For<IAppTableRepository>(), Substitute.For<IReportRepository>(),
            Substitute.For<IFormRepository>(), Substitute.For<IFormRuleRepository>(), Substitute.For<IPageRepository>(),
            _appUserRepo, _queryContext, Substitute.For<IPipelineRepository>(), Substitute.For<IRelationshipRepository>());
    }

    private void Has(params string[] codes) =>
        _appUserRepo.GetUserAppPermissionsAsync(AppId, UserId, Arg.Any<CancellationToken>()).Returns(new HashSet<string>(codes));

    private Task Check(params string[] anyOf) => _service.RequireAppUsersAccessByAppPublicIdAsync(AppPublicId, anyOf);

    [Fact]
    public async Task Manage_users_does_not_allow_inviting_and_the_other_way_round()
    {
        Has(PermissionCodes.UsersManage);
        await Check(PermissionCodes.UsersManage);
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => Check(PermissionCodes.UsersInvite));

        Has(PermissionCodes.UsersInvite);
        await Check(PermissionCodes.UsersInvite);
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => Check(PermissionCodes.UsersManage));
    }

    [Fact]
    public async Task Manage_roles_alone_no_longer_manages_users()
    {
        Has(PermissionCodes.RolesManage, PermissionCodes.ReportsRun);
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => Check(PermissionCodes.UsersManage));
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => Check(PermissionCodes.UsersInvite));
    }

    [Fact]
    public async Task Listing_needs_only_membership()
    {
        Has(PermissionCodes.ReportsRun);
        await Check();
        Has();
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => Check());
    }

    [Fact]
    public async Task Admins_and_the_app_owner_always_pass()
    {
        Has();
        _queryContext.IsSuperAdmin.Returns(true);
        await Check(PermissionCodes.UsersManage);
        _queryContext.IsSuperAdmin.Returns(false);
        _queryContext.IsTenantAdmin.Returns(true);
        await Check(PermissionCodes.UsersInvite);
        _queryContext.IsTenantAdmin.Returns(false);
        _queryContext.UserId.Returns(OwnerId);
        await Check(PermissionCodes.UsersManage);
    }
}
