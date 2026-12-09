using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Forms.Queries.ResolveForm;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Forms;

/// <summary>View mode uses the role's View form, then its Edit form, then Everyone's View and Edit forms.</summary>
public class ResolveFormViewModeTests
{
    private static readonly Guid TableId = Guid.NewGuid();
    private static readonly Guid RoleId = Guid.NewGuid();
    private static readonly Form Main = new() { Id = 1, PublicId = Guid.NewGuid(), Name = "Main", IsDefault = true };
    private static readonly Form ViewMode = new() { Id = 2, PublicId = Guid.NewGuid(), Name = "View mode" };
    private static readonly Form Upcoming = new() { Id = 3, PublicId = Guid.NewGuid(), Name = "Upcoming" };

    private static ResolveFormQueryHandler Handler(params (Guid? RolePublicId, Guid? EditFormPublicId, Guid? AddFormPublicId, Guid? ViewFormPublicId)[] overrides)
    {
        var forms = Substitute.For<IFormRepository>();
        forms.ListByTableAsync(TableId, Arg.Any<CancellationToken>()).Returns(new List<Form> { Main, ViewMode, Upcoming });
        forms.GetRoleFormOverridesAsync(TableId, Arg.Any<CancellationToken>()).Returns(overrides.ToList());
        forms.GetAppIdByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(7L);
        var users = Substitute.For<IAppUserRepository>();
        users.GetUserRolePublicIdAsync(7L, Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(RoleId);
        return new ResolveFormQueryHandler(forms, Substitute.For<IReportRepository>(), users, Substitute.For<IQueryContext>());
    }

    [Fact]
    public async Task View_UsesRoleViewForm_EditStillUsesEditForm()
    {
        var handler = Handler((RoleId, Upcoming.PublicId, Upcoming.PublicId, ViewMode.PublicId));

        (await handler.HandleAsync(new ResolveFormQuery(TableId, "view", null), default))!.Id.Should().Be(ViewMode.PublicId);
        (await handler.HandleAsync(new ResolveFormQuery(TableId, "edit", null), default))!.Id.Should().Be(Upcoming.PublicId);
    }

    [Fact]
    public async Task View_RoleWithoutViewForm_UsesItsEditForm()
    {
        var handler = Handler((null, Main.PublicId, Main.PublicId, ViewMode.PublicId), (RoleId, Upcoming.PublicId, Upcoming.PublicId, null));

        (await handler.HandleAsync(new ResolveFormQuery(TableId, "view", null), default))!.Id.Should().Be(Upcoming.PublicId);
    }

    [Fact]
    public async Task View_NoRoleRow_UsesEveryoneViewForm()
    {
        var handler = Handler((null, Main.PublicId, Main.PublicId, ViewMode.PublicId));

        (await handler.HandleAsync(new ResolveFormQuery(TableId, "view", null), default))!.Id.Should().Be(ViewMode.PublicId);
        (await handler.HandleAsync(new ResolveFormQuery(TableId, "add", null), default))!.Id.Should().Be(Main.PublicId);
    }

    [Fact]
    public async Task View_NoViewFormsAnywhere_UsesEditFormAsBefore()
    {
        var handler = Handler((null, Upcoming.PublicId, Main.PublicId, null));

        (await handler.HandleAsync(new ResolveFormQuery(TableId, "view", null), default))!.Id.Should().Be(Upcoming.PublicId);
    }
}
