using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Roles;

/// <summary>Without "View" Tables / Fields / Reports / Forms a member still uses the app (table list, sidebar, report view,
/// record forms); only a module's detail call needs the View code. A role with no permissions at all stays refused.</summary>
public class ViewPermissionMembershipTests
{
    private const long AppId = 10L;
    private readonly IAppUserRepository _appUserRepo = Substitute.For<IAppUserRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly AppAccessService _service;

    public ViewPermissionMembershipTests()
    {
        _queryContext.UserId.Returns(1001L);
        _service = new AppAccessService(
            Substitute.For<IAppRepository>(), Substitute.For<IAppTableRepository>(), Substitute.For<IReportRepository>(),
            Substitute.For<IFormRepository>(), Substitute.For<IFormRuleRepository>(), Substitute.For<IPageRepository>(),
            _appUserRepo, _queryContext, Substitute.For<IPipelineRepository>(), Substitute.For<IRelationshipRepository>());
    }

    private void Has(params string[] codes) =>
        _appUserRepo.GetUserAppPermissionsAsync(AppId, 1001L, Arg.Any<CancellationToken>()).Returns(new HashSet<string>(codes));

    [Fact]
    public async Task Table_list_and_nav_need_only_membership()
    {
        Has(PermissionCodes.ReportsRun);
        _queryContext.ApiReadPath.Returns("/apps/1bd09ae2-b69b-f111-8d46-010101010000/tables/nav");
        await _service.RequirePermissionByAppIdAsync(AppId, PermissionCodes.TablesRead);
        await _service.RequirePermissionByAppIdAsync(AppId, PermissionCodes.FieldsRead);
        await _service.RequirePermissionByAppIdAsync(AppId, PermissionCodes.ReportsRead);
        await _service.RequirePermissionByAppIdAsync(AppId, PermissionCodes.FormsRead);
    }

    [Fact]
    public async Task Detail_call_still_needs_the_view_code()
    {
        Has(PermissionCodes.ReportsRun);
        _queryContext.ApiReadPath.Returns("/tables/a6f22315-b7e8-f111-8d59-70cf4932e2fd/advanced-settings");
        await Assert.ThrowsAsync<UnauthorizedActionException>(() =>
            _service.RequirePermissionByAppIdAsync(AppId, PermissionCodes.TablesRead));
    }

    [Fact]
    public async Task Disabled_app_access_is_still_refused()
    {
        Has();
        await Assert.ThrowsAsync<UnauthorizedActionException>(() =>
            _service.RequirePermissionByAppIdAsync(AppId, PermissionCodes.TablesRead));
    }

    [Fact]
    public async Task Other_codes_are_unchanged()
    {
        Has(PermissionCodes.ReportsRun);
        await Assert.ThrowsAsync<UnauthorizedActionException>(() =>
            _service.RequirePermissionByAppIdAsync(AppId, PermissionCodes.FieldsUpdate));
    }

    private const string Form = "acf22315-b7e8-f111-8d59-70cf4932e2fd";
    private const string Tbl = "a6f22315-b7e8-f111-8d59-70cf4932e2fd";

    [Fact]
    public async Task Record_view_loads_form_layout_and_rules_without_view_forms()
    {
        Has(PermissionCodes.ReportsRun, PermissionCodes.FormsCreate, PermissionCodes.FormsUpdate);
        _queryContext.ClientPage.Returns($"/app/x/tables/{Tbl}/records/5");
        foreach (var api in new[] { $"/forms/{Form}", $"/forms/{Form}/layout", $"/forms/{Form}/rules", $"/forms/{Form}/rules/details", $"/forms/rules/{Form}" })
        {
            _queryContext.ApiReadPath.Returns(api);
            await _service.RequirePermissionByAppIdAsync(AppId, PermissionCodes.FormsRead);
        }
    }

    [Fact]
    public async Task Form_designer_still_needs_view_forms()
    {
        Has(PermissionCodes.ReportsRun, PermissionCodes.FormsUpdate);
        _queryContext.ClientPage.Returns($"/app/x/tables/{Tbl}/settings/forms/{Form}");
        _queryContext.ApiReadPath.Returns($"/forms/{Form}/layout");
        await Assert.ThrowsAsync<UnauthorizedActionException>(() =>
            _service.RequirePermissionByAppIdAsync(AppId, PermissionCodes.FormsRead));
    }
}
