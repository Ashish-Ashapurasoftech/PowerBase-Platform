using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Relationships;

/// <summary>The relationship list of a table carries the id of each relationship's hidden "Embedded for ..." report, so the
/// screen does not read the child table's report picker once per Report Link. It must give what the picker gave: nothing
/// without Reports "read", and never an error for the list itself.</summary>
public class EmbeddedReportIdsFillerTests
{
    private readonly IReportRepository _reports = Substitute.For<IReportRepository>();
    private readonly IAppAccessService _access = Substitute.For<IAppAccessService>();
    private readonly EmbeddedReportIdsFiller _filler;

    private static readonly Guid ClientsTable = Guid.NewGuid();
    private static readonly Guid SessionsTable = Guid.NewGuid();
    private static readonly Guid TasksTable = Guid.NewGuid();

    public EmbeddedReportIdsFillerTests()
    {
        _filler = new EmbeddedReportIdsFiller(_reports, _access, NullLogger<EmbeddedReportIdsFiller>.Instance);
    }

    private static RelationshipDto Rel(Guid parent, Guid child) =>
        new() { PublicId = Guid.NewGuid(), ParentTablePublicId = parent, ChildTablePublicId = child };

    [Fact]
    public async Task Fill_SetsTheReportIdOnRelationshipsTheTableIsTheParentOf()
    {
        var sessions = Rel(ClientsTable, SessionsTable);
        var tasks = Rel(ClientsTable, TasksTable);
        var reportId = Guid.NewGuid();
        _reports.ListEmbeddedReportIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, Guid> { [sessions.PublicId] = reportId });

        await _filler.FillAsync(ClientsTable, [sessions, tasks]);

        sessions.EmbeddedReportId.Should().Be(reportId);
        tasks.EmbeddedReportId.Should().BeNull("no visible embedded report for it: the client may still look in the picker");
    }

    [Fact]
    public async Task Fill_LeavesRelationshipsWhereTheTableIsTheChildAlone_AndDoesNotAskForThem()
    {
        var asChild = Rel(SessionsTable, ClientsTable);
        var asParent = Rel(ClientsTable, TasksTable);
        _reports.ListEmbeddedReportIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, Guid> { [asParent.PublicId] = Guid.NewGuid() });

        await _filler.FillAsync(ClientsTable, [asChild, asParent]);

        asChild.EmbeddedReportId.Should().BeNull();
        await _reports.Received(1).ListEmbeddedReportIdsAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1 && ids.Contains(asParent.PublicId)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Fill_NoRelationshipAsParent_DoesNotTouchTheDatabaseOrPermissions()
    {
        await _filler.FillAsync(ClientsTable, [Rel(SessionsTable, ClientsTable)]);
        await _filler.FillAsync(ClientsTable, []);

        await _reports.DidNotReceiveWithAnyArgs().ListEmbeddedReportIdsAsync(default!, default);
        await _access.DidNotReceiveWithAnyArgs().RequirePermissionByTablePublicIdAsync(default, default!, default);
    }

    [Fact]
    public async Task Fill_WithoutReportsRead_GivesNoIds_LikeTheForbiddenPicker()
    {
        var sessions = Rel(ClientsTable, SessionsTable);
        _access.RequirePermissionByTablePublicIdAsync(ClientsTable, PermissionCodes.ReportsRead, Arg.Any<CancellationToken>())
            .ThrowsAsync(new UnauthorizedActionException("no"));

        await _filler.FillAsync(ClientsTable, [sessions]);

        sessions.EmbeddedReportId.Should().BeNull();
        await _reports.DidNotReceiveWithAnyArgs().ListEmbeddedReportIdsAsync(default!, default);
    }

    [Fact]
    public async Task Fill_WhenTheLookupFails_KeepsTheListWorking()
    {
        var sessions = Rel(ClientsTable, SessionsTable);
        _reports.ListEmbeddedReportIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("sql broke"));

        var act = () => _filler.FillAsync(ClientsTable, [sessions]);

        await act.Should().NotThrowAsync();
        sessions.EmbeddedReportId.Should().BeNull();
    }

    [Fact]
    public async Task Fill_WhenTheRequestIsCancelled_StillCancels()
    {
        var sessions = Rel(ClientsTable, SessionsTable);
        _reports.ListEmbeddedReportIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException());

        var act = () => _filler.FillAsync(ClientsTable, [sessions]);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Fill_AsksForReportsReadOnTheTableItself()
    {
        var sessions = Rel(ClientsTable, SessionsTable);
        _reports.ListEmbeddedReportIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, Guid>());

        await _filler.FillAsync(ClientsTable, [sessions]);

        await _access.Received(1).RequirePermissionByTablePublicIdAsync(ClientsTable, PermissionCodes.ReportsRead, Arg.Any<CancellationToken>());
    }
}
