using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Roles;

/// <summary>Changing a PowerFlow: its owner needs "update" — or "create" while the flow is still switched off (a new one being set up).</summary>
public class PipelineEditAccessTests
{
    private static readonly Guid PipelineId = Guid.NewGuid();
    private const long AppId = 10L, UserId = 1001L;
    private readonly IPipelineRepository _pipelineRepo = Substitute.For<IPipelineRepository>();
    private readonly IAppUserRepository _appUserRepo = Substitute.For<IAppUserRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly AppAccessService _service;

    public PipelineEditAccessTests()
    {
        _queryContext.UserId.Returns(UserId);
        _service = new AppAccessService(
            Substitute.For<IAppRepository>(), Substitute.For<IAppTableRepository>(), Substitute.For<IReportRepository>(),
            Substitute.For<IFormRepository>(), Substitute.For<IFormRuleRepository>(), Substitute.For<IPageRepository>(),
            _appUserRepo, _queryContext, _pipelineRepo, Substitute.For<IRelationshipRepository>());
    }

    private void Flow(bool active, long createdBy = UserId) =>
        _pipelineRepo.GetByPublicIdAsync(PipelineId, Arg.Any<CancellationToken>())
            .Returns(new Pipeline { Id = 1, PublicId = PipelineId, AppId = AppId, CreatedBy = createdBy, IsActive = active });

    private void Has(params string[] codes) =>
        _appUserRepo.GetUserAppPermissionsAsync(AppId, UserId, Arg.Any<CancellationToken>()).Returns(new HashSet<string>(codes));

    [Fact]
    public async Task Create_alone_may_edit_the_owners_own_switched_off_flow()
    {
        Flow(active: false);
        Has(PermissionCodes.PowerFlowsCreate, PermissionCodes.PowerFlowsRead);
        await _service.RequirePipelineEditAsync(PipelineId);
    }

    [Fact]
    public async Task Create_alone_may_not_edit_a_flow_that_is_switched_on()
    {
        Flow(active: true);
        Has(PermissionCodes.PowerFlowsCreate, PermissionCodes.PowerFlowsRead);
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => _service.RequirePipelineEditAsync(PipelineId));
    }

    [Fact]
    public async Task Update_may_edit_a_flow_either_way()
    {
        Has(PermissionCodes.PowerFlowsUpdate, PermissionCodes.PowerFlowsRead);
        Flow(active: true);
        await _service.RequirePipelineEditAsync(PipelineId);
        Flow(active: false);
        await _service.RequirePipelineEditAsync(PipelineId);
    }

    [Fact]
    public async Task View_alone_may_not_edit()
    {
        Flow(active: false);
        Has(PermissionCodes.PowerFlowsRead);
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => _service.RequirePipelineEditAsync(PipelineId));
    }

    [Fact]
    public async Task Another_users_flow_is_never_editable()
    {
        Flow(active: false, createdBy: 999L);
        Has(PermissionCodes.PowerFlowsUpdate, PermissionCodes.PowerFlowsCreate);
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => _service.RequirePipelineEditAsync(PipelineId));
    }
}
